using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;

namespace LancacheManager.Core.Services;

public partial class CacheManagementService
{
    private List<string> RemoverArguments(ResolvedDatasource datasource) =>
    [
        "--progress",
        "--key-scheme",
        _capabilityService.GetKeySchemeWireValue(datasource),
        .. RustProcessHelper.SliceSizeArguments(_stateService.GetCacheSliceSizeBytes()),
        // The removers keep a file a download of this datasource holds, so every
        // launch names the datasource.
        "--datasource",
        datasource.Name
    ];

    private static string CountSweepFilePath(string operationsDirectory, string sweepKey, string datasourceName) =>
        Path.Combine(
            operationsDirectory,
            $"count_sweep_{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sweepKey + "\n" + datasourceName)))}.json");

    private async Task DeleteSavedSweepFilesAsync(string sweepKey)
    {
        var operationsDirectory = _pathResolver.GetOperationsDirectory();
        foreach (var datasource in _datasourceService.GetDatasources())
        {
            await _rustProcessHelper.DeleteTempFileAsync(
                CountSweepFilePath(operationsDirectory, sweepKey, datasource.Name));
        }
    }

    private async Task DisarmSavedSweepAsync(string sweepKey, ArmedSweep? expected = null)
    {
        ArmedSweep? removed = null;
        if (expected != null)
        {
            if (!_armedSweeps.TryRemove(new KeyValuePair<string, ArmedSweep>(sweepKey, expected)))
            {
                return;
            }

            removed = expected;
        }
        else if (_armedSweeps.TryRemove(sweepKey, out var existing))
        {
            removed = existing;
        }

        if (removed != null)
        {
            await removed.Stop.CancelAsync();
            removed.Stop.Dispose();
        }

        await DeleteSavedSweepFilesAsync(sweepKey);
    }

