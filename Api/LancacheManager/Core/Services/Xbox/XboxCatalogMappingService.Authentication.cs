// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using LancacheManager.Middleware;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;

namespace LancacheManager.Core.Services.Xbox;

/// <summary>
/// Manager-side, daemon-free Xbox MSA device-code login partial for
/// <see cref="XboxCatalogMappingService"/>. Mirrors
/// <c>EpicMappingService.Authentication.cs</c> in shape (auth state + login + logout +
/// startup auto-reconnect, feeding the EXISTING <c>MergeDaemonCatalogAsync</c> + <c>ResolveDownloadsAsync</c>),
/// but adapted for the MSA device-code grant: the backend POLLS the token endpoint in the background
/// instead of accepting a pasted code, so StartLoginAsync returns a device-code challenge
/// and authentication state is surfaced separately from the tracked mapping lifecycle.
/// </summary>
public partial class XboxCatalogMappingService
{
    // Auth state (shared across the partial via the single class instance).
    private bool _isAuthenticated;
    // A login is saved, but the last try to renew it ended without Microsoft refusing it.
    private bool _loginUnchecked;
    private string? _displayName;
    private DateTime? _lastCollectionUtc;
    private int _gamesDiscovered;
    private string? _xuid;

    // MSA device-code refresh tokens carry no returned expiry; ~90 days is Microsoft's documented
    // inactivity lifetime. The login auto-renews on startup reconnect and the 12h schedule refresh,
    // so this expiry slides forward while the server is running. Public so the scheduled-prefill
    // auth surfaces reuse the SAME validity window as the Integrations card (single source of truth).
    public static readonly TimeSpan XboxLoginValidity = TimeSpan.FromDays(90);

    /// <summary>Stage key the auth-state event carries during the approval wait.</summary>
    private const string XboxAwaitingSignInStageKey = "signalr.xbox.mapping.authenticating";

    // Serializes auth-state mutations so a completing login and a logout cannot interleave.
    private readonly SemaphoreSlim _authSessionLock = new(1, 1);
    // Serializes device requests after admission; an incumbent attempt must be canceled explicitly.
    private readonly SemaphoreSlim _loginStartLock = new(1, 1);

    // The in-flight sign-in's cancellation owner, so a logout and the modal's cancel can stop it. A
    // scheduled refresh keeps its own reporter, so canceling a sign-in never stops a catalog refresh. Non-null for the
    // WHOLE attempt (approval wait plus the catalog stretch after it), which is what GetAuthStatus
    // reports. Volatile because the poll task clears it and a request thread reads it.
    private volatile MappingOperationReporter? _loginReporter;
    private IntegrationLogin? _loginAttempt;

    // True only while the device-code poll waits for the person to approve, not for the whole login:
    // _loginReporter stays set through the catalog harvest that follows approval, so a Schedules row
    // driven off that field would claim a sign-in is pending during an ordinary refresh. Volatile
    // because the poll runs on its own task and the schedule registry reads this on a request thread.
    private volatile bool _awaitingSignIn;

    /// <summary>True once a saved/just-completed MSA session is active. Drives the auth-status surface.</summary>
    public bool IsAuthenticated => _isAuthenticated;
    public string? DisplayName => _displayName;
    public DateTime? LastCollectionUtc => _lastCollectionUtc;
    public int GamesDiscovered => _gamesDiscovered;

    /// <summary>The authenticated account's Xbox user id (xuid), captured for diagnostics.</summary>
    public string? Xuid => _xuid;

    /// <summary>
    /// True while a device-code login is waiting for the user to approve it in their browser.
    /// <c>ServiceScheduleRegistry</c> reads this by reflection to tell the xboxMapping row why Run Now
    /// is disabled, so it has to stay a property named exactly this and typed exactly <c>bool</c> -
    /// a field, a method or a <c>bool?</c> reads back as absent and the row silently says nothing.
    /// </summary>
    public bool AwaitingSignIn => _awaitingSignIn;

