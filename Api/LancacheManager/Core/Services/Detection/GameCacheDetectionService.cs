// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Hubs;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services;

/// <summary>
/// Service for running game cache detection as a background operation
/// </summary>
public partial class GameCacheDetectionService : IDisposable
{
    private readonly ILogger<GameCacheDetectionService> _logger;
    private readonly IPathResolver _pathResolver;
    private readonly OperationStateService _operationStateService;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly GameCacheDetectionDataService _detectionDataService;
    private readonly EvictedDetectionPreservationService _evictedDetectionPreservationService;
    private readonly UnknownGameResolutionService _unknownGameResolutionService;
    private readonly RustProcessHelper _rustProcessHelper;
    private readonly ISignalRNotificationService _notifications;
    private readonly DatasourceService _datasourceService;
    private readonly DatasourceCapabilityService _capabilityService;
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly CacheScanGate _cacheScanGate;
    private readonly IStateService _stateService;
    private readonly IOperationConflictChecker _conflictChecker;
    private readonly BattleNetMappingStartupResolveService _battleNetStartupPass;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private CancellationTokenSource? _cancellationTokenSource;
    private Guid? _currentTrackerOperationId;

    // The worker running the current detection and the operation it completes. A new start asks
    // this, not the detection's age, whether an active detection still has a worker behind it.
    private (Guid OperationId, Task Worker)? _currentDetectionTask;

    // In-memory cache for detection response - avoids 10+ DB queries on every dashboard load.
    // Invalidated when detection scans, eviction scans, or game removals change the data.
    private DetectionOperationResponse? _cachedDetectionResponse;
    private readonly SemaphoreSlim _detectionCacheLock = new(1, 1);
    private Guid? _reusableFullDetectionId;
    private long _detectionRevision;
    private long _reusableRevision;

    private bool _disposed;

    /// <summary>
    /// Response DTO that preserves the JSON shape expected by the frontend.
    /// Built from OperationInfo + GameDetectionMetrics metadata.
    /// </summary>
    public class DetectionOperationResponse
    {
        public Guid OperationId { get; set; }
        public Guid? ParentOperationId { get; set; }
        public DateTime StartTime { get; set; }
        public OperationStatus Status { get; set; } = OperationStatus.Running;
        public string? Message { get; set; }
        public string? StatusMessage => Message; // Alias for frontend compatibility
        public double PercentComplete { get; set; }
        public DetectionScanType ScanType { get; set; } = DetectionScanType.Incremental;
        public List<GameCacheInfo>? Games { get; set; }
        public List<ServiceCacheInfo>? Services { get; set; }
        public int TotalGamesDetected { get; set; }
        public int TotalServicesDetected { get; set; }
        public string? Error { get; set; }

        /// <summary>
        /// i18n interpolation values for <see cref="Message"/> when it is a signalr stage key.
        /// </summary>
        public Dictionary<string, object?>? Context { get; set; }

        /// <summary>
        /// Persisted deduplicated on-disk totals from the last summary refresh.
        /// </summary>
        public IdentifiedCacheAggregate? DiskSummary { get; set; }

        /// <summary>
        /// UTC timestamp when <see cref="DiskSummary"/> was last computed.
        /// </summary>
        public DateTime? SummaryComputedAtUtc { get; set; }

        /// <summary>
        /// Per-service totals for cache files no detection row claims, from the last full scan.
        /// Null when the last scan was incremental, which measures no cache index.
        /// </summary>
        public List<UnmappedService>? UnmappedServices { get; set; }
    }

    public GameCacheDetectionService(
        ILogger<GameCacheDetectionService> logger,
        IPathResolver pathResolver,
        OperationStateService operationStateService,
        IDbContextFactory<AppDbContext> dbContextFactory,
        GameCacheDetectionDataService detectionDataService,
        EvictedDetectionPreservationService evictedDetectionPreservationService,
        UnknownGameResolutionService unknownGameResolutionService,
        RustProcessHelper rustProcessHelper,
        ISignalRNotificationService notifications,
        DatasourceService datasourceService,
        DatasourceCapabilityService capabilityService,
        IUnifiedOperationTracker operationTracker,
        CacheScanGate cacheScanGate,
        IStateService stateService,
        IOperationConflictChecker conflictChecker,
        BattleNetMappingStartupResolveService battleNetStartupPass)
    {
        _logger = logger;
        _pathResolver = pathResolver;
        _operationStateService = operationStateService;
        _dbContextFactory = dbContextFactory;
        _detectionDataService = detectionDataService;
        _evictedDetectionPreservationService = evictedDetectionPreservationService;
        _unknownGameResolutionService = unknownGameResolutionService;
        _rustProcessHelper = rustProcessHelper;
        _notifications = notifications;
        _datasourceService = datasourceService;
        _capabilityService = capabilityService;
        _operationTracker = operationTracker;
        _cacheScanGate = cacheScanGate;
        _stateService = stateService;
        _conflictChecker = conflictChecker;
        _battleNetStartupPass = battleNetStartupPass;

        _logger.LogInformation("GameCacheDetectionService initialized with {Count} datasource(s)", _datasourceService.DatasourceCount);
    }

    public async Task<Guid?> StartDetectionAsync(RunNotice notice, bool incremental = true, Guid? parentOperationId = null)
    {
        // Game detection derives logical objects from cache keys, so ambiguous datasource
        // evidence must be rejected even when this service is called without a controller.
        // The caller awaits this before any background work starts, so the refusal is answered
        // as the same 400 the controller's own gate returns for this condition.
        // Asked before the capability check below, which enumerates log directories for a run
        // that is already refused. This is also the check a waiting run reaches at promotion,
        // because the parked delegate calls this method.
        if (_cacheScanGate.CheckDownloadRefusal() is { } downloadRefusal)
        {
            throw downloadRefusal;
        }

        string? capabilityDenial = await _capabilityService.CheckAllCanMapLogicalObjectsAsync();
        if (capabilityDenial != null)
        {
            throw new ValidationException(capabilityDenial) { StageKey = "errors.corruption.keySchemeUnavailable" };
        }

        await _startLock.WaitAsync();
        try
        {
            // Clean up detections nothing will ever finish: one with no worker recorded for it (it was
            // registered, then its start threw before the worker began) or whose worker has ended
            // without completing it. A detection whose worker still runs is left alone however long
            // it takes. Each stale op's terminal is fired below via CompleteOperation, which runs THAT
            // op's own onTerminalEmit closure; the tracker draws it from the stale run's own notice.
            var staleOperations = _operationTracker.GetActiveOperations(OperationType.GameDetection)
                .Where(op => _currentDetectionTask is not { } worker || worker.OperationId != op.Id || worker.Worker.IsCompleted)
                .ToList();
            foreach (var stale in staleOperations)
            {
                _logger.LogWarning("Cleaning up stale operation {OperationId} that started at {StartTime}", stale.Id, stale.StartedAt);
                if (_operationStateService.OwnsRepair(stale.Id))
                {
                    await _operationStateService.FinishRepairAsync(
                        stale.Id,
                        success: false,
                        canceled: false,
                        error: "signalr.gameDetect.staleCleanedUp");
                }
                _operationTracker.CompleteOperation(stale.Id, success: false, error: "signalr.gameDetect.staleCleanedUp");
            }

            // Check if there's already an active detection
            var activeOp = _operationTracker.GetActiveOperations(OperationType.GameDetection).FirstOrDefault();
            if (activeOp != null)
            {
                _logger.LogWarning("[GameDetection] Detection already in progress: {OperationId}", activeOp.Id);
                return null; // Return null to indicate operation already running
            }

            // Create a new cancellation token source
            // Note: Don't cancel/dispose old one here - it may have been disposed by CompleteOperation
            _cancellationTokenSource = new CancellationTokenSource();
            var cancellationToken = _cancellationTokenSource.Token;

            var scanType = incremental ? DetectionScanType.Incremental : DetectionScanType.Full;
            var stageKeyStarting = incremental
                ? "signalr.gameDetect.starting.incremental"
                : "signalr.gameDetect.starting.full";

            // Register with unified operation tracker for centralized cancellation
            var metadata = new GameDetectionMetrics
            {
                ScanType = scanType,
                Notice = notice,
                ParentOperationId = parentOperationId,
                StartTime = DateTime.UtcNow
            };
            var registeredId = default(Guid);
            lock (_startLock)
            {
                registeredId = _operationTracker.RegisterOperation(
                    OperationType.GameDetection,
                    "Game Detection",
                    _cancellationTokenSource,
                    metadata,
                    onTerminalCleanup: () =>
                    {
                        lock (_startLock)
                        {
                            if (_currentTrackerOperationId == registeredId) _currentTrackerOperationId = null;
                        }
                    },
                    // The finished metrics reach the run as a copy in FinalizeDetectionAsync's onCompleting, so the emit
                    // reads the run's metadata when it fires, not the object registered here.
                    onTerminalEmit: info => EmitTerminalAsync(registeredId, info,
                        (GameDetectionMetrics)_operationTracker.GetOperation(registeredId)!.Metadata!),
                    parentOperationId: parentOperationId,
                    startedAt: metadata.StartTime,
                    notice: notice,
                    ownerCompletes: true,
                    detectionScanType: scanType);
                _currentTrackerOperationId = registeredId;
            }
            var operationId = registeredId;
            // The start gate above reads only the tracker, which a force stop clears at once while this code (the
            // repair save, the Started send, then the worker) still runs. The hold keeps every conflict check seeing
            // this detection from its registration until that code ends, so a request made meanwhile waits on a card.
            var hold = _conflictChecker.HoldRun(OperationType.GameDetection, [ConflictScope.Bulk()], () => operationId);
            try
            {
                cancellationToken.Register(() => notice.Cancel(_operationTracker, operationId));
                notice.Attach(_operationTracker, operationId);

                try
                {
                    await _operationStateService.PrepareRepairAsync(
                        new OperationRepair
                        {
                            Id = operationId,
                            Type = OperationType.GameDetection,
                            Name = "Game Detection",
                            StartedAt = metadata.StartTime,
                            Notice = notice,
                            GameDetection = SnapshotDetectionMetrics(metadata)
                        },
                        CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _operationTracker.CompleteOperation(operationId, success: false, error: "signalr.gameDetect.error.fatal",
                        onCompleting: operation => operation.FailureReason = new RunWarning("signalr.gameDetect.error.fatal",
                            new Dictionary<string, object?> { ["errorDetail"] = ex.Message }));
                    throw;
                }

                // Set initial progress message
                _operationTracker.UpdateProgress(operationId, 0, stageKeyStarting);

                // Send SignalR notification that detection started. Awaited (not fire-and-forget) so the
                // Started event is on the wire before any progress tick can be emitted by the background
                // run below, which prevents a progress event racing ahead of the card's creation.
                try
                {
                    await _notifications.NotifyAllAsync(SignalREvents.GameDetectionStarted, new
                    {
                        OperationId = operationId,
                        ParentOperationId = parentOperationId,
                        StageKey = stageKeyStarting,
                        scanType,
                        timestamp = DateTime.UtcNow
                    });
                }
                catch (Exception ex)
                {
                    // The saved repair keeps the same failure as the run, so a restart restores its detail too.
                    var failureReason = new RunWarning("signalr.gameDetect.error.fatal",
                        new Dictionary<string, object?> { ["errorDetail"] = ex.Message });
                    await _operationStateService.FinishRepairAsync(
                        operationId,
                        success: false,
                        canceled: false,
                        error: "signalr.gameDetect.error.fatal",
                        update: repair => repair.FailureReason = failureReason);
                    _operationTracker.CompleteOperation(operationId, success: false, error: "signalr.gameDetect.error.fatal",
                        onCompleting: operation => operation.FailureReason = failureReason);
                    throw;
                }

                // Start detection in background with cancellation token; the worker releases the hold when it ends.
                _currentDetectionTask = (operationId, Task.Run(
                    async () =>
                    {
                        try
                        {
                            // Every scan passes here, so one asked at boot reads the Blizzard downloads the
                            // start-up naming pass names, and the request that started it is not held.
                            await _battleNetStartupPass.WaitForFirstPassAsync(cancellationToken);
                            await RunDetectionAsync(
                                operationId,
                                incremental,
                                cancellationToken);
                        }
                        finally
                        {
                            hold.Dispose();
                        }
                    },
                    CancellationToken.None));
            }
            catch
            {
                // A start that threw launched no worker, so nothing else releases the hold.
                hold.Dispose();
                throw;
            }

            return operationId;
        }
        finally
        {
            _startLock.Release();
        }
    }

    /// <summary>
    /// Check if unknown depot IDs now have mappings available in SteamDepotMappings
    /// Returns the count of unknown depot IDs that now have mappings.
    /// On failure (logged as a warning), returns (0, 0) - indistinguishable from "no unknowns
    /// found"; this is a best-effort pre-check, not a required value, so the caller proceeds
    /// with a normal scan either way.
    /// </summary>
    private async Task<(int totalUnknowns, int nowMapped)> CountMappedDepotsAsync()
    {
        try
        {
            await using var dbContext = await _dbContextFactory.CreateDbContextAsync();

            // Get unknown games from cache (depot IDs stored as steam_app_id for unknowns)
            var unknownGames = await GetUnknownGamesCachedAsync(dbContext);

            if (unknownGames.Count == 0)
            {
                return (0, 0);
            }

            var unknownDepotIds = unknownGames
                .Select(g => g.SteamAppId) // For unknown games, depot ID is stored as steam_app_id
                .ToHashSet();

            // Check how many of these depot IDs now have mappings in SteamDepotMappings.
            // IsOwner matches what the scan itself accepts: the Rust game query only names a depot
            // from a row carrying IsOwner = true. Counting reference rows here reports mappings the
            // rescan cannot use, and the same unknown depots then invalidate the cache on every run.
            var mappedCount = await dbContext.SteamDepotMappings
                .Where(m => unknownDepotIds.Contains(m.DepotId) && m.IsOwner)
                .Select(m => m.DepotId)
                .Distinct()
                .CountAsync();

            return (unknownGames.Count, mappedCount);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[GameDetection] Failed to check unknown depots for mappings");
            return (0, 0);
        }
    }

    /// <summary>
    /// Smart pre-check: when a depot mapping arrived for an unknown game in the cache, names that game
    /// before the scan reads the stored rows, so the scan skips it instead of storing its size twice.
    /// On failure (logged as a warning), returns false and the scan proceeds normally - this is a
    /// best-effort optimization, not a required step.
    /// </summary>
    private async Task<bool> PreCheckMappingsAsync(
        Func<string, int, Task> reportProgress,
        Action namingStarts,
        CancellationToken cancellationToken)
    {
        try
        {
            var (totalUnknowns, nowMapped) = await CountMappedDepotsAsync();

            if (nowMapped > 0)
            {
                _logger.LogInformation("[GameDetection] Found {UnknownCount} unknown games in cache, {MappedCount} now have depot mappings available",
                    totalUnknowns, nowMapped);
                await reportProgress("signalr.gameDetect.mappingsFound", nowMapped);

                namingStarts();
                await ResolveUnknownGamesForScanAsync(cancellationToken);

                await reportProgress("signalr.gameDetect.rescanningWithMappings", nowMapped);
                return true;
            }
            else if (totalUnknowns > 0)
            {
                _logger.LogInformation("[GameDetection] Found {UnknownCount} unknown games but no new depot mappings available - proceeding with scan",
                    totalUnknowns);
            }

            return false;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "[GameDetection] Pre-check mapping failed, continuing with scan anyway");
            return false;
        }
    }

