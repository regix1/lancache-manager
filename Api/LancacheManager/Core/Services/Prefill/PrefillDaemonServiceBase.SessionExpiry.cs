// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;

namespace LancacheManager.Core.Services;

public abstract partial class PrefillDaemonServiceBase
{
    /// <summary>
    /// Single per-tick pass over this daemon's in-memory sessions, called externally once a minute by
    /// <see cref="LancacheManager.Infrastructure.Services.PersistentSessionExpiryService"/> across all
    /// platforms (replaces the old per-instance <see cref="System.Threading.Timer"/>-driven
    /// <c>CleanupExpiredSessions</c>). Does four things, the first three preserving exact prior behavior:
    /// (1) flags expired persistent sessions <see cref="DaemonSession.NeedsRelogin"/> and pushes a
    /// SignalR update - the container is NEVER torn down; (2) terminates expired non-persistent
    /// sessions; (3) fails stalled non-persistent prefills via the existing stall watchdog; (4) cancels
    /// a login nobody came back to answer, which no other clock covers because both of a login's
    /// existing deadlines run in the browser. Termination
    /// and stall-failure are properly awaited here (no longer fire-and-forget) since this is no longer
    /// constrained by a synchronous <see cref="System.Threading.TimerCallback"/> signature. Per-session
    /// work within each phase runs concurrently via <see cref="Task.WhenAll(IEnumerable{Task})"/>, and
    /// every unit of work is individually try/catch-isolated so one session's teardown exception can
    /// never abort processing of the rest of that tick's sessions - this restores the isolation the old
    /// fire-and-forget pattern gave for free, now that these calls are properly awaited instead.
    /// </summary>
    public async Task<PrefillSessionExpiryResult> ProcessSessionExpiryAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var flaggedNeedsRelogin = 0;
        var terminated = 0;
        var stalledFailed = 0;
        var abandonedLoginsCanceled = 0;