    /// <summary>
    /// Counts the cache files a removal would delete, and deletes none of them.
    /// </summary>
    /// <remarks>
    /// Runs the same remover binary the removal runs, with --count-only, so it walks the same URL
    /// set and stat-probes the same on-disk slices, then exits before its delete loop. The
    /// datasource plan is built with the same writability rules, so a datasource the removal would
    /// skip is not counted either. The walk costs what the removal's own collection phase costs,
    /// which is minutes on an entity with hundreds of thousands of logged URLs.
    /// </remarks>
    private async Task<int> RunCacheFileCountAsync(
        string logPrefix,
        string rustBinaryPath,
        string binaryDescription,
        string outputPrefix,
        string progressPrefix,
        string entityToken,
        IReadOnlyList<string> identityArgument,
        bool requireWritableLogs,
        Guid operationId,
        Func<double, string, Task> onProgress,
        CancellationToken cancellationToken,
        string? sweepKey = null,
        string? countService = null)
    {
        // Same fail-closed key-scheme gate every removal uses: an ambiguous scheme would count
        // files under a recipe the removal would refuse to run.
        RequireUnambiguousKeyScheme();

        ArmedSweep? armed = null;
        if (sweepKey != null)
        {
            await DisarmSavedSweepAsync(sweepKey);
            if (_cacheScanGate.StartDownloadWatch() is { } watchStart)
            {
                armed = new ArmedSweep(new CancellationTokenSource(), watchStart);
                _armedSweeps[sweepKey] = armed;
                async Task WatchDownloadAsync(string watchKey, ArmedSweep watchArmed)
                {
                    try
                    {
                        await _cacheScanGate.WaitForDownloadAsync(watchArmed.WatchStart, watchArmed.Stop.Token);
                        await DisarmSavedSweepAsync(watchKey, watchArmed);
                    }
                    catch (OperationCanceledException) when (watchArmed.Stop.IsCancellationRequested)
                    {
                    }
                }

                _ = WatchDownloadAsync(sweepKey, armed);
            }
        }

        var walk = new ActiveCountWalk(countService, sweepKey);
        var lockTaken = false;
        try
        {
            await _cacheLock.WaitAsync(cancellationToken);
            lockTaken = true;
            _activeCountWalks[operationId] = walk;

            _logger.LogInformation("{LogPrefix} Counting cache files for '{Entity}'", logPrefix, entityToken);

            var executionPlan = PrepareRemovalExecutionPlan(
                logPrefix,
                rustBinaryPath,
                binaryDescription,
                outputPrefix,
                progressPrefix,
                entityToken,
                requireWritableLogs);

            var operationsDirectory = _pathResolver.GetOperationsDirectory();
            for (var attempt = 0; attempt <= MaxStaleCountRetries; attempt++)
            {
                lock (_unreadCounts)
                {
                    walk.Reset();
                }

                var logBoundary = await ReadNewestLogEntryIdAsync(cancellationToken);
                var cacheFilesFound = 0;
                long bytesFound = 0;

                foreach (var execution in executionPlan.RunnableDatasources)
                {
                    if (walk.IsStale)
                    {
                        break;
                    }

                    var datasource = execution.Datasource;

                    var dsCount = await RunRustRemovalProcessAsync<ServiceRemovalProgress, CacheFileCountReport>(
                        logPrefix,
                        execution,
                        () =>
                        {
                            string[] sweepFileArguments = sweepKey != null
                                && armed != null
                                && _armedSweeps.TryGetValue(sweepKey, out var currentArmed)
                                && ReferenceEquals(currentArmed, armed)
                                    ? ["--sweep-file", CountSweepFilePath(operationsDirectory, sweepKey, datasource.Name)]
                                    : [];
                            // One entry per argument, so a game name reaches the remover exactly as stored.
                            // The service or game is the entity token, and it follows `--`, which clap
                            // reads as the end of the flags, so a name that begins with "-" stays a value.
                            var launch = _rustProcessHelper.CreateProcessStartInfo(
                                rustBinaryPath,
                                [
                                    .. RemoverArguments(datasource),
                                    "--count-only",
                                    .. sweepFileArguments,
                                    .. identityArgument,
                                    "--",
                                    datasource.LogPath,
                                    datasource.CachePath,
                                    entityToken,
                                    execution.OutputJsonPath,
                                    execution.ProgressJsonPath
                                ]);
                            _logger.LogInformation("{LogPrefix} Running count for datasource '{DatasourceName}': {Binary} {Args}",
                                logPrefix, datasource.Name, rustBinaryPath, launch.ArgumentList);
                            return launch;
                        },
                        "cache_file_counter",
                        cancellationToken,
                        operationId,
                        async progress =>
                        {
                            PublishCount(new CacheFileCountState(
                                operationId,
                                progress.Context,
                                null,
                                null,
                                null,
                                StageKey: progress.StageKey));
                            await onProgress(
                                ScaleRemovalProgress(
                                    execution.ExecutionIndex,
                                    execution.TotalConfiguredDatasources,
                                    progress.PercentComplete),
                                progress.StageKey);
                        },
                        result => _rustProcessHelper.ReadOutputJsonAsync<CacheFileCountReport>(
                            result.OutputJsonPath,
                            "CacheFileCount"));

                    cacheFilesFound += dsCount.CacheFilesFound;
                    bytesFound += dsCount.BytesFound;
                }

                // If the download watch fired during the walk, delete any sweep file a Rust launch
                // wrote after the watch's own cleanup ran.
                if (sweepKey != null
                    && armed != null
                    && (!_armedSweeps.TryGetValue(sweepKey, out var finalArmed) || !ReferenceEquals(finalArmed, armed)))
                {
                    await DeleteSavedSweepFilesAsync(sweepKey);
                }

                // Published only after every datasource finished without a concurrent writer tainting
                // the walk. A number from a partial or stale walk would disagree with what removal reaches.
                if (!walk.IsStale
                    && TryPublishWalkResult(
                        walk,
                        new CacheFileCountState(
                            operationId,
                            null,
                            cacheFilesFound,
                            bytesFound,
                            null,
                            LogBoundary: logBoundary)))
                {
                    _logger.LogInformation(
                        "{LogPrefix} '{Entity}': {Files} cache file(s) found across {Processed} datasource(s), {Skipped} skipped",
                        logPrefix, entityToken, cacheFilesFound, executionPlan.RunnableDatasources.Count, executionPlan.DatasourcesSkipped);
                    return cacheFilesFound;
                }

                if (sweepKey != null)
                {
                    if (armed != null)
                    {
                        await DisarmSavedSweepAsync(sweepKey, armed);
                        armed = null;
                    }

                    await DeleteSavedSweepFilesAsync(sweepKey);
                }

                if (attempt < MaxStaleCountRetries)
                {
                    _logger.LogInformation(
                        "{LogPrefix} Cache changed while counting '{Entity}' (attempt {Attempt}); recounting",
                        logPrefix,
                        entityToken,
                        attempt + 1);
                }
            }

            throw new InvalidOperationException(
                $"Cache file count for '{entityToken}' remained stale after {MaxStaleCountRetries} recount(s).");
        }
        catch
        {
            if (sweepKey != null)
            {
                if (armed != null)
                {
                    await DisarmSavedSweepAsync(sweepKey, armed);
                }

                if (lockTaken)
                {
                    await DeleteSavedSweepFilesAsync(sweepKey);
                }
            }

            throw;
        }
        finally
        {
            _activeCountWalks.TryRemove(new KeyValuePair<Guid, ActiveCountWalk>(operationId, walk));
            if (lockTaken)
            {
                _cacheLock.Release();
            }
        }
    }