    private async Task RunDetectionAsync(
        Guid operationId,
        bool incremental,
        CancellationToken cancellationToken = default)
    {
        var trackerOp = _operationTracker.GetOperation(operationId);
        if (trackerOp == null || trackerOp.Status.IsTerminal())
        {
            return;
        }
        var parentOperationId = trackerOp.ParentOperationId;

        string? excludedIdsPath = null;
        List<GameCacheInfo>? existingGames = null;
        var outputJsonFiles = new List<string>();
        string? progressFilePath = null;
        var aggregatedGames = new List<GameCacheInfo>();
        var aggregatedServices = new List<ServiceCacheInfo>();
        var saveStarted = false;
        bool detectorStarted = false;
        // Set before the pre-check names stored depots, because a cancel during the naming throws.
        bool storedDepotsNamed = false;

        // Highest percent emitted so far this run. Every emission (Rust scan tick and the phase
        // milestones below) is raised to this floor so the bar never regresses, a backstop on top of
        // the global-denominator scan mapping.
        double highestEmittedPercent = 0;
        double ClampMonotonic(double percent)
        {
            if (percent > highestEmittedPercent)
            {
                highestEmittedPercent = percent;
            }
            return highestEmittedPercent;
        }

        // Helper to send progress notification
        async Task SendProgressAsync(string stageKey, int gamesDetected = 0, int servicesDetected = 0, double progressPercent = 0, Dictionary<string, object?>? context = null)
        {
            progressPercent = ClampMonotonic(progressPercent);
            var accepted = false;
            context = context == null ? null : new Dictionary<string, object?>(context);
            _operationTracker.UpdateProgress(operationId, progressPercent, stageKey, onProgress: operation =>
            {
                var metrics = (GameDetectionMetrics)operation.Metadata!;
                metrics.CurrentContext = context;
                metrics.WalkCount = null;
                accepted = true;
            });
            if (!accepted) return;
            await _notifications.NotifyAllAsync(SignalREvents.GameDetectionProgress, new
            {
                OperationId = operationId,
                ParentOperationId = parentOperationId,
                PercentComplete = progressPercent,
                Status = OperationStatus.Running,
                StageKey = stageKey,
                Context = context,
                gamesDetected,
                servicesDetected
            });
        }

        try
        {
            _logger.LogInformation("[GameDetection] Starting detection for operation {OperationId} (incremental={Incremental})", operationId, incremental);

            // Check for cancellation at start
            cancellationToken.ThrowIfCancellationRequested();

            // Queue promotion and worker scheduling can delay execution after the start-time
            // check, so refresh the evidence before any cache-key-dependent processing launches.
            string? executionDenial = await _capabilityService.CheckAllCanMapLogicalObjectsAsync(cancellationToken);
            if (executionDenial != null)
            {
                throw new ValidationException(executionDenial) { StageKey = "errors.corruption.keySchemeUnavailable" };
            }

            // Started before the first write: the mapping pre-check names cached detections
            // and the walk un-evicts downloads. A repair that blocks this run finishes first; a repair
            // that starts later waits for this run.
            await _operationStateService.StartWorkAsync(
                operationId,
                datasource: null,
                cancellationToken);

            // Smart pre-check: on an incremental scan, name the unknown games whose mapping has arrived first
            if (incremental)
            {
                await PreCheckMappingsAsync(
                    (stageKey, count) => SendProgressAsync(stageKey, context: new() { ["count"] = count }),
                    () => storedDepotsNamed = true,
                    cancellationToken);
            }

            var operationsDir = _pathResolver.GetOperationsDirectory();
            var rustBinaryPath = _pathResolver.GetRustGameDetectorPath();

            _rustProcessHelper.EnsureBinaryExists(rustBinaryPath, "Game cache detector");

            // Get all datasources
            var datasources = _datasourceService.GetDatasources();
            _logger.LogInformation("[GameDetection] Scanning {Count} datasource(s)", datasources.Count);

            // Prepare excluded IDs for incremental scans
            List<ServiceCacheInfo>? existingServices = null;
            if (incremental)
            {
                // Load existing games and services from database
                await using (var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken))
                {
                    // Evicted rows stay out: saving one again would clear its mark on its old file count,
                    // and the scan has to look for its files to know whether it is cached again.
                    var cachedGames = await dbContext.CachedGameDetections
                        .Where(g => !g.IsEvicted)
                        .AsNoTracking()
                        .ToListAsync(cancellationToken);
                    if (cachedGames.Count > 0)
                    {
                        // Convert database records to GameCacheInfo
                        existingGames = cachedGames.Select(_detectionDataService.ToGameCacheInfo).ToList();
                        var excludedGameIds = existingGames.Select(g => g.SteamAppId).ToList();

                        excludedIdsPath = Path.Combine(operationsDir, $"excluded_game_ids_{operationId}.json");
                        var excludedIdsJson = JsonSerializer.Serialize(excludedGameIds);
                        File.WriteAllText(excludedIdsPath, excludedIdsJson);

                        _logger.LogInformation("[GameDetection] Incremental scan: excluding {ExcludedCount} already-detected games", excludedGameIds.Count);
                    }
                    else
                    {
                        _logger.LogInformation("[GameDetection] No cached results found, performing full scan");
                    }

                    // Load existing services for incremental mode (we skip service scanning in incremental mode)
                    var cachedServices = await dbContext.CachedServiceDetections
                        .AsNoTracking()
                        .ToListAsync(cancellationToken);
                    if (cachedServices.Count > 0)
                    {
                        existingServices = cachedServices.Select(_detectionDataService.ToServiceCacheInfo).ToList();
                        _logger.LogInformation("[GameDetection] Incremental scan: preserving {ServiceCount} existing services", existingServices.Count);
                    }
                }
            }
            else
            {
                _logger.LogInformation("[GameDetection] Force refresh: performing full scan");
            }

            // Check for cancellation before scanning
            cancellationToken.ThrowIfCancellationRequested();

            // Incremental refreshes (for example after Steam/Epic mapping updates) preserve the
            // existing service rows. Skip Rust's service scan when we already loaded those rows
            // to avoid reprocessing large non-game service buckets that the caller will ignore.
            var skipServiceScan = incremental && existingServices is { Count: > 0 };

            // Aggregate results from all datasources.
            // Games are deduplicated by IDENTITY, not by SteamAppId alone: Steam games use SteamAppId,
            // Epic games use EpicAppId, and named (Blizzard/Riot) games use (Service, GameName) because
            // they ALL share SteamAppId=0. Keying on SteamAppId alone collapsed every named game into a
            // single row. This identity mirrors SaveGamesAsync's persistence buckets exactly.
            var gameIdentityMap = new Dictionary<string, GameCacheInfo>(StringComparer.Ordinal); // identity -> aggregated game
            var serviceNameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // Track unique services

            // Stays null until a report actually carries the section, so an incremental scan
            // persists "not measured" rather than an empty bucket the panel would read as zero.
            Dictionary<string, UnmappedService>? unmappedByService = null;

            // Full-scan reports that indexed zero cache files prove nothing about the disk
            // (wrong mount or path); count them so an all-empty scan can refuse to replace a
            // non-empty snapshot instead of silently wiping it.
            var fullScanReports = 0;
            int emptyIndexFullScanReports = 0;
            var emptyDatasources = new List<ResolvedDatasource>();
            long unreadableCacheItems = 0;
            // The walk totals of the datasources already scanned, so a later walk's live count
            // continues from them instead of starting again at zero.
            long earlierWalkFiles = 0;
            long earlierWalkBytes = 0;

            // Each datasource is scanned by its own process, which sizes only the files under the
            // root it was given, and the per-identity merge below ADDS those figures. Two
            // datasources configured with the same root would therefore report its bytes twice, so
            // the second one is skipped. Compared as configured, with no path normalization: two
            // spellings of one directory still read as two roots.
            var firstDatasourceByCachePath = new Dictionary<string, string>(StringComparer.Ordinal);

            // Scan each datasource
            var datasourceIndex = 0;
            progressFilePath = Path.Combine(operationsDir, $"game_detection_progress_{operationId}.json");
            foreach (var datasource in datasources)
            {
                // Check for cancellation before each datasource
                cancellationToken.ThrowIfCancellationRequested();

                var cachePath = datasource.CachePath;
                if (firstDatasourceByCachePath.TryGetValue(cachePath, out var firstDatasourceName))
                {
                    _logger.LogWarning(
                        "[GameDetection] Skipping datasource '{DatasourceName}': cache path {CachePath} was already scanned for datasource '{FirstDatasourceName}'",
                        datasource.Name,
                        cachePath,
                        firstDatasourceName);

                    // The progress band below divides 30-70% by datasources.Count, which counts
                    // the skipped ones too. Leaving the index behind would stop the bar short of
                    // 70% by one datasource's worth for the rest of the scan.
                    datasourceIndex++;
                    continue;
                }

                firstDatasourceByCachePath[cachePath] = datasource.Name;

                var outputJson = Path.Combine(operationsDir, $"game_detection_{operationId}_{datasource.Name}.json");
                outputJsonFiles.Add(outputJson);

                _logger.LogInformation("[GameDetection] Scanning datasource '{DatasourceName}': {CachePath}", datasource.Name, cachePath);

                // Calculate progress base for this datasource (used for game processing progress later)
                // Note: We don't send progress here - the Rust process will send accurate live progress
                var progressBase = 30 + (40.0 * datasourceIndex / datasources.Count);

                // Build arguments
                // Add --incremental flag for quick scans to skip the expensive cache directory scan
                var incrementalFlag = incremental ? " --incremental" : "";
                var skipServiceScanFlag = skipServiceScan ? " --skip-service-scan" : "";
                var keyScheme = _capabilityService.GetKeySchemeWireValue(datasource);
                // --progress (distinct from --progress-file) enables cache_game_detect.rs's live
                // stdout progress events, which the hybrid callback below waits on; without it
                // ProgressReporter.is_enabled() is false and no events flow.
                string arguments = !string.IsNullOrEmpty(excludedIdsPath)
                    ? $"\"{cachePath}\" \"{outputJson}\" \"{excludedIdsPath}\"{incrementalFlag}{skipServiceScanFlag} --progress-file \"{progressFilePath}\" --progress --key-scheme {keyScheme}{RustProcessHelper.SliceSizeFlag(_stateService.GetCacheSliceSizeBytes())}"
                    : $"\"{cachePath}\" \"{outputJson}\"{incrementalFlag}{skipServiceScanFlag} --progress-file \"{progressFilePath}\" --progress --key-scheme {keyScheme}{RustProcessHelper.SliceSizeFlag(_stateService.GetCacheSliceSizeBytes())}";

                var startInfo = _rustProcessHelper.CreateProcessStartInfo(rustBinaryPath, arguments);
                detectorStarted = true;

                // cache_game_detect.rs emits genuine per-tick percent/context data over stdout
                // (confirmed by reading the binary directly), so each live stdout event now
                // triggers exactly one authoritative progress-file read in place of the old
                // Task.Delay(500)-based poll loop. The callback body below (tracker update +
                // SignalR notify) is unchanged from the previous poll-loop version.
                var lastProgressEmitTicks = long.MinValue;
                string? lastProgressStageKey = null;
                var result = await _rustProcessHelper.ExecuteTrackedProcessWithProgressEventsAsync(
                    startInfo,
                    operationId,
                    async _ =>
                    {
                        var progress = await _rustProcessHelper.ReadProgressFileAsync<GameDetectionProgressData>(progressFilePath);
                        if (progress == null)
                        {
                            return;
                        }

                        // Map this datasource's Rust progress into its slice of the global 1-30
                        // scanning band, then clamp to the running max so percent stays monotonic
                        // across datasources (a fresh Rust process restarts its own count at 0).
                        var scaledPercent = ClampMonotonic(
                            MapDatasourceScanPercent(progress.PercentComplete, datasourceIndex, datasources.Count));
                        var accepted = false;
                        var progressContext = AddEarlierDatasourceWalks(
                            progress.Context == null ? null : new Dictionary<string, object?>(progress.Context),
                            earlierWalkFiles,
                            earlierWalkBytes,
                            out CacheWalkCount? walkCount);
                        _operationTracker.UpdateProgress(operationId, scaledPercent, progress.StageKey ?? string.Empty, onProgress: operation =>
                        {
                            var metrics = (GameDetectionMetrics)operation.Metadata!;
                            metrics.CurrentContext = progressContext;
                            metrics.WalkCount = walkCount;
                            accepted = true;
                        });
                        if (!accepted) return;

                        // Gate the broadcast (the tracker updates above stay per-tick for recovery
                        // accuracy): rust can tick many times per second and every emit re-renders
                        // every connected client. Emit on stage change or at most every 250ms; the
                        // GameDetectionComplete event carries the final state, never a gated tick.
                        var nowTicks = Environment.TickCount64;
                        if (progress.StageKey == lastProgressStageKey &&
                            nowTicks - lastProgressEmitTicks < RustProcessHelper.ProgressEmitMinIntervalMs)
                        {
                            return;
                        }
                        lastProgressStageKey = progress.StageKey;
                        lastProgressEmitTicks = nowTicks;

                        // Send SignalR notification for live updates.
                        // gamesDetected/servicesDetected mirror the cross-datasource running totals
                        // SendProgressAsync already reports elsewhere in this method (aggregatedGames/
                        // aggregatedServices reflect every datasource fully processed so far; the
                        // datasource currently being scanned by this Rust process hasn't been merged
                        // in yet, so the count is real but not yet inclusive of it).
                        // servicesDetected falls back to existingServices when skipServiceScan is active -
                        // aggregatedServices never gets populated in that mode (Rust is told to skip
                        // service scanning), so without this fallback the live count would flatline at 0
                        // for the whole incremental run instead of reporting the real known total (mirrors
                        // the same existingServices fallback finalServices uses further below).
                        await _notifications.NotifyAllAsync(SignalREvents.GameDetectionProgress, new
                        {
                            OperationId = operationId,
                            ParentOperationId = parentOperationId,
                            PercentComplete = scaledPercent,
                            Status = OperationStatus.Running,
                            StageKey = progress.StageKey,
                            Context = progressContext,
                            gamesDetected = aggregatedGames.Count,
                            servicesDetected = skipServiceScan && existingServices != null ? existingServices.Count : aggregatedServices.Count,
                            gamesProcessed = progress.GamesProcessed,
                            totalGames = progress.TotalGames
                        });
                    },
                    "cache_game_detect",
                    cancellationToken);

                // Log diagnostic output from stderr (contains scan progress and stats)
                if (!string.IsNullOrWhiteSpace(result.Error))
                {
                    _logger.LogInformation("[GameDetection] Diagnostic output for '{DatasourceName}':\n{DiagnosticOutput}",
                        datasource.Name, result.Error);
                }

                // No-op when ExitCode==0; otherwise throws a typed RustProcessException carrying the
                // exit code and stderr (result.Error, already logged above regardless of outcome).
                // The outer catch (Exception ex) logs it with the exception object and completes
                // the detection operation as a failure.
                result.EnsureSuccess("cache_game_detect", datasource.Name, cancellationToken);

                // Read results from JSON
                if (!File.Exists(outputJson))
                {
                    throw new FileNotFoundException($"Output file not found: {outputJson}");
                }

                // Deserialize straight off the stream so a large report is never materialized as
                // one string first.
                GameDetectionResult? detectionResult;
                await using (var outputStream = File.OpenRead(outputJson))
                {
                    detectionResult = await JsonSerializer.DeserializeAsync<GameDetectionResult>(
                        outputStream, cancellationToken: cancellationToken);
                }

                if (detectionResult == null)
                {
                    throw new Exception($"Failed to parse detection results for datasource '{datasource.Name}'");
                }

                if (detectionResult.IndexedCacheFiles is { } indexedCacheFiles)
                {
                    fullScanReports++;
                    if (indexedCacheFiles == 0)
                    {
                        emptyIndexFullScanReports++;
                        emptyDatasources.Add(datasource);
                        _logger.LogWarning(
                            "[GameDetection] Datasource '{DatasourceName}' cache directory {CachePath} exists but contained no cache files; the report is not detection evidence and its empty results are skipped",
                            datasource.Name, cachePath);
                        detectionResult.Games.Clear();
                        detectionResult.Services.Clear();
                    }
                }

                unreadableCacheItems += detectionResult.UnreadableCacheItems ?? 0;
                earlierWalkFiles += detectionResult.ScannedFiles ?? 0;
                earlierWalkBytes += detectionResult.ScannedBytes ?? 0;

                // Aggregate games (deduplicate by SteamAppId)
                // Progress range for game aggregation: from current progress to next datasource's base
                var totalGamesInResult = detectionResult.Games.Count;
                var gameIndex = 0;
                var lastMatchProgressEmitTicks = long.MinValue;

                // Calculate progress range for this datasource's game processing
                // Games processing takes 30% of the datasource's share (from base to base + 30% of share)
                var datasourceProgressShare = 40.0 / datasources.Count;
                var gameProcessingStart = progressBase;
                var gameProcessingEnd = progressBase + (datasourceProgressShare * 0.75); // 75% of datasource share for game processing

                foreach (var game in detectionResult.Games)
                {
                    var identity = BuildGameIdentityKey(game);
                    if (!gameIdentityMap.TryGetValue(identity, out var existingGame))
                    {
                        // Initialize datasources list with current datasource
                        game.Datasources = new List<string> { datasource.Name };
                        gameIdentityMap[identity] = game;
                        aggregatedGames.Add(game);
                    }
                    else
                    {
                        // Game already found in another datasource - add this datasource's file
                        // count and bytes to it. The two roots hold different files, and the skip
                        // above is what keeps one root from being scanned twice.
                        GameCacheInfoMergeHelper.MergeGame(existingGame, game, datasource.Name);
                    }

                    gameIndex++;

                    // Send progress updates at most every 250ms, plus always the final game.
                    // The loop is in-memory and can spin through thousands of games in a second;
                    // emitting every few games broadcast-storms every connected client.
                    var matchEmitNowTicks = Environment.TickCount64;
                    if (gameIndex == totalGamesInResult ||
                        matchEmitNowTicks - lastMatchProgressEmitTicks >= RustProcessHelper.ProgressEmitMinIntervalMs)
                    {
                        lastMatchProgressEmitTicks = matchEmitNowTicks;
                        var gameProgress = gameProcessingStart + ((gameProcessingEnd - gameProcessingStart) * gameIndex / totalGamesInResult);
                        await SendProgressAsync(
                            "signalr.gameDetect.matching.progress",
                            aggregatedGames.Count,
                            aggregatedServices.Count,
                            gameProgress,
                            new Dictionary<string, object?> { ["processed"] = gameIndex, ["totalGames"] = totalGamesInResult });
                    }
                }

                // Aggregate services (deduplicate by ServiceName)
                foreach (var service in detectionResult.Services)
                {
                    if (!serviceNameSet.Contains(service.ServiceName))
                    {
                        serviceNameSet.Add(service.ServiceName);
                        // Initialize datasources list with current datasource
                        service.Datasources = new List<string> { datasource.Name };
                        aggregatedServices.Add(service);
                    }
                    else
                    {
                        // Service already found in another datasource - add this datasource's file
                        // count and bytes to it, for the same reason as the game merge above.
                        var existingService = aggregatedServices.First(s =>
                            s.ServiceName.Equals(service.ServiceName, StringComparison.OrdinalIgnoreCase));
                        GameCacheInfoMergeHelper.MergeService(existingService, service, datasource.Name);
                    }
                }

                // Unmapped totals sum across datasources: each report measures its own cache
                // directory, so the same service can appear once per datasource.
                if (detectionResult.UnmappedServices is { } reportedUnmapped)
                {
                    unmappedByService ??= new Dictionary<string, UnmappedService>(StringComparer.OrdinalIgnoreCase);
                    GameCacheInfoMergeHelper.MergeUnmapped(unmappedByService, reportedUnmapped);
                }

                _logger.LogInformation("[GameDetection] Datasource '{DatasourceName}' found {GameCount} games, {ServiceCount} services",
                    datasource.Name, detectionResult.Games.Count, detectionResult.Services.Count);

                datasourceIndex++;
            }

            // Check for cancellation before finalizing
            cancellationToken.ThrowIfCancellationRequested();

            // Every full-scan report came from an empty index. While games or services are stored
            // whose downloads should still be cached, that is a mount or path problem, and
            // replacing the snapshot would wipe real detections: fail the operation visibly
            // instead. A fresh install, and a cache the app's own Clear emptied, complete
            // normally with an empty result.
            if (fullScanReports > 0 && emptyIndexFullScanReports == fullScanReports)
            {
                await using var snapshotContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
                int previousDetections = await snapshotContext.CachedGameDetections.CountAsync(g => !g.IsEvicted, cancellationToken)
                    + await snapshotContext.CachedServiceDetections.CountAsync(s => !s.IsEvicted, cancellationToken);
                if (previousDetections > 0
                    && await LiveDownloads(snapshotContext, datasources.Select(datasource => datasource.Name)).AnyAsync(cancellationToken))
                {
                    throw new InvalidOperationException(
                        $"Game detection indexed zero cache files in every scanned cache directory, but {previousDetections} previously detected entries exist. The previous snapshot was kept; verify the datasource cache paths point at real cache data.");
                }
            }
            else if (emptyDatasources.Count > 0)
            {
                await KeepRowsOfEmptyFoldersAsync(
                    operationId, datasources, emptyDatasources, aggregatedGames, aggregatedServices, cancellationToken);
            }

            // Games stored in a cache folder or file the scan could not read show as not cached,
            // so the run says so instead of ending as a clean success.
            if (unreadableCacheItems > 0)
            {
                _logger.LogWarning("[GameDetection] Cache items the scan could not read: {Count}", unreadableCacheItems);
                _operationTracker.SetWarning(operationId, new RunWarning(
                    "common.notifications.warnings.cacheItemsUnreadable",
                    new Dictionary<string, object?> { ["count"] = unreadableCacheItems }));
            }

            // Progress: Datasource scanning complete
            await SendProgressAsync("signalr.gameDetect.writing", aggregatedGames.Count, aggregatedServices.Count, 70);

            // Send progress for applying depot mappings
            await SendProgressAsync("signalr.gameDetect.db.querying", aggregatedGames.Count, aggregatedServices.Count, 85);

            // Merge with existing games if this was an incremental scan
            List<GameCacheInfo> finalGames;
            int totalGamesDetected;
            int newGamesCount = aggregatedGames.Count;
            int? reportedNewGamesCount = null;
            string completionStageKey;
            Dictionary<string, object?> completionContext;

            if (incremental && existingGames != null && existingGames.Count > 0)
            {
                // Merge existing games with newly detected games
                finalGames = existingGames.ToList();
                finalGames.AddRange(aggregatedGames);
                totalGamesDetected = finalGames.Count;

                _logger.LogInformation("[GameDetection] Incremental scan complete: {NewCount} new games, {TotalCount} total",
                    newGamesCount, totalGamesDetected);

                completionStageKey = newGamesCount > 0
                    ? "signalr.gameDetect.complete.newGames"
                    : "signalr.gameDetect.complete.noNewGames";
                reportedNewGamesCount = newGamesCount;
                completionContext = new Dictionary<string, object?> { ["newGamesCount"] = newGamesCount, ["totalGamesDetected"] = totalGamesDetected };
            }
            else
            {
                finalGames = aggregatedGames;
                totalGamesDetected = aggregatedGames.Count;
                completionStageKey = "signalr.gameDetect.complete.full";
                completionContext = new Dictionary<string, object?> { ["totalGamesDetected"] = totalGamesDetected };
            }

            // Add datasource count to context if multiple datasources
            if (datasources.Count > 1)
            {
                completionContext["datasourceCount"] = datasources.Count;
            }

            // Epic games are now detected by the Rust processor using actual cache file sizes
            // (same approach as Steam games), so no separate C# merge is needed.

            // For incremental mode, use existing services (service detection is skipped)
            // For full scan, use newly detected services
            var finalServices = incremental && existingServices != null && existingServices.Count > 0
                ? existingServices
                : aggregatedServices;

            // Update tracker progress and metadata with final results
            _operationTracker.UpdateProgress(operationId, 90, completionStageKey);
            _operationTracker.UpdateMetadata(operationId, m =>
            {
                var metrics = (GameDetectionMetrics)m;
                metrics.Games = finalGames.ToList();
                metrics.Services = finalServices.ToList();
                metrics.TotalGamesDetected = totalGamesDetected;
                metrics.TotalServicesDetected = finalServices.Count;
            });

            // Send progress for saving to database
            await SendProgressAsync("signalr.gameDetect.db.complete", totalGamesDetected, finalServices.Count, 90);

            // Save all games (Steam + Epic) to database - Epic games now use actual cache file sizes
            // from the Rust processor, so they can be persisted alongside Steam games.
            // Nothing since the walk ended has read the token, so a cancel pressed meanwhile stops the run here,
            // before it writes.
            cancellationToken.ThrowIfCancellationRequested();
            saveStarted = true;
            await SaveGamesToDatabaseAsync(finalGames, incremental, cancellationToken);
            _logger.LogInformation("[GameDetection] Results saved to database - {Count} games persisted", finalGames.Count);

            // Recover evicted games: find games in Downloads that have no cache files on disk
            // and add them to CachedGameDetections so they appear in the evicted games list.
            // Run on both full and incremental scans so evicted games are always recovered.
            var evictedCount = await RecoverEvictedGamesAsync(cancellationToken);
            if (evictedCount > 0)
            {
                _logger.LogInformation("[GameDetection] Recovered {Count} evicted games from Downloads history", evictedCount);
                totalGamesDetected += evictedCount;
            }

            var epicGameCount = finalGames.Count(g => g.EpicAppId != null);
            var steamGameCount = finalGames.Count(g => g.EpicAppId == null);
            _logger.LogDebug(
                "[GameDetection] === Detection Summary === Steam games: {SteamCount} | Epic games: {EpicCount} | Total games: {TotalCount} | Evicted (recovered): {EvictedCount}",
                steamGameCount, epicGameCount, totalGamesDetected, evictedCount);

            // Name any depot the scan could not name, on full scans as well as incremental ones.
            // A full scan does query fresh mappings, but the Rust game query only takes a depot's
            // mapping when a row carries IsOwner = true; a depot whose rows are all IsOwner = false
            // falls to the unknown branch and comes back as "Unknown Game (Depot N)" no matter how
            // fresh the scan is. The resolver reads the depot's game straight off the Downloads
            // table, which is the same already-resolved name the downloads list renders, so running
            // it here keeps the two lists showing one name for one depot.
            // A timeout here bubbles up to our outer catch block which calls FinalizeDetectionAsync with
            // success:false, ensuring the frontend notification clears.
            int resolvedCount = await ResolveUnknownGamesForScanAsync(cancellationToken);
            if (resolvedCount > 0)
            {
                _logger.LogInformation("[GameDetection] Resolved {Count} unknown games after scan", resolvedCount);
                completionContext["resolvedCount"] = resolvedCount;
                _operationTracker.UpdateProgress(operationId, 95, completionStageKey);
            }

            // Save the services this run measured. A quick scan skips them when stored ones exist, and those stay.
            // Always run on full scan even with zero services - zero incoming means everything should be evicted
            if (!skipServiceScan)
            {
                await SaveServicesToDatabaseAsync(aggregatedServices, incremental, cancellationToken);
                _logger.LogInformation("[GameDetection] Services saved to database - {Count} services total", aggregatedServices.Count);
            }

            // The summary recompute is the long pole of the whole scan on large databases
            // (minutes). Give it its own labeled stage at 97% so the bar honestly shows
            // substantial remaining work instead of sitting on the last scan message.
            _operationTracker.UpdateProgress(operationId, 97, "signalr.gameDetect.refreshingSummary");

            await _detectionDataService.RefreshDiskSummaryAsync(cancellationToken);

            // Written after the refresh because that call owns the summary row this rides on, and
            // recreates or deletes it depending on what the scan persisted. Full scans only: an
            // incremental run builds no file index and measures no unmapped set, so writing its
            // null here would erase the last full scan's bucket and drop the Unmapped section
            // from the UI until the next full scan.
            if (!incremental)
            {
                await _detectionDataService.SaveUnmappedServicesAsync(
                    unmappedByService?.Values.ToList(),
                    cancellationToken);
            }

            // Game detection owns only its own on-disk summary. The cache-file scan (files/size and
            // its own staleness) is a separate scheduled scan and is left untouched here, so a
            // detection run never changes the Cache Files card or clears the cache-file scan.

            _logger.LogInformation("[GameDetection] Completed: {Count} games detected across {DatasourceCount} datasource(s)",
                totalGamesDetected, datasources.Count);

            await FinalizeDetectionAsync(operationId, success: true,
                status: OperationStatus.Completed, stageKey: completionStageKey, canceled: false,
                newGamesCount: reportedNewGamesCount,
                context: completionContext, gamesDetected: totalGamesDetected, servicesDetected: finalServices.Count);
        }
        catch (OperationCanceledException oce)
        {
            // Only treat as user-canceled if the root cancellation token was signaled.
            // If a linked timeout token (e.g. from ResolveUnknownGamesInCacheAsync) fired instead,
            // fall through to the failure path so the frontend gets a clear error message.
            if (cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("[GameDetection] Operation {OperationId} was canceled", operationId);

                // Save any partial results accumulated before cancellation so the next startup
                // can resume from where we left off rather than re-scanning from scratch. Only a
                // run whose save phase began may write them.
                var partialWriteAllowed = saveStarted
                    && (aggregatedGames.Count > 0 || aggregatedServices.Count > 0);

                if (partialWriteAllowed && aggregatedGames.Count > 0)
                {
                    try
                    {
                        // Use incremental=true so existing DB rows are preserved/updated rather than deleted.
                        // CancellationToken.None is critical - the original token is already canceled.
                        await SaveGamesToDatabaseAsync(
                            aggregatedGames,
                            incremental: true,
                            CancellationToken.None);
                        _logger.LogInformation("[GameDetection] Saved {Count} partial game detection results before cancellation", aggregatedGames.Count);
                    }
                    catch (Exception saveEx)
                    {
                        _logger.LogWarning(saveEx, "[GameDetection] Failed to save partial game detection results");
                    }
                }

                // Services the run reached are saved the same way. incremental=true skips the
                // absence-to-evict pass: a canceled scan's list is partial, and reading absence
                // as eviction would zero and badge services whose files are still on disk.
                if (partialWriteAllowed && aggregatedServices.Count > 0)
                {
                    try
                    {
                        await SaveServicesToDatabaseAsync(
                            aggregatedServices,
                            incremental: true,
                            CancellationToken.None);
                        _logger.LogInformation("[GameDetection] Saved {Count} partial service detection results before cancellation", aggregatedServices.Count);
                    }
                    catch (Exception saveEx)
                    {
                        _logger.LogWarning(saveEx, "[GameDetection] Failed to save partial service detection results");
                    }
                }

                // Nothing is half done before the save: a download the walk marked as back on disk is right as it stands,
                // and the pre-check's depot names only merge stored rows. Only the disk summary still counts the old
                // rows, so it is added up again here.
                bool owesNoRepair = !saveStarted;
                if (owesNoRepair && storedDepotsNamed)
                {
                    try
                    {
                        await RefreshDiskSummaryAndInvalidateAsync(CancellationToken.None);
                        // A forced stop announced its end before this refresh, so the pages read the totals again.
                        if (_operationTracker.GetOperation(operationId)?.Status.IsTerminal() == true)
                        {
                            await _notifications.NotifyAllAsync(SignalREvents.DownloadsRefresh, new SignalRNotifications.HistoryRefresh());
                        }
                    }
                    catch (Exception refreshEx)
                    {
                        _logger.LogWarning(refreshEx, "[GameDetection] Failed to refresh the disk summary of a canceled scan");
                        owesNoRepair = false;
                    }
                }

                await FinalizeDetectionAsync(operationId, success: false,
                    status: OperationStatus.Canceled, stageKey: "signalr.gameDetect.canceled", canceled: true,
                    owesNoRepair: owesNoRepair);
            }
            else
            {
                _logger.LogError(oce, "[GameDetection] Operation {OperationId} failed due to timeout or internal cancellation", operationId);

                // The reason rides as a key, as a refusal's does below, so the card words it in the reader's
                // language instead of showing the framework's cancellation text.
                await FinalizeDetectionAsync(operationId, success: false,
                    status: OperationStatus.Failed, stageKey: "signalr.gameDetect.error.timedOut", canceled: false,
                    error: "signalr.gameDetect.error.timedOut",
                    context: new Dictionary<string, object?> { ["errorDetail"] = "signalr.gameDetect.error.timedOut" });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[GameDetection] Operation {OperationId} failed", operationId);

            // A refusal names its reason by key and context, which every reader shows in its own language and
            // which carries no server text to guest connections; any other error keeps its text as the detail.
            RunWarning? refusal = ScheduledServiceBase.RefusalReason(ex);
            string failureStageKey;
            Dictionary<string, object?> failureContext;
            if (refusal is not null)
            {
                failureStageKey = refusal.StageKey;
                failureContext = new Dictionary<string, object?>(refusal.Context)
                {
                    ["errorDetail"] = refusal.StageKey
                };
            }
            else
            {
                failureStageKey = "signalr.generic.failed";
                failureContext = new Dictionary<string, object?> { ["errorDetail"] = ex.Message };
            }
            await FinalizeDetectionAsync(operationId, success: false,
                status: OperationStatus.Failed, stageKey: failureStageKey, canceled: false,
                error: refusal?.StageKey ?? ex.Message,
                context: failureContext);
        }
        finally
        {
            if (detectorStarted)
            {
                try
                {
                    await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[GameDetection] Failed to broadcast prefill cache change for operation {OperationId}", operationId);
                }
            }

            // Clean up temporary files in all paths (success, cancel, error)
            foreach (var outputJson in outputJsonFiles)
            {
                await _rustProcessHelper.DeleteTempFileAsync(outputJson);
            }
            if (!string.IsNullOrEmpty(excludedIdsPath))
            {
                await _rustProcessHelper.DeleteTempFileAsync(excludedIdsPath);
            }
            if (!string.IsNullOrEmpty(progressFilePath))
            {
                await _rustProcessHelper.DeleteTempFileAsync(progressFilePath);
            }
        }
    }