    /// <summary>Returns the current auth snapshot for the REST <c>auth-status</c> endpoint.</summary>
    public XboxMappingAuthStatus GetAuthStatus(IntegrationCaller? caller = null, Guid? attemptId = null)
    {
        var access = caller is null ? null : _authStorage.GetIntegrationAccess(caller);
        // Read before the account fields: a completed ending is recorded after the account is marked signed in, so a read
        // that finds it also finds the account signed in, unless a sign-out came after.
        var loginEnding = caller is null || attemptId is null ? null : _authStorage.GetIntegrationLoginEnding(caller, attemptId.Value);
        return new XboxMappingAuthStatus
        {
            IsAuthenticated = _isAuthenticated,
            LoginUnchecked = _loginUnchecked,
            CanManage = access?.CanManage ?? false,
            CanSignIn = access?.CanSignIn ?? false,
            CanLogout = access?.CanLogout ?? false,
            CanCancel = access?.CanCancel ?? false,
            CanRecover = access?.CanRecover ?? false,
            OwnershipReason = access?.OwnershipReason,
            AttemptId = access?.AttemptId,
            LoginExpiresAtUtc = access?.LoginExpiresAtUtc,
            DisplayName = caller is null || access!.CanManage ? _displayName : null,
            LastCollectionUtc = _lastCollectionUtc,
            GamesDiscovered = _gamesDiscovered,
            LoginInProgress = _loginReporter is not null,
            LoginEnding = loginEnding,
            ExpiresAtUtc = _isAuthenticated && _lastCollectionUtc.HasValue
                ? _lastCollectionUtc.Value.Add(XboxLoginValidity)
                : null
        };
    }

    /// <summary>
    /// Starts the device-code login: requests a device code from MSA, kicks a background poll loop, and
    /// returns the <c>userCode</c>/<c>verificationUri</c> for the user to approve in their own browser.
    /// No Docker container and no prefill daemon are involved. Authentication state is emitted over
    /// <see cref="SignalREvents.XboxMappingAuthStateChanged"/>; catalog mapping starts only after the
    /// Xbox authentication chain succeeds.
    /// </summary>
    public Task<XboxDeviceCodeChallenge> StartLoginAsync(CancellationToken cancellationToken = default)
        => StartLoginAsync(null, null, false, cancellationToken);

    public async Task<XboxDeviceCodeChallenge> StartLoginAsync(
        IntegrationCaller? caller,
        Guid? attemptId = null,
        bool recover = false,
        CancellationToken cancellationToken = default)
    {
        caller ??= new(null, null, false);
        IntegrationLogin login = await _authStorage.BeginIntegrationLoginAsync(caller, attemptId, recover, cancellationToken);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
        // The device code's limit bounds only the steps before the account is saved; the sign-in's own source (shutdown,
        // and the person's cancel through the reporter) bounds the rest.
        var window = new CancellationTokenSource();
        TimeSpan remaining = login.ExpiresAtUtc - DateTime.UtcNow;
        window.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        MappingOperationReporter? reporter = null;
        var startHeld = false;
        try
        {
            await _loginStartLock.WaitAsync(cancellationToken);
            startHeld = true;
            if (!_authStorage.RunIntegrationLogin(login, () =>
            {
                // A fresh manual notice: sign-in is a user action and must not inherit the last
                // scheduled refresh's notice.
                reporter = new MappingOperationReporter(_notifications, _operationTracker, MappingOperations.Xbox,
                    new RunNotice(EffectiveNotificationMode, RunTrigger.Manual), _logger, cancellationToken: lifetime.Token);
                _loginAttempt = login;
                _loginReporter = reporter;
            })) throw new OperationCanceledException();

            XboxDeviceCodeResponse deviceCode;
            using (CancellationTokenSource requestCts = CancellationTokenSource.CreateLinkedTokenSource(reporter!.Token, cancellationToken))
            {
                deviceCode = await _authClient.RequestDeviceCodeAsync(requestCts.Token);
                requestCts.Token.ThrowIfCancellationRequested();
            }
            if (deviceCode.ExpiresIn <= 0)
            {
                throw new InvalidOperationException("Xbox device code response did not contain a positive expiry");
            }
            login = _authStorage.SetIntegrationLoginExpiry(login,
                DateTime.UtcNow.AddSeconds(deviceCode.ExpiresIn));
            remaining = login.ExpiresAtUtc - DateTime.UtcNow;
            window.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            XblRequestSigner? signer = null;
            if (!_authStorage.RunIntegrationLogin(login, () =>
            {
                _loginAttempt = login;
                var credentials = login.AccountId is { } accountId
                    ? _authStorage.GetSavedLogin(accountId)
                    : new XboxAuthData();
                signer = !string.IsNullOrEmpty(credentials.DeviceKeyPkcs8)
                    ? XblRequestSigner.FromPkcs8Base64(credentials.DeviceKeyPkcs8)
                    : XblRequestSigner.CreateNew();
            })) throw new OperationCanceledException();

            var admitted = reporter!;
            _ = Task.Run(() => RunLoginPollAsync(deviceCode, signer!, admitted, login, lifetime, window), CancellationToken.None);
            return new XboxDeviceCodeChallenge
            {
                UserCode = deviceCode.UserCode ?? string.Empty,
                VerificationUri = deviceCode.VerificationUri ?? string.Empty,
                Interval = deviceCode.Interval,
                AttemptId = login.AttemptId,
                ExpiresAtUtc = login.ExpiresAtUtc
            };
        }
        catch
        {
            _authStorage.FinishIntegrationLogin(login);
            if (ReferenceEquals(_loginReporter, reporter))
            {
                _loginReporter = null;
                if (_loginAttempt == login) _loginAttempt = null;
            }
            if (reporter is not null) await reporter.DisposeAsync();
            lifetime.Dispose();
            window.Dispose();
            throw;
        }
        finally
        {
            if (startHeld) _loginStartLock.Release();
        }
    }

