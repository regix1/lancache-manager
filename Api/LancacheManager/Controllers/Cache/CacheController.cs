// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Hubs;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;
using static LancacheManager.Controllers.CacheRouteGuards;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LancacheManager.Controllers;

/// <summary>
/// RESTful controller for cache management operations
/// Handles cache information, clearing, corruption detection, and service/game cache management
/// </summary>
[ApiController]
[Route("api/cache")]
[Authorize]
public class CacheController : ControllerBase
{
    // Mirrors DatasourceService's datasource-name validation: only safe service identifiers,
    // so a malicious {service} route value can't traverse paths via Path.Combine downstream.
    private static readonly Regex _serviceNameRegex = new("^[A-Za-z0-9._-]+$", RegexOptions.Compiled);
    private static readonly SemaphoreSlim _corruptionSnapshotMutationGate = new(1, 1);
    // A waiting Remove all, by its scan and services. It parks on whichever service is busy and moves when
    // that one frees, so its scope does not name it and the queue leaves matching it to this map.
    // An ended id is removed when that waiting operation ends, including from the queue's completion.
    private static readonly ConcurrentDictionary<string, WaitingRemoveAll> _waitingRemoveAllRequests = new();
    // Taken around the dedup read and the enqueue write, so two requests at the same moment cannot both
    // miss the map and park twice. Removing an ended id does not take it: the queue completes that id
    // while a request may already hold this gate.
    private static readonly SemaphoreSlim _waitingRemoveAllGate = new(1, 1);
    // The parked one-service removal of each service and detection method, and the request it will remove. The
    // queue joins a later request for that service and method to the parked card, so that request's scan is
    // merged into the parked one before it enqueues. The service is keyed as the queue compares the target,
    // ordinally.
    private static readonly ConcurrentDictionary<(string Service, CorruptionDetectionMethod Method), (Guid WaitingId, CorruptionRemovalRequest Request)>
        _parkedCorruptionRemovals = new();
    // Taken around the merge, the enqueue and the map write, so a request cannot join a card parked
    // a moment earlier whose request it never saw.
    private static readonly SemaphoreSlim _parkedCorruptionRemovalGate = new(1, 1);
    // The scan each Remove all still needs, from before its first read of that row until the run ends.
    private static readonly ConcurrentDictionary<BulkCorruptionRemovalState, Guid> _removeAllRunScans = new();
    // The id on the 202, kept until that all-services run ends. The gap between services
    // registers no step, and a waiting run has no row yet, so this id is what still says the run is going.
    private static readonly ConcurrentDictionary<Guid, byte> _removeAllRunIds = new();
    // Delete holds this across its check and its delete. Publish takes it only for the map write, so the
    // check cannot pass and then lose the row to a write that lands after the check.
    private static readonly SemaphoreSlim _removeAllRunPublication = new(1, 1);

    static CacheController()
    {
        OperationWaitlistService.WaitingRemoveAllEnded = ForgetWaitingRemoveAll;
    }

    private readonly CacheManagementService _cacheService;
    private readonly CacheClearingService _cacheClearingService;
    private readonly ILogger<CacheController> _logger;
    private readonly IPathResolver _pathResolver;
    private readonly ISignalRNotificationService _notifications;
    private readonly RustProcessHelper _rustProcessHelper;
    private readonly NginxLogRotationService _nginxLogRotationService;
    private readonly CorruptionDetectionService _corruptionDetectionService;
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly DatasourceService _datasourceService;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly CacheReconciliationService _reconciliationService;
    private readonly IOperationConflictChecker _conflictChecker;
    private readonly IOperationWaitlist _operationQueue;
    private readonly DatasourceCapabilityService _capabilityService;
    private readonly CacheScanGate _cacheScanGate;
    private readonly CacheSizeScanScheduledService _cacheSizeScan;
    private readonly OperationStateService _operationStateService;
    private readonly IStateService _stateService;
    private readonly IServiceProvider _services;

    public CacheController(
        CacheManagementService cacheService,
        CacheClearingService cacheClearingService,
        CorruptionDetectionService corruptionDetectionService,
        ILogger<CacheController> logger,
        IPathResolver pathResolver,
        ISignalRNotificationService notifications,
        RustProcessHelper rustProcessHelper,
        NginxLogRotationService nginxLogRotationService,
        IUnifiedOperationTracker operationTracker,
        DatasourceService datasourceService,
        IDbContextFactory<AppDbContext> dbContextFactory,
        CacheReconciliationService reconciliationService,
        IOperationConflictChecker conflictChecker,
        IOperationWaitlist operationQueue,
        DatasourceCapabilityService capabilityService,
        CacheScanGate cacheScanGate,
        CacheSizeScanScheduledService cacheSizeScan,
        OperationStateService operationStateService,
        IStateService stateService,
        IServiceProvider services)
    {
        _services = services;
        _operationStateService = operationStateService;
        _stateService = stateService;
        _capabilityService = capabilityService;
        _cacheScanGate = cacheScanGate;
        _cacheSizeScan = cacheSizeScan;
        _cacheService = cacheService;
        _cacheClearingService = cacheClearingService;
        _corruptionDetectionService = corruptionDetectionService;
        _logger = logger;
        _pathResolver = pathResolver;
        _notifications = notifications;
        _rustProcessHelper = rustProcessHelper;
        _nginxLogRotationService = nginxLogRotationService;
        _operationTracker = operationTracker;
        _datasourceService = datasourceService;
        _dbContextFactory = dbContextFactory;
        _reconciliationService = reconciliationService;
        _conflictChecker = conflictChecker;
        _operationQueue = operationQueue;
    }