    /// <summary>
    /// Finalizes a detection operation by updating the tracker, persisted state, and sending SignalR notification.
    /// Consolidates the common teardown logic shared across success, cancel, and error paths.
    /// </summary>
    private async Task FinalizeDetectionAsync(
        Guid operationId, bool success, OperationStatus status, string stageKey, bool canceled,
        bool owesNoRepair = false, string? error = null, int? newGamesCount = null,
        Dictionary<string, object?>? context = null, int? gamesDetected = null, int? servicesDetected = null)
    {
        var expectedStatus = canceled
            ? OperationStatus.Canceled
            : success
                ? OperationStatus.Completed
                : OperationStatus.Failed;
        if (status != expectedStatus)
        {
            throw new InvalidDataException("The game detection outcome does not match its terminal status.");
        }

        var completionContext = context == null ? null : new Dictionary<string, object?>(context);
        string? trackerError = null;
        if (!success && !canceled)
        {
            if (error is not { Length: > 0 })
            {
                throw new InvalidDataException("A failed game detection requires an error detail.");
            }

            trackerError = error;
        }

        var operation = _operationTracker.GetOperation(operationId);
        var terminalWon = operation?.Status.IsTerminal() == true;
        var finalSuccess = terminalWon ? operation!.Success : success;
        var finalCanceled = terminalWon ? operation!.Canceled : canceled;
        var finalError = terminalWon
            ? finalSuccess || finalCanceled ? null : operation!.Message
            : trackerError;

        GameDetectionMetrics? finalMetrics = null;
        if (operation?.Metadata is GameDetectionMetrics currentMetrics)
        {
            finalMetrics = SnapshotDetectionMetrics(currentMetrics);
            if (!terminalWon)
            {
                finalMetrics.CompletionStageKey = stageKey;
                finalMetrics.CompletionContext = completionContext;
                finalMetrics.NewGamesCount = newGamesCount;
                finalMetrics.TotalGamesDetected = gamesDetected ?? finalMetrics.TotalGamesDetected;
                finalMetrics.TotalServicesDetected = servicesDetected ?? finalMetrics.TotalServicesDetected;
                finalMetrics.Error = trackerError;
            }
        }

        RunWarning? failureReason = !finalSuccess && !finalCanceled && !terminalWon
            && completionContext is not null && stageKey == finalError
            ? new RunWarning(stageKey, new Dictionary<string, object?>(completionContext))
            : null;

        // One save carries the metrics and the outcome, so a failed save is retried in the
        // background instead of throwing past the terminal below.
        await _operationStateService.FinishRepairAsync(
            operationId,
            finalSuccess,
            finalCanceled,
            finalError,
            finalMetrics is null && failureReason is null
                ? null
                : repair =>
                {
                    if (finalMetrics is not null)
                    {
                        repair.GameDetection = finalMetrics;
                    }
                    if (failureReason is not null)
                    {
                        repair.FailureReason = failureReason;
                    }
                },
            owesNoRepair);

        _operationTracker.CompleteOperation(operationId, success: finalSuccess, error: finalError,
            canceled: finalCanceled, onCompleting: completed =>
            {
                if (terminalWon)
                {
                    return;
                }

                if (failureReason is not null)
                {
                    completed.FailureReason = failureReason;
                }
                if (finalMetrics is null)
                {
                    return;
                }

                completed.Metadata = finalMetrics;
                if (finalSuccess) completed.PercentComplete = 100;
            });
    }