    /// <summary>
    /// Background poll loop for a started device-code login. It asks for the catalog-mapping gate first, so a
    /// refresh asked for later waits for it, but polls without waiting for a refresh that already runs; on approval
    /// it runs the account's token chain, starts the mapping card, persists credentials and emits the completed
    /// auth-state event. The card then reads the owned titles, merges the catalog, resolves downloads and backfills
    /// banners, as the Epic sign-in maps after its save.
    /// </summary>
    private async Task RunLoginPollAsync(
        XboxDeviceCodeResponse deviceCode,
        XblRequestSigner signer,
        MappingOperationReporter reporter,
        IntegrationLogin login,
        CancellationTokenSource lifetime,
        CancellationTokenSource window)
    {
        // Every step before the save waits on this token, so the device code's limit ends them; the steps after the save
        // wait on the reporter's token, which the limit cannot cancel, so a limit that runs out during or after the save
        // leaves a saved sign-in done.
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(reporter.Token, window.Token);
        // The sign-in stands in line for the gate from here until its account is saved, a time the device code bounds:
        // PollForTokenAsync stops at the code's expiry. A refresh asked for meanwhile waits behind it. A refresh that
        // already holds the gate keeps it, and the sign-in polls and saves beside that refresh, which nothing bounds:
        // the save moves the login's version, so the refresh can neither overwrite nor drop the new login. The title
        // read, merge and naming after the save run without the gate, since the merge is a union under its own gate.
        using CancellationTokenSource gateRequestEnd = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
        Task gateRequest = _refreshGate.WaitAsync(gateRequestEnd.Token);
        var saved = false;
        // An unsaved ending is sent after the finally below clears the sign-in, so a browser that reads the sign-in's status
        // when the event arrives finds it over.
        (OperationStatus Status, string StageKey, string? Message, string? Error, Dictionary<string, object?>? Context)? ending = null;
        try
        {
            XboxMsaTokenResponse msaToken;
            _awaitingSignIn = true;
            try
            {
                await EmitAuthStateAsync(
                    reporter.OperationId,
                    OperationStatus.Queued,
                    XboxAwaitingSignInStageKey,
                    "Waiting for Microsoft sign-in...");

                msaToken = await _authClient.PollForTokenAsync(deviceCode, login.ExpiresAtUtc, attempt.Token);
            }
            finally
            {
                _awaitingSignIn = false;
            }

            attempt.Token.ThrowIfCancellationRequested();
            if (!_authStorage.IsIntegrationLoginCurrent(login)) throw new OperationCanceledException();
            // Only the account checks run before the save, so Microsoft's refusal of the account fails the sign-in and the
            // dialog closes as soon as the account is confirmed; the titles are read on the card after the save.
            var account = await _authClient.AuthenticateAccountAsync(
                msaToken.AccessToken!,
                signer,
                attempt.Token);

            attempt.Token.ThrowIfCancellationRequested();
            if (!_authStorage.IsIntegrationLoginCurrent(login)) throw new OperationCanceledException();
            if (!await _authStorage.IsLoginSessionCurrentAsync(login, attempt.Token)) throw new OperationCanceledException();
            await reporter.StartAsync(CreateXboxMappingContext(), login: login);

            long releaseVersion = 0;
            await _authSessionLock.WaitAsync(attempt.Token);
            try
            {
                // A concurrent logout cancels this login's CTS and clears credentials while holding the
                // same lock. Re-check under the lock so we never persist or keep credentials a logout just
                // cleared (which would leave the session in-memory-authenticated with no stored creds).
                if (!ReferenceEquals(_loginReporter, reporter))
                {
                    throw new OperationCanceledException();
                }
                attempt.Token.ThrowIfCancellationRequested();

                // The titles are counted after the save; the same account keeps its last count until then.
                var keptCount = _xuid == account.Xuid ? _gamesDiscovered : 0;
                // Persist credentials (refresh token + device key) for auto-reconnect, atomically with the
                // in-memory state under the lock so logout and login-success are mutually exclusive.
                if (!_authStorage.CompleteIntegrationLogin(login, new XboxAuthData
                {
                    OwnerAccountId = login.AccountId,
                    RefreshToken = msaToken.RefreshToken,
                    DeviceKeyPkcs8 = signer.ExportPkcs8Base64(),
                    DisplayName = account.DisplayName,
                    Xuid = account.Xuid,
                    LastAuthenticated = DateTime.UtcNow,
                    GamesDiscovered = keptCount
                }, () =>
                {
                    _gamesDiscovered = keptCount;
                    _isAuthenticated = true;
                    _loginUnchecked = false;
                    _displayName = account.DisplayName;
                    _xuid = account.Xuid;
                    _lastCollectionUtc = DateTime.UtcNow;
                    // Read under the save's lock, so a logout or an account reset right after the save refuses the count write.
                    releaseVersion = _authStorage.IntegrationReleaseVersion;
                    // Recorded with the save, under the store's lock, so no status read finds the attempt over without
                    // it and a later cancel of the mapping cannot replace it.
                    _authStorage.RecordIntegrationLoginEnding(login, new IntegrationLoginEnding(
                        login.AttemptId, OperationStatus.Completed, "signalr.xbox.mapping.completed"));
                })) throw new OperationCanceledException();
            }
            finally
            {
                _authSessionLock.Release();
            }
            saved = true;
            await EndRefreshGateRequestAsync(gateRequest, gateRequestEnd);
            await EmitAuthStateAsync(reporter.OperationId, OperationStatus.Completed, "signalr.xbox.mapping.completed",
                "Xbox login complete");

            // The sign-in is saved, so the steps below wait on the reporter's token: the card's X, a logout or a shutdown
            // ends them, the device code's limit does not.
            await reporter.ReportAsync(
                5,
                "signalr.xboxMapping.codeAccepted",
                CreateXboxMappingContext());
            (List<CdnInfo> mappedTitles, int failedTitles) = await _authClient.HarvestTitlesAsync(
                account,
                signer,
                reporter.ProgressReport("signalr.xboxMapping.readingLibrary", 5, 60, () => CreateXboxMappingContext()),
                reporter.Token);
            reporter.Token.ThrowIfCancellationRequested();
            int failedSteps = failedTitles > 0 ? 1 : 0;
            // When every title failed there is no new count, so the stored one stays.
            if (mappedTitles.Count > 0 || failedTitles == 0)
            {
                try
                {
                    _authStorage.UpdateAuthData(stored =>
                    {
                        // Another account signed in meanwhile, so this count is not its own.
                        if (stored.Xuid != account.Xuid) throw new OperationCanceledException();
                        stored.GamesDiscovered = mappedTitles.Count;
                        _gamesDiscovered = mappedTitles.Count;
                    }, expectedReleaseVersion: releaseVersion);
                }
                catch (ConflictException)
                {
                    _logger.LogInformation("Xbox sign-in was released during its mapping; the stored count was not written");
                    throw new OperationCanceledException();
                }
            }

            if (mappedTitles.Count > 0)
            {
                await _mappingService.MergeDaemonCatalogAsync(mappedTitles, reporter.Token);
            }
            await reporter.ReportAsync(
                70,
                "signalr.xboxMapping.resolving",
                CreateXboxMappingContext());
            // Naming is best-effort here: the catalog is merged and the renames commit as they go, so a failed step
            // only adds a warning. A cancel still ends it.
            var resolved = 0;
            try
            {
                resolved = await _mappingService.ResolveDownloadsAsync(reporter.Token);
                _logger.LogInformation("Xbox mapping login resolved {Resolved} existing download(s)", resolved);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || ex.InnerException is TimeoutException)
            {
                failedSteps++;
                _logger.LogWarning(ex, "Xbox download naming failed during login");
            }

            await reporter.ReportAsync(
                90,
                "signalr.xboxMapping.backfilling",
                CreateXboxMappingContext(resolved: resolved));
            // The sign-in is saved, so nothing in the banner pass, a cancel or a timeout included, can make it
            // anything but completed; unfinished banners only add a warning.
            var bannersFailed = false;
            try
            {
                bannersFailed = (await _mappingService.BackfillMissingBannerArtAsync(reporter.Token)).Failed > 0;
            }
            catch (Exception ex)
            {
                bannersFailed = true;
                _logger.LogWarning(ex, "Xbox banner-art backfill failed after login");
            }

            if (bannersFailed)
            {
                reporter.SetWarning(new RunWarning(
                    "common.notifications.warnings.xboxBannersNotRefreshed",
                    new Dictionary<string, object?>()));
            }

            if (failedSteps > 0)
            {
                reporter.SetWarning(new RunWarning(
                    "common.notifications.warnings.xboxStepsFailed",
                    new Dictionary<string, object?> { ["count"] = failedSteps }));
            }

            // An account that was signed out, deleted or replaced since the count was stored has no games to count here.
            if (_authStorage.IntegrationReleaseVersion != releaseVersion || _xuid != account.Xuid)
                throw new OperationCanceledException();
            var done = CreateXboxMappingContext(resolved: resolved);
            done["count"] = _gamesDiscovered;
            await reporter.CompleteAsync(success: true, stageKey: "signalr.xboxMapping.mappingDone", context: done);

            _logger.LogInformation("Xbox mapping login complete: {DisplayName}, {Games} games",
                account.DisplayName, mappedTitles.Count);
        }
        catch (Exception ex) when (ex is TimeoutException
            || !saved && ex is OperationCanceledException { InnerException: not TimeoutException }
                && (window.IsCancellationRequested || DateTime.UtcNow >= login.ExpiresAtUtc))
        {
            // The device code's limit ended the sign-in before its account was saved, before or after the person approved
            // it: the app's limit, not the person's cancel, named in the reader's language. The limit's timer runs on a
            // monotonic clock, so a host clock stepped back still reads as the limit; the clock check covers a check that
            // found the code over before the timer's callback ran.
            _logger.LogInformation(ex, "Xbox mapping login expired");
            if (reporter.IsStarted)
            {
                await reporter.CompleteAsync(
                    success: false,
                    error: "errors.integration.attemptExpired",
                    stageKey: "errors.integration.attemptExpired",
                    context: CreateXboxMappingContext());
            }

            ending = (OperationStatus.Failed, "errors.integration.attemptExpired", null, null, null);
        }
        catch (OperationCanceledException ex) when (ex.InnerException is not TimeoutException)
        {
            _logger.LogInformation("Xbox mapping login canceled");
            if (reporter.IsStarted)
            {
                await reporter.CompleteAsync(
                    success: false,
                    canceled: true,
                    context: CreateXboxMappingContext());
            }

            ending = (OperationStatus.Canceled, "signalr.xbox.mapping.canceled", "Xbox login canceled", null, null);
        }
        catch (XboxLogonException ex)
        {
            _logger.LogWarning(ex, "Xbox mapping login failed");
            var mappingContext = CreateXboxMappingContext(errorDetail: ex.Message);
            if (ex.Context is not null)
            {
                foreach (var (key, value) in ex.Context)
                {
                    mappingContext[key] = value;
                }
            }

            if (reporter.IsStarted)
            {
                await reporter.CompleteAsync(
                    success: false,
                    stageKey: ex.StageKey,
                    context: mappingContext);
            }

            ending = (OperationStatus.Failed, ex.StageKey, null, null, mappingContext);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Xbox mapping login failed");
            RunWarning? refusal = RefusalReason(ex);
            if (refusal is not null)
            {
                Dictionary<string, object?> mappingContext = CreateXboxMappingContext();
                foreach (KeyValuePair<string, object?> pair in refusal.Context)
                {
                    mappingContext[pair.Key] = pair.Value;
                }

                if (reporter.IsStarted)
                {
                    await reporter.CompleteFailedAsync(refusal, mappingContext);
                }

                ending = (OperationStatus.Failed, refusal.StageKey, null, null, mappingContext);
            }
            else
            {
                if (reporter.IsStarted)
                {
                    await reporter.CompleteAsync(
                        success: false,
                        error: ex.Message,
                        context: CreateXboxMappingContext(errorDetail: ex.Message));
                }

                ending = (OperationStatus.Failed, "signalr.xbox.mapping.failed", "Xbox login failed", ex.Message, null);
            }
        }
        finally
        {
            try
            {
                await reporter.DisposeAsync();
            }
            finally
            {
                // A saved sign-in ended its request right after the save.
                if (!saved)
                {
                    await EndRefreshGateRequestAsync(gateRequest, gateRequestEnd);
                }

                signer.Dispose();
                lifetime.Dispose();
                window.Dispose();
                // An unsaved ending is recorded before the sign-in stops counting as running; a saved one was recorded with the save.
                if (!saved && ending is { } recorded)
                {
                    _authStorage.RecordIntegrationLoginEnding(login, new IntegrationLoginEnding(
                        login.AttemptId, recorded.Status, recorded.StageKey, recorded.Context));
                }
                _authStorage.FinishIntegrationLogin(login);
                // Without the session lock, which a token renewal holds until Microsoft answers: the sign-in is over now.
                if (ReferenceEquals(_loginReporter, reporter))
                {
                    _loginReporter = null;
                    if (_loginAttempt == login) _loginAttempt = null;
                }
            }
        }

        // A saved sign-in sent its ending right after the save; a failure of the mapping after it belongs to the card.
        if (!saved && ending is { } end)
        {
            await EmitAuthStateAsync(reporter.OperationId, end.Status, end.StageKey, end.Message, end.Error, end.Context);
        }
    }