    public Task<int> CountServiceCacheFilesAsync(
        string serviceName,
        Guid operationId,
        Func<double, string, Task> onProgress,
        CancellationToken cancellationToken)
    {
        return RunCacheFileCountAsync(
            "[ServiceCount]",
            _pathResolver.GetRustServiceRemoverPath(),
            "Service remover",
            "service_count_output",
            "service_count",
            serviceName,
            [],
            requireWritableLogs: true,
            operationId,
            onProgress,
            cancellationToken,
            sweepKey: $"service:{serviceName.ToLowerInvariant()}",
            countService: ServiceOf(ConflictScope.Service(serviceName)));
    }

    public Task<int> CountGameCacheFilesAsync(
        long steamAppId,
        Guid operationId,
        Func<double, string, Task> onProgress,
        CancellationToken cancellationToken) =>
        RunCacheFileCountAsync(
            "[GameCount]",
            _pathResolver.GetRustSteamRemoverPath(),
            "Game cache remover",
            "game_count_output",
            "game_count",
            steamAppId.ToString(CultureInfo.InvariantCulture),
            [],
            requireWritableLogs: false,
            operationId,
            onProgress,
            cancellationToken,
            sweepKey: null,
            countService: ServiceOf(ConflictScope.SteamGame(steamAppId)));

    public Task<int> CountEpicGameCacheFilesAsync(
        string gameName,
        string epicAppId,
        Guid operationId,
        Func<double, string, Task> onProgress,
        CancellationToken cancellationToken)
    {
        // The remover selects the app id, as the removal does; the name only labels its progress.
        return RunCacheFileCountAsync(
            "[EpicGameCount]",
            _pathResolver.GetRustEpicRemoverPath(),
            "Epic game cache remover",
            "epic_count_output",
            "epic_count",
            gameName,
            [$"--epic-app-id={epicAppId}"],
            requireWritableLogs: false,
            operationId,
            onProgress,
            cancellationToken,
            sweepKey: null,
            countService: ServiceOf(ConflictScope.EpicGame(epicAppId)));
    }

    public Task<int> CountNamedGameCacheFilesAsync(
        string service,
        string gameName,
        string gameKey,
        Guid operationId,
        Func<double, string, Task> onProgress,
        CancellationToken cancellationToken)
    {
        // The remover selects the key and the service, as the removal does; only this count passes the
        // flags because only the named remover accepts them. `--flag=value` keeps a key that begins with
        // "-" the flag's value.
        return RunCacheFileCountAsync(
            "[NamedGameCount]",
            _pathResolver.GetRustNamedGameRemoverPath(service),
            "Named game cache remover",
            "named_count_output",
            "named_count",
            gameName,
            ["--game-key=" + gameKey, "--service=" + service.ToLowerInvariant()],
            requireWritableLogs: false,
            operationId,
            onProgress,
            cancellationToken,
            sweepKey: $"named:{service.ToLowerInvariant()}:{gameKey}",
            countService: ServiceOf(ConflictScope.NamedGame(service, gameKey)));
    }

    /// <summary>What a count run writes for one datasource.</summary>
    private sealed class CacheFileCountReport
    {
        [System.Text.Json.Serialization.JsonPropertyName("cache_files_found")]
        public int CacheFilesFound { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("bytes_found")]
        public long BytesFound { get; set; }
    }