    private static GameDetectionMetrics SnapshotDetectionMetrics(GameDetectionMetrics metrics)
    {
        var json = JsonSerializer.Serialize(metrics);
        return JsonSerializer.Deserialize<GameDetectionMetrics>(json)
            ?? throw new InvalidDataException("The game detection metrics could not be copied.");
    }

    /// <summary>
    /// Sends the typed <see cref="SignalRNotifications.GameDetectionComplete"/> terminal event.
    /// Invoked EXACTLY ONCE by the unified tracker inside CompleteOperation (CompletedFlag-gated),
    /// for success, error, and force-kill. Reads only this operation's accepted metrics.
    /// </summary>
    private Task EmitTerminalAsync(Guid operationId, OperationTerminalInfo info, GameDetectionMetrics metrics)
    {
        var status = info.Canceled
            ? OperationStatus.Canceled
            : info.Success
                ? OperationStatus.Completed
                : OperationStatus.Failed;

        // A canceled run can hold the success key it saved before the stop, so its key comes from the outcome.
        string stageKey = info.Canceled
            ? "signalr.gameDetect.canceled"
            : !string.IsNullOrEmpty(metrics.CompletionStageKey)
                ? metrics.CompletionStageKey
                : "signalr.generic.failed";

        var record = new SignalRNotifications.GameDetectionComplete(
            Success: info.Success,
            OperationId: operationId,
            StageKey: stageKey,
            Status: status,
            Canceled: info.Canceled,
            TotalGamesDetected: metrics.TotalGamesDetected,
            TotalServicesDetected: metrics.TotalServicesDetected,
            NewGamesCount: metrics.NewGamesCount,
            Timestamp: DateTime.UtcNow,
            Context: metrics.CompletionContext,
            Error: info.Error,
            ParentOperationId: metrics.ParentOperationId);

        InvalidateDetectionCache();
        RememberCompletedDetection(operationId, metrics.ScanType, info.Success, info.Canceled);

        // A genuine failure (not cancellation) routes through the uniform failure broadcast so the
        // reason is logged centrally and guaranteed on IOperationComplete.Error; success and cancel
        // stay on the plain broadcast.
        return status == OperationStatus.Failed
            ? _notifications.NotifyOperationFailedAsync(SignalREvents.GameDetectionComplete, record)
            : _notifications.NotifyAllAsync(SignalREvents.GameDetectionComplete, record);
    }

