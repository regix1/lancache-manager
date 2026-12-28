// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Shared file-backed auth storage: owns the credentials file under the security directory,
/// the atomic write, the in-memory cache and the lock guarding both. The integration-specific
/// subclass supplies the encrypted-field mapping in each direction, so the secrets themselves
/// are encrypted and decrypted where their shape is known.
/// </summary>
/// <typeparam name="TAuthData">Decrypted in-memory shape handed to callers.</typeparam>
/// <typeparam name="TPersistedAuthData">On-disk JSON shape carrying the ciphertext.</typeparam>
public abstract class AuthFileStorageServiceBase<TAuthData, TPersistedAuthData>
    where TAuthData : class, new()
    where TPersistedAuthData : class, new()
{
    private readonly ILogger _logger;
    private readonly IPathResolver _pathResolver;
    private readonly SecureStateEncryptionService _encryption;
    // Optional so tests that construct a store directly need no database; at runtime DI always supplies it.
    private readonly IDbContextFactory<AppDbContext>? _contexts;
    private readonly string _authDirectory;
    private readonly string _authFilePath;
    private readonly object _lock = new object();
    private TAuthData? _cachedData;
    private readonly Dictionary<Guid, TPersistedAuthData> _savedLogins = [];
    private readonly SemaphoreSlim _admissionGate = new(1, 1);
    private IntegrationLogin? _pendingLogin;
    private long _generation;
    private long _version;
    private FileStream? _renewalSpace;
    private bool _releasing;
    private bool _dispatching;
    private readonly HashSet<Guid> _usedAttempts = [];
    // Each sign-in's ending by its attempt id, for a browser that missed the ending event. Pruned when a new ending is
    // recorded; a restart ends every sign-in it was running.
    private readonly Dictionary<Guid, (IntegrationLogin Login, IntegrationLoginEnding Ending)> _loginEndings = [];
    private long _releaseVersion;

    public long IntegrationReleaseVersion { get { lock (_lock) return _releaseVersion; } }

    /// <summary>The version <see cref="GetIntegrationSnapshot"/> answers, without a read of the login file.</summary>
    public long IntegrationVersion { get { lock (_lock) return _version; } }

    public bool HasPendingLogin { get { lock (_lock) return _pendingLogin is not null; } }

    /// <summary>Raised under this store's lock when a sign-out or an account delete removed the active login, so the
    /// service that holds it in memory drops it before another sign-in can be saved.</summary>
    internal event Action? ActiveLoginRemoved;

    /// <summary>Raised after an account delete left the lock and the admission gate, for telling open pages.</summary>
    internal event Action? ActiveLoginRemovalEnded;

    /// <summary>Raised after clearing account logins released the store's lock, while the admission gate is still held,
    /// when the clear dropped a pending sign-in.</summary>
    internal event Action<IntegrationLogin>? PendingLoginDropped;

    protected AuthFileStorageServiceBase(
        ILogger logger,
        IPathResolver pathResolver,
        SecureStateEncryptionService encryption,
        IDbContextFactory<AppDbContext>? contexts = null)
    {
        _logger = logger;
        _pathResolver = pathResolver;
        _encryption = encryption;
        _contexts = contexts;

        var securityDir = _pathResolver.GetSecurityDirectory();
        _authDirectory = Path.Combine(securityDir, AuthDirectoryName);
        _authFilePath = Path.Combine(_authDirectory, "credentials.json");

        EnsureDirectoryExists();
    }

    /// <summary>
    /// Directory name under the security directory, e.g. <c>epic_auth</c>.
    /// </summary>
    protected abstract string AuthDirectoryName { get; }

    /// <summary>
    /// Human-readable integration name used in log messages, e.g. <c>Epic</c>.
    /// </summary>
    protected abstract string AuthDataLabel { get; }

    protected ILogger Logger => _logger;

    protected SecureStateEncryptionService Encryption => _encryption;

    /// <summary>The lock guarding this service's file and cache, for subclasses that add their own
    /// file operations.</summary>
    protected object SyncRoot => _lock;

    /// <summary>Full path of the credentials file, for subclasses that add their own file
    /// operations.</summary>
    protected string AuthFilePath => _authFilePath;

    /// <summary>
    /// True when any stored secret carries no encryption prefix, meaning it is sitting on disk in
    /// the clear. Such a secret has to be assumed exposed, so the whole file is discarded and the
    /// user signs in again with a fresh one. Implementations pass each secret field to
    /// <see cref="SecureStateEncryptionService.IsUnencrypted"/>.
    ///
    /// Asked BEFORE anything is decrypted, so the reason logged is the real one rather than a
    /// decrypt failure, and so a service that tolerates one secret failing cannot accidentally keep
    /// a plaintext one alongside a readable encrypted one.
    /// </summary>
    protected abstract bool IsStoredUnencrypted(TPersistedAuthData persisted);

    /// <summary>
    /// Decrypts the on-disk shape into the in-memory shape. Returns null when the file should be
    /// discarded, which for most services means any stored secret failed to decrypt. A service
    /// holding more than one secret may instead return partial data when only some failed, keeping
    /// the half the user can still use. Implementations log the reason before returning null so the
    /// message names the field that failed.
    /// </summary>
    protected abstract TAuthData? DecryptPersisted(TPersistedAuthData persisted);

    /// <summary>
    /// Encrypts the in-memory shape into the on-disk shape about to be serialized.
    /// </summary>
    protected abstract TPersistedAuthData EncryptForStorage(TAuthData data);

    protected virtual TPersistedAuthData EncryptSavedLogin(TAuthData data) => EncryptForStorage(data);

    protected virtual TAuthData? DecryptSavedLogin(TPersistedAuthData persisted) => DecryptPersisted(persisted);

    protected virtual bool IsSavedUnencrypted(TPersistedAuthData persisted) => IsStoredUnencrypted(persisted);

    protected virtual bool NeedsSavedReEncryption(TPersistedAuthData persisted, TAuthData decrypted)
        => NeedsReEncryption(persisted, decrypted);

    protected virtual void MergeCredentials(TAuthData auth, TAuthData current) { }

    private static TAuthData Snapshot(TAuthData data)
        => JsonSerializer.Deserialize<TAuthData>(JsonSerializer.Serialize(data))!;

    /// <summary>How long a sign-in attempt stays open.</summary>
    internal TimeSpan IntegrationLoginWindow { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>How long a login renewal that was sent may still take once the app stops. The services that stop the
    /// prefill containers come later on the same stop token, so the wait must leave them time.</summary>
    internal TimeSpan RenewalStopLimit { get; } = TimeSpan.FromSeconds(5);

    public IntegrationAccess GetIntegrationAccess(IntegrationCaller caller)
    {
        if (!caller.AuthenticationEnabled) caller = new(null, null, false);
        lock (_lock)
        {
            // Nobody can tell whose login a damaged file held, so it counts as one without a known owner.
            bool damaged = _cachedData is null && IsDamaged(_authFilePath);
            TAuthData auth = damaged ? new TAuthData() : ReadAuth(repair: false);
            var owner = GetOwnerAccountId(auth);
            if (caller.AuthenticationEnabled && (caller.AccountId is null || caller.SessionId is null))
                return new(false, false, false, false, false, "account-required");
            var pending = _pendingLogin is { } live && live.ExpiresAtUtc > DateTime.UtcNow ? live : null;
            var mine = pending is not null && pending.AccountId == caller.AccountId && pending.SessionId == caller.SessionId
                && pending.Shared != caller.AuthenticationEnabled;
            if (caller.AuthenticationEnabled && owner is not null && owner != caller.AccountId)
            {
                // A recovery keeps answering its own attempt id to the caller that started it, and no second recovery
                // starts while any sign-in is pending.
                return caller.OwnsInstallation
                    ? new(false, false, false, mine, pending is null,
                        pending is null ? "reauthentication-required" : "login-in-progress",
                        mine ? pending!.AttemptId : null, mine ? pending!.ExpiresAtUtc : null)
                    : new(false, false, false, false, false, "owned-by-another-account");
            }
            if (_releasing)
                return new(false, false, false, false, false, "release-in-progress");
            if (pending is not null)
            {
                return new(mine, false, mine && owner is not null, mine, false, "login-in-progress",
                    mine ? pending.AttemptId : null, mine ? pending.ExpiresAtUtc : null);
            }
            if (owner is null && (damaged || HasCredentials(auth)) && caller.AuthenticationEnabled)
                return new(false, false, false, false, caller.OwnsInstallation, "reauthentication-required");
            return new(true, true, owner is not null || damaged || HasCredentials(auth), false, false, null);
        }
    }

    public async Task<IntegrationLogin> BeginIntegrationLoginAsync(
        IntegrationCaller caller, Guid? attemptId = null, bool recover = false,
        CancellationToken cancellationToken = default)
    {
        if (caller is { AuthenticationEnabled: false }) caller = new(null, null, false);
        await _admissionGate.WaitAsync(cancellationToken);
        try
        {
            // Asked while the gate is held: a delete clears the logins once more after the account is gone, and that clear
            // waits for the gate and ends this sign-in.
            if (_contexts is not null && caller is { AuthenticationEnabled: true, AccountId: { } accountId })
            {
                await using AppDbContext context = await _contexts.CreateDbContextAsync(cancellationToken);
                if (!await context.UserAccounts.AnyAsync(account => account.Id == accountId, cancellationToken))
                    IntegrationLease.Refuse("account-required");
            }
            lock (_lock)
            {
                var access = GetIntegrationAccess(caller);
                if (!access.CanSignIn && !(recover && access.CanRecover))
                    IntegrationLease.Refuse(access.OwnershipReason);
                if (attemptId == Guid.Empty) IntegrationLease.Refuse("attempt-required");
                var id = attemptId ?? Guid.NewGuid();
                if (!_usedAttempts.Add(id)) IntegrationLease.Refuse("attempt-expired");
                _version++;
                return _pendingLogin = new(id, ++_generation,
                    caller.AuthenticationEnabled ? caller.AccountId : null, caller.SessionId,
                    DateTime.UtcNow.Add(IntegrationLoginWindow), !caller.AuthenticationEnabled, recover);
            }
        }
        finally { _admissionGate.Release(); }
    }

    public IntegrationLogin ContinueIntegrationLogin(IntegrationCaller caller, Guid? attemptId)
    {
        lock (_lock)
        {
            if (attemptId is null || attemptId == Guid.Empty) IntegrationLease.Refuse("attempt-required");
            var login = _pendingLogin;
            if (login is null || login.AttemptId != attemptId || login.ExpiresAtUtc <= DateTime.UtcNow || _releasing)
                IntegrationLease.Refuse("attempt-expired");
            IntegrationLease.ValidateCaller(login!, caller);
            return login!;
        }
    }

    public bool IsIntegrationLoginCurrent(IntegrationLogin login)
    {
        lock (_lock)
            return !_releasing && _pendingLogin == login && login.Generation == _generation
                && login.ExpiresAtUtc > DateTime.UtcNow;
    }

    /// <summary>
    /// Checks whether the session that started <paramref name="login"/> still exists, is neither revoked nor expired,
    /// and belongs to an enabled account. Returns true when sign-in is off or when no database factory was supplied.
    /// Must be called outside every lock.
    /// </summary>
    public async Task<bool> IsLoginSessionCurrentAsync(
        IntegrationLogin login, CancellationToken cancellationToken = default)
    {
        if (login.SessionId is not { } sessionId || _contexts is null)
            return true;

        await using AppDbContext context = await _contexts.CreateDbContextAsync(cancellationToken);
        DateTime now = DateTime.UtcNow;
        return await (
            from session in context.UserSessions
            join account in context.UserAccounts on session.AccountId equals (Guid?)account.Id
            where session.Id == sessionId
                && session.AccountId == login.AccountId
                && !session.IsRevoked
                && session.ExpiresAtUtc > now
                && !account.IsDisabled
            select session.Id).AnyAsync(cancellationToken);
    }

    public IntegrationLogin SetIntegrationLoginExpiry(IntegrationLogin login, DateTime expiresAtUtc)
    {
        lock (_lock)
        {
            if (!IsIntegrationLoginCurrent(login)) IntegrationLease.Refuse("attempt-expired");
            return _pendingLogin = login with { ExpiresAtUtc = expiresAtUtc < login.ExpiresAtUtc ? expiresAtUtc : login.ExpiresAtUtc };
        }
    }

    public async Task RunIntegrationActionAsync(IntegrationCaller caller, Action action, CancellationToken cancellationToken = default)
    {
        if (caller is { AuthenticationEnabled: false }) caller = new(null, null, false);
        await _admissionGate.WaitAsync(cancellationToken);
        try
        {
            lock (_lock)
            {
                var access = GetIntegrationAccess(caller);
                if (!access.CanManage || access.OwnershipReason is not null)
                    IntegrationLease.Refuse(access.OwnershipReason);
                action();
            }
        }
        finally { _admissionGate.Release(); }
    }

    public bool RunIntegrationLogin(IntegrationLogin login, Action action)
    {
        lock (_lock)
        {
            if (!IsIntegrationLoginCurrent(login)) return false;
            action();
            return true;
        }
    }

    public bool CompleteIntegrationLogin(IntegrationLogin login, TAuthData auth, Action? committed = null)
    {
        lock (_lock)
        {
            if (!IsIntegrationLoginCurrent(login)) return false;
            if (GetOwnerAccountId(auth) != login.AccountId)
                throw new InvalidOperationException("Integration credential owner differs from its admitted account.");
            SaveAuthData(auth);
            _pendingLogin = null;
            committed?.Invoke();
            return true;
        }
    }

    public bool FinishIntegrationLogin(IntegrationLogin login, Action? finished = null)
    {
        lock (_lock)
        {
            if (_pendingLogin != login || login.Generation != _generation) return false;
            _pendingLogin = null;
            _generation++;
            _version++;
            finished?.Invoke();
            return true;
        }
    }

    public void RecordIntegrationLoginEnding(IntegrationLogin login, IntegrationLoginEnding ending)
    {
        lock (_lock)
        {
            // A browser reads an ending at the latest when that sign-in's own window ends; one kept 15 minutes past its
            // window (the longest window a sign-in gets) is dropped when the next ending is recorded.
            var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(15);
            foreach (var expired in _loginEndings.Where(kept => kept.Value.Login.ExpiresAtUtc < cutoff).Select(kept => kept.Key).ToArray())
            {
                _loginEndings.Remove(expired);
            }
            // A saved sign-in stays saved: a cancel or a window that ends right after the save never replaces its ending.
            if (_loginEndings.TryGetValue(login.AttemptId, out var kept) && kept.Ending.Status == OperationStatus.Completed) return;
            _loginEndings[login.AttemptId] = (login, ending);
        }
    }

    public IntegrationLoginEnding? GetIntegrationLoginEnding(IntegrationCaller caller, Guid attemptId)
    {
        if (!caller.AuthenticationEnabled) caller = new(null, null, false);
        lock (_lock)
        {
            // Only the account and session that started the sign-in read its ending, as only they can cancel it.
            return _loginEndings.TryGetValue(attemptId, out var recorded)
                && recorded.Login.AccountId == caller.AccountId && recorded.Login.SessionId == caller.SessionId
                && recorded.Login.Shared != caller.AuthenticationEnabled
                    ? recorded.Ending
                    : null;
        }
    }

    public void CancelIntegrationLogin(IntegrationCaller caller, Guid? attemptId, Action? canceled = null)
    {
        lock (_lock)
        {
            var login = ContinueIntegrationLogin(caller, attemptId);
            FinishIntegrationLogin(login, canceled);
        }
    }

    public void CancelIntegrationLogin(Guid sessionId, Action<IntegrationLogin>? canceled = null)
    {
        lock (_lock)
        {
            if (_pendingLogin is not { } login || login.SessionId != sessionId)
                return;
            FinishIntegrationLogin(login, () => canceled?.Invoke(login));
        }
    }

    public virtual (long Version, TAuthData Auth) GetIntegrationSnapshot()
    {
        lock (_lock)
        {
            var auth = GetAuthData();
            return (_version, auth);
        }
    }

    /// <summary>
    /// The saved login and its version, or null while a sign-in is pending or a sign-out runs. Both are read in one step:
    /// a save between <see cref="GetIntegrationSnapshot"/> and <see cref="IsIntegrationCurrent"/> would look like one of them.
    /// </summary>
    public (long Version, TAuthData Auth)? GetCurrentIntegrationSnapshot()
    {
        lock (_lock)
        {
            (long Version, TAuthData Auth) snapshot = GetIntegrationSnapshot();
            return IsIntegrationCurrent(snapshot.Version) ? snapshot : null;
        }
    }

    public bool IsIntegrationCurrent(long version)
    {
        lock (_lock) return !_releasing && (_pendingLogin is null || _pendingLogin.ExpiresAtUtc <= DateTime.UtcNow) && _version == version;
    }

    public long? TryUpdateAuth(long expectedVersion, Action<TAuthData> updater, Action? committed = null, IntegrationLease? lease = null)
    {
        lock (_lock)
        {
            if (!IsIntegrationCurrent(expectedVersion) || (_dispatching && lease is null)) return null;
            if (lease is not null) ValidateIntegrationLease(lease);
            TAuthData updated = GetAuthData();
            updater(updated);
            try
            {
                SaveAuthData(updated);
            }
            catch when (lease is not null)
            {
                // Under a lease the update is the answer to a request that spent the login in the file, so it stays in
                // force without the file and the next save writes it.
                _cachedData = Snapshot(updated);
                _version++;
                committed?.Invoke();
                if (GetOwnerAccountId(updated) is { } owner)
                {
                    // The account's copy still holds the spent login.
                    try { ClearSavedLogin(owner); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // The caller gets the save's own error, not this one.
                        _logger.LogError(ex, "The spent {AuthDataLabel} login could not be removed from the account's saved copy", AuthDataLabel);
                    }
                }
                throw;
            }
            committed?.Invoke();
            return _version;
        }
    }

    /// <summary>
    /// Sends the saved login for a new one and keeps the answer, for a caller that holds this login and then its service's
    /// session lock. The saved token is spent once the request is out, so <paramref name="cancellationToken"/> ends the call
    /// before the request or after the answer is kept, never between them; a stop of the app leaves the request
    /// <see cref="RenewalStopLimit"/>. Null when nothing was kept: a sign-in is pending, or a sign-out or another
    /// <paramref name="account"/> replaced the login.
    /// </summary>
    public async Task<TAnswer?> RenewIntegrationLoginAsync<TAnswer>(
        IntegrationLease lease,
        IHostApplicationLifetime? lifetime,
        Func<TAuthData, string?> account,
        Func<TAuthData, CancellationToken, Task<TAnswer>> send,
        Action<TAuthData, TAnswer> updater,
        Action<TAnswer> committed,
        CancellationToken cancellationToken)
        where TAnswer : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        lifetime?.ApplicationStopping.ThrowIfCancellationRequested();
        TAuthData login;
        string? sentAccount;
        long releaseVersion;
        lock (_lock)
        {
            // One that ran out since the lease was taken counts too: its end would void the lease before the answer is kept.
            if (_pendingLogin is not null) return null;
            ValidateIntegrationLease(lease);
            TAuthData active = GetAuthData();
            login = lease.Caller is null ? active : GetIntegrationLogin(lease);
            if (!HasCredentials(login)) return null;
            sentAccount = account(active);
            releaseVersion = _releaseVersion;
        }

        // A sign-in pending or a missing credential returns above, so no space is reserved for a request that will not be sent.
        FileStream reserved = ReserveRenewalSpace();
        try
        {
            using var limit = new CancellationTokenSource();
            using CancellationTokenRegistration? stopping =
                lifetime?.ApplicationStopping.Register(() => limit.CancelAfter(RenewalStopLimit));
            TAnswer answer = await send(login, limit.Token);
            lock (_lock)
            {
                // A count written beside the request only moved the version, so the current one is used here.
                if (_releaseVersion != releaseVersion || account(GetAuthData()) != sentAccount)
                    return null;
                _renewalSpace = reserved;
                try
                {
                    if (TryUpdateAuth(_version, stored => updater(stored, answer), () => committed(answer), lease) is null)
                        return null;
                }
                finally
                {
                    _renewalSpace = null;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return answer;
        }
        finally
        {
            // Close before deleting so Windows releases the handle; harmless if WriteFile already closed and moved it.
            reserved.Dispose();
            try
            {
                DeleteFileIfThere(RenewalSpacePath);
            }
            catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
            {
                // Keep the renewal's own result or error when cleanup cannot remove the file.
            }
        }
    }

    public bool RunIfCurrent(long expectedVersion, Action action)
    {
        lock (_lock)
        {
            if (!IsIntegrationCurrent(expectedVersion) || _dispatching) return false;
            action();
            return true;
        }
    }

    public bool TryInvalidateAuth(long expectedVersion, Action? invalidated = null, IntegrationLease? lease = null)
    {
        lock (_lock)
        {
            if (!IsIntegrationCurrent(expectedVersion) || (_dispatching && lease is null)) return false;
            if (lease is not null) ValidateIntegrationLease(lease);
            InvalidateAuthData();
            invalidated?.Invoke();
            return true;
        }
    }

    public string? GetIntegrationLoginReason(IntegrationCaller caller)
    {
        lock (_lock)
        {
            if (!caller.AuthenticationEnabled)
            {
                var shared = GetIntegrationAccess(caller);
                if (!shared.CanManage || shared.OwnershipReason is not null) return shared.OwnershipReason;
                return HasCredentials(ReadAuth(repair: false)) ? null : "integration-sign-in-required";
            }
            if (caller.AccountId is null) return "account-required";
            var access = GetIntegrationAccess(caller);
            if (!access.CanManage || access.OwnershipReason is not null) return access.OwnershipReason;
            return GetOwnerAccountId(GetAuthData()) == caller.AccountId ? null : "integration-sign-in-required";
        }
    }

    /// <summary>A null caller is reserved for the app's own work, which <see cref="GetIntegrationLoginReason"/> does not judge.</summary>
    public async Task<IntegrationLease> AcquireIntegrationLoginAsync(
        IntegrationCaller? caller, CancellationToken cancellationToken = default)
    {
        if (caller is { AuthenticationEnabled: false }) caller = new(null, null, false);
        await _admissionGate.WaitAsync(cancellationToken);
        try
        {
            lock (_lock)
            {
                string? reason = caller is null ? null : GetIntegrationLoginReason(caller);
                if (reason is not null) IntegrationLease.Refuse(reason);
                if (_pendingLogin is { } expired && expired.ExpiresAtUtc <= DateTime.UtcNow)
                    FinishIntegrationLogin(expired);
                var generation = _generation;
                _dispatching = true;
                return new(this, generation, caller, () =>
                {
                    lock (_lock)
                    {
                        if (_generation != generation || _releasing) IntegrationLease.Refuse("attempt-expired");
                        string? currentReason = caller is null ? null : GetIntegrationLoginReason(caller);
                        if (currentReason is not null) IntegrationLease.Refuse(currentReason);
                    }
                }, () =>
                {
                    lock (_lock) _dispatching = false;
                    _admissionGate.Release();
                });
            }
        }
        catch { _admissionGate.Release(); throw; }
    }

    /// <summary>
    /// The login for the app's own work. When it is not free at once, <paramref name="onWait"/> is told true, and false once
    /// the wait is over.
    /// </summary>
    public async Task<IntegrationLease> WaitForIntegrationLoginAsync(Func<bool, Task> onWait, CancellationToken cancellationToken)
    {
        Task<IntegrationLease> login = AcquireIntegrationLoginAsync(null, cancellationToken);
        if (login.IsCompleted) return await login;
        Task told = onWait(true);
        IntegrationLease lease = await login;
        try
        {
            await told;
            await onWait(false);
            return lease;
        }
        catch
        {
            // A report ends with the run's cancel, and the login must not stay taken then.
            lease.Dispose();
            throw;
        }
    }

    public TAuthData GetIntegrationLogin(IntegrationLease lease)
    {
        lock (_lock)
        {
            ValidateIntegrationLease(lease);
            var active = GetAuthData();
            return HasCredentials(active) || lease.Caller!.AuthenticationEnabled == false
                ? active : GetSavedLogin(lease.Caller.AccountId!.Value);
        }
    }

    public TAuthData GetIntegrationLogin(IntegrationCaller caller)
    {
        lock (_lock)
        {
            var reason = GetIntegrationLoginReason(caller);
            if (reason is not null) IntegrationLease.Refuse(reason);
            var active = GetAuthData();
            return HasCredentials(active) || !caller.AuthenticationEnabled ? active : GetSavedLogin(caller.AccountId!.Value);
        }
    }

    public void ValidateIntegrationLease(IntegrationLease lease)
    {
        if (!ReferenceEquals(lease.Store, this)) IntegrationLease.Refuse("attempt-expired");
        lease.Validate();
    }

    /// <summary>A null caller is reserved for trusted installation invalidation and shutdown paths.</summary>
    public async Task<IntegrationLease> BeginIntegrationReleaseAsync(
        IntegrationCaller? caller = null, CancellationToken cancellationToken = default)
    {
        if (caller is { AuthenticationEnabled: false }) caller = new(null, null, false);
        await _admissionGate.WaitAsync(cancellationToken);
        try
        {
            lock (_lock)
            {
                if (caller is not null)
                {
                    var access = GetIntegrationAccess(caller);
                    if (!access.CanLogout) IntegrationLease.Refuse(access.OwnershipReason);
                }
                // The sign-out reads the login before it removes it, and a damaged file would stop it there.
                if (_cachedData is null && IsDamaged(_authFilePath)) DeleteCredentialsFile();
                _releasing = true;
                _releaseVersion++;
                _pendingLogin = null;
                var generation = ++_generation;
                _version++;
                return new(this, generation, caller, () =>
                {
                    lock (_lock)
                        if (!_releasing || _generation != generation) IntegrationLease.Refuse("attempt-expired");
                }, () =>
                {
                    lock (_lock) _releasing = false;
                    _admissionGate.Release();
                });
            }
        }
        catch { _admissionGate.Release(); throw; }
    }

    /// <summary>
    /// Removes the login in force. The process signs out even when the file write fails, so a kept file never keeps the
    /// old account collecting until a restart. A sign-out that covers everybody's logins, which are the app's own, the
    /// main administrator's and any with sign-in off, also deletes the kept damaged file, whose owner nobody knows.
    /// </summary>
    public void CompleteIntegrationRelease(IntegrationLease lease, Action<TAuthData>? clear = null)
    {
        lock (_lock)
        {
            ValidateIntegrationLease(lease);
            try
            {
                if (clear is null) ClearAuthData();
                else UpdateAuthData(clear, saveSavedLogin: false);
            }
            catch
            {
                // Forget the login in memory even when the write or delete failed, keeping the owner so other accounts
                // stay refused until the file is removed.
                TAuthData? active = _cachedData;
                if (active is null)
                {
                    try { active = ReadAuth(repair: false); }
                    catch (Exception readEx) when (readEx is IOException or ServiceUnavailableException)
                    {
                        _logger.LogWarning(readEx, "Failed to read {AuthDataLabel} auth data while clearing it in memory", AuthDataLabel);
                    }
                }
                if (active is not null)
                {
                    TAuthData cleared = new TAuthData();
                    MergeCredentials(cleared, active);
                    if (GetOwnerAccountId(active) is { } owner) SetOwnerAccountId(cleared, owner);
                    _cachedData = cleared;
                    _version++;
                }
                throw;
            }
            finally
            {
                ActiveLoginRemoved?.Invoke();
            }

            if (lease.Caller is null or { AuthenticationEnabled: false } or { OwnsInstallation: true })
                DeleteFileIfThere(DamagedCopyPath);
        }
    }

    /// <summary>
    /// True when the loaded data carries a usable credential.
    /// </summary>
    protected abstract bool HasCredentials(TAuthData data);

    /// <summary>
    /// True when at least one secret on disk is still a v1 (ENC:) value, so the file should be
    /// rewritten with the current key. Implementations pass each secret field to
    /// <see cref="SecureStateEncryptionService.NeedsReEncryption"/>. Unencrypted secrets are not
    /// this method's business: <see cref="IsStoredUnencrypted"/> has already discarded that file.
    /// </summary>
    /// <param name="decrypted">
    /// What the decrypt actually produced. A service that keeps going after one secret fails must
    /// refuse the rewrite in that state, because saving would drop the unreadable secret for good
    /// and it may still decrypt on a later start.
    /// </param>
    protected abstract bool NeedsReEncryption(TPersistedAuthData persisted, TAuthData decrypted);

    protected abstract Guid? GetOwnerAccountId(TAuthData data);

    protected abstract Guid? GetOwnerAccountId(TPersistedAuthData persisted);

    protected abstract void SetOwnerAccountId(TAuthData data, Guid accountId);

    private void EnsureDirectoryExists()
    {
        if (!Directory.Exists(_authDirectory))
        {
            Directory.CreateDirectory(_authDirectory);
            _logger.LogInformation("Created {DirectoryName} directory: {Directory}", AuthDirectoryName, _authDirectory);
        }

        SetDirectoryPermissions(_authDirectory);
    }

    private void SetDirectoryPermissions(string directory)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to set Unix file permissions on {DirectoryName} directory", AuthDirectoryName);
        }
    }

    public TAuthData GetAuthData() => ReadAuth(repair: true);

    private TAuthData ReadAuth(bool repair)
    {
        lock (_lock)
        {
            if (_cachedData != null)
            {
                return Snapshot(_cachedData);
            }

            try
            {
                string? json = AtomicFile.ReadIfPresent(_authFilePath);
                if (json is not null)
                {
                    var persisted = JsonSerializer.Deserialize<TPersistedAuthData>(json) ?? new TPersistedAuthData();

                    // A secret written to disk in the clear has to be treated as exposed, so the
                    // whole file goes and the user signs in again, which replaces it with a fresh
                    // one. Checked before decrypting so the reason logged is the real one.
                    if (IsStoredUnencrypted(persisted))
                    {
                        _logger.LogWarning(
                            "{AuthDataLabel} credentials were stored unencrypted - they have been removed, sign in again to store them encrypted.",
                            AuthDataLabel);

                        _cachedData = new TAuthData();
                        if (GetOwnerAccountId(persisted) is { } owner)
                            SetOwnerAccountId(_cachedData, owner);
                        else if (repair) DeleteCredentialsFile();
                        return Snapshot(_cachedData);
                    }

                    var decrypted = DecryptPersisted(persisted);

                    if (decrypted == null)
                    {
                        _cachedData = new TAuthData();
                        if (GetOwnerAccountId(persisted) is { } owner)
                            SetOwnerAccountId(_cachedData, owner);
                        else if (repair) DeleteCredentialsFile();
                        return Snapshot(_cachedData);
                    }

                    _cachedData = decrypted;

                    // A secret still under the v1 key is written back with the current one right
                    // now instead of waiting for some later save that may never come.
                    if (repair && NeedsReEncryption(persisted, decrypted))
                    {
                        ReEncryptCredentialsFile(decrypted);
                    }

                    return Snapshot(decrypted);
                }

                _cachedData = new TAuthData();
                return Snapshot(_cachedData);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or JsonException)
            {
                _logger.LogError(ex, "Failed to load {AuthDataLabel} auth data", AuthDataLabel);
                throw new ServiceUnavailableException(
                    "The saved login could not be read. Check the server logs and the permissions on the data directory.", ex)
                {
                    StageKey = "errors.integration.loginFileUnreadable"
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load {AuthDataLabel} auth data", AuthDataLabel);
                throw;
            }
        }
    }

    /// <summary>
    /// Removes the credentials file. A file that is already gone or locked is logged and otherwise
    /// ignored: the caller has already decided not to hand the stored secret back, so a failed
    /// delete must not throw out of the getter.
    /// </summary>
    private void DeleteCredentialsFile()
    {
        try
        {
            DeleteFileIfThere(RenewalSpacePath);
            File.Delete(_authFilePath);
            _logger.LogInformation("Deleted invalid {AuthDataLabel} auth file", AuthDataLabel);
        }
        catch (Exception deleteEx)
        {
            _logger.LogWarning(deleteEx, "Failed to delete invalid {AuthDataLabel} auth file", AuthDataLabel);
        }
    }

    /// <summary>
    /// True when the file is there and its text cannot be read as a login. A file the app may not open is not
    /// damaged: its login is back once the rights are corrected, and the read that follows names the reason.
    /// </summary>
    private static bool IsDamaged(string path)
    {
        try
        {
            string? json = AtomicFile.ReadIfPresent(path);
            if (json is not null) JsonSerializer.Deserialize<TPersistedAuthData>(json);
            return false;
        }
        catch (JsonException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // 64 KB of random bytes reserves space ahead of the renewal request: the encrypted login is a few KB, and
    // random bytes still take disk space on file systems that compress zeros.
    private const int ReservedBytes = 64 * 1024;

    private string DamagedCopyPath => _authFilePath + ".damaged";

    private string RenewalSpacePath => _authFilePath + ".renewal";

    private FileStream ReserveRenewalSpace()
    {
        EnsureDirectoryExists();
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (OperatingSystem.IsLinux())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var stream = new FileStream(RenewalSpacePath, options);
        try
        {
            byte[] filler = new byte[ReservedBytes];
            RandomNumberGenerator.Fill(filler);
            stream.Write(filler);
            stream.Flush(true);
            if (OperatingSystem.IsLinux())
            {
                try
                {
                    File.SetUnixFileMode(RenewalSpacePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to set Unix file permissions on {AuthDataLabel} renewal file", AuthDataLabel);
                }
            }

            return stream;
        }
        catch
        {
            stream.Dispose();
            try
            {
                DeleteFileIfThere(RenewalSpacePath);
            }
            catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
            {
                // The caller gets the reservation's own error, not this one.
            }
            throw;
        }
    }

    /// <summary>
    /// Keeps the damaged text beside the credentials file before a save replaces that file.
    /// </summary>
    private void KeepDamagedCopy()
    {
        string copy = DamagedCopyPath;
        File.Copy(_authFilePath, copy, overwrite: true);
        _logger.LogWarning("Kept a copy of the damaged {AuthDataLabel} login file at {Copy}", AuthDataLabel, copy);
    }

    /// <summary>
    /// Rewrites the credentials file so secrets kept under the v1 key end up encrypted with the
    /// current one. The write goes to a temp file and is moved into place, so a failure leaves the
    /// existing file untouched and still readable, and the caller keeps the credentials it just
    /// decrypted. The next process start tries again.
    /// </summary>
    private void ReEncryptCredentialsFile(TAuthData data)
    {
        try
        {
            SaveAuthData(data);
            _logger.LogInformation("Re-encrypted the {AuthDataLabel} credentials file with the current key", AuthDataLabel);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to re-encrypt the {AuthDataLabel} credentials file - the existing file is unchanged and still usable",
                AuthDataLabel);
        }
    }

    public void SaveAuthData(TAuthData data, bool saveSavedLogin = true)
    {
        lock (_lock)
        {
            EnsureDirectoryExists();

            data = Snapshot(data);
            if (saveSavedLogin && _cachedData is null)
            {
                // The save below replaces a damaged file in one step, so a save that fails leaves it, and only the
                // main administrator may sign in.
                if (IsDamaged(_authFilePath)) KeepDamagedCopy();
                else if (AtomicFile.ReadIfPresent(_authFilePath) is not null) GetAuthData();
            }
            if (saveSavedLogin && _cachedData is not null) MergeCredentials(data, _cachedData);
            SaveFile(_authFilePath, data);
            _cachedData = data;
            if (saveSavedLogin) _version++;
            if (saveSavedLogin && GetOwnerAccountId(data) is { } accountId && HasCredentials(data))
            {
                try { SaveSavedLogin(accountId, data); }
                catch (Exception ex)
                {
                    // The main file holds the login, so the save is done. The older copy goes, or it could bring back an
                    // old login after a sign-out.
                    _logger.LogError(ex, "Active {AuthDataLabel} credentials were saved, but the account's saved copy could not be updated", AuthDataLabel);
                    try { ClearSavedLogin(accountId); }
                    catch (Exception clearEx) when (clearEx is IOException or UnauthorizedAccessException)
                    {
                        // The main file already holds the login, so a copy that cannot be removed or marked must not turn the save into a failure.
                        _logger.LogError(clearEx, "The older saved {AuthDataLabel} login could not be cleared or marked as replaced", AuthDataLabel);
                    }
                }
            }
        }
    }

    public TAuthData GetSavedLogin(Guid accountId)
    {
        lock (_lock)
        {
            var path = GetSavedLoginPath(accountId);
            try
            {
                if (_savedLogins.TryGetValue(accountId, out var cached))
                {
                    var cachedLogin = DecryptSavedLogin(cached);
                    if (cachedLogin is not null && GetOwnerAccountId(cachedLogin) == accountId)
                    {
                        return cachedLogin;
                    }

                    DeleteSavedLoginFile(path);
                    _savedLogins.Remove(accountId);
                    return new TAuthData();
                }

                if (!File.Exists(path) || File.Exists(GetReplacedMarkerPath(accountId)))
                {
                    return new TAuthData();
                }

                var json = File.ReadAllText(path);
                var persisted = JsonSerializer.Deserialize<TPersistedAuthData>(json) ?? new TPersistedAuthData();
                if (GetOwnerAccountId(persisted) != accountId)
                {
                    _logger.LogWarning(
                        "Refused {AuthDataLabel} saved login whose owner did not match its account file",
                        AuthDataLabel);
                    return new TAuthData();
                }

                if (IsSavedUnencrypted(persisted))
                {
                    DeleteSavedLoginFile(path);
                    return new TAuthData();
                }

                var decrypted = DecryptSavedLogin(persisted);
                if (decrypted is null || GetOwnerAccountId(decrypted) != accountId)
                {
                    DeleteSavedLoginFile(path);
                    return new TAuthData();
                }

                if (NeedsSavedReEncryption(persisted, decrypted))
                {
                    try
                    {
                        persisted = SaveFile(path, decrypted, savedLogin: true);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Failed to re-encrypt the saved {AuthDataLabel} login - the existing file is unchanged and still usable",
                            AuthDataLabel);
                    }
                }

                _savedLogins[accountId] = persisted;
                return decrypted;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load saved {AuthDataLabel} login", AuthDataLabel);
                return new TAuthData();
            }
        }
    }

    public void SaveSavedLogin(Guid accountId, TAuthData data)
    {
        lock (_lock)
        {
            data = Snapshot(data);
            SetOwnerAccountId(data, accountId);
            _savedLogins[accountId] = SaveFile(GetSavedLoginPath(accountId), data, savedLogin: true);
            DeleteFile(GetReplacedMarkerPath(accountId));
        }
    }

    public bool HasSavedLogin(Guid accountId) => HasCredentials(GetSavedLogin(accountId));

    /// <summary>
    /// Drops the account's saved copy. A copy whose folder refuses the delete is marked as replaced instead, so it is not
    /// read again, also after a restart. Throws when the mark is refused too.
    /// </summary>
    public void ClearSavedLogin(Guid accountId)
    {
        lock (_lock)
        {
            _savedLogins.Remove(accountId);
            try
            {
                DeleteFileIfThere(GetSavedLoginPath(accountId));
                // Left by a save that was cut off
                DeleteFileIfThere(GetSavedLoginPath(accountId) + ".tmp");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "The account's saved {AuthDataLabel} login could not be deleted, so it is marked as replaced", AuthDataLabel);
                File.WriteAllBytes(GetReplacedMarkerPath(accountId), []);
            }
        }
    }

    public void InvalidateAuthData()
    {
        lock (_lock)
        {
            // The owner's copy is this login or an older one. It goes first: without the login in force nothing names its owner.
            if (GetOwnerAccountId(GetAuthData()) is { } accountId) ClearSavedLogin(accountId);
            ClearAuthData();
        }
    }

    private string SavedLoginsFolder => Path.Combine(_authDirectory, "saved");

    private string GetSavedLoginPath(Guid accountId)
        => Path.Combine(SavedLoginsFolder, $"{accountId:N}.json");

    /// <summary>An empty file outside the folder of the copies, which is the folder that refused the delete.</summary>
    private string GetReplacedMarkerPath(Guid accountId)
        => Path.Combine(_authDirectory, $"{accountId:N}.replaced");

    /// <summary>
    /// Removes the logins these accounts stored and ends a sign-in they have open. Without
    /// <paramref name="accountIds"/> it removes every account's: every saved copy, also one of an account the database
    /// does not hold, and the damaged files, whose owner nobody knows.
    /// </summary>
    public Task ClearAccountLoginsAsync(IReadOnlySet<Guid>? accountIds, CancellationToken cancellationToken)
        => ClearAccountLoginsAsync(accountIds, accountsGone: false, cancellationToken);

    /// <summary>
    /// With <paramref name="accountsGone"/> the accounts are deleted already, so a file that cannot be removed does not
    /// keep the login in use: the app forgets it, and the next start tries the file again. Before the delete a clear that
    /// fails leaves the login in use, because the account stays.
    /// </summary>
    public async Task ClearAccountLoginsAsync(
        IReadOnlySet<Guid>? accountIds, bool accountsGone, CancellationToken cancellationToken)
    {
        if (accountIds is { Count: 0 }) return;
        bool activeLoginRemoved = false;
        IntegrationLogin? droppedLogin = null;
        await _admissionGate.WaitAsync(cancellationToken);
        try
        {
            lock (_lock)
            {
                // Ended before the files, or a file that cannot be removed would let it save its login afterwards.
                if (_pendingLogin?.AccountId is { } pendingAccount && Clears(pendingAccount))
                {
                    droppedLogin = _pendingLogin;
                    _pendingLogin = null;
                    _generation++;
                }

                if (accountIds is null)
                {
                    foreach (string file in FilesIn(SavedLoginsFolder, "*")
                        .Concat(FilesIn(_authDirectory, "*.replaced"))
                        .Append(DamagedCopyPath)
                        .Append(RenewalSpacePath)
                        .Append(_authFilePath + ".tmp"))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        DeleteFileIfThere(file);
                    }
                    _savedLogins.Clear();
                }
                else
                {
                    foreach (Guid accountId in accountIds.Order())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string path = GetSavedLoginPath(accountId);
                        foreach (string file in new[] { path, path + ".tmp", GetReplacedMarkerPath(accountId) })
                        {
                            DeleteFileIfThere(file);
                        }
                        _savedLogins.Remove(accountId);
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                TPersistedAuthData? persisted = null;
                try { persisted = ReadFile(_authFilePath); }
                catch (JsonException) when (IsDamaged(_authFilePath))
                {
                    // No sign-in can come from a damaged file, so after the delete of single accounts it stays for the
                    // main administrator to replace.
                    if (accountIds is null) DeleteFileIfThere(_authFilePath);
                }
                TPersistedAuthData? scratch = null;
                try { scratch = ReadFile(_authFilePath + ".tmp"); }
                catch (JsonException) when (IsDamaged(_authFilePath + ".tmp"))
                {
                    // Left by a save that was cut off, as on a full disk; the credentials file itself was not touched.
                    DeleteFile(_authFilePath + ".tmp");
                }
                if (scratch is not null && GetOwnerAccountId(scratch) is { } scratchOwner && Clears(scratchOwner))
                    DeleteFile(_authFilePath + ".tmp");

                if (persisted is not null && GetOwnerAccountId(persisted) is { } owner && Clears(owner))
                {
                    var retained = ClearStoredLogin(persisted);
                    if (retained is null)
                    {
                        DeleteFileIfThere(RenewalSpacePath);
                        DeleteFile(_authFilePath);
                    }
                    else
                    {
                        if (scratch is not null
                            && (GetOwnerAccountId(scratch) is not { } pendingOwner || !Clears(pendingOwner))
                            && JsonSerializer.Serialize(scratch) != JsonSerializer.Serialize(retained))
                            throw new IOException("Authentication scratch file belongs to a preserved login; resolve it before retrying the account reset.");
                        DeleteFileIfThere(RenewalSpacePath);
                        WriteFile(_authFilePath, retained);
                    }
                    _cachedData = null;
                    _version++;
                    _releaseVersion++;
                    activeLoginRemoved = true;
                }
                else if (_cachedData is not null && GetOwnerAccountId(_cachedData) is { } cachedOwner && Clears(cachedOwner))
                {
                    _cachedData = null;
                    _version++;
                    _releaseVersion++;
                    activeLoginRemoved = true;
                }

                if (activeLoginRemoved) ActiveLoginRemoved?.Invoke();
            }
        }
        catch when (accountsGone)
        {
            lock (_lock)
            {
                TAuthData active = ReadAuth(repair: false);
                if (GetOwnerAccountId(active) is { } goneOwner && Clears(goneOwner))
                {
                    // An empty record and not null, or the next read would load the login from the file again.
                    _cachedData = new TAuthData();
                    MergeCredentials(_cachedData, active);
                    _version++;
                    _releaseVersion++;
                    activeLoginRemoved = true;
                    ActiveLoginRemoved?.Invoke();
                }
            }
            throw;
        }
        finally
        {
            try
            {
                if (droppedLogin is not null)
                {
                    try
                    {
                        PendingLoginDropped?.Invoke(droppedLogin);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to cancel the dropped {AuthDataLabel} sign-in {AttemptId}",
                            AuthDataLabel, droppedLogin.AttemptId);
                    }
                }
            }
            finally
            {
                _admissionGate.Release();
            }
            if (activeLoginRemoved) ActiveLoginRemovalEnded?.Invoke();
        }

        bool Clears(Guid accountId) => accountIds is null || accountIds.Contains(accountId);
    }

    /// <summary>
    /// Removes the logins whose account is not among <paramref name="existingAccountIds"/>, left by a delete that could not
    /// remove their files. A login without an owner stays.
    /// </summary>
    public async Task ClearMissingAccountLoginsAsync(IReadOnlySet<Guid> existingAccountIds, CancellationToken cancellationToken)
    {
        var owners = new HashSet<Guid>();
        lock (_lock)
        {
            // Read one by one: a folder of the copies that cannot be listed must not keep the active login in use.
            try
            {
                if (ReadFile(_authFilePath) is { } persisted && GetOwnerAccountId(persisted) is { } owner) owners.Add(owner);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogError(ex, "The owner of the stored {AuthDataLabel} login could not be read", AuthDataLabel);
            }
            try
            {
                foreach (string file in FilesIn(SavedLoginsFolder, "*.json"))
                {
                    if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out Guid accountId)) owners.Add(accountId);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "The accounts' saved {AuthDataLabel} logins could not be listed", AuthDataLabel);
            }
        }

        owners.ExceptWith(existingAccountIds);
        await ClearAccountLoginsAsync(owners, accountsGone: true, cancellationToken);
    }

    private static string[] FilesIn(string folder, string pattern)
    {
        // Not asked with Directory.Exists first: it answers false for a folder the app may not enter.
        try { return Directory.GetFiles(folder, pattern); }
        catch (DirectoryNotFoundException) { return []; }
    }

    protected virtual TPersistedAuthData? ClearStoredLogin(TPersistedAuthData persisted) => null;

    protected virtual TPersistedAuthData? ReadFile(string path)
    {
        string? json = AtomicFile.ReadIfPresent(path);
        if (json is null) return null;
        TPersistedAuthData persisted = JsonSerializer.Deserialize<TPersistedAuthData>(json)
            ?? throw new JsonException("Authentication file contains a null record.");
        if (GetOwnerAccountId(persisted) == Guid.Empty)
            throw new JsonException("Authentication file contains an empty owner identifier.");
        return persisted;
    }

    protected virtual TPersistedAuthData SaveFile(string path, TAuthData data, bool savedLogin = false)
    {
        var persisted = savedLogin ? EncryptSavedLogin(data) : EncryptForStorage(data);
        WriteFile(path, persisted);
        return persisted;
    }

    protected virtual void WriteFile(string path, TPersistedAuthData persisted)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("Authentication file has no parent directory");
        Directory.CreateDirectory(directory);
        SetDirectoryPermissions(directory);

        var json = JsonSerializer.Serialize(persisted, new JsonSerializerOptions { WriteIndented = true });
        if (_renewalSpace is { } reserved && path == _authFilePath)
        {
            // Clear once consumed so a nested save cannot reuse the moved stream.
            _renewalSpace = null;
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            try
            {
                reserved.Position = 0;
                reserved.Write(bytes);
                reserved.SetLength(bytes.Length);
                reserved.Flush(true);
                reserved.Dispose();
                File.Move(RenewalSpacePath, path, true);
            }
            catch
            {
                reserved.Dispose();
                try
                {
                    File.Delete(RenewalSpacePath);
                }
                catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                {
                    // The caller gets the write's own error, not this one.
                }
                throw;
            }
        }
        else
        {
            var tempFile = path + ".tmp";
            try
            {
                File.WriteAllText(tempFile, json);
                using (FileStream fs = File.OpenWrite(tempFile))
                {
                    fs.Flush(true);
                }

                File.Move(tempFile, path, true);
            }
            catch
            {
                try
                {
                    File.Delete(tempFile);
                }
                catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                {
                    // The caller gets the write's own error, not this one.
                }
                throw;
            }
        }
        if (OperatingSystem.IsLinux())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to set Unix file permissions on {AuthDataLabel} auth file", AuthDataLabel);
            }
        }

    }

    private void DeleteSavedLoginFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete invalid {AuthDataLabel} saved login", AuthDataLabel);
        }
    }

    public void UpdateAuthData(Action<TAuthData> updater, bool saveSavedLogin = true, long? expectedReleaseVersion = null)
    {
        lock (_lock)
        {
            if (expectedReleaseVersion is { } expected && (expected != _releaseVersion || _releasing))
                IntegrationLease.Refuse("release-in-progress");
            var data = GetAuthData();
            updater(data);
            SaveAuthData(data, saveSavedLogin);
        }
    }

    /// <summary>
    /// Replaces a damaged credentials file with an empty one that belongs to <paramref name="ownerAccountId"/>, so a value
    /// saved beside the login does not let another account sign in.
    /// </summary>
    protected void ReplaceDamagedFile(Guid? ownerAccountId)
    {
        if (_cachedData is not null || !IsDamaged(_authFilePath)) return;
        KeepDamagedCopy();
        TAuthData started = new();
        if (ownerAccountId is { } owner) SetOwnerAccountId(started, owner);
        SaveAuthData(started, saveSavedLogin: false);
    }

    public void ClearAuthData()
    {
        lock (_lock)
        {
            _generation++;
            _pendingLogin = null;
            _releaseVersion++;
            try
            {
                // Left by a save that was cut off; it can hold the login too
                DeleteFileIfThere(_authFilePath + ".tmp");
                DeleteFileIfThere(RenewalSpacePath);
                DeleteFileIfThere(_authFilePath);

                _cachedData = new TAuthData();
                _version++;
                _logger.LogInformation("Cleared {AuthDataLabel} authentication data", AuthDataLabel);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to clear {AuthDataLabel} auth data", AuthDataLabel);
                throw;
            }
        }
    }

    public bool HasSavedCredentials()
    {
        try
        {
            if (!File.Exists(_authFilePath))
                return false;

            return ReadHasSavedCredentials();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// <see cref="HasSavedCredentials"/> for a caller that has to tell a login it cannot read from none: the read error
    /// comes through. A missing file reads as no login.
    /// </summary>
    public bool ReadHasSavedCredentials() => HasCredentials(GetAuthData());

    public string GetCredentialsFilePath() => _authFilePath;

    public string GetAuthDirectory() => _authDirectory;

    // Not asked with File.Exists first: it answers false for a folder the app may not enter, and the sign-out would be
    // reported as done while the login stays on the disk.
    private void DeleteFileIfThere(string path)
    {
        try { DeleteFile(path); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    protected virtual void DeleteFile(string path) => File.Delete(path);
}