    /// <summary>
    /// Returns the cache root path, disk usage, and delete-mode configuration.
    /// </summary>
    /// <remarks>
    /// This is the lightweight summary; the byte-accurate size comes from
    /// <see cref="GetCacheSizeAsync"/> instead, which is backed by a scan rather than a
    /// filesystem statvfs call.
    /// </remarks>
    [HttpGet]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(CacheInfo), StatusCodes.Status200OK)]
    public async Task<ActionResult<CacheInfo>> GetCacheInfoAsync(CancellationToken cancellationToken = default)
    {
        var info = await _cacheService.GetCacheInfoAsync();
        return Ok(info);
    }

    /// <summary>
    /// Reads the cached cache size.
    /// </summary>
    /// <remarks>
    /// Never starts a scan: it returns the last persisted result, a stale one if a scan is not
    /// currently running, or an explicit unavailable state if neither exists yet.
    /// <see cref="StartCacheSizeScanAsync"/> starts one.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("size")]
    [Authorize]
    [ProducesResponseType(typeof(CacheSizeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(CacheSizeUnavailableResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(CacheSizeScanningResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> GetCacheSizeAsync(CancellationToken cancellationToken = default)
    {
        CacheSizeResponse? result = await _cacheService.GetCacheSizeAsync(force: false, onScanStarted: null, notice: null, cancellationToken);
        if (result == null)
        {
            OperationInfo? activeScan = _operationTracker.GetActiveOperations(OperationType.CacheSizeScan).FirstOrDefault();
            CacheSizeResponse? staleResult = activeScan == null ? await _cacheService.GetStaleCachedSizeResultAsync(cancellationToken) : null;
            CacheSizeNullOutcome outcome = CacheSizeNullOutcome.Resolve(activeScan?.Id, staleResult);

            if (outcome.Kind == CacheSizeNullOutcomeKind.Scanning)
            {
                return Accepted(new CacheSizeScanningResponse { Scanning = true, OperationId = outcome.ScanOperationId });
            }

            if (outcome.Kind == CacheSizeNullOutcomeKind.Stale)
            {
                return Ok(outcome.StaleResult);
            }

            // No persisted result is a normal initial/invalidated state. Ordinary reads
            // never launch the heavy scan; the schedule or explicit Refresh will populate it.
            return Ok(new CacheSizeUnavailableResponse());
        }

        return Ok(result);
    }

    /// <summary>
    /// Starts a full rescan of the cache size, or queues it behind the job it conflicts with.
    /// </summary>
    /// <remarks>
    /// Refused while a client download is writing. <see cref="GetCacheSizeAsync"/> keeps answering
    /// then, because the Cache card reads it on mount and on every reconnect.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("size/scan")]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> StartCacheSizeScanAsync()
    {
        string? downloadDenial = _cacheScanGate.CheckDownloadInProgress();
        if (downloadDenial != null)
        {
            // Coded so the caller can render this as "try again later" rather than as a
            // failure, which is what every other 400 on this route means.
            return BadRequest(ApiResponse.DownloadInProgress(downloadDenial));
        }

        // An explicit full rescan is a heavy operation. Always enter through the queue gate,
        // even when no conflict is visible yet: the gate closes the check/start race, starts
        // immediately when eligible, and parks/deduplicates otherwise. The singleton service
        // owns the promoted worker, so it outlives this HTTP request. The button is a person's
        // run of the cache file scan schedule, so it draws in that schedule's mode.
        var notice = new RunNotice(_cacheSizeScan.EffectiveNotificationMode, RunTrigger.Manual);

        return Accepted(await _operationQueue.EnqueueAsync(
            OperationType.CacheSizeScan,
            ConflictScope.Bulk(),
            "Cache File Scan",
            () => _cacheService.StartCacheSizeScanInBackgroundAsync(notice: notice),
            OperationRequestKey.Plain,
            reportRefusal: false,
            notice: notice,
            target: null,
            CancellationToken.None));
    }

    /// <summary>
    /// Returns the recovery status for the cache file scan notification card.
    /// </summary>
    /// <remarks>
    /// Page-refresh recovery polls this, mirroring GET /api/stats/eviction/scan/status for the
    /// eviction scan.
    /// </remarks>
    [HttpGet("size/scan/status")]
    [Authorize(Policy = "AccountHolder")]
    // Kept as an anonymous body with lowercase C# property names, not the usual named-type
    // pattern, because RecoveryStatusNotificationFlagTests reads these fields via direct
    // reflection on the returned object's own property names rather than through JSON
    // deserialization; a PascalCase named type serializes identically over the wire but would
    // fail that reflection lookup. ProducesResponseType below documents the wire shape through a
    // real type that mirrors these exact fields without requiring the return value to literally
    // be that type.
    [ProducesResponseType(typeof(CacheSizeScanStatusResponse), StatusCodes.Status200OK)]
    public IActionResult GetCacheSizeScanStatus()
    {
        var activeScan = _operationTracker.GetActiveOperations(OperationType.CacheSizeScan).FirstOrDefault();
        if (activeScan == null)
        {
            return Ok(new
            {
                isProcessing = false,
                status = OperationStatus.Completed,
                percentComplete = 0.0,
                message = string.Empty,
                stageKey = (string?)null,
                context = (object?)null,
                operationId = (string?)null
            });
        }

        // UpdateProgress stores the current progress stage key in Message (see
        // RelayCacheSizeScanProgressAsync), so it doubles as the i18n stageKey the frontend
        // recovery card interpolates. The tracker's OperationInfo carries no context dictionary,
        // so CacheManagementService exposes the latest progress context for placeholder-bearing
        // keys like signalr.cacheSizeScan.scanning. The tracker writes a key from registration on, so it is never empty.
        return Ok(new
        {
            isProcessing = true,
            status = activeScan.Status,
            percentComplete = activeScan.PercentComplete,
            message = activeScan.Message,
            stageKey = activeScan.Message,
            context = _cacheService.CurrentCacheSizeScanProgressContext,
            operationId = activeScan.Id
        });
    }

    /// <summary>
    /// Clears cache files for every configured datasource.
    /// </summary>
    /// <remarks>
    /// Rejected with a permission error before anything starts if the cache directory is not
    /// writable, rather than failing partway through. A conflicting clear or reset is never
    /// rejected outright; it is parked on the wait queue and starts once the conflict clears.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpDelete]
    [ProducesResponseType(typeof(CacheOperationResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> ClearAllCacheAsync()
    {
        var datasources = _datasourceService.GetDatasources().Where(source => source.Enabled).ToList();
        if (datasources.Count == 0)
        {
            _logger.LogWarning("[ClearAllCache] Refused: no datasource is enabled");
            return BadRequest(new ErrorResponse
            {
                Error = "No enabled datasource is configured for cache clearing",
                StageKey = "signalr.cacheClear.noDatasources"
            });
        }

        // Re-reading every enabled datasource's cache folder waits no longer than each mount answers; a cache mount
        // that does not answer ends the request with a 503 before anything is queued.
        await _datasourceService.CheckCacheWriteAccessAsync(datasources);

        // A missing folder needs its mount or path fixed, which no ownership change does, so it is told apart from a
        // read-only one.
        ResolvedDatasource? missingDatasource = null;
        foreach (ResolvedDatasource source in datasources)
        {
            bool cacheExists = await LogMount.AskAsync(
                () => Directory.Exists(source.CachePath),
                source.CachePath,
                MountKind.Cache,
                CancellationToken.None);
            if (!cacheExists)
            {
                missingDatasource = source;
                break;
            }
        }
        if (missingDatasource is not null)
        {
            _logger.LogWarning("[ClearAllCache] Cache folder of {Datasource} does not exist: {Path}",
                missingDatasource.Name, missingDatasource.CachePath);
            return BadRequest(CacheFolderMissing(missingDatasource));
        }

        // One read of each folder's access, and every refused one decides the reason, so the refusal names what the
        // removals name for the same folders.
        var refusedAccess = datasources
            .Select(source => source.CacheWriteAccess)
            .Where(access => !ResolvedDatasource.FilesRemovable(access == DirectoryWriteAccess.Writable, access))
            .ToList();
        if (refusedAccess.Count > 0)
        {
            var refusal = CacheNotRemovable("clear cache", refusedAccess);
            _logger.LogWarning("[ClearAllCache] Permission check failed: {Error}", refusal.Error);
            return BadRequest(refusal);
        }

        // Read now: the request's services are gone when the wait-queue starts a parked clear.
        var prefillDaemons = PrefillDaemonServiceBase.ResolveAllDaemons(_services).ToArray();

        // Wait-queue model: conflicting requests are parked (visible waiting card), never 409'd.
        async Task<Guid?> StartClearAllAsync()
        {
            // The clear deletes every prefill cached record when it ends, so it waits for every prefill run to end.
            foreach (var prefillDaemon in prefillDaemons)
                prefillDaemon.BlockWhileRunning(ConflictScope.Bulk());
            return await _cacheClearingService.StartCacheClearAsync(onEnded: _cacheService.UpdateCachedScanAfterRunAsync);
        }

        // The queue checks and starts under one lock, so a clear and a waiting job sent at the same
        // moment cannot both start; a conflicting clear is parked (visible waiting card), never 409'd.
        var queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.CacheClearing, ConflictScope.Bulk(), "Cache Clear (All)",
            StartClearAllAsync, OperationRequestKey.Plain, reportRefusal: false, notice: null, target: null);
        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        _logger.LogInformation("Started cache clear operation for all datasources: {OperationId}", queueResponse.OperationId);

        return Accepted(new CacheOperationResponse
        {
            Message = "Cache clearing started in background for all datasources",
            OperationId = queueResponse.OperationId,
            Status = OperationStatus.Running
        });
    }

    /// <summary>
    /// Clears cache files for one datasource, leaving the others untouched.
    /// </summary>
    /// <remarks>
    /// Rejected with a permission error before anything starts if that datasource's cache
    /// directory is not writable. A conflicting clear or reset is never rejected outright; it is
    /// parked on the wait queue and starts once the conflict clears.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpDelete("datasources/{name}")]
    [ProducesResponseType(typeof(CacheOperationResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> ClearDatasourceCacheAsync(string name)
    {
        ResolvedDatasource? datasource = _datasourceService.GetDatasources()
            .FirstOrDefault(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        if (datasource == null)
        {
            return NotFound(ApiResponse.NotFound($"Datasource '{name}'"));
        }

        // Check only the target datasource's cache folder so a stalled log folder or another datasource's mount
        // does not refuse this clear.
        await _datasourceService.CheckCacheWriteAccessAsync([datasource]);

        name = datasource.Name;

        bool datasourceCacheExists = await LogMount.AskAsync(
            () => Directory.Exists(datasource.CachePath),
            datasource.CachePath,
            MountKind.Cache,
            CancellationToken.None);
        if (!datasourceCacheExists)
        {
            _logger.LogWarning("[ClearDatasourceCache] Cache folder of {Datasource} does not exist: {Path}",
                name, datasource.CachePath);
            return BadRequest(CacheFolderMissing(datasource));
        }

        var cacheAccess = datasource.CacheWriteAccess;
        if (!ResolvedDatasource.FilesRemovable(cacheAccess == DirectoryWriteAccess.Writable, cacheAccess))
        {
            var refusal = CacheNotRemovable($"clear cache for datasource '{name}'", [cacheAccess]);
            _logger.LogWarning("[ClearDatasourceCache] Permission check failed for {Datasource}: {Error}", name, refusal.Error);
            return BadRequest(refusal);
        }

        // Read now: the request's services are gone when the wait-queue starts a parked clear.
        var prefillDaemons = PrefillDaemonServiceBase.ResolveAllDaemons(_services).ToArray();

        // Wait-queue model: conflicting requests are parked (visible waiting card), never 409'd.
        async Task<Guid?> StartClearDatasourceAsync()
        {
            // The prefill cached records carry no datasource, so this clear deletes all of them too and waits for
            // every prefill run to end.
            foreach (var prefillDaemon in prefillDaemons)
                prefillDaemon.BlockWhileRunning(ConflictScope.Bulk());
            return await _cacheClearingService.StartCacheClearAsync(name, _cacheService.UpdateCachedScanAfterRunAsync);
        }

        // The queue checks and starts under one lock, so a clear and a waiting job sent at the same
        // moment cannot both start; a conflicting clear is parked (visible waiting card), never 409'd.
        var queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.CacheClearing, ConflictScope.Bulk(), $"Cache Clear ({name})",
            StartClearDatasourceAsync, OperationRequestKey.Plain, reportRefusal: false, notice: null, target: name);
        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        _logger.LogInformation("Started cache clear operation for datasource {Datasource}: {OperationId}", name, queueResponse.OperationId);

        return Accepted(new CacheOperationResponse
        {
            Message = $"Cache clearing started for datasource: {name}",
            OperationId = queueResponse.OperationId,
            Status = OperationStatus.Running
        });
    }

    /// <summary>
    /// The refusal for a clear whose datasource cache folder does not exist. It names the folder, keyed as the clear
    /// run keys a blocked datasource, instead of the PUID/PGID advice, which cannot fix a missing folder.
    /// </summary>
    private static ErrorResponse CacheFolderMissing(ResolvedDatasource datasource) => new()
    {
        Error = $"Cannot clear cache: the cache folder of datasource '{datasource.Name}' does not exist ({datasource.CachePath}).",
        StageKey = "signalr.cacheClear.datasourceBlocked",
        Context = new Dictionary<string, object?> { ["datasource"] = datasource.Name }
    };

    /// <summary>
    /// The refusal of a clear whose cache folders cannot be deleted in. An ownership or mode denial keeps the clear's
    /// own key, which shows the container's UID/GID; any other reason is named as the removals name it.
    /// </summary>
    private static ErrorResponse CacheNotRemovable(string clear, IReadOnlyCollection<DirectoryWriteAccess> refused) =>
        refused.Contains(DirectoryWriteAccess.OwnershipOrModeDenied)
            ? new ErrorResponse
            {
                Error = $"Cannot {clear}: cache directory is read-only. " +
                    "This is typically caused by incorrect PUID/PGID settings in your docker-compose.yml. " +
                    $"The LANCache container is configured to run as UID/GID {ContainerEnvironment.UidGid} (configured via PUID/PGID environment variables).",
                StageKey = "errors.cache.readOnly",
                Context = new Dictionary<string, object?> { ["uidGid"] = ContainerEnvironment.UidGid }
            }
            : CacheRouteGuards.WriteRefusal(
                $"Cannot {clear}: cache directory {string.Join(" and ", refused.Distinct().Select(CacheRouteGuards.FolderRefusal))}.",
                refused);

    /// <summary>
    /// Returns the cache-clearing operations currently tracked.
    /// </summary>
    /// <remarks>
    /// Covers both all-datasources and per-datasource clears, active or recently finished. Used
    /// for recovery so a page refresh mid-clear can resume showing progress.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("operations")]
    [ProducesResponseType(typeof(ActiveOperationsResponse), StatusCodes.Status200OK)]
    public IActionResult GetActiveOperations()
    {
        var operations = _cacheClearingService.GetActiveOperations();
        var isProcessing = operations.Any(op => !op.Status.IsTerminal());
        return Ok(new ActiveOperationsResponse { IsProcessing = isProcessing, Operations = operations });
    }

    /// <summary>
    /// Returns cached corruption detection results.
    /// </summary>
    /// <remarks>
    /// Returns immediately with cached results (if available) without running a new scan.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("corruption/cached")]
    [ProducesResponseType(typeof(CachedCorruptionResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetCachedCorruptionAsync(
        [FromQuery] string? detectionMethod = null,
        CancellationToken cancellationToken = default)
    {
        var method = detectionMethod == null
            ? CorruptionDetectionMethod.RepeatedMiss
            : CorruptionDetectionMethodExtensions.TryParseWire(detectionMethod, out var parsed)
                ? parsed
                : throw new ValidationException(
                    "Detection method must be 'repeated_miss' or 'structural'")
                {
                    StageKey = "errors.corruption.invalidMethod"
                };
        var cachedResults = await _corruptionDetectionService.GetDetectionAsync(
            method,
            cancellationToken);

        if (cachedResults == null)
        {
            return Ok(new CachedCorruptionResponse { HasCachedResults = false });
        }

        return Ok(BuildCachedCorruptionResponse(cachedResults));
    }

    private static CachedCorruptionResponse BuildCachedCorruptionResponse(
        CachedCorruptionResult cachedResults)
    {
        var lastDetectionTimeUtc = cachedResults.LastDetectionTime.AsUtc();

        return new CachedCorruptionResponse
        {
            HasCachedResults = true,
            ScanId = cachedResults.ScanId,
            Threshold = cachedResults.Threshold,
            LookbackDays = cachedResults.LookbackDays,
            ContractVersion = cachedResults.ContractVersion,
            DetectionMethod = cachedResults.DetectionMethod.ToWireString(),
            ScanMode = cachedResults.ScanMode?.ToWireString(),
            Settings = new CorruptionScanSettingsResponse
            {
                Threshold = cachedResults.Settings.Threshold,
                LookbackDays = cachedResults.Settings.LookbackDays,
                MinStableAgeSeconds = cachedResults.Settings.MinimumStableAgeSeconds,
                MaxPrefixBytes = cachedResults.Settings.MaximumPrefixBytes
            },
            CorruptionCounts = cachedResults.CorruptionCounts,
            DetectionCounts = cachedResults.DetectionCounts,
            Coverage = CorruptionScanCoverageResponse.From(cachedResults.Coverage),
            TotalServicesWithCorruption = cachedResults.TotalServicesWithCorruption,
            TotalCorruptedChunks = cachedResults.TotalCorruptedChunks,
            LastDetectionTime = lastDetectionTimeUtc.ToString("o")
        };
    }

    /// <summary>
    /// Lists retained current and historical corruption scans.
    /// </summary>
    /// <remarks>
    /// History responses are explicitly read-only and never feed removal endpoints.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("corruption/history")]
    [ProducesResponseType(typeof(CorruptionScanHistoryResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetCorruptionHistoryAsync(
        CancellationToken cancellationToken = default)
    {
        var history = await _corruptionDetectionService.GetHistoryAsync(cancellationToken);
        return Ok(new CorruptionScanHistoryResponse
        {
            Scans = history.Select(BuildCorruptionHistoryEntryResponse).ToList()
        });
    }

    /// <summary>
    /// Loads validated, read-only evidence for one retained snapshot and service.
    /// </summary>
    [Authorize(Policy = "AccountHolder", Roles = "admin")]
    [HttpGet("corruption/history/{scanId:guid}/services/{service}")]
    [ProducesResponseType(typeof(List<CorruptionCandidateResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetCorruptionHistoryDetailsAsync(
        Guid scanId,
        string service,
        CancellationToken cancellationToken = default)
    {
        if (scanId == Guid.Empty)
        {
            throw new ValidationException("A corruption scan ID is required")
            {
                StageKey = "errors.corruption.scanIdRequired"
            };
        }

        if (!_serviceNameRegex.IsMatch(service))
        {
            throw new ValidationException("Invalid service name")
            {
                StageKey = "errors.corruption.invalidService"
            };
        }

        var details = await _corruptionDetectionService.GetSnapshotDetailsAsync(
            scanId,
            service,
            cancellationToken);
        return Ok(details.Select(CorruptionCandidateResponse.From).ToList());
    }

    /// <summary>
    /// Deletes only the saved corruption scan and its stored evidence.
    /// </summary>
    /// <remarks>
    /// This never removes cache files or promotes older history.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpDelete("corruption/history/{scanId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DeleteCorruptionHistoryAsync(
        Guid scanId)
    {
        if (scanId == Guid.Empty)
        {
            throw new ValidationException("A corruption scan ID is required")
            {
                StageKey = "errors.corruption.scanIdRequired"
            };
        }

        // The waiting-request gate is first: a Remove all records its waiter while holding that gate, and
        // this check has to see that waiter before the row can disappear.
        await _waitingRemoveAllGate.WaitAsync();
        try
        {
            await _corruptionSnapshotMutationGate.WaitAsync();
            try
            {
                await _removeAllRunPublication.WaitAsync();
                try
                {
                    var activeRemovals = _operationTracker.GetActiveOperations(OperationType.CorruptionRemoval);
                    if (HasActiveCorruptionRemovalForScan(activeRemovals, scanId)
                        || _removeAllRunScans.Values.Contains(scanId)
                        || WaitingRemoveAllWaitsFor(scanId))
                    {
                        throw new ConflictException(
                            "The corruption scan cannot be deleted while its cache removal is active")
                        {
                            StageKey = "errors.corruption.deleteBlockedByRemoval"
                        };
                    }

                    await _corruptionDetectionService.DeleteSnapshotAsync(scanId);
                }
                finally
                {
                    _removeAllRunPublication.Release();
                }
            }
            finally
            {
                _corruptionSnapshotMutationGate.Release();
            }
        }
        finally
        {
            _waitingRemoveAllGate.Release();
        }

        // Sent after the gates are released, so a window that is slow to read it holds up no removal.
        await _notifications.NotifyAdminAsync(SignalREvents.CorruptionScanDeleted, new { scanId });
        return NoContent();
    }

    private static CorruptionScanHistoryEntryResponse BuildCorruptionHistoryEntryResponse(
        CorruptionScanHistorySummary summary) =>
        new()
        {
            ScanId = summary.ScanId,
            ContractVersion = summary.ContractVersion,
            DetectionMethod = summary.DetectionMethod.ToWireString(),
            ScanMode = summary.ScanMode?.ToWireString(),
            IsCurrent = summary.IsCurrent,
            CompletedAtUtc = summary.CompletedAtUtc.AsUtc().ToString("o"),
            Settings = new CorruptionScanSettingsResponse
            {
                Threshold = summary.Settings.Threshold,
                LookbackDays = summary.Settings.LookbackDays,
                MinStableAgeSeconds = summary.Settings.MinimumStableAgeSeconds,
                MaxPrefixBytes = summary.Settings.MaximumPrefixBytes
            },
            CorruptionCounts = summary.CorruptionCounts,
            DetectionCounts = summary.DetectionCounts,
            Coverage = CorruptionScanCoverageResponse.From(summary.Coverage),
            TotalServicesWithCorruption = summary.TotalServicesWithCorruption,
            TotalCorruptedChunks = summary.TotalCorruptedChunks
        };

    /// <summary>
    /// Starts a background corruption detection scan.
    /// </summary>
    /// <remarks>
    /// Returns immediately with an operation ID. Results are sent via SignalR when complete.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("corruption/detect")]
    [ProducesResponseType(typeof(CorruptionDetectionStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> StartCorruptionDetectionAsync(
        [FromQuery] int threshold = 3,
        [FromQuery] int lookbackDays = CorruptionDetectionService.DefaultLookbackDays,
        [FromQuery] string? detectionMethod = null,
        [FromQuery] string? scanMode = null)
    {
        var capabilityError = await DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
        if (capabilityError != null)
        {
            return capabilityError;
        }

        var method = detectionMethod == null
            ? CorruptionDetectionMethod.RepeatedMiss
            : CorruptionDetectionMethodExtensions.TryParseWire(detectionMethod, out var parsed)
                ? parsed
                : throw new ValidationException(
                    "Detection method must be 'repeated_miss' or 'structural'")
                {
                    StageKey = "errors.corruption.invalidMethod"
                };
        var structuralScanMode = CorruptionDetectionService.ResolveStructuralScanMode(method, scanMode);
        CorruptionDetectionService.ValidateScanInput(
            threshold,
            lookbackDays,
            method,
            structuralScanMode);

        // Wait-queue model: conflicting requests are parked (visible waiting card), never 409'd.
        // The bulk corruption scan is a heavy data op (OperationConflictChecker section 1a), so
        // it queues behind any other active heavy operation instead of running alongside it.
        // Deliberately no request token in the delegate: it may run at queue promotion, long
        // after this HTTP request completed (the operation owns its own CTS via the tracker).
        async Task<Guid?> StartDetectionAsync() =>
            await _corruptionDetectionService.StartDetectionAsync(
                threshold,
                lookbackDays,
                method,
                structuralScanMode,
                cancellationToken: CancellationToken.None);

        // Asked before the conflict check below, because that check parks a conflicting request
        // and answers 202. A person waiting on this response needs the refusal now, not a waiting
        // card that fails later.
        var downloadDenial = _cacheScanGate.CheckDownloadInProgress();
        if (downloadDenial != null)
        {
            // Coded, unlike the key-dependent capability denial above, which is a real failure
            // sharing this status and shape.
            return BadRequest(ApiResponse.DownloadInProgress(downloadDenial));
        }

        // The queue checks and starts under one lock, so a second scan sent at the same moment parks
        // behind this one instead of reaching the start and its "different scan" refusal.
        var queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.CorruptionDetection,
            ConflictScope.Bulk(),
            CorruptionDetectionService.DetectionOperationName(method, structuralScanMode),
            StartDetectionAsync,
            new CorruptionDetectionRequestKey(structuralScanMode, threshold, lookbackDays),
            reportRefusal: false,
            notice: null,
            target: null);
        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        return Accepted(new CorruptionDetectionStartResponse
        {
            OperationId = queueResponse.OperationId,
            Message = "Corruption detection started",
            Status = OperationStatus.Running,
            DetectionMethod = method.ToWireString(),
            ScanMode = structuralScanMode?.ToWireString()
        });
    }

    /// <summary>
    /// Returns the status of the active corruption detection operation.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("corruption/detect/status")]
    [ProducesResponseType(typeof(CorruptionDetectionStatusResponse), StatusCodes.Status200OK)]
    public IActionResult GetCorruptionDetectionStatus()
    {
        var activeOp = _corruptionDetectionService.GetActiveOperation();
        if (activeOp == null)
        {
            return Ok(new CorruptionDetectionStatusResponse { IsRunning = false });
        }

        var metrics = activeOp.Metadata as CorruptionDetectionMetrics;
        var detectionMethod = metrics?.DetectionMethod.ToWireString();
        var snapshot = metrics?.CurrentProgress;
        var context = snapshot == null
            ? new Dictionary<string, object?>()
            : new Dictionary<string, object?>(snapshot.Context);
        context["detectionMethod"] = detectionMethod;
        if (metrics?.ScanMode is { } scanMode)
        {
            context["scanMode"] = scanMode.ToWireString();
        }

        return Ok(new CorruptionDetectionStatusResponse
        {
            IsRunning = activeOp.Status == OperationStatus.Running || activeOp.Status == OperationStatus.Canceling,
            OperationId = activeOp.Id,
            Status = activeOp.Status,
            Message = activeOp.Message,
            StageKey = snapshot?.StageKey,
            Context = context,
            PercentComplete = snapshot?.PercentComplete ?? activeOp.PercentComplete,
            StartTime = activeOp.StartedAt.ToString("o"),
            DetectionMethod = detectionMethod,
            ScanMode = metrics?.ScanMode?.ToWireString(),
            EffectiveScanMode = metrics?.EffectiveScanMode?.ToWireString(),
            BaselineStatus = metrics?.BaselineStatus?.ToWireString(),
            Resumed = metrics?.ScanMode.HasValue == true ? metrics.Resumed : null,
            ScanSummary = metrics == null
                ? null
                : CorruptionDetectionService.SnapshotStructuralSummary(metrics)
        });
    }

    /// <summary>
    /// Returns detailed corruption info for a specific service.
    /// </summary>
    /// <remarks>
    /// Returns the exact stored candidates from the requested completed scan.
    /// </remarks>
    [Authorize(Policy = "AccountHolder", Roles = "admin")]
    [HttpGet("services/{service}/corruption")]
    [ProducesResponseType(typeof(List<CorruptionCandidateResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetCorruptionDetailsAsync(
        string service,
        [FromQuery] Guid scanId,
        CancellationToken cancellationToken)
    {
        if (!_serviceNameRegex.IsMatch(service))
        {
            throw new ValidationException("Invalid service name")
            {
                StageKey = "errors.corruption.invalidService"
            };
        }

        if (scanId == Guid.Empty)
        {
            throw new ValidationException("A corruption scan ID is required")
            {
                StageKey = "errors.corruption.scanIdRequired"
            };
        }

        var details = await _corruptionDetectionService.GetDetailsAsync(scanId, service, cancellationToken);
        return Ok(details.Select(CorruptionCandidateResponse.From).ToList());
    }


    /// <summary>
    /// Removes the corrupted chunks a prior detection scan found for one service.
    /// </summary>
    /// <remarks>
    /// Removes every candidate the scan found for this service. Deleting rewrites that service's
    /// access log and cache files, so it revalidates the scan-bound selection and write permissions
    /// again immediately before starting, in case either changed since the scan.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpDelete("services/{service}/corruption")]
    [ProducesResponseType(typeof(CacheOperationResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> RemoveCorruptedChunksAsync(
        string service,
        [FromQuery] Guid scanId)
    {
        var capabilityError = await DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
        if (capabilityError != null)
        {
            return capabilityError;
        }

        if (!_serviceNameRegex.IsMatch(service))
        {
            throw new ValidationException("Invalid service name")
            {
                StageKey = "errors.corruption.invalidService"
            };
        }

        if (scanId == Guid.Empty)
        {
            throw new ValidationException("A corruption scan ID is required")
            {
                StageKey = "errors.corruption.scanIdRequired"
            };
        }

        // This route no longer removes a chosen subset. A caller still naming one is refused, so the
        // removal never widens to every candidate without the caller knowing.
        if (Request.Query.ContainsKey("candidateIds"))
        {
            throw new ValidationException(
                "candidateIds is no longer accepted: this route removes every candidate the scan found for the service")
            {
                StageKey = "errors.http.invalidParameters"
            };
        }

        var previewSelection = await _corruptionDetectionService.GetRemovalSelectionAsync(
            scanId,
            service);
        var datasources = ResolveDatasourcesForSelection(
            previewSelection,
            _datasourceService.GetDatasources());

        // CRITICAL: Check write permissions BEFORE starting (or queueing) the operation
        // This prevents the DB/filesystem state mismatch when PUID/PGID is wrong
        if (CheckDatasourcesWritable(datasources, [previewSelection], service) is { } permissionRefusal)
        {
            throw permissionRefusal;
        }

        var request = new CorruptionRemovalRequest(scanId, previewSelection.ScanStartedUtc);

        // The whole start path lives in this local function so the wait-queue can run it
        // verbatim at promotion time (captures only singleton services + this controller).
        async Task<Guid?> StartCorruptionRemovalAsync()
        {
            // Read at start, so a newer scan a request joined this card with while it waited is the one removed.
            var startScanId = request.Read();
            // A waiting request may be promoted after a new scan replaces the preview.
            // Resolve the exact scope again at start time and fail closed if it is stale.
            CorruptionRemovalSelection selection;
            try
            {
                selection = await _corruptionDetectionService.GetRemovalSelectionAsync(
                    startScanId,
                    service,
                    cancellationToken: CancellationToken.None);
            }
            catch (NotFoundException ex) when (ex.StageKey == "errors.corruption.candidatesNotFound")
            {
                // An earlier run for this service removed every candidate while this request waited. Its
                // card ends skipped, as Remove all's does, not failed.
                throw new NothingToDoException("Corruption candidates")
                {
                    StageKey = "errors.corruption.candidatesNotFound"
                };
            }
            var currentDatasources = ResolveDatasourcesForSelection(
                selection,
                _datasourceService.GetDatasources());
            if (CheckDatasourcesWritable(currentDatasources, [selection], service) is { } currentPermissionRefusal)
            {
                throw currentPermissionRefusal;
            }

            var operationIdReady = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(async () =>
            {
                try
                {
                    await RunCorruptionRemovalCoreAsync(
                        selection,
                        currentDatasources,
                        onRegistered: id => operationIdReady.TrySetResult(id));
                }
                catch (Exception error)
                {
                    // Propagate any pre-registration refusal or error to the caller; after registration
                    // operationIdReady already holds the id, so this call is a no-op and the core owns completion.
                    operationIdReady.TrySetException(error);
                }
                finally
                {
                    operationIdReady.TrySetResult(Guid.Empty);
                }
            }, CancellationToken.None);

            var startedId = await operationIdReady.Task;
            return startedId == Guid.Empty ? null : startedId;
        }

        // Wait-queue model: the queue checks and starts under one lock, so two requests sent
        // together cannot both start; a conflicting one is parked (visible waiting card), never 409'd.
        OperationStartResponse queueResponse;
        await _parkedCorruptionRemovalGate.WaitAsync();
        try
        {
            // Merged before the enqueue: the queue joins a card only before its start runs, and that start
            // reads the request when it runs. A merge into a card that started meanwhile is not joined, and
            // this request then runs on its own.
            // Each detection method keeps its own current scan, so only a request of the same method joins: the
            // method is the request key the queue compares, and the parked card is kept per method.
            var parkedKey = (service, previewSelection.DetectionMethod);
            Guid? joinedId = null;
            if (_parkedCorruptionRemovals.TryGetValue(parkedKey, out var parked)
                && _operationTracker.GetOperation(parked.WaitingId)?.Status == OperationStatus.Queued)
            {
                parked.Request.Merge(scanId, previewSelection.ScanStartedUtc);
                joinedId = parked.WaitingId;
            }

            queueResponse = await _operationQueue.EnqueueAsync(
                OperationType.CorruptionRemoval, ConflictScope.Service(service),
                $"Corruption Removal ({service})", StartCorruptionRemovalAsync,
                new CorruptionRemovalRequestKey(previewSelection.DetectionMethod),
                reportRefusal: false, notice: null, target: service);
            // A request that joined the parked card leaves that card's request in place; only a newly parked one
            // records its own.
            if (queueResponse.Status == OperationStartStatus.Queued && queueResponse.OperationId != joinedId)
            {
                _parkedCorruptionRemovals[parkedKey] = (queueResponse.OperationId, request);
            }
        }
        finally
        {
            _parkedCorruptionRemovalGate.Release();
        }

        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        return Accepted(new CacheOperationResponse
        {
            Message = $"Started corruption removal for service: {service}",
            Service = service,
            OperationId = queueResponse.OperationId,
            Status = OperationStatus.Running
        });
    }

    /// <summary>
    /// Whether the all-services removal accepted under <paramref name="operationId"/> is still going.
    /// </summary>
    /// <remarks>
    /// True while that run is waiting, selecting its services, or between services. False once the run
    /// has ended, which is how a dropped completion lets the click that stored this id leave Removing.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("corruption/remove-all/{operationId:guid}")]
    [ProducesResponseType(typeof(RemoveAllRunResponse), StatusCodes.Status200OK)]
    public ActionResult<RemoveAllRunResponse> GetRemoveAllRun(Guid operationId) =>
        Ok(new RemoveAllRunResponse { Running = _removeAllRunIds.ContainsKey(operationId) });

    /// <summary>
    /// Removes corrupted chunks for all services at once.
    /// </summary>
    /// <remarks>
    /// Queries the cached corruption detection results and processes each service sequentially.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpDelete("corruption")]
    [ProducesResponseType(typeof(MessageOnlyResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(CacheOperationResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> RemoveAllCorruptedChunksAsync(
        [FromQuery] Guid scanId,
        [FromQuery] string? services = null)
    {
        var capabilityError = await DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
        if (capabilityError != null)
        {
            return capabilityError;
        }

        if (scanId == Guid.Empty)
        {
            throw new ValidationException("A corruption scan ID is required")
            {
                StageKey = "errors.corruption.scanIdRequired"
            };
        }

        var cachedDetection = await _corruptionDetectionService.GetCurrentDetectionByScanIdAsync(
            scanId);

        if (cachedDetection.CorruptionCounts.Count == 0)
        {
            return Ok(new MessageOnlyResponse { Message = "No corruption data found. Run a corruption detection scan first." });
        }

        var availableServices = new HashSet<string>(
            cachedDetection.CorruptionCounts.Keys,
            StringComparer.OrdinalIgnoreCase);
        var requestedServices = ParseCsvValues(services, StringComparer.OrdinalIgnoreCase);
        List<string> servicesToRemove;
        if (requestedServices is { Count: > 0 })
        {
            var unknown = requestedServices.Where(service => !availableServices.Contains(service)).ToList();
            if (unknown.Count > 0)
            {
                throw new ValidationException(
                    "One or more requested services are not part of the stored corruption scan")
                {
                    StageKey = "errors.corruption.serviceNotInScan"
                };
            }

            servicesToRemove = cachedDetection.CorruptionCounts.Keys
                .Where(requestedServices.Contains)
                .ToList();
        }
        else
        {
            servicesToRemove = cachedDetection.CorruptionCounts.Keys.ToList();
        }

        if (servicesToRemove.Count == 0)
        {
            throw new ForbiddenException("This stored corruption scan has no removable candidates")
            {
                StageKey = "errors.corruption.nothingRemovable"
            };
        }

        var previewSelections = new List<CorruptionRemovalSelection>();
        foreach (var service in servicesToRemove)
        {
            previewSelections.Add(await _corruptionDetectionService.GetRemovalSelectionAsync(
                scanId,
                service));
        }

        var datasources = ResolveDatasourcesForSelections(
            previewSelections,
            _datasourceService.GetDatasources());

        // CRITICAL: Check write permissions BEFORE starting (or queueing) the operation
        if (CheckDatasourcesWritable(datasources, previewSelections, service: null) is { } permissionRefusal)
        {
            throw permissionRefusal;
        }

        // The whole start path lives in this local function so the wait-queue can run it
        // verbatim at promotion time. Returns the first service's operation, so a cancel aimed at
        // the waiting card reaches the run.
        // Published before the first read of the scan, and kept if this start parks again, until the
        // caller has recorded the waiter that delete also refuses.
        var removeAllClaim = new BulkCorruptionRemovalState();
        var removeAllClaimHeldByRun = false;
        var removeAllWaiterRecorded = false;
        // The generation this request's own attempt published before it parked; 0 means no attempt parked.
        var parkedGeneration = 0;
        async Task<Guid?> StartAllCorruptionRemovalAsync()
        {
            await PublishRemoveAllScanAsync(removeAllClaim, scanId);
            try
            {
            var selections = new List<CorruptionRemovalSelection>();
            foreach (var service in servicesToRemove)
            {
                try
                {
                    selections.Add(await _corruptionDetectionService.GetRemovalSelectionAsync(
                        scanId,
                        service,
                        cancellationToken: CancellationToken.None));
                }
                catch (NotFoundException ex) when (ex.StageKey == "errors.corruption.candidatesNotFound")
                {
                    // Removed while this request waited, by an earlier run or a single-service removal.
                }
            }

            if (selections.Count == 0)
            {
                throw new NothingToDoException("Corruption candidates")
                {
                    StageKey = "errors.corruption.candidatesNotFound"
                };
            }

            var currentDatasources = ResolveDatasourcesForSelections(
                selections,
                _datasourceService.GetDatasources());
            if (CheckDatasourcesWritable(currentDatasources, selections, service: null) is { } currentPermissionRefusal)
            {
                throw currentPermissionRefusal;
            }

            // Every service is checked here, also after the run waited in the queue, which re-checks only
            // the service it parked on. A busy service parks the run again on that service.
            var scopes = selections.Select(selection => ConflictScope.Service(selection.Service)).ToList();
            // CheckAsync awaits before it reads held runs. The publication lock stays taken through
            // HoldRun so a second Remove all observes this one instead of deleting the same scan.
            await _removeAllRunPublication.WaitAsync(CancellationToken.None);
            var admissionReleased = false;
            try
            {
            foreach (var scope in scopes)
            {
                if (await _conflictChecker.CheckAsync(OperationType.CorruptionRemoval, scope, CancellationToken.None) is { } conflict)
                {
                    throw new OperationBlockedException(scope, conflict);
                }
            }

            _logger.LogInformation(
                "[CorruptionRemoval] Starting scan-bound removal for {Count} service(s): {Services}",
                selections.Count,
                string.Join(", ", selections.Select(selection => selection.Service)));

            // The run is admitted once for every service it removes. No step is registered between two
            // services, so without the hold a parked removal that conflicts with the run starts in that gap
            // and the next service runs beside it.
            var bulkState = removeAllClaim;
            bulkState.ServiceCount = selections.Count;
            // The scan was published before the first read. It stays until this run ends, including the
            // gap between services where no step is registered.
            var hold = _conflictChecker.HoldRun(
                OperationType.CorruptionRemoval,
                scopes,
                () => bulkState.LastOperationId);
            var firstStep = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            removeAllClaimHeldByRun = true;
            bulkState.HeldByRun = true;

            _ = Task.Run(async () =>
            {
                try
                {
                    var canceled = false;
                    Exception? serviceError = null;
                    // The waiting card this run was promoted from, named by its first step; null for a run the queue did
                    // not start.
                    Guid? waitingId = null;

                    for (var serviceIndex = 0; serviceIndex < selections.Count; serviceIndex++)
                    {
                        // A cancel on the waiting card that lands after the first step registered and before the queue
                        // links the card to it is forwarded only to that step, and is lost once that step has ended. Only
                        // set from the first registered step on, so the first service never reads it.
                        if (waitingId is { } waiting && _operationTracker.GetOperation(waiting)?.Canceled == true)
                        {
                            canceled = true;
                            break;
                        }

                        var selection = selections[serviceIndex];
                        bulkState.ServiceIndex = serviceIndex + 1;
                        var serviceDatasources = ResolveDatasourcesForSelection(selection, currentDatasources);
                        var registeredOperationId = bulkState.LastOperationId;
                        Exception? thisServiceError = null;
                        try
                        {
                            await RunCorruptionRemovalCoreAsync(
                                selection,
                                serviceDatasources,
                                onRegistered: operationId =>
                                {
                                    RememberRemoveAllRun(bulkState, operationId);
                                    firstStep.TrySetResult(operationId);
                                    // A cancel that reaches this step after it ended and before the next step registers
                                    // must stop the next step. Marked before any cancel below can reach this step.
                                    _operationTracker.ExpectNextStep(operationId);
                                    if (registeredOperationId == Guid.Empty)
                                    {
                                        // A cancel that reached the waiting card before the queue recorded its handoff is
                                        // never forwarded to a step that has already ended, so the first step reads it.
                                        waitingId = _operationTracker.GetOperation(operationId)?.PreviousOperationId;
                                        if (waitingId is { } waitingCard
                                            && _operationTracker.GetOperation(waitingCard)?.Canceled == true)
                                        {
                                            _operationTracker.CancelOperation(operationId);
                                        }
                                    }
                                    // An X on the previous service's card can reach the server after that service ended:
                                    // without the link it answers "already finished" while this service runs.
                                    else if (_operationTracker.HandOffStep(registeredOperationId, operationId))
                                    {
                                        _operationTracker.CancelOperation(operationId);
                                    }
                                },
                                bulk: bulkState);
                        }
                        catch (OperationCanceledException)
                        {
                            canceled = true;
                            break;
                        }
                        catch (Exception ex)
                        {
                            // One service's error ends that service only; the services after it still run.
                            serviceError ??= ex;
                            thisServiceError = ex;
                            _logger.LogError(ex, "[CorruptionRemoval] Removal of {Service} failed during the all-services run",
                                selection.Service);
                        }

                        // A refusal or an error before this service registers never reaches the terminal count.
                        if (bulkState.LastOperationId == registeredOperationId)
                        {
                            bulkState.FailedServices++;
                            bulkState.UnstartedServices.Add(selection.Service);
                            if (thisServiceError is ApiException { StageKey: { } errorKey })
                            {
                                bulkState.UnstartedErrorKeys.Add(errorKey);
                            }
                        }
                    }

                    // No service registered a step, so nothing ran: the start reports why and no summary is sent.
                    // Every non-cancel refusal before registration throws, so a null error means the loop stopped on cancel.
                    if (bulkState.LastOperationId == Guid.Empty)
                    {
                        if (serviceError is null)
                        {
                            firstStep.TrySetCanceled();
                        }
                        else
                        {
                            firstStep.TrySetException(serviceError);
                        }
                        return;
                    }

                    canceled |= bulkState.Canceled;
                    var lastOperationId = bulkState.LastOperationId;
                    var processedCount = bulkState.SucceededServices + bulkState.FailedServices;
                    // A service that failed for a real reason after the stop keeps its red card, and the summary on it says
                    // services failed rather than that all of them were canceled.
                    if (canceled && _operationTracker.GetOperation(lastOperationId)?.Status != OperationStatus.Failed)
                    {
                        var context = new Dictionary<string, object?>
                        {
                            ["completedCount"] = processedCount,
                            ["serviceCount"] = bulkState.ServiceCount
                        };
                        // A service that failed before the stop and has no card of its own is named on this one.
                        if (bulkState.UnstartedServices.Count > 0)
                        {
                            await SetServicesFailedWarningAsync(lastOperationId, bulkState);
                        }
                        AddReportedOperationId(context, bulkState.ReportedOperationId);
                        await _notifications.NotifyAllAsync(SignalREvents.CorruptionRemovalComplete,
                            new CorruptionRemovalComplete(false, "all",
                                StageKey: cachedDetection.DetectionMethod == CorruptionDetectionMethod.Structural
                                    ? "signalr.corruptionRemove.allCanceledStructural"
                                    : "signalr.corruptionRemove.allCanceled",
                                OperationId: lastOperationId,
                                DetectionMethod: cachedDetection.DetectionMethod.ToWireString(),
                                Context: context,
                                Canceled: true));
                    }
                    else if (bulkState.FailedServices > 0 || bulkState.SucceededServices != selections.Count)
                    {
                        var context = CorruptionDetectionService.BuildRemovalContext(bulkState.Totals, "all");
                        context["failedCount"] = bulkState.FailedServices;
                        context["serviceCount"] = bulkState.ServiceCount;
                        // A failed service keeps its own red card. When the last service succeeded, the
                        // summary lands on its card, which ends amber instead of green.
                        await SetServicesFailedWarningAsync(lastOperationId, bulkState);
                        // Stopped by X after the current service failed: the services after it never ran, so the summary says
                        // where the removal stopped.
                        if (canceled) context["completedCount"] = processedCount;
                        AddReportedOperationId(context, bulkState.ReportedOperationId);
                        await _notifications.NotifyAllAsync(SignalREvents.CorruptionRemovalComplete,
                            new CorruptionRemovalComplete(false, "all",
                                StageKey: canceled
                                    ? cachedDetection.DetectionMethod == CorruptionDetectionMethod.Structural
                                        ? "signalr.corruptionRemove.allStoppedWithFailuresStructural"
                                        : "signalr.corruptionRemove.allStoppedWithFailures"
                                    : cachedDetection.DetectionMethod == CorruptionDetectionMethod.Structural
                                        ? "signalr.corruptionRemove.allCompleteWithFailuresStructural"
                                        : "signalr.corruptionRemove.allCompleteWithFailures",
                                OperationId: lastOperationId,
                                Context: context,
                                DetectionMethod: cachedDetection.DetectionMethod.ToWireString()));
                    }
                    else
                    {
                        var context = CorruptionDetectionService.BuildRemovalContext(bulkState.Totals, "all");
                        context["serviceCount"] = bulkState.ServiceCount;
                        AddReportedOperationId(context, bulkState.ReportedOperationId);
                        await _notifications.NotifyAllAsync(SignalREvents.CorruptionRemovalComplete,
                            new CorruptionRemovalComplete(true, "all",
                                StageKey: cachedDetection.DetectionMethod == CorruptionDetectionMethod.Structural
                                    ? "signalr.corruptionRemove.allCompleteStructural"
                                    : "signalr.corruptionRemove.allComplete",
                                OperationId: lastOperationId,
                                Context: context,
                                DetectionMethod: cachedDetection.DetectionMethod.ToWireString()));
                    }
                }
                catch (Exception ex)
                {
                    // The 202 already named this run. Send the same id before the hold drops, or the
                    // click that stored it stays on Removing after the loop has ended.
                    if (firstStep.Task.IsCompletedSuccessfully)
                    {
                        try
                        {
                            // Service errors stay inside the loop, so this catch follows a failed summary step and
                            // the counts are final. The summary goes on the last service's card like the other endings.
                            var lastOperationId = bulkState.LastOperationId;
                            var context = CorruptionDetectionService.BuildRemovalContext(bulkState.Totals, "all");
                            context["completedCount"] = bulkState.SucceededServices + bulkState.FailedServices;
                            context["failedCount"] = bulkState.FailedServices;
                            context["serviceCount"] = bulkState.ServiceCount;
                            AddReportedOperationId(context, bulkState.ReportedOperationId);
                            await _notifications.NotifyAllAsync(SignalREvents.CorruptionRemovalComplete,
                                new CorruptionRemovalComplete(false, "all",
                                    StageKey: cachedDetection.DetectionMethod == CorruptionDetectionMethod.Structural
                                        ? "signalr.corruptionRemove.allCompleteWithFailuresStructural"
                                        : "signalr.corruptionRemove.allCompleteWithFailures",
                                    OperationId: lastOperationId,
                                    DetectionMethod: cachedDetection.DetectionMethod.ToWireString(),
                                    Context: context));
                            // Sent after the summary: a failed warning write is a way to reach this catch, and
                            // the summary must not wait on a second try of it.
                            await SetServicesFailedWarningAsync(lastOperationId, bulkState);
                        }
                        catch (Exception notifyEx)
                        {
                            _logger.LogError(notifyEx, "Unhandled error during all-services corruption removal");
                        }
                    }
                    else
                    {
                        firstStep.TrySetException(ex);
                    }

                    _logger.LogError(ex, "Unhandled error during all-services corruption removal");
                }
                finally
                {
                    if (bulkState.ReportedOperationId != Guid.Empty)
                    {
                        _removeAllRunIds.TryRemove(bulkState.ReportedOperationId, out _);
                    }

                    _removeAllRunScans.TryRemove(bulkState, out _);
                    // No step follows the last one, so a cancel that reached it after it ended stopped nothing, and its
                    // row may now be reaped.
                    if (bulkState.LastOperationId != Guid.Empty)
                    {
                        _operationTracker.HandOffStep(bulkState.LastOperationId, null);
                    }
                    hold.Dispose();
                }
            }, CancellationToken.None);

            _removeAllRunPublication.Release();
            admissionReleased = true;
            return await firstStep.Task;
            }
            finally
            {
                if (!admissionReleased)
                {
                    _removeAllRunPublication.Release();
                }
            }
            }
            catch (OperationBlockedException)
            {
                // The queue runs this under its own lock, so no promotion has published since this attempt
                // did. The full fence makes the store visible before the flag below is read.
                Interlocked.Exchange(ref parkedGeneration, removeAllClaim.PublishedGeneration);
                // This request keeps the claim until it records its own waiter. A re-park of a request
                // that already recorded one drops the claim it just published; that waiter is what delete refuses.
                if (removeAllWaiterRecorded)
                {
                    await UnpublishRemoveAllScanAsync(removeAllClaim, () => removeAllClaimHeldByRun);
                }
                throw;
            }
            catch
            {
                await UnpublishRemoveAllScanAsync(removeAllClaim, () => removeAllClaimHeldByRun);
                throw;
            }
        }

        // Wait-queue model: the queue checks and starts under one lock, so a single-service removal
        // sent at the same moment cannot start beside this run. A busy service parks the whole run on
        // that service. Once started, the run holds every service's scope in the check until its last
        // service ends.
        var requestKey = $"{scanId}:{string.Join(',', servicesToRemove.Order(StringComparer.Ordinal))}";
        // The wait sits in this try so a failure before the waiter is stored still drops the claim.
        var gateHeld = false;
        try
        {
            await _waitingRemoveAllGate.WaitAsync();
            gateHeld = true;
            if (_waitingRemoveAllRequests.TryGetValue(requestKey, out var waiting)
                && _operationTracker.GetOperation(waiting.WaitingId)?.Status == OperationStatus.Queued)
            {
                removeAllWaiterRecorded = true;
                return Accepted(new OperationStartResponse
                {
                    OperationId = waiting.WaitingId,
                    Status = OperationStartStatus.Queued
                });
            }
            // The queue checks the first service; the start checks every service and parks the run on
            // whichever is busy.
            var queueResponse = await _operationQueue.EnqueueAsync(
                OperationType.CorruptionRemoval, ConflictScope.Service(servicesToRemove[0]),
                "Corruption Removal (all services)", StartAllCorruptionRemovalAsync,
                new CorruptionRemovalRequestKey(cachedDetection.DetectionMethod),
                reportRefusal: false, notice: null, target: null);
            if (queueResponse.Status != OperationStartStatus.Queued)
            {
                return Accepted(new CacheOperationResponse
                {
                    Message = "Corruption removal started for all services",
                    OperationId = queueResponse.OperationId
                });
            }

            _logger.LogInformation("[CorruptionRemoval] All-services removal waiting as {OperationId}", queueResponse.OperationId);
            var waitingId = queueResponse.OperationId;
            _waitingRemoveAllRequests[requestKey] = new WaitingRemoveAll(
                waitingId,
                () => ReportWaitingRemoveAllEnded(waitingId, cachedDetection.DetectionMethod));
            removeAllWaiterRecorded = true;
            // The 202 body is this waiting id. The summary carries it too, including while
            // promotion has not registered a service row yet.
            RememberRemoveAllRun(removeAllClaim, waitingId);
            // A waiter that ended before the write above found no entry to report its ending from.
            if (_operationTracker.GetOperation(waitingId)?.Status.IsTerminal() == true)
            {
                ForgetWaitingRemoveAll(waitingId);
            }
            return Accepted(queueResponse);
        }
        finally
        {
            try
            {
                // Read after the waiter is recorded: a park that lands after this read sees the record and
                // drops its own claim. A promotion that published since this park leaves a newer generation.
                var parked = Interlocked.CompareExchange(ref parkedGeneration, 0, 0);
                if (parked != 0)
                {
                    await UnpublishRemoveAllScanAsync(removeAllClaim, () => removeAllClaimHeldByRun, parked);
                }
            }
            finally
            {
                if (gateHeld)
                {
                    _waitingRemoveAllGate.Release();
                }
            }
        }
    }

    private static HashSet<string>? ParseCsvValues(
        string? value,
        IEqualityComparer<string> comparer)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var values = value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .ToHashSet(comparer);
        return values.Count == 0 ? null : values;
    }

    internal static bool HasActiveCorruptionRemovalForScan(
        IEnumerable<OperationInfo> operations,
        Guid scanId) =>
        operations.Any(operation =>
            operation.Type == OperationType.CorruptionRemoval
            && operation.Metadata is RemovalMetrics { CorruptionScanId: { } activeScanId }
            && activeScanId == scanId);

    private bool WaitingRemoveAllWaitsFor(Guid scanId)
    {
        var prefix = $"{scanId}:";
        foreach (var entry in _waitingRemoveAllRequests)
        {
            if (entry.Key.StartsWith(prefix, StringComparison.Ordinal)
                && _operationTracker.GetOperation(entry.Value.WaitingId)?.Status == OperationStatus.Queued)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task PublishRemoveAllScanAsync(BulkCorruptionRemovalState state, Guid scanId)
    {
        await _removeAllRunPublication.WaitAsync();
        try
        {
            // Counted with the map write, before this lock is released. A later publish is a newer
            // generation, and a park that captured the earlier one does not remove that row.
            state.PublishedGeneration++;
            _removeAllRunScans[state] = scanId;
        }
        finally
        {
            _removeAllRunPublication.Release();
        }
    }

    private static async Task UnpublishRemoveAllScanAsync(
        BulkCorruptionRemovalState state,
        Func<bool> heldByRun,
        int? capturedGeneration = null)
    {
        await _removeAllRunPublication.WaitAsync();
        try
        {
            // A promotion that already published has a newer generation. This park leaves that claim.
            // The run sets the held flag before it releases this same lock, so a park already waiting
            // here also leaves the claim that run published.
            if (capturedGeneration is int captured && state.PublishedGeneration != captured)
            {
                return;
            }

            if (!heldByRun())
            {
                _removeAllRunScans.TryRemove(state, out _);
            }
        }
        finally
        {
            _removeAllRunPublication.Release();
        }
    }

    private static void ForgetWaitingRemoveAll(Guid operationId)
    {
        WaitingRemoveAll? ended = null;
        foreach (var entry in _waitingRemoveAllRequests)
        {
            // Removing the entry claims its report, so the queue's ending and a request that recorded
            // its waiter late never both send it.
            if (entry.Value.WaitingId == operationId && _waitingRemoveAllRequests.TryRemove(entry))
            {
                ended = entry.Value;
            }
        }

        // Promotion completes the waiting operation while the run still holds this id.
        // A cancel or a failed start completes it before that hold exists.
        var runHoldsId = false;
        foreach (var state in _removeAllRunScans.Keys)
        {
            if (state.ReportedOperationId == operationId && state.HeldByRun)
            {
                runHoldsId = true;
                break;
            }
        }

        if (!runHoldsId)
        {
            _removeAllRunIds.TryRemove(operationId, out _);
        }

        ended?.ReportEnded();
    }

    // The click that stored this waiting id leaves Removing only on an "all" completion. A promotion
    // that started the run completes the waiting row, and the run sends that completion itself.
    private void ReportWaitingRemoveAllEnded(Guid waitingId, CorruptionDetectionMethod detectionMethod)
    {
        if (_operationTracker.GetOperation(waitingId) is not { Status: not OperationStatus.Completed } waiting)
        {
            return;
        }

        var canceled = waiting.Status == OperationStatus.Canceled;
        var context = new Dictionary<string, object?>();
        AddReportedOperationId(context, waitingId);
        _notifications.NotifyAllFireAndForget(SignalREvents.CorruptionRemovalComplete,
            new CorruptionRemovalComplete(waiting.Status == OperationStatus.Skipped, "all",
                // A refusal or a nothing-to-do ending keeps the key its waiting row already shows.
                StageKey: canceled ? "signalr.corruptionRemove.canceled" : waiting.Message,
                OperationId: waitingId,
                DetectionMethod: detectionMethod.ToWireString(),
                Context: context,
                Canceled: canceled));
    }

    // A service that failed before it registered has no card of its own, so the warning names every such
    // service on the last card, whichever way that card ended, and adds each reason that carried a key; the
    // server log holds any other error. A run holds one warning per key, so several names share one warning,
    // and its key is chosen by the count because the card's warning values reach the text as strings.
    private async Task SetServicesFailedWarningAsync(Guid lastOperationId, BulkCorruptionRemovalState bulkState)
    {
        var context = new Dictionary<string, object?>
        {
            ["failedCount"] = bulkState.FailedServices,
            ["serviceCount"] = bulkState.ServiceCount
        };
        if (bulkState.UnstartedServices.Count == 0)
        {
            // Every failed service has its own red card; only a green last card needs the count.
            if (_operationTracker.GetOperation(lastOperationId)?.Status == OperationStatus.Completed)
            {
                await _operationStateService.SetRunWarningAsync(lastOperationId,
                    new RunWarning("common.notifications.warnings.servicesFailed", context));
            }
            return;
        }

        if (bulkState.UnstartedServices.Count == 1)
        {
            context["service"] = bulkState.UnstartedServices[0];
            await _operationStateService.SetRunWarningAsync(lastOperationId,
                new RunWarning("common.notifications.warnings.serviceNotStarted", context));
        }
        else
        {
            context["services"] = bulkState.UnstartedServices.ToList();
            await _operationStateService.SetRunWarningAsync(lastOperationId,
                new RunWarning("common.notifications.warnings.servicesNotStarted", context));
        }
        foreach (var errorKey in bulkState.UnstartedErrorKeys)
        {
            await _operationStateService.SetRunWarningAsync(lastOperationId,
                new RunWarning(errorKey, new Dictionary<string, object?>()));
        }
    }

    private static void RememberRemoveAllRun(BulkCorruptionRemovalState state, Guid operationId)
    {
        if (operationId == Guid.Empty || state.ReportedOperationId != Guid.Empty)
        {
            return;
        }

        state.ReportedOperationId = operationId;
        _removeAllRunIds.TryAdd(operationId, 0);
    }

    private static void AddReportedOperationId(Dictionary<string, object?> context, Guid reportedOperationId)
    {
        if (reportedOperationId == Guid.Empty)
        {
            return;
        }

        context["bulkOperationId"] = reportedOperationId.ToString("D");
    }

    internal static RemovalMetrics CreateCorruptionRemovalMetadata(
        CorruptionRemovalSelection selection) =>
        new()
        {
            EntityKey = selection.Service.ToLowerInvariant(),
            EntityName = selection.Service,
            EntityKind = "service",
            Service = selection.Service,
            DetectionMethod = selection.DetectionMethod,
            CorruptionScanId = selection.ScanId
        };

    internal static RemovalMetrics CreateServiceRemovalMetrics(string name) =>
        new() { EntityKey = name.ToLowerInvariant(), EntityName = name, EntityKind = "service" };

    private OperationRepair BuildCorruptionRepair(
        Guid operationId,
        DateTime startedAt,
        CorruptionRemovalSelection selection,
        IReadOnlyCollection<ResolvedDatasource> datasources,
        RemovalMetrics metrics)
    {
        var rewritesLogs = selection.DetectionMethod == CorruptionDetectionMethod.RepeatedMiss;
        return new OperationRepair
        {
            Id = operationId,
            Type = OperationType.CorruptionRemoval,
            Name = $"Corruption removal: {selection.Service}",
            StartedAt = startedAt,
            Target = new CacheRepairTarget { Service = selection.Service },
            Corruption = new CorruptionRepair
            {
                ScanId = selection.ScanId,
                ContractVersion = selection.ContractVersion,
                DetectionMethod = selection.DetectionMethod,
                Service = selection.Service
            },
            Removal = new RemovalRepair
            {
                EntityKey = metrics.EntityKey,
                EntityName = metrics.EntityName,
                EntityKind = metrics.EntityKind,
                Service = metrics.Service,
                EpicAppId = metrics.EpicAppId,
                DetectionMethod = selection.DetectionMethod,
                CorruptionScanId = selection.ScanId
            },
            Sources = datasources.Select(datasource => new OperationRepairSource
            {
                Datasource = datasource.Name,
                LogRoot = datasource.LogPath,
                CacheRoot = datasource.CachePath,
                KeyScheme = _capabilityService.GetKeySchemeWireValue(datasource),
                ReceiptPath = Path.Combine(
                    datasource.CachePath,
                    $".lancache-repair-{operationId:N}.json"),
                ResetLogPositions = rewritesLogs,
                RefreshDownloads = rewritesLogs,
                ReconcileCache = true,
                RefreshDetection = true,
                InvalidateCorruption = true,
                ApplyCorruptionCandidates = true
            }).ToList()
        };
    }

    internal static async Task<Guid> RevalidateAndRegisterCorruptionRemovalAsync(
        SemaphoreSlim mutationGate,
        Func<Task> revalidateCurrentAsync,
        Func<Guid> registerOperation)
    {
        await mutationGate.WaitAsync();
        try
        {
            await revalidateCurrentAsync();
            return registerOperation();
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private static List<ResolvedDatasource> ResolveDatasourcesForSelection(
        CorruptionRemovalSelection selection,
        IReadOnlyList<ResolvedDatasource> configuredDatasources) =>
        ResolveDatasources(selection.CandidatesByDatasource.Keys, configuredDatasources);

    private static List<ResolvedDatasource> ResolveDatasourcesForSelections(
        IEnumerable<CorruptionRemovalSelection> selections,
        IReadOnlyList<ResolvedDatasource> configuredDatasources) =>
        ResolveDatasources(
            selections.SelectMany(selection => selection.CandidatesByDatasource.Keys),
            configuredDatasources);

    private static List<ResolvedDatasource> ResolveDatasources(
        IEnumerable<string> datasourceNames,
        IReadOnlyList<ResolvedDatasource> configuredDatasources)
    {
        var configuredByName = configuredDatasources.ToDictionary(
            datasource => datasource.Name,
            StringComparer.OrdinalIgnoreCase);
        var requestedNames = datasourceNames
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var missing = requestedNames.Where(name => !configuredByName.ContainsKey(name)).ToList();
        if (missing.Count > 0)
        {
            throw new ConflictException(
                "One or more corruption candidates belong to a datasource that is no longer configured")
            {
                StageKey = "errors.corruption.datasourceGone"
            };
        }

        return requestedNames.Select(name => configuredByName[name]).ToList();
    }

    /// <summary>
    /// Verifies every datasource's cache and log directories are writable before a corruption
    /// removal starts. Returns the refusal to throw when a directory is read-only, or
    /// null when all datasources are writable. <paramref name="service"/> is included in the
    /// log line for the single-service path; pass null for the all-services path.
    /// </summary>
    private ValidationException? CheckDatasourcesWritable(
        IReadOnlyList<ResolvedDatasource> datasources,
        IReadOnlyCollection<CorruptionRemovalSelection> selections,
        string? service)
    {
        foreach (ResolvedDatasource datasource in datasources)
        {
            // One read of each folder's access: a refresh that lands during the check must not give a gate, a text
            // and a key from two different states.
            var cacheAccess = datasource.CacheWriteAccess;
            var logsAccess = datasource.LogsWriteAccess;
            var logsRequired = RequiresLogMutation(selections, datasource.Name);

            if (!HasRequiredWritePermissions(cacheAccess, logsAccess, logsRequired))
            {
                var cacheRemovable = ResolvedDatasource.FilesRemovable(cacheAccess == DirectoryWriteAccess.Writable, cacheAccess);
                var logsWritable = !logsRequired || logsAccess == DirectoryWriteAccess.Writable;
                var refused = new List<DirectoryWriteAccess>();
                var errors = new List<string>();
                // The removal only deletes in the cache folder, which a full disk allows; its log rewrite writes a new file.
                if (!cacheRemovable)
                {
                    refused.Add(cacheAccess);
                    errors.Add($"cache directory {CacheRouteGuards.FolderRefusal(cacheAccess)} ({datasource.CachePath})");
                }
                if (!logsWritable)
                {
                    refused.Add(logsAccess);
                    errors.Add($"logs directory {CacheRouteGuards.FolderRefusal(logsAccess)} ({datasource.LogPath})");
                }

                var refusal = CacheRouteGuards.WriteRefusal(
                    $"Cannot remove corrupted chunks for datasource '{datasource.Name}': {string.Join(" and ", errors)}.", refused);

                if (service != null)
                {
                    _logger.LogWarning("[CorruptionRemoval] Permission check failed for service {Service} on datasource {Datasource}: {Error}",
                        service, datasource.Name, refusal.Error);
                }
                else
                {
                    _logger.LogWarning("[CorruptionRemoval] Permission check failed on datasource {Datasource}: {Error}",
                        datasource.Name, refusal.Error);
                }

                // No values: a removal refused when the queue starts it keeps only the key on its card.
                return new ValidationException(refusal.Error) { StageKey = refusal.StageKey };
            }
        }

        return null;
    }

    internal static bool RequiresLogMutation(
        IEnumerable<CorruptionRemovalSelection> selections,
        string? datasourceName = null) =>
        selections.Any(selection => selection.CandidatesByDatasource.Any(pair =>
            (datasourceName == null || string.Equals(pair.Key, datasourceName, StringComparison.OrdinalIgnoreCase))
            && pair.Value.Any(candidate => candidate.Evidence is RepeatedMissCorruptionEvidence)));

    internal static bool HasRequiredWritePermissions(
        DirectoryWriteAccess cacheAccess,
        DirectoryWriteAccess logsAccess,
        bool logsRequired) =>
        ResolvedDatasource.FilesRemovable(cacheAccess == DirectoryWriteAccess.Writable, cacheAccess)
        && (!logsRequired || logsAccess == DirectoryWriteAccess.Writable);

    private static CorruptionRemovalCounts CopyRemovalCounts(CorruptionRemovalCounts counts) =>
        new()
        {
            UrlsRemoved = counts.UrlsRemoved,
            FilesDeleted = counts.FilesDeleted,
            LogLinesRemoved = counts.LogLinesRemoved,
            DownloadsDeleted = counts.DownloadsDeleted,
            LogEntriesDeleted = counts.LogEntriesDeleted,
            AlreadyMissing = counts.AlreadyMissing,
            Healed = counts.Healed,
            BytesFreed = counts.BytesFreed
        };

    private static void AddRemovalCounts(
        CorruptionRemovalCounts total,
        CorruptionRemovalCounts accepted)
    {
        total.UrlsRemoved = checked(total.UrlsRemoved + accepted.UrlsRemoved);
        total.FilesDeleted = checked(total.FilesDeleted + accepted.FilesDeleted);
        total.LogLinesRemoved = checked(total.LogLinesRemoved + accepted.LogLinesRemoved);
        total.DownloadsDeleted = checked(total.DownloadsDeleted + accepted.DownloadsDeleted);
        total.LogEntriesDeleted = checked(total.LogEntriesDeleted + accepted.LogEntriesDeleted);
        total.AlreadyMissing = checked(total.AlreadyMissing + accepted.AlreadyMissing);
        total.Healed = checked(total.Healed + accepted.Healed);
        total.BytesFreed = checked(total.BytesFreed + accepted.BytesFreed);
    }

    /// <summary>
    /// Shared state for an all-services corruption removal run. The per-service cores suppress
    /// their individual terminal SignalR emits and report into this instead, so the singleton
    /// notification card walks service by service as ONE running operation and completes exactly
    /// once with aggregated totals. Previously every service (and every datasource within it)
    /// raced its own completion onto the same card: mid-run "completed" checkpoints armed
    /// auto-dismiss timers, later events were dropped against the no-longer-running card, and
    /// the final state was whichever writer happened to land last.
    /// </summary>
    private sealed class BulkCorruptionRemovalState
    {
        public int ServiceCount { get; set; }
        public int ServiceIndex; // 1-based position of the service currently running
        public int SucceededServices;
        public int FailedServices;
        // The services that failed before they registered a step, so they have no card of their own.
        public readonly List<string> UnstartedServices = new();
        public readonly List<string> UnstartedErrorKeys = new();
        public bool Canceled;
        public Guid LastOperationId;
        // The id on the 202 and on CorruptionRemovalComplete. The last service's operation is a different id.
        public Guid ReportedOperationId;
        public bool HeldByRun;
        // Bumped under the publication lock each time this request publishes its scan claim.
        public int PublishedGeneration;
        public CorruptionRemovalCounts Totals { get; } = new();
    }

    // A waiting Remove all's id, and how its request reports an ending that ran no service.
    private sealed record WaitingRemoveAll(Guid WaitingId, Action ReportEnded);

    // The scan a one-service removal removes every candidate of when it starts. Requests of the same detection
    // method joined to its waiting card merge their scan into it.
    private sealed class CorruptionRemovalRequest(Guid scanId, string scanStartedUtc)
    {
        private readonly object _sync = new();
        private Guid _scanId = scanId;
        private string _scanStartedUtc = scanStartedUtc;

        public void Merge(Guid scanId, string scanStartedUtc)
        {
            lock (_sync)
            {
                // Only a newer scan replaces the card's: a start on an older one fails closed for every request
                // on the card. A request validated just before a newer scan replaced its own can arrive after
                // the newer one's. The start times are canonical UTC text, so ordinal order is time order.
                if (string.CompareOrdinal(scanStartedUtc, _scanStartedUtc) > 0)
                {
                    _scanId = scanId;
                    _scanStartedUtc = scanStartedUtc;
                }
            }
        }

        public Guid Read()
        {
            lock (_sync)
            {
                return _scanId;
            }
        }
    }

    internal static StructuralRemovalCompletion ValidateStructuralRemovalCompletion(
        Dictionary<string, object?> context,
        int expectedCandidateCount)
    {
        string[] expectedKeys =
        [
            "detectionMethod", "count", "files", "alreadyMissing", "healed",
            "keyVerificationSkipped", "bytesFreed"
        ];
        if (context.Count != expectedKeys.Length
            || expectedKeys.Any(key => !context.ContainsKey(key))
            || !TryReadContextString(context["detectionMethod"], out var method)
            || !string.Equals(method, "structural", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Structural removal returned an invalid completion shape");
        }

        var count = ReadRequiredNonNegativeCount(context, "count");
        var files = ReadRequiredNonNegativeCount(context, "files");
        var alreadyMissing = ReadRequiredNonNegativeCount(context, "alreadyMissing");
        var healed = ReadRequiredNonNegativeCount(context, "healed");
        var keyVerificationSkipped = ReadRequiredNonNegativeCount(context, "keyVerificationSkipped");
        var bytesFreed = ReadRequiredNonNegativeCount(context, "bytesFreed");
        long resolvedCount;
        try
        {
            resolvedCount = checked(files + alreadyMissing + healed);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("Structural removal totals overflowed", ex);
        }
        if (keyVerificationSkipped != 0
            || count != expectedCandidateCount
            || resolvedCount != count)
        {
            throw new InvalidDataException("Structural removal totals did not match the server-owned selection");
        }

        return new StructuralRemovalCompletion(count, files, alreadyMissing, healed, bytesFreed);
    }

    private static long ReadRequiredNonNegativeCount(
        Dictionary<string, object?> context,
        string key)
    {
        if (!context.TryGetValue(key, out var value))
        {
            throw new InvalidDataException($"Structural removal field '{key}' was missing");
        }

        var count = value switch
        {
            JsonElement element when element.ValueKind == JsonValueKind.Number
                && element.TryGetInt64(out var parsed) => parsed,
            long longValue => longValue,
            int intValue => intValue,
            _ => throw new InvalidDataException($"Structural removal field '{key}' was not an integer")
        };
        return count >= 0
            ? count
            : throw new InvalidDataException($"Structural removal field '{key}' was negative");
    }

    private static bool TryReadContextString(object? value, out string? text)
    {
        text = value switch
        {
            JsonElement element when element.ValueKind == JsonValueKind.String => element.GetString(),
            string stringValue => stringValue,
            _ => null
        };
        return text != null;
    }

    internal sealed record StructuralRemovalCompletion(
        long Count,
        long Files,
        long AlreadyMissing,
        long Healed,
        long BytesFreed);

    /// <summary>
    /// Shared per-service corruption-removal core: registers a tracked operation, emits the
    /// start notification, runs the corruption-remove Rust binary across every datasource with
    /// progress monitoring, and completes the operation. A repeated-miss removal rewrites the logs
    /// only in each datasource's own locked log step. Caller responsibilities (NOT done here):
    /// conflict/permission checks and the HTTP response. Refusals before registration (a
    /// capability denial, a stalled log mount, or a stale or missing scan from
    /// <see cref="RevalidateAndRegisterCorruptionRemovalAsync"/>) throw to the caller without
    /// registering an operation. After registration, cancellation completes the operation as
    /// canceled and rethrows <see cref="OperationCanceledException"/> so the all-services loop can
    /// break, while non-cancellation failures complete the operation as failed and return false so
    /// the all-services loop continues with the next service. <paramref name="onRegistered"/> fires
    /// synchronously with the operationId the moment the operation is registered.
    /// When <paramref name="bulk"/> is provided (all-services run) the terminal SignalR emit is
    /// suppressed - the bulk loop emits ONE aggregated completion after the last service - and
    /// every event context carries serviceIndex/serviceCount so the card shows which service is
    /// being worked and how far through the run it is. Returns true when every datasource
    /// succeeded for this service.
    /// </summary>
    private async Task<bool> RunCorruptionRemovalCoreAsync(
        CorruptionRemovalSelection selection,
        List<ResolvedDatasource> datasources,
        Action<Guid>? onRegistered = null,
        BulkCorruptionRemovalState? bulk = null)
    {
        // Execution-time revalidation: this core can run from queue promotion long after
        // the endpoint's check, and it deletes cache files located via the key recipe.
        string? capabilityDenial = await _capabilityService.CheckAllCanMapLogicalObjectsAsync();
        if (capabilityDenial != null)
        {
            _logger.LogWarning("[CorruptionRemoval] Aborting removal: {Reason}", capabilityDenial);
            throw new ValidationException(capabilityDenial)
            {
                StageKey = "errors.corruption.keySchemeUnavailable"
            };
        }

        var service = selection.Service;
        // Create CancellationTokenSource and register with unified operation tracker for cancel support
        var cts = new CancellationTokenSource();
        var cancellationToken = cts.Token;
        var metadata = CreateCorruptionRemovalMetadata(selection);
        var serviceName = service;
        var startedAt = DateTime.UtcNow;
        var totals = new CorruptionRemovalCounts();
        var terminalTotals = new CorruptionRemovalCounts();
        var terminalCompletion = new TaskCompletionSource<OperationTerminalInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serviceIndex = bulk?.ServiceIndex;
        var serviceCount = bulk?.ServiceCount;
        var detectionMethod = selection.DetectionMethod;
        Guid operationId = Guid.Empty;
        operationId = await RevalidateAndRegisterCorruptionRemovalAsync(
            _corruptionSnapshotMutationGate,
            async () =>
            {
                await _corruptionDetectionService.GetCurrentDetectionByScanIdAsync(selection.ScanId);
            },
            () => _operationTracker.RegisterOperation(
                OperationType.CorruptionRemoval,
                $"Corruption removal: {service}",
                cts,
                metadata,
                onTerminalEmit: info =>
                {
                // In an all-services run the terminal emit belongs to the bulk loop (one
                // aggregated completion after the last service). Emitting per service here is
                // what made completions race each other on the singleton notification card.
                if (bulk != null)
                {
                    if (info.Canceled)
                        bulk.Canceled = true;
                    else if (info.Success)
                        bulk.SucceededServices++;
                    else
                        bulk.FailedServices++;
                    AddRemovalCounts(bulk.Totals, terminalTotals);
                    terminalCompletion.TrySetResult(info);
                    return Task.CompletedTask;
                }

                terminalCompletion.TrySetResult(info);

                if (info.Canceled)
                {
                    return _notifications.NotifyAllAsync(SignalREvents.CorruptionRemovalComplete,
                            new CorruptionRemovalComplete(false, serviceName,
                                StageKey: "signalr.corruptionRemove.canceled",
                                OperationId: operationId,
                                DetectionMethod: detectionMethod.ToWireString(),
                                Canceled: true));
                }

                if (!info.Success)
                {
                    // The run's own key and values, read inside CompleteOperation after onCompleting set them: the
                    // card prefers an event's error, which is a key here and has no values of its own. The
                    // tracker's generic failure reads as this removal's own failure line.
                    var failedRun = _operationTracker.GetOperation(operationId)!;
                    return _notifications.NotifyAllAsync(SignalREvents.CorruptionRemovalComplete,
                        new CorruptionRemovalComplete(false, serviceName,
                            StageKey: failedRun.Message == "signalr.generic.failed"
                                ? "signalr.corruptionRemove.failed.generic"
                                : failedRun.Message,
                            OperationId: operationId,
                            Context: failedRun.FailureReason is { } reason
                                ? new Dictionary<string, object?>(reason.Context)
                                : null,
                            DetectionMethod: detectionMethod.ToWireString()));
                }

                // Success carries the Rust binary's real numbers (harvested from its final
                // progress checkpoint) instead of a generic "successfully removed" line.
                return CorruptionDetectionService.AnythingRemoved(terminalTotals)
                    ? _notifications.NotifyAllAsync(SignalREvents.CorruptionRemovalComplete,
                        new CorruptionRemovalComplete(true, serviceName,
                            StageKey: selection.DetectionMethod == CorruptionDetectionMethod.Structural
                                ? "signalr.corruptionRemove.completeStructural"
                                : "signalr.corruptionRemove.complete",
                            OperationId: operationId,
                            Context: CorruptionDetectionService.BuildRemovalContext(terminalTotals, serviceName),
                            DetectionMethod: detectionMethod.ToWireString()))
                    : _notifications.NotifyAllAsync(SignalREvents.CorruptionRemovalComplete,
                        new CorruptionRemovalComplete(true, serviceName,
                            StageKey: "signalr.corruptionRemove.noChunksFoundService",
                            OperationId: operationId,
                            Context: new Dictionary<string, object?> { ["service"] = serviceName },
                            DetectionMethod: detectionMethod.ToWireString()));
                },
                startedAt: startedAt,
                ownerCompletes: true,
                target: service));

        // The caller gets the id now, so a cancel during the prepare ends a run the caller already reported.
        // Remove all names this card in its canceled summary, so the id is recorded before the prepare can end.
        // A request parked behind the run names the service step running now, and registering a step ends
        // no operation, so nothing else would re-check it.
        if (bulk != null)
        {
            bulk.LastOperationId = operationId;
            _operationTracker.NotifyBlockerCleared();
        }
        onRegistered?.Invoke(operationId);

        try
        {
            await _corruptionDetectionService.PrepareRepairAsync(
                BuildCorruptionRepair(operationId, startedAt, selection, datasources, metadata),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // X while the repair waited to be prepared: nothing ran, and the person's cancel is gray.
            // Rethrown as the main cancel path does, so Remove all stops and the single-service start does not queue the removal again.
            _operationTracker.CompleteOperation(operationId, success: false, canceled: true);
            await terminalCompletion.Task;
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CorruptionRemoval] Failed to prepare repair for operation {OperationId} (service {Service})", operationId, service);
            _operationTracker.CompleteOperation(operationId, success: false, error: "signalr.generic.failed",
                onCompleting: operation => operation.ErrorDetail = ex.Message);
            await terminalCompletion.Task;
            return false;
        }

        // The removal writes a checkpoint for every file it removes, and every browser gets each
        // send, so the live broadcast goes out on a stage change or at most every 250 ms while the
        // tracker takes every checkpoint; a checkpoint held by the interval goes out when it ends.
        var progressEmitGate = new ProgressEmitGate();

        async Task FinishAndCompleteAsync(bool success, bool canceled, RunWarning? failureReason)
        {
            // The held checkpoint goes out before the run's ending.
            await progressEmitGate.FlushAsync();
            OperationInfo? operation = _operationTracker.GetOperation(operationId);
            bool terminalWon = operation?.Status.IsTerminal() == true;
            bool finalSuccess = terminalWon ? operation!.Success : success;
            bool finalCanceled = terminalWon ? operation!.Canceled : canceled;
            // An ending that already landed keeps its own message and failure reason.
            string? finalError = terminalWon
                ? finalSuccess || finalCanceled ? null : operation!.Message
                : failureReason?.StageKey;

            await _corruptionDetectionService.FinishRepairAsync(
                operationId,
                finalSuccess,
                finalCanceled,
                finalError,
                terminalWon ? (finalError is null ? null : operation!.FailureReason) : failureReason);
            await _cacheService.UpdateCachedScanAfterRunAsync(operationId);

            var finalCounts = CopyRemovalCounts(totals);
            _operationTracker.CompleteOperation(
                operationId,
                finalSuccess,
                failureReason?.StageKey,
                finalCanceled,
                onCompleting: operation =>
                {
                    terminalTotals = finalCounts;
                    if (failureReason is not null) operation.FailureReason = failureReason;
                });
        }

        // Send start notification via SignalR
        var startContext = new Dictionary<string, object?>
        {
            ["service"] = service,
            ["detectionMethod"] = detectionMethod.ToWireString()
        };
        var startStageKey = selection.DetectionMethod == CorruptionDetectionMethod.Structural
            ? "signalr.corruptionRemove.startingStructural"
            : "signalr.corruptionRemove.starting";
        if (bulk != null)
        {
            startContext["serviceIndex"] = serviceIndex;
            startContext["serviceCount"] = serviceCount;
            startStageKey = selection.DetectionMethod == CorruptionDetectionMethod.Structural
                ? "signalr.corruptionRemove.startingStructuralService"
                : "signalr.corruptionRemove.startingService";
        }

        _notifications.NotifyAllFireAndForget(SignalREvents.CorruptionRemovalStarted,
            new CorruptionRemovalStarted(
                service,
                operationId,
                startStageKey,
                DateTime.UtcNow,
                startContext,
                detectionMethod.ToWireString()));

        var failedDatasources = new List<string>();
        try
        {
            // Revalidate the scan-bound candidate IDs at operation start. This closes
            // the queue-promotion window and prevents a newly completed scan from
            // being interpreted through an older in-memory selection.
            selection = await _corruptionDetectionService.GetRemovalSelectionAsync(
                selection.ScanId,
                service,
                selection.CandidateIds,
                cancellationToken);

            // Update tracking
            _operationTracker.UpdateProgress(operationId, 0, "signalr.corruptionRemove.starting");

            _logger.LogInformation("[CorruptionRemoval] Processing {Count} datasource(s) for service {Service}",
                datasources.Count, service);
            bool allSucceeded = true;
            string? lastError = null;
            Exception? firstFailure = null;
            var finishedDatasources = 0;
            var rewritesLogs = selection.DetectionMethod == CorruptionDetectionMethod.RepeatedMiss;
            long progressRevision = 0;

            var datasourceCount = datasources.Count;
            for (var datasourceIndex = 0; datasourceIndex < datasourceCount; datasourceIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Copy for the async progress closure: the for variable is shared across
                // iterations and a late callback must not see the next iteration's index.
                var dsIndex = datasourceIndex;
                var datasource = datasources[datasourceIndex];

                var logsPath = datasource.LogPath;
                var cachePath = datasource.CachePath;
                var progressFilePath = Path.Combine(_pathResolver.GetOperationsDirectory(),
                    $"corruption_removal_{operationId}_{datasource.Name}.json");
                var evidenceFilePath = CorruptionDetectionService.EvidenceFilePath(
                    _pathResolver.GetOperationsDirectory(),
                    operationId,
                    datasource.Name);

                _logger.LogInformation("[CorruptionRemoval] Processing datasource '{Datasource}' (logs: {LogsPath}, cache: {CachePath})",
                    datasource.Name, logsPath, cachePath);

                // `remove` deletes cache files only, so a repeated-miss removal has no reopen check
                // here; its log step prepares its own under the log lock.
                NginxReopenCheck? reopenCheck = null;
                var childStarted = false;
                var reopenCompleted = false;
                try
                {
                    if (!rewritesLogs)
                    {
                        reopenCheck = await _nginxLogRotationService.PrepareReopenCheckAsync(
                            new[] { datasource },
                            Array.Empty<string>(),
                            expectsPublication: false,
                            cancellationToken);
                    }

                    var evidence = new CorruptionRemovalEvidence
                    {
                        ContractVersion = selection.ContractVersion,
                        DetectionMethod = selection.DetectionMethod,
                        ScanId = selection.ScanId,
                        ScanStartedUtc = selection.ScanStartedUtc,
                        Threshold = selection.DetectionMethod == CorruptionDetectionMethod.RepeatedMiss
                            ? selection.Threshold
                            : null,
                        Datasource = datasource.Name,
                        Candidates = selection.CandidatesByDatasource[datasource.Name]
                            .Select(candidate => new CorruptionCandidate
                            {
                                CandidateId = candidate.CandidateId,
                                Datasource = candidate.Datasource,
                                Service = candidate.Service,
                                ExactPaths = candidate.ExactPaths.ToList(),
                                Evidence = candidate.Evidence
                            })
                            .ToList()
                    };

                    await _corruptionDetectionService.StartWorkAsync(
                        operationId,
                        datasource.Name,
                        cancellationToken);
                    // Written only once the source is authorized, so a cancel while StartWorkAsync
                    // waits leaves no file; the repair deletes it after it no longer needs it.
                    Directory.CreateDirectory(_pathResolver.GetOperationsDirectory());
                    await System.IO.File.WriteAllTextAsync(
                        evidenceFilePath,
                        JsonSerializer.Serialize(evidence),
                        cancellationToken);
                    childStarted = true;

                    async Task RelayProgressAsync(CorruptionRemovalProgressData progress)
                    {
                        // "completed" checkpoints are DATA for the terminal emit, not live
                        // progress: relaying them fired once per datasource and per service,
                        // flipping the notification card to completed while work was still
                        // running - the reason completions never displayed reliably. The
                        // tracker's CompleteOperation / the bulk loop own the completion.
                        // "failed" checkpoints still relay: they carry the rich errorDetail
                        // (error.fatal) that the generic terminal failure message lacks.
                        if (progress.Status == "completed")
                        {
                            return;
                        }

                        // One continuous 0-100 across all datasources instead of the bar
                        // snapping back to zero when the next datasource starts.
                        var overallPercent = (dsIndex * 100.0 + progress.PercentComplete) / datasourceCount;

                        // Every progress context names the service (the Rust stage contexts
                        // don't), plus the run position during an all-services removal.
                        var context = progress.Context == null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(progress.Context);
                        context["service"] = service;
                        context["detectionMethod"] = detectionMethod.ToWireString();
                        if (bulk != null)
                        {
                            context["serviceIndex"] = serviceIndex;
                            context["serviceCount"] = serviceCount;
                        }

                        var accepted = false;
                        var filesProcessed = progress.FilesProcessed;
                        var totalFiles = progress.TotalFiles;
                        _operationTracker.UpdateProgress(operationId, overallPercent, progress.StageKey ?? "",
                            onProgress: _ =>
                            {
                                metadata.FilesProcessed = filesProcessed;
                                metadata.TotalFiles = totalFiles;
                                accepted = true;
                            });
                        if (!accepted) return;
                        await progressEmitGate.EmitAsync(progress.StageKey ?? string.Empty, ++progressRevision, async () =>
                        {
                            // A held checkpoint goes out up to one interval later, and a force stop can end
                            // the run from outside in between.
                            if (_operationTracker.GetOperation(operationId) is not { CompletedFlag: 0 } run
                                || run.Status.IsTerminal())
                            {
                                return;
                            }

                            // Send progress notification via SignalR
                            await _notifications.NotifyAllAsync(SignalREvents.CorruptionRemovalProgress,
                                new CorruptionRemovalProgress(
                                    service,
                                    operationId,
                                    progress.Status,
                                    progress.StageKey ?? string.Empty,
                                    DateTime.UtcNow,
                                    progress.FilesProcessed,
                                    progress.TotalFiles,
                                    overallPercent,
                                    context,
                                    detectionMethod.ToWireString()));
                        });
                    }

                    // `remove` and the log step after it run with the scheme read once here.
                    var keyScheme = _capabilityService.GetKeySchemeWireValue(datasource);

                    // Hybrid transport (mirrors CacheClearingService): the stdout progress event
                    // from corruption_manager is a zero-latency wake-up that triggers exactly one
                    // read of the (Rust-side-unchanged) progress file, replacing the previous
                    // standalone Task.Run poll-every-500ms loop.
                    var result = await _rustProcessHelper.RunCorruptionManagerAsync(
                        rewritesLogs ? "remove" : "remove-structural",
                        logsPath,
                        cachePath,
                        service: service,
                        evidenceFile: evidenceFilePath,
                        progressFile: progressFilePath,
                        keyScheme: keyScheme,
                        sliceSizeBytes: _stateService.GetCacheSliceSizeBytes(),
                        cancellationToken: cancellationToken,
                        operationId: operationId,
                        onProgressEvent: async _ =>
                        {
                            var progress = await _rustProcessHelper.ReadProgressFileAsync<CorruptionRemovalProgressData>(progressFilePath);
                            if (progress == null)
                            {
                                return;
                            }

                            await RelayProgressAsync(progress);
                        },
                        configureProcess: reopenCheck is null
                            ? null
                            : process => NginxLogRotationService.AttachPublicationCheck(reopenCheck, process));

                    // Harvest this datasource's outcome numbers from the final checkpoint
                    // before the finally below deletes the file. Both Rust remove flows persist
                    // {count, files} in their 100% checkpoint.
                    if (result.Success)
                    {
                        var finalProgress = await _rustProcessHelper.ReadProgressFileAsync<CorruptionRemovalProgressData>(progressFilePath);
                        if (finalProgress is not { Status: "completed", Context: not null })
                        {
                            throw new InvalidDataException(
                                "Corruption removal exited without a completed outcome checkpoint");
                        }

                        var acceptedCounts = new CorruptionRemovalCounts();
                        if (!rewritesLogs)
                        {
                            var reopenResult = await _nginxLogRotationService.CompleteReopenCheckAsync(
                                reopenCheck!,
                                physicalChange: false,
                                cancellationToken);
                            reopenCompleted = true;
                            if (!reopenResult.Success)
                            {
                                throw new IOException(reopenResult.ErrorMessage!);
                            }

                            var outcome = ValidateStructuralRemovalCompletion(
                                finalProgress.Context,
                                selection.CandidatesByDatasource[datasource.Name].Count);
                            acceptedCounts.UrlsRemoved = outcome.Count;
                            acceptedCounts.FilesDeleted = outcome.Files;
                            acceptedCounts.AlreadyMissing = outcome.AlreadyMissing;
                            acceptedCounts.Healed = outcome.Healed;
                            acceptedCounts.BytesFreed = outcome.BytesFreed;
                        }
                        else
                        {
                            acceptedCounts.UrlsRemoved = CorruptionDetectionService.ReadContextCount(finalProgress.Context, "count");
                            acceptedCounts.FilesDeleted = CorruptionDetectionService.ReadContextCount(finalProgress.Context, "files");
                        }

                        // Accepted before the log step, so a failure after `remove` rolls the log
                        // step forward in the repair.
                        await _corruptionDetectionService.SaveRemovalSourceAsync(
                            operationId,
                            datasource.Name,
                            selection.CandidatesByDatasource[datasource.Name]
                                .Select(candidate => candidate.CandidateId)
                                .ToList(),
                            acceptedCounts,
                            CancellationToken.None);
                        AddRemovalCounts(totals, acceptedCounts);

                        if (rewritesLogs)
                        {
                            AddRemovalCounts(totals, await _corruptionDetectionService.RunCorruptionLogStepAsync(
                                operationId,
                                datasource,
                                service,
                                evidenceFilePath,
                                keyScheme,
                                RelayProgressAsync,
                                cancellationToken));
                        }
                    }

                    var currentTotals = CopyRemovalCounts(totals);
                    var currentOperation = _operationTracker.GetOperation(operationId);
                    if (currentOperation != null)
                    {
                        _operationTracker.UpdateProgress(operationId, currentOperation.PercentComplete, currentOperation.Message,
                            onProgress: _ => terminalTotals = currentTotals);
                    }

                    if (result.Success)
                    {
                        _logger.LogInformation("[CorruptionRemoval] Completed for service {Service} on datasource '{Datasource}'",
                            service, datasource.Name);
                        finishedDatasources++;
                    }
                    else
                    {
                        if (reopenCheck is not null)
                        {
                            var reopenResult = await _nginxLogRotationService.CompleteReopenCheckAsync(
                                reopenCheck,
                                physicalChange: false,
                                CancellationToken.None);
                            reopenCompleted = true;
                            if (!reopenResult.Success)
                            {
                                throw new AggregateException(
                                    new InvalidOperationException(result.Error),
                                    new IOException(reopenResult.ErrorMessage!));
                            }
                        }

                        _logger.LogError("[CorruptionRemoval] Failed for service {Service} on datasource '{Datasource}': {Error}",
                            service, datasource.Name, result.Error);
                        allSucceeded = false;
                        lastError = result.Error;
                        failedDatasources.Add(datasource.Name);
                    }
                }
                catch (Exception error)
                {
                    Exception failure = error;
                    if (reopenCheck is not null && childStarted && !reopenCompleted)
                    {
                        var reopenResult = await _nginxLogRotationService.CompleteReopenCheckAsync(
                            reopenCheck,
                            physicalChange: false,
                            CancellationToken.None);
                        reopenCompleted = true;
                        if (!reopenResult.Success)
                        {
                            // A failed reopen after the person's stop is logged and the run still ends as the cancel the
                            // person asked for, as the log step's does.
                            if (error is OperationCanceledException && cancellationToken.IsCancellationRequested)
                            {
                                _logger.LogWarning(
                                    "[CorruptionRemoval] Could not reopen nginx after a canceled removal: {Error}",
                                    reopenResult.ErrorMessage);
                                throw;
                            }
                            failure = new AggregateException(
                                error,
                                new IOException(reopenResult.ErrorMessage!));
                        }
                    }

                    // A cancel or the app's stop ends the run; any other failure leaves the other datasources to run.
                    if (error is OperationCanceledException)
                    {
                        ExceptionDispatchInfo.Throw(failure);
                    }

                    _logger.LogError(failure, "[CorruptionRemoval] Failed for service {Service} on datasource '{Datasource}'",
                        service, datasource.Name);
                    allSucceeded = false;
                    lastError = failure.Message;
                    firstFailure ??= failure;
                    failedDatasources.Add(datasource.Name);
                }
                finally
                {
                    if (reopenCheck is not null)
                    {
                        await reopenCheck.DisposeAsync();
                    }
                    await _rustProcessHelper.DeleteTempFileAsync(progressFilePath);
                }
            }

            // Nothing finished anywhere: the first failure ends the run, so a refusal keeps its own text.
            if (firstFailure is not null && finishedDatasources == 0)
            {
                ExceptionDispatchInfo.Throw(firstFailure);
            }

            if (allSucceeded)
            {
                _logger.LogInformation("Corruption removal completed for service: {Service} across all datasources", service);
                await FinishAndCompleteAsync(success: true, canceled: false, failureReason: null);
            }
            else if (finishedDatasources > 0)
            {
                // Some datasources removed their chunks: the removal worked, with errors. The repair's full scan
                // checks a failed datasource that was never accepted, and the repair finishes the log step of one
                // whose cache files went.
                _logger.LogWarning("Corruption removal for service {Service} failed on {Datasources}: {Error}",
                    service, string.Join(", ", failedDatasources), lastError);
                await _operationStateService.SetRunWarningAsync(operationId, new RunWarning(
                    "common.notifications.warnings.datasourcesFailed",
                    new Dictionary<string, object?> { ["datasources"] = string.Join(", ", failedDatasources) }));
                await FinishAndCompleteAsync(success: true, canceled: false, failureReason: null);
            }
            else
            {
                _logger.LogError("Corruption removal failed for service {Service}: {Error}", service, lastError);
                RunWarning? failureReason = lastError == RustProcessHelper.SilenceStopStageKey
                    ? new RunWarning(RustProcessHelper.SilenceStopStageKey, new Dictionary<string, object?>())
                    : lastError is null
                        ? null
                        : new RunWarning(
                            "signalr.corruptionRemove.error.fatal",
                            new Dictionary<string, object?> { ["errorDetail"] = lastError });
                await FinishAndCompleteAsync(success: false, canceled: false, failureReason);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Corruption removal canceled for service: {Service}", service);
            if (failedDatasources.Count > 0)
            {
                // A datasource that already failed may keep its corrupted files; the canceled card names it.
                await _operationStateService.SetRunWarningAsync(operationId, new RunWarning(
                    "common.notifications.warnings.datasourcesFailed",
                    new Dictionary<string, object?> { ["datasources"] = string.Join(", ", failedDatasources) }));
            }
            await FinishAndCompleteAsync(success: false, canceled: true, failureReason: null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during corruption removal for service: {Service}", service);
            RunWarning failureReason = ScheduledServiceBase.RefusalReason(ex) is { } refusalReason
                ? refusalReason
                : new RunWarning(
                    "signalr.corruptionRemove.error.fatal",
                    new Dictionary<string, object?> { ["errorDetail"] = ex.Message });
            await FinishAndCompleteAsync(success: false, canceled: false, failureReason);
        }
        var terminal = await terminalCompletion.Task;
        // X or a force stop on this service stops Remove all whatever the service's ending: a successful ending reports no
        // cancel and a failure clears the run's cancel mark, so the person's stop is read from the token it canceled.
        if (terminal.Canceled || cancellationToken.IsCancellationRequested)
            throw new OperationCanceledException(cancellationToken);
        return terminal.Success;

    }

    /// <summary>
    /// Returns the subset of <paramref name="names"/> whose removal path under the current
    /// cache-removal mode is <see cref="ServiceRemovalPath.NoLog"/>.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("services/no-log")]
    [ProducesResponseType(typeof(NoLogServicesResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetNoLogServicesAsync(
        [FromQuery] string[]? names,
        CancellationToken cancellationToken)
    {
        var mode = _stateService.GetCacheRemovalMode();
        if (names is null || names.Length == 0 || mode == CacheRemovalMode.Fast)
        {
            return Ok(new NoLogServicesResponse { Services = [] });
        }

        var noLogServices = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawName in names)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            var serviceName = rawName.Trim();
            if (!seen.Add(serviceName))
            {
                continue;
            }

            try
            {
                ServiceRemovalPath path = await _cacheService.RemovalPaths.DecideAsync(serviceName, mode, cancellationToken);
                if (path == ServiceRemovalPath.NoLog)
                {
                    noLogServices.Add(serviceName);
                }
            }
            catch (ConflictException ex) when (ex.StageKey == "signalr.serviceRemove.noLogRefused")
            {
                // Refused names stay in the batch and fail with their refusal reason on removal.
            }
        }

        return Ok(new NoLogServicesResponse { Services = noLogServices });
    }

    /// <summary>
    /// Removes every cached file for one service across all datasources.
    /// </summary>
    /// <remarks>
    /// Also removes its access-log entries and database rows. Unlike the corruption-removal
    /// endpoints this is not scan-bound, it deletes everything currently cached for the service,
    /// corrupted or not, which is why the caller must declare
    /// <see cref="CacheRemovalScope.CacheFiles"/>.
    /// </remarks>
    /// <param name="scope">Must be <see cref="CacheRemovalScope.CacheFiles"/>; any other value is refused.</param>
    [Authorize(Policy = "AccountHolder")]
    [HttpDelete("services/{name}")]
    [ProducesResponseType(typeof(CacheOperationResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> ClearServiceCacheAsync(
        string name,
        [FromQuery] string? scope = null,
        [FromQuery] long? maxFiles = null,
        [FromQuery] long? maxBytes = null)
    {
        var scopeError = EnsureCacheFileScopeDeclared(_logger, scope, $"[ClearServiceCache] service '{name}':");
        if (scopeError != null)
        {
            return scopeError;
        }

        BadRequestObjectResult? capabilityError = await DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
        if (capabilityError != null)
        {
            return capabilityError;
        }

        // CRITICAL: Check write permissions BEFORE starting the operation
        // This prevents operations from failing partway through due to permission issues
        var permissionError = await EnsureDirectoriesWritable(
            _pathResolver, _logger, "remove service from cache", $"[ClearServiceCache] service '{name}':", CancellationToken.None);
        if (permissionError != null)
        {
            return permissionError;
        }

        if (maxFiles.HasValue != maxBytes.HasValue
            || (maxFiles.HasValue && (maxFiles.Value < 0 || maxBytes!.Value < 0)))
        {
            return BadRequest(ApiResponse.Error("maxFiles and maxBytes must both be provided and at least 0."));
        }

        // Read now: the request's services are gone when the wait-queue starts a parked removal, and the
        // daemon is a singleton that outlives them.
        var prefillDaemon = name.ToPrefillPlatform() is { } prefillPlatform
            ? PrefillDaemonServiceBase.ResolveDaemon(_services, prefillPlatform)
            : null;

        if (maxFiles.HasValue)
        {
            await _cacheService.RemovalPaths.RequirePathAsync(name, ServiceRemovalPath.NoLog);
            return await EnqueueUnmappedFileRemovalAsync(
                new UnmappedFilesLimits(maxFiles.Value, maxBytes!.Value),
                ConflictScope.Service(name).Key,
                prefillDaemon);
        }

        // Wait-queue model: the queue checks and starts under one lock, so two requests sent
        // together cannot both start; one that conflicts with another operation, or that arrives while a
        // prefill run of its platform runs, is parked (visible waiting card), never 409'd.
        OperationStartResponse queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.ServiceRemoval, ConflictScope.Service(name),
            $"Service Removal ({name})", () => StartServiceRemovalAsync(name, prefillDaemon), OperationRequestKey.Plain,
            reportRefusal: false, notice: null, target: name);
        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        return Accepted(new CacheOperationResponse
        {
            Message = $"Started removal of {name} service from cache",
            OperationId = queueResponse.OperationId,
            ServiceName = name,
            Status = OperationStatus.Running
        });
    }

    // Dedicated start method so the wait-queue can run it verbatim at promotion time without
    // capturing the HTTP request's cancellation token in the removal lambdas.
    private async Task<Guid?> StartServiceRemovalAsync(string name, PrefillDaemonServiceBase? prefillDaemon)
    {
        // The removal deletes every prefill cached record of its platform when it ends, so it waits for a prefill run
        // of that platform to end first.
        prefillDaemon?.BlockWhileRunning(ConflictScope.Service(name));

        _logger.LogInformation("Starting background service removal for: {Service}", name);

        CacheRemovalMode mode = default;
        RemovalMetrics metrics = CreateServiceRemovalMetrics(name);
        return await TrackedRemovalOperationRunner.StartAsync(
            _operationTracker,
            _notifications,
            new RemovalOperationConfig<CacheManagementService.ServiceCacheRemovalReport>(
                OperationType: OperationType.ServiceRemoval,
                OperationLabel: $"Service removal: {name}",
                Target: name,
                Metrics: metrics,
                StartedEventName: SignalREvents.ServiceRemovalStarted,
                BuildStarted: id => new ServiceRemovalStarted(
                    name,
                    id,
                    "signalr.serviceRemove.starting.byName",
                    DateTime.UtcNow,
                    new Dictionary<string, object?> { ["name"] = name }),
                ProgressEventName: SignalREvents.ServiceRemovalProgress,
                InitialStageKey: "signalr.serviceRemove.starting.byName",
                BuildInitialProgress: id => new ServiceRemovalProgress(
                    name,
                    id,
                    "signalr.serviceRemove.starting.byName",
                    0,
                    Context: new Dictionary<string, object?> { ["name"] = name }),
                BuildProgress: (id, update) => new ServiceRemovalProgress(
                    name,
                    id,
                    update.StageKey,
                    update.PercentComplete,
                    update.FilesDeleted > 0 ? update.FilesDeleted : null,
                    update.BytesFreed > 0 ? update.BytesFreed : null,
                    update.Context),
                CompleteEventName: SignalREvents.ServiceRemovalComplete,
                FinalizingStageKey: "signalr.serviceRemove.finalizing",
                BuildFinalizingProgress: (id, report) => new ServiceRemovalProgress(
                    name,
                    id,
                    "signalr.serviceRemove.finalizing",
                    100.0,
                    report.CacheFilesDeleted,
                    (long)report.TotalBytesFreed),
                BuildSuccess: (id, report) => new ServiceRemovalComplete(
                    true,
                    name,
                    id,
                    "signalr.serviceRemove.success",
                    report.CacheFilesDeleted,
                    (long)report.TotalBytesFreed,
                    report.LogEntriesRemoved,
                    new Dictionary<string, object?> { ["name"] = name },
                    EntityKept: report.EntityKept),
                BuildCanceled: id => new ServiceRemovalComplete(
                    false,
                    name,
                    id,
                    "signalr.serviceRemove.canceled",
                    Context: new Dictionary<string, object?> { ["name"] = name },
                    // Same reason as the game removal path: success:false on its own reads as a
                    // genuine error, so a stopped run would show red and announce as an alert.
                    Canceled: true),
                // A refusal names its reason by key, so the card shows that reason in the reader's language.
                BuildErrorProgress: (id, ex) =>
                {
                    RunWarning? refusal = ScheduledServiceBase.RefusalReason(ex);
                    return new ServiceRemovalProgress(
                        name,
                        id,
                        refusal is not null ? refusal.StageKey : "signalr.serviceRemove.error.default",
                        0,
                        Context: CacheManagementService.WithFailureValues(
                            new Dictionary<string, object?> { ["name"] = name, ["errorDetail"] = ex.Message },
                            refusal?.Context));
                },
                BuildErrorComplete: (id, ex) =>
                {
                    RunWarning? refusal = ScheduledServiceBase.RefusalReason(ex);
                    return new ServiceRemovalComplete(
                        false,
                        name,
                        id,
                        refusal is not null ? refusal.StageKey : "signalr.serviceRemove.error.default",
                        Context: CacheManagementService.WithFailureValues(
                            new Dictionary<string, object?> { ["name"] = name, ["errorDetail"] = ex.Message },
                            refusal?.Context),
                        // The browser shows an error ahead of the stage key, so none is sent: the error key's sentence
                        // names the server log, and the text goes along as errorDetail.
                        Error: null);
                },
                ExecuteAsync: (opId, cancellationToken, onProgress) => _cacheService.RemoveServiceFromCacheAsync(
                    name,
                    (percentComplete, stageKey, context, filesDeleted, bytesFreed) =>
                        onProgress(new RemovalProgressUpdate(
                            percentComplete,
                            stageKey,
                            context,
                            filesDeleted,
                            bytesFreed)),
                    opId,
                    mode,
                    cancellationToken),
                BuildRepair: id => _cacheService.BuildRemovalRepair(
                    id,
                    OperationType.ServiceRemoval,
                    $"Service removal: {name}",
                    metrics,
                    new CacheRepairTarget { Service = name }),
                PrepareRepairAsync: async (repair, cancellationToken) =>
                {
                    mode = await _cacheService.EnsureServiceRemovalAllowedAsync(name, cancellationToken);
                    await _cacheService.PreflightServiceRemovalAsync(name, cancellationToken);
                    await _cacheService.PrepareRepairAsync(repair, cancellationToken);
                },
                FinishRepairAsync: _cacheService.FinishRemovalRepairAsync,
                ApplyProgressMetrics: (removalMetrics, update) =>
                {
                    if (update.FilesDeleted > 0)
                    {
                        removalMetrics.FilesDeleted = update.FilesDeleted;
                    }

                    if (update.BytesFreed > 0)
                    {
                        removalMetrics.BytesFreed = update.BytesFreed;
                    }
                },
                ApplyFinalMetrics: (removalMetrics, report) =>
                {
                    removalMetrics.FilesDeleted = report.CacheFilesDeleted;
                    removalMetrics.BytesFreed = (long)report.TotalBytesFreed;
                },
                LogSuccess: (_, report) =>
                {
                    _logger.LogInformation(
                        "Service removal completed for {Service} - Deleted {Files} files, freed {Bytes} bytes",
                        name,
                        report.CacheFilesDeleted,
                        report.TotalBytesFreed);
                },
                LogCanceled: _ =>
                {
                    _logger.LogInformation("Service removal canceled for: {Service}", name);
                },
                LogFailure: (_, ex) =>
                {
                    _logger.LogError(ex, "Error during service removal for: {Service}", name);
                }));
    }

    /// <summary>
    /// Starts a background count of the cache files a removal of this service would delete.
    /// </summary>
    /// <remarks>
    /// Deletes nothing. The confirmation needs the number the removal will actually reach: the
    /// detection snapshot it used to show counts what the last scan saw, while the removal reaches
    /// every URL the entity ever logged. Counting probes the same slices the removal probes, so it
    /// costs minutes on a large entity. That is why it is a tracked operation the caller can stop
    /// through POST /api/operations/{id}/cancel rather than a request that blocks.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("count/service/{name}")]
    [ProducesResponseType(typeof(CacheOperationResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> StartServiceCacheFileCountAsync(string name)
    {
        ServiceRemovalPath? path = null;
        try
        {
            CacheRemovalMode mode = _stateService.GetCacheRemovalMode();
            path = await _cacheService.RemovalPaths.DecideAsync(name, mode);
        }
        catch (ConflictException)
        {
            // A refused name (for example wsus/unknown in Thorough mode) reports its refusal key
            // from the count worker on the count status endpoint, preserving the 202 Accepted contract.
        }

        ConflictScope scope = ConflictScope.Service(name, fullScan: path == ServiceRemovalPath.NoLog);
        (Func<Guid, Func<double, string, Task>, CancellationToken, Task<int>> countAsync, Func<CancellationToken, Task<ConflictScope>>? resolveLiveScopeAsync) =
            CreateCacheFileCount("service", targetName: name, admittedPath: path);
        return await StartCacheFileCountAsync(
            scope,
            "service",
            name.ToLowerInvariant(),
            name,
            "signalr.serviceRemove.counting.starting",
            countAsync,
            resolveLiveScopeAsync: resolveLiveScopeAsync);
    }

    /// <summary>
    /// Starts a background count of the cache files a removal of this Steam game would delete.
    /// </summary>
    /// <remarks>See <see cref="StartServiceCacheFileCountAsync"/>. Deletes nothing.</remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("count/game/{appId:long}")]
    [ProducesResponseType(typeof(CacheOperationResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public Task<IActionResult> StartGameCacheFileCountAsync(long appId) =>
        StartCacheFileCountAsync(
            ConflictScope.SteamGame(appId),
            "steam",
            appId.ToString(CultureInfo.InvariantCulture),
            appId.ToString(CultureInfo.InvariantCulture),
            "signalr.gameRemove.counting.starting",
            CreateCacheFileCount("steam", appId: appId).CountAsync);

    /// <summary>
    /// Starts a background count of the cache files a removal of this Epic game would delete.
    /// </summary>
    /// <remarks>See <see cref="StartServiceCacheFileCountAsync"/>. Deletes nothing.</remarks>
    /// <param name="epicAppId">The game's Epic app id; required, because two Epic games can share a title.</param>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("count/game/epic/{gameName}")]
    [ProducesResponseType(typeof(CacheOperationResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public Task<IActionResult> StartEpicGameCacheFileCountAsync(
        string gameName,
        [FromQuery] string? epicAppId = null)
    {
        if (string.IsNullOrWhiteSpace(epicAppId))
        {
            return Task.FromResult<IActionResult>(
                BadRequest(ApiResponse.Error("Query parameter 'epicAppId' is required and must not be empty.")));
        }

        // One scope for the run and its queue entry, the same value a removal of this game uses.
        ConflictScope scope = ConflictScope.EpicGame(epicAppId);
        return StartCacheFileCountAsync(
            scope,
            "epic",
            scope.Key,
            gameName,
            "signalr.epicRemove.counting.starting",
            CreateCacheFileCount("epic", targetName: gameName, epicAppId: epicAppId).CountAsync);
    }

    /// <summary>
    /// Starts a background count of the cache files a removal of this named game would delete.
    /// </summary>
    /// <remarks>See <see cref="StartServiceCacheFileCountAsync"/>. Deletes nothing.</remarks>
    /// <param name="gameKey">The detection row's key; required, because two editions can share a title.</param>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("count/game/named/{service}/{gameName}")]
    [ProducesResponseType(typeof(CacheOperationResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public Task<IActionResult> StartNamedGameCacheFileCountAsync(
        string service,
        string gameName,
        [FromQuery] string? gameKey = null)
    {
        if (string.IsNullOrWhiteSpace(gameKey))
        {
            return Task.FromResult<IActionResult>(
                BadRequest(ApiResponse.Error("Query parameter 'gameKey' is required and must not be empty.")));
        }

        // One scope for the run and its queue entry, the same value a removal of this game uses.
        ConflictScope scope = ConflictScope.NamedGame(service, gameKey);
        return StartCacheFileCountAsync(
            scope,
            "named",
            scope.Key,
            gameName,
            "signalr.gameRemove.counting.starting",
            CreateCacheFileCount("named", targetName: gameName, service: service, gameKey: gameKey).CountAsync);
    }

    /// <summary>
    /// Starts a background count of the unmapped cache files a removal would delete now.
    /// </summary>
    /// <remarks>
    /// See <see cref="StartServiceCacheFileCountAsync"/>. Deletes nothing. The empty key makes the
    /// running count bulk-scoped, so a second unmapped count parks behind it.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("count/unmapped")]
    [ProducesResponseType(typeof(CacheOperationResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public Task<IActionResult> StartUnmappedCacheFileCountAsync() =>
        StartCacheFileCountAsync(
            ConflictScope.Bulk(),
            "bulk",
            string.Empty,
            "unmapped files",
            "signalr.unmappedRemove.counting.starting",
            CreateCacheFileCount("bulk").CountAsync);

    // Builds the background count delegates outside the HTTP action scope, so each delegate's
    // token parameter is the count's own token.
    private (
        Func<Guid, Func<double, string, Task>, CancellationToken, Task<int>> CountAsync,
        Func<CancellationToken, Task<ConflictScope>>? ResolveLiveScopeAsync)
        CreateCacheFileCount(
            string targetKind,
            string? targetName = null,
            long? appId = null,
            string? epicAppId = null,
            string? service = null,
            string? gameKey = null,
            ServiceRemovalPath? admittedPath = null)
    {
        switch (targetKind)
        {
            case "service":
                ServiceRemovalPath? path = admittedPath;
                return (
                    (operationId, onProgress, cancellationToken) =>
                        _cacheService.CountServiceCacheFilesAsync(targetName!, operationId, onProgress, cancellationToken, admittedPath: path),
                    async cancellationToken =>
                    {
                        try
                        {
                            CacheRemovalMode currentMode = _stateService.GetCacheRemovalMode();
                            ServiceRemovalPath livePath = await _cacheService.RemovalPaths.DecideAsync(targetName!, currentMode, cancellationToken);
                            path = livePath;
                            return ConflictScope.Service(targetName!, fullScan: livePath == ServiceRemovalPath.NoLog);
                        }
                        catch (ConflictException)
                        {
                            path = null;
                            return ConflictScope.Service(targetName!);
                        }
                    });
            case "steam":
                return (
                    (operationId, onProgress, cancellationToken) =>
                        _cacheService.CountGameCacheFilesAsync(appId!.Value, operationId, onProgress, cancellationToken),
                    null);
            case "epic":
                return (
                    (operationId, onProgress, cancellationToken) =>
                        _cacheService.CountEpicGameCacheFilesAsync(targetName!, epicAppId!, operationId, onProgress, cancellationToken),
                    null);
            case "named":
                return (
                    (operationId, onProgress, cancellationToken) =>
                        _cacheService.CountNamedGameCacheFilesAsync(service!, targetName!, gameKey!, operationId, onProgress, cancellationToken),
                    null);
            case "bulk":
                return (
                    (operationId, onProgress, cancellationToken) =>
                        _cacheService.CountUnmappedCacheFilesAsync(operationId, onProgress, cancellationToken),
                    null);
            default:
                throw new InvalidOperationException($"Unsupported cache file count kind '{targetKind}'");
        }
    }

    /// <summary>
    /// Registers one cache-file count, runs it on a worker, and returns its operation id.
    /// </summary>
    /// <remarks>
    /// Shared by all four count routes. The start path lives in a local function so the wait-queue
    /// can run it verbatim at promotion time, matching the removal endpoints, and a count that
    /// collides with a removal of the same entity is parked rather than refused: it must not walk
    /// the disk while that removal is deleting from it.
    /// </remarks>
    private async Task<IActionResult> StartCacheFileCountAsync(
        ConflictScope scope,
        string entityKind,
        string entityKey,
        string entityName,
        string startingStageKey,
        Func<Guid, Func<double, string, Task>, CancellationToken, Task<int>> countAsync,
        Func<CancellationToken, Task<ConflictScope>>? resolveLiveScopeAsync = null)
    {
        BadRequestObjectResult? capabilityError = await DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
        if (capabilityError != null)
        {
            return capabilityError;
        }

        var cacheService = _cacheService;
        if (cacheService is not null
            && await cacheService.FindBackgroundCountAsync(entityKind, entityKey) is { } existingId)
        {
            return Accepted(new CacheOperationResponse
            {
                Message = $"Started counting cache files for {entityName}",
                OperationId = existingId,
                Status = OperationStatus.Running,
                Background = true
            });
        }

        var activeScope = scope;
        async Task<Guid?> StartCountAsync()
        {
            var effectiveScope = activeScope;
            if (resolveLiveScopeAsync is not null)
            {
                var liveScope = await resolveLiveScopeAsync(CancellationToken.None);
                if (liveScope.FullScan != activeScope.FullScan)
                {
                    activeScope = liveScope;
                    if (await _conflictChecker.CheckAsync(OperationType.CacheFileCount, liveScope, CancellationToken.None) is { } liveConflict)
                    {
                        throw new OperationBlockedException(liveScope, liveConflict);
                    }
                    effectiveScope = liveScope;
                }
            }

            var cts = new CancellationTokenSource();
            var countOperationId = _operationTracker.RegisterOperation(
                OperationType.CacheFileCount,
                $"Cache file count: {entityName}",
                cts,
                // EntityKind must be set explicitly: the conflict checker only infers a kind for the
                // removal operation kinds, so without it every count would be filed under "bulk".
                new RemovalMetrics
                {
                    EntityKey = entityKey,
                    EntityName = entityName,
                    EntityKind = entityKind,
                    FullScan = effectiveScope.FullScan
                },
                notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
                target: entityName);
            _operationTracker.UpdateProgress(countOperationId, 0, "signalr.cacheFileCount.running");
            _cacheService.PublishCount(new CacheManagementService.CacheFileCountState(
                countOperationId, null, null, null, null, StageKey: startingStageKey));

            // Plain var (not using var) and registered before Task.Run so a background request
            // arriving right after the start answer or right after finally neither misses the
            // watch stop nor touches a disposed CTS.
            var watchStop = new CancellationTokenSource();
            var watch = _cacheService.CancelUnpolledCountAsync(countOperationId, watchStop);
            var countToken = cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    var cacheFilesFound = await countAsync(
                        countOperationId,
                        (percentComplete, _) =>
                        {
                            _operationTracker.UpdateProgress(countOperationId, percentComplete, "signalr.cacheFileCount.running");
                            return Task.CompletedTask;
                        },
                        countToken);

                    _logger.LogInformation(
                        "Cache file count completed for {Entity}: {Files} file(s)", entityName, cacheFilesFound);
                    _operationTracker.UpdateProgress(countOperationId, 100, "signalr.cacheFileCount.ready");
                    _operationTracker.CompleteOperation(countOperationId, true);
                }
                catch (OperationCanceledException) when (countToken.IsCancellationRequested)
                {
                    _logger.LogInformation("Cache file count canceled for: {Entity}", entityName);
                    // Each ending is also kept with the count's answers: the tracker drops the
                    // operation 10 s after it ends, and a dialog that slept asks later.
                    _cacheService.PublishCount(new CacheManagementService.CacheFileCountState(
                        countOperationId, null, null, null, null, "errors.cache.countStopped"));
                    _operationTracker.CompleteOperation(countOperationId, false, canceled: true);
                }
                catch (ApiException refusal) when (refusal.StageKey != null)
                {
                    // A refusal is an expected answer; its key is what the dialog shows.
                    _logger.LogInformation(
                        "Cache file count refused for {Entity} with {StageKey}: {Reason}",
                        entityName,
                        refusal.StageKey,
                        refusal.Message);
                    _cacheService.PublishCount(new CacheManagementService.CacheFileCountState(
                        countOperationId, null, null, null, null, refusal.StageKey));
                    _operationTracker.CompleteOperation(countOperationId, false, refusal.StageKey);
                }
                catch (Exception ex)
                {
                    // The exception text stays in the log: the status answers the operation message
                    // as a key.
                    _logger.LogError(ex, "Error counting cache files for: {Entity}", entityName);
                    _cacheService.PublishCount(new CacheManagementService.CacheFileCountState(
                        countOperationId, null, null, null, null, "errors.cache.countFailed"));
                    _operationTracker.CompleteOperation(countOperationId, false, "errors.cache.countFailed");
                }
                finally
                {
                    await watchStop.CancelAsync();
                    await watch;
                }
            }, CancellationToken.None);

            return countOperationId;
        }

        // The queue checks and starts under one lock, so a count and a waiting job sent at the same
        // moment cannot both start.
        var queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.CacheFileCount,
            scope,
            $"Cache File Count ({entityName})",
            StartCountAsync,
            OperationRequestKey.Plain,
            reportRefusal: false,
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: entityName);
        if (queueResponse.Status == OperationStartStatus.Queued)
        {
            cacheService?.RecordParkedCountTarget(queueResponse.OperationId, scope);
        }

        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        return Accepted(new CacheOperationResponse
        {
            Message = $"Started counting cache files for {entityName}",
            OperationId = queueResponse.OperationId,
            Status = OperationStatus.Running
        });
    }

    /// <summary>
    /// Moves a running cache-file count to the background so the dialog can close without stopping it.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("count/{operationId:guid}/background")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult KeepCacheFileCountInBackground(Guid operationId)
    {
        var hasParkedTarget = _cacheService.TryGetParkedCountTarget(operationId, out var parkedScope);
        var operation = _cacheService.ResolveCountOperation(operationId, out var isLive);
        if (isLive
            && operation is { Canceled: false }
            && operation.Status != OperationStatus.Canceling)
        {
            if (hasParkedTarget
                && _cacheService.TryKeepCountInBackground(operationId, operation.Id, parkedScope.Kind, parkedScope.Key))
            {
                return NoContent();
            }

            if (operation.Metadata is RemovalMetrics { EntityKind: { Length: > 0 } entityKind } metrics
                && _cacheService.TryKeepCountInBackground(operationId, operation.Id, entityKind, metrics.EntityKey))
            {
                return NoContent();
            }
        }

        if (isLive)
        {
            operation = _cacheService.ResolveCountOperation(operationId, out isLive);
        }

        if (!isLive
            && operation is
            {
                Type: OperationType.CacheFileCount,
                Canceled: false,
                Metadata: RemovalMetrics { EntityKind: { Length: > 0 } finishedKind } finishedMetrics
            }
            && operation.Status != OperationStatus.Canceling
            && (Volatile.Read(ref operation.CompletedFlag) != 0 || operation.CompletedAt != null)
            && _cacheService.TryKeepCountInBackground(
                operationId,
                operation.Id,
                finishedKind,
                finishedMetrics.EntityKey,
                allowRestoredFinished: true))
        {
            return NoContent();
        }

        throw new ConflictException("The cache file count is no longer running.")
        {
            StageKey = "errors.cache.countNotRunning"
        };
    }

    /// <summary>
    /// Cancels a cache-file count when its dialog closes, unless the count was moved to the background.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("count/{operationId:guid}/stop")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult StopCacheFileCount(Guid operationId)
    {
        _cacheService.StopCacheFileCount(operationId);
        return NoContent();
    }

    /// <summary>
    /// Returns the status of one cache-file count, whatever it is counting.
    /// </summary>
    /// <remarks>
    /// Keyed by the operation id rather than by the entity, so the same endpoint serves a service,
    /// a Steam game, an Epic game and a named game, and so the number can never be read as an
    /// answer to a different count than the one the caller started. While the count runs this
    /// carries the progress line the confirmation shows; the number appears only once the count
    /// has walked every datasource.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("count/{operationId:guid}/status")]
    [ProducesResponseType(typeof(CacheFileCountStatusResponse), StatusCodes.Status200OK)]
    public IActionResult GetCacheFileCountStatus(Guid operationId)
    {
        // A count that waited in the queue is polled by the id the browser holds; the tracker hands
        // that id off to the count that took its place, so the status is read under the running id
        // and answered under the requested one.
        var resolved = _cacheService.ResolveCountOperation(operationId, out var isLive);
        var countId = resolved?.Id ?? operationId;
        _cacheService.RecordCountPoll(countId);

        // Looked up by the caller's own count, so another count starting cannot answer for this one.
        var published = _cacheService.GetCacheFileCount(countId);
        if (TryGetPublishedCountStatus(operationId, published) is { } finished)
        {
            return Ok(finished);
        }

        var operation = _cacheService.ResolveCountOperation(countId, out isLive);
        if (operation != null && (operation.Id != countId || !isLive))
        {
            if (operation.Id != countId && isLive)
            {
                _cacheService.RecordCountPoll(operation.Id);
            }

            published = _cacheService.GetCacheFileCount(operation.Id);
            if (TryGetPublishedCountStatus(operationId, published) is { } updated)
            {
                return Ok(updated);
            }
        }

        if (operation is { Type: OperationType.CacheFileCount }
            && (isLive || (!operation.Status.IsTerminal() && operation.CompletedAt == null)))
        {
            return Ok(new CacheFileCountStatusResponse
            {
                IsProcessing = true,
                OperationId = operationId,
                PercentComplete = operation.PercentComplete,
                // The dialog reads its detailed stage key from the published count state while the
                // tracker row carries the card's fixed key. A stopping count answers no key so the
                // dialog keeps its last progress line.
                StageKey = operation.Status == OperationStatus.Canceling
                    || string.IsNullOrWhiteSpace(published?.StageKey)
                        ? null
                        : published.StageKey,
                Context = published?.Context
            });
        }

        // A failed count ends with its reason key in Message, so the dialog can say why.
        if (operation is { Type: OperationType.CacheFileCount, Status: OperationStatus.Failed })
        {
            return Ok(new CacheFileCountStatusResponse
            {
                IsProcessing = false,
                OperationId = operationId,
                StageKey = operation.Message
            });
        }

        // The dialog never reads a cancel it made itself, so a canceled count was stopped by
        // something else: most often the server, after nothing asked for it. The key comes from
        // the status because a count canceled while waiting holds the generic canceled key.
        if (operation is { Type: OperationType.CacheFileCount, Status: OperationStatus.Canceled })
        {
            return Ok(new CacheFileCountStatusResponse
            {
                IsProcessing = false,
                OperationId = operationId,
                StageKey = "errors.cache.countStopped"
            });
        }

        return Ok(new CacheFileCountStatusResponse { IsProcessing = false });
    }

    private static CacheFileCountStatusResponse? TryGetPublishedCountStatus(
        Guid operationId,
        CacheManagementService.CacheFileCountState? published)
    {
        // The finished answer wins: the operation may already be terminal, and the count it
        // produced is what the caller is waiting for.
        if (published?.CacheFilesFound != null)
        {
            return new CacheFileCountStatusResponse
            {
                IsProcessing = false,
                OperationId = operationId,
                PercentComplete = 100,
                CacheFilesFound = published.CacheFilesFound,
                BytesFound = published.BytesFound,
                UnmappedServices = published.UnmappedServices,
                ExpiresAt = published.ExpiresAt,
                RemovalPath = published.RemovalPath
            };
        }

        // A count that ended without a number answers its reason, also after the tracker dropped it.
        if (published?.EndingKey != null)
        {
            return new CacheFileCountStatusResponse
            {
                IsProcessing = false,
                OperationId = operationId,
                StageKey = published.EndingKey,
                ExpiresAt = published.ExpiresAt
            };
        }

        return null;
    }

    /// <summary>
    /// Removes the cache files no game or service claims, within the files and bytes the person
    /// confirmed from a count.
    /// </summary>
    /// <remarks>
    /// Refused here when no full scan has run or a client download is writing to the cache. The run
    /// checks both again, and also refuses while log ingestion is behind. The binary decides which
    /// files qualify at removal time and deletes nothing beyond the confirmed limits.
    /// </remarks>
    /// <param name="maxFiles">Most files the removal may delete.</param>
    /// <param name="maxBytes">Most bytes the removal may delete.</param>
    /// <param name="scope">Must be <see cref="CacheRemovalScope.CacheFiles"/>; any other value is refused.</param>
    [Authorize(Policy = "AccountHolder")]
    [HttpDelete("unmapped")]
    [ProducesResponseType(typeof(CacheOperationResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> RemoveUnmappedFilesAsync(
        [FromQuery] long maxFiles,
        [FromQuery] long maxBytes,
        [FromQuery] string? scope = null)
    {
        var scopeError = EnsureCacheFileScopeDeclared(_logger, scope, "[RemoveUnmappedFiles]");
        if (scopeError != null)
        {
            return scopeError;
        }

        BadRequestObjectResult? capabilityError = await DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
        if (capabilityError != null)
        {
            return capabilityError;
        }

        var permissionError = await EnsureDirectoriesWritable(
            _pathResolver, _logger, "remove unmapped files", "[RemoveUnmappedFiles]", CancellationToken.None);
        if (permissionError != null)
        {
            return permissionError;
        }

        if (maxFiles < 1 || maxBytes < 0)
        {
            return BadRequest(ApiResponse.Error("maxFiles must be at least 1 and maxBytes at least 0."));
        }

        return await EnqueueUnmappedFileRemovalAsync(
            new UnmappedFilesLimits(maxFiles, maxBytes),
            service: null,
            prefillDaemon: null);
    }

    private async Task<IActionResult> EnqueueUnmappedFileRemovalAsync(
        UnmappedFilesLimits limits,
        string? service,
        PrefillDaemonServiceBase? prefillDaemon)
    {
        // Memory reads only, so the dialog shows the refusal at once; the logs-behind count runs
        // inside the run.
        _cacheService.EnsureUnmappedFileRemovalAllowed();

        Task<Guid?> StartRemovalAsync()
        {
            // A scoped unmapped removal deletes the platform's prefill cached records on a clean finish,
            // so it waits for a prefill run of that platform to end first.
            prefillDaemon?.BlockWhileRunning(ConflictScope.Bulk());
            return _cacheService.StartUnmappedFileRemovalAsync(limits, service);
        }

        var queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.UnmappedFileRemoval,
            ConflictScope.Bulk(),
            "Unmapped File Removal",
            StartRemovalAsync,
            // Other limits or another service are other work: that request waits on its own card instead of joining this one.
            new UnmappedFileRemovalRequestKey(limits, service),
            reportRefusal: false,
            notice: null,
            target: service);
        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        return Accepted(new CacheOperationResponse
        {
            Message = "Started removing unmapped files",
            OperationId = queueResponse.OperationId,
            Status = OperationStatus.Running
        });
    }

    /// <summary>
    /// Returns all active removal operations.
    /// </summary>
    /// <remarks>
    /// Covers games, services, eviction, corruption and unmapped file removals. Used for universal
    /// recovery on page refresh. Whether a recovered removal draws a card comes from its run's own row.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("removals/active")]
    [ProducesResponseType(typeof(AllActiveRemovalsResponse), StatusCodes.Status200OK)]
    public IActionResult GetAllActiveRemovals()
    {
        var gameOps = _operationTracker.GetActiveOperations(OperationType.GameRemoval);
        var serviceOps = _operationTracker.GetActiveOperations(OperationType.ServiceRemoval);
        var corruptionOps = _operationTracker.GetActiveOperations(OperationType.CorruptionRemoval);
        var evictionOps = _operationTracker.GetActiveOperations(OperationType.EvictionRemoval);
        IEnumerable<OperationInfo> unmappedOps = _operationTracker.GetActiveOperations(OperationType.UnmappedFileRemoval);

        return Ok(new AllActiveRemovalsResponse
        {
            IsProcessing = gameOps.Any() || serviceOps.Any() || corruptionOps.Any()
                || evictionOps.Any() || unmappedOps.Any(),
            GameRemovals = gameOps.Select(op =>
            {
                var metrics = op.Metadata as RemovalMetrics;

                // Scope-aware identity: steam populates SteamAppId, epic populates EpicAppId.
                // Legacy rows without EntityKind fall back to numeric parse for Steam compat.
                long? steamAppId = null;
                string? epicAppId = null;

                switch (metrics?.EntityKind)
                {
                    case "steam":
                        if (long.TryParse(metrics.EntityKey, out var parsedSteamId))
                        {
                            steamAppId = parsedSteamId;
                        }
                        break;
                    case "epic":
                        epicAppId = metrics.EpicAppId ?? metrics.EntityKey;
                        break;
                    default:
                        if (long.TryParse(metrics?.EntityKey, out var legacySteamId))
                        {
                            steamAppId = legacySteamId;
                        }
                        break;
                }

                return new GameRemovalInfo
                {
                    SteamAppId = steamAppId,
                    EpicAppId = epicAppId,
                    EntityKind = metrics?.EntityKind ?? (epicAppId != null ? "epic" : steamAppId.HasValue ? "steam" : null),
                    GameName = metrics?.EntityName ?? op.Name,
                    // The service a named or Epic game belongs to, so a reload marks only this
                    // game busy and not a same-named game on another service.
                    Service = metrics?.Service,
                    // Two editions sharing a title: only the one this removal holds shows busy.
                    GameKey = metrics?.GameKey,
                    OperationId = op.Id,
                    Status = op.Status,
                    Message = op.Message,
                    FilesDeleted = metrics?.FilesDeleted ?? 0,
                    BytesFreed = metrics?.BytesFreed ?? 0,
                    StartedAt = op.StartedAt
                };
            }),
            ServiceRemovals = serviceOps.Select(op =>
            {
                var metrics = op.Metadata as RemovalMetrics;
                return new ServiceRemovalInfo
                {
                    ServiceName = metrics?.EntityName ?? op.Name,
                    OperationId = op.Id,
                    Status = op.Status,
                    Message = op.Message,
                    FilesDeleted = metrics?.FilesDeleted ?? 0,
                    BytesFreed = metrics?.BytesFreed ?? 0,
                    StartedAt = op.StartedAt
                };
            }),
            CorruptionRemovals = corruptionOps.Select(op =>
            {
                var metrics = op.Metadata as RemovalMetrics;
                return new CorruptionRemovalInfo
                {
                    Service = metrics?.EntityName ?? op.Name,
                    OperationId = op.Id,
                    Status = op.Status,
                    Message = op.Message,
                    StartedAt = op.StartedAt,
                    DetectionMethod = metrics?.DetectionMethod?.ToWireString()
                };
            }),
            EvictionRemovals = evictionOps.Select(op =>
            {
                var meta = op.Metadata as EvictionRemovalMetadata;
                return new EvictionRemovalInfo
                {
                    Scope = meta?.Scope,
                    Key = meta?.Key,
                    GameName = meta?.GameName,
                    GameKey = meta?.GameKey,
                    OperationId = op.Id,
                    Status = op.Status,
                    Message = op.Message,
                    StartedAt = op.StartedAt
                };
            }),
            UnmappedFileRemovals = unmappedOps.Select(op => new UnmappedFileRemoval
            {
                Service = op.Target,
                OperationId = op.Id,
                Status = op.Status,
                Message = op.Message,
                StartedAt = op.StartedAt
            })
        });
    }

    /// <summary>
    /// Removes all evicted downloads in a single batched operation.
    /// </summary>
    /// <remarks>
    /// Removes ALL evicted Downloads, their LogEntries, and the evicted detection rows: one
    /// access.log rewrite pass covering every evicted entity, one transaction of DB deletes, and
    /// one disk-summary refresh. Replaces the old frontend loop of silent per-entity removals,
    /// which rewrote the logs once per entity and emitted no SignalR events.
    /// Progress/cancel/recovery flow through the standard eviction_removal notification
    /// (EvictionRemovalStarted with the bulk stage key, Progress ticks, terminal Complete).
    /// Returns 202 Accepted with { operationId, status }: started, or parked behind a conflicting
    /// operation, another eviction removal included.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpDelete("evicted")]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> RemoveAllEvictedAsync()
    {
        var capabilityError = await DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
        if (capabilityError != null)
        {
            return capabilityError;
        }

        var permissionError = await EnsureDirectoriesWritable(
            _pathResolver, _logger, "remove evicted data", "[EvictedRemoval] bulk:", CancellationToken.None);
        if (permissionError != null)
        {
            return permissionError;
        }

        // Wait-queue model: conflicting requests are parked (visible waiting card), never 409'd.
        // The queue checks and starts under one lock, so this and the Remove-mode save cannot
        // both start a removal. The closure uses CancellationToken.None: at promotion time the
        // originating HTTP request is long gone; the started op runs on its own registered CTS.
        async Task<Guid?> StartBulkEvictedRemovalAsync() =>
            await _reconciliationService.StartBulkEvictionRemovalAsync(CancellationToken.None);

        return Accepted(await _operationQueue.EnqueueAsync(
            OperationType.EvictionRemoval, ConflictScope.Bulk(),
            "Evicted Data Removal (all)", StartBulkEvictedRemovalAsync, OperationRequestKey.Plain,
            reportRefusal: false, notice: null, target: null));
    }

    /// <summary>
    /// Removes the evicted downloads and log entries for a single entity.
    /// </summary>
    /// <remarks>
    /// Leaves any active Downloads for the same entity intact.
    /// scope: "steam" | "epic" | "service"
    /// key: Steam steamAppId (long), Epic epicAppId (string), or service name (string)
    /// Returns 202 Accepted with { operationId, scope, key }. Returns 409 Conflict if a global
    /// eviction removal is already in progress.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpDelete("evicted/{scope}")]
    [ProducesResponseType(typeof(EvictionRemovalStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> RemoveEvictedForEntityAsync(string scope, [FromQuery] string? key)
    {
        var capabilityError = await DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
        if (capabilityError != null)
        {
            return capabilityError;
        }

        // Validate key parameter.
        if (string.IsNullOrWhiteSpace(key))
        {
            return BadRequest(ApiResponse.Error("Query parameter 'key' is required and must not be empty."));
        }

        // Normalize and validate scope.
        var scopeLower = scope.ToLowerInvariant();
        if (scopeLower == "named")
        {
            return BadRequest(ApiResponse.Error("For named (Blizzard/Riot) games use DELETE evicted/named/{service}/{gameName}."));
        }
        if (scopeLower != "steam" && scopeLower != "epic" && scopeLower != "service")
        {
            return BadRequest(ApiResponse.Error($"Invalid scope '{scope}'. Must be 'steam', 'epic', or 'service'."));
        }

        // Steam scope requires key to parse as a positive long.
        long steamAppId = 0;
        if (scopeLower == "steam")
        {
            if (!long.TryParse(key, out steamAppId) || steamAppId <= 0)
            {
                return BadRequest(ApiResponse.Error($"For scope 'steam', key must be a positive integer (SteamAppId). Received: '{key}'."));
            }
        }

        // Lowercase service key for consistent matching.
        if (scopeLower == "service")
        {
            key = key.ToLowerInvariant();
        }

        var permissionError = await EnsureDirectoriesWritable(
            _pathResolver, _logger, "remove evicted data", $"[EvictedRemoval] {scope} '{key}':", CancellationToken.None);
        if (permissionError != null)
        {
            return permissionError;
        }

        // Central concurrency check - scope-aware (replaces the global eviction lock bug).
        // Different entities can now run concurrently; bulk/service-wide still blocks entity-level.
        var conflictScope = scopeLower switch
        {
            "steam" => ConflictScope.SteamGame(steamAppId),
            "epic" => ConflictScope.EpicGame(key),
            "service" => ConflictScope.Service(key),
            _ => ConflictScope.Bulk()
        };

        var evictionScope = scopeLower switch
        {
            "steam" => EvictionScope.Steam,
            "epic" => EvictionScope.Epic,
            "service" => EvictionScope.Service,
            _ => throw new InvalidOperationException($"Unreachable scope: {scopeLower}")
        };

        // For Epic or Steam scope, look up the game name so the frontend can display it in the notification bar.
        // Direct lookup is deliberate: this endpoint only needs notification metadata, not the load/upsert flow GameCacheDetectionDataService owns.
        string? resolvedGameName = null;
        string? resolvedGameAppId = null;
        if (evictionScope == EvictionScope.Epic)
        {
            await using AppDbContext lookupDb = await _dbContextFactory.CreateDbContextAsync();
            var detection = await lookupDb.CachedGameDetections
                .Where(g => g.EpicAppId == key)
                .Select(g => new { g.GameName, g.SteamAppId })
                .FirstOrDefaultAsync();
            if (detection != null)
            {
                resolvedGameName = detection.GameName;
                resolvedGameAppId = detection.SteamAppId.ToString();
            }
        }
        else if (evictionScope == EvictionScope.Steam)
        {
            await using AppDbContext lookupDb = await _dbContextFactory.CreateDbContextAsync();
            var detection = await lookupDb.CachedGameDetections
                .Where(g => g.SteamAppId == steamAppId)
                .Select(g => new { g.GameName, g.SteamAppId })
                .FirstOrDefaultAsync();
            if (detection != null)
            {
                resolvedGameName = detection.GameName;
                resolvedGameAppId = detection.SteamAppId.ToString();
            }
        }

        // Wait-queue model: the queue checks and starts under one lock, so two requests sent
        // together cannot both start; a conflicting one is parked (visible waiting card), never 409'd.
        // CancellationToken.None in the closure: at promotion the HTTP request is long gone;
        // the started op runs on its own registered CTS.
        async Task<Guid?> StartScopedEvictedRemovalAsync() =>
            await _reconciliationService.StartScopedEvictionRemovalAsync(
                evictionScope,
                key,
                resolvedGameName,
                resolvedGameAppId,
                CancellationToken.None,
                resolvedEpicAppId: evictionScope == EvictionScope.Epic ? key : null);

        var queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.EvictionRemoval, conflictScope,
            $"Evicted Data Removal ({scopeLower}: {key})", StartScopedEvictedRemovalAsync,
            OperationRequestKey.Plain, reportRefusal: false, notice: null, target: key);
        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        return Accepted(new EvictionRemovalStartResponse { OperationId = queueResponse.OperationId, Scope = scopeLower, Key = key });
    }

    /// <summary>
    /// Removes evicted data for a single named (Blizzard/Riot) game.
    /// </summary>
    /// <remarks>
    /// Removes the evicted Downloads, their LogEntries, and the evicted detection row for the
    /// game, leaving any still-cached Downloads for the same game intact. Named games have no
    /// Steam AppId and no Epic AppId; their identity is (Service, GameKey), so they need a
    /// dedicated two-segment route (the generic <c>evicted/{scope}</c> endpoint cannot carry both
    /// halves of the key).
    /// Returns 202 Accepted with { operationId, scope = "named", service, gameName }. Returns 202
    /// Accepted with a waiting operationId if a conflicting removal is already in progress.
    /// </remarks>
    /// <param name="gameKey">The detection row's key; required, because two editions can share a title.</param>
    [Authorize(Policy = "AccountHolder")]
    [HttpDelete("evicted/named/{service}/{gameName}")]
    [ProducesResponseType(typeof(EvictionRemovalNamedGameStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> RemoveEvictedForNamedGameAsync(string service, string gameName, [FromQuery] string? gameKey = null)
    {
        var capabilityError = await DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
        if (capabilityError != null)
        {
            return capabilityError;
        }

        if (string.IsNullOrWhiteSpace(service))
        {
            return BadRequest(ApiResponse.Error("Route parameter 'service' is required and must not be empty."));
        }
        if (string.IsNullOrWhiteSpace(gameName))
        {
            return BadRequest(ApiResponse.Error("Route parameter 'gameName' is required and must not be empty."));
        }
        if (string.IsNullOrWhiteSpace(gameKey))
        {
            return BadRequest(ApiResponse.Error("Query parameter 'gameKey' is required and must not be empty."));
        }

        // Service is stored lowercase; the eviction key carries the lowercased service while the
        // game key travels alongside.
        var serviceLower = service.ToLowerInvariant();

        var permissionError = await EnsureDirectoriesWritable(
            _pathResolver, _logger, "remove evicted data", $"[EvictedRemoval] named '{serviceLower}:{gameName}':", CancellationToken.None);
        if (permissionError != null)
        {
            return permissionError;
        }

        // Scope-aware concurrency check - reuse the same NamedGame conflict scope as full removal.
        var conflictScope = ConflictScope.NamedGame(serviceLower, gameKey);

        // Wait-queue model: the queue checks and starts under one lock, so two requests sent
        // together cannot both start; a conflicting one is parked (visible waiting card), never 409'd.
        // CancellationToken.None in the closure: at promotion the HTTP request is long gone;
        // the started op runs on its own registered CTS.
        async Task<Guid?> StartScopedEvictedRemovalAsync() =>
            await _reconciliationService.StartScopedEvictionRemovalAsync(
                EvictionScope.Named,
                serviceLower,
                resolvedGameName: gameName,
                resolvedGameAppId: "0",
                CancellationToken.None,
                resolvedEpicAppId: null,
                namedGameName: gameName,
                namedGameKey: gameKey);

        var queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.EvictionRemoval, conflictScope,
            $"Evicted Data Removal (named: {serviceLower}:{gameName})", StartScopedEvictedRemovalAsync,
            OperationRequestKey.Plain, reportRefusal: false, notice: null, target: gameName);
        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        return Accepted(new EvictionRemovalNamedGameStartResponse { OperationId = queueResponse.OperationId, Service = serviceLower, GameName = gameName });
    }
}