    public DetectionOperationResponse? GetOperationStatus(Guid operationId)
    {
        var opInfo = _operationTracker.GetOperation(operationId);
        if (opInfo == null)
        {
            return null;
        }

        return ToDetectionResponse(opInfo);
    }


    public DetectionOperationResponse? GetActiveOperation()
    {
        // An eviction scan's own detection step is a stage of that scan's card, so a page reload must not
        // rebuild it as a separate detection notification.
        var activeOp = _operationTracker.GetActiveOperations(OperationType.GameDetection)
            .FirstOrDefault(op => op.ParentOperationId is null);
        if (activeOp == null)
        {
            return null;
        }

        return ToDetectionResponse(activeOp);
    }

    /// <summary>
    /// Runs recovery, self-healing, and cleanup operations on cached detection data.
    /// Called once on startup by GameDetectionService - NOT on every dashboard load.
    /// </summary>
    public async Task ReconcileDetectionDataAsync()
    {
        var recoveredCount = await RecoverEvictedGamesAsync();
        if (recoveredCount > 0)
        {
            _logger.LogInformation("[GameDetection] Recovered {Count} evicted games from Downloads history on startup", recoveredCount);
        }

        var resolvedCount = await ResolveUnknownGamesInCacheAsync();
        if (resolvedCount > 0)
        {
            _logger.LogInformation("[GameDetection] Auto-resolved {Count} unknown games on startup", resolvedCount);
        }

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync();

        try
        {
            var selfHealedCount = await CacheReconciliationService.UnevictCachedGameDetectionsAsync(
                dbContext,
                _logger,
                _detectionDataService,
                _evictedDetectionPreservationService,
                default);
            if (selfHealedCount > 0)
            {
                _logger.LogInformation(
                    "[GameDetection] Self-healed {Count} CachedGameDetection rows on startup (Trigger #2)",
                    selfHealedCount);
            }
        }
        catch (Exception selfHealEx)
        {
            _logger.LogWarning(selfHealEx,
                "[GameDetection] Trigger #2 reverse-reconcile failed on startup - proceeding with stale data");
        }

        try
        {
            var serviceSelfHealedCount = await CacheReconciliationService.UnevictCachedServiceDetectionsAsync(dbContext, _logger, _detectionDataService, default);
            if (serviceSelfHealedCount > 0)
            {
                _logger.LogInformation(
                    "[ServiceDetection] Self-healed {Count} CachedServiceDetection rows on startup",
                    serviceSelfHealedCount);
            }
        }
        catch (Exception selfHealEx)
        {
            _logger.LogWarning(selfHealEx,
                "[ServiceDetection] Service self-heal failed on startup - proceeding with stale data");
        }

        // A named Xbox/Blizzard/Riot row is stored with SteamAppId=0 and EpicAppId=null too - what
        // separates it from a legacy leftover is the title in GameName, which is how it is addressed
        // and the only thing a scan could rebuild it from. The GameName == "" term is therefore what
        // keeps this from deleting every named game on every boot, and it matches the scheduled pass
        // in DownloadCleanupService that drops the same nameless rows.
        int removedLegacyZeroCount;
        if (dbContext.Database.IsRelational())
        {
            removedLegacyZeroCount = await dbContext.CachedGameDetections
                .Where(g => g.SteamAppId == 0 && g.EpicAppId == null && g.GameName == "")
                .ExecuteDeleteAsync();
        }
        else
        {
            List<CachedGameDetection> legacyZeroEntries = await dbContext.CachedGameDetections
                .Where(g => g.SteamAppId == 0 && g.EpicAppId == null && g.GameName == "")
                .ToListAsync();
            removedLegacyZeroCount = legacyZeroEntries.Count;
            if (removedLegacyZeroCount > 0)
            {
                dbContext.CachedGameDetections.RemoveRange(legacyZeroEntries);
                await dbContext.SaveChangesAsync();
            }
        }

        if (removedLegacyZeroCount > 0)
        {
            _logger.LogInformation("[GameDetection] Cleaned up {Count} legacy SteamAppId=0 entries from cache on startup", removedLegacyZeroCount);
        }

        await _detectionDataService.RefreshDiskSummaryAsync();
        InvalidateDetectionCache();
        _logger.LogInformation("[GameDetection] Startup reconciliation complete");
    }