    /// <summary>
    /// One entry per count, keyed by its operation id, read by
    /// GET /api/cache/count/{operationId}/status.
    /// </summary>
    /// <remarks>
    /// Keyed rather than a single slot because a second count starting must not make the first one
    /// look failed. `_cacheLock` serializes the game and service counts (the unmapped count takes no
    /// lock and can run beside them), but not their registration, so a
    /// count that is only queueing for the lock would otherwise replace an answer the first
    /// dialog had not read yet, and that dialog would report a failed count and refuse to confirm.
    /// The concurrent map also publishes each write to the request thread that reads it.
    /// </remarks>
    private readonly ConcurrentDictionary<Guid, CacheFileCountState> _cacheFileCounts = new();

    /// <summary>
    /// The ids of each finished answer no dialog has read yet, oldest first: the count's own id,
    /// plus the waiting id when it started from the queue. An answer stays until its dialog reads
    /// it, so a late poll still reads its result however many other counts, of this game or any
    /// other, finished since. Guarded by locking itself.
    /// </summary>
    private readonly List<List<Guid>> _unreadCounts = new();

    /// <summary>
    /// How many answers stay unread before the oldest is dropped. An answer whose dialog closed
    /// between the count ending and its next poll, or that an API caller never asks for, is never
    /// read, so without a limit those would stay for the life of the process. A dialog polls every
    /// second, and dropping one it still asks for takes this many newer answers finishing before
    /// that poll.
    /// </summary>
    internal const int MaxUnreadCounts = 256;

    private const int MaxRecentlyReadCounts = 64;
    private readonly TimeSpan _recentlyReadAnswerLifetime = TimeSpan.FromSeconds(30);
    private readonly List<RecentlyReadCount> _recentlyReadCounts = new();

    private const int MaxStaleCountRetries = 2;
    private readonly ConcurrentDictionary<Guid, ActiveCountWalk> _activeCountWalks = new();

    private sealed record ArmedSweep(CancellationTokenSource Stop, long WatchStart);

    private sealed record RecentlyReadCount(
        CacheFileCountState State,
        List<Guid> AnswerIds,
        string? Service,
        DateTime ExpiresAt);

    private sealed class ActiveCountWalk(string? service, string? sweepKey)
    {
        private volatile bool _isStale;

        public string? Service { get; } = service;
        public string? SweepKey { get; } = sweepKey;
        public bool IsStale => _isStale;

        public void MarkStale() => _isStale = true;
        public void Reset() => _isStale = false;
    }

    /// <summary>One count's operation id, its latest progress context, and its result.</summary>
    /// <param name="CacheFilesFound">Null until every datasource has been walked.</param>
    /// <param name="BytesFound">Bytes of the files found; null until every datasource has been walked.</param>
    /// <param name="UnmappedServices">The unmapped count's files by service; null for the other counts.</param>
    /// <param name="EndingKey">
    /// The reason key of a count that ended without a number. Kept as its answer, because the
    /// tracker drops the count's operation 10 s after it ends and a sleeping dialog asks later.
    /// </param>
    /// <param name="StageKey">The count's latest progress stage key for the removal dialog.</param>
    /// <param name="LogBoundary">The newest LogEntries id read when the count began under the cache lock.</param>
    /// <param name="ExpiresAt">When a finished backgrounded number stops being joined; null until a number is published.</param>
    public sealed record CacheFileCountState(
        Guid OperationId,
        IReadOnlyDictionary<string, object?>? Context,
        int? CacheFilesFound,
        long? BytesFound,
        IReadOnlyList<UnmappedService>? UnmappedServices,
        string? EndingKey = null,
        string? StageKey = null,
        long? LogBoundary = null,
        DateTime? ExpiresAt = null);

