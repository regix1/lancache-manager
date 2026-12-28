// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Net;
using System.Runtime.ExceptionServices;
using Docker.DotNet;
using Docker.DotNet.Models;
using LancacheManager.Models;
using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Core.Services;

public abstract partial class PrefillDaemonServiceBase
{
    /// <summary>
    /// Ends every running session of a banned person or a banned username and returns how many of them could
    /// not be ended. A persistent container goes on, because it belongs to the administrator and not to the
    /// person who is banned.
    ///
    /// Both ban routes call this after they stored the ban. Steam, Epic and Xbox also call it from
    /// <see cref="OnAuthenticatedAsync"/>: Epic and Xbox learn the username only after the sign-in, and a Steam
    /// username can be banned after it was typed and before the sign-in finished.
    /// </summary>
    internal async Task<int> KickBannedSessionsAsync()
    {
        var stops = new List<Task>();
        foreach (DaemonSession session in _sessions.Values.Where(PrefillSessionService.IsTerminatableByAdmin))
        {
            bool nameBanned = session.AuthState == DaemonAuthState.Authenticated
                && !string.IsNullOrEmpty(session.Username)
                && await _sessionService.IsUsernameBannedAsync(session.Username);
            if (!nameBanned && !await _sessionService.IsUserIdBannedAsync(session.UserId, session.EarlierGuestSessionIds))
                continue;

            _logger.LogWarning(
                "Terminating {ServiceName} session {SessionId} of a banned user",
                ServiceName, session.Id);
            stops.Add(TerminateSessionAsync(session.Id, "Banned by admin", true, reasonKey: BannedReasonKey));
        }

        try { await Task.WhenAll(stops); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{ServiceName} cleanup after a ban is incomplete; unfinished stages remain available for retry", ServiceName);
        }
        return stops.Count(stop => !stop.IsCompletedSuccessfully);
    }

    /// <summary>
    /// Terminates a session and cleans up resources
    /// </summary>
    /// <param name="force">If true, skips the daemon shutdown and 1-second stop before removal. A teardown that keeps its login still waits <see cref="KeptLoginStopSeconds"/> seconds for Docker to stop the container first.</param>
    /// <param name="keepLogin">If true, a persistent session is not logged out, so its saved login stays on the volume</param>
    /// <param name="reasonKey">Translation key of this kind of stop. The session-ended event carries it to the owner's tabs, and each run the stop cancels stores it as its reason, so its history row says which stop ended it</param>
    public Task TerminateSessionAsync(string sessionId, string reason = "User requested", bool force = false, string? terminatedBy = null, bool keepLogin = false, string reasonKey = StoppedReasonKey)
        => StartTermination(sessionId, reason, force, terminatedBy, imageChange: null, keepLogin, reasonKey).Work;

    private const string StoppedReasonKey = "signalr.prefillSession.stopped";
    private const string SessionExpiredReasonKey = "signalr.prefillSession.expired";
    private const string ServiceShutdownReasonKey = "signalr.prefillSession.serviceShutdown";
    internal const string BannedReasonKey = "signalr.prefillSession.banned";
    internal const string StoppedByAdminReasonKey = "signalr.prefillSession.stoppedByAdmin";
    internal const string EndedByUserReasonKey = "signalr.prefillSession.endedByUser";
    internal const string AccessEndedReasonKey = "signalr.prefillSession.accessEnded";
    internal const string ImageUpdatedReasonKey = "signalr.prefillSession.imageUpdated";
    internal const string SettingsUpdatedReasonKey = "signalr.prefillSession.settingsUpdated";

    private (bool Claimed, Task Work) TryStartImageTermination(PersistentImageChange change)
        => StartTermination(
            change.Session.Id,
            "Persistent container image updated",
            force: true,
            terminatedBy: "system",
            change,
            keepLogin: false,
            StoppedReasonKey);