    /// <summary>
    /// Ends a sign-in's place at the refresh gate: gives the gate back when the sign-in had got it, and leaves the line
    /// when another run still holds it. Called once per sign-in.
    /// </summary>
    private async Task EndRefreshGateRequestAsync(Task gateRequest, CancellationTokenSource gateRequestEnd)
    {
        await gateRequestEnd.CancelAsync();
        // The gate can be handed over while the cancel arrives, so only the finished request says who holds it.
        await gateRequest.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (gateRequest.IsCompletedSuccessfully) _refreshGate.Release();
    }

    /// <summary>
    /// Logs out: cancels any in-flight login poll, clears saved credentials and in-memory auth state,
    /// the in-memory state even when the file write fails.
    /// No Docker container to terminate (the login was daemon-free).
    /// </summary>
    public async Task LogoutAsync(IntegrationCaller? caller = null)
    {
        IntegrationLease release = await _authStorage.BeginIntegrationReleaseAsync(caller);
        try
        {
            await using (release)
            {
                _loginReporter?.RequestCancellation();
                await _authSessionLock.WaitAsync();
                try
                {
                    _authStorage.CompleteIntegrationRelease(release);
                }
                finally { _authSessionLock.Release(); }
            }
        }
        finally
        {
            // Sent once the release has ended, so a page that reads the status on it finds the sign-out over.
            await _notifications.NotifyAdminAsync(SignalREvents.XboxAuthStatusChanged);
        }
    }

