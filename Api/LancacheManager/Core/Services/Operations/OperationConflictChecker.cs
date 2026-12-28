// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;

namespace LancacheManager.Core.Services;

/// <summary>
/// Concrete checker - implements the overlap matrix for cache eviction and cleanup.
/// Policy-only: no disk / DB side effects. Reads the tracker, the pending repair and the runs held
/// through <see cref="HoldRun"/>.
/// </summary>
public sealed class OperationConflictChecker : IOperationConflictChecker
{
    private readonly IUnifiedOperationTracker _tracker;
    private readonly OperationStateService _operationStateService;
    private readonly ILogger<OperationConflictChecker> _logger;
    private readonly object _heldRunsLock = new();
    private readonly List<HeldRun> _heldRuns = new();

    public OperationConflictChecker(
        IUnifiedOperationTracker tracker,
        OperationStateService operationStateService,
        ILogger<OperationConflictChecker> logger)
    {
        _tracker = tracker;
        _operationStateService = operationStateService;
        _logger = logger;
        operationStateService.HeldSteps = HeldSteps;
    }

    public Task<OperationConflictResponse?> CheckAsync(
        OperationType newType,
        ConflictScope newScope,
        CancellationToken cancellationToken) =>
        CheckCoreAsync(newType, newScope, logPassOnly: false, cancellationToken);

    public Task<OperationConflictResponse?> CheckForLogPassAsync(CancellationToken cancellationToken) =>
        CheckCoreAsync(OperationType.LogProcessing, ConflictScope.Bulk(), logPassOnly: true, cancellationToken);

    private async Task<OperationConflictResponse?> CheckCoreAsync(
        OperationType newType,
        ConflictScope newScope,
        bool logPassOnly,
        CancellationToken cancellationToken)
    {
        await _operationStateService.WaitForRecoveryOwnershipAsync(cancellationToken);
        if (RepairBlocks(newType) && _operationStateService.GetBlockingRepair() is { } pendingRepair)
        {
            return new OperationConflictResponse
            {
                Code = "OPERATION_CONFLICT",
                StageKey = "errors.conflict.globalOperationActive",
                ActiveOperationId = pendingRepair.Id,
                ActiveOperationType = pendingRepair.Type.ToString(),
                ActiveOperationScope = "repair",
                Context = new Dictionary<string, object?>
                {
                    ["repairPending"] = true,
                    ["activeType"] = pendingRepair.Type.ToString()
                }
            };
        }

        // Snapshot active ops once. Iterate ALL types (pass null) - the matrix spans multiple types per new op.
        var active = _tracker.GetActiveOperations(null).Concat(HeldSteps());
        OperationConflictResponse? conflict = null;

        foreach (var op in active)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var verdict = Evaluate(newType, newScope, op, logPassOnly);
            if (verdict != null)
            {
                // A conflict is an expected policy result, and background services may probe this
                // checker frequently while waiting for a heavy operation to finish. Keep the detail
                // available for diagnostics without flooding the normal Information-level console.
                _logger.LogDebug(
                    "Conflict: new {NewType}/{NewScope} blocked by active {ActiveType} (Id={ActiveId}, Scope={ActiveScope}, StageKey={StageKey})",
                    newType, newScope.ToTrackerKey(), op.Type, op.Id, verdict.ActiveOperationScope, verdict.StageKey);
                if (verdict.StageKey == "errors.conflict.duplicate")
                {
                    return verdict;
                }
                conflict ??= verdict;
            }
        }