    private (bool Claimed, Task Work) StartTermination(
        string sessionId,
        string reason,
        bool force,
        string? terminatedBy,
        PersistentImageChange? imageChange,
        bool keepLogin,
        string reasonKey)
    {
        SessionTermination termination;
        TaskCompletionSource? completion = null;
        Task work;
        var claimed = false;
        lock (_terminationSync)
        {
            if (!_terminations.TryGetValue(sessionId, out termination!))
            {
                if (!_sessions.TryGetValue(sessionId, out var current)
                    || (imageChange is not null && !ReferenceEquals(current, imageChange.Session))
                    || !_sessions.TryRemove(sessionId, out var session)
                    || !ReferenceEquals(current, session))
                {
                    return (false, Task.CompletedTask);
                }
                termination = new SessionTermination
                {
                    Session = session,
                    Reason = reason,
                    ReasonKey = reasonKey,
                    TerminatedBy = terminatedBy,
                    ImageChange = imageChange,
                    KeepLogin = keepLogin
                };
                _terminations[sessionId] = termination;
                claimed = true;
                // An image update's attempt that registered had its own daemon, so the next attempt takes a new
                // id and row: browser state and the row's sign-in marks stay with the life that ended here.
                if (GetPendingImageChange() is { } pending
                    && string.Equals(pending.CreatedSessionId, sessionId, StringComparison.Ordinal))
                    pending.CreatedSessionId = null;
            }
            else if (imageChange is not null && ReferenceEquals(termination.ImageChange, imageChange))
                claimed = true;
            if (termination.Complete)
                return (claimed, Task.CompletedTask);
            if (termination.Work is not { IsCompleted: false })
            {
                if (!termination.Removed && termination.Removal is { IsCompleted: true, IsCompletedSuccessfully: false })
                    termination.Removal = null;
                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                termination.Work = completion.Task;
            }
            work = termination.Work;
        }
        if (force && !termination.Session.IsPersistent && !termination.Removed)
            _ = RemoveContainerAsync(termination);
        if (completion != null)
            _ = FinishTerminationAsync(termination, force, completion);
        return (claimed, work);
    }

