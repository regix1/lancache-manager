// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace LancacheManager.Security;

public class SessionService
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ApiKeyService _apiKeyService;
    private readonly ILogger<SessionService> _logger;
    private readonly StateService _stateService;
    private readonly ISignalRNotificationService _signalR;
    private readonly IConfiguration _configuration;
    private readonly ConnectionTrackingService? _connectionTrackingService;

    // Optional (like ServiceScheduleRegistry's _tracker) so unit tests that construct the service
    // directly keep compiling; at runtime DI always supplies the singleton. Each session create/revoke/
    // delete mirrors the session's presence into the unified activity registry so the Active Sessions
    // status dots read the one ActivityUpdated event.
    private readonly IActivityRegistry? _activityRegistry;

    // Optional for the same reason as _activityRegistry: unit tests construct this service directly and
    // do not all care about the guest defaults. At runtime DI always supplies the singleton.
    private readonly UserPreferencesService? _userPreferences;

    // Optional so unit tests constructing SessionService directly keep compiling; DI supplies all three services.
    private readonly IEnumerable<ISessionLoginCanceler>? _sessionLogins;

    private const string CookieName = "LancacheManager.Session";
    // Admin sessions effectively never expire - a far-future ExpiresAtUtc keeps the
    // session valid for the life of the installation and lets the UI render "Never"
    // for any timestamp >= AdminNeverExpiresYear.
    private static readonly DateTime _adminNeverExpiresUtc = new(2099, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    // Process-wide cache of the single admin session minted while authentication is disabled.
    // SessionService is registered scoped, so these MUST be static to survive across requests.
    // Reusing one session (instead of minting per anonymous request) prevents unbounded
    // UserSessions growth from cookie-less callers repeatedly hitting the anonymous
    // /api/auth/status endpoint (OWASP: do not create needless sessions for anonymous users).
    private static (Guid SessionId, string RawToken)? _authDisabledAdminSession;
    private static readonly SemaphoreSlim _authDisabledAdminLock = new(1, 1);

    // Process-wide cache of the single session every X-Api-Key caller runs as, static for the same reason
    // as the pair above, and stored as AppState.ApiKeySessionId so a restart uses the same session. Only
    // the id is kept: the key authenticates each request on its own, so nothing asks this session for a
    // token and no copy of one is left behind.
    private static Guid? _apiKeySession;
    private static readonly SemaphoreSlim _apiKeySessionLock = new(1, 1);

    // While the database cannot be reached, every request that resolves a shared session - a cookie-less
    // one while authentication is disabled, or one carrying only the key - repeats the same failing
    // read/create and the same error line. One outage then costs a database round trip per request and
    // fills the log with copies of a single fault. The first failure is still reported in full; the ones
    // inside the next few seconds are refused before the database is touched. The gate is cleared by the
    // first attempt after it rather than by a timer, so the service comes back on its own once the
    // database does.
    private static readonly TimeSpan _sharedSessionRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _tokenRenewalPeriod = TimeSpan.FromHours(1);
    private static readonly TimeSpan _previousTokenCap = TimeSpan.FromDays(30);
    private static readonly TimeSpan _previousTokenOverlap = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _unknownTokenWarningHoldOff = TimeSpan.FromSeconds(5);
    private static DateTime _authDisabledRetryAfterUtc = DateTime.MinValue;
    private static DateTime _apiKeySessionRetryAfterUtc = DateTime.MinValue;
    // Keyed by logger so production shares one singleton DI entry while isolated test loggers stay independent.
    private static readonly ConditionalWeakTable<ILogger<SessionService>, StrongBox<DateTime>> _unknownTokenWarningAfterUtc = new();
    // Scoped to one HTTP request so routes that validate the cookie again after the handler write one Warning.
    private string? _lastRefusedTokenHash;

    public SessionService(
        IDbContextFactory<AppDbContext> dbContextFactory,
        ApiKeyService apiKeyService,
        ILogger<SessionService> logger,
        StateService stateService,
        ISignalRNotificationService signalR,
        IConfiguration configuration,
        IActivityRegistry? activityRegistry = null,
        UserPreferencesService? userPreferences = null,
        ConnectionTrackingService? connectionTrackingService = null,
        IEnumerable<ISessionLoginCanceler>? sessionLogins = null)
    {
        _dbContextFactory = dbContextFactory;
        _apiKeyService = apiKeyService;
        _logger = logger;
        _stateService = stateService;
        _signalR = signalR;
        _configuration = configuration;
        _activityRegistry = activityRegistry;
        _userPreferences = userPreferences;
        _connectionTrackingService = connectionTrackingService;
        _sessionLogins = sessionLogins;
    }

    // Marks a session present or absent in the unified activity registry. Best-effort: the registry
    // swallows its own broadcast failures, so a presence update never disrupts the session operation.
    private Task ReportSessionPresenceAsync(Guid sessionId, bool present, SessionAudience? audience = null)
    {
        if (_activityRegistry is null)
        {
            return Task.CompletedTask;
        }

        return _activityRegistry.ReportAsync(
            ActivityDomains.UserSession, sessionId.ToString(), ActivityAspects.Present, present, audience: audience);
    }

    /// <summary>
    /// Creates the session a sign-in runs on, after checking the API key.
    /// </summary>
    /// <param name="apiKey">The installation's API key. Checked with the existing constant-time compare.</param>
    /// <param name="httpContext">The request the session is created for.</param>
    /// <param name="account">
    /// The account that signed in, whose id and role the session row carries. Null for a caller that
    /// proved only the key and has no account: the three existing session shapes that work that way -
    /// a guest, an <c>X-Api-Key</c> caller and the session used while authentication is disabled - all
    /// leave it null and stay administrators.
    /// </param>
    public async Task<(string RawToken, UserSession Session)?> CreateAdminSessionAsync(
        string apiKey, HttpContext httpContext, UserAccount? account = null)
    {
        if (!_apiKeyService.ValidateApiKey(apiKey))
        {
            return null;
        }

        var (rawToken, session) = await PersistAdminSessionAsync(
            httpContext, account, account is null ? null : SignInMethod.Password);

        _logger.LogInformation("Created admin session {SessionId} for IP {IP}", session.Id, session.IpAddress);
        return (rawToken, session);
    }

    public Task<(string RawToken, UserSession Session)> CreateAccountSessionAsync(
        HttpContext httpContext, UserAccount account, SignInMethod method = SignInMethod.Password)
        => PersistAdminSessionAsync(httpContext, account, method);

    /// <summary>
    /// Writes one admin session row and reports its presence. The three callers differ only in what they
    /// log and what they cache afterwards, so the row is built in one place: the session carries the
    /// never-expires sentinel and stores the hash of a freshly generated token.
    ///
    /// An account is what decides the session's role and the account it belongs to. Without one the
    /// session is an administrator with no account behind it, which is what the two shared sessions and
    /// the key-only sign-in are.
    /// </summary>
    private async Task<(string RawToken, UserSession Session)> PersistAdminSessionAsync(
        HttpContext httpContext, UserAccount? account = null, SignInMethod? method = null)
    {
        var (rawToken, tokenHash) = GenerateSessionToken();

        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            SessionTokenHash = tokenHash,
            SessionType = account?.Role ?? SessionType.Admin,
            AccountId = account?.Id,
            IpAddress = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            UserAgent = httpContext.Request.Headers.UserAgent.ToString(),
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = _adminNeverExpiresUtc,
            LastSeenAtUtc = DateTime.UtcNow,
            IsRevoked = false,
            SignInMethod = method,
            TokenRenewalDueAtUtc = DateTime.UtcNow + _tokenRenewalPeriod
        };

        using var context = _dbContextFactory.CreateDbContext();
        context.UserSessions.Add(session);
        await context.SaveChangesAsync();

        var audience = new SessionAudience(
            session.Id,
            MainAdminOnly: account?.IsMainAdmin == true,
            OwnGroup: false,
            UserAccountId: session.SessionType == SessionType.User ? account?.Id : null);
        await ReportSessionPresenceAsync(session.Id, true, audience);
        return (rawToken, session);
    }

    /// <summary>
    /// True when the saved access mode requires sign-in. Before access setup is completed,
    /// the legacy configuration supplies the initial choice. Unauthenticated access uses a
    /// shared management session but never establishes primary-administrator ownership.
    /// </summary>
    public bool IsAuthenticationEnabled()
    {
        // The same rule as AccessService.GetMode: an environment mode wins, and an external
        // sign-in mode that falls back still requires sign-in.
        if (SignInEnvironment.ReadMode(_configuration) is { } environmentMode)
        {
            return environmentMode != AccountMode.Unauthenticated;
        }

        var access = _stateService?.GetState().Access;
        if (access?.SetupVersion >= AccessSettings.RequiredSetupVersion && access.Mode.HasValue)
        {
            return access.Mode.Value != AccountMode.Unauthenticated;
        }

        return _configuration.GetValue<bool>("Security:EnableAuthentication", true);
    }

    /// <summary>
    /// True when a session can perform full management work in the current access mode. Real account
    /// holders keep that access across mode changes; the exact shared session has it only while the
    /// installation is deliberately unauthenticated.
    /// </summary>
    public bool CanManage(UserSession session)
        => !session.IsRevoked
            && session.ExpiresAtUtc > DateTime.UtcNow
            && (session.AccountId is not null && session.SessionType.IsAccountHolder()
                || !IsAuthenticationEnabled()
                    && session.SessionType == SessionType.Admin
                    && IsSharedAdminSession(session.Id));

    /// <summary>
    /// True for the one session every caller shares while authentication is off. The stored id and the
    /// cached one are both checked: the cache is set before the id is saved, so a failed state write
    /// leaves the session handed out under the cached id only.
    /// </summary>
    public bool IsSharedAdminSession(Guid sessionId)
        => _stateService.GetSharedAdminSessionId() == sessionId
            || _authDisabledAdminSession?.SessionId == sessionId;

    /// <summary>
    /// Retires the one shared unauthenticated management session after a secure mode has been saved.
    /// Account-backed sessions are never selected by this path and remain signed in. Returns the retired
    /// session's id, or null when none was stored. The caller stops that session's prefill after this
    /// returns, outside the lock every request waits on while authentication is off.
    /// </summary>
    public async Task<Guid?> RetireSharedAdminSessionAsync()
    {
        await _authDisabledAdminLock.WaitAsync();
        try
        {
            Guid? sessionId = null;
            try
            {
                sessionId = _stateService.GetSharedAdminSessionId();
                _authDisabledAdminSession = null;
                if (sessionId is null)
                {
                    return null;
                }

                _connectionTrackingService?.DisconnectSession(sessionId.Value);

                try
                {
                    _stateService.SetSharedAdminSessionId(null);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not clear the shared management session pointer");
                }

                try
                {
                    await RevokeSessionAsync(sessionId.Value);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not revoke shared management session {SessionId}", sessionId);
                }
            }
            catch (Exception ex)
            {
                // Access settings are already durably secure. Cleanup is best-effort and must never
                // make the successful caller compensate a newly promoted owner account.
                _logger.LogWarning(ex, "Could not retire the shared management session");
            }
            return sessionId;
        }
        finally
        {
            _authDisabledAdminLock.Release();
        }
    }

    /// <summary>
    /// Returns the shared admin session used by unauthenticated access, creating it once on first
    /// use. It does not require sign-in credentials and has no account or owner identity.
    /// This exists so that session-scoped surfaces
    /// (SignalR download + prefill-daemon hubs, user preferences, prefill access) have a real session
    /// and cookie to work with under disabled auth, instead of silently failing because the frontend
    /// is told it is an admin while holding no actual credential.
    ///
    /// One session is reused for all anonymous callers (rather than minting per request) so a
    /// cookie-less client cannot flood the UserSessions table. The cached session is revalidated
    /// against the database on every call, so an admin revoking it simply triggers a fresh one.
    ///
    /// Returns null when the database could not answer, so the caller carries on unauthenticated
    /// instead of failing outright. Repeated attempts inside <see cref="_sharedSessionRetryDelay"/> of a
    /// failure are refused without touching the database.
    /// </summary>
    public async Task<(string RawToken, UserSession Session)?> GetOrCreateAuthDisabledAdminSessionAsync(HttpContext httpContext)
    {
        // Defense in depth: never hand out an admin session while authentication is enabled,
        // regardless of caller. The only caller already gates on this, but this guarantees a future
        // caller cannot accidentally turn an auth-disabled helper into an authentication bypass.
        if (IsAuthenticationEnabled())
        {
            throw new InvalidOperationException(
                "GetOrCreateAuthDisabledAdminSessionAsync called while authentication is enabled.");
        }

        // Every database attempt is serialized. In particular, a request that passed the hold-off before
        // waiting must check it again after the request ahead of it records a failure. Keeping the failure
        // write inside this lock makes that handoff deterministic: the next waiter observes the hold-off
        // before it can repeat the same database call.
        await _authDisabledAdminLock.WaitAsync();
        try
        {
            var heldOffUntil = _authDisabledRetryAfterUtc;
            if (DateTime.UtcNow < heldOffUntil)
            {
                _logger.LogDebug(
                    "Skipped the shared auth-disabled session: the last attempt failed and the next one is not due until {RetryAt}",
                    heldOffUntil);
                return null;
            }

            try
            {
                var reused = await TryReuseAuthDisabledAdminSessionAsync();
                if (reused != null)
                {
                    _authDisabledRetryAfterUtc = DateTime.MinValue;
                    return reused.Value;
                }

                // The cache above is process memory, so the first request after a restart always misses
                // it. Falling straight through to a new session orphaned the clock and guest
                // refresh-rate preferences, which hang off the session id, and the header reset on every
                // restart. The id is kept in state.json on the data volume; the token is not, so the
                // stored session is adopted by issuing it a fresh one.
                var readopted = await TryReadoptStoredAdminSessionAsync();
                if (readopted != null)
                {
                    _authDisabledAdminSession = (readopted.Value.Session.Id, readopted.Value.RawToken);
                    _authDisabledRetryAfterUtc = DateTime.MinValue;
                    _logger.LogInformation(
                        "Reusing the stored auth-disabled admin session {SessionId} with a fresh token",
                        readopted.Value.Session.Id);
                    return readopted.Value;
                }

                // Read before the pointer is overwritten below: whoever it names is about to become
                // unreachable, and the row has to be retired with it.
                var replacedSessionId = _stateService.GetSharedAdminSessionId();

                var (rawToken, session) = await PersistAdminSessionAsync(httpContext);

                _authDisabledAdminSession = (session.Id, rawToken);
                _stateService.SetSharedAdminSessionId(session.Id);
                _authDisabledRetryAfterUtc = DateTime.MinValue;

                // The row the pointer used to name can never be presented again: its token lived only
                // in the memory of a process that has gone. These sessions are minted to expire in
                // 2099 and the active list hides only revoked or expired rows, so left alone each
                // replacement adds a permanent entry that reads as another person signed in. Revoked
                // here rather than through RetireSharedAdminSessionAsync, which takes the lock this
                // method is already holding. Best effort: the caller needs its session either way.
                if (replacedSessionId is not null && replacedSessionId != session.Id)
                {
                    try
                    {
                        await RevokeSessionAsync(replacedSessionId.Value);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Could not revoke the shared management session {SessionId} that was just replaced",
                            replacedSessionId);
                    }
                }
                _logger.LogInformation(
                    "Created shared unauthenticated management session {SessionId}",
                    session.Id);
                return (rawToken, session);
            }
            catch (Exception ex)
            {
                // Deliberately catching everything: nothing in the stack tells a server that cannot be
                // reached apart from any other provider fault, and every one of them leaves this request
                // with no session either way. The first report carries the exception in full so the cause
                // is not lost; the ones held off behind it say only that they were skipped.
                var retryAt = DateTime.UtcNow + _sharedSessionRetryDelay;
                _authDisabledRetryAfterUtc = retryAt;
                _logger.LogError(
                    ex,
                    "Could not resolve the shared session used while authentication is disabled; the next attempt is held off until {RetryAt}",
                    retryAt);
                return null;
            }
        }
        finally
        {
            _authDisabledAdminLock.Release();
        }
    }

    /// <summary>
    /// Keeps the cached shared auth-disabled token equal to the one now stored. Callers holding no cookie
    /// are handed this cached token, so leaving the rotated-away token here means they authenticate only
    /// until 30 seconds after the browser that received the new token first presents it and are rejected
    /// from then on.
    /// </summary>
    private static async Task ReplaceAuthDisabledAdminTokenAsync(Guid sessionId, string rawToken)
    {
        if (_authDisabledAdminSession?.SessionId != sessionId)
        {
            return;
        }

        await _authDisabledAdminLock.WaitAsync();
        try
        {
            // Re-check under the lock: the cached session can be replaced wholesale while this waits,
            // and that newer session's token must not be overwritten with this rotation's.
            if (_authDisabledAdminSession?.SessionId == sessionId)
            {
                _authDisabledAdminSession = (sessionId, rawToken);
            }
        }
        finally
        {
            _authDisabledAdminLock.Release();
        }
    }

    /// <summary>
    /// Adopts the shared session recorded in state.json, issuing it a fresh token, so preferences keyed
    /// on its id survive a restart. Returns null when no id is stored or the row is gone, revoked or
    /// expired, which sends the caller on to create a new session.
    /// </summary>
    private async Task<(string RawToken, UserSession Session)?> TryReadoptStoredAdminSessionAsync()
    {
        var storedId = _stateService.GetSharedAdminSessionId();
        if (storedId is not { } sessionId)
        {
            return null;
        }

        var session = await GetLiveSessionAsync(sessionId);
        if (session == null)
        {
            return null;
        }

        // The previous process held the only copy of this session's raw token, so a new one is minted
        // rather than recovered. No grace window is set: nothing can still be presenting the old token
        // once the process that handed it out is gone.
        var (rawToken, tokenHash) = GenerateSessionToken();

        using var context = _dbContextFactory.CreateDbContext();
        var persistedSession = await context.UserSessions.FindAsync(sessionId);
        if (persistedSession == null)
        {
            return null;
        }

        var tokenRenewalDueAtUtc = DateTime.UtcNow + _tokenRenewalPeriod;
        persistedSession.SessionTokenHash = tokenHash;
        persistedSession.PreviousSessionTokenHash = null;
        persistedSession.PreviousTokenValidUntilUtc = null;
        persistedSession.TokenRenewalDueAtUtc = tokenRenewalDueAtUtc;
        persistedSession.LastSeenAtUtc = DateTime.UtcNow;
        await context.SaveChangesAsync();

        session.SessionTokenHash = tokenHash;
        session.PreviousSessionTokenHash = null;
        session.PreviousTokenValidUntilUtc = null;
        session.TokenRenewalDueAtUtc = tokenRenewalDueAtUtc;

        var audience = new SessionAudience(
            sessionId,
            MainAdminOnly: persistedSession.AccountId is { } accountId
                && await MainAdminVisibility.OwnsInstallationAsync(context, accountId),
            OwnGroup: persistedSession.SessionType == SessionType.Guest,
            UserAccountId: persistedSession.SessionType == SessionType.User ? persistedSession.AccountId : null);
        await ReportSessionPresenceAsync(sessionId, true, audience);
        return (rawToken, session);
    }

    /// <summary>
    /// Returns the cached auth-disabled admin session if it still exists and is valid in the database,
    /// else null (signaling the caller to create a fresh one). Keeps a revoked/deleted shared session
    /// from being handed back out as a live credential.
    /// </summary>
    private async Task<(string RawToken, UserSession Session)?> TryReuseAuthDisabledAdminSessionAsync()
    {
        var cached = _authDisabledAdminSession;
        if (cached == null)
        {
            return null;
        }

        var existing = await GetLiveSessionAsync(cached.Value.SessionId);
        if (existing == null)
        {
            return null;
        }

        return (cached.Value.RawToken, existing);
    }

    /// <summary>
    /// Returns the stored session only while it is still usable as a credential and its account still
    /// permits it, else null. Both shared sessions are held by id across requests, and hub calls also
    /// check live sessions by id without re-reading a handshake cookie: a revoked, expired, or
    /// account-disabled row must not be handed back out.
    /// </summary>
    public async Task<UserSession?> GetLiveSessionAsync(Guid sessionId)
    {
        using var context = _dbContextFactory.CreateDbContext();
        var session = await context.UserSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == sessionId);
        if (session == null || session.IsRevoked || session.ExpiresAtUtc <= DateTime.UtcNow)
        {
            return null;
        }

        return await AccountAllowsSessionAsync(context, session) ? session : null;
    }

    /// <summary>
    /// Returns the session an <c>X-Api-Key</c> caller runs as, creating it once on first use. Without one
    /// the key path authenticates as an admin while carrying no session at all, so
    /// <c>GetUserSession()</c> answers null and <c>GetRequiredSessionId()</c> throws. A fabricated id is
    /// no better: <c>UserPreferences.SessionId</c> is a foreign key to <c>UserSession.Id</c>, so an id
    /// with no row behind it fails that write instead of the read.
    ///
    /// One session is reused for every key-authenticated request, because authentication runs on every
    /// request and minting per call would add a row per scrape for anything polling with the header. Its
    /// id is stored, so a restart uses the same row. The session is revalidated against the database on
    /// each call, so rotating the key - which revokes every session - or revoking this one by hand simply
    /// produces a fresh one.
    ///
    /// Returns null when the key does not match or the database could not answer, leaving the caller to
    /// carry on as it did before this session existed. Repeated attempts inside
    /// <see cref="_sharedSessionRetryDelay"/> of a failure are refused without touching the database.
    /// </summary>
    public async Task<UserSession?> GetOrCreateApiKeySessionAsync(string apiKey, HttpContext httpContext)
    {
        // The request handler checks the key before calling this. Checking it here too keeps the method
        // from being a way to obtain an admin session without one, which is the same reason the
        // auth-disabled sibling refuses to run while authentication is enabled.
        if (!_apiKeyService.ValidateApiKey(apiKey))
        {
            return null;
        }

        // Serialized for the same reason as the auth-disabled session: a request that passed the hold-off
        // before waiting must check it again once the request ahead of it records a failure.
        await _apiKeySessionLock.WaitAsync();
        try
        {
            var heldOffUntil = _apiKeySessionRetryAfterUtc;
            if (DateTime.UtcNow < heldOffUntil)
            {
                _logger.LogDebug(
                    "Skipped the shared API key session: the last attempt failed and the next one is not due until {RetryAt}",
                    heldOffUntil);
                return null;
            }

            try
            {
                if ((_apiKeySession ?? _stateService.GetState().ApiKeySessionId) is { } knownId
                    && await GetLiveSessionAsync(knownId) is { } reused)
                {
                    _apiKeySession = reused.Id;
                    _apiKeySessionRetryAfterUtc = DateTime.MinValue;
                    return reused;
                }

                // The raw token is dropped rather than stored or returned. The key is what authenticates
                // each request, so no caller needs the token, and leaving no copy of it means this
                // session cannot be picked up as a cookie by anyone who has not presented the key.
                var (_, session) = await PersistAdminSessionAsync(httpContext);

                _apiKeySession = session.Id;
                _apiKeySessionRetryAfterUtc = DateTime.MinValue;
                try
                {
                    _stateService.UpdateState(state => state.ApiKeySessionId = session.Id);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not store the API key session id; the next start creates another session");
                }
                _logger.LogInformation("Created shared API key session {SessionId}", session.Id);
                return session;
            }
            catch (Exception ex)
            {
                // Deliberately catching everything, as the auth-disabled path does: nothing in the stack
                // tells a server that cannot be reached apart from any other provider fault, and every one
                // of them leaves this request without a session either way.
                var retryAt = DateTime.UtcNow + _sharedSessionRetryDelay;
                _apiKeySessionRetryAfterUtc = retryAt;
                _logger.LogError(
                    ex,
                    "Could not resolve the shared session used by API key callers; the next attempt is held off until {RetryAt}",
                    retryAt);
                return null;
            }
        }
        finally
        {
            _apiKeySessionLock.Release();
        }
    }

    public async Task<(string RawToken, UserSession Session)?> CreateGuestSessionAsync(HttpContext httpContext)
    {
        if (!IsGuestAccessEnabled())
        {
            return null;
        }

        var (rawToken, tokenHash) = GenerateSessionToken();
        var durationHours = GetGuestDurationHours();

        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            SessionTokenHash = tokenHash,
            SessionType = SessionType.Guest,
            IpAddress = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            UserAgent = httpContext.Request.Headers.UserAgent.ToString(),
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddHours(durationHours),
            LastSeenAtUtc = DateTime.UtcNow,
            IsRevoked = false,
            TokenRenewalDueAtUtc = DateTime.UtcNow + _tokenRenewalPeriod
        };

        using var context = _dbContextFactory.CreateDbContext();
        context.UserSessions.Add(session);
        await context.SaveChangesAsync();

        _logger.LogInformation("Created guest session {SessionId} for IP {IP}, expires in {Hours}h",
            session.Id, session.IpAddress, durationHours);
        await SeedGuestDefaultsAsync(session.Id);
        await ReportSessionPresenceAsync(
            session.Id,
            true,
            new SessionAudience(session.Id, MainAdminOnly: false, OwnGroup: true));
        return (rawToken, session);
    }

    /// <summary>
    /// Gives a brand-new guest session the defaults an admin chose, so someone logging in after the change
    /// sees it instead of the built-in values. The write is the preferences service's own and swallows its
    /// failures there, so this can never stop a session being created or a login completing.
    /// </summary>
    private async Task SeedGuestDefaultsAsync(Guid sessionId)
    {
        if (_userPreferences is null)
        {
            return;
        }

        try
        {
            var state = _stateService.GetState();
            await _userPreferences.SeedGuestDefaultsAsync(sessionId, new UserPreferencesService.UserPreferencesDto
            {
                UseLocalTimezone = state.DefaultGuestUseLocalTimezone,
                UseUtcTimezone = state.DefaultGuestUseUtcTimezone,
                Use24HourFormat = state.DefaultGuestUse24HourFormat,
                SharpCorners = state.DefaultGuestSharpCorners,
                DisableTooltips = state.DefaultGuestDisableTooltips,
                ShowDatasourceLabels = state.DefaultGuestShowDatasourceLabels
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not apply guest defaults to session {SessionId}", sessionId);
        }
    }

    public async Task<UserSession?> ValidateSessionAsync(string rawToken)
    {
        var tokenHash = HashToken(rawToken);
        var now = DateTime.UtcNow;

        using var context = _dbContextFactory.CreateDbContext();
        var session = await context.UserSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.SessionTokenHash == tokenHash || s.PreviousSessionTokenHash == tokenHash);

        if (session == null)
        {
            if (IsAuthenticationEnabled() && _lastRefusedTokenHash != tokenHash)
            {
                _lastRefusedTokenHash = tokenHash;
                var gate = _unknownTokenWarningAfterUtc.GetOrCreateValue(_logger);
                if (now >= gate.Value)
                {
                    gate.Value = now + _unknownTokenWarningHoldOff;
                    _logger.LogWarning("Refused session: the browser presented an unknown token");
                }
                else
                {
                    _logger.LogDebug("Refused session: the browser presented an unknown token");
                }
            }
            return null;
        }

        if (session.IsRevoked)
        {
            if (IsAuthenticationEnabled() && _lastRefusedTokenHash != tokenHash)
            {
                _lastRefusedTokenHash = tokenHash;
                _logger.LogWarning(
                    "Refused session {SessionId}: the session has been revoked",
                    session.Id);
            }
            return null;
        }

        if (session.ExpiresAtUtc <= now)
        {
            if (IsAuthenticationEnabled() && _lastRefusedTokenHash != tokenHash)
            {
                _lastRefusedTokenHash = tokenHash;
                _logger.LogWarning(
                    "Refused session {SessionId}: the session has expired",
                    session.Id);
            }
            return null;
        }

        if (session.SessionTokenHash != tokenHash && !(session.PreviousTokenValidUntilUtc > now))
        {
            if (IsAuthenticationEnabled() && _lastRefusedTokenHash != tokenHash)
            {
                _lastRefusedTokenHash = tokenHash;
                _logger.LogWarning(
                    "Refused session {SessionId}: the browser presented a replaced token that has stopped working",
                    session.Id);
            }
            return null;
        }

        if (!await AccountAllowsSessionAsync(context, session))
            return null;

        // The browser holds the current token now, so the previous one only has to outlive requests it sent
        // before it stored the new cookie. Cut its cap once; after that the cap is never later than the
        // overlap, so later requests write nothing.
        var overlapEndsAtUtc = now + _previousTokenOverlap;
        if (session.SessionTokenHash == tokenHash && session.PreviousTokenValidUntilUtc > overlapEndsAtUtc)
        {
            try
            {
                await using var cutContext = _dbContextFactory.CreateDbContext();
                await cutContext.UserSessions
                    .Where(s => s.Id == session.Id
                        && s.SessionTokenHash == tokenHash
                        && s.PreviousTokenValidUntilUtc > overlapEndsAtUtc)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.PreviousTokenValidUntilUtc, overlapEndsAtUtc));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not shorten the replaced token of session {SessionId}; it keeps its cap and the next request tries again", session.Id);
            }
        }

        // Backfill: pre-existing admin and user-role sessions created before the never-expires
        // change still have a 30-day expiry. Bump them on the first validated request so the
        // UI, which shows every account-holder session as never expiring, is telling the truth.
        // The session is already confirmed by the reads above, so a failed move must not sign the
        // request out: it keeps the expiry it has, which is still in the future, and the next request
        // tries again. Caught whole for the reason SessionAuthenticationHandler gives for its own
        // catch: no provider fault can be told apart from another, and this method takes no token.
        if (session.SessionType.IsAccountHolder() && session.ExpiresAtUtc < _adminNeverExpiresUtc)
        {
            try
            {
                await using var updateContext = _dbContextFactory.CreateDbContext();
                var tracked = await updateContext.UserSessions.FindAsync(session.Id);
                if (tracked != null && tracked.SessionType.IsAccountHolder() && tracked.ExpiresAtUtc < _adminNeverExpiresUtc)
                {
                    tracked.ExpiresAtUtc = _adminNeverExpiresUtc;
                    await updateContext.SaveChangesAsync();
                    session.ExpiresAtUtc = _adminNeverExpiresUtc;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not move session {SessionId} to the never-expires expiry; it keeps its stored expiry and the next request tries again", session.Id);
            }
        }

        return session;
    }

    private async Task<bool> AccountAllowsSessionAsync(AppDbContext context, UserSession session)
    {
        // Revoking an account's sessions is a separate write from deleting or disabling the account row,
        // so a fault between them leaves a live session pointing at an account that is gone or switched
        // off. Rejecting it here logs that session out instead of leaving it running with the role the
        // account had. The two cases return the same thing but say different things in the log, because
        // an operator chasing a locked-out person needs to know whether the row is missing or the flag
        // is set. The lookup only runs for a session that has an account: a guest, an API-key and an
        // auth-disabled session all leave AccountId null and reach none of it.
        if (session.AccountId is not { } accountId)
        {
            return true;
        }

        var isDisabled = await context.UserAccounts
            .Where(a => a.Id == accountId)
            .Select(a => (bool?)a.IsDisabled)
            .FirstOrDefaultAsync();

        if (isDisabled is null)
        {
            _logger.LogWarning(
                "Rejected session {SessionId}: account {AccountId} no longer exists", session.Id, accountId);
            return false;
        }

        if (isDisabled.Value)
        {
            _logger.LogWarning(
                "Rejected session {SessionId}: account {AccountId} is disabled", session.Id, accountId);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Ends a session, tells the windows that run on it and closes their live connections. The windows are told
    /// before the close, because a page that only loses its connection tries to connect again. They are not told
    /// with sign-in off, where the next request gives them the shared session, nor when
    /// <paramref name="replaced"/> says that the same browser holds a new session, which they move to by themselves.
    /// The caller tells the account holders who may see the session.
    /// </summary>
    public async Task<bool> RevokeSessionAsync(Guid sessionId, bool signedOut = false, bool replaced = false)
    {
        using var context = _dbContextFactory.CreateDbContext();
        var session = await context.UserSessions.FindAsync(sessionId);
        if (session == null)
            return false;

        // Ending a session is recorded once. A second revoke (an admin acting on a stale list, or the
        // clear-all retry of a guest whose prefill cleanup failed) must not turn "signed out" into "revoked".
        if (!session.IsRevoked)
        {
            session.IsRevoked = true;
            session.RevokedAtUtc = DateTime.UtcNow;
            session.SignedOut = signedOut;
            await context.SaveChangesAsync();
            _logger.LogWarning("Revoked session {SessionId} (signed out: {SignedOut})", sessionId, signedOut);

            if (_sessionLogins is not null)
            {
                foreach (ISessionLoginCanceler canceler in _sessionLogins)
                {
                    try
                    {
                        canceler.CancelLoginOfSession(sessionId);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to cancel pending sign-in for revoked session {SessionId}", sessionId);
                    }
                }
            }

            if (!replaced && IsAuthenticationEnabled())
            {
                // Not awaited: the message is in each window's queue once this returns, and a window that reads
                // nothing must not hold up the close.
                PushOrder.Send(() => _signalR.NotifyGroupAsync(DownloadHub.SessionGroup(sessionId), SignalREvents.UserSessionRevoked, new
                {
                    sessionId = sessionId.ToString(),
                    sessionType = session.SessionType
                }));
            }
        }

        _connectionTrackingService?.DisconnectSession(sessionId);
        await ReportSessionPresenceAsync(sessionId, false);
        return true;
    }

    /// <summary>
    /// Ends the guest session a browser held when it signed in again, with an account or as a new
    /// guest. The new cookie replaces the guest's, so nothing else would end that session; the guest
    /// loses prefill access with it, so its running prefill stops the same way it does when the guest
    /// signs out.
    /// </summary>
    public async Task EndGuestSessionAsync(Guid guestSessionId, IServiceProvider requestServices)
    {
        PrefillDaemonServiceBase.GuestGate.EnterStop(guestSessionId);
        var cleanup = PrefillDaemonServiceBase.TerminateGuestSessionsAsync(PrefillDaemonServiceBase.ResolveAllDaemons(requestServices),
            guestSessionId, "Guest replaced by a new sign-in in this browser", PrefillDaemonServiceBase.AccessEndedReasonKey, guestSessionId.ToString());
        GuestPrefillStopResult stopped;
        try
        {
            // An open Users page reloads its list on this event, as it does when a guest signs out.
            if (await RevokeSessionAsync(guestSessionId, replaced: true))
                await _signalR.NotifySessionAsync(SignalREvents.UserSessionRevoked,
                    new { sessionId = guestSessionId.ToString(), sessionType = "guest" },
                    new SessionAudience(guestSessionId, MainAdminOnly: false, OwnGroup: false));
        }
        finally
        {
            try { stopped = await cleanup; }
            finally { PrefillDaemonServiceBase.GuestGate.ExitStop(guestSessionId); }
        }
        _logger.LogWarning("Revoked guest session {SessionId} replaced by a new sign-in in this browser", guestSessionId);
        // The sign-in goes ahead; a failed cleanup stays pending for "Clear all guests" to retry.
        if (!stopped.Success)
            _logger.LogWarning("Guest {SessionId} was replaced by a new sign-in in this browser, but prefill cleanup is incomplete: {FailedSessions} sessions and {PendingStarts} starts remain",
                guestSessionId, stopped.FailedSessions, stopped.PendingStarts);
    }

    /// <summary>
    /// Ends the session a browser held, before a sign-in sets its new session cookie over it. No browser
    /// will hold the old cookie any more and an account holder's session never expires, so nothing else
    /// would end it. Called only after every other step of the sign-in that can fail, and before the cookie, so a
    /// sign-in that fails leaves the person signed in on the session they held. A guest is not ended here: every sign-in ends it through <see cref="EndGuestSessionAsync"/>
    /// first, which also stops its prefill. The shared session used while authentication is off is every
    /// anonymous caller's, so it is never the one replaced. The ended session's prefill stops with it,
    /// since no page can reach it any more.
    /// </summary>
    public async Task EndReplacedSessionAsync(UserSession? replaced, IServiceProvider requestServices)
    {
        if (replaced is null || replaced.SessionType == SessionType.Guest || IsSharedAdminSession(replaced.Id))
            return;

        // An open Users page reloads its list on this event, as it does when the session signs out.
        if (await RevokeSessionAsync(replaced.Id, replaced: true))
        {
            _logger.LogWarning("Ended session {SessionId}: replaced by a new sign-in in this browser", replaced.Id);
            await _signalR.NotifySessionAsync(SignalREvents.UserSessionRevoked, new
            {
                sessionId = replaced.Id.ToString(),
                sessionType = replaced.SessionType
            }, await GetAudienceAsync(replaced.Id) with { OwnGroup = false });
        }

        // After the revoke, so a prefill start still finishing for this session finds it revoked and ends itself.
        var stopped = await PrefillDaemonServiceBase.TerminateGuestSessionsAsync(PrefillDaemonServiceBase.ResolveAllDaemons(requestServices),
            replaced.Id, "Session replaced by a new sign-in in this browser", PrefillDaemonServiceBase.AccessEndedReasonKey, replaced.Id.ToString());
        if (!stopped.Success)
            _logger.LogWarning("Session {SessionId} was replaced by a new sign-in in this browser, but prefill cleanup is incomplete: {FailedSessions} sessions and {PendingStarts} starts remain",
                replaced.Id, stopped.FailedSessions, stopped.PendingStarts);
    }

    /// <summary>
    /// Revokes a session a sign-in made but could not hand to the browser because a later step failed: without its
    /// cookie no browser could ever use or end it. The sign-in's own failure is the one reported, so a failed revoke
    /// is only logged.
    /// </summary>
    public async Task TakeBackSessionAsync(Guid sessionId)
    {
        try
        {
            await RevokeSessionAsync(sessionId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not take back session {SessionId} after a failed sign-in step", sessionId);
        }
    }

    /// <summary>
    /// Ends the session a browser held when, with authentication off, the shared session's cookie replaced
    /// it. The revoke and its event are done when this returns, so the browser's old live connection is
    /// closed before the request answers and the row stays ended if the host stops right after. Stopping its
    /// prefill kills containers and waits for their runs, so that goes on after this returns. A browser that
    /// presents the shared session's own cookie ends nothing, since every anonymous caller shares it.
    /// </summary>
    public async Task EndSessionReplacedBySharedSessionAsync(UserSession held, IServiceProvider requestServices)
    {
        if (IsSharedAdminSession(held.Id))
            return;

        // Resolved now: the daemons are singletons, and the request's services end with its answer.
        var daemons = PrefillDaemonServiceBase.ResolveAllDaemons(requestServices).ToArray();
        var guest = held.SessionType == SessionType.Guest;

        // An open Users page reloads its list on this event, as it does when the session signs out.
        if (await RevokeSessionAsync(held.Id, replaced: true))
        {
            _logger.LogWarning("Ended session {SessionId}: replaced by the shared session's cookie", held.Id);
            await _signalR.NotifySessionAsync(SignalREvents.UserSessionRevoked, new
            {
                sessionId = held.Id.ToString(),
                sessionType = held.SessionType
            }, await GetAudienceAsync(held.Id) with { OwnGroup = false });
        }

        _ = Task.Run(async () =>
        {
            // A guest loses prefill access with its session, so its new starts are refused while the stop runs.
            if (guest)
                PrefillDaemonServiceBase.GuestGate.EnterStop(held.Id);
            try
            {
                // After the revoke, so a prefill start still finishing for this session finds it revoked and ends itself.
                var stopped = await PrefillDaemonServiceBase.TerminateGuestSessionsAsync(daemons,
                    held.Id, "Session replaced by the shared session's cookie", PrefillDaemonServiceBase.AccessEndedReasonKey, held.Id.ToString());
                if (!stopped.Success)
                    _logger.LogWarning("Session {SessionId} was replaced by the shared session's cookie, but prefill cleanup is incomplete: {FailedSessions} sessions and {PendingStarts} starts remain",
                        held.Id, stopped.FailedSessions, stopped.PendingStarts);
            }
            catch (Exception ex)
            {
                // Nothing awaits this stop, so its failure is reported here or not at all.
                _logger.LogError(ex, "Could not stop the prefill of session {SessionId}, which the shared session's cookie replaced", held.Id);
            }
            finally
            {
                if (guest)
                    PrefillDaemonServiceBase.GuestGate.ExitStop(held.Id);
            }
        });
    }

    /// <summary>
    /// Revokes every live session belonging to an account. The session carries its own copy of the role,
    /// so changing an account's role, disabling it or deleting it without this leaves the person signed
    /// in with the role they had until they log out, and an admin session never expires.
    ///
    /// <paramref name="keepSessionId"/> names one session to leave alone. Changing your own password
    /// passes the session the request arrived on, because signing somebody out of the screen they are
    /// looking at is not what that endpoint is for; every other caller passes nothing. The prefill each
    /// revoked session started stops with it.
    /// </summary>
    public async Task<int> RevokeAccountSessionsAsync(Guid accountId, IServiceProvider requestServices, Guid? keepSessionId = null)
    {
        var now = DateTime.UtcNow;
        using var context = _dbContextFactory.CreateDbContext();
        var sessionIds = await context.UserSessions
            .Where(s => s.AccountId == accountId
                && !s.IsRevoked
                && s.ExpiresAtUtc > now
                && (keepSessionId == null || s.Id != keepSessionId))
            .Select(s => s.Id)
            .ToListAsync();

        var revoked = await EndSessionsAsync(sessionIds, requestServices, "Account sessions revoked");

        if (revoked > 0)
        {
            _logger.LogWarning("Revoked {Count} sessions for account {AccountId}", revoked, accountId);
        }
        return revoked;
    }

    /// <summary>
    /// Ends every live account session the current sign-in settings refuse, after they changed: a
    /// password session unless the mode uses passwords or the account is the primary administrator, who
    /// may always sign in with a password, and a single sign-on session unless
    /// <see cref="AccessService.AllowsExternalSession"/> still allows the account. A session with no recorded
    /// sign-in method was created before the method was stored. On a switch to a mode without passwords
    /// it ends for every ordinary account; in a password mode it ends when its account has no password
    /// and <see cref="AccessService.AllowsExternalSession"/> refuses it. The primary administrator's
    /// session is always kept.
    /// <paramref name="keepSessionId"/> names the session that saved the change, which stays signed in.
    /// </summary>
    public async Task<int> EndSessionsTheModeRefusesAsync(AccessService access, IServiceProvider requestServices, Guid? keepSessionId)
    {
        var now = DateTime.UtcNow;
        using var context = _dbContextFactory.CreateDbContext();
        var sessions = await context.UserSessions
            .Where(s => s.AccountId != null
                && !s.IsRevoked
                && s.ExpiresAtUtc > now
                && (keepSessionId == null || s.Id != keepSessionId))
            .Join(context.UserAccounts, s => s.AccountId, a => (Guid?)a.Id, (s, a) => new { s.Id, s.SignInMethod, Account = a })
            .ToListAsync();

        var refused = sessions
            .Where(row => row.SignInMethod switch
            {
                SignInMethod.Password => !access.UsesPassword() && !access.AllowsOwnerPassword(row.Account),
                SignInMethod.External => !access.AllowsExternalSession(row.Account),
                _ => !row.Account.IsMainAdmin
                    && (!access.UsesPassword()
                        || (string.IsNullOrEmpty(row.Account.PasswordHash)
                            && !access.AllowsExternalSession(row.Account)))
            })
            .Select(row => row.Id)
            .ToList();

        int ended = await EndSessionsAsync(refused, requestServices, "Sign-in settings changed");
        if (ended > 0)
        {
            _logger.LogWarning("Ended {Count} sessions the new sign-in settings refuse", ended);
        }
        return ended;
    }

    /// <summary>Revokes each session and stops the prefill it started. Returns how many were revoked.</summary>
    private async Task<int> EndSessionsAsync(IReadOnlyList<Guid> sessionIds, IServiceProvider requestServices, string reason)
    {
        // Each id goes through the single revoke path rather than a bulk update, so every one of these
        // sessions is logged and has its presence cleared exactly as a hand-revoked session is. A row
        // deleted between the two queries - ClearAllSessionsAsync empties the table when the API key is
        // regenerated - answers false and is not counted.
        var revoked = 0;
        foreach (var sessionId in sessionIds)
        {
            if (await RevokeSessionAsync(sessionId))
            {
                revoked++;
            }
        }

        // After the revokes, so a prefill start still finishing for one of these sessions finds it revoked and ends itself.
        var daemons = PrefillDaemonServiceBase.ResolveAllDaemons(requestServices).ToArray();
        var stops = await Task.WhenAll(sessionIds.Select(sessionId => PrefillDaemonServiceBase.TerminateGuestSessionsAsync(daemons,
            sessionId, reason, PrefillDaemonServiceBase.AccessEndedReasonKey, sessionId.ToString())));
        foreach (var (sessionId, stopped) in sessionIds.Zip(stops))
        {
            if (!stopped.Success)
                _logger.LogWarning("Session {SessionId} was revoked, but prefill cleanup is incomplete: {FailedSessions} sessions and {PendingStarts} starts remain",
                    sessionId, stopped.FailedSessions, stopped.PendingStarts);
        }

        return revoked;
    }

    public async Task<bool> DeleteSessionAsync(Guid sessionId)
    {
        using var context = _dbContextFactory.CreateDbContext();
        var session = await context.UserSessions.FindAsync(sessionId);
        if (session == null)
            return false;

        context.UserSessions.Remove(session);
        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request deleted the row between FindAsync and SaveChangesAsync.
            return false;
        }

        _logger.LogWarning("Permanently deleted session {SessionId}", sessionId);
        _connectionTrackingService?.DisconnectSession(sessionId);
        await ReportSessionPresenceAsync(sessionId, false);
        return true;
    }


    /// <summary>
    /// Deletes every session row in one statement and returns the rows it deleted, so the caller acts on exactly the
    /// sessions that ended, a sign-in that landed a moment before included.
    /// </summary>
    internal static Task<List<UserSession>> DeleteAllSessionRowsAsync(AppDbContext context, CancellationToken cancellationToken)
        => context.UserSessions
            .FromSqlRaw("DELETE FROM \"UserSessions\" RETURNING *")
            .AsNoTracking()
            .ToListAsync(cancellationToken);

    /// <summary>
    /// Deletes all sessions from PostgreSQL. Called when a new API key is generated on startup
    /// (e.g. after data folder deletion) or rotated, when every account is deleted, and on a start that
    /// finds no account, so old browser cookies can no longer authenticate; each caller logs its own
    /// reason. The prefill each cleared session started stops with it, since no page can reach it any more.
    /// </summary>
    public async Task<int> ClearAllSessionsAsync(IServiceProvider requestServices)
    {
        using var context = _dbContextFactory.CreateDbContext();
        var sessions = await context.UserSessions
            .Select(session => new { session.Id, session.SessionType })
            .ToListAsync();
        var guestIds = sessions.Where(session => session.SessionType == SessionType.Guest).Select(session => session.Id).ToList();
        // A guest loses prefill access with its session, so its new starts are refused from here, as when one guest is revoked.
        foreach (var guestId in guestIds)
            PrefillDaemonServiceBase.GuestGate.EnterStop(guestId);
        try
        {
            var deleted = await DeleteAllSessionRowsAsync(context, CancellationToken.None);
            var count = deleted.Count;
            var sessionIds = deleted.Select(session => session.Id).ToList();
            // A guest that signed in after the read above ended with the rest, so its new starts are refused as well.
            foreach (var guestId in deleted
                .Where(session => session.SessionType == SessionType.Guest && !guestIds.Contains(session.Id))
                .Select(session => session.Id))
            {
                PrefillDaemonServiceBase.GuestGate.EnterStop(guestId);
                guestIds.Add(guestId);
            }

            if (count > 0)
            {
                _logger.LogWarning("Cleared all {Count} sessions from the database. All clients must sign in again.", count);
            }

            // Exactly the sessions the delete removed are marked absent: a sign-in that reported itself present after
            // the delete keeps its session.
            foreach (var sessionId in sessionIds)
            {
                await ReportSessionPresenceAsync(sessionId, present: false);
            }
            foreach (var sessionId in sessionIds)
            {
                _connectionTrackingService?.DisconnectSession(sessionId);
            }

            // After the delete, so a prefill start still finishing for one of these sessions finds it gone and ends itself.
            var daemons = PrefillDaemonServiceBase.ResolveAllDaemons(requestServices).ToArray();
            var stops = await Task.WhenAll(sessionIds.Select(sessionId => PrefillDaemonServiceBase.TerminateGuestSessionsAsync(daemons,
                sessionId, "Every session cleared", PrefillDaemonServiceBase.AccessEndedReasonKey, sessionId.ToString())));
            foreach (var (sessionId, stopped) in sessionIds.Zip(stops))
            {
                if (!stopped.Success)
                    _logger.LogWarning("Session {SessionId} was cleared with every other session, but prefill cleanup is incomplete: {FailedSessions} sessions and {PendingStarts} starts remain",
                        sessionId, stopped.FailedSessions, stopped.PendingStarts);
            }
            return count;
        }
        finally
        {
            foreach (var guestId in guestIds)
                PrefillDaemonServiceBase.GuestGate.ExitStop(guestId);
        }
    }

    public async Task<List<UserSession>> GetActiveSessionsAsync()
    {
        var now = DateTime.UtcNow;
        using var context = _dbContextFactory.CreateDbContext();
        return await context.UserSessions
            .AsNoTracking()
            .Where(s => !s.IsRevoked && s.ExpiresAtUtc > now)
            .OrderByDescending(s => s.LastSeenAtUtc)
            .ToListAsync();
    }

    /// <summary>
    /// Get active sessions with pagination (excludes revoked/expired).
    /// </summary>
    /// <remarks>
    /// <paramref name="caller"/> applies <see cref="MainAdminVisibility.VisibleAccountsAsync"/>:
    /// the owner gets every session, an administrator gets every session but the owner's, and a
    /// user-role account gets only its own. Pagination is applied after the filter so a hidden row
    /// cannot occupy a page slot.
    /// </remarks>
    public async Task<(List<UserSession> Sessions, int TotalCount)> GetActiveSessionsPagedAsync(
        int page,
        int pageSize,
        UserSession? caller = null,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        using var context = _dbContextFactory.CreateDbContext();
        VisibleAccounts visible = await MainAdminVisibility.VisibleAccountsAsync(context, caller, cancellationToken);
        var query = MainAdminVisibility.SessionsVisibleTo(
                context.UserSessions.AsNoTracking().Where(s => !s.IsRevoked && s.ExpiresAtUtc > now),
                visible)
            .OrderByDescending(s => s.LastSeenAtUtc);

        var totalCount = await query.CountAsync(cancellationToken);
        var sessions = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return (sessions, totalCount);
    }

    /// <summary>
    /// Get all revoked or expired sessions (for session history display).
    /// </summary>
    public async Task<List<UserSession>> GetSessionHistoryAsync(UserSession? caller = null, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        using var context = _dbContextFactory.CreateDbContext();
        VisibleAccounts visible = await MainAdminVisibility.VisibleAccountsAsync(context, caller, cancellationToken);
        return await MainAdminVisibility.SessionsVisibleTo(
                context.UserSessions.AsNoTracking().Where(s => s.IsRevoked || s.ExpiresAtUtc <= now),
                visible)
            .OrderByDescending(s => s.RevokedAtUtc ?? s.ExpiresAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> MaySeeMainAdminAsync(UserSession? caller, CancellationToken cancellationToken = default)
    {
        using var context = _dbContextFactory.CreateDbContext();
        return await MainAdminVisibility.MaySeeMainAdminAsync(context, caller, cancellationToken);
    }

    public async Task<VisibleAccounts> VisibleAccountsAsync(UserSession? caller, CancellationToken cancellationToken = default)
    {
        using AppDbContext context = _dbContextFactory.CreateDbContext();
        return await MainAdminVisibility.VisibleAccountsAsync(context, caller, cancellationToken);
    }

    /// <summary>
    /// Whether the caller may see or name this session. A session excluded by
    /// <see cref="MainAdminVisibility.VisibleAccountsAsync"/> answers false so reads, revoke,
    /// delete and preference writes cannot reach it by id. A session that is not there answers
    /// true so the existing not-found path still runs.
    /// </summary>
    public async Task<bool> CallerMaySeeSessionAsync(UserSession? caller, Guid sessionId, CancellationToken cancellationToken = default)
    {
        using AppDbContext context = _dbContextFactory.CreateDbContext();
        VisibleAccounts visible = await MainAdminVisibility.VisibleAccountsAsync(context, caller, cancellationToken);
        if (visible is { OwnAccountId: null, HiddenAccountId: null })
        {
            return true;
        }

        var target = await context.UserSessions
            .AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.AccountId })
            .FirstOrDefaultAsync(cancellationToken);

        return target is null || visible.Includes(target.AccountId);
    }

    /// <summary>
    /// Whose browsers an event about this session reaches: the administrators who may see it (the same rule as
    /// <see cref="CallerMaySeeSessionAsync"/>), a user-role account's own windows, and a guest's own windows.
    /// Ask before the row is deleted. When the row is gone or cannot be read, only the main administrator and
    /// the session's own windows are told.
    /// </summary>
    public async Task<SessionAudience> GetAudienceAsync(Guid sessionId)
    {
        List<SessionAudience> stored = [];
        try
        {
            await using AppDbContext context = _dbContextFactory.CreateDbContext();
            stored = await StoredAudiences(context, [sessionId]).ToListAsync();
        }
        catch (Exception ex)
        {
            LogUnreadAudience(ex);
        }

        return stored.Count == 1 ? stored[0] : HiddenAudience(sessionId);
    }

    /// <summary>
    /// <see cref="GetAudienceAsync"/> for several sessions in one read, for a caller that runs without awaiting.
    /// Every given session has one entry.
    /// </summary>
    public IReadOnlyList<SessionAudience> GetAudiences(IReadOnlyCollection<Guid> sessionIds)
    {
        Dictionary<Guid, SessionAudience> stored = [];
        try
        {
            using AppDbContext context = _dbContextFactory.CreateDbContext();
            stored = StoredAudiences(context, sessionIds).ToDictionary(audience => audience.SessionId);
        }
        catch (Exception ex)
        {
            LogUnreadAudience(ex);
        }

        return sessionIds
            .Select(id => stored.TryGetValue(id, out SessionAudience audience) ? audience : HiddenAudience(id))
            .ToList();
    }

    internal static IQueryable<SessionAudience> StoredAudiences(AppDbContext context, IReadOnlyCollection<Guid> sessionIds)
        => context.UserSessions
            .AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id))
            .Select(s => new SessionAudience(
                s.Id,
                context.UserAccounts.Any(a => a.Id == s.AccountId && a.IsMainAdmin),
                s.SessionType == SessionType.Guest,
                s.SessionType == SessionType.User ? s.AccountId : null));

    private static SessionAudience HiddenAudience(Guid sessionId)
        => new(sessionId, MainAdminOnly: true, OwnGroup: true);

    private void LogUnreadAudience(Exception ex)
        => _logger.LogWarning(ex, "Could not read who may hear of a session; only the main administrator and the session itself are told");

    /// <summary>
    /// Whether the API key a sign-in showed is still the key, asked with <see cref="ApiKeyService.HashOf"/> of it.
    /// Null stands for a sign-in that had to show none.
    /// </summary>
    public bool IsCurrentKey(string? shownKeyHash)
        => shownKeyHash is null || _apiKeyService.IsCurrentKey(shownKeyHash);

    public async Task<UserSession?> GetSessionByIdAsync(Guid sessionId)
    {
        using var context = _dbContextFactory.CreateDbContext();
        return await context.UserSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == sessionId);
    }

    public async Task UpdateLastSeenAsync(UserSession session)
    {
        var now = DateTime.UtcNow;
        if ((now - session.LastSeenAtUtc).TotalSeconds < 60)
            return;

        using var context = _dbContextFactory.CreateDbContext();
        var persistedSession = await context.UserSessions.FindAsync(session.Id);
        if (persistedSession == null || persistedSession.IsRevoked || persistedSession.ExpiresAtUtc <= now)
            return;

        if ((now - persistedSession.LastSeenAtUtc).TotalSeconds < 60)
        {
            session.LastSeenAtUtc = persistedSession.LastSeenAtUtc;
            return;
        }

        // Written straight at the row rather than by saving the entity that was just read. A database
        // reset deletes every session while requests are still in flight, and saving a tracked entity
        // whose row went away in that gap throws a concurrency exception the caller can only log:
        // there is nothing to reconcile, the session is simply gone. A targeted update affects no rows
        // instead, which is the same fact without the noise.
        var rowsUpdated = await context.UserSessions
            .Where(s => s.Id == session.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.LastSeenAtUtc, now));

        if (rowsUpdated == 0)
        {
            return;
        }

        session.LastSeenAtUtc = now;

        // At most once a minute for each session, to the administrators who may see it and its user-role account
        SessionAudience audience = await GetAudienceAsync(session.Id) with { OwnGroup = false };
        PushOrder.Send(() => _signalR.NotifySessionAsync(SignalREvents.SessionLastSeenUpdated, new
        {
            sessionId = session.Id.ToString(),
            lastSeenAt = now
        }, audience));
    }

    /// <summary>
    /// Persist the session's public IP, the browser-reported locale/screen fields and the
    /// GeoIP-resolved country/city/ISP. The public IP is resolved server-side (the request's
    /// remote address, falling back to PublicIpLookupService) rather than reported by the
    /// browser. Silently no-ops if the session no longer exists or is revoked.
    /// </summary>
    public async Task UpdateClientInfoAsync(
        Guid sessionId,
        string? publicIpAddress,
        string? countryCode,
        string? countryName,
        string? regionName,
        string? city,
        string? timezone,
        string? ispName,
        string? screenResolution,
        string? browserLanguage)
    {
        using var context = _dbContextFactory.CreateDbContext();
        var persisted = await context.UserSessions.FindAsync(sessionId);
        if (persisted == null || persisted.IsRevoked) return;

        // A lookup that comes back empty keeps the stored address only while that address is
        // still a public one. Anything else is cleared, so a private value written before the
        // classifier rejected mapped LAN ranges cannot survive on a box where the outbound
        // lookup is always blocked.
        persisted.PublicIpAddress = publicIpAddress ??
            (IPAddress.TryParse(persisted.PublicIpAddress, out var storedAddress) && PublicAddressSafety.IsPublic(storedAddress)
                ? persisted.PublicIpAddress
                : null);
        persisted.CountryCode = countryCode;
        persisted.CountryName = countryName;
        persisted.RegionName = regionName;
        persisted.City = city;
        persisted.Timezone = timezone;
        persisted.IspName = ispName;
        persisted.ScreenResolution = screenResolution;
        persisted.BrowserLanguage = browserLanguage;
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// Renews the session token once <see cref="UserSession.TokenRenewalDueAtUtc"/> has passed, writes the new
    /// one as the cookie and returns it, or returns null when nothing was renewed. A reply the browser never
    /// receives costs nothing: the token it still holds stays valid as the previous token until 30 seconds
    /// after the browser first presents the new one (ValidateSessionAsync cuts the cap then) or its cap runs
    /// out, and the next renewal starts again from the token the browser presents.
    /// </summary>
    public async Task<string?> RotateSessionTokenAsync(UserSession session, HttpContext httpContext)
    {
        using var context = _dbContextFactory.CreateDbContext();
        var persistedSession = await context.UserSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == session.Id);
        var now = DateTime.UtcNow;
        if (persistedSession == null || persistedSession.IsRevoked || persistedSession.ExpiresAtUtc <= now)
            return null;

        if (persistedSession.TokenRenewalDueAtUtc > now)
            return null;

        var observedTokenHash = persistedSession.SessionTokenHash;
        var observedPreviousHash = persistedSession.PreviousSessionTokenHash;
        var observedPreviousValidUntilUtc = persistedSession.PreviousTokenValidUntilUtc;

        // A request carrying the previous token means the reply that carried the current one has not reached
        // this browser. Presenting the current token cuts the previous token's cap to the overlap, so a cap
        // still later than that means nobody holds the current token yet: keep the previous token and its
        // original cap, and replace only the undelivered current token. A cap already cut means the current
        // token is in use and this request left the browser before it was stored; renewing from it would
        // replace the token the browser now holds.
        var presentedToken = TokenFromCookie(httpContext);
        var presentedPrevious = observedPreviousHash != null
            && !string.IsNullOrEmpty(presentedToken)
            && HashToken(presentedToken) == observedPreviousHash;
        if (presentedPrevious && !(observedPreviousValidUntilUtc > now + _previousTokenOverlap))
            return null;

        var previousTokenHash = presentedPrevious ? observedPreviousHash : observedTokenHash;
        var previousTokenValidUntilUtc = presentedPrevious ? observedPreviousValidUntilUtc : now + _previousTokenCap;
        var tokenRenewalDueAtUtc = now + _tokenRenewalPeriod;
        var (newRawToken, newTokenHash) = GenerateSessionToken();

        // Renew only while the row is live, still holds exactly what was read and is still due. Tabs racing
        // each other, or a cap cut landing between the read and this write, update zero rows and get no
        // cookie, so they never overwrite the winning token.
        var updatedRows = await context.UserSessions
            .Where(s => s.Id == session.Id && !s.IsRevoked && s.ExpiresAtUtc > now
                && s.SessionTokenHash == observedTokenHash
                && s.PreviousSessionTokenHash == observedPreviousHash
                && s.PreviousTokenValidUntilUtc == observedPreviousValidUntilUtc
                && (s.TokenRenewalDueAtUtc == null || s.TokenRenewalDueAtUtc <= now))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.PreviousSessionTokenHash, previousTokenHash)
                .SetProperty(s => s.PreviousTokenValidUntilUtc, previousTokenValidUntilUtc)
                .SetProperty(s => s.TokenRenewalDueAtUtc, tokenRenewalDueAtUtc)
                .SetProperty(s => s.SessionTokenHash, newTokenHash));

        if (updatedRows == 0)
            return null;

        session.PreviousSessionTokenHash = previousTokenHash;
        session.PreviousTokenValidUntilUtc = previousTokenValidUntilUtc;
        session.TokenRenewalDueAtUtc = tokenRenewalDueAtUtc;
        session.SessionTokenHash = newTokenHash;

        SetSessionCookie(httpContext, newRawToken, persistedSession.ExpiresAtUtc);
        await ReplaceAuthDisabledAdminTokenAsync(session.Id, newRawToken);
        return newRawToken;
    }

    /// <summary>
    /// Gives the session a new token at once, whatever the renewal timer says, and ends every earlier token
    /// in the same write. For a privilege change, where the token the request arrived with was obtained
    /// under the old password and must stop working now. Returns the new token, or null when the row is gone
    /// or ended.
    /// </summary>
    public async Task<string?> ReissueSessionTokenAsync(UserSession session, HttpContext httpContext)
    {
        var now = DateTime.UtcNow;
        var tokenRenewalDueAtUtc = now + _tokenRenewalPeriod;
        var (newRawToken, newTokenHash) = GenerateSessionToken();

        using var context = _dbContextFactory.CreateDbContext();
        var updatedRows = await context.UserSessions
            .Where(s => s.Id == session.Id && !s.IsRevoked && s.ExpiresAtUtc > now)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.PreviousSessionTokenHash, (string?)null)
                .SetProperty(s => s.PreviousTokenValidUntilUtc, (DateTime?)null)
                .SetProperty(s => s.TokenRenewalDueAtUtc, tokenRenewalDueAtUtc)
                .SetProperty(s => s.SessionTokenHash, newTokenHash));

        if (updatedRows == 0)
            return null;

        session.PreviousSessionTokenHash = null;
        session.PreviousTokenValidUntilUtc = null;
        session.TokenRenewalDueAtUtc = tokenRenewalDueAtUtc;
        session.SessionTokenHash = newTokenHash;

        SetSessionCookie(httpContext, newRawToken, session.ExpiresAtUtc);

        // Hub calls check the session by id, so a connection opened with a token that just stopped working
        // would keep acting for whoever held that token. Drop the connections without ending the session:
        // a page holding the new cookie opens new ones when its close timer runs.
        _connectionTrackingService?.AbortConnections(session.Id);
        return newRawToken;
    }

    public void SetSessionCookie(HttpContext httpContext, string rawToken, DateTime expiresAtUtc)
    {
        // Default-false opt-in: when true, force the Secure flag even on plain-HTTP requests
        // (e.g. behind a TLS-terminating reverse proxy). Defaults to false so plain-HTTP LAN
        // deployments keep working — the cookie is only marked Secure on real HTTPS requests.
        var forceSecure = _configuration.GetValue<bool>("Security:ForceSecureCookies");
        httpContext.Response.Cookies.Append(CookieName, rawToken, new CookieOptions
        {
            HttpOnly = true,
            Secure = forceSecure || httpContext.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            Expires = new DateTimeOffset(expiresAtUtc)
        });
    }

    public void ClearSessionCookie(HttpContext httpContext)
    {
        var forceSecure = _configuration.GetValue<bool>("Security:ForceSecureCookies");
        httpContext.Response.Cookies.Delete(CookieName, new CookieOptions
        {
            HttpOnly = true,
            Secure = forceSecure || httpContext.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/"
        });
    }

    public static string? TokenFromCookie(HttpContext httpContext)
    {
        return httpContext.Request.Cookies[CookieName];
    }

    // --- Guest Configuration (persisted via StateService) ---

    public bool IsGuestAccessEnabled()
    {
        return !_stateService.GetGuestModeLocked();
    }

    public int GetGuestDurationHours()
        => _stateService.GetGuestSessionDurationHours()
           ?? _configuration.GetValue<int?>("Security:GuestSessionDurationHours")
           ?? 6;

    // Where the runtime value comes from: "ui" (state.json override), "config" (set by the
    // operator through an env var or a config file) or "default" (nobody set it).
    public string GetGuestDurationSource()
        => _stateService.GetGuestSessionDurationHours().HasValue ? "ui"
           : _configuration.GetValue<int?>("Security:GuestSessionDurationHours").HasValue ? "config"
           : "default";

    // The env/appsettings-resolved value (ignores any UI override). Used to render
    // "Source: config" labels and the "Reset to default" preview.
    public int GetGuestDurationDefault()
        => _configuration.GetValue<int?>("Security:GuestSessionDurationHours") ?? 6;

    public bool IsGuestModeLocked()
    {
        return _stateService.GetGuestModeLocked();
    }

    public void SetGuestDurationHours(int hours)
    {
        _stateService.SetGuestSessionDurationHours(hours);
        _logger.LogInformation("Guest duration updated to {Hours} hours", hours);
    }

    public void ClearDurationOverride()
    {
        _stateService.SetGuestSessionDurationHours(null);
        _logger.LogInformation("Guest duration UI override cleared; reverting to env/appsettings default");
    }

    public void SetGuestModeLocked(bool locked)
    {
        _stateService.SetGuestModeLocked(locked);
        _logger.LogInformation("Guest mode lock set to {Locked}", locked);
    }

    // --- Guest Prefill Configuration (persisted via StateService) ---

    public bool IsSteamPrefillEnabled()
    {
        return _stateService.GetGuestPrefillEnabledByDefault();
    }

    public bool IsEpicPrefillEnabled()
    {
        return _stateService.GetEpicGuestPrefillEnabledByDefault();
    }

    public bool IsBattleNetPrefillEnabled()
    {
        return _stateService.GetBattleNetGuestPrefillEnabledByDefault();
    }

    public bool IsRiotPrefillEnabled()
    {
        return _stateService.GetRiotGuestPrefillEnabledByDefault();
    }

    public void SetSteamGuestPrefillEnabled(bool enabled)
    {
        _stateService.SetGuestPrefillEnabledByDefault(enabled);
        _logger.LogInformation("Guest Steam prefill set to {Enabled}", enabled);
    }

    public int GetGuestPrefillDurationHours()
    {
        return _stateService.GetGuestPrefillDurationHours();
    }

    public void SetGuestPrefillDurationHours(int hours)
    {
        _stateService.SetGuestPrefillDurationHours(hours);
        _logger.LogInformation("Guest prefill duration updated to {Hours} hours", hours);
    }

    // --- Per-Session Prefill Grants ---

    /// <summary>
    /// Grant-only: active guest sessions with null or expired prefill for the given services, all in one transaction.
    /// Never revokes and never modifies an unexpired grant. <paramref name="store"/> runs before the commit, so no guest
    /// holds a right whose default is not stored; a retry runs it again. <paramref name="grants"/> names the guests also
    /// when the commit's answer is lost and this throws; entries for guests absent from the latest load are removed.
    /// Returns the guest session IDs loaded by the committed attempt.
    /// </summary>
    public async Task<HashSet<Guid>> GrantDefaultPrefillToEligibleGuestSessionsAsync(
        IReadOnlyList<(PrefillPlatform Service, int DurationHours)> services,
        HashSet<(PrefillPlatform Service, GuestPrefillGrantResult Guest)> grants,
        Action? store = null)
    {
        // One moment for every try, so a guest whose right a lost commit did store is named once.
        var now = DateTime.UtcNow;
        HashSet<Guid> loadedIds = [];

        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync();
        await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            context.ChangeTracker.Clear();
            await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync();
            List<UserSession> guests = await context.UserSessions
                .Where(s => s.SessionType == SessionType.Guest
                         && !s.IsRevoked
                         && s.ExpiresAtUtc > now)
                .ToListAsync();
            loadedIds = guests.Select(session => session.Id).ToHashSet();
            grants.RemoveWhere(grant => !loadedIds.Contains(grant.Guest.SessionId));

            foreach ((PrefillPlatform service, int durationHours) in services)
            {
                DateTime expiresAt = now.AddHours(durationHours);
                foreach (UserSession session in guests)
                {
                    if (GetPrefillExpiresAt(session, service) > now)
                        continue;

                    SetPrefillExpiresAt(session, service, expiresAt);
                    grants.Add((service, new GuestPrefillGrantResult(session.Id, expiresAt)));
                }
            }

            await context.SaveChangesAsync();
            store?.Invoke();
            await transaction.CommitAsync();
        });

        foreach ((PrefillPlatform service, int durationHours) in services)
        {
            _logger.LogInformation(
                "Default {Service} prefill granted to {Count} eligible guest session(s), duration={Hours}h",
                service, grants.Count(grant => grant.Service == service), durationHours);
        }

        return loadedIds;
    }

    internal static DateTime? GetPrefillExpiresAt(UserSession session, PrefillPlatform service) =>
        service switch
        {
            PrefillPlatform.Steam => session.SteamPrefillExpiresAtUtc,
            PrefillPlatform.Epic => session.EpicPrefillExpiresAtUtc,
            PrefillPlatform.BattleNet => session.BattleNetPrefillExpiresAtUtc,
            PrefillPlatform.Riot => session.RiotPrefillExpiresAtUtc,
            PrefillPlatform.Xbox => session.XboxPrefillExpiresAtUtc,
            _ => null
        };

    private static void SetPrefillExpiresAt(UserSession session, PrefillPlatform service, DateTime? expiresAtUtc)
    {
        switch (service)
        {
            case PrefillPlatform.Steam:
                session.SteamPrefillExpiresAtUtc = expiresAtUtc;
                break;
            case PrefillPlatform.Epic:
                session.EpicPrefillExpiresAtUtc = expiresAtUtc;
                break;
            case PrefillPlatform.BattleNet:
                session.BattleNetPrefillExpiresAtUtc = expiresAtUtc;
                break;
            case PrefillPlatform.Riot:
                session.RiotPrefillExpiresAtUtc = expiresAtUtc;
                break;
            case PrefillPlatform.Xbox:
                session.XboxPrefillExpiresAtUtc = expiresAtUtc;
                break;
        }
    }

    public Task GrantSteamPrefillAccessAsync(Guid sessionId, int durationHours) =>
        GrantPrefillAccessAsync(sessionId, durationHours, PrefillPlatform.Steam, "Steam");

    public Task GrantEpicPrefillAccessAsync(Guid sessionId, int durationHours) =>
        GrantPrefillAccessAsync(sessionId, durationHours, PrefillPlatform.Epic, "Epic");

    public Task RevokeSteamPrefillAccessAsync(Guid sessionId) =>
        RevokePrefillAccessAsync(sessionId, PrefillPlatform.Steam, "Steam");

    public Task RevokeEpicPrefillAccessAsync(Guid sessionId) =>
        RevokePrefillAccessAsync(sessionId, PrefillPlatform.Epic, "Epic");

    public Task GrantBattleNetPrefillAccessAsync(Guid sessionId, int durationHours) =>
        GrantPrefillAccessAsync(sessionId, durationHours, PrefillPlatform.BattleNet, "Battle.net");

    public Task RevokeBattleNetPrefillAccessAsync(Guid sessionId) =>
        RevokePrefillAccessAsync(sessionId, PrefillPlatform.BattleNet, "Battle.net");

    public Task GrantRiotPrefillAccessAsync(Guid sessionId, int durationHours) =>
        GrantPrefillAccessAsync(sessionId, durationHours, PrefillPlatform.Riot, "Riot");

    public Task RevokeRiotPrefillAccessAsync(Guid sessionId) =>
        RevokePrefillAccessAsync(sessionId, PrefillPlatform.Riot, "Riot");

    public Task GrantXboxPrefillAccessAsync(Guid sessionId, int durationHours) =>
        GrantPrefillAccessAsync(sessionId, durationHours, PrefillPlatform.Xbox, "Xbox");

    public Task RevokeXboxPrefillAccessAsync(Guid sessionId) =>
        RevokePrefillAccessAsync(sessionId, PrefillPlatform.Xbox, "Xbox");

    private async Task GrantPrefillAccessAsync(
        Guid sessionId,
        int durationHours,
        PrefillPlatform platform,
        string platformName)
    {
        using var context = _dbContextFactory.CreateDbContext();
        var session = await context.UserSessions.FindAsync(sessionId);
        if (session == null)
            return;

        var expiresAtUtc = DateTime.UtcNow.AddHours(durationHours);
        SetPrefillExpiresAt(session, platform, expiresAtUtc);
        await context.SaveChangesAsync();
        _logger.LogInformation(
            "Granted {Platform} prefill access to session {SessionId}, expires at {ExpiresAt}",
            platformName,
            sessionId,
            expiresAtUtc);
    }

    private async Task RevokePrefillAccessAsync(
        Guid sessionId,
        PrefillPlatform platform,
        string platformName)
    {
        using var context = _dbContextFactory.CreateDbContext();
        var session = await context.UserSessions.FindAsync(sessionId);
        if (session == null)
            return;

        SetPrefillExpiresAt(session, platform, null);
        await context.SaveChangesAsync();
        _logger.LogInformation(
            "Revoked {Platform} prefill access for session {SessionId}",
            platformName,
            sessionId);
    }

    private static (string RawToken, string TokenHash) GenerateSessionToken()
    {
        var tokenBytes = new byte[64];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(tokenBytes);

        var rawToken = Convert.ToBase64String(tokenBytes)
            .Replace("+", "-")
            .Replace("/", "_")
            .TrimEnd('=');

        var tokenHash = HashToken(rawToken);
        return (rawToken, tokenHash);
    }

    private static string HashToken(string rawToken)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(rawToken);
        var hash = SHA256.HashData(bytes);
        return Convert.ToBase64String(hash);
    }
}