        // Written before the sessions are looked at: the run of a kept record may have ended and its session closed.
        if (await _cacheService.WriteKeptRecordsAsync(Platform, _stateService.GetCacheGeneration,
                record => DatabaseStepAsync(null, () => RecordCacheAsync(record.AppId, record.AppName, record.TotalBytes,
                    record.CachedBy, record.CacheRevision, record.Depots, record.RunStartedAtUtc, record.CachedAtUtc)),
                cancellationToken))
            await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);

        // A session with no runs still needs a pass while it is recovering or a pass skipped its read. The reads
        // run together because one whose daemon cannot be reached waits out the client's connect bound, and the
        // host's stop ends them so the services that stop guest containers on shutdown are not held behind them.
        // A session failed because its container stopped is read too, so one started again in Docker comes back.
        List<DaemonSession> recovering = _sessions.Values.Where(session => ((!session.Runs.IsEmpty || session.Recovering || session.RecoveryRequested)
                && session.Status == DaemonSessionStatus.Active)
            || session.StoppedContainerReads >= StoppedContainerReadLimit).ToList();
        // A session whose 10 s check runs is read by that check; a second read here would count a second failed check.
        await Task.WhenAll(recovering.Where(session => session.NextRecoveryAtUtc <= nowUtc
                && Volatile.Read(ref session.RecoveryChecksRunning) == 0)
            .Select(session => RefreshRunsAsync(session.Id, cancellationToken: cancellationToken)));
        foreach (var session in recovering)
        {
            foreach (var run in session.Runs.Values.Where(run => run.TerminalCompletedFlag == 0 && !run.CancelRequested))
            {
                // A scheduled run stalls on the schedule's own timeout, the one its watch uses; a run restored with
                // no watch is still ended, only not sooner than the admin allowed.
                var stallTimeout = GetRunStallTimeout(run);
                if (run.SilentFor(nowUtc) is not { } silentFor || silentFor <= stallTimeout)
                    continue;
                try
                {
                    if (await FailStalledSessionAsync(session, run.PrefillRunId, nowUtc,
                        stallTimeout, run.PrefillScheduleId))
                        stalledFailed++;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not request cancellation of stalled prefill {RunId}", run.PrefillRunId);
                }
            }
            stalledFailed += await EndOverdueReconnectingRunsAsync(session, nowUtc);
            try
            {
                if (RefreshStalled(session, nowUtc))
                    await SendRecoveryUpdateAsync(session, nowUtc);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not send stall update for session {SessionId}", session.Id);
            }
            // A cancel the daemon has not ended within the run's own stall timeout is ended here, because no daemon
            // event will end it.
            foreach (var run in session.Runs.Values.Where(run => run.TerminalCompletedFlag == 0 && run.CancelRequested
                && run.CancelDeadlineUtc <= nowUtc && !run.Recovering && !session.Recovering))
            {
                try
                {
                    await run.PrefillWork.WaitAsync(cancellationToken);
                    try
                    {
                        // A dropped socket marks the run and session recovering under the prefill lock only, so the
                        // filter above may have read them before the drop.
                        if (run.TerminalCompletedFlag != 0 || run.Recovering || session.Recovering) continue;
                        // A daemon that ended the run while its end event was lost still holds that end, which the
                        // reconcile after this hold saves. A lost connection leaves the run to the recovery pass.
                        try
                        {
                            var page = await session.Client.GetOperationAsync(run.PrefillRunId, run.DaemonInstanceId,
                                cancellationToken: cancellationToken);
                            if (page.Operation.State is "completed" or "failed" or "canceled")
                            {
                                run.ReconcileRequested = true;
                                continue;
                            }
                        }
                        // The host's stop leaves the run to the next start's recovery; the command's own bound still
                        // ends it here.
                        catch (Exception ex) when (ex is not (IOException or System.Net.Sockets.SocketException)
                            && !cancellationToken.IsCancellationRequested)
                        {
                            _logger.LogWarning(ex, "Could not read the end of prefill {RunId} whose cancel went unanswered", run.PrefillRunId);
                        }
                        run.HistoryIncomplete = true;
                        await FinishRunAsync(session, run, run.Snapshot with
                        {
                            State = "failed",
                            Reason = run.CancelReason is "stalled" or "auth-lost" or "runtime-exceeded"
                                ? run.CancelReason : "outcome-unknown",
                            Sequence = run.Snapshot.Sequence + 1,
                            UpdatedAt = DateTimeOffset.UtcNow
                        }, [], CancellationToken.None);
                    }
                    finally
                    {
                        run.PrefillWork.Release();
                        ReconcileIfRequested(session, run);
                    }
                }
                // The host's stop leaves the run open and ends the sweep; it is not a run that could not be ended.
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not end prefill {RunId} whose cancel went unanswered", run.PrefillRunId);
                }
            }
        }

        var expiredSessions = _sessions.Values
            .Where(s => s.Status == DaemonSessionStatus.Active && PrefillSessionExpiryGates.IsExpired(s.ExpiresAt, nowUtc))
            .ToList();

        async Task ProcessExpiredSessionAsync(DaemonSession session)
        {
            try
            {
                if (PrefillSessionExpiryGates.ShouldFlagNeedsRelogin(session, nowUtc))
                {
                    _logger.LogInformation(
                        "Persistent session past expiry: {SessionId}. Flagging for re-login (container left running).",
                        session.Id);
                    session.NeedsRelogin = true;
                    Interlocked.Increment(ref flaggedNeedsRelogin);

                    // Close the SignalR gap: the prior Timer-based reaper flipped this flag silently (a sync
                    // TimerCallback can't cleanly await a broadcast). Mirrors NotifyAuthStateChangeAsync's
                    // "mutate, then broadcast, wrapped in try/catch" shape so a broadcast failure never masks
                    // the state mutation that already happened above.
                    try
                    {
                        await NotifyHubAsync(session, EventSessionUpdated, DaemonSessionDto.FromSession(session));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Failed to broadcast session update after expiry flag for session {SessionId}",
                            session.Id);
                    }
                }
                else if (PrefillSessionExpiryGates.ShouldTerminate(session, nowUtc))
                {
                    _logger.LogInformation("Session expired: {SessionId}", session.Id);
                    await TerminateSessionAsync(session.Id, "Session expired", reasonKey: SessionExpiredReasonKey);
                    Interlocked.Increment(ref terminated);
                }
            }
            catch (Exception ex)
            {
                // Per-session isolation: TerminateSessionAsync is now properly awaited (no longer
                // fire-and-forget), so without this try/catch one session's teardown exception would
                // propagate out of the Task.WhenAll below and abort processing of every other session
                // in this tick - including the stall watchdog phase that runs after this one.
                _logger.LogError(ex, "Error processing session expiry for session {SessionId}", session.Id);
            }
        }

        await Task.WhenAll(expiredSessions.Select(ProcessExpiredSessionAsync));

        // Abandoned-login watchdog: both of a login's existing deadlines run in the browser, so a person
        // who opens the sign-in and closes the tab leaves the session sitting in LoggingIn with a card on
        // the bar that nothing ever clears. Re-reads _sessions fresh for the same reason the stall phase
        // above does: the phases before this one can remove entries mid-tick.
        // The attempt is read before the gate. A new start moves the deadline before it moves the attempt, so an attempt
        // read first that passes the gate is the overdue one, and the cancel below never ends a sign-in started after it.
        var abandonedLogins = new List<(DaemonSession Session, long Attempt)>();
        foreach (var candidate in _sessions.Values)
        {
            long attempt;
            lock (candidate.PrefillLock) attempt = candidate.LoginAttempt;
            if (PrefillSessionExpiryGates.ShouldCancelAbandonedLogin(candidate, nowUtc))
                abandonedLogins.Add((candidate, attempt));
        }

        async Task ProcessAbandonedLoginAsync((DaemonSession Session, long Attempt) abandoned)
        {
            try
            {
                _logger.LogInformation(
                    "Login for session {SessionId} went unanswered past its deadline. Canceling it.",
                    abandoned.Session.Id);
                if (await CancelLoginAsync(abandoned.Session.Id, loginAttempt: abandoned.Attempt,
                        stopReason: "common.notifications.warnings.signInExpired",
                        cancellationToken: cancellationToken))
                {
                    Interlocked.Increment(ref abandonedLoginsCanceled);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Same per-session isolation as the two phases above. A cancel whose daemon round-trip
                // failed deliberately leaves the login resumable (see CancelLoginAsync), so the next tick
                // sees it again and tries once more.
                _logger.LogWarning(ex, "Error canceling abandoned login for session {SessionId}", abandoned.Session.Id);
            }
        }

        await Task.WhenAll(abandonedLogins.Select(ProcessAbandonedLoginAsync));

        return new PrefillSessionExpiryResult(flaggedNeedsRelogin, terminated, stalledFailed, abandonedLoginsCanceled);
    }

    /// <summary>
    /// Fails a stalled run: marks it stalled, then cancels it so its terminal state stays <c>Failed</c>
    /// (a stall is a failure, not a user cancellation). Returns false when the run is gone, already
    /// ending, owned by another schedule, recovering, has moved bytes within the threshold, or the daemon
    /// did not answer the cancel; a recorded cancel the daemon did not answer is sent by the recovery pass.
    /// </summary>
    internal async Task<bool> FailStalledSessionAsync(
        DaemonSession session, Guid runId, DateTime nowUtc, TimeSpan stallThreshold, Guid? scheduleId = null)
    {
        if (!session.Runs.TryGetValue(runId, out var run))
            return false;
        await run.PrefillWork.WaitAsync();
        var cancelRecorded = false;
        try
        {
            // A run whose daemon connection is down gets no progress through no fault of its own.
            if (!IsSessionLive(session) || run.TerminalCompletedFlag != 0
                || run.PrefillScheduleId != scheduleId || run.CancelRequested
                || run.Recovering || session.Recovering)
                return false;
            if (run.SilentFor(nowUtc) is not { } silentFor || silentFor <= stallThreshold)
                return false;
            await RecordRunCancellationAsync(run, "stalled");
            run.CancelReason = "stalled";
            run.CancelDeadlineUtc = nowUtc + stallThreshold;
            run.CancelRequested = true;
            cancelRecorded = true;
        }
        finally
        {
            run.PrefillWork.Release();
            // With a cancel recorded, the cancel below reconciles the run.
            if (!cancelRecorded) ReconcileIfRequested(session, run);
        }
        return await CancelPrefillRunAsync(session.Id, runId, true, reason: "stalled");
    }

    // A scheduled run stalls on the schedule's own timeout, the one its watch uses; any other run on the admin's.
    private TimeSpan GetRunStallTimeout(DaemonRun run)
        => run.PrefillScheduleId.HasValue
            ? _stateService.GetScheduledPrefillConfig().StallTimeout
            : TimeSpan.FromSeconds(GetStallTimeoutSeconds());

    private void ResetRunReconnectDeadline(DaemonRun run, DateTime nowUtc)
    {
        run.ReconnectDeadlineUtc = nowUtc + GetRunStallTimeout(run);
        Interlocked.Exchange(ref run.FailedRecoveryChecks, 0);
    }

    // The deadline is set once, when the run starts reconnecting, and stays while it reconnects.
    private void MarkRunRecovering(DaemonSession session, DaemonRun run)
    {
        if (!run.Recovering)
        {
            run.Recovering = true;
            ResetRunReconnectDeadline(run, CacheStatusClock.GetUtcNow().UtcDateTime);
        }
        // A run restored at startup is flagged before its session is live, so its first failed read starts the check.
        StartRecoveryChecks(session);
    }

    private static readonly TimeSpan _recoveryCheckInterval = TimeSpan.FromSeconds(10);

    // One check per session, however many of its runs start reconnecting.
    private void StartRecoveryChecks(DaemonSession session)
    {
        if (Interlocked.CompareExchange(ref session.RecoveryChecksRunning, 1, 0) == 0)
            FireAndForgetAsync(() => CheckReconnectingRunsAsync(session), nameof(CheckReconnectingRunsAsync));
    }

    private static bool HasReconnectingRun(DaemonSession session)
        => session.Runs.Values.Any(run => run.Recovering && run.TerminalCompletedFlag == 0);

    // On a non-concurrent daemon with an authenticated client, Recovering only mirrors an active run rather than a drop.
    // Checking IsAuthenticated keeps a session reconnecting while AuthenticateAsync is still in flight.
    private static bool IsReconnecting(DaemonSession session)
        => session.Recovering && (session.Client is DaemonClientBase { IsAuthenticated: false }
            || session.Capabilities?.SupportsConcurrentPrefill == true);

    private static void ClearReconnectClock(DaemonSession session)
    {
        session.RecoveringSinceUtc = null;
        if (session.Capabilities is { SupportsConcurrentPrefill: false }
            && session.Client is DaemonClientBase client)
            session.RecoveringAuthenticatedConnection = client.LastAuthenticatedConnection;
    }

    // On a known non-concurrent daemon, an authenticated connection that occurred after the current reconnect stamp
    // ended the earlier drop, so any later drop starts a fresh session clock and run recovery deadline while drops
    // from attempts that never authenticated keep the earlier drop's stamp.
    private void ResetNonConcurrentReconnectIfReconnected(DaemonSession session, DateTime nowUtc)
    {
        if (session.Capabilities is not { SupportsConcurrentPrefill: false }
            || session.Client is not DaemonClientBase client)
            return;
        var authenticatedConnection = client.LastAuthenticatedConnection;
        if (authenticatedConnection == 0 || authenticatedConnection == session.RecoveringAuthenticatedConnection)
            return;
        if (session.RecoveringSinceUtc is null)
        {
            session.RecoveringAuthenticatedConnection = authenticatedConnection;
            return;
        }
        ClearReconnectClock(session);
        foreach (var run in session.Runs.Values)
        {
            if (run.TerminalCompletedFlag == 0 && run.Recovering)
                ResetRunReconnectDeadline(run, nowUtc);
        }
    }

    // Starts the reconnect clock when the session enters a reconnecting state, under the same lock RefreshStalled uses.
    private void MarkSessionRecovering(DaemonSession session)
    {
        lock (session.PrefillLock)
        {
            session.Recovering = true;
            if (IsReconnecting(session))
            {
                var nowUtc = CacheStatusClock.GetUtcNow().UtcDateTime;
                ResetNonConcurrentReconnectIfReconnected(session, nowUtc);
                session.RecoveringSinceUtc ??= nowUtc;
            }
        }
    }

    private static readonly TimeSpan _reconnectStallThreshold = TimeSpan.FromSeconds(30);

    internal bool RefreshStalled(DaemonSession session, DateTime nowUtc)
    {
        lock (session.PrefillLock)
        {
            var reconnecting = IsReconnecting(session);
            if (reconnecting)
            {
                ResetNonConcurrentReconnectIfReconnected(session, nowUtc);
                session.RecoveringSinceUtc ??= nowUtc;
            }
            else
                ClearReconnectClock(session);

            var stalled = reconnecting && nowUtc - session.RecoveringSinceUtc!.Value >= _reconnectStallThreshold;
            if (!stalled)
            {
                foreach (var run in session.Runs.Values)
                {
                    if (run.CompletedAtUtc.HasValue) continue;
                    if (run.CancelRequested && run.CancelReason is not ("stalled" or "runtime-exceeded")) continue;
                    if (run.Recovering && reconnecting) continue;
                    if (run.SilentFor(nowUtc) is { } silentFor && silentFor > GetRunStallTimeout(run) / 2)
                    {
                        stalled = true;
                        break;
                    }
                }
            }

            if (session.Stalled == stalled) return false;
            session.Stalled = stalled;
            return true;
        }
    }

    // The sweep reads a session once a minute; a reconnecting run's checks start _recoveryCheckInterval apart and a
    // read still waiting when the next check is due is a failed check, so RecoveryCheckLimit failed checks end the
    // run 60-70 s after it started reconnecting, even when a stopped daemon's connect would wait 30 s.
    private async Task CheckReconnectingRunsAsync(DaemonSession session)
    {
        var sessionEnded = session.CancellationTokenSource.Token;
        try
        {
            var nextCheck = CacheStatusClock.GetUtcNow() + _recoveryCheckInterval;
            while (IsSessionLive(session) && HasReconnectingRun(session))
            {
                var wait = nextCheck - CacheStatusClock.GetUtcNow();
                // A check whose read used its whole interval is followed by the next one at once.
                if (wait > TimeSpan.Zero) await Task.Delay(wait, CacheStatusClock, sessionEnded);
                nextCheck = CacheStatusClock.GetUtcNow() + _recoveryCheckInterval;
                await RefreshRunsAsync(session.Id, _recoveryCheckInterval, sessionEnded);
                await EndOverdueReconnectingRunsAsync(session, CacheStatusClock.GetUtcNow().UtcDateTime);
            }
        }
        catch (OperationCanceledException) when (sessionEnded.IsCancellationRequested)
        {
            // The session ended.
            return;
        }
        finally
        {
            // A full fence: the clear is seen before the restart line reads the runs, as StartRecoveryChecks'
            // exchange orders a marking's flag before its read of this field.
            Interlocked.Exchange(ref session.RecoveryChecksRunning, 0);
        }
        // A run marked reconnecting after the loop's last look found it still running and started none.
        if (IsSessionLive(session) && HasReconnectingRun(session)) StartRecoveryChecks(session);
    }

    // Six checks in a row, one every _recoveryCheckInterval, end a reconnecting run about a minute after it started
    // reconnecting.
    private const int RecoveryCheckLimit = 6;

    /// <summary>
    /// Ends a run that is still reconnecting, here and without its daemon. A run that is not reconnecting is left as
    /// it is. The daemon is told to stop the run when it answers again (<see cref="RecoverRunsAsync"/>).
    /// </summary>
    internal async Task<bool> EndReconnectingRunAsync(DaemonSession session, DaemonRun run, string state, string? reason)
    {
        // A Start holds the run while its prefill send waits on the daemon (10 s at most, DaemonClientBase.PrefillAsync);
        // waiting one check interval keeps the 10 s check moving, and the run is ended at a later check.
        using (var leaseBound = new CancellationTokenSource(_recoveryCheckInterval, CacheStatusClock))
        {
            try
            {
                await run.PrefillWork.WaitAsync(leaseBound.Token);
            }
            catch (OperationCanceledException) when (leaseBound.IsCancellationRequested)
            {
                return false;
            }
        }
        try
        {
            if (run.TerminalCompletedFlag != 0 || !run.Recovering) return false;
            run.HistoryIncomplete = true;
            await FinishRunAsync(session, run, run.Snapshot with
            {
                State = state,
                Reason = reason,
                Sequence = run.Snapshot.Sequence + 1,
                UpdatedAt = DateTimeOffset.UtcNow
            }, [], CancellationToken.None);
        }
        finally
        {
            run.PrefillWork.Release();
            ReconcileIfRequested(session, run);
        }
        // A pass reads the daemon again, so a session whose daemon answers stops recovering and takes new prefills.
        FireAndForgetAsync(() => RefreshRunsAsync(session.Id), nameof(RefreshRunsAsync));
        // FinishRunAsync saves nothing for a session that is no longer live or a save the store refused.
        return run.TerminalCompletedFlag != 0;
    }

    /// <summary>Ends a reconnecting run by hand; false when the run is still reconnecting afterwards.</summary>
    public async Task<bool> EndReconnectingRunAsync(string sessionId, Guid runId)
    {
        // A run that is gone, or that a read reconciled in the meantime, has nothing left to end.
        if (!_sessions.TryGetValue(sessionId, out var session) || !session.Runs.TryGetValue(runId, out var run))
            return true;
        await EndReconnectingRunAsync(session, run, "canceled", null);
        return run.TerminalCompletedFlag != 0 || !run.Recovering;
    }

    // A run reconnects until its daemon reads it, RecoveryCheckLimit checks in a row fail, or its stall timeout
    // from when it started reconnecting passes, whichever comes first.
    private async Task<int> EndOverdueReconnectingRunsAsync(DaemonSession session, DateTime nowUtc)
    {
        var ended = 0;
        foreach (var run in session.Runs.Values.Where(run => run.TerminalCompletedFlag == 0 && run.Recovering
            && (run.FailedRecoveryChecks >= RecoveryCheckLimit || run.ReconnectDeadlineUtc <= nowUtc)))
        {
            try
            {
                // A recorded cancel ends as one: FinishRunAsync turns it into failed with a recorded stall, sign-out
                // or time-limit reason, and a person's own cancel stays canceled, as the End button's does.
                var ending = run.CancelRequested
                    ? EndReconnectingRunAsync(session, run, "canceled", null)
                    : EndReconnectingRunAsync(session, run, "failed", "stalled");
                if (await ending) ended++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not end reconnecting prefill {RunId}", run.PrefillRunId);
            }
        }
        return ended;
    }
}