        return conflict;
    }

    public IDisposable HoldRun(OperationType type, IReadOnlyList<ConflictScope> scopes, Func<Guid> currentOperationId)
    {
        var run = new HeldRun(this, type, scopes, currentOperationId);
        lock (_heldRunsLock)
        {
            _heldRuns.Add(run);
        }
        return run;
    }

    private void Release(HeldRun run)
    {
        lock (_heldRunsLock)
        {
            _heldRuns.Remove(run);
        }
        // The run's last step ended while the hold still stood, so the promotion pass its terminal
        // started kept the parked operations waiting; nothing else would wake them.
        _tracker.NotifyBlockerCleared();
    }

    /// <summary>
    /// Each scope of a held run, as the step that will run it. Only the check reads these; they are
    /// never registered, and the id is the run's step running now, so a waiting card names it.
    /// </summary>
    private List<OperationInfo> HeldSteps()
    {
        lock (_heldRunsLock)
        {
            return _heldRuns
                .SelectMany(run => run.Scopes.Select(scope => ScopedOperation(run.CurrentOperationId(), run.Type, scope)))
                .ToList();
        }
    }

    private static OperationInfo ScopedOperation(Guid id, OperationType type, ConflictScope scope) => new()
    {
        Id = id,
        Type = type,
        Name = $"{type}: {scope.Key}",
        Metadata = new RemovalMetrics { EntityKind = scope.Kind, EntityKey = scope.Key, EntityName = scope.Key, FullScan = scope.FullScan }
    };

    internal static OperationConflictResponse? CheckWaiterConflict(
        OperationType waiterType,
        ConflictScope waiterScope,
        Guid waiterId,
        OperationType candidateType,
        ConflictScope candidateScope)
    {
        // A log pass waits only for a global operation or another log pass (Evaluate line 257), never for
        // a queued scan or removal; evaluating it as the incoming op enforces that rule without letting it
        // jump ahead of a parked global operation or log pass.
        var verdict = candidateType == OperationType.LogProcessing
            ? Evaluate(candidateType, candidateScope, ScopedOperation(waiterId, waiterType, waiterScope), logPassOnly: false)
            : Evaluate(waiterType, waiterScope, ScopedOperation(Guid.Empty, candidateType, candidateScope), logPassOnly: false);
        if (verdict is null)
        {
            return null;
        }

        var stageKey = verdict.StageKey == "errors.conflict.duplicate"
            ? "errors.conflict.overlappingEntity"
            : verdict.StageKey;

        return BuildResponse(
            ScopedOperation(waiterId, waiterType, waiterScope),
            waiterScope,
            stageKey: stageKey,
            englishError: $"Cannot start {candidateType}: an earlier queued {waiterType} operation takes precedence.",
            context: new Dictionary<string, object?>
            {
                ["activeType"] = waiterType.ToString()
            });
    }

    private sealed class HeldRun(
        OperationConflictChecker owner,
        OperationType type,
        IReadOnlyList<ConflictScope> scopes,
        Func<Guid> currentOperationId) : IDisposable
    {
        public OperationType Type => type;
        public IReadOnlyList<ConflictScope> Scopes => scopes;
        public Guid CurrentOperationId() => currentOperationId();
        public void Dispose() => owner.Release(this);
    }

    // Sibling cache-mutating OperationType lists: IsHeavyDataOp, ConflictsWithCacheSizeScan, IsCacheMutatingRemoval,
    // UsesCacheLock below; CacheManagementService.ChangesCountedFiles; OperationStateService.ScansCacheAtRepair /
    // RemovesCacheFiles. Kept separate because each list encodes a distinct concurrency or invalidation subset.
    private static bool RepairBlocks(OperationType type) => type is
        OperationType.LogRemoval
        or OperationType.CacheClearing
        or OperationType.CacheSizeScan
        or OperationType.GameDetection
        or OperationType.GameRemoval
        or OperationType.ServiceRemoval
        or OperationType.CorruptionDetection
        or OperationType.CorruptionRemoval
        or OperationType.EvictionScan
        or OperationType.EvictionRemoval
        or OperationType.DatabaseReset
        or OperationType.DownloadHistoryUpgrade
        or OperationType.UnmappedFileRemoval
        // A count reads the cache files a stopped removal may still be deleting until its repair finishes.
        or OperationType.CacheFileCount;

    /// <summary>
    /// Pure decision function for ONE active op. Returns the 409 body if the new op must be
    /// blocked, or <c>null</c> to let the caller continue checking other active ops.
    /// </summary>
    private static OperationConflictResponse? Evaluate(
        OperationType newType,
        ConflictScope newScope,
        OperationInfo activeOp,
        bool logPassOnly)
    {
        // The live ingest and the log position reset step aside only for another log pass; every other
        // job's log step takes turns with them at the log file lock.
        if (logPassOnly && activeOp.Type != OperationType.LogProcessing) return null;

        // These jobs share only the log files with a running log pass, and the log file lock orders
        // that, so they start at once and their log step waits for the datasource the batch is on.
        if (activeOp.Type == OperationType.LogProcessing
            && (RewritesAccessLog(newType) || newType is OperationType.LogRemoval or OperationType.EvictionScan))
        {
            return null;
        }

        var activeScope = DeriveScope(activeOp);
        var activeService = ServiceForScope(activeScope);
        var newService = ServiceForScope(newScope);

        // ---- 1. Global operations ----
        // Any new op is blocked by an active global; a new global blocks any active op.
        if (IsGlobal(activeOp.Type))
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: activeOp.Type == OperationType.DownloadHistoryUpgrade
                    ? "errors.conflict.downloadHistoryUpgradeActive"
                    : "errors.conflict.globalOperationActive",
                englishError: activeOp.Type == OperationType.DownloadHistoryUpgrade
                    || newType == OperationType.DownloadHistoryUpgrade
                        ? null
                        : $"Cannot start {newType}: a {activeOp.Type} operation is in progress.",
                context: new Dictionary<string, object?>
                {
                    ["activeType"] = activeOp.Type.ToString()
                });
        }

        if (IsGlobal(newType))
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.globalOperationActive",
                englishError: newType == OperationType.DownloadHistoryUpgrade
                    ? null
                    : $"Cannot start {newType}: another operation ({activeOp.Type}) is still running.",
                context: new Dictionary<string, object?>
                {
                    ["activeType"] = activeOp.Type.ToString()
                });
        }

        // A log run waits for a running global job like any other job; past that, every job that touches
        // the log files takes turns with a log pass on the log file lock, so only another log pass conflicts.
        if (newType == OperationType.LogProcessing && activeOp.Type != OperationType.LogProcessing) return null;

        // A corruption scan may traverse the full cache tree and structurally inspect open files.
        // Serialize it with every cache-mutating removal in both directions. This conservative
        // rule also applies to repeated-MISS scans so queue behavior does not depend on metadata
        // that is unavailable in the conflict scope.
        if (newType == OperationType.CorruptionDetection && IsCacheMutatingRemoval(activeOp.Type))
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.overlappingEntity",
                englishError: $"Cannot start corruption detection: an active {activeOp.Type} is modifying cache files.",
                context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
        }

        if (activeOp.Type == OperationType.CorruptionDetection && IsCacheMutatingRemoval(newType))
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.overlappingEntity",
                englishError: $"Cannot start {newType}: corruption detection is inspecting cache files.",
                context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
        }

        // ---- 1a. Heavy data-pipeline ops run ONE at a time ----
        // The full-sweep data operations (log processing, log removal, game detection, the bulk
        // corruption scan, the cache file scan, and the eviction scan) each spawn a Rust worker
        // that hammers the disk and/or the database and streams high-volume SignalR progress.
        // Running several simultaneously races shared files (access.log, cache dirs) and floods
        // slow clients with progress events, so any two heavy ops conflict - the second one parks
        // in the operation queue (purple waiting card) instead of running alongside the first.
        // The log pass pairs that returned at the top are the exception.
        var newIsHeavy = IsHeavyDataOp(newType, newScope);
        var activeIsHeavy = IsHeavyDataOp(activeOp.Type, activeScope);
        if (newIsHeavy && activeIsHeavy)
        {
            // A live pass covers only the datasources with new log lines, so a request handed to it
            // as a duplicate would skip the rest; it gets the plain conflict and runs on its own.
            if (newType == activeOp.Type && newScope.Matches(activeScope) && !activeOp.LiveIngest)
            {
                // Identical request -> "duplicate" so the queue idempotently returns the
                // active op instead of parking a second copy.
                return BuildResponse(activeOp, activeScope,
                    stageKey: "errors.conflict.duplicate",
                    englishError: $"A {newType} operation for the same target is already in progress.",
                    context: new Dictionary<string, object?>
                    {
                        ["activeType"] = activeOp.Type.ToString(),
                        ["serviceName"] = newScope.Kind == "service" ? newScope.Key : null
                    });
            }

            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.heavyOperationActive",
                englishError: $"Cannot start {newType}: a {activeOp.Type} data operation is in progress.",
                context: new Dictionary<string, object?>
                {
                    ["activeType"] = activeOp.Type.ToString()
                });
        }

        // The unmapped removal deletes files that any other removal or per-entity count may be
        // walking. Without this rule the second job would start and wait on the cache lock with no
        // card naming its blocker. Two heavy jobs never reach it: section 1a answers them first.
        if (newType == OperationType.UnmappedFileRemoval
            && (IsCacheMutatingRemoval(activeOp.Type) || activeOp.Type == OperationType.CacheFileCount))
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.overlappingEntity",
                englishError: $"Cannot start {newType}: an active {activeOp.Type} is using cache files.",
                context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
        }

        if (activeOp.Type == OperationType.UnmappedFileRemoval
            && (IsCacheMutatingRemoval(newType) || newType == OperationType.CacheFileCount))
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.overlappingEntity",
                englishError: $"Cannot start {newType}: an unmapped file removal is deleting cache files.",
                context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
        }

        // A per-entity count holds the cache lock while walking the cache; parking a game,
        // service or log removal behind it shows a waiting card naming the count instead of
        // waiting silently on the lock. The unmapped count is bulk-scoped and holds no lock.
        if (activeOp.Type == OperationType.CacheFileCount
            && !IsFullScanCount(activeScope)
            && newType is OperationType.GameRemoval or OperationType.ServiceRemoval or OperationType.LogRemoval)
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.overlappingEntity",
                englishError: $"Cannot start {newType}: a cache file count is reading the cache.",
                context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
        }

        // ---- 1b. Log removal vs removals ----
        // Heavy×heavy pairings (including duplicates) are already handled by section 1a above, and
        // a new log pass returned at the top, so a log removal reaching this point faces only the
        // non-heavy ops. Of those, every REMOVAL type (game/service/corruption/eviction) also
        // rewrites access.log to prune the removed entity's lines - the same file the log removal
        // rewrites. Conflicting them sends the second op through the wait queue (purple waiting
        // card) instead of leaving it stuck at 0% with a running card and no explanation.
        // Read-only detections never conflict with the log pipeline.
        if (newType == OperationType.LogRemoval || newType == OperationType.LogProcessing)
        {
            if (RewritesAccessLog(activeOp.Type))
            {
                return BuildResponse(activeOp, activeScope,
                    stageKey: "errors.conflict.heavyOperationActive",
                    englishError: $"Cannot start {newType}: an active {activeOp.Type} is rewriting the access log.",
                    context: new Dictionary<string, object?>
                    {
                        ["activeType"] = activeOp.Type.ToString()
                    });
            }

            return null;
        }

        // Mirror: a log removal is active and the NEW op is a removal that would rewrite access.log
        // underneath it → BLOCK (waits). Against an active log pass those removals returned at the
        // top. A per-entity count shares the cache lock with an active log removal, so it waits too.
        // Anything else (scans/detections) → ALLOW.
        if (activeOp.Type == OperationType.LogRemoval || activeOp.Type == OperationType.LogProcessing)
        {
            if (RewritesAccessLog(newType))
            {
                return BuildResponse(activeOp, activeScope,
                    stageKey: "errors.conflict.heavyOperationActive",
                    englishError: $"Cannot start {newType}: an active {activeOp.Type} is using the access log.",
                    context: new Dictionary<string, object?>
                    {
                        ["activeType"] = activeOp.Type.ToString()
                    });
            }

            if (activeOp.Type == OperationType.LogRemoval
                && newType == OperationType.CacheFileCount
                && !IsFullScanCount(newScope))
            {
                return BuildResponse(activeOp, activeScope,
                    stageKey: "errors.conflict.overlappingEntity",
                    englishError: $"Cannot start {newType}: an active {activeOp.Type} is using the cache.",
                    context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
            }

            return null;
        }

        // ---- 1c. CacheSizeScan (cache file scan) ----
        // The cache file scan walks every cache file on disk (minutes-long du/find on network
        // filesystems) and then runs a deletion-speed calibration that hammers the cache disk.
        // Cache-mutating ops would race the walker and skew its results, and the eviction scan
        // is a second full-disk walk that should not run concurrently. Read-only detections are
        // tolerated (they were never blocked before and don't mutate cache files).
        // Global-operation pairings are already handled by section 1 above.
        if (newType == OperationType.CacheSizeScan)
        {
            if (activeOp.Type == OperationType.CacheSizeScan)
            {
                return BuildResponse(activeOp, activeScope,
                    stageKey: "errors.conflict.duplicate",
                    englishError: "A cache file scan is already running.",
                    context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
            }

            if (ConflictsWithCacheSizeScan(activeOp.Type))
            {
                return BuildResponse(activeOp, activeScope,
                    stageKey: "errors.conflict.overlappingEntity",
                    englishError: $"Cannot start cache file scan: an active {activeOp.Type} is touching the cache.",
                    context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
            }

            return null; // tolerate detections / mappings / imports
        }

        if (activeOp.Type == OperationType.CacheSizeScan)
        {
            if (ConflictsWithCacheSizeScan(newType))
            {
                return BuildResponse(activeOp, activeScope,
                    stageKey: "errors.conflict.cacheFileScanActive",
                    englishError: $"Cannot start {newType}: a cache file scan is in progress.",
                    context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
            }

            return null;
        }

        // ---- 2. Scan × Scan / Scan × matching-removal rules ----
        // Duplicate scans always block. CorruptionDetection × cache removal was handled above.
        // Duplicate scans always block.
        if (newType == OperationType.GameDetection && activeOp.Type == OperationType.GameDetection)
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.duplicate",
                englishError: "Game detection is already running.",
                context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
        }

        if (newType == OperationType.CorruptionDetection && activeOp.Type == OperationType.CorruptionDetection)
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.duplicate",
                englishError: "Corruption detection is already running.",
                context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
        }

        // Detection un-evicts rows whose files came back, and an eviction removal's log step purges
        // the log lines of the rows it read as evicted, so a row un-evicted in between is kept while
        // its log lines are gone.
        if ((newType == OperationType.GameDetection && activeOp.Type == OperationType.EvictionRemoval) ||
            (newType == OperationType.EvictionRemoval && activeOp.Type == OperationType.GameDetection))
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.overlappingEntity",
                englishError: $"Cannot start {newType}: an active {activeOp.Type} is changing which downloads are evicted.",
                context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
        }

        // Detection writes back every game and service its cache walk found, so a removal that
        // deletes a detection row while one runs has that row restored with the removed sizes. An
        // eviction scan runs a full detection before its own walk, so it waits the same way.
        if (((newType is OperationType.GameDetection or OperationType.EvictionScan)
                && (activeOp.Type is OperationType.GameRemoval or OperationType.ServiceRemoval)) ||
            ((newType is OperationType.GameRemoval or OperationType.ServiceRemoval)
                && (activeOp.Type is OperationType.GameDetection or OperationType.EvictionScan)))
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.overlappingEntity",
                englishError: $"Cannot start {newType}: an active {activeOp.Type} is changing the detected games.",
                context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
        }

        // Other GameDetection/CorruptionDetection pairings remain compatible.
        if (newType == OperationType.GameDetection || newType == OperationType.CorruptionDetection)
        {
            return null;
        }

        if (activeOp.Type == OperationType.GameDetection || activeOp.Type == OperationType.CorruptionDetection)
        {
            return null;
        }

        // EvictionScan × EvictionRemoval (either direction) → BLOCK. Scan × unrelated removal → ALLOW.
        if (newType == OperationType.EvictionScan)
        {
            if (activeOp.Type == OperationType.EvictionScan)
            {
                return BuildResponse(activeOp, activeScope,
                    stageKey: "errors.conflict.duplicate",
                    englishError: "Eviction scan is already running.",
                    context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
            }

            if (activeOp.Type == OperationType.EvictionRemoval)
            {
                return BuildResponse(activeOp, activeScope,
                    stageKey: "errors.conflict.overlappingEntity",
                    englishError: "Cannot run eviction scan while an eviction removal is in progress.",
                    context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
            }

            return null; // EvictionScan tolerates unrelated removals
        }

        if (activeOp.Type == OperationType.EvictionScan)
        {
            if (newType == OperationType.EvictionRemoval)
            {
                return BuildResponse(activeOp, activeScope,
                    stageKey: "errors.conflict.overlappingEntity",
                    englishError: "Cannot start eviction removal while an eviction scan is running.",
                    context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
            }

            return null; // Removals tolerate an active eviction scan
        }

        // ---- 3. Entity-level / service-level conflicts between removal types ----
        // By this point both newType and activeOp.Type are one of:
        // GameRemoval, ServiceRemoval, CorruptionRemoval, EvictionRemoval.

        // Same type + same scope → duplicate BLOCK.
        if (newType == activeOp.Type && newScope.Matches(activeScope))
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.duplicate",
                englishError: $"A {newType} operation for the same target is already in progress.",
                context: new Dictionary<string, object?>
                {
                    ["activeType"] = activeOp.Type.ToString(),
                    ["serviceName"] = newScope.Kind == "service" ? newScope.Key : null,
                    ["gameName"] = GetGameName(activeOp)
                });
        }

        // Bulk EvictionRemoval is global - covers everything.
        if (activeOp.Type == OperationType.EvictionRemoval && activeScope.Kind == "bulk")
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.bulkActive",
                englishError: "A bulk eviction removal is in progress.",
                context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
        }

        if (newType == OperationType.EvictionRemoval && newScope.Kind == "bulk")
        {
            // Any active removal blocks a new bulk eviction (bulk needs exclusive eviction write).
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.overlappingEntity",
                englishError: $"Cannot start bulk eviction removal: an active {activeOp.Type} is still running.",
                context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
        }

        // Same type + different scope (both entity-scoped) → ALLOW.
        // Covered types where same-type-different-scope is disjoint:
        //   GameRemoval vs GameRemoval (different entities)
        //   ServiceRemoval vs ServiceRemoval (different services)
        //   CorruptionRemoval vs CorruptionRemoval (different services)
        //   EvictionRemoval vs EvictionRemoval (different per-entity scopes)
        // The cross-type service-covers logic below handles supersets.

        // Service-scoped cross-type overlap on the SAME service → BLOCK.
        // This catches the service-wide pairs the entity-cover logic below does not:
        //   ServiceRemoval  vs CorruptionRemoval
        //   ServiceRemoval  vs EvictionRemoval(scope=service)
        //   CorruptionRemoval vs EvictionRemoval(scope=service)
        if (newScope.Kind == "service" && activeScope.Kind == "service" &&
            string.Equals(
                BannerSource.CacheServiceFamily(newScope.Key),
                BannerSource.CacheServiceFamily(activeScope.Key),
                StringComparison.Ordinal))
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.serviceWideActive",
                englishError: $"A service-wide {activeOp.Type} for '{activeScope.Key}' is in progress.",
                context: new Dictionary<string, object?>
                {
                    ["activeType"] = activeOp.Type.ToString(),
                    ["serviceName"] = activeScope.Key
                });
        }

        // Service-level covers entity-level (same service on both sides).
        // ServiceRemoval/EvictionRemoval(service)/CorruptionRemoval for service S
        // cover GameRemoval/EvictionRemoval(entity) targeting that same service.
        if (activeScope.Kind == "service" && activeScope.Covers(newScope, newService))
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.serviceWideActive",
                englishError: $"A service-wide {activeOp.Type} for '{activeScope.Key}' is in progress.",
                context: new Dictionary<string, object?>
                {
                    ["activeType"] = activeOp.Type.ToString(),
                    ["serviceName"] = activeScope.Key
                });
        }

        // Reverse: new service-scoped removal covers an active entity-level op in the same service.
        if (newScope.Kind == "service" && newScope.Covers(activeScope, activeService))
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.overlappingEntity",
                englishError: $"Cannot start service-wide {newType} for '{newScope.Key}': an active {activeOp.Type} targets the same service.",
                context: new Dictionary<string, object?>
                {
                    ["activeType"] = activeOp.Type.ToString(),
                    ["serviceName"] = newScope.Key
                });
        }

        // EvictionRemoval service-wide covers GameRemoval entity belonging to that service (and vice versa).
        // Same-service service-scoped cross-type conflicts are handled by the explicit service/service
        // block above; Covers() is only for service ↔ entity relationships.

        // GameRemoval steam:X ↔ EvictionRemoval scope=steam key=X (same entity) is already caught
        // by the same-type-same-scope check IF we compare scopes. But here the TYPES differ - we
        // need to match scopes across GameRemoval and EvictionRemoval when both are entity-scoped.
        if (IsEntityScoped(newScope) && IsEntityScoped(activeScope) && newScope.Matches(activeScope))
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.overlappingEntity",
                englishError: $"Cannot start {newType}: an active {activeOp.Type} targets the same entity.",
                context: new Dictionary<string, object?>
                {
                    ["activeType"] = activeOp.Type.ToString(),
                    ["gameName"] = GetGameName(activeOp)
                });
        }

        // Per-entity counts and cache-lock removals serialize on the cache lock, so a second one
        // queues instead of starting and waiting silently at 0%. Bulk counts take no lock.
        if (UsesCacheLock(newType, newScope) && UsesCacheLock(activeOp.Type, activeScope))
        {
            return BuildResponse(activeOp, activeScope,
                stageKey: "errors.conflict.overlappingEntity",
                englishError: $"Cannot start {newType}: an active {activeOp.Type} is using the cache.",
                context: new Dictionary<string, object?> { ["activeType"] = activeOp.Type.ToString() });
        }

        // CorruptionRemoval × GameRemoval / ServiceRemoval on same service → BLOCK.
        // Different services → ALLOW (fixes over-broad lock bug).
        if (newType == OperationType.CorruptionRemoval && activeOp.Type == OperationType.GameRemoval)
        {
            // CorruptionRemoval is service-scoped; GameRemoval's service derived from kind.
            if (newScope.Kind == "service" && activeService != null &&
                string.Equals(
                    BannerSource.CacheServiceFamily(newScope.Key),
                    BannerSource.CacheServiceFamily(activeService),
                    StringComparison.Ordinal))
            {
                return BuildResponse(activeOp, activeScope,
                    stageKey: "errors.conflict.overlappingEntity",
                    englishError: $"Cannot start corruption removal for '{newScope.Key}': a game removal in that service is in progress.",
                    context: new Dictionary<string, object?>
                    {
                        ["activeType"] = activeOp.Type.ToString(),
                        ["serviceName"] = newScope.Key
                    });
            }
        }

        if (newType == OperationType.GameRemoval && activeOp.Type == OperationType.CorruptionRemoval)
        {
            if (activeScope.Kind == "service" && newService != null &&
                string.Equals(
                    BannerSource.CacheServiceFamily(activeScope.Key),
                    BannerSource.CacheServiceFamily(newService),
                    StringComparison.Ordinal))
            {
                return BuildResponse(activeOp, activeScope,
                    stageKey: "errors.conflict.serviceWideActive",
                    englishError: $"A corruption removal is in progress for service '{activeScope.Key}'.",
                    context: new Dictionary<string, object?>
                    {
                        ["activeType"] = activeOp.Type.ToString(),
                        ["serviceName"] = activeScope.Key
                    });
            }
        }

        // All other combinations → ALLOW (disjoint).
        return null;
    }

    /// <summary>
    /// Derives a <see cref="ConflictScope"/> from an active op's metadata.
    /// Handles both <see cref="RemovalMetrics"/> (GameRemoval/ServiceRemoval/CorruptionRemoval)
    /// and <see cref="EvictionRemovalMetadata"/> (EvictionRemoval). Falls back to
    /// <see cref="ConflictScope.Bulk"/> for globals / unknown metadata.
    /// </summary>
    internal static ConflictScope DeriveScope(OperationInfo op)
    {
        switch (op.Metadata)
        {
            case RemovalMetrics m when !string.IsNullOrEmpty(m.EntityKey):
            {
                var kind = string.IsNullOrEmpty(m.EntityKind)
                    ? KindForType(op.Type)
                    : m.EntityKind!;
                return new ConflictScope(kind, m.EntityKey, m.FullScan);
            }

            case EvictionRemovalMetadata e:
                return ConflictScope.EvictionSelection(e);

            default:
                // No metadata (global scans / detections / cache-clear / db-reset) - treat as bulk.
                return ConflictScope.Bulk();
        }
    }

    /// <summary>
    /// Kind fallback for a RemovalMetrics with a missing EntityKind.
    /// ServiceRemoval + CorruptionRemoval both store the service name in EntityKey,
    /// so they fall under "service".
    /// </summary>
    private static string KindForType(OperationType type) => type switch
    {
        OperationType.ServiceRemoval => "service",
        OperationType.CorruptionRemoval => "service",
        OperationType.GameRemoval => "steam", // legacy rows pre-EntityKind default to steam (matches CacheController fallback)
        _ => "bulk"
    };

    /// <summary>
    /// Maps a game scope → the service name it belongs to, for the <c>Covers</c> check.
    /// ServiceRemoval svc="steam" covers GameRemoval steam:480 (service = "steam").
    /// ServiceRemoval svc="epicgames" covers GameRemoval epic:fn (service = "epicgames").
    /// Named (Blizzard/Riot) games encode their service in the Key prefix
    /// (<c>"{service}:{gameName}"</c>), so a ServiceRemoval svc="blizzard" covers
    /// a named GameRemoval named:"blizzard:Diablo".
    /// </summary>
    internal static string? ServiceForScope(ConflictScope scope) => scope.Kind switch
    {
        "steam" => "steam",
        "epic" => "epicgames",
        "named" => NamedScopeService(scope.Key),
        "service" => null,   // a service scope IS a service, not a member of one
        "bulk" => null,
        _ => null
    };

    /// <summary>
    /// Extracts the lowercased service name from a named scope Key (<c>"{service}:{gameName}"</c>).
    /// The service is the prefix up to the FIRST ':' (gameName may itself contain ':').
    /// </summary>
    private static string? NamedScopeService(string key)
    {
        var idx = key.IndexOf(':');
        return idx <= 0 ? null : key[..idx];
    }

    private static bool IsEntityScoped(ConflictScope scope) =>
        scope.Kind == "steam" || scope.Kind == "epic" || scope.Kind == "named";

    /// <summary>
    /// Removal types whose Rust workers ALSO rewrite access.log (pruning the removed entity's
    /// log lines), so they may not overlap the log pipeline (section 1b). Kept separate from
    /// IsHeavyDataOp: these stay concurrent with each other per the entity/service scope rules.
    /// </summary>
    private static bool RewritesAccessLog(OperationType type) =>
        type is OperationType.GameRemoval
            or OperationType.ServiceRemoval
            or OperationType.CorruptionRemoval
            or OperationType.EvictionRemoval;

    /// <summary>
    /// Full-sweep data operations that must run one at a time (section 1a). Each spawns a
    /// Rust worker over the whole log file / cache tree. CorruptionDetection and CacheFileCount are
    /// heavy only as a bulk scan (the unmapped count); the four per-entity counts stay light.
    /// Global operations are excluded only because section 1 blocks them earlier.
    /// Sibling lists: RepairBlocks, ConflictsWithCacheSizeScan, IsCacheMutatingRemoval, UsesCacheLock,
    /// CacheManagementService.ChangesCountedFiles, and OperationStateService.ScansCacheAtRepair / RemovesCacheFiles.
    /// </summary>
    private static bool IsHeavyDataOp(OperationType type, ConflictScope scope) => type switch
    {
        OperationType.LogProcessing => true,
        OperationType.LogRemoval => true,
        OperationType.GameDetection => true,
        OperationType.CacheSizeScan => true,
        OperationType.EvictionScan => true,
        OperationType.CorruptionDetection => scope.Kind == "bulk",
        OperationType.CacheFileCount => IsFullScanCount(scope),
        OperationType.UnmappedFileRemoval => true,
        _ => false
    };

    /// <summary>
    /// Operation types that may not overlap a CacheSizeScan (in either direction):
    /// everything that deletes cache files plus the eviction scan's full-disk walk.
    /// Global operations are excluded only because section 1 blocks them earlier.
    /// Sibling lists: RepairBlocks, IsHeavyDataOp, IsCacheMutatingRemoval, UsesCacheLock,
    /// CacheManagementService.ChangesCountedFiles, and OperationStateService.ScansCacheAtRepair / RemovesCacheFiles.
    /// </summary>
    private static bool ConflictsWithCacheSizeScan(OperationType type) =>
        type is OperationType.GameRemoval
            or OperationType.ServiceRemoval
            or OperationType.CorruptionRemoval
            or OperationType.EvictionRemoval
            or OperationType.EvictionScan;

    // Sibling cache-mutating OperationType lists: RepairBlocks, IsHeavyDataOp, ConflictsWithCacheSizeScan,
    // UsesCacheLock below; CacheManagementService.ChangesCountedFiles; OperationStateService.ScansCacheAtRepair /
    // RemovesCacheFiles.
    private static bool IsCacheMutatingRemoval(OperationType type) =>
        type is OperationType.GameRemoval
            or OperationType.ServiceRemoval
            or OperationType.CorruptionRemoval
            or OperationType.EvictionRemoval
            or OperationType.UnmappedFileRemoval;

    private static bool IsFullScanCount(ConflictScope scope) =>
        scope.Kind == "bulk" || scope.FullScan;

    // Operations that acquire CacheManagementService._cacheLock. Kept separate from IsCacheMutatingRemoval
    // (sibling lists: RepairBlocks, IsHeavyDataOp, ConflictsWithCacheSizeScan, IsCacheMutatingRemoval,
    // CacheManagementService.ChangesCountedFiles, OperationStateService.ScansCacheAtRepair / RemovesCacheFiles)
    // because CorruptionRemoval, EvictionRemoval, and UnmappedFileRemoval do not take _cacheLock, while
    // LogRemoval and non-full-scan CacheFileCount do.
    private static bool UsesCacheLock(OperationType type, ConflictScope scope) =>
        type is OperationType.GameRemoval or OperationType.ServiceRemoval or OperationType.LogRemoval
        || (type == OperationType.CacheFileCount && !IsFullScanCount(scope));

    internal static bool IsGlobal(OperationType type) =>
        type is OperationType.DatabaseReset
            or OperationType.CacheClearing
            or OperationType.DownloadHistoryUpgrade;

    private static string? GetGameName(OperationInfo op) => op.Metadata switch
    {
        RemovalMetrics m => m.EntityName,
        EvictionRemovalMetadata e => e.GameName,
        _ => null
    };

    internal static OperationConflictResponse BuildResponse(
        OperationInfo activeOp,
        ConflictScope activeScope,
        string stageKey,
        string? englishError,
        Dictionary<string, object?>? context)
    {
        return new OperationConflictResponse
        {
            Code = "OPERATION_CONFLICT",
            StageKey = stageKey,
            Error = englishError,
            ActiveOperationId = activeOp.Id,
            ActiveOperationType = activeOp.Type.ToString(),
            ActiveOperationScope = activeScope.Kind == "bulk" ? "bulk" : activeScope.ToTrackerKey(),
            Context = context
        };
    }
}