    // Called under the store's lock when a sign-out or an account delete removed the login, so it takes no lock of its own.
    private void ClearSession()
    {
        DropSignIn();
        _lastCollectionUtc = null;
    }

    // A refused sign-in runs only this, so it keeps the time of the last collection.
    private void DropSignIn()
    {
        _isAuthenticated = false;
        _loginUnchecked = false;
        _displayName = null;
        _gamesDiscovered = 0;
        _xuid = null;
    }

    /// <summary>
    /// Cancels an in-flight device-code login poll WITHOUT touching saved credentials or the authenticated
    /// session - safe to call when the user closes the login modal. An account that was already signed in
    /// stays signed in; only a pending (not-yet-approved) poll is stopped, which then emits a terminal
    /// "canceled" event. (Distinct from <see cref="LogoutAsync"/>, which also clears credentials.)
    /// </summary>
    public void CancelLogin(IntegrationCaller caller, Guid? attemptId)
        => _authStorage.CancelIntegrationLogin(caller, attemptId, () => _loginReporter?.RequestCancellation());

    public void CancelLogin()
    {
        var login = _loginAttempt;
        if (login is not null) _authStorage.FinishIntegrationLogin(login, () => _loginReporter?.RequestCancellation());
    }

    public void CancelLoginOfSession(Guid sessionId)
        => _authStorage.CancelIntegrationLogin(sessionId, _ => _loginReporter?.RequestCancellation());

