// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Models;
using System.Text.Json;

namespace LancacheManager.Core.Services;

public abstract partial class PrefillDaemonServiceBase
{
    #region Socket Event Handlers

    /// <summary>
    /// Handles credential challenge events from socket communication.
    /// Protected (not private) so tests can invoke it directly via a subclass seam, mirroring
    /// FailLoginFastAsync's accessibility widening in PersistentLoginChallengeResumeTests.cs -
    /// production session creation wires this to <c>IDaemonClient.OnCredentialChallenge</c>, which
    /// a test harness that injects a session directly bypasses.
    /// </summary>
    protected async Task OnCredentialChallengeAsync(DaemonSession session, CredentialChallenge challenge)
    {
        try
        {
            // A challenge can still arrive from a daemon
            // client whose session was already terminated/replaced - the client read loop delivering a
            // waiting "username" challenge right after Stop removed the session, just as a fresh
            // container becomes the service's active session. Writing it to PendingLoginChallenge or
            // broadcasting it would repopulate a dead session's state and let that stale challenge leak
            // toward the replacement (the "Received waiting challenge for session <dead>" anomaly).
            // Ignore any challenge whose session is no longer the live, Active session under its id.
            if (!_sessions.TryGetValue(session.Id, out var liveSession)
                || !ReferenceEquals(liveSession, session)
                || session.Status != DaemonSessionStatus.Active
                || session.AdmissionClosed)
            {
                _logger.LogWarning(
                    "Ignoring credential challenge {ChallengeId} ({CredentialType}) for session {SessionId}: " +
                    "session is no longer the active live session (status {Status})",
                    challenge.ChallengeId, challenge.CredentialType, session.Id, session.Status);
                return;
            }

            lock (session.PrefillLock)
            {
                if (!IsSessionLive(session) || session.Status != DaemonSessionStatus.Active ||
                    session.AdmissionClosed || session.LoginCanceling ||
                    session.LoginCancelTask is not null ||
                    session.SuppressLoginChallengePublication ||
                    (challenge.LoginAttempt is { } attempt && attempt != session.LoginAttempt) ||
                    (!string.IsNullOrEmpty(session.LastConsumedLoginChallengeId) &&
                     string.Equals(challenge.ChallengeId, session.LastConsumedLoginChallengeId, StringComparison.Ordinal)))
                {
                    return;
                }
                session.LoginSettled = false;

                // A daemon that advertises phoneApprovalCode asks for a code while Steam waits for the phone approval.
                // That ask belongs to the wait: the sign-in stays a phone wait with the wait's own deadline.
                if (challenge.CredentialType == "2fa" && session.AuthState == DaemonAuthState.DeviceConfirmationRequired
                    && session.Capabilities?.Features?.Contains("phoneApprovalCode", StringComparer.Ordinal) == true)
                    challenge.DuringPhoneApproval = true;

                session.AuthState = AuthStateForChallenge(challenge, session.AuthState);

                if (challenge.ExpiresAt != default && !challenge.DuringPhoneApproval)
                {
                    session.LoginExpiresAtUtc = challenge.ExpiresAt;
                }

                session.PendingLoginChallenge = challenge;
                challenge.OperationId = session.LoginOperationId?.ToString();
                challenge.LoginAttempt = session.LoginAttempt;
            }

            await NotifyCredentialChallengeAsync(session, challenge);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error handling socket credential challenge for session {SessionId}", session.Id);
        }
    }

    private static DaemonAuthState AuthStateForChallenge(CredentialChallenge challenge, DaemonAuthState currentAuthState)
        => challenge.DuringPhoneApproval
            ? currentAuthState
            : challenge.CredentialType switch
            {
                "username" => DaemonAuthState.UsernameRequired,
                "password" => DaemonAuthState.PasswordRequired,
                "2fa" => DaemonAuthState.TwoFactorRequired,
                "steamguard" => DaemonAuthState.SteamGuardRequired,
                "device-confirmation" => DaemonAuthState.DeviceConfirmationRequired,
                "authorization-url" => DaemonAuthState.AuthorizationUrlRequired,
                _ => currentAuthState
            };