    private async Task FinishTerminationAsync(SessionTermination termination, bool force, TaskCompletionSource completion)
    {
        var session = termination.Session;
        try
        {
            // Dispatch physical teardown before cancellation callbacks, history or notification work.
            var removal = termination.Removed ? Task.CompletedTask : StopContainerAsync(termination, force);
            session.Status = DaemonSessionStatus.Failed;
            session.IsStopping = true;
            session.ErrorMessage = "errors.prefill.cleanupInProgress";
            ClearPendingLoginChallenge(session);
            session.Client.ClearPendingChallenges();
            var cancellation = session.CancellationTokenSource.CancelAsync();
            // The app ended the session, not the person signing in. A cancel already out owns its Canceled ending.
            if (termination.ReasonKey is SessionExpiredReasonKey or ServiceShutdownReasonKey && !session.LoginCanceling)
                session.LoginStopReason ??= "common.notifications.warnings.signInSessionEnded";
            CompleteLoginOperation(session);
            try
            {
                await removal;
                termination.Removed = true;
                if (termination.ImageChange is { } imageChange)
                    imageChange.ContainerRemoved = true;
            }
            finally
            {
                // The session already left every list, so nothing else can end its runs, even when
                // the container removal failed.
                await cancellation;
                // One run's failed save must not leave the later runs unended; the first failure is raised after
                // the loop, so the session stays listed and a retried Stop ends the run whose save failed.
                Exception? saveFailure = null;
                foreach (var run in session.Runs.Values.Where(run => run.TerminalCompletedFlag == 0))
                {
                    await run.PrefillWork.WaitAsync();
                    try
                    {
                        // An end the daemon never had and the database never saved keeps its own state and reason.
                        await FinishRunAsync(session, run, run.Snapshot is { State: "failed" or "canceled" } ? run.Snapshot : run.Snapshot with
                        {
                            State = "canceled",
                            Reason = termination.ReasonKey,
                            Sequence = run.Snapshot.Sequence + 1,
                            CanceledApps = Math.Max(run.Snapshot.CanceledApps, run.Snapshot.TotalApps
                                - run.Snapshot.CompletedApps - run.Snapshot.CachedApps - run.Snapshot.FailedApps - run.Snapshot.SkippedApps),
                            UpdatedAt = DateTimeOffset.UtcNow
                        }, [], CancellationToken.None, containerStopped: true);
                    }
                    catch (Exception ex)
                    {
                        saveFailure ??= ex;
                        _logger.LogWarning(ex, "Could not end prefill {RunId} while stopping session {SessionId}",
                            run.PrefillRunId, session.Id);
                    }
                    finally { run.PrefillWork.Release(); }
                }
                lock (_terminationSync)
                {
                    termination.RunsReleased = true;
                }
                // The session left the live list, so a removal parked behind its runs can start, also when a run's
                // end could not be saved and so raised nothing.
                _operationTracker?.NotifyBlockerCleared();
                // A person's stop is recorded even when the removal or a run's save failed, so a restart does not
                // bring the container back and the next Start does not keep the stored login.
                if ((!termination.Removed || saveFailure is not null) && session.IsPersistent && termination.ImageChange is null
                    && !termination.KeepLogin && !termination.Persisted)
                {
                    await _sessionService.TerminateSessionAsync(session.Id, termination.Reason, termination.TerminatedBy,
                        replaceOrphaned: session.IsPersistent && !termination.KeepLogin);
                    termination.Persisted = true;
                }
                if (saveFailure is not null)
                    ExceptionDispatchInfo.Throw(saveFailure);
            }
            var registration = GuestGate.GetStarts(session.UserId).FirstOrDefault(start => ReferenceEquals(start.Session, session));
            if (registration != null)
            {
                await registration.Registration.Task;
                await registration.Publication.Task;
            }

            await DrainSessionEventsAsync(session);
            if (termination.ImageChange is null && !termination.Persisted)
            {
                // A persistent teardown that erases the login also ends a row an errored replacement marked
                // Orphaned, so the fresh-login guard does not keep that login.
                await _sessionService.TerminateSessionAsync(session.Id, termination.Reason, termination.TerminatedBy,
                    replaceOrphaned: session.IsPersistent && !termination.KeepLogin);
                termination.Persisted = true;
            }
            session.Status = DaemonSessionStatus.Canceled;
            session.EndedAt ??= DateTime.UtcNow;
            session.ErrorMessage = null;
            if (termination.ImageChange is null && !termination.GlobalSent)
            {
                // The owner's tabs get SessionEnded below, where a failed send is retried; a subscriber
                // copy here would drop a connection that fails before it gets that retry.
                await NotifySessionAdminsAsync(session, EventSessionTerminated, new { sessionId = session.Id, reason = termination.Reason });
                termination.GlobalSent = true;
            }
            if (termination.ImageChange is null && !termination.OwnerSent)
            {
                string[] subscribers;
                lock (session.PrefillLock) subscribers = session.SubscribedConnections.ToArray();
                foreach (var connection in subscribers)
                {
                    if (termination.SentConnections.Contains(connection))
                        continue;
                    await SendToClientAsync(connection, EventSessionEnded,
                        new { sessionId = session.Id, reason = termination.Reason, reasonKey = termination.ReasonKey });
                    termination.SentConnections.Add(connection);
                }
                termination.OwnerSent = true;
            }
            if (!termination.ActivityRetired)
            {
                await ReportSessionActivityAsync(session, present: false);
                termination.ActivityRetired = true;
            }
            if (!termination.Disposed)
            {
                session.Client.Dispose();
                session.CancellationTokenSource.Dispose();
                DeleteSessionDirectory(session);
                termination.Disposed = true;
            }
            lock (_terminationSync)
            {
                termination.Complete = true;
                _terminations.Remove(session.Id);
            }
            if (session.IsTemporary && PrefillSessionService.IsTerminatableByAdmin(session))
                GuestGate.Release(session.UserId, session.Id);
            if (!IsAnyDaemonAuthenticated())
                FireAndForgetAsync(OnAllSessionsLoggedOutAsync, nameof(OnAllSessionsLoggedOutAsync));
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            lock (session.PrefillLock)
            {
                session.Status = DaemonSessionStatus.Failed;
                session.IsStopping = false;
                session.ErrorMessage = "errors.prefill.cleanupIncomplete";
            }
            if (session.IsTemporary && PrefillSessionService.IsTerminatableByAdmin(session))
                GuestGate.Retain(session.UserId, session.Id);
            _logger.LogWarning(ex, "Session cleanup remains incomplete for {SessionId}", session.Id);
            completion.TrySetException(termination.Removed ? ex : ContainerRemovalFailure());
            // After the Stop caller has its failure, so the admin Prefill Sessions page shows the error state
            // without a reload; the answer never waits behind this send. Admins only: the session's own pages
            // already get the Stop's answer, and a retried Stop resends their end only to unfinished connections.
            SessionAudience audience = await GetAudienceAsync(session);
            await session.SessionUpdateSend.WaitAsync();
            try
            {
                DaemonSessionDto update;
                lock (session.PrefillLock)
                {
                    update = DaemonSessionDto.FromSession(session);
                }
                await NotifySessionAdminsAsync(audience, session.IsPersistent, EventSessionUpdated, update);
            }
            finally
            {
                session.SessionUpdateSend.Release();
            }
            // The runs whose end saved ended in the finally above while the session stays listed for a retried Stop, so its
            // downloading mark clears; the report also recomputes the platform's container dot.
            if (termination.ActivityRetired)
                await ReportPlatformActivityAsync();
            else
                await ReportSessionActivityAsync(session, present: true);
        }
    }