    private void CancelDroppedLogin(IntegrationLogin dropped)
    {
        if (_loginAttempt?.AttemptId == dropped.AttemptId)
            _loginReporter?.RequestCancellation();
    }

    /// <summary>
    /// Startup auto-reconnect: silently refreshes the saved MSA refresh token (no browser, no daemon),
    /// rotates the stored token, and marks the session authenticated using the cached catalog counts.
    /// The actual catalog harvest happens on the next scheduled/manual refresh (mirrors Epic).
    /// </summary>
    private async Task TryAutoReconnectAsync()
    {
        CancellationToken cancellationToken = _shutdownCts.Token;
        if (_authStorage.GetCurrentIntegrationSnapshot() is not { } snapshot || string.IsNullOrEmpty(snapshot.Auth.RefreshToken)) return;
        bool statusChanged = false;
        try
        {
            await using IntegrationLease lease = await _authStorage.WaitForIntegrationLoginAsync(waits =>
            {
                if (waits) _logger.LogInformation("The Xbox reconnect waits for another process that uses the saved login");
                return Task.CompletedTask;
            }, cancellationToken);
            // A sign-in that is pending brings its own token.
            if (_authStorage.GetCurrentIntegrationSnapshot() is not { } current) return;
            snapshot = current;
            await RenewTokenAsync(lease, () =>
            {
                statusChanged = true;
                _isAuthenticated = true;
                _displayName = snapshot.Auth.DisplayName;
                _xuid = snapshot.Auth.Xuid;
                // Read again: a sign-in that just finished can have stored its count while Microsoft answered.
                _gamesDiscovered = _authStorage.GetAuthData().GamesDiscovered;
                _lastCollectionUtc = snapshot.Auth.LastAuthenticated;
            }, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (ValidationException)
        {
            // RenewTokenAsync logged the refusal and ended the saved login.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh Xbox mapping session");
            // A kept token whose save failed moved the version, so it stays in force here.
            statusChanged |= _authStorage.RunIfCurrent(snapshot.Version, () =>
            {
                _isAuthenticated = false;
                _loginUnchecked = true;
            });
        }
        finally
        {
            if (statusChanged) PushOrder.Send(() => _notifications.NotifyAdminAsync(SignalREvents.XboxAuthStatusChanged));
        }
    }

    /// <summary>
    /// Sends the saved login for a new token and keeps the answer. The caller holds the login; the session lock is taken
    /// here, after it, as a sign-out takes them. <paramref name="signedIn"/> runs with the new token, also when its save
    /// fails. Null when a sign-out or another account replaced the login. A refused token ends the saved login.
    /// </summary>
    private async Task<XboxMsaTokenResponse?> RenewTokenAsync(
        IntegrationLease lease, Action? signedIn, CancellationToken cancellationToken)
    {
        await _authSessionLock.WaitAsync(cancellationToken);
        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            try
            {
                return await _authStorage.RenewIntegrationLoginAsync(
                    lease,
                    scope.ServiceProvider.GetRequiredService<IHostApplicationLifetime>(),
                    auth => auth.Xuid,
                    (auth, cancellationToken) => _authClient.RefreshAccessTokenAsync(auth.RefreshToken!, cancellationToken),
                    (stored, msaToken) =>
                    {
                        if (!string.IsNullOrEmpty(msaToken.RefreshToken)) stored.RefreshToken = msaToken.RefreshToken;
                        // The refresh stamps this time itself, once its games are stored.
                        if (signedIn is not null) stored.LastAuthenticated = DateTime.UtcNow;
                    },
                    _ =>
                    {
                        _loginUnchecked = false;
                        signedIn?.Invoke();
                    },
                    cancellationToken);
            }
            catch (ValidationException ex)
            {
                _logger.LogWarning(ex, "Xbox refresh token was rejected");
                bool invalidated;
                try
                {
                    invalidated = _authStorage.TryInvalidateAuth(_authStorage.IntegrationVersion, DropSignIn, lease);
                }
                catch (Exception storageEx) when (storageEx is IOException or UnauthorizedAccessException)
                {
                    // The login files stay until a later refusal or sign-out can write the folder again, so still drop
                    // the in-memory sign-in, notify status listeners, and let the refusal reach the caller.
                    _logger.LogError(storageEx, "Xbox refused the saved sign-in, but the login files could not be cleared");
                    DropSignIn();
                    invalidated = true;
                }
                if (invalidated)
                    PushOrder.Send(() => _notifications.NotifyAdminAsync(SignalREvents.XboxAuthStatusChanged));
                throw;
            }
        }
        finally { _authSessionLock.Release(); }
    }

    /// <summary>
    /// Reads the saved login's owned titles and stores their CDN patterns. Returns how many patterns were new and how
    /// many titles could not be read. Throws when Microsoft refuses the saved login, so the run names that reason, and
    /// ends as canceled when the login is signed out or replaced meanwhile. It takes the login only to renew the token and
    /// to store the count; <paramref name="onLoginWait"/> is told true while it waits for that, and false after it.
    /// </summary>
    private async Task<WorkCount> HarvestManagerCatalogAsync(
        Func<int, int, Task> onProgress, Func<bool, Task> onLoginWait, CancellationToken cancellationToken)
    {
        long releaseVersion = _authStorage.IntegrationReleaseVersion;
        if (_authStorage.GetCurrentIntegrationSnapshot() is not (long version, XboxAuthData credentials)
            || string.IsNullOrEmpty(credentials.RefreshToken) || string.IsNullOrEmpty(credentials.DeviceKeyPkcs8))
            return new WorkCount(0, 0);
        void EnsureCurrent()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_authStorage.IsIntegrationCurrent(version)) return;
            // Every saved-login write moves the version, so a new token or a count of this same login keeps the run going;
            // a logout, a pending sign-in or a different account still stops it.
            if (_authStorage.GetCurrentIntegrationSnapshot() is not { } current
                || _authStorage.IntegrationReleaseVersion != releaseVersion
                || current.Auth.Xuid != credentials.Xuid)
            {
                throw new OperationCanceledException();
            }
            version = current.Version;
        }

