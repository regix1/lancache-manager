// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Diagnostics;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Middleware;
using LancacheManager.Models;
using SteamKit2;
using SteamKit2.Discovery;

namespace LancacheManager.Core.Services.SteamKit2;

public partial class SteamKit2Service
{
    /// <summary>
    /// Ensures the shared SteamKit2 session is connected and logged on, using the mode picked by
    /// Login() (saved token / anonymous). This is THE entry point for
    /// every flow that needs a session: all transitions are serialized by _sessionGate and
    /// transient CM failures are retried on a different server. A forced reconnect goes to a different
    /// server and is tried once more as a whole when it times out; a first connect is not. A sign-out
    /// cancels every request that began before it, whether it holds the gate or still waits for it.
    /// On final failure the SteamSessionError toast is emitted here (not in the callbacks) and the exception
    /// propagates to the caller, whose own operation lifecycle reports the failure.
    /// Returns the session version captured under the gate so a job can identify its connection.
    /// </summary>
    private async Task<long> EnsureSessionAsync(CancellationToken cancellationToken, bool forceReconnect = false, long? expectedVersion = null)
    {
        CancellationToken signedOut;
        lock (_loginOwnerLock) signedOut = _signOut.Token;
        using CancellationTokenSource untilSignOut = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, signedOut);
        cancellationToken = untilSignOut.Token;