    /// <summary>
    /// Clears the in-memory detection cache, forcing the next GetCachedDetectionAsync call
    /// to re-query the database. Call this after detection scans, eviction scans, or game removals.
    /// </summary>
    public void InvalidateDetectionCache()
    {
        Interlocked.Increment(ref _detectionRevision);
        _detectionCacheLock.Wait();
        try
        {
            _cachedDetectionResponse = null;
            _logger.LogDebug("[GameDetection] In-memory detection cache invalidated");
        }
        finally
        {
            _detectionCacheLock.Release();
        }
    }

    /// <summary>
    /// A successful full detection can stand in for the hidden detection an eviction scan would
    /// otherwise start, until a later invalidation or a download currently writing the cache.
    /// </summary>
    internal void RememberCompletedDetection(
        Guid operationId, DetectionScanType scanType, bool success, bool canceled)
    {
        if (!success || canceled || scanType != DetectionScanType.Full)
            return;
        _reusableFullDetectionId = operationId;
        _reusableRevision = Volatile.Read(ref _detectionRevision);
    }

    internal bool HasReusableFullDetection(Guid operationId) =>
        operationId == _reusableFullDetectionId
        && Volatile.Read(ref _reusableRevision) == Volatile.Read(ref _detectionRevision)
        && _cacheScanGate.CheckDownloadInProgress() == null;

    /// <summary>
    /// Recomputes persisted disk-summary totals and clears the in-memory detection cache.
    /// Call once after batch detection mutations (evictions, removals, scans).
    /// </summary>
    public async Task RefreshDiskSummaryAndInvalidateAsync(CancellationToken cancellationToken = default)
    {
        await _detectionDataService.RefreshDiskSummaryAsync(cancellationToken);
        InvalidateDetectionCache();
    }

    public async Task ResumeRepairAsync(OperationRepair repair, CancellationToken cancellationToken)
    {
        if (repair.Type != OperationType.GameDetection || repair.GameDetection is null)
        {
            throw new InvalidDataException("The retained operation is not a game detection repair.");
        }

        if (!repair.DatabaseWriteStarted)
        {
            return;
        }

        if (repair.Outcome != OperationStatus.Completed
            && repair.GameDetection.ScanType == DetectionScanType.Full)
        {
            // An interrupted full scan cannot retain an unmapped bucket measured against the rows
            // that existed before this run wrote its partial result.
            await _detectionDataService.SaveUnmappedServicesAsync(null, cancellationToken);
        }
    }