    /// <summary>The named count's latest state, or null if it is unknown, was dropped as an unanswered progress entry, or its dialog already read its answer.</summary>
    public CacheFileCountState? GetCacheFileCount(Guid operationId)
    {
        if (!_cacheFileCounts.TryGetValue(operationId, out var state))
        {
            return null;
        }

        if (state.CacheFilesFound == null && state.EndingKey == null)
        {
            return state;
        }

        List<Guid>? closeIds = null;
        lock (_backgroundCountSync)
        {
            if (!_cacheFileCounts.TryGetValue(operationId, out state))
            {
                return null;
            }

            if (state.CacheFilesFound == null && state.EndingKey == null)
            {
                return state;
            }

            List<Guid> answerIds;
            lock (_unreadCounts)
            {
                var unread = _unreadCounts.FindIndex(ids => ids.Contains(operationId));
                answerIds = unread >= 0 ? [.. _unreadCounts[unread]] : [operationId];
            }

            foreach (var (_, backgroundId) in _backgroundCounts)
            {
                if (answerIds.Contains(backgroundId) && !_joinedBackgroundCounts.ContainsKey(backgroundId))
                {
                    return state;
                }
            }

            // The dialog stops asking once it has its answer, so the answer is dropped here.
            var droppedIds = DropAnswer(operationId, retainRecentlyRead: state.CacheFilesFound != null);
            foreach (var (scope, backgroundId) in _backgroundCounts)
            {
                if (droppedIds.Contains(backgroundId))
                {
                    _backgroundCounts.TryRemove(new KeyValuePair<(string Kind, string Key), Guid>(scope, backgroundId));
                    _joinedBackgroundCounts.TryRemove(backgroundId, out _);
                    closeIds ??= [];
                    closeIds.Add(backgroundId);
                    closeIds.AddRange(droppedIds);
                }
            }
        }

        if (closeIds != null)
        {
            var closed = new HashSet<Guid>();
            foreach (var id in closeIds)
            {
                var resolvedId = _operationTracker.GetOperation(id, followHandoff: true)?.Id ?? id;
                if (closed.Add(resolvedId))
                {
                    _operationTracker.CloseRun(resolvedId);
                }

                if (id != resolvedId && closed.Add(id))
                {
                    _operationTracker.CloseRun(id);
                }
            }
        }

        return state;
    }

    /// <summary>
    /// Restores a recently read finished count answer back into the unread table when no conflicting
    /// writer is active and the short retention window has not elapsed.
    /// </summary>
    public bool RestoreRecentlyReadCount(Guid browserOperationId, Guid countOperationId)
    {
        lock (_backgroundCountSync)
        {
            lock (_unreadCounts)
            {
                var now = DateTime.UtcNow;
                _recentlyReadCounts.RemoveAll(entry => entry.ExpiresAt <= now);

                var index = _recentlyReadCounts.FindLastIndex(entry =>
                    entry.AnswerIds.Contains(browserOperationId)
                    || entry.AnswerIds.Contains(countOperationId));
                if (index < 0)
                {
                    return false;
                }

                var entry = _recentlyReadCounts[index];
                _recentlyReadCounts.RemoveAt(index);

                if (HasActiveConflictingWriter(entry.Service))
                {
                    return false;
                }

                if (_cacheFileCounts.TryGetValue(countOperationId, out var existing)
                    && (existing.CacheFilesFound != null || existing.EndingKey != null))
                {
                    return true;
                }

                List<Guid> answerIds = [.. entry.AnswerIds];
                if (!answerIds.Contains(countOperationId))
                {
                    answerIds.Insert(0, countOperationId);
                }

                if (browserOperationId != countOperationId && !answerIds.Contains(browserOperationId))
                {
                    answerIds.Add(browserOperationId);
                }

                foreach (var id in answerIds)
                {
                    _cacheFileCounts[id] = entry.State.OperationId == id
                        ? entry.State
                        : entry.State with { OperationId = id };
                }

                if (!_unreadCounts.Any(ids => ids.Any(answerIds.Contains)))
                {
                    _unreadCounts.Add(answerIds);
                }

                return true;
            }
        }
    }

    private List<Guid> DropAnswer(Guid operationId, bool retainRecentlyRead = false)
    {
        lock (_unreadCounts)
        {
            var unread = _unreadCounts.FindIndex(ids => ids.Contains(operationId));
            List<Guid> ids;
            if (unread >= 0)
            {
                ids = _unreadCounts[unread];
                _unreadCounts.RemoveAt(unread);
            }
            else
            {
                ids = [operationId];
            }

            CacheFileCountState? retainedState = null;
            if (retainRecentlyRead)
            {
                foreach (var id in ids)
                {
                    if (_cacheFileCounts.TryGetValue(id, out var existing) && existing.CacheFilesFound != null)
                    {
                        retainedState = existing;
                        break;
                    }
                }
            }

            DropCounts(ids);

            if (retainRecentlyRead && retainedState != null)
            {
                var now = DateTime.UtcNow;
                var candidateExpiry = now + _recentlyReadAnswerLifetime;
                var expiresAt = retainedState.ExpiresAt is { } stateExpiry && stateExpiry < candidateExpiry
                    ? stateExpiry
                    : candidateExpiry;

                if (expiresAt > now)
                {
                    string? service = null;
                    foreach (var id in ids)
                    {
                        if (_operationTracker.GetOperation(id, followHandoff: true) is { } op)
                        {
                            service = ServiceOf(OperationConflictChecker.DeriveScope(op));
                            if (service != null)
                            {
                                break;
                            }
                        }
                    }

                    var canonicalId = ids[0];
                    var canonicalState = retainedState.OperationId == canonicalId
                        ? retainedState
                        : retainedState with { OperationId = canonicalId };

                    _recentlyReadCounts.RemoveAll(entry =>
                        entry.ExpiresAt <= now || entry.AnswerIds.Any(ids.Contains));
                    _recentlyReadCounts.Add(new RecentlyReadCount(
                        canonicalState,
                        [.. ids],
                        service,
                        expiresAt));
                    while (_recentlyReadCounts.Count > MaxRecentlyReadCounts)
                    {
                        _recentlyReadCounts.RemoveAt(0);
                    }
                }
            }

            return ids;
        }
    }