    private Task RemoveContainerAsync(SessionTermination termination)
    {
        TaskCompletionSource completion;
        lock (_terminationSync)
        {
            if (termination.Removal != null)
                return termination.Removal;
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            termination.Removal = completion.Task;
        }
        _ = RemoveAsync();
        return completion.Task;

        async Task RemoveAsync()
        {
            try
            {
                if (!string.IsNullOrEmpty(termination.Session.ContainerId))
                    await KillAndRemoveContainerAsync(termination.Session.ContainerId, !termination.Session.IsPersistent);
                completion.TrySetResult();
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        }
    }

    // Above the daemons' 6-second shutdown limit (StopTimeout / StopLimit) so a renewal can finish writing,
    // and below the Docker gateway's 10-second short-call limit so the stop returns before timing out.
    private const int KeptLoginStopSeconds = 7;

    private async Task StopContainerKeepingLoginAsync(string containerId, bool onlyWithFullPersistence = false)
    {
        if (!Platform.RequiresLogin() || _daemonStopBudget.CanBeCanceled)
        {
            return;
        }
        if (onlyWithFullPersistence)
        {
            ScheduledPrefillConfigDto? config = _stateService.GetScheduledPrefillConfig();
            if (config == null || config.GetEffectivePersistenceMode(Platform) != PersistenceMode.FullPersistence)
            {
                return;
            }
        }
        try
        {
            await _containerGateway.StopContainerAsync(
                containerId,
                new ContainerStopParameters { WaitBeforeKillSeconds = KeptLoginStopSeconds },
                CancellationToken.None);
        }
        catch (DockerContainerNotFoundException)
        {
            _logger.LogDebug("Container {ContainerId} was already gone before its stop", ShortContainerId(containerId));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Container stop failed for {ContainerId}; forcing removal", ShortContainerId(containerId));
        }
    }

    private async Task StopContainerAsync(SessionTermination termination, bool force)
    {
        DaemonSession session = termination.Session;
        if (session.IsPersistent && termination.ImageChange is null && !termination.KeepLogin)
            await TryBestEffortLogoutAsync(session, "session stop/teardown");
        if (string.IsNullOrEmpty(session.ContainerId))
            return;
        bool keepsLogin = session.IsPersistent
            && (termination.ImageChange is { Canceled: false }
                || (termination.ImageChange is null && termination.KeepLogin
                    && await ShouldPreserveVolumeLoginAsync(session, involuntaryRecreate: true)));
        bool removalStarted;
        lock (_terminationSync) removalStarted = termination.Removal != null;
        if (keepsLogin)
        {
            if (!removalStarted)
            {
                await StopContainerKeepingLoginAsync(session.ContainerId);
            }
        }
        else if (!force && !removalStarted)
        {
            try
            {
                using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(_daemonStopBudget);
                shutdownCts.CancelAfter(TimeSpan.FromSeconds(2));
                await session.Client.ShutdownAsync(shutdownCts.Token);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Graceful shutdown failed for {SessionId}; forcing removal", session.Id);
            }
            lock (_terminationSync) removalStarted = termination.Removal != null;
            if (!removalStarted)
            {
                try
                {
                    await _containerGateway.StopContainerAsync(session.ContainerId,
                        new ContainerStopParameters { WaitBeforeKillSeconds = 1 }, CancellationToken.None);
                }
                catch (DockerContainerNotFoundException)
                {
                    _logger.LogDebug("Container for {SessionId} was already gone before its stop", session.Id);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Container stop failed for {SessionId}; forcing removal", session.Id);
                }
            }
        }
        await RemoveContainerAsync(termination);
    }

    private async Task KillAndRemoveContainerAsync(string containerId, bool removeVolumes)
    {
        await ConnectDockerAsync(CancellationToken.None);
        if (!_containerGateway.IsAvailable)
            throw new InvalidOperationException("Docker is unavailable; container absence cannot be confirmed.");
        try
        {
            await _containerGateway.KillContainerAsync(containerId, new ContainerKillParameters(), CancellationToken.None);
        }
        catch (DockerContainerNotFoundException)
        {
            // Removal below confirms absence and handles an already-removed container.
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // Docker answers 409 when the container is not running: it exited before the kill.
            _logger.LogDebug("Container {ContainerId} was already stopped before the kill; removing it", containerId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Container kill failed for {ContainerId}; forcing removal", containerId);
        }
        var outcome = await RemoveContainerForceAsync(containerId, CancellationToken.None, removeVolumes);
        if (outcome == ContainerRemovalOutcome.RemovalInProgress)
            throw new InvalidOperationException("Container removal is still in progress.");
    }

    /// <summary>
    /// Gets a session by ID
    /// </summary>
    public DaemonSession? GetSession(string sessionId)
    {
        _sessions.TryGetValue(sessionId, out var session);
        return session;
    }

    /// <summary>
    /// Gets a persistent session whose teardown failed, or the old session of a pending image update whose
    /// Stop failed, so a second Stop can run the teardown again
    /// </summary>
    public DaemonSession? GetFailedTeardownSession(string sessionId)
    {
        lock (_terminationSync)
        {
            if (_terminations.TryGetValue(sessionId, out var termination) && IsFailedPersistentTeardown(termination))
                return termination.Session;
        }
        return GetPendingImageChange() is { } pending
            && string.Equals(pending.Session.Id, sessionId, StringComparison.Ordinal)
            ? pending.Session
            : null;
    }

    private static bool IsFailedPersistentTeardown(SessionTermination termination)
        => termination.Session.IsPersistent && termination.Work is { IsFaulted: true };

    /// <summary>
    /// Gets the persistent session whose teardown with no image update and no kept login failed (a person's
    /// Stop, Clear's hard removal, an expiry or a ban); Clear stored logins finishes that teardown.
    /// </summary>
    public DaemonSession? GetFailedStopSession()
    {
        lock (_terminationSync)
        {
            return _terminations.Values.FirstOrDefault((SessionTermination termination) =>
                IsFailedPersistentTeardown(termination)
                && termination.ImageChange is null
                && !termination.KeepLogin)?.Session;
        }
    }

    /// <summary>
    /// Gets all active sessions
    /// </summary>
    public IEnumerable<DaemonSession> GetAllSessions(bool includeTerminating = false)
    {
        lock (_terminationSync)
        {
            return includeTerminating
                ? _sessions.Values.Concat(_terminations.Values.Where(t => !t.Complete && !t.Session.IsPersistent).Select(t => t.Session)).ToList()
                : _sessions.Values.ToList();
        }
    }

    /// <summary>
    /// Returns the single running persistent (admin, named-volume) session for this daemon, or
    /// <c>null</c> when none is up. Centralizes the "running persistent session" lookup so the
    /// scheduled-prefill reuse path and <c>PersistentPrefillController</c> resolve it identically.
    /// </summary>
    public DaemonSession? GetActivePersistentSession()
    {
        return _sessions.Values.FirstOrDefault(s => s.IsPersistent && s.Status == DaemonSessionStatus.Active);
    }

    /// <summary>
    /// Resolves the concrete daemon singleton for a given platform. The single canonical copy of a
    /// switch that was previously duplicated verbatim in <c>PersistentPrefillController</c> and
    /// <c>ScheduledPrefillService</c> — both now call this instead. <c>default</c> is unreachable for
    /// any defined <see cref="PrefillPlatform"/> value; it stays defensive (returns null rather than
    /// throwing) to match the exact behavior of both prior copies.
    /// </summary>
    public static PrefillDaemonServiceBase? ResolveDaemon(IServiceProvider provider, PrefillPlatform platform)
    {
        switch (platform)
        {
            case PrefillPlatform.Steam:
                return provider.GetService<SteamDaemonService>();
            case PrefillPlatform.Epic:
                return provider.GetService<EpicPrefillDaemonService>();
            case PrefillPlatform.Xbox:
                return provider.GetService<XboxPrefillDaemonService>();
            case PrefillPlatform.BattleNet:
                return provider.GetService<BattleNetDaemonService>();
            case PrefillPlatform.Riot:
                return provider.GetService<RiotDaemonService>();
            default:
                return null;
        }
    }

    /// <summary>
    /// Resolves all platform daemon singletons. The single canonical copy of a generator previously
    /// duplicated verbatim in <c>PersistentPrefillController</c>. Enumerates <see cref="PrefillPlatform"/>
    /// itself rather than a hand-duplicated platform list, so a future platform added to the enum is
    /// picked up here automatically - only <see cref="ResolveDaemon"/>'s switch needs a matching case,
    /// since that is an unavoidable mapping to a concrete type.
    /// </summary>
    public static IEnumerable<PrefillDaemonServiceBase> ResolveAllDaemons(IServiceProvider provider)
    {
        foreach (var platform in Enum.GetValues<PrefillPlatform>())
        {
            var daemon = ResolveDaemon(provider, platform);
            if (daemon != null)
            {
                yield return daemon;
            }
        }
    }

    // Stops every non-persistent prefill session the owner started. An account holder's or admin's session
    // owns non-temporary ones and has no guest gate entry, so for that owner only the stops run.
    internal static async Task<GuestPrefillStopResult> TerminateGuestSessionsAsync(
        IEnumerable<PrefillDaemonServiceBase> daemons, Guid userId, string reason, string reasonKey, string? terminatedBy = null)
    {
        var services = daemons.ToArray();
        var targets = services.SelectMany(daemon => daemon.GetAllSessions(includeTerminating: true)
            .Where(session => session.UserId == userId && PrefillSessionService.IsTerminatableByAdmin(session))
            .Select(session => (Daemon: daemon, Session: session))).ToArray();
        var stops = targets.Select(target => target.Daemon.TerminateSessionAsync(target.Session.Id, reason, force: true, terminatedBy, reasonKey: reasonKey)).ToArray();
        var starts = GuestGate.GetStarts(userId);
        await Task.WhenAll(starts.Select(start => start.Completion.Task));
        var cleanup = starts.Where(start => !start.Removed && start.SessionId != null)
            .Select(start => start.Daemon.CleanGuestStartAsync(start)).ToArray();
        try { await Task.WhenAll(stops.Concat(cleanup)); }
        catch (Exception ex)
        {
            services.FirstOrDefault()?._logger.LogWarning(ex,
                "Prefill cleanup for session {UserId} is incomplete; unfinished stages remain available for retry", userId);
        }
        var finalStops = services.SelectMany(daemon => daemon.GetAllSessions(includeTerminating: true)
            .Where(session => session.UserId == userId && PrefillSessionService.IsTerminatableByAdmin(session))
            .Where(session => !targets.Any(target => ReferenceEquals(target.Session, session)))
            .Select(session => daemon.TerminateSessionAsync(session.Id, reason, force: true, terminatedBy, reasonKey: reasonKey))).ToArray();
        try { await Task.WhenAll(finalStops); }
        catch (Exception ex)
        {
            services.FirstOrDefault()?._logger.LogWarning(ex,
                "Late prefill cleanup for session {UserId} is incomplete; unfinished stages remain available for retry", userId);
        }
        var failed = services.Sum(daemon => daemon.GetAllSessions(includeTerminating: true)
            .Count(session => session.UserId == userId && PrefillSessionService.IsTerminatableByAdmin(session)));
        var pending = GuestGate.GetStarts(userId).Count(start => !start.Active && !start.Removed);
        GuestGate.FinishStop(userId, failed != 0 || pending != 0);
        return new GuestPrefillStopResult(failed, pending);
    }

    private async Task CleanGuestStartAsync(GuestPrefillStart start)
    {
        await start.Cleanup.WaitAsync();
        try
        {
            if (start.Removed)
                return;
            if (!start.ContainerRemoved && start.Registered)
            {
                await TerminateSessionAsync(start.SessionId!, "Guest session creation stopped", force: true);
            }
            else if (!start.ContainerRemoved && start.CreateDispatched)
            {
                if (start.ContainerId == null)
                {
                    var containers = await _containerGateway.ListContainersAsync(new ContainersListParameters
                    {
                        All = true,
                        Filters = new Dictionary<string, IDictionary<string, bool>>
                        {
                            ["name"] = new Dictionary<string, bool> { [start.ContainerName!] = true }
                        }
                    }, CancellationToken.None);
                    var match = containers.SingleOrDefault(container => container.Names != null
                        && container.Names.Any(name => name.TrimStart('/') == start.ContainerName));
                    if (match == null && CacheStatusClock.GetUtcNow().UtcDateTime < start.CreateUnknownUntilUtc)
                        throw new InvalidOperationException("Container creation has an unresolved outcome.");
                    start.ContainerId = match?.ID;
                }
                if (start.ContainerId != null)
                    await KillAndRemoveContainerAsync(start.ContainerId, removeVolumes: true);
            }
            start.ContainerRemoved = true;
            if (!start.Registered && start.Session != null)
                await DisposeClientWithDrainAsync(start.Session);
            if (start.Directory != null)
            {
                try { Directory.Delete(start.Directory, recursive: true); }
                catch (DirectoryNotFoundException) { }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not delete stopped session directory {SessionId}", start.SessionId);
                }
            }
            start.Removed = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Guest creation cleanup remains incomplete for {SessionId}", start.SessionId);
            throw;
        }
        finally { start.Cleanup.Release(); }
    }

    /// <summary>
    /// Gets sessions for a specific user
    /// </summary>
    public IEnumerable<DaemonSession> GetUserSessions(Guid userId)
    {
        return _sessions.Values.Where(s => s.UserId == userId).ToList();
    }

    /// <summary>
    /// Checks if any prefill daemon session is currently authenticated.
    /// Used by depot mapping service to detect when prefill is using the shared credentials.
    /// </summary>
    public bool IsAnyDaemonAuthenticated()
    {
        return _sessions.Values.Any(s =>
            s.Status == DaemonSessionStatus.Active &&
            s.AuthState == DaemonAuthState.Authenticated);
    }

    /// <summary>
    /// Terminates all active prefill sessions.
    /// Called when a new API key or a reset signs everyone out of Steam.
    /// </summary>
    /// <param name="reason">Reason for termination (for logging)</param>
    /// <param name="includePersistent">
    /// When false (the default), persistent (system-owned) sessions are skipped: they are stopped only
    /// via the dedicated <c>PersistentPrefillController.StopAsync</c> path, so
    /// <c>SteamKit2Service.ClearAllSteamAuthAsync</c> never tears down the reused
    /// persistent container. Passing true bypasses that guard AND the per-service persistent start lock
    /// (<c>_persistentStartLock</c>), so only pass true from a caller that cannot race a persistent start
    /// (e.g. full service shutdown); otherwise stop persistent sessions via
    /// <c>PersistentPrefillController.StopAsync</c> / <c>StopPersistentSessionAsync</c> instead.
    /// </param>
    public async Task TerminateAllSessionsAsync(
        string reason = "Authentication logged out",
        bool includePersistent = false)
    {
        var sessions = _sessions.Values
            .Where(s => includePersistent || PrefillSessionService.IsTerminatableByAdmin(s))
            .ToList();
        var terminatedCount = 0;

        foreach (var session in sessions)
        {
            try
            {
                await TerminateSessionAsync(session.Id, reason, force: true, terminatedBy: "system");
                terminatedCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to terminate session {SessionId} during auth logout", session.Id);
            }
        }

        if (terminatedCount > 0)
        {
            _logger.LogInformation("Terminated {Count} prefill sessions due to: {Reason}",
                terminatedCount, reason);
        }
    }
}