    public Task RestoreRepairAsync(OperationRepair repair, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (repair.Type != OperationType.GameDetection || repair.GameDetection is null)
        {
            throw new InvalidDataException("The retained operation is not a game detection repair.");
        }

        var metrics = SnapshotDetectionMetrics(repair.GameDetection);
        metrics.Notice = repair.Notice;
        var cancellationSource = new CancellationTokenSource();
        if (!_operationTracker.TryRestoreOperation(
                repair.Id,
                OperationType.GameDetection,
                repair.Name,
                cancellationSource,
                metrics,
                onTerminalCleanup: () =>
                {
                    lock (_startLock)
                    {
                        if (_currentTrackerOperationId == repair.Id) _currentTrackerOperationId = null;
                    }
                },
                onTerminalEmit: terminal => EmitTerminalAsync(repair.Id, terminal, metrics),
                parentOperationId: metrics.ParentOperationId,
                startedAt: repair.StartedAt,
                notice: repair.Notice,
                ownerCompletes: true,
                detectionScanType: metrics.ScanType))
        {
            cancellationSource.Dispose();
            return Task.CompletedTask;
        }

        lock (_startLock) _currentTrackerOperationId = repair.Id;
        repair.Notice?.Attach(_operationTracker, repair.Id);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Serves the retained detection response, loading it once behind the cache lock. The wait and
    /// the load both take the caller's token: a request that has already gone away otherwise holds
    /// a dashboard sub-query on this lock behind whichever load is in front of it.
    /// </summary>
    public async Task<DetectionOperationResponse?> GetCachedDetectionAsync(CancellationToken cancellationToken = default)
    {
        await _detectionCacheLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedDetectionResponse != null)
            {
                return _cachedDetectionResponse;
            }

            var result = await _detectionDataService.LoadDetectionAsync(cancellationToken);
            _cachedDetectionResponse = result;
            return result;
        }
        finally
        {
            _detectionCacheLock.Release();
        }
    }

    /// <summary>
    /// Resolve unknown games in the cache by looking up their depot IDs in SteamDepotMappings.
    /// This updates cached "Unknown Game (Depot X)" entries when mappings become available.
    /// Returns the number of games that were resolved.
    /// </summary>
    public Task<int> ResolveUnknownGamesInCacheAsync(CancellationToken cancellationToken = default) =>
        _unknownGameResolutionService.ResolveUnknownGamesAsync(cancellationToken);

    // Apply a timeout so a DB deadlock cannot stall the scan indefinitely. ResolveUnknownGamesAsync only
    // catches non-cancellation exceptions, so when the timeout fires the caller gets the cancellation.
    private async Task<int> ResolveUnknownGamesForScanAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenSource resolveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        resolveCts.CancelAfter(TimeSpan.FromSeconds(60));
        return await ResolveUnknownGamesInCacheAsync(resolveCts.Token);
    }

    /// <summary>
    /// Builds a DetectionOperationResponse from an OperationInfo, preserving the JSON shape expected by the frontend.
    /// </summary>
    private static DetectionOperationResponse ToDetectionResponse(OperationInfo opInfo)
    {
        var metrics = opInfo.Metadata as GameDetectionMetrics;

        return new DetectionOperationResponse
        {
            OperationId = opInfo.Id,
            ParentOperationId = opInfo.ParentOperationId,
            StartTime = opInfo.StartedAt,
            Status = opInfo.Status,
            Message = opInfo.Message,
            PercentComplete = opInfo.PercentComplete,
            ScanType = metrics?.ScanType ?? DetectionScanType.Incremental,
            Games = metrics?.Games,
            Services = metrics?.Services,
            TotalGamesDetected = metrics?.TotalGamesDetected ?? 0,
            TotalServicesDetected = metrics?.TotalServicesDetected ?? 0,
            Error = metrics?.Error,
            // CompletionContext wins (terminal stage); fall back to the latest progress-tick
            // context so mid-run recovery can interpolate placeholder-bearing progress keys.
            Context = metrics?.CompletionContext ?? metrics?.CurrentContext
        };
    }

    /// <summary>
    /// A cache folder a full scan finds empty beside a filled one, as when its disk is not mounted, says nothing
    /// about the games and services stored there. Each one that still has a download with bytes there that is not
    /// marked evicted stays: with its stored counts when the scan found it nowhere, else as found, with the empty
    /// folder's datasource added. The app's own Clear marks the downloads of its folder evicted, so nothing of a
    /// cleared folder stays.
    /// </summary>
    /// <param name="emptyDatasources">The scanned datasources whose folder held no cache file.</param>
    private async Task KeepRowsOfEmptyFoldersAsync(
        Guid operationId,
        IReadOnlyList<ResolvedDatasource> datasources,
        List<ResolvedDatasource> emptyDatasources,
        List<GameCacheInfo> games,
        List<ServiceCacheInfo> services,
        CancellationToken cancellationToken)
    {
        // Datasources that share a folder are scanned once, under the first one's name, so a download of any of
        // them counts for that one. Lowercased, because a download's datasource can differ in case from its name.
        Dictionary<string, ResolvedDatasource> scannedByName = datasources
            .Join(
                emptyDatasources,
                datasource => datasource.CachePath,
                empty => empty.CachePath,
                (datasource, empty) => KeyValuePair.Create(datasource.Name.ToLowerInvariant(), empty))
            .ToDictionary();

        await using AppDbContext dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var liveDownloads = await LiveDownloads(dbContext, scannedByName.Keys)
            .Select(d => new
            {
                Datasource = d.Datasource.ToLower(),
                d.SteamAppId,
                d.DepotId,
                d.EpicAppId,
                d.Service,
                GameKey = d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        ILookup<long, ResolvedDatasource> bySteamApp = liveDownloads
            .Where(d => d.SteamAppId != null)
            .ToLookup(d => d.SteamAppId!.Value, d => scannedByName[d.Datasource]);
        ILookup<long, ResolvedDatasource> byDepot = liveDownloads
            .Where(d => d.DepotId != null)
            .ToLookup(d => d.DepotId!.Value, d => scannedByName[d.Datasource]);
        ILookup<string, ResolvedDatasource> byEpicApp = liveDownloads
            .Where(d => d.EpicAppId != null)
            .ToLookup(d => d.EpicAppId!, d => scannedByName[d.Datasource]);
        ILookup<NamedGameKey, ResolvedDatasource> byNamedGame = liveDownloads
            .Where(d => d.SteamAppId == null && d.EpicAppId == null && d.GameKey != null)
            .ToLookup(d => NamedGameKey.For(d.Service, d.GameKey!), d => scannedByName[d.Datasource]);
        ILookup<string, ResolvedDatasource> byService = liveDownloads
            .Where(d => d.SteamAppId == null && d.EpicAppId == null)
            .ToLookup(d => d.Service.ToLowerInvariant(), d => scannedByName[d.Datasource]);

        IEnumerable<ResolvedDatasource> WhereStored(GameCacheInfo game)
        {
            if (game.EpicAppId != null)
            {
                return byEpicApp[game.EpicAppId];
            }

            string? gameKey = game.BattleNetAppId ?? game.RiotAppId ?? game.XboxAppId;
            if (game.Service != null && gameKey != null)
            {
                return byNamedGame[NamedGameKey.For(game.Service, gameKey)];
            }

            // An unknown depot carries its depot number as its app id.
            return game.IsUnresolvedDepot
                ? byDepot[game.SteamAppId]
                : bySteamApp[game.SteamAppId].Concat(game.DepotIds.SelectMany(depotId => byDepot[depotId]));
        }

        var kept = new HashSet<ResolvedDatasource>();

        // The identity key of an unknown depot equals that of an app with the same number.
        Dictionary<(string Key, bool IsUnresolvedDepot), GameCacheInfo> foundGames =
            games.ToDictionary(game => (BuildGameIdentityKey(game), game.IsUnresolvedDepot));
        List<CachedGameDetection> storedGames = await dbContext.CachedGameDetections
            .Where(g => !g.IsEvicted)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        foreach (GameCacheInfo game in storedGames.Select(_detectionDataService.ToGameCacheInfo))
        {
            List<ResolvedDatasource> stored = WhereStored(game).Distinct().ToList();
            if (stored.Count == 0)
            {
                continue;
            }

            kept.UnionWith(stored);
            if (foundGames.TryGetValue((BuildGameIdentityKey(game), game.IsUnresolvedDepot), out GameCacheInfo? found))
            {
                found.Datasources.AddRange(stored.Select(datasource => datasource.Name));
            }
            else
            {
                // The scan did look into the filled folders, so the row names the empty ones only.
                game.Datasources = stored.Select(datasource => datasource.Name).ToList();
                games.Add(game);
            }
        }

        List<CachedServiceDetection> storedServices = await dbContext.CachedServiceDetections
            .Where(s => !s.IsEvicted)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        foreach (ServiceCacheInfo service in storedServices.Select(_detectionDataService.ToServiceCacheInfo))
        {
            List<ResolvedDatasource> stored = byService[service.ServiceName.ToLowerInvariant()].Distinct().ToList();
            if (stored.Count == 0)
            {
                continue;
            }

            kept.UnionWith(stored);
            if (services.Find(s => s.ServiceName.Equals(service.ServiceName, StringComparison.OrdinalIgnoreCase)) is { } found)
            {
                found.Datasources.AddRange(stored.Select(datasource => datasource.Name));
            }
            else
            {
                service.Datasources = stored.Select(datasource => datasource.Name).ToList();
                services.Add(service);
            }
        }

        if (kept.Count > 0)
        {
            string folders = string.Join(", ", emptyDatasources.Where(kept.Contains).Select(datasource => datasource.CachePath));
            _logger.LogWarning("[GameDetection] Empty cache folders whose stored games and services were kept: {Folders}", folders);
            _operationTracker.SetWarning(operationId, new RunWarning(
                "common.notifications.warnings.cacheFoldersEmpty",
                new Dictionary<string, object?> { ["folders"] = folders }));
        }
    }

    /// <summary>
    /// The downloads of <paramref name="datasourceNames"/> whose files should still be in the cache folder: they
    /// moved bytes and are not marked evicted. The app's own Clear of a folder marks its downloads, so an empty
    /// folder without any of these is no fault.
    /// </summary>
    internal static IQueryable<Download> LiveDownloads(AppDbContext context, IEnumerable<string> datasourceNames)
    {
        // Lowercased, because a download's datasource can differ in case from its name.
        List<string> names = datasourceNames.Select(name => name.ToLowerInvariant()).ToList();
        return context.Downloads.Where(d => names.Contains(d.Datasource.ToLower())
            && !d.IsEvicted
            && (d.CacheHitBytes > 0 || d.CacheMissBytes > 0));
    }

    private Task SaveGamesToDatabaseAsync(
        List<GameCacheInfo> games,
        bool incremental,
        CancellationToken cancellationToken = default) =>
        _detectionDataService.SaveGamesAsync(games, incremental, cancellationToken);

    /// <summary>
    /// Surfaces entities whose underlying Downloads are already marked <c>IsEvicted = true</c>
    /// but which do not yet have a matching cached detection row. Public so
    /// <see cref="CacheReconciliationService.ReconcileCacheFilesAsync"/> can call it after
    /// every eviction scan - without this, a game whose downloads were evicted but which was
    /// never in <see cref="CachedGameDetection"/> (for example after a cache clear or before
    /// the first full detection) will not appear in the Evicted Items UI until the next app
    /// restart or full detection pass.
    /// </summary>
    public Task<int> RecoverEvictedGamesAsync(CancellationToken cancellationToken = default) =>
        _detectionDataService.RecoverEvictedGamesAsync(cancellationToken);

    /// <summary>
    /// Service-scope analog of <see cref="RecoverEvictedGamesAsync"/>. Finds non-game
    /// services (wsus, xboxlive, blizzard-only traffic, etc.) that have evicted Downloads
    /// but no matching CachedServiceDetection row, and inserts an IsEvicted=true detection
    /// row so the Evicted Items UI can display them without waiting for a full cache scan.
    /// A "service Downloads row" is one with both SteamAppId and EpicAppId set to null.
    /// </summary>
    public Task<int> RecoverEvictedServicesAsync(CancellationToken cancellationToken = default) =>
        _detectionDataService.RecoverEvictedServicesAsync(cancellationToken);

    private Task SaveServicesToDatabaseAsync(
        List<ServiceCacheInfo> services,
        bool incremental,
        CancellationToken cancellationToken = default) =>
        _detectionDataService.SaveServicesAsync(services, incremental, cancellationToken);

    internal static async Task<List<CachedGameDetection>> GetUnknownGamesCachedAsync(AppDbContext dbContext)
    {
        return await dbContext.CachedGameDetections
            .Where(g => g.IsUnresolvedDepot)
            .ToListAsync();
    }

    /// <summary>
    /// Stable cross-datasource dedup identity for a detected game. Forwards to
    /// <see cref="GamesOnDiskCalculator.GetGameKey"/> so the rule lives in one place:
    /// <list type="bullet">
    /// <item>Epic games: keyed by <c>EpicAppId</c> (their <c>SteamAppId</c> is 0).</item>
    /// <item>Named (Blizzard/Riot/Xbox) games: SteamAppId is always 0 and EpicAppId is null, so
    /// they are keyed by <c>(Service, GameName)</c>. Keying on SteamAppId alone collapsed all of
    /// them into one row.</item>
    /// <item>Steam games: keyed by <c>SteamAppId</c> (unique per game).</item>
    /// </list>
    /// A hand-written second copy of those branches drifted here: it read any non-null
    /// <c>EpicAppId</c> as an Epic identity, so an empty-string one keyed as <c>epic:</c> in this
    /// method and on its SteamAppId in the shared version.
    /// The <c></c> separator cannot appear in a service or game name, matching the Rust
    /// composite-key separator, so named keys can never ambiguously collide.
    /// </summary>
    private static string BuildGameIdentityKey(GameCacheInfo game) =>
        GamesOnDiskCalculator.GetGameKey(game);

    /// <summary>
    /// Maps a single datasource's Rust progress (0..100) into its equal slice of the global
    /// scanning band (1..30). Each datasource owns <c>29 / datasourceCount</c> percentage points,
    /// so the emitted percent advances through a shared global denominator instead of resetting to
    /// the band floor when the next datasource's Rust process starts at 0. This keeps the scan-phase
    /// percent monotonic across every datasource; single-datasource runs collapse to the original
    /// <c>1 + rustPercent * 29 / 100</c> mapping. Callers apply an additional running-max clamp as a
    /// backstop.
    /// </summary>
    internal static double MapDatasourceScanPercent(double rustPercent, int datasourceIndex, int datasourceCount)
    {
        const double bandStart = 1.0;
        const double bandWidth = 29.0;

        var effectiveCount = datasourceCount < 1 ? 1 : datasourceCount;
        var boundedIndex = Math.Clamp(datasourceIndex, 0, effectiveCount - 1);
        var sliceWidth = bandWidth / effectiveCount;
        var sliceStart = bandStart + (sliceWidth * boundedIndex);
        var clampedRust = Math.Clamp(rustPercent, 0.0, 100.0);
        return sliceStart + (clampedRust * sliceWidth / 100.0);
    }

    /// <summary>
    /// Each datasource's Rust process counts only its own cache walk, so a walk tick's
    /// <c>filesScanned</c> and <c>gbScanned</c> get the totals of the datasources walked before it
    /// added, read from their reports. <c>gbScanned</c> is rounded once from the exact
    /// <c>bytesScanned</c>, since adding to the tick's rounded GB could show less at the next
    /// datasource. Also returns the summed values in <paramref name="walkCount"/>, or null when the
    /// context has no walk count, leaving that context unchanged.
    /// </summary>
    internal static Dictionary<string, object?>? AddEarlierDatasourceWalks(
        Dictionary<string, object?>? context, long earlierFiles, long earlierBytes,
        out CacheWalkCount? walkCount)
    {
        if (context == null || !context.TryGetValue("filesScanned", out _))
        {
            walkCount = null;
            return context;
        }

        long bytes = earlierBytes + CorruptionDetectionService.ReadContextCount(context, "bytesScanned");
        long files = earlierFiles + CorruptionDetectionService.ReadContextCount(context, "filesScanned");
        double gigabytes = Math.Round(bytes / 1_073_741_824.0, 1);
        context["filesScanned"] = files;
        context["gbScanned"] = gigabytes;
        walkCount = new CacheWalkCount(files, gigabytes);
        return context;
    }

    private class GameDetectionResult
    {
        [System.Text.Json.Serialization.JsonPropertyName("total_games_detected")]
        public int TotalGamesDetected { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("total_services_detected")]
        public int TotalServicesDetected { get; set; }

        /// <summary>
        /// Full-scan only (null for incremental reports): how many cache files the Rust walk
        /// indexed. Zero from an existing directory is indistinguishable from a wrong mount or
        /// path, so such a report must not replace previously detected entries.
        /// </summary>
        [System.Text.Json.Serialization.JsonPropertyName("indexed_cache_files")]
        public long? IndexedCacheFiles { get; set; }

        /// <summary>
        /// Full-scan only (null for incremental reports): every file entry the Rust walk counted,
        /// the end value of its live <c>filesScanned</c>. Unlike <see cref="IndexedCacheFiles"/>
        /// it keeps files without an md5 name, so the count does not drop between datasources.
        /// </summary>
        [System.Text.Json.Serialization.JsonPropertyName("scanned_files")]
        public long? ScannedFiles { get; set; }

        /// <summary>
        /// Full-scan only (null for incremental reports): bytes of the files the Rust walk
        /// indexed, the end value behind its live <c>gbScanned</c>.
        /// </summary>
        [System.Text.Json.Serialization.JsonPropertyName("scanned_bytes")]
        public long? ScannedBytes { get; set; }

        /// <summary>
        /// Full-scan only (null for incremental reports): cache folders or files the Rust walk
        /// could not read, so games stored there may read as not cached.
        /// </summary>
        [System.Text.Json.Serialization.JsonPropertyName("unreadable_cache_items")]
        public long? UnreadableCacheItems { get; set; }

        /// <summary>
        /// Full-scan only (null for incremental reports): indexed cache files no matcher claimed,
        /// grouped by the service in each file's cache key.
        /// </summary>
        [System.Text.Json.Serialization.JsonPropertyName("unmapped_services")]
        public List<UnmappedService>? UnmappedServices { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("games")]
        public List<GameCacheInfo> Games { get; set; } = new();

        [System.Text.Json.Serialization.JsonPropertyName("services")]
        public List<ServiceCacheInfo> Services { get; set; } = new();

        /// <summary>
        /// Set only by an unmapped-files count run: the cache files a removal would delete now,
        /// grouped by service.
        /// </summary>
        [System.Text.Json.Serialization.JsonPropertyName("unmapped_eligible")]
        public List<UnmappedService>? UnmappedEligible { get; set; }

        /// <summary>Set only by an unmapped-files remove run: files it deleted.</summary>
        [System.Text.Json.Serialization.JsonPropertyName("unmapped_removed_files")]
        public long? UnmappedRemovedFiles { get; set; }

        /// <summary>Set only by an unmapped-files remove run: bytes it freed.</summary>
        [System.Text.Json.Serialization.JsonPropertyName("unmapped_removed_bytes")]
        public long? UnmappedRemovedBytes { get; set; }

        /// <summary>Set only by an unmapped-files remove run: files it found but could not delete.</summary>
        [System.Text.Json.Serialization.JsonPropertyName("unmapped_remove_failures")]
        public long? UnmappedRemoveFailures { get; set; }

        /// <summary>
        /// Set only by an unmapped-files remove run: true when more files qualified than the
        /// limits allowed, so the run deleted nothing.
        /// </summary>
        [System.Text.Json.Serialization.JsonPropertyName("unmapped_over_limit")]
        public bool? UnmappedOverLimit { get; set; }
    }

    /// <summary>
    /// JSON model for Rust game detection progress.
    /// </summary>
    private class GameDetectionProgressData
    {
        [System.Text.Json.Serialization.JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("stageKey")]
        public string? StageKey { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("context")]
        public Dictionary<string, object?>? Context { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("percentComplete")]
        public double PercentComplete { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("gamesProcessed")]
        public int GamesProcessed { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("totalGames")]
        public int TotalGames { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("timestamp")]
        public string? Timestamp { get; set; }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try { _cancellationTokenSource?.Cancel(); } catch (ObjectDisposedException) { }
        try { _cancellationTokenSource?.Dispose(); } catch (ObjectDisposedException) { }
        _startLock.Dispose();
        _detectionCacheLock.Dispose();

        _disposed = true;
    }
}