        await _sessionGate.WaitAsync(cancellationToken);
        try
        {
            lock (_loginOwnerLock)
            {
                // A sign-in kept for a code that nobody sent stops holding the session once its window ends, as an
                // ended sign-in does, so the session reconnects on the saved login.
                if (_loginAttempt is { } kept && _loginReporter is null && !_steamAuthRepository.IsIntegrationLoginCurrent(kept))
                    ReleaseLoginOwner(kept);
                if (_loginAttempt is null && !_steamAuthRepository.IsIntegrationCurrent(_sessionAuthVersion))
                {
                    // Only a pending sign-in or a sign-out stops the session here. A save beside it and a container that uses
                    // the saved login do not: the logon below reads the login again.
                    if (_steamAuthRepository.GetCurrentIntegrationSnapshot() is null) throw new OperationCanceledException();
                    var previous = _steamClient;
                    InitializeSteamClient();
                    _sessionCredential = null;
                    _isLoggedOn = false;
                    previous?.Disconnect();
                }
            }
            // Another caller may finish the handoff while this request waits for the gate.
            if (expectedVersion.HasValue && expectedVersion.Value != Interlocked.Read(ref _sessionVersion))
                forceReconnect = false;
            var sessionMatchesMode = HasSessionMode(UseAnonymousSession());
            if (!forceReconnect && sessionMatchesMode && _isLoggedOn && _steamClient?.IsConnected == true)
            {
                return Interlocked.Read(ref _sessionVersion);
            }

            if (forceReconnect || (_isLoggedOn && !sessionMatchesMode))
            {
                // The caller saw the CM drop its job while the socket stayed up. The session
                // looks healthy but the server is bad - rotate instead of reusing it. A mere change
                // of the session's kind has nothing against the server.
                if (forceReconnect) DropSilentServerLocked();
                await ResetConnectionLockedAsync(cancellationToken);
            }

            try
            {
                await LogonLockedAsync(details: null, cancellationToken);
            }
            catch (Exception ex) when (forceReconnect
                && ex is TimeoutException or ServiceUnavailableException { InnerException: TimeoutException })
            {
                // The caller is in the middle of its work, which one silent server must not end.
                _logger.LogWarning(ex, "Steam did not answer the reconnect in time - trying once more on a different CM server");
                DropSilentServerLocked();
                await ResetConnectionLockedAsync(cancellationToken);
                await LogonLockedAsync(details: null, cancellationToken);
            }
            return Interlocked.Read(ref _sessionVersion);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Steam session transition failed");
            _lastErrorMessage = ex.Message;
            NotifySessionError(ex);
            throw;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <summary>
    /// The session engine: connect if needed, fire the logon, await the result, and rotate to a
    /// different CM server on transient failures (bounded by MaxLogonAttempts). Must be called
    /// while holding _sessionGate. When details is null, Login() picks the mode; otherwise the
    /// explicit LogOnDetails are used (interactive auth logging on with a fresh refresh token).
    /// A disconnect that lands mid-handshake faults the pending wait with
    /// SteamConnectionLostException, which is just another transient failure here.
    /// </summary>
    private async Task LogonLockedAsync(SteamUser.LogOnDetails? details, CancellationToken cancellationToken, TimeSpan? logonTimeout = null)
    {
        await RetryOnBusyCmLockedAsync(async () =>
        {
            await ConnectToSteamAsync(_sessionStepLimit, cancellationToken);

            _loggedOnTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (details != null)
            {
                lock (_loginOwnerLock)
                {
                    _sessionCredential = null;
                }
                _steamUser!.LogOn(details);
                _logger.LogInformation(
                    "SteamKit2 auth-flow login with LoginID: {LoginID} (0x{LoginIDHex:X8}) for user: {Username}",
                    _steamLoginId, _steamLoginId, details.Username);
            }
            else
            {
                Login();
            }

            await WaitWithTimeoutAsync(_loggedOnTcs, logonTimeout ?? _sessionStepLimit, cancellationToken, "Logging into Steam");
            Interlocked.Increment(ref _sessionVersion);
            return true;
        }, "Steam logon", cancellationToken);
    }

    /// <summary>
    /// Opens a Steam CM connection if needed and waits up to <paramref name="timeout"/> for it. A server
    /// that says nothing for half of that time is left for a different one, which gets what is left of it.
    /// A timeout of both or a disconnect before connecting becomes a keyed unreachable failure; logon
    /// rejections and caller cancellations pass through unchanged.
    /// </summary>
    private async Task ConnectToSteamAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (_steamClient?.IsConnected == true)
        {
            return;
        }

        long started = Stopwatch.GetTimestamp();
        bool readsServerList = false;
        for (bool lastTry = false; ; lastTry = true)
        {
            _connectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!readsServerList)
            {
                _logger.LogInformation("Connecting to Steam...");
                _steamClient!.Connect();
            }
            else if (_steamClient!.IsConnected)
            {
                _connectedTcs.TrySetResult();
                return;
            }
            try
            {
                TimeSpan wait = lastTry ? timeout - Stopwatch.GetElapsedTime(started) : timeout / 2;
                await WaitWithTimeoutAsync(_connectedTcs, wait, cancellationToken, "Connecting to Steam");
                return;
            }
            catch (TimeoutException ex) when (!lastTry)
            {
                // Without an endpoint SteamKit still reads its server list. There is no server to leave yet, and a new
                // connect or a disconnect would block until the list is there, so the wait goes on for this connect.
                readsServerList = _steamClient!.CurrentEndPoint is null;
                if (readsServerList) continue;

                _logger.LogWarning(ex, "Steam did not answer the connect in time - trying once more on a different CM server");
                DropSilentServerLocked();
                await ResetConnectionLockedAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is TimeoutException or SteamConnectionLostException)
            {
                // Left open, this connect would end by a disconnect that fails the next one.
                DropSilentServerLocked();
                throw new ServiceUnavailableException("LANCache Manager could not reach Steam.", ex)
                {
                    StageKey = HttpClientExtensions.HostUnreachableStageKey,
                    Context = new Dictionary<string, object?> { ["host"] = "Steam" }
                };
            }
            catch (OperationCanceledException)
            {
                // The same for a connect that nobody waits for anymore. Its server had less than its time to answer, so it
                // keeps its place in the list.
                if (_steamClient!.CurrentEndPoint is not null)
                {
                    _intentionalDisconnect = true;
                    _steamClient.Disconnect();
                }
                throw;
            }
        }
    }

    /// <summary>
    /// The single CM-rotation retry policy: runs one session step (logon or credentials poll),
    /// rotating to a different CM server between attempts when the current one fails transiently.
    /// Must be called while holding _sessionGate.
    /// </summary>
    private async Task<T> RetryOnBusyCmLockedAsync<T>(Func<Task<T>> step, string stepName, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await step();
            }
            catch (Exception ex) when (attempt < MaxLogonAttempts && IsTransientSessionFailure(ex))
            {
                _logger.LogWarning(ex,
                    "{Step} hit a busy Steam server (attempt {Attempt}/{MaxAttempts}) - rotating to a different CM server",
                    stepName, attempt, MaxLogonAttempts);
                DropSilentServerLocked();
                await ResetConnectionLockedAsync(cancellationToken);
            }
        }
    }

    /// <summary>
    /// Steam refuses the account or this address for a while because of too many sign-ins.
    /// </summary>
    private static bool IsTooManyAttempts(EResult result) =>
        result is EResult.RateLimitExceeded or EResult.AccountLoginDeniedThrottle;

    /// <summary>
    /// Transient session-step failures a CM rotation can fix: a dropped connection, a dropped
    /// auth job, or a busy-server logon result. Credential/permission rejections are not here.
    /// </summary>
    private static bool IsTransientSessionFailure(Exception ex) =>
        ex is SteamConnectionLostException
            or AsyncJobFailedException
            or SteamLogonException { IsTransient: true }
            or ServiceUnavailableException { StageKey: HttpClientExtensions.HostUnreachableStageKey, InnerException: SteamConnectionLostException };

    /// <summary>
    /// True when an exception from a PICS operation means the Steam session could not be
    /// re-established (RunPicsWithRecoveryAsync exhausted its retries or the re-logon was
    /// rejected). Every subsequent operation would fail the same way, so batch loops must
    /// rethrow these instead of logging-and-continuing.
    /// </summary>
    private static bool IsSessionFatal(Exception ex) =>
        ex is SteamLogonException or SteamConnectionLostException or AsyncJobFailedException or TimeoutException
            or ServiceUnavailableException { StageKey: HttpClientExtensions.HostUnreachableStageKey };

    /// <summary>
    /// Drops the current connection (if any) and gives the disconnect time to arrive. The next connect goes to a
    /// different CM server only after DropSilentServerLocked, or when the server itself hung up.
    /// Must be called while holding _sessionGate. After TryAnotherCM the CM usually disconnects
    /// us itself; after a dropped auth job we are still connected to the same bad server.
    /// </summary>
    private async Task ResetConnectionLockedAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _sessionVersion);
        if (_steamClient?.IsConnected == true)
        {
            _intentionalDisconnect = true;
            _steamClient.Disconnect();
        }

        // Give the disconnect a moment to settle before the next attempt reconnects
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
    }

    /// <summary>
    /// Drops the server that did not answer, or that the caller has to leave, and puts its host last in SteamKit's list.
    /// SteamKit counts a server as bad only when that server ends the connection, so after a disconnect of ours the next
    /// connect would go to the same one. A connect that never finished is dropped here too: left to the next connect, its
    /// disconnect would fail that one. Must be called while holding _sessionGate.
    /// </summary>
    private void DropSilentServerLocked()
    {
        if (_steamClient?.CurrentEndPoint is not { } silent) return;

        ServerRecord[] servers = _steamClient.Servers.GetAllEndPoints();
        string? silentHost = servers.FirstOrDefault(server => server.EndPoint.Equals(silent))?.GetHost();
        _steamClient.Servers.ReplaceList(servers.OrderBy(server => server.GetHost() == silentHost), writeProvider: false);
        _intentionalDisconnect = true;
        _steamClient.Disconnect();
    }

    /// <summary>
    /// Emits the SteamSessionError toast for a failed session transition. Called once per
    /// operation at the point we give up - never from the SteamKit2 callbacks, so retries
    /// don't spam the frontend. Connect timeouts emit the unreachable toast; logon timeouts
    /// and cancellations surface through the calling operation's own error path instead.
    /// </summary>
    private void NotifySessionError(Exception ex)
    {
        if (ex is SteamLogonException logonEx)
        {
            _notifications.NotifyAllFireAndForget(SignalREvents.SteamSessionError, new
            {
                errorType = logonEx.ErrorType,
                titleStageKey = SessionErrorTitleKey(logonEx.ErrorType),
                stageKey = logonEx.StageKey,
                context = new Dictionary<string, object?> { ["result"] = logonEx.Result },
                result = logonEx.Result,
                extendedResult = logonEx.ExtendedResult,
                timestamp = DateTime.UtcNow,
                wasRebuildActive = IsRebuildRunning
            });
        }
        else if (ex is SteamConnectionLostException)
        {
            _notifications.NotifyAllFireAndForget(SignalREvents.SteamSessionError, new
            {
                errorType = "ConnectionFailed",
                titleStageKey = SessionErrorTitleKey("ConnectionFailed"),
                stageKey = "signalr.steamSession.reconnectFailed",
                context = new Dictionary<string, object?> { ["maxAttempts"] = MaxLogonAttempts },
                timestamp = DateTime.UtcNow,
                wasRebuildActive = IsRebuildRunning
            });
        }
        else if (ex is ServiceUnavailableException { StageKey: HttpClientExtensions.HostUnreachableStageKey } unreachable)
        {
            _notifications.NotifyAllFireAndForget(SignalREvents.SteamSessionError, new
            {
                errorType = "ConnectionFailed",
                titleStageKey = SessionErrorTitleKey("ConnectionFailed"),
                stageKey = HttpClientExtensions.HostUnreachableStageKey,
                context = unreachable.Context,
                timestamp = DateTime.UtcNow,
                wasRebuildActive = IsRebuildRunning
            });
        }
    }

    /// <summary>
    /// Maps an errorType to the i18n key for the toast's title, so the frontend renders the
    /// title with one lookup instead of re-deriving it from errorType. The keys exist in both
    /// locales under signalr.steamSession.errorTitle. Internal +
    /// <c>InternalsVisibleTo("LancacheManager.Tests")</c> so a test can resolve every returned
    /// key against the locale files - the frontend lint never reads .cs strings.
    /// </summary>
    internal static string SessionErrorTitleKey(string errorType) => errorType switch
    {
        "SessionReplaced" or "LoggedInElsewhere" => "signalr.steamSession.errorTitle.sessionReplaced",
        // No SteamSessionError emitter builds this errorType - an auto-logout travels on its own
        // SteamAutoLogout event. Kept so the mapping stays complete if one ever routes here.
        "AutoLogout" => "signalr.steamSession.errorTitle.autoLogout",
        "InvalidCredentials" or "AuthenticationRequired" or "SessionExpired" => "signalr.steamSession.errorTitle.authRequired",
        "ServerUnavailable" or "ServiceUnavailable" => "signalr.steamSession.errorTitle.serviceUnavailable",
        "RateLimited" => "signalr.steamSession.errorTitle.rateLimited",
        _ => "signalr.steamSession.errorTitle.generic"
    };

    /// <summary>
    /// Determines which login mode to use and fires the appropriate SteamUser logon call.
    /// Synchronous (void) by design - only LogonLockedAsync calls this, and it awaits the logon
    /// result separately via _loggedOnTcs.
    /// </summary>
    private void Login()
    {
        lock (_loginOwnerLock)
        {
            _sessionCredential = null;
        }

        // The login is read last, so a sign-in that starts during the check before it is still seen here.
        if (!UseAnonymousSession() && _steamAuthRepository.GetCurrentIntegrationSnapshot() is { } snapshot
            && snapshot.Auth.RefreshToken is { Length: > 0 } refreshToken
            && snapshot.Auth.Mode == SteamAuthMode.Authenticated.ToWireString())
        {
            var username = snapshot.Auth.Username;
            lock (_loginOwnerLock)
            {
                _sessionCredential = (snapshot.Auth.OwnerAccountId, refreshToken);
                _sessionAuthVersion = snapshot.Version;
            }
            _logger.LogInformation("Logging in with saved refresh token for user: {Username}", username);
            _steamUser!.LogOn(new SteamUser.LogOnDetails
            {
                Username = username,
                AccessToken = refreshToken,
                ShouldRememberPassword = true,
                LoginID = _steamLoginId
            });
            _logger.LogInformation("SteamKit2 authenticated login with LoginID: {LoginID} (0x{LoginIDHex:X8}) for user: {Username}", _steamLoginId, _steamLoginId, username);
            return;
        }

        _logger.LogInformation("Logging in anonymously...");
        _steamUser!.LogOnAnonymous();
        _logger.LogInformation("SteamKit2 anonymous login (no LoginID)");
    }

    private bool UseAnonymousSession() =>
        _sessionReplaced || _hasPendingLoginOwner || !IsSteamAuthenticated;

    // A connect or logon still being waited on under the session gate owns the callbacks that answer it: a sign-in that
    // starts, ends or is kept while it waits never changes which session that connect is for, and the next
    // EnsureSessionAsync catches the session up. A wait that gave up cancels its source, so it owns nothing after.
    private bool HasCurrentSteamSession() =>
        _connectedTcs is { Task.IsCompleted: false } || _loggedOnTcs is { Task.IsCompleted: false }
        || (_loginAttempt is { } login
            ? _steamAuthRepository.IsIntegrationLoginCurrent(login)
            : _steamAuthRepository.IsIntegrationCurrent(_sessionAuthVersion));

    private bool HasSessionMode(bool anonymous) =>
        _steamClient?.SteamID?.AccountType == (anonymous ? EAccountType.AnonUser : EAccountType.Individual);

    private async Task WaitWithTimeoutAsync(TaskCompletionSource source, TimeSpan timeout, CancellationToken cancellationToken, string operationName = "Steam operation")
    {
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        var completedTask = await Task.WhenAny(source.Task, Task.Delay(Timeout.Infinite, cts.Token));

        if (completedTask != source.Task)
        {
            // A wait given up on cancels its source, so the callbacks that would have answered it stop counting as
            // a connect's own (HasCurrentSteamSession).
            source.TrySetCanceled(cancellationToken);

            // The caller canceled (request aborted / rebuild canceled) - report that, not a timeout
            cancellationToken.ThrowIfCancellationRequested();

            var errorMessage = $"{operationName} timed out after {timeout.TotalSeconds} seconds. This may indicate Steam servers are busy or your network connection is unstable.";
            _logger.LogWarning("{Operation} timed out after {Seconds}s", operationName, timeout.TotalSeconds);
            throw new TimeoutException(errorMessage);
        }

        await source.Task; // Rethrow if faulted
    }

    private void OnConnected(SteamClient.ConnectedCallback callback)
    {
        if (!HasCurrentSteamSession()) return;
        _logger.LogInformation("Connected to Steam");
        _connectedTcs?.TrySetResult();
    }

    private void OnDisconnected(SteamClient.DisconnectedCallback callback)
    {
        if (!HasCurrentSteamSession()) return;
        // Log as info if intentional, warning if unexpected
        if (_intentionalDisconnect)
        {
            _logger.LogInformation("Disconnected from Steam (intentional)");
            _intentionalDisconnect = false;
        }
        else
        {
            _logger.LogWarning("Disconnected from Steam");
        }
        lock (_loginOwnerLock)
        {
            _isLoggedOn = false;
        }

        // Fault any pending session waits so their owner reacts: LogonLockedAsync treats this as
        // a transient failure and rotates CM servers; a PICS batch re-establishes the session via
        // EnsureSessionAsync and retries. All reconnection lives in those owning flows - this
        // callback never schedules its own Connect().
        FailConnectionTasks(new SteamConnectionLostException("Disconnected from Steam"));
    }

    private void OnLoggedOn(SteamUser.LoggedOnCallback callback)
    {
        lock (_loginOwnerLock)
        {
            if (!HasCurrentSteamSession()) return;
            if (callback.Result is EResult.LogonSessionReplaced or EResult.LoggedInElsewhere)
            {
                HandleSessionLoss(callback.Result);
                return;
            }
            if (callback.Result == EResult.OK)
            {
                _isLoggedOn = true;
                _loggedOnTcs?.TrySetResult();
                _logger.LogInformation("Successfully logged onto Steam!");
                _logger.LogInformation("Steam login succeeded. Active LoginID: {LoginID} (0x{LoginIDHex:X8}), IsAuthenticated: {IsAuth}", _steamLoginId, _steamLoginId, HasReadableSteamLogin);
            }
            else
            {
                _isLoggedOn = false;
                if (callback.Result is EResult.InvalidPassword or EResult.AccountLogonDenied or EResult.Expired
                    or EResult.AccessDenied or EResult.Revoked or EResult.InvalidSignature)
                {
                    if (ClearSteamCredentials(invalidateSavedLogin: true))
                    {
                        NotifyAutoLogout("Steam did not accept the saved sign-in. Please sign in again.", "InvalidCredentials");
                    }
                }
                // Create user-friendly error messages for common login failures
                var (errorType, errorMessage) = callback.Result switch
                {
                    // Steam answers InvalidPassword both to a mistyped password on a first sign-in and to
                    // a stored session that has run out, and the person on the other end cannot tell which.
                    // Naming only the stored session ("expired", "re-authenticate") was wrong for the far
                    // more common first case, so this says what Steam did and what to check, which is the
                    // right instruction either way.
                    EResult.InvalidPassword => (
                        "InvalidCredentials",
                        "Steam did not accept that sign-in. Check your account name and password."
                    ),
                    EResult.AccountLogonDenied => (
                        "AuthenticationRequired",
                        "Steam Guard authentication is required. Please re-authenticate with your Steam account."
                    ),
                    EResult.TryAnotherCM => (
                        "ServerUnavailable",
                        "Steam's servers are busy right now. This is temporary, please wait a moment and try again."
                    ),
                    EResult.ServiceUnavailable => (
                        "ServiceUnavailable",
                        "Steam service is temporarily unavailable. Please try again later."
                    ),
                    _ when IsTooManyAttempts(callback.Result) => (
                        "RateLimited",
                        "Too many login attempts. Please wait a few minutes before trying again."
                    ),
                    EResult.Expired or EResult.AccessDenied or EResult.Revoked or EResult.InvalidSignature => (
                        "SessionExpired",
                        "Your Steam session has expired. Please re-authenticate with your Steam account."
                    ),
                    _ => (
                        "LoginFailed",
                        $"Unable to log into Steam: {callback.Result}. Please try again or re-authenticate."
                    )
                };

                // TryAnotherCM/ServiceUnavailable mean this particular CM server can't serve us right
                // now - a reconnect (which rotates to a different server) is the documented remedy.
                // TryAnotherCM keeps the friendly serverBusy stageKey instead of echoing the raw enum.
                var isTransientServerFailure = callback.Result is EResult.TryAnotherCM or EResult.ServiceUnavailable;
                var stageKey = callback.Result == EResult.TryAnotherCM
                    ? "signalr.steamSession.serverBusy"
                    : IsTooManyAttempts(callback.Result)
                        ? "errors.steam.tooManyAttempts"
                        : "signalr.steamSession.loginFailed";

                _lastErrorMessage = errorMessage;
                _logger.LogError("Unable to logon to Steam: {Result} / {ExtendedResult}", callback.Result, callback.ExtendedResult);

                // Fault the pending logon wait with the friendly per-result message (not the raw
                // enum). The owning flow retries transient failures on a different CM server, emits
                // the SteamSessionError toast if it gives up, and its operation lifecycle (rebuild
                // terminal emit / login modal response) reports the failure - nothing else happens
                // in this callback.
                _loggedOnTcs?.TrySetException(new SteamLogonException(
                    errorMessage,
                    errorType,
                    stageKey,
                    callback.Result.ToString(),
                    callback.ExtendedResult.ToString(),
                    isTransientServerFailure));
            }
        }
    }

    private void OnLoggedOff(SteamUser.LoggedOffCallback callback) => HandleSessionLoss(callback.Result);

    private void HandleSessionLoss(EResult result)
    {
        lock (_loginOwnerLock)
        {
            if (!HasCurrentSteamSession()) return;
            _logger.LogWarning("Logged off of Steam: {Result}", result);
            _isLoggedOn = false;

            // Handle specific logoff reasons with user-friendly messages
            var (errorType, errorMessage, shouldCancelRebuild, isSessionReplaced) = result switch
            {
                EResult.LogonSessionReplaced => (
                    "SessionReplaced",
                    "Steam ended the current connection. Your saved sign-in is still available. Retry the operation.",
                    true,
                    true
                ),
                EResult.LoggedInElsewhere => (
                    "LoggedInElsewhere",
                    "Steam ended the current connection. Your saved sign-in is still available. Retry the operation.",
                    true,
                    true
                ),
                EResult.AccountLogonDenied => (
                    "AuthenticationRequired",
                    "Steam authentication is required. Please re-authenticate with your Steam account.",
                    true,
                    false
                ),
                EResult.InvalidPassword => (
                    "InvalidCredentials",
                    "Your Steam credentials are no longer valid. Please re-authenticate with your Steam account.",
                    true,
                    false
                ),
                EResult.Expired => (
                    "SessionExpired",
                    "Your Steam session has expired. Please re-authenticate with your Steam account.",
                    true,
                    false
                ),
                _ => (
                    "Disconnected",
                    $"Disconnected from Steam: {result}",
                    false,
                    false
                )
            };

            if (isSessionReplaced)
            {
                _logger.LogWarning("Steam session was replaced by another login. Our LoginID: {LoginID} (0x{LoginIDHex:X8}). Switching to anonymous mode and failing the operation.", _steamLoginId, _steamLoginId);

                _sessionReplaced = true;
            }

            // For credential-invalidating errors, clear stored credentials and notify frontend
            if (errorType is "InvalidCredentials" or "AuthenticationRequired" or "SessionExpired")
            {
                _logger.LogWarning("Steam credentials are no longer valid ({ErrorType}). Clearing stored credentials.", errorType);
                if (ClearSteamCredentials(invalidateSavedLogin: true))
                {
                    NotifyAutoLogout(errorMessage, errorType);
                }
            }

            var stageKey = isSessionReplaced
                ? "signalr.steamSession.savedSignInPreserved"
                : "signalr.steamSession.disconnected";
            FailConnectionTasks(new SteamLogonException(errorMessage, errorType, stageKey,
                result.ToString(), result.ToString(), false));

            // Send SignalR notification for significant errors
            // Skip if a crawl is running - DepotMappingComplete will convey the error to avoid duplicate notifications
            if (shouldCancelRebuild)
            {
                _lastErrorMessage = errorMessage;

                if (!_picsCrawlRunning)
                {
                    _notifications.NotifyAllFireAndForget(SignalREvents.SteamSessionError, new
                    {
                        errorType,
                        titleStageKey = SessionErrorTitleKey(errorType),
                        stageKey,
                        context = new Dictionary<string, object?> { ["result"] = result.ToString() },
                        result = result.ToString(),
                        timestamp = DateTime.UtcNow,
                        wasRebuildActive = false
                    });
                }

                // Cancel the crawl if one is active; the other depot runs do not use the session
                if (_picsCrawlRunning)
                {
                    _logger.LogError("Steam session error during active rebuild: {ErrorType} - {Message}", errorType, errorMessage);
                    var operationId = _currentPicsOperationId;
                    if (!operationId.HasValue && _currentMappingReporter is { IsStarted: true } reporter)
                    {
                        operationId = reporter.OperationId;
                    }

                    if (operationId.HasValue && operationId.Value != Guid.Empty)
                    {
                        _depotRunFailures[operationId.Value] = errorMessage;
                    }
                    try
                    {
                        _currentRebuildCts?.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // A run that ended between the read and the cancel has nothing left to stop.
                    }
                }
            }
        }
    }

    /// <summary>
    /// Helper method to disconnect from Steam properly
    /// </summary>
    private async Task DisconnectAsync()
    {
        if (_steamClient?.IsConnected == true)
        {
            _steamUser?.LogOff();
            await Task.Delay(1000);
            _steamClient.Disconnect();
        }
    }

}