    /// <summary>
    /// Applies a daemon status. A status read passes <paramref name="signOutCount"/> and
    /// <paramref name="signInCount"/>, the session's <see cref="DaemonSession.SignOutCount"/> and
    /// <see cref="DaemonSession.SignInCount"/> taken before the read; a pushed status passes null.
    /// </summary>
    private async Task ApplyStatusAsync(DaemonSession session, DaemonStatus status, int? signOutCount, int? signInCount = null)
    {
        try
        {
            DaemonAuthState previousAuthState;
            DaemonAuthState newAuthState;
            var cancelMarkCleared = false;
            var witnessArmed = false;
            bool restarted = false;
            // Post-detach/replace/terminate guard: daemon event callbacks are dispatched fire-and-forget,
            // so a status event still in flight can arrive after this session was detached at shutdown, replaced
            // (error-state), or terminated. Ignore it before any DB write / broadcast if it is no longer
            // the live registered instance for its id. Re-checked after each await below so a callback that
            // escaped the bounded teardown drain (took longer than the timeout) cannot resurrect teardown
            // state (mirrors the OnCredentialChallengeAsync guard above). A logout's closure lets the daemon's status
            // through: a daemon that signed out stays signed out when the logout then fails or is aborted. The check
            // holds the lock the logout writes its pair under, so it never sees the closure without the logout.
            lock (session.PrefillLock)
            {
                if (!IsSessionLive(session) || session.AdmissionClosed && !session.LoggingOut)
                {
                    return;
                }
                // A signed-in answer read before a sign-out was applied is older than that sign-out.
                if (signOutCount is { } readFrom && status.Status == "logged-in" && session.SignOutCount != readFrom)
                {
                    return;
                }
                // A non-logged-in answer read before a sign-in was applied is older than that sign-in.
                if (signInCount is { } signInReadFrom && status.Status != "logged-in" && session.SignInCount != signInReadFrom)
                {
                    return;
                }

                // Pushed while a person's sign-in runs that has not signed in itself, it speaks of the account before that
                // sign-in: the daemon sends it right after it took the new login command. The sign-in, its prompt and its
                // card stay; only a signed-in answer read before this refusal is outdated by it.
                if (status.Status == "auth-required"
                    && signOutCount is null
                    && session.LoginOperationId is not null
                    && session.SignInCount == session.SignInCountAtLoginStart)
                {
                    session.SignOutCount++;
                    return;
                }

                bool differentInstance = status.DaemonInstanceId is { } reportedInstance
                    && session.Capabilities?.DaemonInstanceId is { } sessionInstance
                    && reportedInstance != sessionInstance;
                restarted = differentInstance || session.DaemonRestarted;
                // A read naming another process is not a status of the process Capabilities tracks; every other
                // applied status (including a push or a signed-in report from the new process) clears the mark.
                if (!differentInstance)
                {
                    session.DaemonRestarted = false;
                }

                previousAuthState = session.AuthState;
                var reportedAuthState = status.Status switch
                {
                    // The Epic and Xbox daemons push auth-required when the account they are signed in with is refused.
                    "awaiting-login" or "auth-required" => DaemonAuthState.NotAuthenticated,
                    "not-logged-in" when Platform.RequiresLogin() => DaemonAuthState.NotAuthenticated,
                    "logged-in" => DaemonAuthState.Authenticated,
                    _ => session.AuthState
                };

                // The stored mark is the keep, including before the in-memory set is filled. A logged-in
                // report must not sign the container in, count a sign-in, end the drop retry, settle the
                // login, or clear the mark. A report after this cancel has settled remembers that the
                // daemon reached signed-in, so a later connection drop can clear the mark and sign in once.
                // IsInitialized marks the daemon's startup snapshot (GetStatus reads isInitialized). It is
                // not a finished sign-in, so it never arms the drop for this cancel.
                // A sign-in the daemon finishes while this cancel is still running arms it too: a cancel
                // cannot undo a finished sign-in, so no drop code for this cancel follows it.
                var keepPersonCancel = session.LoginCanceledByPerson
                    && reportedAuthState == DaemonAuthState.Authenticated;
                if (keepPersonCancel)
                {
                    if (!session.LoggedInWhilePersonCanceled && status.IsInitialized != true)
                    {
                        session.LoggedInWhilePersonCanceled = true;
                        witnessArmed = true;
                    }
                    newAuthState = DaemonAuthState.NotAuthenticated;
                    session.AuthState = newAuthState;
                }
                else
                {
                    newAuthState = reportedAuthState;
                    session.AuthState = newAuthState;
                    // Any sign-in ends the retry for the drop before it. A retry still waiting returns at its
                    // next wake, and the next drop starts its own retry with the first wait. Only a change into
                    // signed in is a new sign-in: a status read or a repeated report of a container already
                    // signed in is the same one.
                    if (newAuthState == DaemonAuthState.Authenticated)
                    {
                        if (previousAuthState != DaemonAuthState.Authenticated) session.SignInCount++;
                        session.SignInAgainAfterDrop = null;
                        // The log-off mark goes with them: a log-off reported during a sign-in that then worked is over.
                        cancelMarkCleared = session.LoginCanceledByPerson || session.LoggedInWhilePersonCanceled
                            || session.SignedOut || _loginStateRowsOutOfDate.ContainsKey(session.Id);
                        session.LoginCanceledByPerson = false;
                        session.LoggedInWhilePersonCanceled = false;
                        session.SignedOut = false;
                    }
                    else if (previousAuthState == DaemonAuthState.Authenticated)
                    {
                        session.SignOutCount++;
                    }

                    // The Steam, Epic and Xbox daemons report a refused sign-in as "awaiting-login" with the
                    // `login-failed` error code. Steam sends no code when an approval or a prompt ran out of time, and
                    // an older Steam daemon sends none at all. Record the failure text before the auth-state change
                    // ends the tracked sign-in, and clear any cached prompt so the next start begins a fresh sign-in
                    // instead of resuming a dead prompt.
                    if (newAuthState == DaemonAuthState.NotAuthenticated)
                    {
                        // A daemon that cannot read its own saved login says so beside either error code, and that reason
                        // names what to repair. It also counts while a person's "Use my saved login" suppresses prompts,
                        // because the daemon reads its own file first. The Steam daemon names too many attempts the same
                        // way. The automatic sign-in has no operation and stays silent, and a cancel owns its own Canceled
                        // ending.
                        string? reasonKey = LoginFailureReasonKey(status.ReasonCode);
                        if (reasonKey is not null
                            && session.LoginOperationId is not null
                            && !session.LoginCanceling)
                        {
                            session.LastLoginFailure = RunWarning.FromKey(reasonKey);
                            session.LastLoginFailureMessage = session.LastLoginFailureKey;
                            ClearPendingLoginChallenge(session);
                        }
                        // A refusal pushed while a cancel is out records nothing either: the state change below ends the
                        // run as canceled.
                        else if (!session.LoginCanceling && TryGetLoginFailureMessage(status, out string failureMessage))
                        {
                            session.LastLoginFailureMessage = failureMessage;
                            ClearPendingLoginChallenge(session);
                        }
                        // An auth-lost push on an interactive Steam sign-in means Steam could not be reached or
                        // dropped the connection; record its key before the state announcement ends the
                        // run. Saved sign-ins suppress prompts and keep their own drop key, and a cancel owns its own
                        // Canceled ending.
                        else if (status.ErrorCode == "auth-lost"
                            && Platform == PrefillPlatform.Steam
                            && session.LoginOperationId is not null
                            && !session.SuppressLoginChallengePublication
                            && !session.LoginCanceling)
                        {
                            session.LastLoginFailure = RunWarning.FromKey("errors.steam.connectionFailed");
                            session.LastLoginFailureMessage = session.LastLoginFailureKey;
                            ClearPendingLoginChallenge(session);
                        }
                        // A banned name leaves the session signed out while the daemon still waits at its name prompt,
                        // and a status read answers signed out while a prompt is open. So the prompt goes when the
                        // daemon's push says it ended, or, for a push missed while the connection was down, when the
                        // read comes from a restarted daemon or the prompt's own time has passed.
                        else if (previousAuthState != DaemonAuthState.NotAuthenticated
                            || signOutCount is null
                            || differentInstance)
                        {
                            ClearPendingLoginChallenge(session);
                        }
                        else
                        {
                            ClearExpiredLoginChallenge(session);
                        }
                    }

                    if (newAuthState == DaemonAuthState.Authenticated
                        && session.LoginOperationId is null
                        && !session.SuppressLoginChallengePublication)
                    {
                        session.LoginSettled = true;
                    }
                    else if (newAuthState == DaemonAuthState.NotAuthenticated
                        && session.LoginOperationId is null
                        && session.PendingLoginChallenge is null
                        && !session.SuppressLoginChallengePublication)
                    {
                        session.LoginSettled = true;
                    }
                }

                // A drop after the daemon had reached signed-in is not the drop already in flight for this
                // cancel. Clear the mark so the one retry below can start.
                if (!keepPersonCancel
                    && newAuthState == DaemonAuthState.NotAuthenticated
                    && status.ErrorCode == "auth-lost"
                    && session.IsPersistent
                    && session.LoginCanceledByPerson
                    && session.LoggedInWhilePersonCanceled)
                {
                    session.LoggedInWhilePersonCanceled = false;
                    session.LoginCanceledByPerson = false;
                    cancelMarkCleared = true;
                }
            }

            // A write that fails keeps memory as the truth: the daemon did reach logged-in, and a drop still
            // starts its retry below.
            if (cancelMarkCleared || witnessArmed)
            {
                await SaveLoginStateAsync(session);
            }

            // Capture the resolved account display name from either ingest field (GetStatus
            // AccountDisplayName or AuthState DisplayName). No platform string gate: any authenticated
            // session with a non-empty resolved name gets Username + AccountUsername set so admin UI and
            // username bans work. Anonymous Battle.net/Riot daemons report no name and ban via UserId.
            if (newAuthState == DaemonAuthState.Authenticated)
            {
                var accountName = status.ResolveAccountDisplayName();
                if (!string.IsNullOrEmpty(accountName)
                    && !string.Equals(session.Username, accountName, StringComparison.Ordinal))
                {
                    session.Username = accountName;
                    session.AccountUsername = accountName;
                    // A failed write keeps the name in memory; the sign-in steps below still run.
                    try
                    {
                        await _sessionService.SetUsernameAsync(session.Id, accountName);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Failed to save the account name for session {SessionId}",
                            session.Id);
                    }

                    // Late name capture while already Authenticated: KickBanned skips empty Username, so
                    // re-enforce now that a ban key exists. Awaited (not fire-and-forget) so the ban
                    // window is not lost.
                    if (!IsSessionLive(session))
                    {
                        return;
                    }

                    try
                    {
                        await KickBannedSessionsAsync();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Failed to enforce username bans after account name capture for session {SessionId}",
                            session.Id);
                    }

                    // Push SessionUpdated only while live so management UIs see the username without
                    // polling. Auth-state transitions also push via NotifyAuthStateChangeAsync; this
                    // covers the late-capture path where AuthState does not change.
                    if (!IsSessionLive(session))
                    {
                        return;
                    }

                    try
                    {
                        var dto = DaemonSessionDto.FromSession(session);
                        await NotifyHubAsync(session, EventSessionUpdated, dto);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Failed to broadcast session update after account name capture for session {SessionId}",
                            session.Id);
                    }
                }
            }

            // The current auth state can change while the account-name write is pending.
            if (!IsSessionLive(session) || session.AuthState != newAuthState)
            {
                return;
            }

            // Status reads carry the daemon's drop code too, so whichever report lands first starts
            // the one retry for this drop, including the first status read after a manager restart.
            // A log-off reports a signed-in container signed out without the drop code while the daemon keeps the
            // saved login (Steam as awaiting-login, Epic and Xbox as auth-required or through the status read as not
            // logged in), so the stored mark keeps a restart or a recreate from signing it in again. A drop code, also
            // one that follows that report, says the connection dropped instead. A restart leaves SignedOut as it was,
            // and Steam retries it when SignedOut is clear.
            if (newAuthState == DaemonAuthState.NotAuthenticated && session.IsPersistent)
            {
                bool shouldRetry;
                bool signedOutChanged;
                lock (session.PrefillLock)
                {
                    bool signedOut = status.ErrorCode != "auth-lost"
                        && (session.SignedOut
                            || (!restarted && previousAuthState == DaemonAuthState.Authenticated && status.Status != "logged-in"));
                    signedOutChanged = signedOut != session.SignedOut;
                    session.SignedOut = signedOut;
                    shouldRetry = status.ErrorCode == "auth-lost"
                        || (restarted && Platform == PrefillPlatform.Steam && !signedOut);
                }
                if (shouldRetry)
                {
                    StartSignInAgain(session);
                }
                if (signedOutChanged)
                {
                    await SaveLoginStateAsync(session);
                }
            }

            if (session.AuthState != previousAuthState)
            {
                await NotifyAuthStateChangeAsync(session);

                if (!IsSessionLive(session) || session.AuthState != newAuthState)
                    return;

                // Notify derived class when a daemon becomes authenticated
                if (newAuthState == DaemonAuthState.Authenticated)
                {
                    FireAndForgetAsync(OnSessionAuthenticatedAsync, nameof(OnSessionAuthenticatedAsync));
                }
                // Notify when auth state changes FROM authenticated to non-authenticated
                else if (previousAuthState == DaemonAuthState.Authenticated && newAuthState != DaemonAuthState.Authenticated)
                {
                    // A run still waiting for admission was never sent to the daemon, and its Start holds the run's
                    // work while it waits for the change gate this status read may be under; that Start refuses on
                    // the signed-out session once it gets the gate.
                    await Task.WhenAll(session.Runs.Values.Where(run => run.TerminalCompletedFlag == 0 && !run.AdmissionPending).Select(async run =>
                    {
                        try { await CancelPrefillRunAsync(session.Id, run.PrefillRunId, true, reason: "auth-lost"); }
                        catch (Exception ex)
                        {
                            MarkSessionRecovering(session);
                            MarkRunRecovering(session, run);
                            _logger.LogWarning(ex, "Authentication loss awaits reconciliation for prefill {RunId}", run.PrefillRunId);
                        }
                    }));
                    // Check if any other daemons are still authenticated
                    if (!IsAnyDaemonAuthenticated())
                    {
                        FireAndForgetAsync(OnAllSessionsLoggedOutAsync, nameof(OnAllSessionsLoggedOutAsync));
                    }
                }
            }

            if (!IsSessionLive(session))
            {
                return;
            }

            if (session.AuthState == newAuthState)
                await NotifyStatusChangeAsync(session, status);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error handling socket status change for session {SessionId}", session.Id);
        }
    }

    /// <summary>
    /// True when <paramref name="session"/> is still the live, registered in-memory instance for its id -
    /// i.e. teardown (detach / terminate / error-replacement) has not de-registered or replaced it. The
    /// event handlers re-check this after every await before a durable DB write or broadcast, so a callback
    /// that escaped the bounded teardown drain cannot resurrect teardown state.
    /// </summary>
    internal bool IsSessionLive(DaemonSession session)
        => _sessions.TryGetValue(session.Id, out var live) && ReferenceEquals(live, session);

    /// <summary>
    /// Handles progress update events from socket communication.
    /// </summary>
    private async Task OnProgressChangeAsync(DaemonSession session, SocketPrefillProgress socketProgress)
    {
        try
        {
            if (IsSessionLive(session) && Guid.TryParse(socketProgress.OperationId, out var id)
                && session.Runs.TryGetValue(id, out var run)
                && run.DaemonInstanceId == socketProgress.DaemonInstanceId
                && socketProgress.Sequence > run.Snapshot.Sequence && run.TerminalCompletedFlag == 0)
                await ReconcileRunAsync(session, run, session.CancellationTokenSource.Token);
        }
        catch (OperationCanceledException) when (session.CancellationTokenSource.IsCancellationRequested)
        {
            // Teardown canceled the session mid-reconcile; the run's ending belongs to that teardown.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error handling socket progress for session {SessionId}", session.Id);
        }
    }

    /// <summary>
    /// Clears reconnect state when a known non-concurrent daemon connection comes back and authenticates.
    /// </summary>
    private async Task OnConnectedAsync(DaemonSession session, IDaemonClient daemonClient)
    {
        bool clearStalled;
        lock (session.PrefillLock)
        {
            if (!IsSessionLive(session) || !ReferenceEquals(session.Client, daemonClient)) return;
            if (session.Capabilities is not { SupportsConcurrentPrefill: false } || IsReconnecting(session)) return;
            ClearReconnectClock(session);
            foreach (var run in session.Runs.Values)
            {
                if (run.TerminalCompletedFlag == 0)
                    run.Recovering = false;
            }
            clearStalled = session.Stalled;
        }
        if (clearStalled)
            await SendRecoveryUpdateAsync(session, CacheStatusClock.GetUtcNow().UtcDateTime);
    }

    /// <summary>
    /// Handles the daemon's socket or TCP connection dropping.
    /// </summary>
    private async Task OnDisconnectedAsync(DaemonSession session, IDaemonClient daemonClient)
    {
        if (session.Capabilities?.SupportsConcurrentPrefill == true || !session.Runs.IsEmpty)
        {
            lock (session.PrefillLock)
            {
                if (!IsSessionLive(session) || !ReferenceEquals(session.Client, daemonClient)) return;
                MarkSessionRecovering(session);
                foreach (var run in session.Runs.Values.Where(run => run.TerminalCompletedFlag == 0))
                    MarkRunRecovering(session, run);
                if (session.Capabilities is { SupportsConcurrentPrefill: false })
                    RefreshStalled(session, CacheStatusClock.GetUtcNow().UtcDateTime);
            }
            await NotifyHubAsync(session, EventSessionUpdated, DaemonSessionDto.FromSession(session));
            FireAndForgetAsync(() => RefreshRunsAsync(session.Id), nameof(RefreshRunsAsync));
            return;
        }
        if (!await FailLostSessionAsync(session, daemonClient)) return;
        // A temporary session keeps no saved login and no sweep ends an errored session, so it is ended here and its
        // container removed. Not awaited: the end drains this session's events, this handler among them.
        if (!session.IsPersistent)
        {
            FireAndForgetAsync(
                () => TerminateSessionAsync(session.Id, "Daemon connection lost", force: true, terminatedBy: "system",
                    reasonKey: "signalr.prefillSession.daemonDisconnected"),
                nameof(TerminateSessionAsync));
        }
    }

    /// <summary>
    /// Marks a session whose daemon is gone as failed, ends its open sign-in and tells the pages. False when the
    /// session already ended, was replaced or had failed before.
    /// </summary>
    private async Task<bool> FailLostSessionAsync(DaemonSession session, IDaemonClient daemonClient)
    {
        lock (session.PrefillLock)
        {
            if (!IsSessionLive(session) || !ReferenceEquals(session.Client, daemonClient)
                || session.Status is DaemonSessionStatus.Failed or DaemonSessionStatus.Canceled
                || session.CancellationTokenSource.IsCancellationRequested)
                return false;
            session.Status = DaemonSessionStatus.Failed;
        }
        _logger.LogWarning("Lost the daemon of session {SessionId}", session.Id);
        try
        {
            var failure = new DaemonCommandException();
            // A sign-in waiting at a prompt has no daemon left to answer it, and neither expiry sweep looks
            // at a Failed session's sign-in, so it ends here as a failure.
            if (session.LoginOperationId is not null)
            {
                if (session.LoginCanceling)
                {
                    // A cancel owns its Canceled ending, and no daemon is left that could still sign in.
                    session.AuthState = DaemonAuthState.NotAuthenticated;
                }
                else
                {
                    session.LastLoginFailureMessage = failure.Message;
                    // A tracked sign-in that suppresses challenges is a person's saved sign-in: the automatic try
                    // suppresses them too but never raises an operation. It names the drop as a saved sign-in does.
                    session.LastLoginFailure = session.SuppressLoginChallengePublication
                        ? RunWarning.FromKey("prefill.persistent.loginDisconnected")
                        : ScheduledServiceBase.RefusalReason(failure);
                }
                CompleteLoginOperation(session);
            }
            await ReportPlatformActivityAsync();
            DaemonSessionDto snapshot;
            lock (session.PrefillLock)
            {
                if (!IsSessionLive(session) || !ReferenceEquals(session.Client, daemonClient))
                    return false;
                snapshot = DaemonSessionDto.FromSession(session);
            }
            await NotifyHubAsync(session, EventSessionUpdated, snapshot);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to notify the lost daemon of session {SessionId}", session.Id);
        }
        return true;
    }

    #endregion

    /// <summary>
    /// Broadcasts a payload to all subscribed connections for a session. A send that fails or outlasts its 5-second bound
    /// removes that connection from the session's subscriptions: a browser that is slow or gone would otherwise hold every
    /// later update and the run's ending behind it. Its dialog reads how the sign-in ended when it subscribes again.
    /// </summary>
    private async Task BroadcastToSubscribersAsync(DaemonSession session, string eventName, object payload)
    {
        string[] connections;
        long subscribeCount;
        lock (session.PrefillLock)
        {
            connections = session.SubscribedConnections.ToArray();
            subscribeCount = session.SubscribeCount;
        }
        await Task.WhenAll(connections.Select(async connectionId =>
        {
            try
            {
                await SendToClientAsync(connectionId, eventName, payload).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                lock (session.PrefillLock)
                {
                    // This connection subscribed again after the snapshot, so its tab is live and keeps its subscription.
                    if (session.LastSubscribeCounts.TryGetValue(connectionId, out var lastSubscribe) && lastSubscribe > subscribeCount)
                        return;
                    session.SubscribedConnections.Remove(connectionId);
                    session.LastSubscribeCounts.Remove(connectionId);
                }
                _logger.LogWarning(ex, "Failed to notify {EventName} to {ConnectionId}, removing subscription", eventName, connectionId);
            }
        }));
    }

    /// <summary>
    /// Announces the session's sign-in state to its pages and the account holders, ends the sign-in's card on a finished
    /// state, and stores the sign-in time of a person's finished Log in.
    /// </summary>
    /// <param name="session">The session whose sign-in state is announced.</param>
    /// <param name="signInFinished">False for a Log in whose command never reached the daemon and that goes back to
    /// signed in: nobody signed in, so the stored sign-in time, its date and the re-login flag stay.</param>
    protected async Task NotifyAuthStateChangeAsync(DaemonSession session, bool signInFinished = true)
    {
        lock (session.PrefillLock)
        {
            if (!IsSessionLive(session) || session.AdmissionClosed && !session.LoggingOut)
            {
                return;
            }
        }

        var authState = session.AuthState;
        // Read with the state, before any await: the attempt this state belongs to, which a new start may move on.
        var loginAttempt = session.LoginAttempt;
        // Only a person's Log in registers a login operation; the automatic sign-ins never do.
        var personLogin = session.LoginOperationId is not null;
        // Every ending of a login comes through here - the daemon's own success broadcast, a fail-fast,
        // the user canceling, a logout, a login command that never reached the daemon, and the headless
        // abandon - so this is the single place a login's card gets closed. LoggingIn is the one state
        // that is not an ending: it is the broadcast that opens the flow. Done first so a broadcast
        // failure further down cannot leave a card running for a login that is already over.
        if (session.AuthState != DaemonAuthState.LoggingIn)
        {
            EndLoginOperation(session, signInFinished);
        }

        // Single robust point covering every login path (interactive + auto-login): once a
        // session transitions to Authenticated, it no longer needs a re-login. Clear the flag
        // here so a previously-flagged persistent container stops reporting needs-relogin.
        // Also drop any cached resume challenge - once the daemon has moved on to Authenticated,
        // that challenge is stale and must never be served to a later resume.
        if (session.AuthState == DaemonAuthState.Authenticated)
        {
            if (signInFinished && !session.PreserveLoginExpiry)
            {
                session.NeedsRelogin = false;
            }
            // A tracked sign-in that ended signed in is settled the same way an untracked status push settles one;
            // nothing else marks it, and a persistent container's image update waits for it.
            lock (session.PrefillLock)
            {
                ClearPendingLoginChallenge(session);
                if (!session.SuppressLoginChallengePublication)
                {
                    session.LoginSettled = true;
                }
            }

            // A person's finished Log in starts a new re-login window from now, stored so a restart reads it.
            // The automatic sign-ins keep the stored sign-in time and date.
            if (personLogin && signInFinished && session.IsPersistent)
            {
                var lastLoginAt = DateTime.UtcNow;
                session.LastLoginAt = lastLoginAt;
                session.ExpiresAt = ComputePersistentExpiry(lastLoginAt, _stateService.GetAdminPersistentLoginValidityDays());
                session.NeedsRelogin = false;
                await SaveLoginStateAsync(session);
            }
        }

        // The auth transition changes this platform's persistent-container/integration aggregate (and, for
        // an anonymous daemon, its connected state), so refresh the session's activity presence here.
        await ReportSessionActivityAsync(session, present: true);

        if (!IsSessionLive(session) || session.AuthState != authState)
            return;

        var authStateEvent = new { sessionId = session.Id, authState = authState.ToString(), loginAttempt };
        await BroadcastToSubscribersAsync(session, EventAuthStateChanged, authStateEvent);

        // Liveness fence: the subscriber fan-out above can outlast a teardown that won the bounded drain;
        // stop before mirroring later auth/session updates to the account holders for a session no longer live.
        if (!IsSessionLive(session) || session.AuthState != authState)
        {
            return;
        }

        // Mirror to the allowed account holders so management UIs (persistent container list, prefill sessions)
        // update via SignalR instead of polling when a daemon self-authenticates or logs in.
        await NotifySessionAdminsAsync(session, EventAuthStateChanged, authStateEvent);

        // Re-check after the hub push before the session-update broadcast: teardown may have won during it.
        if (!IsSessionLive(session) || session.AuthState != authState)
        {
            return;
        }

        try
        {
            var dto = DaemonSessionDto.FromSession(session);
            await NotifyHubAsync(session, EventSessionUpdated, dto);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Failed to broadcast session update after auth state change for session {SessionId}",
                session.Id);
        }
    }

    private async Task NotifyCredentialChallengeAsync(DaemonSession session, CredentialChallenge challenge)
    {
        lock (session.PrefillLock)
        {
            if (!IsSessionLive(session) || session.Status != DaemonSessionStatus.Active ||
                session.AdmissionClosed || session.LoginCanceling ||
                session.LoginCancelTask is not null ||
                session.SuppressLoginChallengePublication ||
                challenge.LoginAttempt != session.LoginAttempt ||
                !ReferenceEquals(session.PendingLoginChallenge, challenge))
                return;
        }

        await BroadcastToSubscribersAsync(session, EventCredentialChallenge,
            new { sessionId = session.Id, challenge });

        // The question of a personal prefill is for its own page only.
        if (!session.IsPersistent)
            return;

        // Liveness fence: the subscriber fan-out above can outlast a teardown that won the bounded drain;
        // don't mirror the challenge to the administrators for a session that is no longer the live instance.
        lock (session.PrefillLock)
        {
            if (!IsSessionLive(session) || session.Status != DaemonSessionStatus.Active ||
                session.AdmissionClosed || session.LoginCanceling ||
                session.LoginCancelTask is not null ||
                session.SuppressLoginChallengePublication ||
                challenge.LoginAttempt != session.LoginAttempt ||
                !ReferenceEquals(session.PendingLoginChallenge, challenge))
                return;
        }

        // Mirror to the admins' management pages so the persistent-container config modal - which never calls
        // SubscribeToSessionAsync, unlike the mapping-flow live login - receives the challenge the instant the
        // daemon emits it instead of waiting on the REST challenge poll. A challenge carries sign-in codes, so
        // AdminGroup, which the role "user" joins too, does not get this copy.
        await _notifications.NotifyGroupAsync(
            DownloadHub.AdminRoleGroup,
            EventCredentialChallenge,
            new { sessionId = session.Id, challenge });
    }

    private async Task NotifyStatusChangeAsync(DaemonSession session, DaemonStatus status)
    {
        await BroadcastToSubscribersAsync(session, EventStatusChanged,
            new { sessionId = session.Id, status });
    }

    private async Task BroadcastHistoryUpdatedAsync(string sessionId, SessionAudience audience, bool isPersistent)
    {
        var historyEvent = new { sessionId };
        // Narrowed to the visibility-scoped viewers on the downloads hub: only management pages
        // allowed to see this session consume this event.
        await NotifySessionAdminsAsync(audience, isPersistent, EventPrefillHistoryUpdated, historyEvent);
    }

    /// <summary>
    /// Lists the session's saved runs, open or ended in the last day, that it does not list yet. A commit that lands between the
    /// row read and the add is missed here, so the caller re-reads the address-less runs afterward.
    /// </summary>
    /// <returns>The rows read, and the runs restored with no address, which the caller passes to
    /// <see cref="ReadRestoredAddressesAsync"/> once the session is listed.</returns>
    private async Task<(List<PrefillRun> Saved, List<DaemonRun> WithoutAddress)> LoadRunsAsync(DaemonSession session,
        CancellationToken cancellationToken, RecoveryCheck? check = null)
    {
        List<PrefillRun> saved;
        try { saved = await DatabaseStepAsync(check, () => _sessionService.GetRunsAsync(session.Id, cancellationToken)); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new RunStoreException(ex); }
        var restoredWithoutAddress = new List<DaemonRun>();
        foreach (var row in saved.Where(row => row.CompletedAtUtc is null
            || row.CompletedAtUtc > DateTime.UtcNow.AddHours(-24)).OrderByDescending(row => row.StartedAtUtc))
        {
            if (session.Runs.ContainsKey(row.Id)) continue;
            if (row.CompletedAtUtc.HasValue && session.Runs.Values.Count(run => !run.IsActive) >= 256)
                continue;
            var snapshot = JsonSerializer.Deserialize<DaemonRunSnapshot>(row.SnapshotJson)
                ?? throw new JsonException("Persisted run snapshot is null.");
            var options = JsonSerializer.Deserialize<DaemonRunOptions>(row.OptionsJson)
                ?? throw new JsonException("Persisted run options are null.");
            var restored = new DaemonRun
            {
                PrefillRunId = row.Id,
                SessionId = session.Id,
                DaemonInstanceId = row.DaemonInstanceId,
                PrefillScheduleId = row.ScheduleId,
                ScheduleName = row.ScheduleName,
                NotificationMode = row.NotificationMode,
                ParentOperationId = row.ParentOperationId,
                Options = options,
                TakenBack = true,
                Snapshot = snapshot,
                // The options hold the start value, and the daemon may run another one after a change, so the
                // current value is unknown and the pass after recovery sends the Auto share.
                AutoConcurrencyCap = row.AutoConcurrencyCap,
                CurrentMaxConcurrency = 0,
                // The live tracker reads only active runs' addresses, and a probing run's logged request was already
                // read, so a restart brings the address back from the row; a run on an older daemon saved its start
                // copy of the session's list there too. A row from before the column has none.
                PrefillAddresses = row.ClientAddressesJson is null ? []
                    : JsonSerializer.Deserialize<List<string>>(row.ClientAddressesJson)
                        ?? throw new JsonException("Persisted run addresses are null."),
                CancelRequested = row.CancelRequested,
                CancelReason = row.CancelRequested && row.Reason is "stalled" or "auth-lost" or "runtime-exceeded"
                    ? row.Reason : null,
                HistoryIncomplete = row.HistoryIncomplete,
                CompletedAtUtc = row.CompletedAtUtc,
                Recovering = !row.CompletedAtUtc.HasValue,
                TerminalCompletedFlag = row.CompletedAtUtc.HasValue ? 2 : 0,
                LastProgressBytes = snapshot.BytesTransferred,
                LastProgressTicksUtc = snapshot.UpdatedAt.UtcTicks,
                PrefillState = row.State switch
                {
                    "completed" => PrefillState.Completed,
                    "canceled" => PrefillState.Canceled,
                    "failed" => PrefillState.Failed,
                    _ => PrefillState.Running
                }
            };
            // The time the cancel was recorded is not stored, so a restored cancel gets a full stall timeout from the restart.
            var restoredNowUtc = CacheStatusClock.GetUtcNow().UtcDateTime;
            if (restored.CancelRequested && restored.TerminalCompletedFlag == 0)
                restored.CancelDeadlineUtc = restoredNowUtc + GetRunStallTimeout(restored);
            if (restored.Recovering) restored.ReconnectDeadlineUtc = restoredNowUtc + GetRunStallTimeout(restored);
            session.Runs.TryAdd(row.Id, restored);
            if (restored.PrefillAddresses.Count == 0) restoredWithoutAddress.Add(restored);
            if (!restored.IsActive)
                restored.Completion.TrySetResult(DaemonSessionDto.FromRun(restored));
        }
        return (saved, restoredWithoutAddress);
    }

    /// <summary>
    /// Gives each restored run that came back with no address the one a log ingest stored after the restore read its
    /// row. That ingest found no listed run to give it to, so it is read again once the session and its runs are
    /// listed; an ingest after this read reaches the listed run itself.
    /// </summary>
    private async Task ReadRestoredAddressesAsync(DaemonSession session, List<DaemonRun> restoredWithoutAddress,
        CancellationToken cancellationToken, RecoveryCheck? check = null)
    {
        if (restoredWithoutAddress.Count == 0) return;
        List<PrefillRun> stored;
        try { stored = await DatabaseStepAsync(check, () => _sessionService.GetRunsAsync(session.Id, cancellationToken)); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new RunStoreException(ex); }
        foreach (var run in restoredWithoutAddress)
        {
            // Only a run still without an address takes a stored one: an ingest after this read may already have
            // reached the listed run, and an empty list read here may be older than that ingest.
            if (run.PrefillAddresses.Count == 0
                && stored.FirstOrDefault(row => row.Id == run.PrefillRunId)?.ClientAddressesJson is { } json
                && JsonSerializer.Deserialize<List<string>>(json) is { Count: > 0 } addresses)
                run.PrefillAddresses = addresses;
        }
    }

    private const int StoppedContainerReadLimit = 2;

    public async Task RefreshRunsAsync(string sessionId,
        TimeSpan? readLimit = null, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session) || !IsSessionLive(session)) return;
        // This read comes after every read a pass skipped before it, so it answers their request. A read that
        // gets no answer puts the request back, and the request is written before the recovering flag so a
        // holder that clears the flag afterwards still finds the request when it releases the lease.
        var requested = session.RecoveryRequested;
        session.RecoveryRequested = false;
        // The 10 s check gives its status read and every daemon call of its pass until the next check is due; a call
        // still waiting then (a stopped daemon's connect waits 30 s) is a check the daemon did not answer. Only that
        // check counts a failed check: any other read marks the runs reconnecting and leaves the counting to it.
        CancellationTokenSource? checkDeadline = null;
        CancellationTokenSource? checkToken = null;
        try
        {
            // A cancel the database refused is saved before the daemon is asked, so a container that does not answer does
            // not hold it up, and before the check's time starts, so a slow database is not counted against the
            // container. A step that holds the run's work leaves its cancel to the next pass.
            foreach (DaemonRun run in session.Runs.Values.Where(run => run.CancelUnsaved && run.TerminalCompletedFlag == 0))
            {
                if (!await run.PrefillWork.WaitAsync(0, cancellationToken)) continue;
                try { await RecordRunCancellationAsync(run, run.CancelReason); }
                finally
                {
                    run.PrefillWork.Release();
                    ReconcileIfRequested(session, run);
                }
            }
            if (readLimit is { } limit)
            {
                checkDeadline = new CancellationTokenSource(limit, CacheStatusClock);
                checkToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, checkDeadline.Token);
            }
            CancellationToken statusToken = checkToken?.Token ?? cancellationToken;
            RecoveryCheck? check = checkToken is null ? null : new RecoveryCheck(checkToken.Token);
            int signInCount;
            int signOutCount;
            long? sentLoginAttempt;
            lock (session.PrefillLock)
            {
                signInCount = session.SignInCount;
                signOutCount = session.SignOutCount;
                sentLoginAttempt = SentLoginAttempt(session);
            }
            DaemonStatus? status;
            try
            {
                // IDaemonClient.GetStatusAsync implementations may ignore the token while blocked on a connect or read.
                status = await session.Client.GetStatusAsync(statusToken).WaitAsync(statusToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (checkDeadline?.IsCancellationRequested == true)
            {
                status = null;
            }
            if (status is null)
            {
                // A temporary session keeps no saved login and its container has no restart policy, so once the
                // container stopped nothing can recover it; it is ended here and its container removed.
                if (!session.IsPersistent && !await IsContainerRunningAsync(session, cancellationToken))
                {
                    FireAndForgetAsync(
                        () => TerminateSessionAsync(session.Id, "Daemon connection lost", force: true, terminatedBy: "system",
                            reasonKey: "signalr.prefillSession.daemonDisconnected"),
                        nameof(TerminateSessionAsync));
                    return;
                }
                // An always-on container that is down for a moment, as during a docker restart, comes back by itself,
                // so only a second read in a row that finds it stopped fails its session. Open runs end on their own
                // checks first. A Docker that does not answer throws and says nothing about the container.
                if (session.IsPersistent && session.StoppedContainerReads < StoppedContainerReadLimit
                    && session.Runs.Values.All(run => run.TerminalCompletedFlag != 0))
                {
                    bool running = await IsContainerRunningAsync(session, cancellationToken);
                    bool stopped;
                    lock (session.PrefillLock)
                    {
                        session.StoppedContainerReads = running ? 0 : session.StoppedContainerReads + 1;
                        stopped = session.StoppedContainerReads == StoppedContainerReadLimit;
                    }
                    if (stopped) await FailLostSessionAsync(session, session.Client);
                }
                if (requested) session.RecoveryRequested = true;
                // The capabilities a skipped pass did not apply may name the old daemon, so no run is sent until
                // a read answers.
                if (!session.Runs.IsEmpty || requested) MarkSessionRecovering(session);
                // A daemon that gives no status gives no reading for any of its runs, as after a dropped socket.
                foreach (var run in session.Runs.Values.Where(run => run.TerminalCompletedFlag == 0))
                {
                    MarkRunRecovering(session, run);
                    if (checkDeadline is not null) Interlocked.Increment(ref run.FailedRecoveryChecks);
                }
                var statusNullNowUtc = CacheStatusClock.GetUtcNow().UtcDateTime;
                session.NextRecoveryAtUtc = statusNullNowUtc + _recoveryCheckInterval;
                await SendRecoveryUpdateAsync(session, statusNullNowUtc);
                return;
            }
            // A failed session whose container was started again in Docker is back. Its automatic sign-in ended when
            // it met the failed session, so it starts again here.
            bool returned;
            lock (session.PrefillLock)
            {
                returned = session.StoppedContainerReads >= StoppedContainerReadLimit
                    && session.Status == DaemonSessionStatus.Failed && IsSessionLive(session);
                session.StoppedContainerReads = 0;
                if (returned)
                {
                    session.Status = DaemonSessionStatus.Active;
                    session.ErrorMessage = null;
                    if (session.SignInAgainAfterDrop is { IsCompleted: true })
                    {
                        session.SignInAgainAfterDrop = null;
                        StartSignInAgain(session);
                    }
                }
            }
            if (returned)
            {
                await ReportPlatformActivityAsync();
                await NotifyHubAsync(session, EventSessionUpdated, DaemonSessionDto.FromSession(session));
            }
            // A drop pushed while the socket to the daemon was down reaches the app only through a read for an
            // always-on Steam session, and a sign-in that finished while the socket was down reaches any session with
            // an open sign-in the same way. Applying other reads to every session would send a status message every
            // sweep, and awaiting-login cannot tell a finished sign-in from a running one. A running automatic sign-in
            // applies its own outcome when it ends.
            if (((session.IsPersistent && Platform == PrefillPlatform.Steam && session.LoginOperationId is null)
                    || (session.LoginOperationId is not null && status.Status == "logged-in"))
                && !session.SigningInAutomatically)
            {
                // It saves the sign-in state, and its own daemon calls do not use the check's token.
                await DatabaseStepAsync(check, () => ApplyStatusAsync(session, status, signOutCount, signInCount));
            }
            else
            {
                // A sign-in refused while the connection was down is over once the daemon says that none runs.
                await EndLoginNotRunningAsync(session, status, sentLoginAttempt);
            }
            await RecoverRunsAsync(session, status, cancellationToken, check);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (requested) session.RecoveryRequested = true;
            throw;
        }
        // A database read or save that failed after the daemon answered says nothing about the daemon, so no run is
        // marked and no check counted; the next pass tries again.
        catch (RunStoreException ex)
        {
            if (requested) session.RecoveryRequested = true;
            var storeFailNowUtc = CacheStatusClock.GetUtcNow().UtcDateTime;
            session.NextRecoveryAtUtc = storeFailNowUtc + _recoveryCheckInterval;
            _logger.LogWarning(ex.InnerException, "Could not reconcile prefill runs for session {SessionId}", sessionId);
            await SendRecoveryUpdateAsync(session, storeFailNowUtc);
        }
        catch (Exception ex)
        {
            if (requested) session.RecoveryRequested = true;
            MarkSessionRecovering(session);
            foreach (var run in session.Runs.Values.Where(run => run.TerminalCompletedFlag == 0))
            {
                MarkRunRecovering(session, run);
                if (checkDeadline is not null) Interlocked.Increment(ref run.FailedRecoveryChecks);
            }
            var reconcileFailNowUtc = CacheStatusClock.GetUtcNow().UtcDateTime;
            session.NextRecoveryAtUtc = reconcileFailNowUtc + _recoveryCheckInterval;
            _logger.LogWarning(ex, "Could not reconcile prefill runs for session {SessionId}", sessionId);
            await SendRecoveryUpdateAsync(session, reconcileFailNowUtc);
        }
        finally
        {
            checkToken?.Dispose();
            checkDeadline?.Dispose();
        }
    }

    /// <summary>
    /// Drops the runs whose rows the Prefill Sessions reset deleted from every session, so the card stops
    /// listing runs whose history is gone. A run that finished after the delete kept its row and stays. The
    /// ids decide, not the finished flag: a run deleted while it was still publishing its finish is gone too.
    /// Holding the recovery lease keeps a sweep that read the rows before the delete from putting them back.
    /// </summary>
    internal async Task ForgetFinishedRunsAsync(IReadOnlyCollection<Guid> deletedRunIds)
    {
        foreach (var session in _sessions.Values)
        {
            await session.RecoveryWork.WaitAsync();
            try
            {
                var removed = false;
                foreach (var runId in deletedRunIds)
                    removed |= session.Runs.TryRemove(runId, out _);
                // An idle container sends no update of its own, so open pages learn of the removal only here.
                if (removed)
                    await NotifyHubAsync(session, EventSessionUpdated, DaemonSessionDto.FromSession(session));
            }
            finally { session.RecoveryWork.Release(); }
        }
    }

    /// <summary>Starts a sign-in with the saved login that nobody waits for; <see cref="LastHeadlessSelfAuthAttempt"/> holds it.</summary>
    private void SignInWithSavedLoginInBackground(DaemonSession session)
        => LastHeadlessSelfAuthAttempt = InvokeSafeAsync(
            () => SignInWithSavedLoginAsync(session), nameof(AttemptHeadlessPersistentSelfAuthAsync));

    /// <summary>
    /// Brings the session's runs in line with a status the daemon answered: ends runs of an old daemon instance, adopts
    /// operations it runs that no run here knows, tells it to stop runs already ended here, and reads every other run,
    /// so a reconnect or a restart leaves no run showing a state the daemon no longer has.
    /// </summary>
    /// <param name="check">The 10 s check, on that check's pass only: the pass's daemon calls end with the check, and
    /// a run the daemon refuses counts a failed check. Database saves keep <paramref name="cancellationToken"/>, so a
    /// cut check never leaves a half-saved end.</param>
    internal async Task RecoverRunsAsync(DaemonSession session, DaemonStatus status, CancellationToken cancellationToken,
        RecoveryCheck? check = null)
    {
        if (!await session.RecoveryWork.WaitAsync(0, cancellationToken))
        {
            // The holder may have read the daemon before this read did, as when the container restarted in
            // place meanwhile, so a pass with a fresh read follows it. A holder that released before the request
            // was written may already have checked for one, so this pass tries the lease once more and applies its
            // own read. A recovery pass still holding it finds the request when it releases; a Prefill Sessions reset,
            // an image replace, or the first Start's wait for the lease (PrefillAsync) holds it without a pass and
            // leaves the request to the sweep (SessionExpiry.cs).
            session.RecoveryRequested = true;
            if (!await session.RecoveryWork.WaitAsync(0, cancellationToken)) return;
        }
        try
        {
            if (!IsSessionLive(session)) return;
            // A pass that waited for the lease may hold a read taken before the one the last holder applied, as
            // when the container restarted in place meanwhile; applying it would point the session back at the old
            // daemon instance. The newer read already ran this pass's work.
            if (session.Capabilities is { } applied && status.ReadStamp < applied.ReadStamp) return;
            if (!status.SupportsConcurrentPrefill)
            {
                bool startSavedSignIn;
                lock (session.PrefillLock)
                {
                    startSavedSignIn = ReplaceCapabilitiesLocked(session, status);
                    // A drop after this pass's status read already marked the session recovering. A client that
                    // has reconnected since lets this older read end it; the drop's own pass, which found this
                    // pass holding the lease, then runs again after it with a fresh read.
                    if (session.Client is not DaemonClientBase { IsConnected: false })
                        session.Recovering = session.Runs.Values.Any(run => run.IsActive);
                }
                if (startSavedSignIn)
                {
                    SignInWithSavedLoginInBackground(session);
                }
                var nonConcurrentNowUtc = CacheStatusClock.GetUtcNow().UtcDateTime;
                if (RefreshStalled(session, nonConcurrentNowUtc))
                    await SendRecoveryUpdateAsync(session, nonConcurrentNowUtc);
                if (!session.Recovering) session.Runs.Clear();
                return;
            }
            lock (session.PrefillLock)
            {
                if (session.Recovering || session.Capabilities?.DaemonInstanceId != status.DaemonInstanceId)
                    MarkSessionRecovering(session);
            }
            foreach (var expired in session.Runs.Values.Where(run => !run.IsActive)
                .OrderByDescending(run => run.CompletedAtUtc).Select((run, index) => (run, index))
                .Where(entry => entry.index >= 256 || entry.run.CompletedAtUtc < DateTime.UtcNow.AddHours(-24)))
                session.Runs.TryRemove(expired.run.PrefillRunId, out _);
            var (saved, restoredWithoutAddress) = await LoadRunsAsync(session, cancellationToken, check);
            await ReadRestoredAddressesAsync(session, restoredWithoutAddress, cancellationToken, check);
            bool startConcurrentSavedSignIn;
            lock (session.PrefillLock)
            {
                startConcurrentSavedSignIn = ReplaceCapabilitiesLocked(session, status);
            }
            if (startConcurrentSavedSignIn)
            {
                SignInWithSavedLoginInBackground(session);
            }
            var inventory = status.ActiveOperations!.Concat(status.RecentOperations!).ToArray();
            foreach (var snapshot in inventory)
            {
                if (snapshot.DaemonInstanceId != status.DaemonInstanceId
                    || !Guid.TryParse(snapshot.OperationId, out var id) || id == Guid.Empty)
                    throw new JsonException("Daemon operation inventory has an invalid identity.");
                if (session.Runs.TryGetValue(id, out var known) || saved.Any(row => row.Id == id))
                {
                    // A run ended here while its daemon could not be reached may still run there, so it is told to stop.
                    var ended = known is not null ? known.TerminalCompletedFlag != 0
                        : saved.Any(row => row.Id == id && row.CompletedAtUtc.HasValue);
                    if (ended && snapshot.State is not ("completed" or "failed" or "canceled"))
                    {
                        // A refused stop leaves the other runs to this pass; the next pass sends it again.
                        try
                        {
                            await session.Client.CancelPrefillAsync(id, snapshot.DaemonInstanceId,
                                DaemonCallToken(check, cancellationToken));
                        }
                        catch (Exception ex) when (ex is JsonException or DaemonCommandException)
                        {
                            _logger.LogWarning(ex, "Could not stop ended prefill run {RunId} for session {SessionId}", id, session.Id);
                        }
                    }
                    continue;
                }
                // A run's row is saved before the run is sent, so a finished operation with no row is one whose
                // row was deleted, and adopting it would write back history a reset removed.
                if (snapshot.State is "completed" or "failed" or "canceled") continue;
                var page = await session.Client.GetOperationAsync(id, snapshot.DaemonInstanceId,
                    cancellationToken: DaemonCallToken(check, cancellationToken));
                var adopted = new DaemonRun
                {
                    PrefillRunId = id,
                    SessionId = session.Id,
                    DaemonInstanceId = snapshot.DaemonInstanceId,
                    Options = page.Options,
                    TakenBack = true,
                    Snapshot = snapshot with { Sequence = 0 },
                    Recovering = true,
                    // A run adopted with no saved row has no logged request left to read except after a log
                    // reprocess, so the session's Docker list is the only address at hand; an empty list would leave
                    // the run unmarked for good. The row is saved before the run joins the session's runs, so a fill
                    // in between updates only the row, and a refused save lists no run without a row: a listed run
                    // counts as known, so only an unlisted one is adopted and saved again by the next pass. No row
                    // records whether the run was on Auto, so its cap stays null and no pass changes it.
                    PrefillAddresses = session.PrefillAddresses,
                    LastProgressTicksUtc = CacheStatusClock.GetUtcNow().UtcTicks
                };
                adopted.ReconnectDeadlineUtc = CacheStatusClock.GetUtcNow().UtcDateTime + GetRunStallTimeout(adopted);
                try { await DatabaseStepAsync(check, () => _sessionService.CreateRunAsync(adopted, "recovered", cancellationToken)); }
                catch (Exception ex) when (ex is not OperationCanceledException) { throw new RunStoreException(ex); }
                session.Runs.TryAdd(id, adopted);
                StartRecoveryChecks(session);
            }
            foreach (var run in session.Runs.Values.Where(run => run.TerminalCompletedFlag == 0))
            {
                if (run.AdmissionPending) continue;
                // A bad answer about one run leaves the others to this pass. A lost connection or an unanswered
                // read still ends the pass, which keeps the session recovering.
                try
                {
                    if (run.DaemonInstanceId != status.DaemonInstanceId)
                    {
                        await run.PrefillWork.WaitAsync(cancellationToken);
                        try
                        {
                            if (run.TerminalCompletedFlag != 0 || run.AdmissionPending) continue;
                            // A Start that ended the run without sending it kept that end in memory when its save
                            // failed; the daemon never had the run, so no item history was lost.
                            var unsentEnd = run.Snapshot is { State: "failed" or "canceled" };
                            if (!unsentEnd) run.HistoryIncomplete = true;
                            await FinishRunAsync(session, run, unsentEnd ? run.Snapshot : run.Snapshot with
                            {
                                State = "failed",
                                Reason = "instance-changed",
                                Sequence = run.Snapshot.Sequence + 1,
                                UpdatedAt = DateTimeOffset.UtcNow
                            }, [], cancellationToken, check: check);
                        }
                        finally { run.PrefillWork.Release(); }
                        continue;
                    }
                    var wasRecovering = run.Recovering || session.Recovering;
                    await ReconcileRunAsync(session, run, cancellationToken,
                        inventory.FirstOrDefault(snapshot => snapshot.OperationId == run.PrefillRunId.ToString()), check);
                    if (run.CancelRequested && run.TerminalCompletedFlag == 0)
                    {
                        // A daemon that could not be reached never had the cancel, so its stall timeout starts with this send.
                        if (wasRecovering) run.CancelDeadlineUtc = CacheStatusClock.GetUtcNow().UtcDateTime + GetRunStallTimeout(run);
                        await session.Client.CancelPrefillAsync(run.PrefillRunId, run.DaemonInstanceId,
                            DaemonCallToken(check, cancellationToken));
                    }
                }
                catch (Exception ex) when (ex is JsonException or DaemonCommandException)
                {
                    if (run.Recovering && check is not null) Interlocked.Increment(ref run.FailedRecoveryChecks);
                    _logger.LogWarning(ex, "Could not reconcile prefill run {RunId} for session {SessionId}", run.PrefillRunId, session.Id);
                }
            }
            lock (session.PrefillLock)
            {
                // A drop after this pass's status read already marked the session recovering.
                if (session.Client is not DaemonClientBase { IsConnected: false })
                    session.Recovering = HasReconnectingRun(session);
            }
            var recoveryDoneNowUtc = CacheStatusClock.GetUtcNow().UtcDateTime;
            session.NextRecoveryAtUtc = recoveryDoneNowUtc + _recoveryCheckInterval;
            await SendRecoveryUpdateAsync(session, recoveryDoneNowUtc);
        }
        finally
        {
            session.RecoveryWork.Release();
            if (session.RecoveryRequested)
                FireAndForgetAsync(() => RefreshRunsAsync(session.Id, cancellationToken: CancellationToken.None), nameof(RefreshRunsAsync));
            // A reconnect or a restart leaves restored runs and runs whose send failed at an unknown value, and a
            // pass skips a session while it recovers, so the shares are sent again once recovery ends.
            FireAndForgetAsync(() => RebalanceAutoRunsAsync(), nameof(RebalanceAutoRunsAsync));
        }
    }

    private bool ReplaceCapabilitiesLocked(DaemonSession session, DaemonStatus status)
    {
        bool instanceChanged = session.Capabilities?.DaemonInstanceId is { } previousInstance
            && status.DaemonInstanceId is { } currentInstance
            && previousInstance != currentInstance;
        bool startSavedSignIn = false;
        if (instanceChanged && status.Status != "logged-in")
        {
            session.DaemonRestarted = true;
            bool wantsSavedSignIn = session.IsPersistent
                && Platform is PrefillPlatform.Epic or PrefillPlatform.Xbox
                && session.LoginOperationId is null
                && !session.SignedOut
                && !session.LoginCanceledByPerson;
            if (wantsSavedSignIn)
            {
                if (session.StartupSignIn is { IsCompleted: false })
                {
                    session.SavedSignInOwed = true;
                }
                else
                {
                    startSavedSignIn = true;
                }
            }
        }
        session.Capabilities = status;
        return startSavedSignIn;
    }

    /// <summary>
    /// A container list read runs a recovery pass and the page reads the list again on this update, so the pass
    /// sends only what differs from the last update any path sent. A change another path made without
    /// sending its own update still differs from that, and a recovering flag written and cleared again
    /// without one leaves no record, so pages that read it meanwhile get this update.
    /// </summary>
    private async Task SendRecoveryUpdateAsync(DaemonSession session, DateTime nowUtc)
    {
        RefreshStalled(session, nowUtc);
        var update = DaemonSessionDto.FromSession(session);
        if (JsonSerializer.Serialize(update) != session.LastRecoveryUpdate)
            await NotifyHubAsync(session, EventSessionUpdated, update);
    }

    // A call that would start after the check's deadline stops the pass. When the time ran out in the database, that
    // is a database failure; otherwise the daemon did not answer the check in time, as with a call cut while it waits.
    private static CancellationToken DaemonCallToken(RecoveryCheck? check, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (check is null) return cancellationToken;
        if (check.RanOutInDatabase)
            throw new RunStoreException(new TimeoutException("The check's time ran out in the database before this daemon call started."));
        check.Token.ThrowIfCancellationRequested();
        return check.Token;
    }

    /// <summary>
    /// The 10 s check's token for its pass's daemon calls, and whether its deadline passed while the database was
    /// being read or written.
    /// </summary>
    internal sealed class RecoveryCheck(CancellationToken cancellationToken)
    {
        public CancellationToken Token { get; } = cancellationToken;
        public bool RanOutInDatabase { get; set; }
    }

    // A deadline that passes while the step runs went to the database. One that had already passed went to the work
    // before the step, so the step does not take it.
    private static async Task<T> DatabaseStepAsync<T>(RecoveryCheck? check, Func<Task<T>> step)
    {
        var open = check is { Token.IsCancellationRequested: false };
        try { return await step(); }
        finally
        {
            if (open && check!.Token.IsCancellationRequested) check.RanOutInDatabase = true;
        }
    }

    private static async Task DatabaseStepAsync(RecoveryCheck? check, Func<Task> step)
        => await DatabaseStepAsync(check, async () => { await step(); return true; });

    /// <summary>
    /// A run history read or save that failed. A recovery pass whose daemon answered tells it apart from a daemon
    /// failure by this type, because both can surface as the same exception type.
    /// </summary>
    private sealed class RunStoreException(Exception failure) : Exception(failure.Message, failure);

    private async Task ReconcileRunAsync(DaemonSession session, DaemonRun run, CancellationToken cancellationToken,
        DaemonRunSnapshot? retained = null, RecoveryCheck? check = null)
    {
        if (!await run.PrefillWork.WaitAsync(0, cancellationToken))
        {
            // The holder may have read the daemon before the change this call was told about, as when a canceled
            // run's end arrives during the read that still saw it canceling. The holder reads again when it
            // releases; one that released before the request was written is caught by the second try.
            run.ReconcileRequested = true;
            if (!await run.PrefillWork.WaitAsync(0, cancellationToken)) return;
        }
        run.ReconcileRequested = false;
        try
        {
            if (!IsSessionLive(session) || run.TerminalCompletedFlag != 0) return;
            // The generation is read first: a removal lists itself before it changes the generation, so one that
            // starts between the two reads is either seen running or changes the generation read here.
            string? cacheGeneration = _stateService.GetCacheGeneration();
            bool provesWaiting = run.TakenBack && !CacheRemovalActive;
            var items = new List<DaemonRunItem>();
            var offset = 0;
            DaemonRunSnapshot? snapshot = null;
            bool? firstTerminal = null;
            while (true)
            {
                var page = await session.Client.GetOperationAsync(run.PrefillRunId, run.DaemonInstanceId,
                    offset, cancellationToken: DaemonCallToken(check, cancellationToken));
                if (page.Operation.OperationId != run.PrefillRunId.ToString()
                    || page.Operation.DaemonInstanceId != run.DaemonInstanceId || page.Items is null)
                    throw new JsonException("Operation page has a different run identity.");
                var terminal = page.Operation.State is "completed" or "failed" or "canceled";
                firstTerminal ??= terminal;
                if (terminal && firstTerminal == false)
                {
                    items.Clear(); offset = 0; snapshot = null; firstTerminal = true;
                    continue;
                }
                if (snapshot is null || page.Operation.Sequence >= snapshot.Sequence) snapshot = page.Operation;
                items.AddRange(page.Items);
                if (page.NextOffset is null)
                {
                    if (terminal && items.Select(item => item.AppId).Distinct(StringComparer.Ordinal).Count() != page.TotalItems)
                        run.HistoryIncomplete = true;
                    break;
                }
                if (page.NextOffset <= offset || page.NextOffset > page.TotalItems)
                    throw new JsonException("Operation page does not advance its item offset.");
                offset = page.NextOffset.Value;
            }
            if (!IsSessionLive(session) || snapshot!.Sequence < run.Snapshot.Sequence) return;
            if (provesWaiting) run.KeepWaitingGames(cacheGeneration, items);
            if (snapshot.State is "completed" or "failed" or "canceled")
                await FinishRunAsync(session, run, snapshot, items, cancellationToken, check: check);
            else
            {
                (bool Applied, List<DaemonRunItem> Items) stored;
                try { stored = await DatabaseStepAsync(check, () => _sessionService.SaveRunAsync(run, snapshot, items, false, cancellationToken)); }
                catch (Exception ex) when (ex is not OperationCanceledException) { throw new RunStoreException(ex); }
                if (!stored.Applied) return;
                ApplyRunSnapshot(run, snapshot, items);
                bool reconnecting;
                lock (session.PrefillLock) reconnecting = IsReconnecting(session);
                if (!reconnecting) RefreshStalled(session, CacheStatusClock.GetUtcNow().UtcDateTime);
                await PublishRunAsync(session, run, stored.Items, false, check);
                // Each stored snapshot is a speed reading of every run on the link; a judged window that moves the Auto
                // total re-splits the shares. Only a tuned run's readings judge a window, and the tuner samples while a
                // tuned Auto run exists, read or recovering, so that run's exit and return each start a new window.
                // Without one, the run-set change would clamp the total into the bounds of runs that do not follow it.
                // The tuner's owner reads the time, so one window never mixes two services' clocks.
                var auto = CountAutoRequests(AllDaemons());
                if (auto.TunedRuns > 0 && auto.Owner.AutoTuner.Sample(auto.Owner.CacheStatusClock.GetUtcNow(), auto.Runs,
                        auto.Lowest, auto.Highest))
                    FireAndForgetAsync(() => RebalanceAutoRunsAsync(), nameof(RebalanceAutoRunsAsync));
            }
        }
        catch (DaemonCommandException ex) when (ex.ErrorCode == "operation-not-found")
        {
            if (retained is null)
            {
                var status = await session.Client.GetStatusAsync(DaemonCallToken(check, cancellationToken));
                if (status?.DaemonInstanceId == run.DaemonInstanceId)
                    retained = (status.ActiveOperations ?? []).Concat(status.RecentOperations ?? [])
                        .FirstOrDefault(snapshot => snapshot.OperationId == run.PrefillRunId.ToString());
            }
            // A Start that ended the run without sending it kept that end in memory when its save failed.
            var outcome = retained is { State: "completed" or "failed" or "canceled" } ? retained
                : run.Snapshot is { State: "failed" or "canceled" } ? run.Snapshot
                : run.Snapshot with
                {
                    State = "failed",
                    Reason = "outcome-unknown",
                    Sequence = run.Snapshot.Sequence + 1,
                    UpdatedAt = DateTimeOffset.UtcNow
                };
            // The daemon never had a run that ends with its kept end, so only the others lost item history.
            if (!ReferenceEquals(outcome, run.Snapshot)) run.HistoryIncomplete = true;
            await FinishRunAsync(session, run, outcome, [], cancellationToken, check: check);
        }
        finally
        {
            run.PrefillWork.Release();
            ReconcileIfRequested(session, run);
        }
    }

    // A reconcile that found the run's work busy left a request; the holder reads the run again once the work is free.
    private void ReconcileIfRequested(DaemonSession session, DaemonRun run)
    {
        if (!run.ReconcileRequested || run.TerminalCompletedFlag != 0) return;
        CancellationToken sessionToken;
        try { sessionToken = session.CancellationTokenSource.Token; }
        // A disposed source means the session's teardown owns the run.
        catch (ObjectDisposedException) { return; }
        FireAndForgetAsync(() => ReconcileRunAsync(session, run, sessionToken), nameof(ReconcileRunAsync));
    }

    private async Task FinishRunAsync(DaemonSession session, DaemonRun run, DaemonRunSnapshot snapshot,
        IReadOnlyList<DaemonRunItem> items, CancellationToken cancellationToken, bool containerStopped = false,
        RecoveryCheck? check = null)
    {
        if (run.TerminalCompletedFlag != 0 || (!containerStopped && !IsSessionLive(session))) return;
        if (snapshot.State == "canceled" && run.CancelReason is "stalled" or "auth-lost" or "runtime-exceeded")
            snapshot = snapshot with { State = "failed", Reason = run.CancelReason };
        if (snapshot.FailedApps > 0 && snapshot.State == "completed") snapshot = snapshot with { State = "failed" };
        // Set before the terminal save, so a sign-out's stall check never takes a run whose end is being saved for silent.
        Volatile.Write(ref run.TerminalSavePending, 1);
        (bool Applied, List<DaemonRunItem> Items) stored;
        try { stored = await DatabaseStepAsync(check, () => _sessionService.SaveRunAsync(run, snapshot, items, true, cancellationToken)); }
        catch (Exception ex)
        {
            Volatile.Write(ref run.TerminalSavePending, 0);
            if (ex is OperationCanceledException) throw;
            throw new RunStoreException(ex);
        }
        if (!stored.Applied)
        {
            Volatile.Write(ref run.TerminalSavePending, 0);
            return;
        }
        run.TerminalCompletedFlag = 1;
        ApplyRunSnapshot(run, snapshot, items);
        run.CompletedAtUtc = snapshot.UpdatedAt.UtcDateTime;
        run.PrefillState = snapshot.State switch
        {
            "completed" => PrefillState.Completed,
            "canceled" => PrefillState.Canceled,
            _ => PrefillState.Failed
        };
        Volatile.Write(ref run.LastProgressTicksUtc, 0);
        bool reconnecting;
        lock (session.PrefillLock) reconnecting = IsReconnecting(session);
        if (!reconnecting) RefreshStalled(session, CacheStatusClock.GetUtcNow().UtcDateTime);
        try { await PublishRunAsync(session, run, stored.Items, true, check); }
        finally
        {
            run.TerminalCompletedFlag = 2;
            run.Completion.TrySetResult(DaemonSessionDto.FromRun(run));
            // A removal parked behind this run (BlockWhileRunning) can start now.
            _operationTracker?.NotifyBlockerCleared();
            // A run that ended frees its requests for the others.
            FireAndForgetAsync(() => RebalanceAutoRunsAsync(), nameof(RebalanceAutoRunsAsync));
        }
        // The lists count a run until it gives up its slot, so an update sent during the publish still counted it.
        if (IsSessionLive(session))
            await SendRunSessionUpdateAsync(session, run.PrefillRunId);
    }

    private void ApplyRunSnapshot(DaemonRun run, DaemonRunSnapshot snapshot, IReadOnlyList<DaemonRunItem> items)
    {
        foreach (var item in items)
        {
            if (!run.Items.TryGetValue(item.AppId, out var previous) || item.Sequence > previous.Sequence)
                run.Items[item.AppId] = item;
        }
        // A daemon can send a snapshot after every read, milliseconds apart, and the bytes between two of those
        // swing from none to megabytes, so the speed is measured over a second or more.
        run.SpeedSample ??= run.Snapshot;
        var elapsed = (snapshot.UpdatedAt - run.SpeedSample.UpdatedAt).TotalSeconds;
        if (elapsed >= 1)
        {
            run.BytesPerSecond = Math.Max(0, snapshot.BytesTransferred - run.SpeedSample.BytesTransferred) / elapsed;
            run.SpeedSample = snapshot;
        }
        run.Snapshot = snapshot;
        run.Recovering = false;
        Interlocked.Exchange(ref run.FailedRecoveryChecks, 0);
        if (snapshot.BytesTransferred > run.LastProgressBytes)
        {
            run.LastProgressBytes = snapshot.BytesTransferred;
            Volatile.Write(ref run.LastProgressTicksUtc, CacheStatusClock.GetUtcNow().UtcTicks);
        }
        var failure = snapshot.State == "failed" ? new DaemonCommandException(snapshot.Reason, loginStageKey: SignInLostStageKey) : null;
        run.ErrorMessage = failure?.Message;
        run.ErrorStageKey = failure?.StageKey;
        // A stall and the time limit have no daemon text, so the message is the same key the browser words.
        if (snapshot.State == "failed" && snapshot.Reason == "stalled")
        {
            run.ErrorStageKey = "signalr.scheduledPrefill.failedStalled";
            run.ErrorMessage = run.ErrorStageKey;
        }
        if (snapshot.State == "failed" && snapshot.Reason == "runtime-exceeded")
        {
            run.ErrorStageKey = "signalr.scheduledPrefill.failedMaxRuntime";
            run.ErrorMessage = run.ErrorStageKey;
        }
        run.LastProgress = new PrefillProgress
        {
            OperationId = snapshot.OperationId,
            DaemonInstanceId = snapshot.DaemonInstanceId,
            Sequence = snapshot.Sequence,
            State = snapshot.State,
            Reason = snapshot.Reason,
            CurrentAppId = snapshot.CurrentItem?.AppId,
            CurrentAppName = snapshot.CurrentItem?.Name,
            BytesDownloaded = snapshot.CurrentItem?.BytesTransferred ?? 0,
            PercentComplete = snapshot.CurrentItem?.TotalBytes is > 0
                ? Math.Min(100, 100d * snapshot.CurrentItem.BytesTransferred / snapshot.CurrentItem.TotalBytes.Value) : 0,
            BytesPerSecond = run.BytesPerSecond,
            TotalBytes = snapshot.CurrentItem?.TotalBytes ?? 0,
            TotalApps = snapshot.TotalApps,
            UpdatedApps = snapshot.CompletedApps,
            AlreadyUpToDate = snapshot.CachedApps,
            FailedApps = snapshot.FailedApps,
            CanceledApps = snapshot.CanceledApps,
            SkippedApps = snapshot.SkippedApps,
            TotalBytesTransferred = snapshot.BytesTransferred,
            UpdatedAt = snapshot.UpdatedAt.UtcDateTime,
            ElapsedSeconds = (snapshot.UpdatedAt - snapshot.StartedAt).TotalSeconds,
            TotalTimeSeconds = (snapshot.UpdatedAt - snapshot.StartedAt).TotalSeconds,
            ErrorMessage = run.ErrorMessage,
            ErrorCode = failure?.ErrorCode,
            RequiresLogin = failure?.RequiresLogin
        };
        if (run.TerminalCompletedFlag == 0) run.PrefillState = PrefillState.Running;
    }

    /// <summary>
    /// True when the item is a finished game whose files are in the cache under <paramref name="cacheGeneration"/>, the
    /// present one, so its record may be written.
    /// </summary>
    private bool HoldsItsFiles(DaemonRun run, DaemonRunItem item, string? cacheGeneration)
    {
        if (item.Result != "completed") return false;
        // A run this app started keeps its records: only a removal of another service runs beside it.
        if (!run.TakenBack) return true;
        // A removal or clear changes the generation before its first delete and does not wait for a run no list
        // showed, so the files of a taken-back run's games may be gone. The next prefill checks those games again.
        if (run.Options.CacheGeneration == cacheGeneration) return true;
        // A run that holds no generation is compared by time. No stored time means that no removal has run since the
        // version that stores it, and a removal waits for the runs a list shows.
        if (run.Options.CacheGeneration is null
            && (_stateService.GetCacheGenerationChangedAtUtc() is not { } changedAtUtc
                || changedAtUtc < run.Snapshot.StartedAt.UtcDateTime)) return true;
        return run.WasReadAsWaiting(item.AppId, cacheGeneration);
    }

    private async Task PublishRunAsync(DaemonSession session, DaemonRun run, List<DaemonRunItem> changed, bool terminal,
        RecoveryCheck? check = null)
    {
        foreach (var item in changed)
        {
            // Read before the write: a removal that starts while the write is out changes it, so a record kept with
            // this generation is not written over that removal.
            string? cacheGeneration = _stateService.GetCacheGeneration();
            if (HoldsItsFiles(run, item, cacheGeneration))
            {
                DateTime triedAtUtc = DateTime.UtcNow;
                try
                {
                    var recorded = await DatabaseStepAsync(check, () => RecordCacheAsync(item.AppId, item.Name,
                        item.TotalBytes ?? 0, session.AccountUsername, item.CacheRevision, item.Depots,
                        run.Snapshot.StartedAt.UtcDateTime));
                    if (recorded) await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to record cached app {AppId} for run {RunId}", item.AppId, run.PrefillRunId);
                    _cacheService.KeepUnwritten(new PrefillCacheService.UnwrittenRecord(Platform, item.AppId, item.Name,
                        item.TotalBytes ?? 0, session.AccountUsername, item.CacheRevision, item.Depots,
                        run.Snapshot.StartedAt.UtcDateTime, triedAtUtc, cacheGeneration));
                }
            }
        }
        if (terminal && run.Items.Values.Any(item => item.Result == "completed"))
            FireAndForgetAsync(OnRunDownloadedAsync, nameof(OnRunDownloadedAsync));
        var progressEvent = new { sessionId = session.Id, progress = run.LastProgress };
        var live = IsSessionLive(session);
        if (!live)
        {
            // A Stop ends its runs after the session left the live list, and a Stop whose container removal fails
            // sends no SessionEnded, so the open pages learn each run's end here. A failed send keeps its
            // subscription: the SessionEnded of a retried Stop still has to reach that page.
            if (!terminal) return;
            string[] subscribers;
            lock (session.PrefillLock) subscribers = session.SubscribedConnections.ToArray();
            foreach (var connectionId in subscribers)
            {
                try
                {
                    await SendToClientAsync(connectionId, EventPrefillProgress, progressEvent).WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to send the end of prefill {RunId} to {ConnectionId}", run.PrefillRunId, connectionId);
                }
            }
        }
        else
        {
            await RaisePrefillProgressAsync(session, run.LastProgress!, run.Snapshot.Sequence);
            await BroadcastToSubscribersAsync(session, EventPrefillProgress, progressEvent);
        }
        SessionAudience audience = await GetAudienceAsync(session);
        // The admin Prefill Sessions list re-reads this session's games only when a save changed one of them. The
        // history and account-holder sends go to every allowed page, so they also reach a run that ends after its session
        // left the live list.
        if (terminal || changed.Count > 0)
            await BroadcastHistoryUpdatedAsync(session.Id, audience, session.IsPersistent);
        if (terminal)
        {
            var terminalEvent = new
            {
                sessionId = session.Id,
                operationId = run.PrefillRunId,
                daemonInstanceId = run.DaemonInstanceId,
                state = run.Snapshot.State,
                durationSeconds = (int)(run.Snapshot.UpdatedAt - run.Snapshot.StartedAt).TotalSeconds,
                run = DaemonSessionDto.FromRun(run)
            };
            if (live)
                await BroadcastToSubscribersAsync(session, EventPrefillStateChanged, terminalEvent);
            // The run is already saved, so a notice that outlasts its bound is logged and does not fail the run.
            try
            {
                await NotifySessionAdminsAsync(audience, session.IsPersistent, EventPrefillStateChanged, terminalEvent).WaitAsync(TimeSpan.FromSeconds(5), CacheStatusClock);
            }
            catch (TimeoutException ex)
            {
                _logger.LogWarning(ex, "The ending of prefill {RunId} is still being sent to the account holders", run.PrefillRunId);
            }
        }
        if (!live) return;
        // A run's end sends its session update from FinishRunAsync, once the run no longer holds its slot.
        if (!terminal)
            await SendRunSessionUpdateAsync(session, run.PrefillRunId);
        await ReportSessionActivityAsync(session, present: true);
    }

    private async Task SendRunSessionUpdateAsync(DaemonSession session, Guid runId)
    {
        try
        {
            await NotifyHubAsync(session, EventSessionUpdated, DaemonSessionDto.FromSession(session)).WaitAsync(TimeSpan.FromSeconds(5), CacheStatusClock);
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(ex, "The session update for prefill {RunId} is still waiting to be sent", runId);
        }
    }

    private Task<bool> RecordCacheAsync(
        string appId,
        string? appName,
        long totalBytes,
        string? cachedBy,
        string? cacheRevision,
        IReadOnlyList<DepotManifestProgressInfo>? depots,
        DateTime runStartedAtUtc,
        DateTime? firstTriedAtUtc = null)
    {
        if (Platform != PrefillPlatform.Steam)
            return _cacheService.RecordCachedAppAsync(Platform, appId, appName, totalBytes, cachedBy, cacheRevision,
                runStartedAtUtc, firstTriedAtUtc);
        return long.TryParse(appId, out var numericAppId)
            ? _cacheService.RecordSteamCacheAsync(numericAppId, appName, totalBytes, cachedBy, depots, runStartedAtUtc,
                firstTriedAtUtc)
            : Task.FromResult(false);
    }

}
