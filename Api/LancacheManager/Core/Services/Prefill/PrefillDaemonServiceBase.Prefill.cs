// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Models;
using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Core.Services;

public abstract partial class PrefillDaemonServiceBase
{
    /// <summary>
    /// Cancels a running prefill operation.
    /// Sends cancel-prefill command to the daemon to abort the download.
    /// </summary>
    public async Task CancelPrefillAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        var active = session.Runs.Values.Where(run => run.IsActive).ToArray();
        if (active.Length > 1) throw new DaemonCommandException("ambiguous-operation");
        if (active.Length == 1)
            await CancelPrefillRunAsync(sessionId, active[0].PrefillRunId, false, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Gets owned games for a logged-in session
    /// </summary>
    public async Task<List<OwnedGame>> GetOwnedGamesAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        }

        List<OwnedGame> games;
        try
        {
            games = await session.Client.GetOwnedGamesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            throw DaemonConnectionLost(ex, sessionId);
        }

        // Epic's raw artwork entries only exist so the banner can be picked on this side; nothing in the
        // browser reads them, and a few hundred titles of them is hundreds of KB the page parses and
        // throws away. Dropping them here rather than on the model keeps the socket read working.
        foreach (var game in games)
        {
            game.KeyImages = null;
        }

        return games;
    }

    /// <summary>
    /// Checks cache status by comparing cached depots against manifests.
    /// </summary>
    public virtual Task<CacheStatusResult> GetCacheStatusAsync(
        string sessionId,
        List<string> appIds,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
        => GetSteamCacheStatusAsync(sessionId, appIds, expiresAtUtc, null, cancellationToken);

    public Task<CacheStatusResult> GetCacheStatusAsync(
        string sessionId,
        List<string> appIds,
        DateTimeOffset expiresAtUtc,
        List<string>? operatingSystems,
        CancellationToken cancellationToken = default)
        => Platform == PrefillPlatform.Steam && operatingSystems is { Count: > 0 }
            ? GetSteamCacheStatusAsync(sessionId, appIds, expiresAtUtc, operatingSystems, cancellationToken)
            : GetCacheStatusAsync(sessionId, appIds, expiresAtUtc, cancellationToken);

    private async Task<CacheStatusResult> GetSteamCacheStatusAsync(
        string sessionId,
        List<string> appIds,
        DateTimeOffset expiresAtUtc,
        List<string>? operatingSystems,
        CancellationToken cancellationToken)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        }

        var requested = appIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var numeric = requested
            .Select(appId => (AppId: appId, Parsed: uint.TryParse(appId, out var value), Value: value))
            .ToList();
        var numericAppIds = numeric.Where(app => app.Parsed).Select(app => app.Value).Distinct().ToArray();
        var completed = numeric.Where(app => !app.Parsed)
            .ToDictionary(app => app.AppId, app => AppCacheStatus.Unknown(app.AppId, CacheReason.InvalidAppId),
                StringComparer.OrdinalIgnoreCase);
        if (numericAppIds.Length == 0)
            return new CacheStatusResult { Version = 2, Apps = requested.Select(appId => completed[appId]).ToList() };

        if (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
            return CacheStatusResult.Unknown(requested, CacheReason.DeadlineReached);

        PrefillCacheSnapshot snapshot;
        var snapshotRemaining = expiresAtUtc - CacheStatusClock.GetUtcNow();
        if (snapshotRemaining <= TimeSpan.Zero)
            return CacheStatusResult.Unknown(requested, CacheReason.DeadlineReached);
        using (var snapshotDeadline = new CancellationTokenSource(snapshotRemaining, CacheStatusClock))
        using (var snapshotToken = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            snapshotDeadline.Token))
        {
            try
            {
                snapshot = await _cacheService.GetCacheSnapshotAsync(numericAppIds, snapshotToken.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (snapshotDeadline.IsCancellationRequested)
            {
                return CacheStatusResult.Unknown(requested, CacheReason.DeadlineReached);
            }
        }

        if (session.Client is not DaemonClientBase client)
        {
            foreach (var app in numeric.Where(app => app.Parsed))
                completed[app.AppId] = AppCacheStatus.Unknown(app.AppId, CacheReason.UnsupportedDaemon);
            return new CacheStatusResult { Version = 2, Apps = requested.Select(appId => completed[appId]).ToList() };
        }
        client.CacheStatusClock = CacheStatusClock;
        var cacheGeneration = TakesPrefillMode(session) ? _stateService.GetCacheGeneration() : null;
        string? message = null;
        CacheReason? stopReason = null;
        foreach (var batch in numericAppIds.Chunk(16))
        {
            if (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
            {
                stopReason = CacheReason.DeadlineReached;
                break;
            }

            CacheStatusResult status;
            try
            {
                var scope = snapshot.Scope.Where(item => batch.Contains(item.AppId)).ToList();
                status = await client.CheckCacheStatusAsync(
                    batch,
                    snapshot.Depots,
                    scope,
                    expiresAtUtc,
                    operatingSystems,
                    cacheGeneration: cacheGeneration,
                    cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
            {
                status = CacheStatusResult.Unknown(batch.Select(value => value.ToString()), CacheReason.DeadlineReached);
            }
            catch (DaemonCommandException ex) when (!ex.RequiresLogin)
            {
                status = CacheStatusResult.Unknown(batch.Select(value => value.ToString()),
                    session.Client is DaemonClientBase { IsConnected: false }
                        ? CacheReason.Disconnected
                        : CacheReason.StatusUnavailable);
            }

            message ??= status.Message;
            var normalized = status.Normalize(batch.Select(value => value.ToString()));
            foreach (var value in batch)
            {
                var row = normalized.Apps.SingleOrDefault(app => uint.TryParse(app.AppId, out var parsed) && parsed == value)
                    ?? AppCacheStatus.Unknown(value.ToString(), CacheReason.InvalidResult);
                foreach (var appId in numeric.Where(app => app.Parsed && app.Value == value).Select(app => app.AppId))
                    completed[appId] = row.Copy(appId);
            }
            stopReason = status.StopReason ?? GetStopReason(normalized.Apps);
            if (stopReason.HasValue)
                break;
        }

        stopReason ??= CacheStatusClock.GetUtcNow() >= expiresAtUtc ? CacheReason.DeadlineReached : null;
        return new CacheStatusResult
        {
            Version = 2,
            Apps = requested.Select(appId => completed.TryGetValue(appId, out var row)
                ? row
                : AppCacheStatus.Unknown(appId, stopReason ?? CacheReason.InvalidResult)).ToList(),
            Message = message
        };
    }

    /// <summary>
    /// Shared cache-status path for daemons whose app identifiers are strings rather than Steam
    /// depot/manifest ids. Epic, Xbox, Battle.net, and Riot speak the same daemon command contract.
    /// </summary>
    protected async Task<CacheStatusResult> GetStringAppCacheStatusAsync(
        string sessionId,
        List<string> appIds,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        }

        var requested = appIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var requestedSet = requested.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
            return CacheStatusResult.Unknown(requested, CacheReason.DeadlineReached);
        Dictionary<string, CachedAppInfo> cachedApps;
        var readRemaining = expiresAtUtc - CacheStatusClock.GetUtcNow();
        if (readRemaining <= TimeSpan.Zero)
            return CacheStatusResult.Unknown(requested, CacheReason.DeadlineReached);
        using (var readDeadline = new CancellationTokenSource(readRemaining, CacheStatusClock))
        using (var readToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, readDeadline.Token))
        {
            try
            {
                // A blank stored version proves nothing about the current one, as for a Start (ReadCachedVersionsAsync).
                cachedApps = (await _cacheService.GetCachedAppsAsync(Platform, readToken.Token))
                    .Where(app => requestedSet.Contains(app.AppId) && !string.IsNullOrWhiteSpace(app.CacheRevision))
                    .ToDictionary(app => app.AppId, StringComparer.OrdinalIgnoreCase);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (readDeadline.IsCancellationRequested)
            {
                return CacheStatusResult.Unknown(requested, CacheReason.DeadlineReached);
            }
        }

        var completed = new Dictionary<string, AppCacheStatus>(StringComparer.OrdinalIgnoreCase);
        if (session.Client is not DaemonClientBase client)
            return CacheStatusResult.Unknown(requested, CacheReason.UnsupportedDaemon);
        client.CacheStatusClock = CacheStatusClock;
        List<string>? languages = StoredLanguages();
        string? message = null;
        CacheReason? stopReason = null;
        foreach (var batch in requested.Chunk(16))
        {
            if (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
            {
                stopReason = CacheReason.DeadlineReached;
                break;
            }

            var batchApps = batch.Select(appId => new CachedAppInput
            {
                AppId = appId,
                Revision = cachedApps.TryGetValue(appId, out var cached) ? cached.CacheRevision : null
            }).ToList();
            CacheStatusResult status;
            try
            {
                status = await client.CheckCacheStatusAsync(batchApps, expiresAtUtc, languages, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
            {
                status = CacheStatusResult.Unknown(batchApps.Select(app => app.AppId), CacheReason.DeadlineReached);
            }
            catch (DaemonCommandException ex) when (!ex.RequiresLogin)
            {
                status = CacheStatusResult.Unknown(batchApps.Select(app => app.AppId),
                    session.Client is DaemonClientBase { IsConnected: false }
                        ? CacheReason.Disconnected
                        : CacheReason.StatusUnavailable);
            }

            message ??= status.Message;
            var normalized = status.Normalize(batch);
            foreach (var row in normalized.Apps)
                completed[row.AppId] = row;
            stopReason = status.StopReason ?? GetStopReason(normalized.Apps);
            if (stopReason.HasValue)
                break;
        }

        stopReason ??= CacheStatusClock.GetUtcNow() >= expiresAtUtc ? CacheReason.DeadlineReached : null;
        return new CacheStatusResult
        {
            Version = 2,
            Apps = requested.Select(appId => completed.TryGetValue(appId, out var row)
                ? row
                : AppCacheStatus.Unknown(appId, stopReason ?? CacheReason.InvalidResult)).ToList(),
            Message = message
        };
    }

    private static CacheReason? GetStopReason(IEnumerable<AppCacheStatus> apps)
    {
        foreach (var reason in apps.Select(app => app.Reason))
        {
            if (reason is CacheReason.DeadlineReached
                or CacheReason.Disconnected
                or CacheReason.ConnectionChanged
                or CacheReason.StatusUnavailable
                or CacheReason.InvalidResult
                or CacheReason.AuthenticationRequired)
            {
                return reason;
            }
        }
        return null;
    }

    /// <summary>
    /// Sets selected apps for prefill
    /// </summary>
    public async Task SetSelectedAppsAsync(string sessionId, List<string> appIds, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        }

        _logger.LogInformation("SetSelectedAppsAsync: Sending {Count} app IDs to daemon for session {SessionId}", appIds.Count, sessionId);

        try
        {
            await session.Client.SetSelectedAppsAsync(appIds, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            throw DaemonConnectionLost(ex, sessionId);
        }

        _logger.LogInformation("SetSelectedAppsAsync: Daemon acknowledged for session {SessionId}", sessionId);
    }

    /// <summary>
    /// Starts a prefill operation
    /// </summary>
    public async Task<PrefillResult> PrefillAsync(
        string sessionId,
        bool all = false,
        bool recent = false,
        bool recentlyPurchased = false,
        int? top = null,
        bool force = false,
        List<string>? operatingSystems = null,
        int? maxConcurrency = null,
        Guid? scheduleId = null, List<string>? appIds = null, Guid? operationId = null,
        string? scheduleName = null, string? notificationMode = null, Guid? parentOperationId = null,
        int? autoConcurrencyCap = null, string? mode = null,
        CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        if (session.Capabilities is null)
        {
            // This read also applies the sign-in state it carries, which a session whose adoption read failed still lacks.
            if (await GetSessionStatusAsync(sessionId, cancellationToken) is null)
                throw new DaemonCommandException();
            if (session.Capabilities is null)
            {
                // Another pass holds the lease and applies its own read; this Start waits for it.
                await session.RecoveryWork.WaitAsync(cancellationToken);
                session.RecoveryWork.Release();
            }
            lock (session.PrefillLock)
            {
                if (IsSessionLive(session) && session.LoggingOut)
                    throw LogoutInProgressRefusal();
                // An image replace closes admission while it holds the lease; StartRunAsync answers the same.
                if (session.AdmissionClosed || session.Recovering)
                    throw new DaemonCommandException("outcome-unknown");
            }
            // A Prefill Sessions reset holds the lease without a read, and a failed pass stores nothing.
            if (session.Capabilities is null)
                throw new DaemonCommandException();
        }
        if (session.Capabilities.SupportsConcurrentPrefill)
        {
            // The Riot daemon skips nothing on a forced run either way, and it needs the stored versions to keep the
            // languages the cache already holds.
            List<CachedAppInput> cachedApps = force && Platform != PrefillPlatform.Riot
                ? [] : await ReadCachedVersionsAsync(cancellationToken);
            var selection = all ? "all" : recent ? "recent" : recentlyPurchased ? "recently_purchased"
                : top.HasValue ? "top" : "selected";
            if ((all ? 1 : 0) + (recent ? 1 : 0) + (recentlyPurchased ? 1 : 0) + (top.HasValue ? 1 : 0) > 1
                || (selection == "selected" && appIds is not { Count: > 0 })
                || (selection != "selected" && appIds is not null)
                || appIds?.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 100) == true)
                throw new LancacheManager.Middleware.ValidationException("Choose a non-empty explicit selection or one preset.");
            ScheduledPrefillConfigFactory.RefuseTopCountAboveLimit(Platform, top);
            // A browser Start names the mode its control shows while that pick's save is still out.
            mode ??= _stateService.GetDefaultPrefillMode();
            var takesMode = TakesPrefillMode(session);
            // An older Steam image runs Full whatever it is sent, so an Incremental setting is refused rather than
            // quietly downloading everything.
            if (Platform == PrefillPlatform.Steam && mode == "incremental" && !takesMode)
                throw new LancacheManager.Middleware.ConflictException(
                    "This Steam prefill image cannot run an Incremental prefill. Update the image, or choose Full.")
                { StageKey = "errors.prefill.modeNeedsNewerDaemon" };
            // A guest's picked value is already capped by the controller, so the cap matters only to Auto.
            var ceiling = Math.Min(autoConcurrencyCap ?? DaemonStatus.RequestCeiling, session.Capabilities.MaxConcurrentRequests);
            var options = new DaemonRunOptions
            {
                // The generation is read with the send, under the cache generation lock (StartRunAsync).
                Mode = takesMode ? mode : null,
                AppIds = appIds?.Distinct(StringComparer.Ordinal).ToArray(),
                Selection = selection,
                Force = force,
                TopCount = top,
                OperatingSystems = ScheduledPrefillConfigFactory.SupportsOperatingSystemSelection(Platform)
                    ? operatingSystems?.ToArray() ?? [] : [],
                CachedApps = cachedApps,
                // Auto is counted when the run is added (StartRunAsync), so a Start that overlaps another counts it.
                MaxConcurrency = maxConcurrency is int picked ? Math.Clamp(picked, 1, ceiling) : 0,
                PieceBytes = Platform == PrefillPlatform.Riot ? RiotPieceBytes() : null,
                Languages = StoredLanguages()
            };
            return await StartRunAsync(session, options, operationId ?? Guid.NewGuid(), scheduleId,
                scheduleName, notificationMode, parentOperationId,
                autoCap: maxConcurrency is null ? ceiling : null,
                cancellationToken: cancellationToken);
        }
        throw new DaemonCommandException("daemon-outdated");
    }

    // The cache logs a request when it ends, so the Riot daemon asks for each bundle in pieces of the cache's slice
    // size and the Downloads page follows the run. Only a standard LANCache slices Riot files: a bare-metal cache
    // fetches the whole bundle for every piece and lets a waiting piece fetch it again after five seconds, so any
    // other layout, or a log mount that does not answer, gets whole bundles. Auto leaves the size to the cache,
    // whose default slice is 1 MiB; a piece smaller than the slice only waits for it.
    private long? RiotPieceBytes()
    {
        if (_services?.GetService<DatasourceCapabilityService>() is not { } capabilityService)
            return null;
        try
        {
            return capabilityService.GetAllCapabilities()
                .All(datasource => datasource.CacheKeyScheme == CacheKeyScheme.SupportedMonolithic)
                ? _stateService.GetCacheSliceSizeBytes() ?? 1024 * 1024
                : null;
        }
        catch (LancacheManager.Middleware.ServiceUnavailableException)
        {
            return null;
        }
    }

    // Only the Riot daemon takes languages, so every other service sends none.
    private List<string>? StoredLanguages()
        => Platform == PrefillPlatform.Riot ? _stateService.GetDefaultPrefillLanguages() : null;

    // A blank stored version proves nothing about the current one, so the daemon must download that game.
    private async Task<List<CachedAppInput>> ReadCachedVersionsAsync(CancellationToken cancellationToken)
        => (await _cacheService.GetCachedAppsAsync(Platform, cancellationToken))
            .Where(app => !string.IsNullOrWhiteSpace(app.CacheRevision))
            .Select(app => new CachedAppInput { AppId = app.AppId, Revision = app.CacheRevision })
            .ToList();

    /// <summary>
    /// Parks a removal of this platform's games while a prefill run of the platform runs. The removal deletes the
    /// prefill cached records of what it removes, and a run still going would record a game afterwards whose earlier
    /// files the removal deleted. The queue parks the request on <paramref name="scope"/>; a run's end raises the
    /// tracker's BlockerCleared event, which starts it. A cache clear calls it on every daemon.
    /// </summary>
    public void BlockWhileRunning(ConflictScope scope)
    {
        if (HasActiveRun())
            throw new OperationBlockedException(scope, new OperationConflictResponse
            {
                StageKey = "errors.conflict.overlappingEntity"
            });
    }

    // A session being stopped, persistent or not, keeps its runs until its teardown loop has attempted to end them;
    // an unsaved run left for a retried Stop stays listed on GetAllSessions(includeTerminating: true) without
    // parking removals.
    public bool HasActiveRun()
    {
        List<DaemonSession> sessions;
        lock (_terminationSync)
        {
            sessions = _sessions.Values
                .Concat(_terminations.Values
                    .Where(t => !t.Complete && !t.RunsReleased)
                    .Select(t => t.Session))
                .ToList();
        }

        return sessions.Any(session => session.Runs.Values.Any(run => run.IsActive));
    }

    // A Steam image that lists the mode reads the download mode and the cache generation; an older one, and every
    // other service, is sent neither.
    private bool TakesPrefillMode(DaemonSession session)
        => Platform == PrefillPlatform.Steam
           && session.Capabilities?.Features?.Contains("prefillMode", StringComparer.Ordinal) == true;

    // The fewest requests an Auto run is split down to, so a run beside many others still downloads.
    private const int RunFloor = 4;

    // The tuner of the first daemon AllDaemons returns is the one for the whole process, so all five services tune one
    // total; a daemon built without the others (a test) tunes its own.
    internal AutoRequestTuner AutoTuner { get; } = new();

    // Owner is the first daemon walked: its tuner and clock serve the whole process.
    private sealed record AutoRequestCount(PrefillDaemonServiceBase Owner, int AutoRuns, int TunedRuns, int Lowest,
        int Highest, IReadOnlyList<AutoRunReading> Runs);

    // Every active run is read, a run on a picked value included: the runs share one link, so Auto requests that only
    // take speed from a picked run add nothing to the measured total, and Auto gives way to it. Only Auto runs divide
    // the total and set its bounds, so a picked run's requests never pass into Auto when it ends. A run whose count does
    // not follow the total (a picked value, a daemon that cannot take a change, a guest run held by its own cap) is read
    // but not tuned. A run whose session's status is not read yet may still take changes, so it is tuned. A run whose
    // daemon is not answering gives no reading: its bytes are unknown, not zero, and its frozen count would keep every
    // window from being judged until the daemon comes back; it still holds its share of the total and still counts as
    // tuned. The daemons are walked one at a time, not listed first, so a Start that reserves while this walk runs is
    // still reserved when the caller reads the Starts in progress.
    private static AutoRequestCount CountAutoRequests(IEnumerable<PrefillDaemonServiceBase> daemons)
    {
        PrefillDaemonServiceBase? owner = null;
        int autoRuns = 0, tunedRuns = 0, floors = 0, ceilings = 0;
        var runs = new List<AutoRunReading>();
        foreach (var daemon in daemons)
        {
            owner ??= daemon;
            foreach (var session in daemon.GetAllSessions())
            {
                foreach (var run in session.Runs.Values.Where(run => run.IsActive))
                {
                    var tuned = false;
                    if (run.AutoConcurrencyCap is int cap)
                    {
                        var ceiling = session.Capabilities is { } status ? Math.Min(cap, status.MaxConcurrentRequests) : cap;
                        autoRuns++;
                        floors += Math.Min(RunFloor, ceiling);
                        ceilings += ceiling;
                        // A daemon that cannot change its count keeps the run at its start value, and a guest run is held
                        // by its own cap, below what its daemon allows: neither follows the total. A status not read yet
                        // may still take changes, so that run is tuned.
                        tuned = session.Capabilities is not { SupportsConcurrencyChange: false }
                            && !(session.Capabilities is { } limits && cap < limits.MaxConcurrentRequests);
                        if (tuned) tunedRuns++;
                    }
                    if (run.Recovering) continue;
                    var snapshot = run.Snapshot;
                    runs.Add(new AutoRunReading(run.PrefillRunId, snapshot.BytesTransferred,
                        snapshot.CompletedApps + snapshot.CachedApps + snapshot.FailedApps + snapshot.CanceledApps
                            + snapshot.SkippedApps,
                        run.CancelRequested || run.TerminalCompletedFlag != 0 || snapshot.State is "canceling", tuned));
                }
            }
        }
        // AllDaemons always yields this daemon, so the walk never ends without an owner.
        return new AutoRequestCount(owner!, autoRuns, tunedRuns, floors, ceilings, runs);
    }

    // Starts that reserved a share are read after the run count, so a Start that reserved while this count was running
    // is counted; a run already added and not yet released counts twice for that moment, which only lowers a share.
    internal static int ResolveAutoConcurrency(IEnumerable<PrefillDaemonServiceBase> daemons)
    {
        var count = CountAutoRequests(daemons);
        // The next Auto prefill after none starts again from the starting total.
        if (count.AutoRuns == 0) count.Owner.AutoTuner.Reset();
        return Math.Max(RunFloor,
            count.Owner.AutoTuner.Total / Math.Max(1, count.AutoRuns + Volatile.Read(ref _startingRuns)));
    }

    // Starts between counting their share and adding their run, so two Starts at once never divide by one count.
    private static int _startingRuns;

    private IEnumerable<PrefillDaemonServiceBase> AllDaemons()
        => _services is null ? [this] : ResolveAllDaemons(_services);

    /// <summary>
    /// Records the client address the cache logged for each run's tagged request on the running run, so a Hide
    /// prefill rule reads it from the moment it is recorded.
    /// </summary>
    public static void ApplyMeasuredAddresses(IServiceProvider services, IReadOnlyDictionary<Guid, string> addressByRunId)
    {
        // Most log passes find no tagged request.
        if (addressByRunId.Count == 0) return;
        foreach (var session in ResolveAllDaemons(services).SelectMany(daemon => daemon.GetAllSessions(includeTerminating: true)))
        {
            foreach (var (runId, address) in addressByRunId)
            {
                if (session.Runs.TryGetValue(runId, out var run))
                    run.PrefillAddresses = [address];
            }
        }
    }

    private static readonly SemaphoreSlim _autoRebalanceGate = new(1, 1);

    // A run whose request count the pass sent, so its session's open pages get the new count once the pass is done.
    private sealed record ChangedRun(PrefillDaemonServiceBase Daemon, DaemonSession Session, Guid RunId);

    // One pass at a time for the whole process: a later pass always recounts, so the last one leaves every Auto run
    // on the current share. A daemon image without the command keeps its start value.
    private async Task RebalanceAutoRunsAsync()
    {
        ChangedRun?[] changed;
        await _autoRebalanceGate.WaitAsync();
        try
        {
            var daemons = AllDaemons().ToList();
            var share = ResolveAutoConcurrency(daemons);
            // Every run's change goes out at once, so a daemon that does not answer holds no other run's change.
            changed = await Task.WhenAll(daemons.SelectMany(daemon => daemon.GetAllSessions()
                .SelectMany(session => session.Runs.Values.Select(run => ChangeAsync(daemon, session, run, share)))));
        }
        finally { _autoRebalanceGate.Release(); }
        // One update carries every run of its session. It is sent after the gate, so a slow page never delays the
        // next pass.
        await Task.WhenAll(changed.OfType<ChangedRun>().DistinctBy(run => run.Session)
            .Where(run => run.Daemon.IsSessionLive(run.Session))
            .Select(run => run.Daemon.SendRunSessionUpdateAsync(run.Session, run.RunId)));

        async Task<ChangedRun?> ChangeAsync(PrefillDaemonServiceBase daemon, DaemonSession session, DaemonRun run, int share)
        {
            if (session.Recovering || session.Capabilities is not { SupportsConcurrencyChange: true } status) return null;
            if (run.AutoConcurrencyCap is not int cap || !run.IsActive) return null;
            var target = Math.Clamp(share, 1, Math.Min(cap, status.MaxConcurrentRequests));
            if (target == run.CurrentMaxConcurrency) return null;
            // A Start holds PrefillWork through its whole admission; waiting on it would hold every other
            // service's runs at their old share. Its own admission fires a pass when it ends.
            if (run.AdmissionPending || run.CancelRequested) return null;
            Task change;
            await run.PrefillWork.WaitAsync();
            try
            {
                if (session.Recovering || run.TerminalCompletedFlag != 0 || run.AdmissionPending || run.CancelRequested)
                    return null;
                change = session.Client.ChangeConcurrencyAsync(run.PrefillRunId, run.DaemonInstanceId, target);
            }
            // The reply is awaited after the work is released, so a Cancel or a Stop never waits for a daemon that does
            // not answer. A change that reaches the daemon after its cancel leaves the run's end alone: an ended run
            // answers operation-not-found into the catch below, and a stopping run only gets a request limit.
            finally
            {
                run.PrefillWork.Release();
                // A progress or end that arrived while this held the work asked for a read; the run's own service
                // reads it, or a finished run stays shown as running until the stall sweep.
                daemon.ReconcileIfRequested(session, run);
            }
            try
            {
                await change;
                run.CurrentMaxConcurrency = target;
            }
            // One run's failed send must not leave the later runs on their old share, whatever the send threw
            // (a torn-down stream throws ObjectDisposedException, a failed re-auth InvalidOperationException).
            // 0 means unknown, so the next pass sends again; the end of RecoverRunsAsync fires one after a
            // reconnect.
            catch (Exception ex)
            {
                run.CurrentMaxConcurrency = 0;
                _logger.LogWarning(ex, "Could not change prefill {RunId} to {Requests} requests", run.PrefillRunId, target);
            }
            return new ChangedRun(daemon, session, run.PrefillRunId);
        }
    }

    /// <summary>
    /// Empty means there are no safe skip hints, including when the best-effort lookup fails.
    /// Keep it distinct from an omitted snapshot so a daemon cannot reuse stale local history.
    /// </summary>
    private async Task<List<CachedDepotInput>?> GetCachedDepotsAsync(bool force, CancellationToken cancellationToken)
    {
        if (force) return null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cached = await _cacheService.GetAllCachedDepotsAsync();
            return cached.Select(depot => new CachedDepotInput
            { AppId = depot.AppId, DepotId = depot.DepotId, ManifestId = depot.ManifestId }).ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch cached depots, proceeding without cache details");
            return [];
        }
    }

    public IReadOnlyList<DaemonRunStatus> GetRuns(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        return session.Runs.Values.OrderBy(run => run.Snapshot.StartedAt).ThenBy(run => run.PrefillRunId)
            .Select(DaemonSessionDto.FromRun).ToArray();
    }

    public DaemonRun? GetRun(string sessionId, Guid runId)
        => _sessions.TryGetValue(sessionId, out var session) && session.Runs.TryGetValue(runId, out var run) ? run : null;

    /// <summary>Records a cancel on the run and sends it to the daemon.</summary>
    /// <returns>True when the daemon answered the cancel; false when none was sent or its answer was lost.</returns>
    public async Task<bool> CancelPrefillRunAsync(string sessionId, Guid runId, bool waitForReconcile,
        string? reason = null, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            // A session being torn down ends its runs as stopped after its container stop and removal,
            // whether or not the removal succeeds, so a cancel landing during that teardown has nothing
            // left to send.
            lock (_terminationSync)
            {
                if (_terminations.ContainsKey(sessionId))
                    return false;
            }
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        }
        if (!session.Runs.TryGetValue(runId, out var run))
            throw new DaemonCommandException("operation-not-found");
        lock (session.PrefillLock)
        {
            // Start holds the run's work until the daemon answers its admission (up to its 30 s command limit), so a
            // cancel landing then is sent by Start as soon as admission ends.
            if (run.AdmissionPending)
            {
                if (!run.CancelAfterAdmission)
                {
                    run.CancelAfterAdmission = true;
                    run.CancelReason = reason;
                }
                return false;
            }
        }
        var sent = false;
        var threw = false;
        // A cancel the person asked for is stored and sent even if their request stops waiting meanwhile (a reconcile
        // can hold the run's work), so none of these waits ends with the request.
        await run.PrefillWork.WaitAsync(CancellationToken.None);
        try
        {
            if (run.TerminalCompletedFlag != 0) return false;
            // The first cancel owns the reason: a sign-out or time limit landing during a user's cancel must not
            // turn that cancel into a failure.
            if (!run.CancelRequested)
            {
                await RecordRunCancellationAsync(run, reason);
                run.CancelReason = reason;
                run.CancelDeadlineUtc = CacheStatusClock.GetUtcNow().UtcDateTime + GetRunStallTimeout(run);
            }
            run.CancelRequested = true;
            if (session.Recovering) return false;
            try
            {
                await session.Client.CancelPrefillAsync(runId, run.DaemonInstanceId, CancellationToken.None);
                sent = true;
            }
            // An unanswered send (the client's reply timeout) leaves the daemon's state unknown, so the session
            // recovers and the next recovery pass sends the recorded cancel again.
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException
                or OperationCanceledException)
            {
                MarkSessionRecovering(session);
                MarkRunRecovering(session, run);
                _logger.LogWarning(ex, "Cancellation awaits reconnection for prefill {RunId}", runId);
            }
        }
        // A throw skips the reconcile below, so a request a daemon event left is read once the work is free.
        catch { threw = true; throw; }
        finally
        {
            run.PrefillWork.Release();
            if (threw) ReconcileIfRequested(session, run);
        }
        if (!session.Recovering)
        {
            if (waitForReconcile)
                await ReconcileRunAsync(session, run, cancellationToken);
            else
            {
                // A browser's Cancel answers once the daemon has the cancel; the reconcile runs on the session's
                // own token, read here so a teardown stops its daemon reads.
                CancellationToken sessionToken;
                try { sessionToken = session.CancellationTokenSource.Token; }
                catch (ObjectDisposedException)
                {
                    // The cancel is stored and sent, and a disposed source means the session's teardown owns the run.
                    return sent;
                }
                FireAndForgetAsync(() => ReconcileRunAsync(session, run, sessionToken), nameof(ReconcileRunAsync));
            }
        }
        return sent;
    }

    // A cancel whose record fails must still stop the run: the caller marks it in memory, which the overdue pass and
    // the recovery pass both read, and sends it. The next pass saves it again (RefreshRunsAsync), so a restart does
    // not continue the run. Every caller holds the run's PrefillWork.
    private async Task RecordRunCancellationAsync(DaemonRun run, string? reason)
    {
        try
        {
            await _sessionService.SetRunCancellationAsync(run.PrefillRunId, CancellationToken.None, reason);
            run.CancelUnsaved = false;
        }
        catch (Exception ex)
        {
            run.CancelUnsaved = true;
            _logger.LogWarning(ex, "Could not record the cancel of prefill {RunId}; canceling it anyway", run.PrefillRunId);
        }
    }

    // Only the Steam text names its service; the others tell the person to log in again
    private string SignInLostStageKey => Platform == PrefillPlatform.Steam
        ? "errors.steam.signInLost" : "errors.prefill.loginRequired";

    /// <summary>
    /// The platform whose prefill cached records a service or game removal deletes; null for a service no daemon
    /// prefills and for every other operation.
    /// </summary>
    internal static PrefillPlatform? RemovedPlatform(OperationType type, RemovalMetrics removal) =>
        (type == OperationType.ServiceRemoval ? removal.EntityKey
            : type == OperationType.GameRemoval ? removal.Service ?? removal.EntityKind
            : null)?.ToPrefillPlatform();

    /// <summary>
    /// True while a cache clear, or a removal of this platform's cache files, or the repair after one of them runs.
    /// A Start is refused until it ends, and a due schedule waits for it.
    /// </summary>
    // A service or game removal deletes the prefill cached records of what it removes when it ends, so a game a run
    // downloads meanwhile would read as not cached and download again, or keep a record for files the removal
    // deleted. The repair of a service or game removal deletes that removal's records again.
    internal bool CacheRemovalActive => _operationTracker is { } tracker
        && (tracker.GetActiveOperations(null).Any(DeletesCachedRecords)
            || tracker.GetRuns().Runs.Any(listed => listed.Repairing
                && tracker.GetOperation(listed.OperationId) is { } ended && DeletesCachedRecords(ended)));

    /// <summary>
    /// True while this platform's container is busy: an owed login clear has not finished yet, an image change
    /// is pending, or its session is signing in or out, reconnecting, closed to new runs, or out of run slots.
    /// A due schedule waits for it. False with no container and no owed login clear, so a run still ends by
    /// saying so.
    /// </summary>
    // The reasons that pass by themselves among those StartRunAsync refuses for.
    internal bool CannotTakeRunNow
    {
        get
        {
            if (LoginClearOwed) return true;
            if (GetPendingImageChange() is { Canceled: false }) return true;
            if (GetActivePersistentSession() is not { } session) return false;
            lock (session.PrefillLock)
            {
                // Only a daemon that supports concurrent runs reports a slot count; an older one can report 0.
                return session.LoggingOut || session.AdmissionClosed || session.Recovering
                    || session.LoginOperationId.HasValue
                    || session.Capabilities is { SupportsConcurrentPrefill: true } capabilities
                        && session.Runs.Values.Count(active => active.IsActive) >= capabilities.MaxConcurrentRuns;
            }
        }
    }

    // A Steam game removal names no service; its kind is the platform. A cache clear deletes every platform's files,
    // and its records in the repair that runs after its operation ended.
    private bool DeletesCachedRecords(OperationInfo removal) =>
        removal.Type == OperationType.CacheClearing
        || removal.Metadata is RemovalMetrics metrics
        && (removal.Type == OperationType.UnmappedFileRemoval ? removal.Target?.ToPrefillPlatform()
            : RemovedPlatform(removal.Type, metrics)) == Platform;

    private async Task<PrefillResult> StartRunAsync(DaemonSession session, DaemonRunOptions options, Guid runId,
        Guid? scheduleId, string? scheduleName, string? notificationMode, Guid? parentOperationId,
        int? autoCap, CancellationToken cancellationToken)
    {
        if (notificationMode is not null and not "visible" and not "silent" and not "hidden")
            throw new ArgumentException("Notification mode must be visible, silent, or hidden.", nameof(notificationMode));
        // A removal checks for prefill runs and registers under the wait queue's gate, so this Start checks for
        // removals and adds its run under it too: whichever comes second sees the first. A daemon built without the
        // app's services, or a test's daemon lookup, has no queue.
        var run = _services?.GetService<IOperationWaitlist>() is { } queue
            ? await queue.RunLockedAsync(() => Task.FromResult(AddRun()), cancellationToken)
            : AddRun();

        DaemonRun AddRun()
        {
            if (session.IsPersistent && LoginClearOwed)
                throw LogoutInProgressRefusal();
            if (CacheRemovalActive)
                throw new LancacheManager.Middleware.ConflictException(
                    "Another operation is touching the same cache files. Wait for it to finish.")
                { StageKey = "errors.conflict.overlappingEntity" };
            // Reserved until the run is added, so another Auto Start counting at the same moment counts this one; a
            // Start on a picked value takes no share.
            if (autoCap is not null) Interlocked.Increment(ref _startingRuns);
            try
            {
                if (autoCap is int cap)
                    options = options with { MaxConcurrency = Math.Clamp(ResolveAutoConcurrency(AllDaemons()), 1, cap) };
                lock (session.PrefillLock)
                {
                    var status = session.Capabilities!;
                    if (IsSessionLive(session) && session.LoggingOut)
                        throw LogoutInProgressRefusal();
                    if (!IsSessionLive(session) || session.Status != DaemonSessionStatus.Active || _stopping
                        || session.AdmissionClosed || session.Recovering
                        || session.CancellationTokenSource.IsCancellationRequested)
                        throw new DaemonCommandException("outcome-unknown");
                    if (Platform.RequiresLogin() && session.AuthState != DaemonAuthState.Authenticated)
                        throw new DaemonCommandException("auth-lost", true, SignInLostStageKey);
                    if (session.Runs.ContainsKey(runId)) throw new DaemonCommandException("operation-conflict");
                    if (session.Runs.Values.Count(active => active.IsActive) >= status.MaxConcurrentRuns
                        || (scheduleId.HasValue && session.Runs.Values.Any(active => active.IsActive
                            && active.PrefillScheduleId == scheduleId)))
                        throw new PrefillAlreadyRunningException("The prefill daemon has no available run slots.");
                    var now = DateTimeOffset.UtcNow;
                    var added = new DaemonRun
                    {
                        PrefillRunId = runId,
                        SessionId = session.Id,
                        DaemonInstanceId = status.DaemonInstanceId!,
                        PrefillScheduleId = scheduleId,
                        ScheduleName = scheduleName,
                        // Saved with the run, so an app that takes the run back later can tell whether cache files were
                        // removed since it started. What the daemon is sent stays unchanged.
                        Options = options with { CacheGeneration = _stateService.GetCacheGeneration() },
                        AdmissionPending = true,
                        NotificationMode = notificationMode,
                        ParentOperationId = parentOperationId,
                        AutoConcurrencyCap = autoCap,
                        CurrentMaxConcurrency = options.MaxConcurrency,
                        LastProgressTicksUtc = CacheStatusClock.GetUtcNow().UtcTicks,
                        // A probing daemon sends one tagged request at run start and the manager records the address
                        // the cache logged for it; Docker settings cannot say which address the cache logs in every setup.
                        PrefillAddresses = status.Features?.Contains("addressProbe", StringComparer.Ordinal) == true
                            ? [] : session.PrefillAddresses,
                        Snapshot = new DaemonRunSnapshot
                        {
                            OperationId = runId.ToString(),
                            DaemonInstanceId = status.DaemonInstanceId!,
                            StartedAt = now,
                            UpdatedAt = now,
                            State = "running",
                            TotalApps = options.AppIds?.Count ?? 0
                        }
                    };
                    session.Runs.TryAdd(runId, added);
                    return added;
                }
            }
            finally
            {
                if (autoCap is not null) Interlocked.Decrement(ref _startingRuns);
            }
        }

        await run.PrefillWork.WaitAsync(CancellationToken.None);
        var persisted = false;
        var refused = false;
        try
        {
            await using var change = session.IsPersistent
                ? await PersistentChangeGate.EnterChangeAsync(cancellationToken) : null;
            // The sign-in may have been lost while this Start waited for the gate.
            if (Platform.RequiresLogin() && session.AuthState != DaemonAuthState.Authenticated)
                throw new DaemonCommandException("auth-lost", true, SignInLostStageKey);
            lock (session.PrefillLock)
            {
                if (IsSessionLive(session) && session.LoggingOut)
                    throw LogoutInProgressRefusal();
                if (!IsSessionLive(session) || session.AdmissionClosed || session.Recovering
                    || session.Capabilities?.DaemonInstanceId != run.DaemonInstanceId
                    || session.LoginOperationId.HasValue)
                    throw new DaemonCommandException("instance-changed");
            }
            await _sessionService.CreateRunAsync(run, scheduleId.HasValue ? "schedule" : "manual", cancellationToken);
            persisted = true;
            bool canceledDuringAdmission;
            lock (session.PrefillLock) canceledDuringAdmission = run.CancelAfterAdmission;
            // A cancel that arrived while this Start waited for the gate or the save stops it before the daemon is asked.
            if (canceledDuringAdmission)
            {
                refused = true;
                await FinishUnsentRunAsync(session, run, "canceled", run.CancelReason);
                return new PrefillResult
                {
                    Success = true,
                    RunId = runId,
                    DaemonInstanceId = run.DaemonInstanceId,
                    State = "canceled"
                };
            }
            var cachedDepots = await GetCachedDepotsAsync(options.Force, session.CancellationTokenSource.Token);
            // A run sent the mode is sent the cache generation too, read and sent while no clear or removal can change
            // it, so the daemon admits the run on the generation that is still current and keeps its records.
            var result = options.Mode is null
                ? await SendAsync(options)
                : await _stateService.RunWithCacheGenerationAsync(
                    generation => SendAsync(options with { CacheGeneration = generation }),
                    session.CancellationTokenSource.Token);
            Task<PrefillResult> SendAsync(DaemonRunOptions sent) => session.Client.PrefillAsync(runId,
                run.DaemonInstanceId, sent,
                cachedDepots: cachedDepots,
                cancellationToken: session.CancellationTokenSource.Token);
            if (!result.Success)
            {
                // The daemon never registered a refused run, so a cancel sent for it would only be refused too.
                refused = true;
                var failure = new DaemonCommandException(result.ErrorCode, result.RequiresLogin, SignInLostStageKey);
                // A daemon that is not signed in refuses with only the sign-in flag and no code. A daemon that
                // refuses with only an error text (the Epic Start refusal) stores the typed refusal code, which
                // the browser shows as "request failed".
                await FinishUnsentRunAsync(session, run, "failed", failure.RequiresLogin ? "auth-lost"
                    : string.IsNullOrEmpty(failure.ErrorCode) ? "prefill-failed" : failure.ErrorCode);
                if (result.ErrorCode == "run-limit")
                    throw new PrefillAlreadyRunningException(failure.Message);
                throw failure;
            }
            return result;
        }
        // The client refuses before sending (a changed daemon instance), so the daemon never had the run.
        catch (DaemonCommandException ex) when (persisted && !refused && run.TerminalCompletedFlag == 0)
        {
            refused = true;
            await FinishUnsentRunAsync(session, run, "failed", ex.ErrorCode);
            throw;
        }
        catch (Exception ex) when (persisted && run.TerminalCompletedFlag == 0
            && ex is not PrefillAlreadyRunningException && ex is not DaemonCommandException)
        {
            // A lost acknowledgment is not evidence that the process-owned run stopped.
            MarkSessionRecovering(session);
            MarkRunRecovering(session, run);
            _logger.LogWarning(ex, "Prefill {RunId} awaits operation recovery", runId);
            return new PrefillResult
            {
                Success = true,
                RunId = runId,
                DaemonInstanceId = run.DaemonInstanceId,
                State = "recovering"
            };
        }
        finally
        {
            bool cancelAfterAdmission;
            DaemonSessionDto? ended = null;
            // The same send lock NotifyHubAsync takes, held from before the last update of a Start that ends before
            // saving its run is built until it is sent, so no update built after it is sent before it.
            if (!persisted) await session.SessionUpdateSend.WaitAsync(CancellationToken.None);
            lock (session.PrefillLock)
            {
                run.AdmissionPending = false;
                cancelAfterAdmission = run.CancelAfterAdmission;
                // A cancel during admission answered at once; a Start that ends before saving its run tells the page
                // the run is gone, or the page keeps showing it as canceling.
                if (!persisted && cancelAfterAdmission)
                {
                    run.Snapshot = run.Snapshot with
                    {
                        State = "canceled",
                        Sequence = run.Snapshot.Sequence + 1,
                        UpdatedAt = DateTimeOffset.UtcNow
                    };
                    ended = DaemonSessionDto.FromSession(session);
                    run.Completion.TrySetResult(DaemonSessionDto.FromRun(run));
                }
            }
            if (!persisted)
            {
                session.Runs.TryRemove(runId, out _);
                // A removal parked behind this run while its admission was pending can start now.
                _operationTracker?.NotifyBlockerCleared();
            }
            run.PrefillWork.Release();
            // Every end of a Start changes the shares: an admitted run now counts for the others, a refused one no
            // longer does, and a pass skipped this run while its admission was pending.
            FireAndForgetAsync(() => RebalanceAutoRunsAsync(), nameof(RebalanceAutoRunsAsync));
            if (persisted && run.TerminalCompletedFlag == 0)
                FireAndForgetAsync(() => RefreshRunsAsync(session.Id), nameof(RefreshRunsAsync));
            if (persisted && !refused && cancelAfterAdmission && run.TerminalCompletedFlag == 0)
            {
                FireAndForgetAsync(async () =>
                {
                    // A session already torn down ended its runs; there is nothing left to cancel.
                    if (!_sessions.ContainsKey(session.Id)) return;
                    // The user's Cancel was answered when it arrived during admission; a failed record still marks
                    // the run and sends the cancel (RecordRunCancellationAsync).
                    await CancelPrefillRunAsync(session.Id, runId, false, run.CancelReason, CancellationToken.None);
                }, nameof(CancelPrefillRunAsync));
            }
            if (ended is not null)
            {
                FireAndForgetAsync(async () =>
                {
                    // Sent as built: a rebuild would no longer list the removed run.
                    try
                    {
                        await BroadcastToSubscribersAsync(session, EventSessionUpdated, ended);
                        await NotifySessionAdminsAsync(session, EventSessionUpdated, ended);
                    }
                    finally { session.SessionUpdateSend.Release(); }
                }, nameof(NotifyHubAsync));
            }
            else if (!persisted) session.SessionUpdateSend.Release();
        }
    }

    /// <summary>
    /// Ends a run the daemon was never sent. When the save fails, the run keeps that end in memory and the read
    /// that follows this Start, which finds no such run on the daemon, saves it.
    /// </summary>
    private async Task FinishUnsentRunAsync(DaemonSession session, DaemonRun run, string state, string? reason)
    {
        var end = run.Snapshot with
        {
            State = state,
            Reason = reason,
            UpdatedAt = DateTimeOffset.UtcNow,
            Sequence = run.Snapshot.Sequence + 1
        };
        try { await FinishRunAsync(session, run, end, [], CancellationToken.None); }
        catch (Exception saveError) when (saveError is not OperationCanceledException)
        {
            _logger.LogWarning(saveError, "Could not save the refused start of prefill {RunId}", run.PrefillRunId);
            run.Snapshot = end;
        }
    }

    /// <summary>
    /// Clears the temporary cache
    /// </summary>
    public async Task<ClearCacheResult> ClearCacheAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        }

        return await session.Client.ClearCacheAsync(cancellationToken);
    }

    /// <summary>
    /// Gets selected apps status with download sizes
    /// </summary>
    public async Task<SelectedAppsStatus> GetSelectedAppsStatusAsync(string sessionId, List<string>? operatingSystems = null, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        }

        // A run that is not forced gets these same lists, so the estimate decides from what the run
        // decides from; a forced run shows no estimate.
        var cachedApps = await ReadCachedVersionsAsync(cancellationToken);
        List<CachedDepotInput> cachedDepots = Platform == PrefillPlatform.Steam
            ? (await GetCachedDepotsAsync(false, cancellationToken))! : [];
        return await session.Client.GetSelectedAppsStatusAsync(operatingSystems, cachedApps, cachedDepots, StoredLanguages(), cancellationToken);
    }

    /// <summary>
    /// Adds a SignalR connection as a subscriber to session events. A connection leaves the set when it
    /// disconnects or a send to it fails, never to make room: a tab still connected would otherwise keep
    /// drawing a run or session that ended.
    /// </summary>
    public void AddSubscriber(string sessionId, string connectionId)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            lock (session.PrefillLock)
            {
                session.SubscribedConnections.Add(connectionId);
                session.LastSubscribeCounts[connectionId] = ++session.SubscribeCount;
                _logger.LogDebug("Added subscriber {ConnectionId} to session {SessionId} (total: {Count})",
                    connectionId, sessionId, session.SubscribedConnections.Count);
            }
        }
    }

    /// <summary>
    /// Replays the retained live progress snapshot to a SINGLE just-(re)subscribed connection,
    /// so a client that connects/refreshes/reconnects mid-prefill binds its bar immediately
    /// without waiting for the next periodic daemon tick. Reuses the existing
    /// <c>EventPrefillProgress</c> event (no new event) and sends ONLY to the caller's connection
    /// (no double-broadcast to already-subscribed clients). No-op when the session is not
    /// prefilling or has no retained snapshot yet.
    /// </summary>
    public async Task ReplayProgressAsync(string sessionId, string connectionId)
    {
        if (!_sessions.ContainsKey(sessionId)) return;
        foreach (var run in GetRuns(sessionId))
        {
            if (run.Progress is not null)
                await SendToClientAsync(connectionId, EventPrefillProgress,
                    new { sessionId, progress = run.Progress }).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    /// <summary>
    /// Removes a SignalR connection from all session subscriptions
    /// </summary>
    public void RemoveSubscriber(string connectionId)
    {
        foreach (var session in _sessions.Values)
        {
            lock (session.PrefillLock)
            {
                session.SubscribedConnections.Remove(connectionId);
                session.LastSubscribeCounts.Remove(connectionId);
            }
        }
    }
}