    private void DropBackgroundCount((string Kind, string Key) scope, Guid operationId)
    {
        List<Guid> droppedIds;
        lock (_backgroundCountSync)
        {
            _backgroundCounts.TryRemove(new KeyValuePair<(string Kind, string Key), Guid>(scope, operationId));
            _joinedBackgroundCounts.TryRemove(operationId, out _);
            droppedIds = DropAnswer(operationId, retainRecentlyRead: false);
        }

        var closeId = _operationTracker.GetOperation(operationId, followHandoff: true)?.Id ?? operationId;
        _operationTracker.CloseRun(closeId);
        foreach (var id in droppedIds)
        {
            if (id != closeId)
            {
                _operationTracker.CloseRun(id);
            }
        }
    }

    private bool TryGetCountState(
        Guid operationId,
        OperationInfo? live,
        [NotNullWhen(true)] out CacheFileCountState? state)
    {
        var lookupId = live?.Id ?? operationId;
        if (_cacheFileCounts.TryGetValue(lookupId, out state))
        {
            return true;
        }

        if (lookupId != operationId && _cacheFileCounts.TryGetValue(operationId, out state))
        {
            return true;
        }

        state = null;
        return false;
    }

    private bool HasActiveConflictingWriter(string? entryService)
    {
        foreach (var active in _operationTracker.GetActiveOperations())
        {
            if (!ChangesCountedFiles(active.Type))
            {
                continue;
            }

            var activeService = ServiceOf(OperationConflictChecker.DeriveScope(active));
            if (activeService == null
                || entryService == null
                || string.Equals(activeService, entryService, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void ForgetFinishedBackgroundCounts(OperationInfo ended)
    {
        try
        {
            if (ended.Type == OperationType.CacheFileCount)
            {
                var resolved = _operationTracker.GetOperation(ended.Id, followHandoff: true);
                if (resolved == null || resolved.Id == ended.Id)
                {
                    lock (_backgroundCountSync)
                    {
                        _stoppedCounts.Remove(ended.Id);
                        if (ended.PreviousOperationId is { } previousId)
                        {
                            _stoppedCounts.Remove(previousId);
                        }
                    }
                }

                return;
            }

            if (!ChangesCountedFiles(ended.Type))
            {
                return;
            }

            var endedService = ServiceOf(OperationConflictChecker.DeriveScope(ended));
            List<ArmedSweep>? disarmedSweeps = null;
            lock (_unreadCounts)
            {
                var now = DateTime.UtcNow;
                _recentlyReadCounts.RemoveAll(entry =>
                    entry.ExpiresAt <= now
                    || endedService == null
                    || entry.Service == null
                    || string.Equals(endedService, entry.Service, StringComparison.Ordinal));

                foreach (var walk in _activeCountWalks.Values)
                {
                    if (endedService == null
                        || walk.Service == null
                        || string.Equals(endedService, walk.Service, StringComparison.Ordinal))
                    {
                        walk.MarkStale();
                        if (walk.SweepKey != null && _armedSweeps.TryRemove(walk.SweepKey, out var armed))
                        {
                            disarmedSweeps ??= [];
                            disarmedSweeps.Add(armed);
                        }
                    }
                }
            }

            if (disarmedSweeps != null)
            {
                foreach (var armed in disarmedSweeps)
                {
                    try
                    {
                        armed.Stop.Cancel();
                    }
                    finally
                    {
                        armed.Stop.Dispose();
                    }
                }
            }

            foreach (var (scope, operationId) in _backgroundCounts)
            {
                var live = ResolveCountOperation(operationId, out var isLive);
                if (isLive
                    && (!TryGetCountState(operationId, live, out var state)
                        || (state.CacheFilesFound == null && state.EndingKey == null)))
                {
                    continue;
                }

                var entryService = ServiceOf(new ConflictScope(scope.Kind, scope.Key));
                if (endedService == null
                    || entryService == null
                    || string.Equals(endedService, entryService, StringComparison.Ordinal))
                {
                    DropBackgroundCount(scope, operationId);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to drop stale background counts after {OperationType} ({OperationId}) ended",
                ended.Type,
                ended.Id);
        }
    }

    private static bool ChangesCountedFiles(OperationType type) => type is
        OperationType.CacheClearing
        or OperationType.CorruptionRemoval
        or OperationType.GameRemoval
        or OperationType.ServiceRemoval
        or OperationType.EvictionRemoval
        or OperationType.UnmappedFileRemoval
        or OperationType.LogRemoval
        or OperationType.DatabaseReset
        or OperationType.DownloadHistoryUpgrade;

    private static string? ServiceOf(ConflictScope scope) =>
        BannerSource.CacheServiceFamily(
            scope.Kind == "service" ? scope.Key : OperationConflictChecker.ServiceForScope(scope));

    private void DropCounts(IEnumerable<Guid> ids)
    {
        foreach (var id in ids)
        {
            _cacheFileCounts.TryRemove(id, out _);
        }
    }

    private bool TryPublishWalkResult(ActiveCountWalk? walk, CacheFileCountState state)
    {
        if (state.CacheFilesFound != null && state.ExpiresAt == null)
        {
            state = state with { ExpiresAt = DateTime.UtcNow + _backgroundAnswerLifetime };
        }

        // A count that started from the queue is polled by the waiting id the browser holds, and the
        // tracker drops that id's link to this count 10 s after the count ends, so the finished count
        // is also kept under the waiting id. Both are written under the lock, so a poll that sees the
        // answer drops it only after it is listed.
        lock (_unreadCounts)
        {
            if (walk is { IsStale: true })
            {
                return false;
            }

            List<Guid> answerIds = [state.OperationId];
            _cacheFileCounts[state.OperationId] = state;
            if (_operationTracker.GetOperation(state.OperationId)?.PreviousOperationId is { } waitingId)
            {
                answerIds.Add(waitingId);
                _cacheFileCounts[waitingId] = state with { OperationId = waitingId };
            }

            _unreadCounts.Add(answerIds);
            if (_unreadCounts.Count > MaxUnreadCounts)
            {
                var backgroundIds = new HashSet<Guid>(_backgroundCounts.Values);
                var nonBackgroundCount = 0;
                var oldestNonBackground = -1;
                for (var index = 0; index < _unreadCounts.Count; index++)
                {
                    if (_unreadCounts[index].Any(backgroundIds.Contains))
                    {
                        continue;
                    }

                    nonBackgroundCount++;
                    if (oldestNonBackground < 0)
                    {
                        oldestNonBackground = index;
                    }
                }

                if (nonBackgroundCount > MaxUnreadCounts && oldestNonBackground >= 0)
                {
                    DropCounts(_unreadCounts[oldestNonBackground]);
                    _unreadCounts.RemoveAt(oldestNonBackground);
                }
            }

            return true;
        }
    }

    internal void PublishCount(CacheFileCountState state)
    {
        if (state.CacheFilesFound == null && state.EndingKey == null)
        {
            if (_cacheFileCounts.TryAdd(state.OperationId, state))
            {
                // A count that ended before publishing an answer leaves its progress entry, so it
                // is dropped here, once its operation has ended, instead of staying for the life
                // of the process.
                foreach (var (id, count) in _cacheFileCounts)
                {
                    if (count.CacheFilesFound == null
                        && count.EndingKey == null
                        && id != state.OperationId
                        && _operationTracker.GetOperation(id) is not { CompletedAt: null })
                    {
                        // Only the progress value read above: an answer published since then stays.
                        _cacheFileCounts.TryRemove(new KeyValuePair<Guid, CacheFileCountState>(id, count));
                    }
                }
            }
            else
            {
                _cacheFileCounts[state.OperationId] = state;
            }

            return;
        }

        TryPublishWalkResult(null, state);
    }
}