        XboxMsaTokenResponse msaToken;
        await using (IntegrationLease lease = await _authStorage.WaitForIntegrationLoginAsync(onLoginWait, cancellationToken))
        {
            EnsureCurrent();
            msaToken = await RenewTokenAsync(lease, null, cancellationToken) ?? throw new OperationCanceledException();
        }
        using XblRequestSigner signer = XblRequestSigner.FromPkcs8Base64(credentials.DeviceKeyPkcs8);
        XboxAccountTokens account = await _authClient.AuthenticateAccountAsync(msaToken.AccessToken!, signer, cancellationToken);
        (List<CdnInfo> mappedTitles, int failedTitles) = await _authClient.HarvestTitlesAsync(account, signer, onProgress, cancellationToken);
        EnsureCurrent();
        int newPatterns = mappedTitles.Count > 0
            ? await _mappingService.MergeDaemonCatalogAsync(mappedTitles, cancellationToken)
            : 0;
        // When every title failed there is no new count, so the stored one stays.
        int gamesDiscovered = mappedTitles.Count > 0 || failedTitles == 0 ? mappedTitles.Count : credentials.GamesDiscovered;
        await using (IntegrationLease lease = await _authStorage.WaitForIntegrationLoginAsync(onLoginWait, cancellationToken))
        {
            EnsureCurrent();
            await _authSessionLock.WaitAsync(cancellationToken);
            try
            {
                long? stored;
                do
                {
                    // A finished sign-in can write its own count between the two calls, which only moves the version.
                    EnsureCurrent();
                    stored = _authStorage.TryUpdateAuth(version, auth =>
                    {
                        auth.LastAuthenticated = DateTime.UtcNow;
                        auth.GamesDiscovered = gamesDiscovered;
                        if (!string.IsNullOrEmpty(account.DisplayName)) auth.DisplayName = account.DisplayName;
                        if (!string.IsNullOrEmpty(account.Xuid)) auth.Xuid = account.Xuid;
                    }, () =>
                    {
                        _isAuthenticated = true;
                        if (!string.IsNullOrEmpty(account.DisplayName)) _displayName = account.DisplayName;
                        if (!string.IsNullOrEmpty(account.Xuid)) _xuid = account.Xuid;
                        _gamesDiscovered = gamesDiscovered;
                        _lastCollectionUtc = DateTime.UtcNow;
                    }, lease);
                }
                while (stored is null);
            }
            finally { _authSessionLock.Release(); }
        }
        return new WorkCount(newPatterns, failedTitles);
    }

    private async Task EmitAuthStateAsync(
        Guid operationId,
        OperationStatus status,
        string stageKey,
        string? message = null,
        string? error = null,
        Dictionary<string, object?>? context = null)
    {
        try
        {
            await _notifications.NotifyAllAsync(
                SignalREvents.XboxMappingAuthStateChanged,
                new XboxMappingAuthStateChanged(
                    operationId,
                    status,
                    stageKey,
                    message,
                    error,
                    context));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to emit Xbox auth state ({StageKey})", stageKey);
        }
    }
}
