// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Collections.Concurrent;
using System.Text.Json;
using LancacheManager.Core.Cache;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace LancacheManager.Core.Services;

/// <summary>
/// Background service that periodically reconciles Download records with actual cache files on disk.
/// Downloads whose cache files have been evicted by nginx are flagged as IsEvicted = true.
/// Downloads whose cache files reappear (re-cached) are un-flagged back to IsEvicted = false.
/// In "remove" mode, evicted records are deleted from the database entirely.
/// The actual cache scanning is performed by the Rust cache_eviction_scan binary.
/// </summary>
public class CacheReconciliationService : ScopedScheduledBackgroundService
{
    /// <summary>
    /// The ending of a scan whose child exited non-zero without printing its result, which is what
    /// a kill for memory leaves. Kept as the run's error and sent as the card's stage key.
    /// </summary>
    private const string ScanStoppedStageKey = "signalr.evictionScan.stoppedBySystem";
    /// <summary>The ending of a scan that found every cache folder missing, empty or unreadable.</summary>
    private const string NoFolderCheckedStageKey = "signalr.evictionScan.noFolderChecked";
    /// <summary>The ending of a scan the datasource capability check refused; the log keeps the reason.</summary>
    private const string CapabilityRefusedStageKey = "signalr.evictionScan.capabilityRefused";
    /// <summary>How the scan's datasource list and the repair document are written for cache_eviction_scan.</summary>
    internal static readonly JsonSerializerOptions RepairDocumentJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private const string ScanFailedStageKey = "signalr.evictionScan.error.fatal";

    private readonly DatasourceService _datasourceService;
    private readonly DatasourceCapabilityService _capabilityService;
    private readonly CacheScanGate _cacheScanGate;
    private readonly IStateService _stateService;
    private readonly ISignalRNotificationService _notifications;
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly RustProcessHelper _rustProcessHelper;
    private readonly NginxLogRotationService _nginxLogRotationService;
    private readonly IPathResolver _pathResolver;
    private readonly GameCacheDetectionDataService _cacheDetections;
    private readonly GameCacheDetectionService _gameCacheDetectionService;
    private readonly EvictedDetectionPreservationService _evictedDetectionPreservationService;
    private readonly IOperationWaitlist _operationQueue;
    private readonly IHostApplicationLifetime _applicationLifetime;
    private int _isRunning;
    private Guid? _currentScanOperationId;
    // Broadcast gate shared by the rust stdout-tick callback and ReportScanProgressAsync.
    // Safe as instance fields: TryBeginRun guarantees at most one scan emits at a time.
    private long _scanProgressLastEmitTicks = long.MinValue;
    private string? _scanProgressLastEmitStageKey;
    /// <summary>
    /// Context dictionary of the most recent eviction-scan progress tick (same shape as the
    /// EvictionScanProgress SignalR payload's Context). The unified tracker only stores the stage
    /// KEY in OperationInfo.Message, so the /api/stats/eviction/scan/status recovery endpoint reads
    /// this to interpolate placeholder-bearing keys like signalr.evictionScan.progress
    /// ({{totalProcessed}}/{{totalEstimate}}). Null when no scan is running or before the first tick.
    /// </summary>
    private volatile Dictionary<string, object?>? _currentScanProgressContext;
    /// <summary>
    /// Per-operation terminal metrics for EvictionScan, filled just before CompleteOperation. Each
    /// onTerminalEmit closure (the SOLE terminal emitter) reads the holder it captured when it was
    /// registered, never this map; a force stop sends zeros from the canceled branch.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, EvictionScanTerminalState> _evictionScanTerminalStates = new();
    /// <summary>
    /// Per-operation terminal metrics for EvictionRemoval, captured BY VALUE just before
    /// CompleteOperation (in CompleteEvictionRemovalAsync) so the registered onTerminalEmit closure
    /// can build the typed EvictionRemovalComplete record. Force-kill bypasses
    /// CompleteEvictionRemovalAsync, so a holder may be absent - the closure falls back to defaults.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, EvictionRemovalTerminalState> _evictionRemovalTerminalStates = new();
    private readonly TaskCompletionSource<bool> _firstStartupScanComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override string ServiceName => "CacheReconciliationService";
    protected override TimeSpan Interval => TimeSpan.FromHours(6);
    public override bool DefaultRunOnStartup => false;
    protected override bool SupportsNotifications => true;
    // The 6-hour tick is maintenance: an unconfigured install stays off the notification bar
    // (Silent) and uses the condensed status line. The Schedules card is what turns those back on.
    protected override NotificationMode DefaultNotificationMode => NotificationMode.Silent;

    public override string ServiceKey => "cacheReconciliation";

    public bool IsRunning => Volatile.Read(ref _isRunning) == 1;
    public IReadOnlyDictionary<string, object?>? CurrentScanProgressContext => _currentScanProgressContext;

    private bool TryBeginRun() => Interlocked.CompareExchange(ref _isRunning, 1, 0) == 0;

    private void EndRun() => Volatile.Write(ref _isRunning, 0);

    /// <summary>
    /// Completes when the first startup eviction scan (and any RemoveEvictedRecordsAsync cleanup) has finished.
    /// GameDetectionService awaits this before calling GetCachedDetectionAsync to ensure evicted
    /// Downloads have already been upserted into CachedGameDetections before detection reads the DB.
    /// </summary>
    public Task FirstStartupScanComplete => _firstStartupScanComplete.Task;

    /// <summary>
    /// Start reconciliation as a fire-and-forget background task.
    /// Returns the operationId immediately, or null if already running. The caller's notice carries
    /// this service's notification mode and the manual trigger (this call site bypasses the run
    /// queue's Run Now entirely, so CurrentRunTrigger cannot be relied on here).
    /// </summary>
    public Guid? RunManualAsync(RunNotice notice)
    {
        return StartScanInBackground(
            "Eviction Scan",
            notice: notice);
    }

    /// <summary>
    /// Starts a scan whose lifetime belongs to this singleton rather than to the scheduler
    /// invocation that requested it. This is required for wait-queue promotion, which may happen
    /// long after the original scheduled tick and its scoped DbContext have ended. A scan that meets
    /// a download is not lost, whoever started it: its schedule holds it until downloads end.
    /// </summary>
    private Guid? StartScanInBackground(
        string name,
        RunNotice notice,
        Action? onCompleted = null)
    {
        if (!TryBeginRun())
        {
            return null;
        }

        CancellationTokenSource? cts = null;
        Guid operationId = default;
        var operationRegistered = false;
        var ownsToken = false;
        // Disposed by whichever path ends this attempt. The host token outlives every scan, so a
        // registration left on it would hold this scan's token source for the life of the process.
        var stopScanOnShutdown = default(CancellationTokenRegistration);
        try
        {
            // A scan that waited keeps the parked operation. A second registration is a second
            // notification. The parked token is the one the waiting card already cancels.
            var parked = notice.OperationId is Guid parkedId
                ? _operationTracker.GetOperation(parkedId)
                : null;
            var continueWaiting = parked?.Status == OperationStatus.Queued
                && parked.Type == OperationType.EvictionScan
                && parked.CancellationTokenSource != null;
            if (continueWaiting)
            {
                cts = parked!.CancellationTokenSource!;
                stopScanOnShutdown = _applicationLifetime.ApplicationStopping.Register(static source =>
                {
                    var tokenSource = (CancellationTokenSource)source!;
                    try
                    {
                        if (!tokenSource.IsCancellationRequested) tokenSource.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // The scan already finished and the tracker disposed its token.
                    }
                }, cts);
            }
            else
            {
                // The operation is detached from the scheduler/HTTP request that launched it, but it
                // must still stop with the host so its Rust child cannot outlive application shutdown.
                cts = CancellationTokenSource.CreateLinkedTokenSource(
                    _applicationLifetime.ApplicationStopping);
                ownsToken = true;
            }

            operationId = RegisterEvictionScanOperation(name, cts, notice);
            if (operationId == Guid.Empty)
            {
                stopScanOnShutdown.Dispose();
                EndRun();
                return null;
            }

            operationRegistered = true;

            _ = Task.Run(async () =>
            {
                // Set by the scan or by the failure catch below; only the shutdown catch leaves it
                // unset, and that path does not complete the run.
                EvictionScanRunOutcome? outcome = null;
                var stoppedByShutdown = false;
                try
                {
                    using var scope = _serviceProvider.CreateScope();
                    var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    outcome = await ReconcileCacheFilesAsync(
                        context,
                        operationId,
                        notice,
                        cts.Token);
                }
                catch (OperationCanceledException) when (_applicationLifetime.ApplicationStopping.IsCancellationRequested)
                {
                    // The scan's outcome was never recorded, so the next start owns its repair record
                    // and the card with it.
                    stoppedByShutdown = true;
                }
                catch (Exception ex)
                {
                    RunWarning? refusal = RefusalReason(ex);
                    outcome = refusal is not null
                        ? new EvictionScanRunOutcome(Success: false, Error: refusal.StageKey, FailureReason: refusal)
                        : new EvictionScanRunOutcome(Success: false, Error: ex.Message);
                    _logger.LogError(ex, "[EvictionScan] Background scan worker failed unexpectedly");
                }
                finally
                {
                    stopScanOnShutdown.Dispose();
                    // Single owner and strict ordering: release the service-local gate exactly once,
                    // then complete the tracker operation so queue promotion can safely acquire it.
                    EndRun();
                    // A skipped run did not fail, so it is completed with success true and the
                    // reason on the message, which is the pairing CompleteOperation documents. The
                    // card ends even while the scan's repair still runs or its outcome save retries.
                    if (!stoppedByShutdown)
                    {
                        EvictionScanRunOutcome ended = outcome!;
                        // A keyed refusal carries its own stage key and context; an exception's text
                        // or the Rust child's error text is not a key, so the run ends on the failed
                        // key and the text rides as its detail. A skipped run ends on its own key.
                        string? failureText = !ended.Skipped && ended.FailureReason is null
                            && ended.Error is { } text && EndingStageKey(text) == ScanFailedStageKey
                            ? text
                            : null;
                        RunWarning? completedFailure = ended.FailureReason ?? (failureText is null
                            ? null
                            : new RunWarning(
                                ScanFailedStageKey,
                                new Dictionary<string, object?> { ["errorDetail"] = failureText }));
                        _operationTracker.CompleteOperation(
                            operationId,
                            ended.Success || ended.Skipped,
                            failureText is null ? ended.Error : ScanFailedStageKey,
                            canceled: ended.Canceled,
                            skipped: ended.Skipped,
                            onCompleting: operation =>
                            {
                                if (completedFailure is not null)
                                {
                                    operation.FailureReason = completedFailure;
                                }
                                if (_evictionScanTerminalStates.TryGetValue(operationId, out var terminalState))
                                {
                                    terminalState.Processed = ended.Processed;
                                    terminalState.Evicted = ended.Evicted;
                                    terminalState.UnEvicted = ended.UnEvicted;
                                    terminalState.FailureText = failureText;
                                }
                                if (ended.Success) operation.PercentComplete = 100;
                                // Every skipped outcome is a download refusal; the schedule holds the run on it.
                                operation.SkippedForDownload = ended.Skipped;
                            });
                    }
                    onCompleted?.Invoke();
                }
            }, CancellationToken.None);

            return operationId;
        }
        catch (Exception ex)
        {
            stopScanOnShutdown.Dispose();
            EndRun();
            if (operationRegistered)
            {
                _operationTracker.CompleteOperation(operationId, success: false, error: "signalr.evictionScan.error.fatal",
                    onCompleting: operation =>
                    {
                        operation.FailureReason = new RunWarning(
                            "signalr.evictionScan.error.fatal",
                            new Dictionary<string, object?> { ["errorDetail"] = ex.Message });
                        if (_evictionScanTerminalStates.TryGetValue(operationId, out var terminalState))
                        {
                            terminalState.FailureText = ex.Message;
                        }
                    });
            }
            else if (ownsToken)
            {
                cts?.Dispose();
            }
            onCompleted?.Invoke();
            throw;
        }
    }

    public CacheReconciliationService(
        IServiceProvider serviceProvider,
        ILogger<CacheReconciliationService> logger,
        IConfiguration configuration,
        DatasourceService datasourceService,
        IStateService stateService,
        ISignalRNotificationService notifications,
        IUnifiedOperationTracker operationTracker,
        RustProcessHelper rustProcessHelper,
        NginxLogRotationService nginxLogRotationService,
        IPathResolver pathResolver,
        GameCacheDetectionDataService gameCacheDetectionDataService,
        GameCacheDetectionService gameCacheDetectionService,
        EvictedDetectionPreservationService evictedDetectionPreservationService,
        IOperationWaitlist operationQueue,
        IHostApplicationLifetime applicationLifetime,
        DatasourceCapabilityService capabilityService,
        CacheScanGate cacheScanGate)
        : base(serviceProvider, logger, configuration)
    {
        _capabilityService = capabilityService;
        _cacheScanGate = cacheScanGate;
        _datasourceService = datasourceService;
        _stateService = stateService;
        _notifications = notifications;
        _operationTracker = operationTracker;
        _rustProcessHelper = rustProcessHelper;
        _nginxLogRotationService = nginxLogRotationService;
        _pathResolver = pathResolver;
        _cacheDetections = gameCacheDetectionDataService;
        _gameCacheDetectionService = gameCacheDetectionService;
        _evictedDetectionPreservationService = evictedDetectionPreservationService;
        _operationQueue = operationQueue;
        _applicationLifetime = applicationLifetime;

        LoadStateOverrides(stateService);
    }

    // Whether the scan program was missing when the loop decided at startup. Read when a click is refused,
    // not recomputed from the disk then: a program installed since startup does not start the loop.
    private bool _programMissingAtStartup;

    // A missing scan program is a different cause from the configuration switch, and the reader looks for
    // the wrong fix when told the wrong one.
    public override string DisabledStageKey
        => _programMissingAtStartup
            ? "management.schedules.runNowProgramMissing"
            : base.DisabledStageKey;

    protected override bool IsEnabled()
    {
        var rustBinaryPath = _pathResolver.GetRustEvictionScanPath();
        if (!File.Exists(rustBinaryPath))
        {
            _programMissingAtStartup = true;
            _logger.LogWarning("cache_eviction_scan binary not found at {Path}, eviction scanning disabled", rustBinaryPath);
            return false;
        }

        return base.IsEnabled();
    }

    protected override async Task OnStartupAsync(CancellationToken cancellationToken)
    {
        // Wait for setup to complete so datasources and database are configured
        await _stateService.WaitForSetupCompletedAsync(cancellationToken);

        var notice = CurrentRunNotice;

        try
        {
            bool hasDownloads;
            using (var scope = _serviceProvider.CreateScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                hasDownloads = await context.Downloads.AnyAsync(cancellationToken);
            }

            // Skip scan entirely if there are no downloads in the database
            if (!hasDownloads)
            {
                _logger.LogInformation("[EvictionScan] No downloads in database, skipping startup scan");
                return;
            }

            var scanCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<Guid?> StartStartupScanAsync() => Task.FromResult(StartScanInBackground(
                "Eviction Scan",
                notice,
                () => scanCompleted.TrySetResult()));

            // No reportRefusal here: that only fires for a refusal the start delegate throws, and
            // this one cannot. StartScanInBackground returns an id before any download is checked,
            // and the check that does happen returns a skipped outcome from the background worker,
            // which this service announces itself on its own terminal event.
            var outcome = await _operationQueue.EnqueueAsync(
                OperationType.EvictionScan,
                ConflictScope.Bulk(),
                "Eviction Scan",
                StartStartupScanAsync,
                OperationRequestKey.Plain,
                reportRefusal: false,
                notice: notice,
                target: null,
                cancellationToken);

            if (outcome.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
            {
                // Preserve the old startup dependency behavior when another heavy operation is
                // already active: let GameDetectionService continue while this scan remains waiting
                // or an identical scan is already represented by the queue/tracker.
                _logger.LogInformation(
                    "[EvictionScan] Startup scan {Disposition} (operation: {OperationId})",
                    outcome.Status == OperationStartStatus.Queued ? "waiting" : "already requested",
                    outcome.OperationId);
                return;
            }

            // TaskCompletionSource.Task takes no token
            await scanCompleted.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            // Signal GameDetectionService that the first startup scan (and any removal cleanup) is done.
            // TrySetResult is safe to call multiple times - only the first call has effect.
            _firstStartupScanComplete.TrySetResult(true);
        }
    }

    protected override async Task ExecuteWorkAsync(
        IServiceProvider scopedServices,
        CancellationToken cancellationToken)
    {
        var notice = CurrentRunNotice;
        var context = scopedServices.GetRequiredService<AppDbContext>();

        // Skip scan if there are no downloads in the database. A Run Now reports itself skipped so the
        // click is answered; an automatic run stays quiet.
        if (!await context.Downloads.AnyAsync(cancellationToken))
        {
            _logger.LogDebug("[EvictionScan] No downloads in database, skipping scheduled scan");
            if (notice.Trigger == RunTrigger.Manual)
            {
                var skippedId = _operationTracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan",
                    new CancellationTokenSource(), notice: notice);
                notice.Attach(_operationTracker, skippedId);
                _operationTracker.CompleteOperation(skippedId, success: true,
                    error: ScheduledRunReporter.NothingToDoStageKey, skipped: true);
            }
            return;
        }

        Task<Guid?> StartScheduledScanAsync() => Task.FromResult(
            StartScanInBackground("Eviction Scan", notice: notice));

        // Same as the startup path: the start delegate cannot throw a refusal, so asking the queue
        // to announce one would announce nothing. The refusal this run can hit is reported by the
        // background worker's own terminal event.
        var outcome = await _operationQueue.EnqueueAsync(
            OperationType.EvictionScan,
            ConflictScope.Bulk(),
            "Eviction Scan",
            StartScheduledScanAsync,
            OperationRequestKey.Plain,
            reportRefusal: false,
            notice: notice,
            target: null,
            cancellationToken);

        if (outcome.Status == OperationStartStatus.Queued)
        {
            _logger.LogInformation(
                "[EvictionScan] Scheduled scan waiting (waiting operation: {OperationId})",
                outcome.OperationId);
        }
        else if (outcome.Status == OperationStartStatus.AlreadyRunning)
        {
            _logger.LogInformation(
                "[EvictionScan] Scheduled scan already requested (operation: {OperationId})",
                outcome.OperationId);
        }
        else
        {
            _logger.LogInformation(
                "[EvictionScan] Scheduled scan started (operation: {OperationId})",
                outcome.OperationId);
        }
    }

    private async Task<EvictionScanRunOutcome> ReconcileCacheFilesAsync(
        AppDbContext context,
        Guid operationId,
        RunNotice notice,
        CancellationToken cancellationToken)
    {
        var isRemoveMode = _stateService.GetEvictedDataMode() == EvictedDataMode.Remove.ToWireString();

        // A request parked behind another operation can be promoted much later, so the download
        // state is read again here rather than only at request time. Asked before the capability
        // revalidation below, which enumerates log directories for a run that is already refused.
        var downloadDenial = _cacheScanGate.CheckDownloadInProgress();
        if (downloadDenial != null)
        {
            _logger.LogWarning("[EvictionScan] Skipping eviction scan: {Reason}", downloadDenial);
            // This refusal is read here, inside the run, and never reaches the schedule's own run gate.
            // The skip is marked as a download refusal on its tracked row, and the schedule's terminal
            // listener holds the run on that mark until downloads stop, also when the download has
            // already ended by the time the listener runs. That holds a person's own scan too: it shows
            // a waiting card and starts by itself once downloads end.

            // The row ends on the key of the sentence its waiting card shows, so Schedule History says
            // why in the reader's own language. The gate's own text asks to try again, but the schedule
            // holds this run and starts it once downloads stop.
            return new EvictionScanRunOutcome(Success: false, Error: "management.sections.data.runEvictionScanWaitsForDownload", Skipped: true);
        }

        // Execution-time capability revalidation prevents a waiting scan from running after
        // the fleet changes to mixed or unknown key evidence. Fail closed across the whole
        // fleet because a partial scan would mark false evictions.
        var capabilityDenial = _capabilityService.CheckAllCanMapLogicalObjects();
        if (capabilityDenial != null)
        {
            _logger.LogWarning("[EvictionScan] Skipping eviction scan: {Reason}", capabilityDenial);
            return new EvictionScanRunOutcome(Success: false, Error: CapabilityRefusedStageKey);
        }

        var repairOwner = _serviceProvider.GetRequiredService<OperationStateService>();
        var trackedOperation = _operationTracker.GetOperation(operationId)
            ?? throw new InvalidOperationException($"Eviction scan {operationId} is not tracked.");
        var repairSources = _datasourceService.GetDatasources()
            .Where(source => source.Enabled && !string.IsNullOrWhiteSpace(source.CachePath))
            .Select(source => new OperationRepairSource
            {
                Datasource = source.Name,
                LogRoot = source.LogPath,
                CacheRoot = source.CachePath,
                KeyScheme = _capabilityService.GetKeySchemeWireValue(source),
                ReconcileCache = true,
                RefreshDetection = true
                // No corruption invalidation: a scan deletes no cache file, so the results stay removable.
            })
            .ToList();
        try
        {
            await repairOwner.PrepareRepairAsync(
                new OperationRepair
                {
                    Id = operationId,
                    Type = OperationType.EvictionScan,
                    Name = trackedOperation.Name,
                    StartedAt = trackedOperation.StartedAt,
                    Notice = notice,
                    Sources = repairSources,
                    EvictionScan = new EvictionScanRepair()
                },
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested
            && !_applicationLifetime.ApplicationStopping.IsCancellationRequested)
        {
            // X while the repair waited to be prepared: nothing ran and nothing is owed.
            return new EvictionScanRunOutcome(Success: false, Error: null, Canceled: true);
        }

        string? datasourceConfigPath = null;
        string? progressFilePath = null;
        var operationSucceeded = false;
        var operationCanceled = false;
        var scanPrepared = false;
        string? operationError = null;
        RunWarning? operationFailureReason = null;
        var completedScan = new EvictionScanResult();

        try
        {
            await _notifications.NotifyAllAsync(SignalREvents.EvictionScanStarted, new EvictionScanStarted(
                StageKey: "signalr.evictionScan.detectingGames",
                OperationId: operationId));

            await RunFullDetectionPhaseAsync(
                operationId,
                cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await ReportScanProgressAsync(
                operationId,
                0,
                "signalr.evictionScan.scanning",
                new EvictionScanResult());

            // Checked again after the detection phase, which can run for minutes: evidence that turned mixed
            // or unknown meanwhile refuses the scan here, before it starts any work, so it owes no repair.
            var detectionPhaseDenial = _capabilityService.CheckAllCanMapLogicalObjects();
            if (detectionPhaseDenial != null)
            {
                throw new ConflictException(detectionPhaseDenial);
            }

            _logger.LogInformation("[EvictionScan] Starting eviction scan via Rust binary");

            // Create progress file for monitoring
            progressFilePath = Path.GetTempFileName();

            context.EvictionScanCheckpoints.Add(new EvictionScanCheckpoint
            {
                OperationId = operationId,
                StartedAtUtc = DateTime.UtcNow
            });
            await context.SaveChangesAsync(cancellationToken);
            await repairOwner.SaveRepairAsync(
                operationId,
                repair => repair.EvictionScanId = operationId,
                cancellationToken);
            scanPrepared = true;

            await repairOwner.StartWorkAsync(
                operationId,
                datasource: null,
                cancellationToken: cancellationToken);

            // Read after the repair waits above: key evidence can change while a repair runs, and the scan
            // must use the scheme the log files show at launch. Evidence that turned mixed or unknown
            // refuses the scan here, before its launch, the same way the check after the detection phase does.
            // Write datasource configuration to temp file for the Rust binary
            datasourceConfigPath = Path.GetTempFileName();
            var datasourceConfig = _datasourceService.GetDatasources().Select(ds =>
            {
                string keyScheme;
                try
                {
                    keyScheme = _capabilityService.GetKeySchemeWireValue(ds);
                }
                catch (InvalidOperationException denial)
                {
                    throw new ConflictException(denial.Message);
                }
                return new
                {
                    name = ds.Name,
                    cachePath = ds.CachePath,
                    isDefault = ds == _datasourceService.GetDefaultDatasource(),
                    keyScheme,
                    sliceSize = _stateService.GetCacheSliceSizeBytes(),
                    // The scan refuses to guess a slice size in remove mode, because rows it marks are deleted.
                    removeMode = isRemoveMode
                };
            }).ToArray();
            await File.WriteAllTextAsync(datasourceConfigPath, JsonSerializer.Serialize(datasourceConfig, RepairDocumentJsonOptions), cancellationToken);

            // Each source is marked launched only after its scheme is read above: a scan refused or canceled
            // before this point launched nothing, so its repair checks no source's scheme and only finalizes
            // the scan's empty checkpoint.
            foreach (var source in repairSources)
            {
                await repairOwner.StartWorkAsync(operationId, source.Datasource, cancellationToken);
            }

            // Hybrid transport (mirrors CacheClearingService): the stdout progress event from
            // cache_eviction_scan.rs is a zero-latency wake-up that triggers exactly one read of
            // the (Rust-side-unchanged) progress file. No task polls that file. Lifecycle events remain wired for
            // state tracking regardless of presentation mode.
            Func<RustProgressEvent, Task>? onProgressEvent = async _ =>
                {
                    var progress = await _rustProcessHelper.ReadProgressFileAsync<EvictionScanProgressData>(progressFilePath!);
                    if (progress == null)
                    {
                        return;
                    }

                    var stageKey = string.IsNullOrEmpty(progress.StageKey)
                        ? "signalr.evictionScan.progress"
                        : progress.StageKey;
                    var context = BuildScanProgressContext(progress);
                    if (_evictionScanTerminalStates.TryGetValue(operationId, out var terminalState))
                    {
                        if (terminalState.DetectionError != null) context["detectionError"] = terminalState.DetectionError;
                        if (terminalState.DetectionStageKey != null) context["detectionStageKey"] = terminalState.DetectionStageKey;
                    }

                    // The Rust disk scan owns 0-85% of the bar. The C# post-processing that
                    // follows (detection-row updates, post-scan recovery, and the disk-summary
                    // refresh - minutes on large databases) owns 85-100%. Forwarding the raw
                    // Rust percent left the bar at 99.5% while most of the wall-clock tail was
                    // still ahead.
                    var scaledPercent = progress.PercentComplete * 0.85;

                    var accepted = false;
                    _operationTracker.UpdateProgress(operationId, scaledPercent, stageKey, onProgress: operation =>
                    {
                        lock (_evictionScanTerminalStates)
                        {
                            if (_currentScanOperationId == operationId) _currentScanProgressContext = context;
                        }
                        if (operation.Metadata is Dictionary<string, object?> values) values["context"] = context;
                        accepted = true;
                    });

                    // Gate the broadcast (tracker + recovery context above stay per-tick): rust
                    // ticks can arrive many times per second and every emit re-renders every
                    // client. Emit on stage change or at most every 250ms; the terminal state
                    // travels on EvictionScanComplete, never a gated tick.
                    if (!accepted || !ShouldEmitScanProgress(stageKey))
                    {
                        return;
                    }

                    await _notifications.NotifyAllAsync(SignalREvents.EvictionScanProgress, new EvictionScanProgress(
                        OperationId: operationId,
                        Status: progress.Status.ToWireString(),
                        StageKey: stageKey,
                        PercentComplete: scaledPercent,
                        Processed: progress.Processed,
                        TotalEstimate: progress.TotalEstimate,
                        Evicted: progress.Evicted,
                        UnEvicted: progress.UnEvicted,
                        Context: context));
                };

            // Execute the Rust binary
            var result = await _rustProcessHelper.RunEvictionScanAsync(
                datasourceConfigPath,
                progressFilePath,
                operationId,
                onProgressEvent,
                scanId: operationId,
                cancellationToken: cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            // Parse result
            var scanResult = ParseScanResult(result);

            // A cache folder that was missing, empty or partly unreadable was not checked, so a
            // wrong mount no longer passes as a clean scan. The app's own clear leaves an empty folder too and
            // marks its downloads evicted, so an empty folder that is there and has no live download is no fault.
            // Unreadable folders stay unchecked even when no live downloads remain.
            var uncheckedFolders = new List<string>();
            foreach (string folder in scanResult.UncheckedFolders)
            {
                bool isEmptyFolder = scanResult.EmptyFolders.Contains(folder, StringComparer.Ordinal);
                IEnumerable<string> namesOfFolder = _datasourceService.GetDatasources()
                    .Where(datasource => datasource.CachePath == folder)
                    .Select(datasource => datasource.Name);
                if (!isEmptyFolder
                    || !await LogMount.AskAsync(() => Directory.Exists(folder), folder, MountKind.Cache, cancellationToken)
                    || await GameCacheDetectionService.LiveDownloads(context, namesOfFolder).AnyAsync(cancellationToken))
                {
                    uncheckedFolders.Add(folder);
                }
            }
            if (scanResult.Success && uncheckedFolders.Count > 0)
            {
                string folders = string.Join(", ", uncheckedFolders);
                _logger.LogWarning("[EvictionScan] Cache folders not checked: {Folders}", folders);
                _operationTracker.SetWarning(operationId, new RunWarning(
                    "common.notifications.warnings.cacheFoldersUnchecked",
                    new Dictionary<string, object?> { ["folders"] = folders }));
                // Kept on the repair record at once, so a restart before the run ends restores the warning.
                await repairOwner.SaveRepairAsync(
                    operationId,
                    repair => repair.EvictionScan!.UncheckedFolders = uncheckedFolders,
                    cancellationToken);
            }

            // Every cache root was missing, empty or unreadable, so nothing was checked: a failure.
            var checkedNothing = scanResult.Success
                && uncheckedFolders.Count > 0
                && datasourceConfig.Select(datasource => datasource.cachePath).Distinct()
                    .All(path => uncheckedFolders.Contains(path));

            if (scanResult.Success && !checkedNothing)
            {
                _logger.LogInformation(
                    "[EvictionScan] Scan complete: processed {Total} downloads, {Evicted} newly evicted, {UnEvicted} un-evicted (re-cached)",
                    scanResult.Processed, scanResult.Evicted, scanResult.UnEvicted);

                await ReportScanProgressAsync(
                    operationId,
                    86.0,
                    "signalr.evictionScan.postProcessing",
                    scanResult);

                cancellationToken.ThrowIfCancellationRequested();

                await ReportScanProgressAsync(
                    operationId,
                    92.0,
                    "signalr.evictionScan.refreshingSummary",
                    scanResult);

                // Capture the success metrics BY VALUE before the optional removal phase. The scan
                // operation deliberately remains active through that tail so queue promotion cannot
                // start another full-disk scan while remove-mode cleanup is still mutating cache/log
                // state. Internal removal registration does not run a controller conflict check.
                var scanRepair = repairOwner.GetPendingRepairs()
                    .Single(repair => repair.Id == operationId);
                await FinalizeEvictionScanAttemptAsync(
                    scanRepair,
                    operationId,
                    saveScanMetrics: true,
                    cancellationToken: cancellationToken);
                var committedCheckpoint = await context.EvictionScanCheckpoints
                    .AsNoTracking()
                    .SingleAsync(entry => entry.OperationId == operationId, cancellationToken);
                completedScan = new EvictionScanResult
                {
                    Success = true,
                    Processed = committedCheckpoint.Processed,
                    Evicted = committedCheckpoint.Evicted,
                    UnEvicted = committedCheckpoint.UnEvicted,
                    FilesOnDisk = scanResult.FilesOnDisk
                };
                // The run goes on after this save (the remove step and the checkpoint tail), so the record says so until the
                // scan's last save below records how the run ended.
                await repairOwner.FinishRepairAsync(
                    operationId,
                    success: true,
                    canceled: false,
                    error: null,
                    update: repair => repair.RunContinues = true);

                // Handle evicted data "remove" mode. The removal self-registers its OWN
                // OperationType.EvictionRemoval operation (operationId: null) so it is cancelable,
                // visible to GET /api/cache/removals/active, and emits its own
                // EvictionRemovalStarted/Progress/Complete events with its own operationId. The
                // removal gets a fresh notice with the scan's mode and trigger, so it is drawn the
                // way the scan is; the scan's own notice stays attached to the scan.
                // The mode is read again last: a save of another mode during the scan keeps the records. A scan that
                // began in another mode never removes, because it did not refuse a guessed slice size.
                if (isRemoveMode
                    && await context.Downloads.AnyAsync(d => d.IsEvicted, cancellationToken)
                    && _stateService.GetEvictedDataMode() == EvictedDataMode.Remove.ToWireString())
                {
                    await RemoveEvictedRecordsAsync(context, cancellationToken, operationId: null,
                        notice: new RunNotice(notice.Mode, notice.Trigger));
                }

                cancellationToken.ThrowIfCancellationRequested();
                operationSucceeded = true;
            }
            else if (checkedNothing)
            {
                operationError = NoFolderCheckedStageKey;
                _logger.LogError("[EvictionScan] No cache folder could be checked: {Folders}", string.Join(", ", uncheckedFolders));
            }
            else
            {
                _logger.LogError("[EvictionScan] Rust binary failed: {Error}", scanResult.Error);
                operationError = scanResult.Error;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("[EvictionScan] Operation {OperationId} was canceled", operationId);
            operationCanceled = true;
            // No error text: the run stopped on request, and Success:false already carries that.
        }
        catch (ConflictException refusal)
        {
            // Refused by the capability check after the detection phase, before the scan launched: the only
            // two throws in this block. Logged as the same refusal before the detection phase is.
            _logger.LogWarning("[EvictionScan] Skipping eviction scan: {Reason}", refusal.Message);
            operationError = CapabilityRefusedStageKey;
        }
        catch (ValidationException refusal) when (refusal.StageKey == "errors.corruption.keySchemeUnavailable")
        {
            // The Remove-mode cleanup re-checks the key evidence after the scan, which can change it meanwhile;
            // its refusal ends the run on that key rather than as a failure with server text.
            _logger.LogWarning("[EvictionScan] Evicted record cleanup refused: {Reason}", refusal.Message);
            operationError = refusal.StageKey;
            operationFailureReason = RefusalReason(refusal);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[EvictionScan] Error during eviction scan");
            RunWarning? refusal = RefusalReason(ex);
            operationError = refusal is not null ? refusal.StageKey : ex.Message;
            operationFailureReason = refusal;
        }
        finally
        {
            // Clean up temp files before returning the outcome to the single owner in
            // StartScanInBackground. That owner releases the local gate and completes the tracker.
            if (datasourceConfigPath != null)
                await _rustProcessHelper.DeleteTempFileAsync(datasourceConfigPath);
            if (progressFilePath != null)
                await _rustProcessHelper.DeleteTempFileAsync(progressFilePath);
        }

        if (scanPrepared)
        {
            try
            {
                var checkpoint = await context.EvictionScanCheckpoints
                    .AsNoTracking()
                    .SingleAsync(
                        entry => entry.OperationId == operationId,
                        _applicationLifetime.ApplicationStopping);
                completedScan.Processed = checkpoint.Processed;
                completedScan.Evicted = checkpoint.Evicted;
                completedScan.UnEvicted = checkpoint.UnEvicted;
                await repairOwner.SaveRepairAsync(
                    operationId,
                    repair =>
                    {
                        repair.EvictionScan = new EvictionScanRepair
                        {
                            Processed = checkpoint.Processed,
                            Evicted = checkpoint.Evicted,
                            UnEvicted = checkpoint.UnEvicted,
                            DetectionError = _evictionScanTerminalStates.TryGetValue(operationId, out var terminal)
                                ? terminal.DetectionError
                                : null,
                            DetectionStageKey = terminal?.DetectionStageKey,
                            UncheckedFolders = repair.EvictionScan?.UncheckedFolders
                        };
                    },
                    _applicationLifetime.ApplicationStopping);
            }
            catch (OperationCanceledException) when (_applicationLifetime.ApplicationStopping.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                operationSucceeded = false;
                operationCanceled = false;
                RunWarning? refusal = RefusalReason(ex);
                operationError = refusal is not null ? refusal.StageKey : ex.Message;
                operationFailureReason = refusal;
                _logger.LogError(
                    ex,
                    "[EvictionScan] Failed to read or save checkpoint {OperationId}",
                    operationId);
            }
        }
        // A canceled scan that changed no row owes no repair once its checkpoint is closed: its native process, which may
        // still be ending, writes no row under a closed one. A close that fails leaves the run canceled and its repair owed.
        bool owesNoRepair = false;
        if (scanPrepared && operationCanceled)
        {
            try
            {
                IQueryable<EvictionScanCheckpoint> unused = context.EvictionScanCheckpoints
                    .Where(entry => entry.OperationId == operationId
                        && entry.FinalizedAtUtc == null
                        && entry.Evicted == 0
                        && entry.UnEvicted == 0);
                if (context.Database.IsRelational())
                {
                    owesNoRepair = await unused.ExecuteUpdateAsync(
                        entry => entry.SetProperty(checkpoint => checkpoint.FinalizedAtUtc, DateTime.UtcNow),
                        _applicationLifetime.ApplicationStopping) == 1;
                }
                else if (await unused.SingleOrDefaultAsync(_applicationLifetime.ApplicationStopping) is { } checkpoint)
                {
                    checkpoint.FinalizedAtUtc = DateTime.UtcNow;
                    await context.SaveChangesAsync(_applicationLifetime.ApplicationStopping);
                    owesNoRepair = true;
                }
            }
            catch (OperationCanceledException) when (_applicationLifetime.ApplicationStopping.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[EvictionScan] Failed to close the checkpoint of canceled scan {OperationId}", operationId);
            }
        }
        // The scan's last save. After the early save above, it records how the run ended (stopped, failed or done), so a
        // restart restores the same card. A keyed refusal saves its own key and context; an unkeyed failure saves the
        // failed key with the text as its value, as the live ending words it.
        string? failureDetail = !operationSucceeded && !operationCanceled
            && operationFailureReason is null
            && operationError is { } errorText && EndingStageKey(errorText) == ScanFailedStageKey
                ? errorText
                : null;
        RunWarning? savedFailure = !operationSucceeded && !operationCanceled
            ? operationFailureReason ?? (failureDetail is null
                ? null
                : new RunWarning(
                    ScanFailedStageKey,
                    new Dictionary<string, object?> { ["errorDetail"] = failureDetail }))
            : null;
        await repairOwner.FinishRepairAsync(
            operationId,
            operationSucceeded,
            operationCanceled,
            failureDetail is null ? operationError : ScanFailedStageKey,
            update: savedFailure is null
                ? null
                : repair => repair.FailureReason = savedFailure,
            owesNoRepair);

        return new EvictionScanRunOutcome(operationSucceeded, operationError,
            RepairStarted: true,
            Processed: completedScan.Processed, Evicted: completedScan.Evicted, UnEvicted: completedScan.UnEvicted,
            Canceled: operationCanceled,
            FailureReason: operationFailureReason);
    }

    public Task RestoreRepairAsync(OperationRepair repair, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return repair.Type switch
        {
            OperationType.EvictionScan => RestoreEvictionScanRepairAsync(repair),
            OperationType.EvictionRemoval => RestoreEvictionRemovalRepairAsync(repair),
            _ => throw new InvalidOperationException(
                $"Operation type {repair.Type} is not owned by cache reconciliation.")
        };
    }

    public virtual Task ResumeRepairAsync(OperationRepair repair, CancellationToken cancellationToken)
    {
        return repair.Type switch
        {
            OperationType.EvictionScan => FinalizeEvictionScanAsync(repair, cancellationToken),
            OperationType.EvictionRemoval => FinalizeEvictionRemovalAsync(repair, cancellationToken),
            _ => throw new InvalidOperationException(
                $"Operation type {repair.Type} is not owned by cache reconciliation.")
        };
    }

    private Task RestoreEvictionScanRepairAsync(OperationRepair repair)
    {
        var metrics = repair.EvictionScan
            ?? throw new InvalidDataException($"Eviction scan repair {repair.Id} has no metrics.");
        var state = new EvictionScanTerminalState
        {
            Processed = metrics.Processed,
            Evicted = metrics.Evicted,
            UnEvicted = metrics.UnEvicted,
            DetectionError = metrics.DetectionError,
            DetectionStageKey = metrics.DetectionStageKey
        };
        var cts = new CancellationTokenSource();
        Func<OperationTerminalInfo, Task> emit = terminal =>
        {
            var context = new Dictionary<string, object?>
            {
                ["totalProcessed"] = state.Processed,
                ["totalEvicted"] = state.Evicted,
                ["totalUnEvicted"] = state.UnEvicted
            };
            if (state.DetectionError is not null)
            {
                context["detectionError"] = state.DetectionError;
            }
            if (state.DetectionStageKey is not null)
            {
                context["detectionStageKey"] = state.DetectionStageKey;
            }

            RunWarning? failureReason = _operationTracker.GetOperation(repair.Id)?.FailureReason;
            string stageKey;
            if (terminal.Canceled)
            {
                stageKey = "signalr.evictionScan.canceled";
            }
            else if (failureReason is not null && failureReason.StageKey == terminal.Error)
            {
                stageKey = failureReason.StageKey;
                foreach (KeyValuePair<string, object?> pair in failureReason.Context)
                {
                    context[pair.Key] = pair.Value;
                }
            }
            else
            {
                stageKey = EndingStageKey(terminal.Error);
                if (stageKey == ScanFailedStageKey)
                {
                    // Records older versions saved hold the text itself without a FailureReason.
                    context["errorDetail"] = terminal.Error == ScanFailedStageKey
                        ? null
                        : terminal.Error;
                }
            }
            return _notifications.NotifyAllAsync(
                SignalREvents.EvictionScanComplete,
                new EvictionScanComplete(
                    Success: terminal.Success,
                    OperationId: repair.Id,
                    StageKey: stageKey,
                    Processed: state.Processed,
                    Evicted: state.Evicted,
                    UnEvicted: state.UnEvicted,
                    Error: terminal.Canceled ? terminal.Error : null,
                    Context: context,
                    Canceled: terminal.Canceled));
        };

        var restored = _operationTracker.TryRestoreOperation(
            repair.Id,
            repair.Type,
            repair.Name,
            cts,
            new Dictionary<string, object?>(),
            onTerminalCleanup: () => _evictionScanTerminalStates.TryRemove(repair.Id, out _),
            onTerminalEmit: emit,
            startedAt: repair.StartedAt,
            notice: repair.Notice,
            ownerCompletes: true);
        if (!restored)
        {
            cts.Dispose();
            return Task.CompletedTask;
        }

        // A scan that left cache folders unchecked ends amber after a restart too.
        if (metrics.UncheckedFolders is { Count: > 0 } folders)
        {
            _operationTracker.SetWarning(repair.Id, new RunWarning(
                "common.notifications.warnings.cacheFoldersUnchecked",
                new Dictionary<string, object?> { ["folders"] = string.Join(", ", folders) }));
        }

        // A scan whose game detection failed ends amber after a restart too.
        SetDetectionWarning(repair.Id, metrics.DetectionError, metrics.DetectionStageKey);

        _evictionScanTerminalStates[repair.Id] = state;
        lock (_evictionScanTerminalStates)
        {
            _currentScanOperationId = repair.Id;
            _currentScanProgressContext = null;
        }
        return Task.CompletedTask;
    }

    private Task RestoreEvictionRemovalRepairAsync(OperationRepair repair)
    {
        var metrics = repair.EvictionRemoval
            ?? throw new InvalidDataException($"Eviction removal repair {repair.Id} has no metrics.");
        var state = new EvictionRemovalTerminalState
        {
            StageKey = metrics.StageKey,
            DownloadsRemoved = metrics.DownloadsRemoved,
            LogEntriesRemoved = metrics.LogEntriesRemoved
        };
        var cts = new CancellationTokenSource();
        var restored = _operationTracker.TryRestoreOperation(
            repair.Id,
            repair.Type,
            repair.Name,
            cts,
            metrics.Selection,
            onTerminalCleanup: () => _evictionRemovalTerminalStates.TryRemove(repair.Id, out _),
            onTerminalEmit: BuildTerminalEmit(() => repair.Id, state),
            startedAt: repair.StartedAt,
            notice: repair.Notice,
            ownerCompletes: true);
        if (!restored)
        {
            cts.Dispose();
            return Task.CompletedTask;
        }

        _evictionRemovalTerminalStates[repair.Id] = state;
        return Task.CompletedTask;
    }

    private async Task FinalizeEvictionScanAsync(
        OperationRepair repair,
        CancellationToken cancellationToken)
    {
        if (!repair.EvictionScanId.HasValue)
        {
            return;
        }

        await FinalizeEvictionScanAttemptAsync(
            repair,
            repair.EvictionScanId.Value,
            saveScanMetrics: true,
            cancellationToken: cancellationToken);
    }

    public virtual async Task ReconcileRepairAsync(
        OperationRepair repair,
        CancellationToken cancellationToken)
    {
        var sources = repair.Sources
            .Where(source => source.NativeLaunchAuthorized
                && source.ReconcileCache
                && !string.IsNullOrWhiteSpace(source.CacheRoot)
                && !string.IsNullOrWhiteSpace(source.KeyScheme))
            .ToList();
        if (sources.Count == 0)
        {
            return;
        }

        if (repair.EvictionScanId is Guid previousScanId)
        {
            using var previousScope = _serviceProvider.CreateScope();
            var previousContext = previousScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var previous = await previousContext.EvictionScanCheckpoints
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    entry => entry.OperationId == previousScanId,
                    cancellationToken)
                ?? throw new InvalidDataException(
                    $"Eviction scan checkpoint {previousScanId} was not found.");
            var finalizedBeforeResume = previous.FinalizedAtUtc.HasValue;
            await FinalizeEvictionScanAttemptAsync(
                repair,
                previousScanId,
                saveScanMetrics: false,
                cancellationToken: cancellationToken);
            if (finalizedBeforeResume)
            {
                return;
            }
        }

        var scanId = Guid.NewGuid();
        while (scanId == repair.Id)
        {
            scanId = Guid.NewGuid();
        }

        using (var checkpointScope = _serviceProvider.CreateScope())
        {
            var checkpointContext = checkpointScope.ServiceProvider.GetRequiredService<AppDbContext>();
            checkpointContext.EvictionScanCheckpoints.Add(new EvictionScanCheckpoint
            {
                OperationId = scanId,
                StartedAtUtc = DateTime.UtcNow
            });
            await checkpointContext.SaveChangesAsync(cancellationToken);
        }

        var repairOwner = _serviceProvider.GetRequiredService<OperationStateService>();
        await repairOwner.SaveRepairAsync(
            repair.Id,
            current => current.EvictionScanId = scanId,
            cancellationToken);

        var datasourcePath = Path.GetTempFileName();
        var progressPath = Path.GetTempFileName();
        var repairPath = Path.GetTempFileName();
        try
        {
            List<ResolvedDatasource> enabledSources = _datasourceService.GetDatasources()
                .Where(source => source.Enabled && !string.IsNullOrWhiteSpace(source.CachePath))
                .ToList();
            ResolvedDatasource? defaultDatasource = _datasourceService.GetDefaultDatasource();
            long? sliceSize = _stateService.GetCacheSliceSizeBytes();
            HashSet<string> targetDatasources = sources
                .Select(source => source.Datasource)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Task<DatasourceCapabilities>[] capabilityTasks = enabledSources
                .Select(source => _capabilityService.GetCapabilitiesAsync(source, cancellationToken))
                .ToArray();
            try
            {
                await Task.WhenAll(capabilityTasks);
            }
            catch (ServiceUnavailableException)
            {
                // Read each task individually below so a stalled log mount on a non-target datasource
                // does not fail the repair, while a stall on a targeted datasource still throws.
            }

            string[] keySchemes = new string[enabledSources.Count];
            for (int index = 0; index < enabledSources.Count; index++)
            {
                ResolvedDatasource source = enabledSources[index];
                string datasource = source.Name;
                try
                {
                    DatasourceCapabilities capabilities = await capabilityTasks[index];
                    keySchemes[index] = DatasourceCapabilityService.GetSchemeWireValue(capabilities);
                }
                catch (ServiceUnavailableException error) when (!targetDatasources.Contains(datasource))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _logger.LogWarning(
                        "[EvictionScan] Log directory for non-target datasource '{Datasource}' did not answer during repair {OperationId}; listing it with unknown key scheme: {Error}",
                        datasource,
                        repair.Id,
                        error.Message);
                    keySchemes[index] = "unknown";
                }
            }

            var datasourceConfig = enabledSources
                .Select((source, index) => new
                {
                    name = source.Name,
                    cachePath = source.CachePath,
                    isDefault = source == defaultDatasource,
                    // A datasource outside the repair may have no key recipe or an unanswered log mount;
                    // it is listed, not scanned.
                    keyScheme = keySchemes[index],
                    sliceSize
                })
                .ToArray();
            var document = new CacheRepairDocument
            {
                OperationId = repair.Id,
                Sources = sources.Select(source => new CacheRepairSource
                {
                    Name = source.Datasource,
                    CachePath = source.CacheRoot!,
                    KeyScheme = source.KeyScheme!
                }).ToList(),
                Target = repair.Target
            };
            await File.WriteAllTextAsync(
                datasourcePath,
                JsonSerializer.Serialize(datasourceConfig, RepairDocumentJsonOptions),
                cancellationToken);
            await File.WriteAllTextAsync(
                repairPath,
                JsonSerializer.Serialize(document, RepairDocumentJsonOptions),
                cancellationToken);

            // Not tied to the card's operation: a force stop of the card must not kill a repair,
            // which always runs to completion.
            var result = await _rustProcessHelper.RunEvictionScanAsync(
                datasourcePath,
                progressPath,
                operationId: null,
                onProgressEvent: null,
                scanId: scanId,
                repairPath: repairPath,
                cancellationToken: cancellationToken);
            var scanResult = ParseScanResult(result);

            await FinalizeEvictionScanAttemptAsync(
                repair,
                scanId,
                saveScanMetrics: false,
                cancellationToken: cancellationToken,
                markFinalized: scanResult.Success);

            if (!scanResult.Success)
            {
                // The repair card shows the key in the reader's language and has no room for the
                // child's own text, which stays in the message for the log. Its action is the card's
                // Retry: a scan from the Storage page leaves this repair failed.
                throw new ServiceUnavailableException($"Eviction repair scan {scanId} failed: {scanResult.Error}")
                {
                    StageKey = scanResult.Error switch
                    {
                        ScanStoppedStageKey => "signalr.evictionScan.repairStopped",
                        RustProcessHelper.SilenceStopStageKey => RustProcessHelper.SilenceStopStageKey,
                        _ => "signalr.evictionScan.repairFailed"
                    }
                };
            }
        }
        finally
        {
            await _rustProcessHelper.DeleteTempFileAsync(datasourcePath);
            await _rustProcessHelper.DeleteTempFileAsync(progressPath);
            await _rustProcessHelper.DeleteTempFileAsync(repairPath);
        }
    }

    private async Task FinalizeEvictionScanAttemptAsync(
        OperationRepair repair,
        Guid scanId,
        bool saveScanMetrics,
        CancellationToken cancellationToken,
        bool markFinalized = true)
    {
        using var scope = _serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var checkpoint = await context.EvictionScanCheckpoints
            .SingleOrDefaultAsync(entry => entry.OperationId == scanId, cancellationToken)
            ?? throw new InvalidDataException($"Eviction scan checkpoint {scanId} was not found.");
        if (checkpoint.Processed < 0
            || checkpoint.Evicted < 0
            || checkpoint.UnEvicted < 0
            || checkpoint.Evicted > checkpoint.Processed - checkpoint.UnEvicted)
        {
            throw new InvalidDataException(
                $"Eviction scan checkpoint {scanId} has invalid counters.");
        }

        if (!checkpoint.FinalizedAtUtc.HasValue)
        {
            if (checkpoint.UnEvicted > 0)
            {
                await UnevictCachedGameDetectionsAsync(
                    context,
                    _logger,
                    _cacheDetections,
                    _evictedDetectionPreservationService,
                    cancellationToken);
                await UnevictCachedServiceDetectionsAsync(
                    context,
                    _logger,
                    _cacheDetections,
                    cancellationToken);
            }

            if (checkpoint.Evicted > 0)
            {
                await EvictCachedGameDetectionsAsync(context, _logger, cancellationToken);
                await EvictCachedServiceDetectionsAsync(context, _logger, cancellationToken);
            }

            await _gameCacheDetectionService.RecoverEvictedGamesAsync(cancellationToken);
            await _gameCacheDetectionService.RecoverEvictedServicesAsync(cancellationToken);
            var prefillRowsRemoved = await RemoveProvenPrefillAsync(
                context,
                repair.Target,
                cancellationToken);
            // The prefill picker also hides the badge of an app whose downloads are evicted, so a
            // scan that moved any eviction flag refreshes it.
            if (prefillRowsRemoved > 0 || checkpoint.Evicted > 0 || checkpoint.UnEvicted > 0)
            {
                await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
            }

            await scope.ServiceProvider
                .GetRequiredService<CorruptionDetectionService>()
                .InvalidateRepairAsync(repair, cancellationToken);
            await _gameCacheDetectionService.RefreshDiskSummaryAndInvalidateAsync(cancellationToken);
            // A normal eviction scan deletes no cache file, so the Cache Files card keeps its scan.
            if (repair.Type != OperationType.EvictionScan)
            {
                await scope.ServiceProvider
                    .GetRequiredService<CacheManagementService>()
                    .UpdateCachedScanAfterRepairAsync(repair);
            }

            if (repair.Type == OperationType.EvictionScan
                && (checkpoint.Evicted > 0 || checkpoint.UnEvicted > 0))
            {
                await _notifications.NotifyAllAsync(
                    SignalREvents.DownloadsRefresh,
                    new SignalRNotifications.HistoryRefresh());
            }

            if (markFinalized)
            {
                checkpoint.FinalizedAtUtc = DateTime.UtcNow;
                await context.SaveChangesAsync(cancellationToken);
            }
        }

        if (!saveScanMetrics)
        {
            return;
        }

        if (_evictionScanTerminalStates.TryGetValue(repair.Id, out var terminal))
        {
            terminal.Processed = checkpoint.Processed;
            terminal.Evicted = checkpoint.Evicted;
            terminal.UnEvicted = checkpoint.UnEvicted;
        }

        var repairOwner = _serviceProvider.GetRequiredService<OperationStateService>();
        await repairOwner.SaveRepairAsync(
            repair.Id,
            current =>
            {
                current.EvictionScan = new EvictionScanRepair
                {
                    Processed = checkpoint.Processed,
                    Evicted = checkpoint.Evicted,
                    UnEvicted = checkpoint.UnEvicted,
                    DetectionError = current.EvictionScan?.DetectionError,
                    DetectionStageKey = current.EvictionScan?.DetectionStageKey,
                    UncheckedFolders = current.EvictionScan?.UncheckedFolders
                };
            },
            cancellationToken);
    }

    /// <summary>
    /// The database half of a completed cache clear's repair. In one transaction it marks evicted
    /// the finished byte-backed downloads, ended before the clear started, of every cleared source
    /// the full scan will not reach (no scan follows a clean clear without download traffic, and a
    /// source without a key scheme or a receipt cannot be scanned), and it wipes the prefill "Cached"
    /// badges; then it refreshes the projections built on those rows. A source that was never launched
    /// (its cache folder held no files) is never evicted. A clear that did not complete leaves the rest
    /// to its full scan, but no scan can check a source without a key scheme, so such a source that the
    /// clear finished is evicted here too. A source with no key scheme, or whose receipt is not there,
    /// is evicted only when its clear kept nothing. A cache folder that is missing or refuses the app
    /// ends this with that error, so the repair tries again later.
    /// </summary>
    public async Task EvictClearedSourcesAsync(
        OperationRepair repair,
        bool skipsCacheScan,
        CancellationToken cancellationToken)
    {
        var completed = repair.Outcome == OperationStatus.Completed;
        // Matched case-insensitively: Downloads.Datasource drifts in case from the configured
        // name (rows stored as 'Default' against a 'default' config were observed live).
        List<string> datasourceNames = [];
        foreach (OperationRepairSource source in repair.Sources)
        {
            bool shouldEvict;
            if (!source.NativeLaunchAuthorized)
            {
                shouldEvict = false;
            }
            else if (source.KeyScheme is null)
            {
                shouldEvict = source.NativeCompletionAccepted;
            }
            else if (!completed)
            {
                shouldEvict = false;
            }
            else if (skipsCacheScan || source.ReceiptPath is null)
            {
                shouldEvict = true;
            }
            else
            {
                string receiptPath = source.ReceiptPath;
                string receiptFolder = Path.GetDirectoryName(receiptPath)!;
                bool receiptExists = await LogMount.AskAsync(
                    () =>
                    {
                        if (FilePresence.IsThere(receiptPath))
                        {
                            return true;
                        }
                        // Without the folder nothing shows whether the clear left a receipt or files in it.
                        if (!Directory.Exists(receiptFolder))
                        {
                            throw new DirectoryNotFoundException($"Cache folder '{receiptFolder}' is missing.");
                        }
                        return false;
                    },
                    receiptFolder,
                    MountKind.Cache,
                    cancellationToken);
                // An unmounted disk leaves an empty folder with no receipt, so a clear that kept files is left to
                // the scan, which marks nothing there.
                shouldEvict = !receiptExists && source.NativeCompletionAccepted;
            }

            if (shouldEvict)
            {
                datasourceNames.Add(source.Datasource.ToLowerInvariant());
            }
        }
        datasourceNames = datasourceNames
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (!completed && datasourceNames.Count == 0)
        {
            return;
        }

        using var scope = _serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var retryPolicy = context.Database.CreateExecutionStrategy();
        int prefillRowsRemoved = await retryPolicy.ExecuteAsync(async () =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync(
                System.Data.IsolationLevel.ReadCommitted,
                cancellationToken);
            await context.Downloads
                .Where(download =>
                    !download.IsActive
                    && !download.IsEvicted
                    && (download.CacheHitBytes > 0 || download.CacheMissBytes > 0)
                    && download.EndTimeUtc < repair.StartedAt
                    && datasourceNames.Contains(download.Datasource.ToLower()))
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(download => download.IsEvicted, true)
                        .SetProperty(download => download.EvictedAtUtc, DateTime.UtcNow),
                    cancellationToken);

            // The badges record what prefill put on disk and carry no datasource, so a clear
            // falsifies every one recorded before it ended; a prefill that ran between the clear
            // and a Retry of this repair recorded files that are still there.
            int prefillRemoved = await context.PrefillCachedDepots
                    .Where(depot => depot.CachedAtUtc < repair.RunEndedAt)
                    .ExecuteDeleteAsync(cancellationToken)
                + await context.PrefillCachedApps
                    .Where(app => app.CachedAtUtc < repair.RunEndedAt)
                    .ExecuteDeleteAsync(cancellationToken);

            // No token: a stop while the commit's answer is out cannot tell whether the rows were evicted.
            await transaction.CommitAsync(CancellationToken.None);
            return prefillRemoved;
        });

        if (prefillRowsRemoved > 0)
        {
            await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
        }

        // These run also when no download was left to evict: a run that stopped after the commit above leaves
        // them to the next one, which finds every download marked already. The eviction is committed, so they
        // take no token.
        await EvictCachedGameDetectionsAsync(context, _logger, CancellationToken.None);
        await EvictCachedServiceDetectionsAsync(context, _logger, CancellationToken.None);
        await _gameCacheDetectionService.RecoverEvictedGamesAsync(CancellationToken.None);
        await _gameCacheDetectionService.RecoverEvictedServicesAsync(CancellationToken.None);
        await scope.ServiceProvider
            .GetRequiredService<CorruptionDetectionService>()
            .InvalidateRepairAsync(repair, CancellationToken.None);
        await _gameCacheDetectionService.RefreshDiskSummaryAndInvalidateAsync(CancellationToken.None);
    }

    private async Task FinalizeEvictionRemovalAsync(
        OperationRepair repair,
        CancellationToken cancellationToken)
    {
        var metrics = repair.EvictionRemoval
            ?? throw new InvalidDataException($"Eviction removal repair {repair.Id} has no metrics.");
        using var scope = _serviceProvider.CreateScope();

        if (_evictionRemovalTerminalStates.TryGetValue(repair.Id, out var terminal))
        {
            terminal.StageKey = metrics.StageKey;
            terminal.DownloadsRemoved = metrics.DownloadsRemoved;
            terminal.LogEntriesRemoved = metrics.LogEntriesRemoved;
        }

        OperationStateService repairOwner = scope.ServiceProvider.GetRequiredService<OperationStateService>();
        OperationRepair storedRepair = repairOwner.GetPendingRepairs().Single(candidate => candidate.Id == repair.Id);
        HashSet<string> appliedDatasources = repair.Sources
            .Select(source => source.Datasource)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<OperationRepairSource> redoSources = storedRepair.Sources
            .Where(source => appliedDatasources.Contains(source.Datasource))
            .ToList();
        // For an eviction removal, LogPositionsKept is set only after the database commit, so one marked
        // source (changed or not) proves that the log purge and row deletes of all sources are already done.
        if (redoSources.Any(OperationStateService.LogStepUnfinished)
            && !storedRepair.Sources.Any(source => source.LogPositionsKept))
        {
            await RunEvictionLogStepAsync(
                scope.ServiceProvider.GetRequiredService<AppDbContext>(),
                repair.Id,
                metrics.Selection,
                redoSources,
                cancellationToken);
        }

        if (!repair.DatabaseWriteStarted)
        {
            return;
        }

        EvictionRemovalMetadata selection = metrics.Selection;
        if (selection.Scope is not null)
        {
            AppDbContext context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            EvictionScope target = Enum.Parse<EvictionScope>(selection.Scope, ignoreCase: true);
            string key = selection.Key
                ?? throw new InvalidDataException($"Eviction removal repair {repair.Id} has no key for its {selection.Scope} selection.");
            // The write starts before the log step waits for its lock, so a stop in between has deleted nothing. A
            // later scan can also have marked new downloads evicted. Either way the row still stands for them.
            if (!await EvictedDownloadsOf(context, target, key, selection.GameKey).AnyAsync(cancellationToken))
            {
                await EndDetectionRowAsync(context, target, key, selection.GameKey, cancellationToken);
            }
        }

        await scope.ServiceProvider
            .GetRequiredService<CorruptionDetectionService>()
            .InvalidateRepairAsync(repair, cancellationToken);
        // An eviction removal deletes rows and log lines of downloads whose files are already gone,
        // and no cache file, so the Cache Files card keeps its scan.
        await _gameCacheDetectionService.RefreshDiskSummaryAndInvalidateAsync(cancellationToken);
    }

    private static async Task<int> RemoveProvenPrefillAsync(
        AppDbContext context,
        CacheRepairTarget? target,
        CancellationToken cancellationToken)
    {
        IQueryable<Download> downloads = context.Downloads;
        IQueryable<PrefillCachedApp> appsQuery;
        IQueryable<PrefillCachedDepot>? depotsQuery;
        if (target != null)
        {
            downloads = target switch
            {
                { SteamAppId: { } appId } => downloads.Where(download =>
                    download.SteamAppId == appId && download.EpicAppId == null),
                // The repair load replaces an Epic target saved without its app id, so every Epic target here has one.
                { EpicGame: { } } => downloads.Where(download =>
                    download.Service == "epicgames" && download.EpicAppId == target.GameKey),
                // The repair load replaces a named target saved without its key, so every named target here has one.
                { GameName: { }, Service: { } service } => downloads.WhereNamedGame(service, target.GameKey!),
                { Service: { } service } => downloads.Where(download =>
                    download.SteamAppId == null
                    && download.EpicAppId == null
                    && download.Service == service),
                _ => throw new InvalidDataException("Cache repair target has no selector.")
            };

            if (!await downloads.AnyAsync(cancellationToken)
                || await downloads.AnyAsync(download => !download.IsEvicted, cancellationToken))
            {
                return 0;
            }

            appsQuery = PrefillCacheService.MatchingCachedApps(context, downloads, evictedAfterRecorded: true);
            depotsQuery = target.SteamAppId is { } steamAppId
                ? PrefillCacheService.EvictedCachedDepots(context)
                    .Where(depot => depot.AppId == steamAppId)
                : null;
        }
        else
        {
            appsQuery = PrefillCacheService.EvictedCachedApps(context);
            depotsQuery = PrefillCacheService.EvictedCachedDepots(context);
        }

        // A prefill can save a record again at any moment, so each delete here finds its rows itself
        // and takes no ids that were read earlier. The in-memory test provider has no ExecuteDeleteAsync.
        if (context.Database.IsRelational())
        {
            int appsRemoved = await appsQuery.ExecuteDeleteAsync(cancellationToken);
            int depotsRemoved = depotsQuery is null
                ? 0
                : await depotsQuery.ExecuteDeleteAsync(cancellationToken);
            return appsRemoved + depotsRemoved;
        }

        List<PrefillCachedApp> apps = await appsQuery.ToListAsync(cancellationToken);
        List<PrefillCachedDepot> depots = depotsQuery is null
            ? []
            : await depotsQuery.ToListAsync(cancellationToken);
        if (apps.Count + depots.Count == 0)
        {
            return 0;
        }

        context.PrefillCachedApps.RemoveRange(apps);
        context.PrefillCachedDepots.RemoveRange(depots);
        await context.SaveChangesAsync(cancellationToken);
        return apps.Count + depots.Count;
    }

    private static Dictionary<string, object?> BuildScanProgressContext(EvictionScanProgressData progress)
    {
        if (progress.Context != null && progress.Context.Count > 0)
        {
            return new Dictionary<string, object?>(progress.Context);
        }

        return new Dictionary<string, object?>
        {
            ["totalProcessed"] = progress.Processed,
            ["totalEstimate"] = progress.TotalEstimate
        };
    }

    /// <summary>
    /// Registers an EvictionScan operation whose terminal SignalR event fires EXACTLY ONCE from
    /// inside CompleteOperation (via onTerminalEmit). An empty terminal-state holder is created up
    /// front and captured by value; ReconcileCacheFilesAsync fills it just before CompleteOperation.
    /// The run's notice decides how the tracker draws it, so the terminal carries no display flags.
    /// </summary>
    private Guid RegisterEvictionScanOperation(string name, CancellationTokenSource cts, RunNotice notice)
    {
        var parked = notice.OperationId is Guid parkedId ? _operationTracker.GetOperation(parkedId) : null;
        var continueWaiting = parked?.Status == OperationStatus.Queued
            && parked.Type == OperationType.EvictionScan
            && parked.CancellationTokenSource == cts;
        var terminalState = new EvictionScanTerminalState();
        Guid operationId = default;
        var scanState = new Dictionary<string, object?>();
        Action finish = () =>
        {
                _evictionScanTerminalStates.TryRemove(operationId, out _);
                lock (_evictionScanTerminalStates)
                {
                    if (_currentScanOperationId == operationId)
                    {
                        _currentScanProgressContext = null;
                        _currentScanOperationId = null;
                    }
                }
            };
        Func<OperationTerminalInfo, Task> emit = terminal =>
            {
                var context = new Dictionary<string, object?>
                {
                    ["totalProcessed"] = terminalState.Processed,
                    ["totalEvicted"] = terminalState.Evicted,
                    ["totalUnEvicted"] = terminalState.UnEvicted
                };
                if (terminalState.DetectionError != null) context["detectionError"] = terminalState.DetectionError;
                if (terminalState.DetectionStageKey != null) context["detectionStageKey"] = terminalState.DetectionStageKey;

                if (terminal.Canceled)
                {
                    return _notifications.NotifyAllAsync(SignalREvents.EvictionScanComplete, new EvictionScanComplete(
                        Success: false,
                        OperationId: operationId,
                        StageKey: "signalr.evictionScan.canceled",
                        Processed: 0,
                        Evicted: 0,
                        UnEvicted: 0,
                        Context: context,
                        Canceled: true));
                }

                // Above the success branch: a refused run completes successfully because it did
                // not fail, so without this it would announce itself as a finished scan that
                // found nothing to evict.
                if (terminal.Skipped)
                {
                    return _notifications.NotifyAllAsync(SignalREvents.EvictionScanComplete, new EvictionScanComplete(
                        Success: true,
                        OperationId: operationId,
                        // The generic skip key and no error: the only run outcome that sets Skipped is
                        // the download refusal, and the schedule holds that run on a waiting card that
                        // says why in the reader's language. The card keeps that sentence only while
                        // this event names no error; the row carries the reason for Schedule History.
                        StageKey: "signalr.generic.skipped",
                        Processed: 0,
                        Evicted: 0,
                        UnEvicted: 0,
                        Context: context,
                        Skipped: true));
                }

                if (terminal.Success)
                {
                    return _notifications.NotifyAllAsync(SignalREvents.EvictionScanComplete, new EvictionScanComplete(
                        Success: true,
                        OperationId: operationId,
                        StageKey: "signalr.evictionScan.complete",
                        Processed: terminalState.Processed,
                        Evicted: terminalState.Evicted,
                        UnEvicted: terminalState.UnEvicted,
                        Context: context));
                }

                RunWarning? failureReason = _operationTracker.GetOperation(operationId)?.FailureReason;
                string stageKey;
                string? errorDetail = null;
                if (failureReason is not null && failureReason.StageKey == terminal.Error)
                {
                    stageKey = failureReason.StageKey;
                    foreach (KeyValuePair<string, object?> pair in failureReason.Context)
                    {
                        context[pair.Key] = pair.Value;
                    }
                }
                else
                {
                    stageKey = EndingStageKey(terminal.Error);
                    if (stageKey == ScanFailedStageKey)
                    {
                        // Any other ending here carries plain error text as its detail.
                        errorDetail = terminal.Error == ScanFailedStageKey
                            ? null
                            : terminal.Error;
                        context["errorDetail"] = errorDetail;
                    }
                }
                return _notifications.NotifyOperationFailedAsync(SignalREvents.EvictionScanComplete, new EvictionScanComplete(
                    Success: false,
                    OperationId: operationId,
                    StageKey: stageKey,
                    Processed: 0,
                    Evicted: 0,
                    UnEvicted: 0,
                    Context: context)
                {
                    ErrorDetail = terminalState.FailureText ?? errorDetail
                });
            };

        if (continueWaiting)
        {
            if (parked == null || !_operationTracker.BeginWaitingOperation(
                    parked.Id,
                    scanState,
                    finish,
                    emit,
                    ownerCompletes: true))
            {
                return Guid.Empty;
            }

            operationId = parked.Id;
        }
        else
        {
            operationId = _operationTracker.RegisterOperation(
                OperationType.EvictionScan,
                name,
                cts,
                scanState,
                finish,
                emit,
                notice: notice,
                ownerCompletes: true);
        }

        _evictionScanTerminalStates[operationId] = terminalState;
        lock (_evictionScanTerminalStates)
        {
            _currentScanOperationId = operationId;
            _currentScanProgressContext = null;
        }
        cts.Token.Register(() => notice.Cancel(_operationTracker, operationId));
        notice.Attach(_operationTracker, operationId);
        return operationId;
    }

    /// <summary>
    /// Phase one of every scan: a full game detection under this scan's operation, so a game whose
    /// files came back since the last detection is re-sized before the scan zeroes what is gone.
    /// The detection runs with its own card hidden (its data events still fire), its percent is
    /// forwarded onto this scan's card, and canceling the scan cancels it. A refused or failed
    /// detection is logged and the scan goes on, because the scan reports its own gates itself.
    /// A scan promoted from behind a successful full detection reuses that detection when nothing
    /// has invalidated it and no download is writing the cache.
    /// </summary>
    private async Task RunFullDetectionPhaseAsync(
        Guid operationId,
        CancellationToken cancellationToken)
    {
        var blockedBy = _operationTracker.GetOperation(operationId)?.Notice?.BlockedByOperationId;
        if (blockedBy is Guid reusableDetectionId &&
            _gameCacheDetectionService.HasReusableFullDetection(reusableDetectionId))
        {
            _logger.LogInformation(
                "[EvictionScan] Reusing completed full detection {DetectionId}",
                reusableDetectionId);
            return;
        }

        Guid? detectionId;
        try
        {
            var childNotice = new RunNotice(NotificationMode.Hidden, RunTrigger.Manual);
            detectionId = await _gameCacheDetectionService.StartDetectionAsync(
                incremental: false,
                notice: childNotice,
                parentOperationId: operationId);
        }
        catch (ValidationException ex)
        {
            _logger.LogWarning("[EvictionScan] Full detection ahead of the scan declined: {Reason}", ex.Message);
            return;
        }

        if (detectionId == null)
        {
            _logger.LogWarning("[EvictionScan] A game detection is already running, so the scan continues without its own");
            return;
        }

        var finished = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnTerminal(OperationInfo operation)
        {
            if (operation.Id == detectionId.Value)
            {
                finished.TrySetResult(operation);
            }
        }

        _operationTracker.OperationTerminal += OnTerminal;
        // Canceling the scan cancels the detection it is waiting on. The wait still ends on the
        // detection's own terminal, which keeps the single-owner ordering the tracker expects.
        using CancellationTokenRegistration cancelDetection = cancellationToken.Register(() => { _operationTracker.CancelOperation(detectionId.Value); });
        try
        {
            OperationInfo? terminal = null;
            // The detection's walk count, already summed across its datasources. The last one seen
            // is kept, so the card holds still while the detection queries the database or starts
            // the next datasource's walk.
            Dictionary<string, object?>? walkCount = null;
            while (!finished.Task.IsCompleted)
            {
                var detection = _operationTracker.GetOperation(detectionId.Value);
                if (detection == null || detection.Status.IsTerminal())
                {
                    terminal = detection;
                    // Finished before the subscription landed, or already gone from the tracker.
                    break;
                }

                CacheWalkCount? currentWalk = detection.Metadata is GameDetectionMetrics detectionMetrics
                    ? detectionMetrics.WalkCount
                    : null;
                if (currentWalk != null)
                {
                    walkCount = new Dictionary<string, object?>
                    {
                        ["filesScanned"] = currentWalk.FilesScanned,
                        ["gbScanned"] = currentWalk.GbScanned
                    };
                }

                await ReportScanProgressAsync(
                    operationId,
                    detection.PercentComplete,
                    walkCount == null ? "signalr.evictionScan.detectingGames" : "signalr.evictionScan.detectingGamesScanned",
                    new EvictionScanResult(),
                    walkCount);

                await Task.WhenAny(finished.Task, Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken.None));
            }

            terminal ??= finished.Task.IsCompletedSuccessfully ? finished.Task.Result : _operationTracker.GetOperation(detectionId.Value);
            if (terminal?.Status == OperationStatus.Failed)
            {
                // A detection that failed on the generic key keeps its error text, which the scan words inside
                // the fatal key. Any other ending key names the reason itself, so readers translate that key
                // and never print it as text; a detection another actor ended first has only its run's key.
                var metrics = terminal.Metadata as GameDetectionMetrics;
                string? detectionError = null;
                string? detectionStageKey = null;
                if (metrics?.CompletionStageKey == "signalr.generic.failed"
                    && metrics.Error is { Length: > 0 } errorText)
                {
                    detectionError = errorText;
                }
                else
                {
                    detectionStageKey = metrics?.CompletionStageKey ?? terminal.Message;
                }
                _operationTracker.UpdateMetadata(operationId, values =>
                {
                    if (_evictionScanTerminalStates.TryGetValue(operationId, out var terminalState))
                    {
                        terminalState.DetectionError = detectionError;
                        terminalState.DetectionStageKey = detectionStageKey;
                    }
                });
                // Kept on the repair record at once, so a restart before the run ends restores the failure.
                await _serviceProvider.GetRequiredService<OperationStateService>().SaveRepairAsync(
                    operationId,
                    repair =>
                    {
                        repair.EvictionScan!.DetectionError = detectionError;
                        repair.EvictionScan.DetectionStageKey = detectionStageKey;
                    },
                    cancellationToken);
                SetDetectionWarning(operationId, detectionError, detectionStageKey);
                await ReportScanProgressAsync(operationId, terminal.PercentComplete,
                    "signalr.evictionScan.detectingGames", new EvictionScanResult());
            }

            _logger.LogInformation(
                "[EvictionScan] Full detection ahead of the scan {Outcome} (operation: {DetectionId})",
                terminal?.Status == OperationStatus.Canceled ? "was canceled" : "finished",
                detectionId);
        }
        finally
        {
            _operationTracker.OperationTerminal -= OnTerminal;
        }
    }

    private async Task ReportScanProgressAsync(
        Guid operationId,
        double percentComplete,
        string stageKey,
        EvictionScanResult scanResult,
        Dictionary<string, object?>? extraContext = null)
    {
        var context = new Dictionary<string, object?>
        {
            ["totalProcessed"] = scanResult.Processed,
            ["totalEvicted"] = scanResult.Evicted,
            ["totalUnEvicted"] = scanResult.UnEvicted
        };
        if (extraContext != null)
        {
            foreach (var (key, value) in extraContext) context[key] = value;
        }
        if (_evictionScanTerminalStates.TryGetValue(operationId, out var terminalState))
        {
            if (terminalState.DetectionError != null) context["detectionError"] = terminalState.DetectionError;
            if (terminalState.DetectionStageKey != null) context["detectionStageKey"] = terminalState.DetectionStageKey;
        }

        var accepted = false;
        _operationTracker.UpdateProgress(operationId, percentComplete, stageKey, onProgress: operation =>
        {
            lock (_evictionScanTerminalStates)
            {
                if (_currentScanOperationId == operationId) _currentScanProgressContext = context;
            }
            if (operation.Metadata is Dictionary<string, object?> values) values["context"] = context;
            accepted = true;
        });

        // Same broadcast gate as the rust-tick callback: the post-scan phases (detection updates,
        // disk-summary refresh) can call this per batch. Stage transitions always emit.
        if (!accepted || !ShouldEmitScanProgress(stageKey))
        {
            return;
        }

        await _notifications.NotifyAllAsync(SignalREvents.EvictionScanProgress, new EvictionScanProgress(
            OperationId: operationId,
            Status: OperationStatus.Running.ToWireString(),
            StageKey: stageKey,
            PercentComplete: percentComplete,
            Processed: scanResult.Processed,
            TotalEstimate: scanResult.Processed,
            Evicted: scanResult.Evicted,
            UnEvicted: scanResult.UnEvicted,
            Context: context));
    }

    private void SetDetectionWarning(Guid operationId, string? detectionError, string? detectionStageKey)
    {
        if (!string.IsNullOrEmpty(detectionError))
        {
            _operationTracker.SetWarning(operationId, new RunWarning(
                "signalr.gameDetect.error.fatal",
                new Dictionary<string, object?> { ["errorDetail"] = detectionError }));
        }
        if (!string.IsNullOrEmpty(detectionStageKey))
        {
            _operationTracker.SetWarning(operationId, new RunWarning(detectionStageKey, new Dictionary<string, object?>()));
        }
    }

    /// <summary>
    /// Broadcast gate for EvictionScanProgress: pass on stage-key change or when at least
    /// <see cref="RustProcessHelper.ProgressEmitMinIntervalMs"/> has elapsed since the last emit.
    /// </summary>
    private bool ShouldEmitScanProgress(string stageKey)
    {
        var nowTicks = Environment.TickCount64;
        if (stageKey == _scanProgressLastEmitStageKey &&
            nowTicks - _scanProgressLastEmitTicks < RustProcessHelper.ProgressEmitMinIntervalMs)
        {
            return false;
        }

        _scanProgressLastEmitStageKey = stageKey;
        _scanProgressLastEmitTicks = nowTicks;
        return true;
    }

    /// <summary>
    /// The stage key a finished scan's card shows. The card prints an error as it is, so an ending
    /// that is already a key rides as the stage key, and any other error text becomes the detail of
    /// the translated failure line.
    /// </summary>
    private static string EndingStageKey(string? error) => error switch
    {
        null => "signalr.evictionScan.complete",
        ScanStoppedStageKey or NoFolderCheckedStageKey or CapabilityRefusedStageKey
            or RustProcessHelper.SilenceStopStageKey
            or "errors.corruption.keySchemeUnavailable"
            or OperationStateService.InterruptedByRestartError => error,
        _ => ScanFailedStageKey
    };

    private static string EvictionRemovalStartStageKey(EvictionScope scope) =>
        scope == EvictionScope.Service
            ? "signalr.evictionRemove.starting.service"
            : "signalr.evictionRemove.starting.entity";

    private static EvictionScanResult ParseScanResult(RustExecutionResult result)
    {
        if (result.Data != null)
        {
            try
            {
                var json = result.Data.ToString();
                if (!string.IsNullOrEmpty(json))
                {
                    var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    var parsed = JsonSerializer.Deserialize<EvictionScanResult>(json, options);
                    if (parsed != null) return parsed;
                }
            }
            catch
            {
                // Fall through to error result
            }
        }

        // A child that exited non-zero without its result line was stopped from outside, most often
        // killed for memory; its stderr holds only progress log lines, never the reason.
        return new EvictionScanResult
        {
            Success = result.Success,
            Error = result.ExitCode != 0 ? ScanStoppedStageKey : result.Error
        };
    }

    /// <summary>
    /// Terminal-metrics holder for an in-flight EvictionScan. Populated BY VALUE in
    /// ReconcileCacheFilesAsync immediately before CompleteOperation; read by the onTerminalEmit
    /// closure registered at RegisterOperation time.
    /// </summary>
    private sealed class EvictionScanTerminalState
    {
        public string? DetectionError;
        public string? DetectionStageKey;
        public string? FailureText;
        public int Processed;
        public int Evicted;
        public int UnEvicted;
    }

    /// <summary>
    /// The result of one eviction scan run. <see cref="Skipped"/> separates a run that declined to
    /// start from one that started and failed, so the card carries the reason without turning red.
    /// </summary>
    private sealed record EvictionScanRunOutcome(bool Success, string? Error, bool Skipped = false,
        bool RepairStarted = false,
        int Processed = 0, int Evicted = 0, int UnEvicted = 0, bool Canceled = false,
        RunWarning? FailureReason = null);

    /// <summary>
    /// Terminal-metrics holder for an in-flight EvictionRemoval. Populated BY VALUE in
    /// CompleteEvictionRemovalAsync immediately before CompleteOperation; read by the onTerminalEmit
    /// closure registered at RegisterOperation time.
    /// </summary>
    private sealed class EvictionRemovalTerminalState
    {
        public string StageKey = "signalr.evictionRemove.complete";
        public int DownloadsRemoved;
        public int LogEntriesRemoved;
    }

    private sealed record EvictedLogPurgeRunOptions(
        double ProgressStartPercent,
        double ProgressSpanPercent,
        string SuccessDescription,
        string SummaryDescription);

    /// <summary>
    /// Starts bulk eviction removal for all evicted records.
    /// </summary>
    /// <param name="cancellationToken">
    /// Unused for cancellation control — eviction removals are canceled via the tracker
    /// (universal cancel/force-kill drives the registered CTS). Kept so the controller can pass
    /// <c>HttpContext.RequestAborted</c> without a signature change.
    /// </param>
    public async Task<Guid> StartBulkEvictionRemovalAsync(CancellationToken cancellationToken)
    {
        var cts = new CancellationTokenSource();
        var terminalState = new EvictionRemovalTerminalState();
        Guid operationId = default;
        operationId = _operationTracker.RegisterOperation(
            OperationType.EvictionRemoval,
            "Eviction Removal",
            cts,
            new EvictionRemovalMetadata(),
            // Terminal cleanup is the sole remover of the terminal-state entry so a universal
            // force-kill (which bypasses CompleteEvictionRemovalAsync) cannot leak it.
            onTerminalCleanup: () => _evictionRemovalTerminalStates.TryRemove(operationId, out _),
            // Terminal EvictionRemovalComplete fires EXACTLY ONCE from inside CompleteOperation.
            onTerminalEmit: BuildTerminalEmit(() => operationId, terminalState),
            ownerCompletes: true);
        _evictionRemovalTerminalStates[operationId] = terminalState;
        // Held from the registration until the worker ends: a force stop during the Started send, or before the
        // removal takes its own hold, still leaves a request made meanwhile waiting on a card.
        var hold = HoldEvictionRemoval(operationId, new EvictionRemovalMetadata());
        try
        {
            await _notifications.NotifyAllAsync(
                SignalREvents.EvictionRemovalStarted,
                new EvictionRemovalStarted("signalr.evictionRemove.starting.bulk", operationId));
        }
        catch
        {
            // No worker starts, so nothing else releases the hold.
            hold.Dispose();
            throw;
        }

        _ = Task.Run(async () =>
        {
            // Do NOT dispose cts here: the tracker owns its lifetime and disposes it in
            // CompleteOperation. Disposing it from the worker races the tracker's cancel path.
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await RemoveEvictedRecordsAsync(context, cts.Token, operationId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[EvictionRemoval] Unhandled error before removal started");
                // A refusal names its reason by key and context, so the card shows that reason in the reader's language.
                RunWarning? refusal = RefusalReason(ex);
                await CompleteRemovalAsync(
                    operationId,
                    success: false,
                    stageKey: refusal is not null ? refusal.StageKey : "signalr.evictionRemove.failedToStart",
                    error: refusal is not null ? null : ex.Message,
                    failureReason: refusal);
            }
            finally
            {
                hold.Dispose();
            }
        }, CancellationToken.None);

        return operationId;
    }

    /// <summary>
    /// Starts scoped eviction removal for a single game or service.
    /// </summary>
    /// <param name="cancellationToken">
    /// Unused for cancellation control — eviction removals are canceled via the tracker
    /// (universal cancel/force-kill drives the registered CTS). Kept so the controller can pass
    /// <c>HttpContext.RequestAborted</c> without a signature change.
    /// </param>
    public async Task<Guid> StartScopedEvictionRemovalAsync(
        EvictionScope scope,
        string key,
        string? resolvedGameName,
        string? resolvedGameAppId,
        CancellationToken cancellationToken,
        string? resolvedEpicAppId = null,
        string? namedGameName = null,
        string? namedGameKey = null)
    {
        var cts = new CancellationTokenSource();
        var metadata = new EvictionRemovalMetadata
        {
            Scope = scope.ToString().ToLowerInvariant(),
            Key = key,
            GameName = resolvedGameName
        };
        if (scope == EvictionScope.Named)
        {
            metadata.GameKey = namedGameKey;
        }
        var terminalState = new EvictionRemovalTerminalState();
        Guid operationId = default;
        operationId = _operationTracker.RegisterOperation(
            OperationType.EvictionRemoval,
            $"Eviction Removal ({scope}: {key})",
            cts,
            metadata,
            // Terminal cleanup is the sole remover of the terminal-state entry so a universal
            // force-kill (which bypasses CompleteEvictionRemovalAsync) cannot leak it.
            onTerminalCleanup: () => _evictionRemovalTerminalStates.TryRemove(operationId, out _),
            // Terminal EvictionRemovalComplete fires EXACTLY ONCE from inside CompleteOperation.
            onTerminalEmit: BuildTerminalEmit(() => operationId, terminalState),
            ownerCompletes: true,
            target: key);
        _evictionRemovalTerminalStates[operationId] = terminalState;
        // Held from the registration until the worker ends, as in the bulk start.
        var hold = HoldEvictionRemoval(operationId, metadata);
        try
        {
            await _notifications.NotifyAllAsync(
                SignalREvents.EvictionRemovalStarted,
                new EvictionRemovalStarted(
                    EvictionRemovalStartStageKey(scope),
                    operationId,
                    new Dictionary<string, object?> { ["scope"] = scope.ToString(), ["key"] = key },
                    resolvedGameName,
                    resolvedGameAppId,
                    resolvedEpicAppId,
                    GameKey: scope == EvictionScope.Named ? namedGameKey : null));
        }
        catch
        {
            // No worker starts, so nothing else releases the hold.
            hold.Dispose();
            throw;
        }

        _ = Task.Run(async () =>
        {
            // Do NOT dispose cts here: the tracker owns its lifetime and disposes it in
            // CompleteOperation. Disposing it from the worker races the tracker's cancel path.
            try
            {
                using var scopeLifetime = _serviceProvider.CreateScope();
                var context = scopeLifetime.ServiceProvider.GetRequiredService<AppDbContext>();
                await RemoveEvictedRecordsForEntityAsync(context, scope, key, operationId, cts.Token, namedGameName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[EvictedRemoval] Unhandled error before entity removal started ({Scope} '{Key}')", scope, key);
                // A refusal names its reason by key and context, so the card shows that reason in the reader's language.
                RunWarning? refusal = RefusalReason(ex);
                await CompleteRemovalAsync(
                    operationId,
                    success: false,
                    stageKey: refusal is not null ? refusal.StageKey : "signalr.evictionRemove.failedToStart",
                    error: refusal is not null ? null : ex.Message,
                    failureReason: refusal);
            }
            finally
            {
                hold.Dispose();
            }
        }, CancellationToken.None);

        return operationId;
    }

    /// <summary>
    /// Keeps an eviction removal visible to every conflict check until its own code ends. A force stop ends the card
    /// at once while the removal may still be deleting; without this a second removal could start beside it. The
    /// scope is the one the checker reads from the run's own selection, so the hold blocks what the run blocked.
    /// </summary>
    private IDisposable HoldEvictionRemoval(Guid operationId, EvictionRemovalMetadata selection) =>
        _serviceProvider.GetRequiredService<IOperationConflictChecker>().HoldRun(
            OperationType.EvictionRemoval,
            [ConflictScope.EvictionSelection(selection)],
            () => operationId);

    private async Task ReportRemovalProgressAsync(
        Guid operationId,
        double percentComplete,
        string status,
        string stageKey,
        int downloadsRemoved = 0,
        int logEntriesRemoved = 0,
        Dictionary<string, object?>? context = null)
    {
        var accepted = false;
        context = context == null ? null : new Dictionary<string, object?>(context);
        _operationTracker.UpdateProgress(operationId, percentComplete, stageKey, onProgress: operation =>
        {
            accepted = true;
        });
        if (!accepted) return;

        await _notifications.NotifyAllAsync(
            SignalREvents.EvictionRemovalProgress,
            new EvictionRemovalProgress(
                operationId,
                status,
                stageKey,
                percentComplete,
                downloadsRemoved,
                logEntriesRemoved,
                context));
    }

    private Task CompleteRemovalAsync(
        Guid operationId,
        bool success,
        string stageKey,
        int downloadsRemoved = 0,
        int logEntriesRemoved = 0,
        string? error = null,
        bool canceled = false,
        RunWarning? failureReason = null)
    {
        // The run ends on its stage key; an exception's text rides as the detail under it.
        _operationTracker.CompleteOperation(operationId, success, success ? null : stageKey,
            canceled: canceled, onCompleting: operation =>
            {
                if (success) operation.PercentComplete = 100;
                if (!success && error is not null) operation.ErrorDetail = error;
                // A failure whose key names its text keeps both, as the record a restart restores does.
                if (failureReason is not null) operation.FailureReason = failureReason;
                if (_evictionRemovalTerminalStates.TryGetValue(operationId, out var removalTerminalState))
                {
                    removalTerminalState.StageKey = stageKey;
                    removalTerminalState.DownloadsRemoved = downloadsRemoved;
                    removalTerminalState.LogEntriesRemoved = logEntriesRemoved;
                }
            });
        return Task.CompletedTask;
    }

    private async Task FinishEvictionRemovalRepairAsync(
        Guid operationId,
        bool success,
        bool canceled,
        string? error,
        RunWarning? failureReason = null)
    {
        var operation = _operationTracker.GetOperation(operationId);
        if (operation?.Status.IsTerminal() == true)
        {
            success = operation.Status == OperationStatus.Completed;
            canceled = operation.Status == OperationStatus.Canceled;
            error = operation.Status == OperationStatus.Failed
                ? operation.Message
                : null;
        }

        await _serviceProvider
            .GetRequiredService<OperationStateService>()
            .FinishRepairAsync(operationId, success, canceled, error,
                update: failureReason is null ? null : repair => repair.FailureReason = failureReason);
    }

    /// <summary>
    /// Registers (or returns the closure for) the EvictionRemoval terminal emit. An empty
    /// terminal-state holder is created up front, stored in <see cref="_evictionRemovalTerminalStates"/>,
    /// and captured by the returned closure. CompleteEvictionRemovalAsync fills the holder just
    /// before CompleteOperation. A canceled or successful ending sends its own fixed key: a force stop
    /// bypasses CompleteRemovalAsync, and a restored run's holder still has the key of a step. The terminal
    /// SignalR event fires EXACTLY ONCE from inside CompleteOperation.
    /// </summary>
    private Func<OperationTerminalInfo, Task> BuildTerminalEmit(
        Func<Guid> operationIdAccessor,
        EvictionRemovalTerminalState terminalState)
    {
        return info =>
        {
            var operationId = operationIdAccessor();

            if (info.Canceled)
            {
                return _notifications.NotifyAllAsync(
                    SignalREvents.EvictionRemovalComplete,
                    new EvictionRemovalComplete(
                        Success: false,
                        OperationId: operationId,
                        StageKey: "signalr.evictionRemove.canceled",
                        DownloadsRemoved: terminalState.DownloadsRemoved,
                        LogEntriesRemoved: terminalState.LogEntriesRemoved,
                        Error: info.Error,
                        Canceled: true));
            }

            // A failure with a reason ends on the reason's key with the values its sentence names, set before this
            // emit (it runs inside CompleteOperation), live and on a run a restart restores.
            var failureReason = info.Success ? null : _operationTracker.GetOperation(operationId)?.FailureReason;
            return _notifications.NotifyAllAsync(
                SignalREvents.EvictionRemovalComplete,
                new EvictionRemovalComplete(
                    Success: info.Success,
                    OperationId: operationId,
                    StageKey: info.Success
                        ? "signalr.evictionRemove.complete"
                        : failureReason is null ? terminalState.StageKey : failureReason.StageKey,
                    DownloadsRemoved: terminalState.DownloadsRemoved,
                    LogEntriesRemoved: terminalState.LogEntriesRemoved,
                    Error: info.Success ? null : info.Error,
                    Canceled: false,
                    Context: failureReason is null ? null : new Dictionary<string, object?>(failureReason.Context)));
        };
    }

    /// <summary>
    /// The eviction removal's log step. Its purge targets, every datasource's purge and its row
    /// deletes run under one Rewrite lock, so no import adds a line or a row for a target between
    /// the target queries and the deletes. An import pass of each datasource runs before the lock, and
    /// the purge keeps the lines written after it, so a download that starts again during the removal is
    /// imported once and whole. The row deletes cover every datasource, so a step that stopped after any
    /// purge started is redone whole by the repair; redoing only the started datasources would leave log
    /// lines for rows the step deletes.
    /// </summary>
    /// <param name="redoSources">
    /// Null when the removal runs the step. The repair passes the sources it may still touch: its
    /// record is Repairing, so it starts no work, and its card has ended, so it reports no progress.
    /// </param>
    private async Task<(int DetectionGames, int DetectionServices, int LogEntries, int Downloads,
        int PrefillDepots, int PrefillApps)> RunEvictionLogStepAsync(
        AppDbContext context,
        Guid operationId,
        EvictionRemovalMetadata selection,
        IReadOnlyCollection<OperationRepairSource>? redoSources,
        CancellationToken cancellationToken)
    {
        var repairOwner = _serviceProvider.GetRequiredService<OperationStateService>();
        var reportProgress = redoSources is null;
        DateTime removalStartedAtUtc = redoSources is not null
            && redoSources.Any(OperationStateService.LogStepUnfinished)
            ? repairOwner.GetPendingRepairs().Single(repair => repair.Id == operationId).StartedAt.AsUtc()
            : default;
        List<ResolvedDatasource> configuredWithLogs = _datasourceService.GetDatasources()
            .Where(datasource => !string.IsNullOrWhiteSpace(datasource.LogPath))
            .ToList();
        string[] logPaths = configuredWithLogs
            .Select(datasource => datasource.LogPath)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        bool[] logPathExists = await Task.WhenAll(logPaths.Select(logPath =>
            LogMount.AskAsync(
                () => Directory.Exists(logPath),
                logPath,
                MountKind.Logs,
                cancellationToken)));
        var logFolderExists = new Dictionary<string, bool>(StringComparer.Ordinal);
        for (int index = 0; index < logPaths.Length; index++)
        {
            logFolderExists[logPaths[index]] = logPathExists[index];
        }
        List<ResolvedDatasource> datasources = configuredWithLogs
            .Where(datasource => logFolderExists[datasource.LogPath]
                && (redoSources is null || redoSources.Any(source => string.Equals(
                    source.Datasource,
                    datasource.Name,
                    StringComparison.OrdinalIgnoreCase))))
            .ToList();
        // A datasource whose log folder is missing keeps the lines of the rows this step deletes, and
        // reading its logs again from the start can bring them back, so the removal's card names it
        // once those rows are gone.
        List<string> logFoldersMissing = configuredWithLogs
            .Where(datasource => !logFolderExists[datasource.LogPath])
            .Select(datasource => datasource.Name)
            .ToList();
        if (redoSources is null)
        {
            // Every start comes before the lock: a start waits for another operation's repair,
            // and that repair may need the lock for its own position reset.
            foreach (var datasource in datasources)
            {
                await repairOwner.StartWorkAsync(operationId, datasource.Name, cancellationToken);
            }
            await repairOwner.StartWorkAsync(
                operationId,
                datasource: null,
                cancellationToken: cancellationToken);

            // The purge keeps the lines the import has not read, so what is written so far is read first; a
            // later line belongs to a download that started again, and the next import reads it. It comes after
            // the starts, which can wait for a repair that resets the read positions, and before the lock, which
            // an import pass needs.
            RustLogProcessorService logProcessor = _serviceProvider.GetRequiredService<RustLogProcessorService>();
            try
            {
                foreach (ResolvedDatasource datasource in datasources)
                {
                    // Only a person's import can hold this up for long, so the card names it.
                    _operationTracker.SetBlockedByName(
                        operationId,
                        _operationTracker.GetActiveOperations(OperationType.LogProcessing)
                            .FirstOrDefault(pass => !pass.LiveIngest));
                    // RustLogProcessorService.StartProcessingAsync takes no token, so a cancel ends this wait and
                    // the pass finishes on its own.
                    LogReadOutcome logsRead = await logProcessor.ReadToEndAsync(datasource, cancellationToken).WaitAsync(cancellationToken);
                    await RustLogProcessorService.EnsureLogsReadableAsync(logsRead, datasource, _stateService, cancellationToken);
                }
            }
            finally
            {
                _operationTracker.SetBlockedByName(operationId, null);
            }
        }

        Task ReportAsync(double percentComplete, string status, string stageKey, int logEntriesRemoved = 0) =>
            reportProgress
                ? ReportRemovalProgressAsync(operationId, percentComplete, status, stageKey, logEntriesRemoved: logEntriesRemoved)
                : Task.CompletedTask;

        int detectionGamesDeleted = 0;
        int detectionServicesDeleted = 0;
        int logEntriesDeleted = 0;
        int downloadsDeleted = 0;
        int prefillDepotsDeleted = 0;
        int prefillAppsDeleted = 0;
        List<string> deletedFrom = [];
        bool logLinesPurged = false;
        LogFileLock logLock = await repairOwner.LockLogFilesAsync(
            operationId,
            OperationType.EvictionRemoval,
            LogFileLockKind.Rewrite,
            cancellationToken);
        try
        {
            await using (logLock)
            {
            List<string> purged;
            var retryPolicy = context.Database.CreateExecutionStrategy();
            if (selection.Scope is null)
            {
                // Rewrite nginx access.log files before deleting LogEntries or Downloads. A later
                // full re-parse would otherwise restore evicted games from URLs that remain on disk.
                // A failed rewrite blocks the database deletion so the two stores stay consistent.
                purged = await PurgeLogEntriesAsync(
                    context, operationId, datasources, redoSources, () => logLinesPurged = true, removalStartedAtUtc, cancellationToken);

                // Removal-driven cleanup: the bulk path (Remove mode auto-scan and the controller-
                // driven "Remove All Evicted" button) is an explicit user request to delete evicted
                // entities. Like the per-item path (RemoveEvictedRecordsForEntityAsync), we DELETE
                // the matching CachedGameDetections / CachedServiceDetections rows so the Evicted
                // Items list clears on the frontend's next refetch - no ghost rows with 0 files /
                // 0 B left behind. Order: detection rows → log entries → downloads, all in one
                // transaction.
                await retryPolicy.ExecuteAsync(async () =>
                {
                    detectionGamesDeleted = 0;
                    detectionServicesDeleted = 0;
                    logEntriesDeleted = 0;
                    downloadsDeleted = 0;
                    prefillDepotsDeleted = 0;
                    prefillAppsDeleted = 0;

                    await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                    // The evicted-game and evicted-service recoveries hold this lock from their read of the evicted
                    // Downloads to their save, so this transaction deletes after a row that read saved, or commits
                    // before the read.
                    await GameCacheDetectionDataService.DetectionRowWriteLock.WaitAsync(cancellationToken);
                    try
                    {
                        if (context.Database.IsNpgsql())
                        {
                            await context.Database.ExecuteSqlRawAsync(
                                "LOCK TABLE \"Downloads\" IN SHARE ROW EXCLUSIVE MODE",
                                cancellationToken);
                            await context.Database.ExecuteSqlRawAsync(
                                "LOCK TABLE \"LogEntries\" IN SHARE ROW EXCLUSIVE MODE",
                                cancellationToken);
                        }

                        deletedFrom = await context.Downloads
                            .Where(d => d.IsEvicted)
                            .Select(d => d.Datasource)
                            .Distinct()
                            .ToListAsync(cancellationToken);

                        // Step 1: delete evicted detection rows so the frontend list clears.
                        await ReportAsync(
                            40,
                            "removing_detection_rows",
                            "signalr.evictionRemove.removingDetectionRows");

                        detectionGamesDeleted = await context.CachedGameDetections
                            .Where(g => g.IsEvicted)
                            .ExecuteDeleteAsync(cancellationToken);

                        detectionServicesDeleted = await context.CachedServiceDetections
                            .Where(s => s.IsEvicted)
                            .ExecuteDeleteAsync(cancellationToken);

                        // The prefill "Cached" badges are a record of what prefill put on disk, and these
                        // downloads are being deleted because their cache files are gone. Left behind, the
                        // prefill game picker keeps calling those games cached and the daemon skips them on
                        // the next run. Only a record that an eviction after it proves gone is deleted, so a
                        // game prefilled again after its old files were evicted keeps its badge.
                        prefillDepotsDeleted = await PrefillCacheService.EvictedCachedDepots(context)
                            .ExecuteDeleteAsync(cancellationToken);
                        prefillAppsDeleted = await PrefillCacheService.EvictedCachedApps(context)
                            .ExecuteDeleteAsync(cancellationToken);

                        // Step 2: delete LogEntries for evicted downloads (FK constraint).
                        await ReportAsync(
                            60,
                            "removing_log_entries",
                            "signalr.evictionRemove.removingLogs");

                        // One statement over every evicted download's log entries ran past the
                        // command timeout on a production removal, and the retry strategy re-ran the
                        // same statement three times before giving up. A statement per batch of
                        // downloads stays short whatever the table holds.
                        var evictedDownloadIds = await context.Downloads
                            .Where(d => d.IsEvicted)
                            .Select(d => d.Id)
                            .ToListAsync(cancellationToken);
                        foreach (var batch in evictedDownloadIds.Chunk(200))
                        {
                            logEntriesDeleted += await context.LogEntries
                                .Where(le => le.DownloadId != null && batch.Contains(le.DownloadId.Value))
                                .ExecuteDeleteAsync(cancellationToken);
                        }

                        // Step 3: delete evicted Downloads.
                        await ReportAsync(
                            80,
                            "removing_downloads",
                            "signalr.evictionRemove.removingDownloads",
                            logEntriesRemoved: logEntriesDeleted);

                        downloadsDeleted = await context.Downloads
                            .Where(d => d.IsEvicted)
                            .ExecuteDeleteAsync(cancellationToken);

                        // Marked before the commit is sent: a force stop after this line lets the commit and the
                        // tail finish, and one that came first canceled the token, so the check rolls back.
                        if (redoSources is null)
                        {
                            _operationTracker.MarkWorkCommitted(operationId);
                        }
                        cancellationToken.ThrowIfCancellationRequested();

                        // No token: a cancel while the commit's answer is out cannot tell whether the rows are gone.
                        await transaction.CommitAsync(CancellationToken.None);
                    }
                    catch
                    {
                        await DatabaseService.TryRollbackAsync(transaction);
                        throw;
                    }
                    finally
                    {
                        GameCacheDetectionDataService.DetectionRowWriteLock.Release();
                    }
                });
            }
            else
            {
                var scope = Enum.Parse<EvictionScope>(selection.Scope, ignoreCase: true);
                var key = selection.Key
                    ?? throw new InvalidDataException($"Eviction removal {operationId} has no key for its {selection.Scope} selection.");
                // The key the start stored, so a restart selects the same game.
                var namedGameKey = scope == EvictionScope.Named
                    ? selection.GameKey
                        ?? throw new InvalidDataException($"Eviction removal {operationId} has no game key for its {selection.Scope} selection.")
                    : null;

                // Rewrite nginx access.log files before deleting this entity's LogEntries or Downloads.
                // A failed rewrite blocks the database deletion so the two stores stay consistent.
                purged = await PurgeLogEntriesForEntityAsync(
                    context, scope, key, operationId, datasources, redoSources, namedGameKey, () => logLinesPurged = true, removalStartedAtUtc, cancellationToken);

                await ReportAsync(
                    25,
                    "removing_log_entries",
                    "signalr.evictionRemove.removingLogs");

                // EF Core's NpgsqlRetryingExecutionStrategy forbids user-initiated transactions unless
                // they are wrapped in a strategy-controlled retry block. Without this wrapper any call
                // to BeginTransactionAsync throws InvalidOperationException. Match the pattern used in
                // DownloadCleanupService / DatabaseService / PicsDataService.
                await retryPolicy.ExecuteAsync(async () =>
                {
                    await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                    try
                    {
                        if (context.Database.IsNpgsql())
                        {
                            await context.Database.ExecuteSqlRawAsync(
                                "LOCK TABLE \"Downloads\" IN SHARE ROW EXCLUSIVE MODE",
                                cancellationToken);
                            await context.Database.ExecuteSqlRawAsync(
                                "LOCK TABLE \"LogEntries\" IN SHARE ROW EXCLUSIVE MODE",
                                cancellationToken);
                        }

                        prefillAppsDeleted = 0;
                        prefillDepotsDeleted = 0;
                        logEntriesDeleted = 0;
                        downloadsDeleted = 0;
                        IQueryable<Download> downloads = EvictedDownloadsOf(context, scope, key, namedGameKey);
                        deletedFrom = await downloads.Select(d => d.Datasource).Distinct().ToListAsync(cancellationToken);
                        var scopeApps = PrefillCacheService.MatchingCachedApps(context, downloads)
                            .Select(match => match.Id);
                        prefillAppsDeleted = await PrefillCacheService.EvictedCachedApps(context)
                            .Where(app => scopeApps.Contains(app.Id))
                            .ExecuteDeleteAsync(cancellationToken);
                        // Drop the prefill "Cached" badge rows for this entity. Only the Steam scope can match a depot
                        // row: it carries a Steam app id and nothing else. Left behind, the prefill game picker keeps
                        // calling the game cached and the daemon skips it on the next run, though the files that row
                        // recorded are gone. This runs before Step 2, which deletes the evicted downloads that prove
                        // them gone, and it finds its rows itself, so a row that a prefill saved again stays.
                        prefillDepotsDeleted = scope == EvictionScope.Steam
                            ? await PrefillCacheService.EvictedCachedDepots(context)
                                .Where(depot => depot.AppId == long.Parse(key))
                                .ExecuteDeleteAsync(cancellationToken)
                            : 0;
                        // Step 1: Delete LogEntries for this entity's evicted Downloads (FK constraint).
                        logEntriesDeleted = scope switch
                        {
                            EvictionScope.Steam => await context.LogEntries
                                .Where(le => le.DownloadId != null
                                          && le.Download != null
                                          && le.Download.IsEvicted
                                          && le.Download.SteamAppId == long.Parse(key)
                                          && le.Download.EpicAppId == null)
                                .ExecuteDeleteAsync(cancellationToken),

                            EvictionScope.Epic => await context.LogEntries
                                .Where(le => le.DownloadId != null
                                          && le.Download != null
                                          && le.Download.IsEvicted
                                          && le.Download.EpicAppId == key)
                                .ExecuteDeleteAsync(cancellationToken),

                            EvictionScope.Named or EvictionScope.Service => await context.LogEntries
                                .Where(le => le.DownloadId != null
                                          && downloads.Select(d => d.Id).Contains(le.DownloadId.Value))
                                .ExecuteDeleteAsync(cancellationToken),

                            _ => throw new ArgumentOutOfRangeException(nameof(selection))
                        };

                        // Step 2: Delete this entity's evicted Downloads.
                        await ReportAsync(
                            50,
                            "removing_downloads",
                            "signalr.evictionRemove.removingDownloads",
                            logEntriesRemoved: logEntriesDeleted);

                        downloadsDeleted = await EvictedDownloadsOf(context, scope, key, namedGameKey)
                            .ExecuteDeleteAsync(cancellationToken);

                        // Marked before the commit is sent, as in the bulk branch above.
                        if (redoSources is null)
                        {
                            _operationTracker.MarkWorkCommitted(operationId);
                        }
                        cancellationToken.ThrowIfCancellationRequested();

                        // No token: a cancel while the commit's answer is out cannot tell whether the rows are gone.
                        await transaction.CommitAsync(CancellationToken.None);
                    }
                    catch
                    {
                        await DatabaseService.TryRollbackAsync(transaction);
                        throw;
                    }
                });
            }

            // Marked only after the rows are gone, so a stop before this point redoes the step.
            foreach (var datasource in purged)
            {
                await repairOwner.MarkLogPositionsKeptAsync(operationId, datasource);
            }

            var missingWithRows = logFoldersMissing
                .Where(name => deletedFrom.Contains(name, StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (missingWithRows.Count > 0)
            {
                await repairOwner.SetRunWarningAsync(operationId, new RunWarning(
                    "common.notifications.warnings.logFoldersMissing",
                    new Dictionary<string, object?> { ["datasources"] = string.Join(", ", missingWithRows) }));
            }
            }
        }
        finally
        {
            // Broadcast after the Rewrite lock releases so count pages that saw Unknown while the lock
            // was held refresh immediately on both success and failure. When logs were rewritten, also
            // invalidate the cached per-service counts before broadcasting.
            try
            {
                if (logLinesPurged)
                {
                    CacheManagementService cacheManagementService = _serviceProvider.GetRequiredService<CacheManagementService>();
                    await cacheManagementService.InvalidateServiceCountsAsync();
                }
                else
                {
                    await _notifications.NotifyAllAsync(SignalREvents.ServiceCountsChanged);
                }
            }
            catch (Exception countsException)
            {
                _logger.LogError(
                    countsException,
                    "[EvictionScan] Failed to broadcast service counts change after eviction log step for operation {OperationId}",
                    operationId);
            }
        }

        return (detectionGamesDeleted, detectionServicesDeleted, logEntriesDeleted, downloadsDeleted,
            prefillDepotsDeleted, prefillAppsDeleted);
    }

    private static bool RedoesPurge(
        IReadOnlyCollection<OperationRepairSource>? redoSources,
        string datasourceName) =>
        redoSources?.Any(source =>
            OperationStateService.LogStepUnfinished(source)
            && string.Equals(source.Datasource, datasourceName, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>
    /// The latest line time a redone purge may remove from one datasource. The redo has no read position, so a later line
    /// can belong to a new download. The first run read every log to its end before it purged, so up to the removal's
    /// start the end of any removed download counts, also one of another datasource.
    /// </summary>
    private static async Task<DateTime> RedoPurgeLimitAsync(
        IQueryable<Download> evicted,
        string datasourceName,
        DateTime removalStartedAtUtc,
        CancellationToken cancellationToken)
    {
        DateTime? latestEndUtc = await evicted.MaxAsync(d => (DateTime?)d.EndTimeUtc, cancellationToken);
        DateTime? ownEndUtc = await evicted
            .Where(d => d.Datasource.ToLower() == datasourceName)
            .MaxAsync(d => (DateTime?)d.EndTimeUtc, cancellationToken);
        DateTime limitUtc = latestEndUtc is { } latest && latest.AsUtc() < removalStartedAtUtc
            ? latest.AsUtc()
            : removalStartedAtUtc;
        return ownEndUtc is { } own && own.AsUtc() > limitUtc ? own.AsUtc() : limitUtc;
    }

    /// <summary>
    /// Purges each datasource's logs in turn with that datasource's own targets (keyed by datasource
    /// name) and returns the datasources it purged. A datasource with nothing to match is skipped.
    /// </summary>
    private async Task<List<string>> RunEvictedLogPurgeAsync(
        Guid operationId,
        IReadOnlyDictionary<string, LogPurgeTargets> targets,
        IReadOnlyList<ResolvedDatasource> datasources,
        IReadOnlyCollection<OperationRepairSource>? redoSources,
        EvictedLogPurgeRunOptions options,
        Action onLogLinesRemoved,
        CancellationToken cancellationToken)
    {
        bool reportProgress = redoSources is null;
        var purged = new List<string>();
        var logLinesKept = new List<string>();
        if (reportProgress)
        {
            await ReportRemovalProgressAsync(
                operationId,
                options.ProgressStartPercent,
                "purging_log_entries",
                "signalr.evictionRemove.purgingLogs",
                context: new Dictionary<string, object?>
                {
                    ["count"] = targets.Values.Max(entry => entry.Urls.Count + entry.DepotIds.Count)
                });
        }

        var rustBinaryPath = _pathResolver.GetRustLogPurgePath();
        if (!File.Exists(rustBinaryPath))
        {
            _logger.LogWarning(
                "[EvictedLogPurge] cache_purge_log_entries binary not found at {Path} - skipping log rewrite. DB deletes will still proceed.",
                rustBinaryPath);
            // The rows go and the log lines stay, so the card is amber and names the datasources.
            await _serviceProvider.GetRequiredService<OperationStateService>().SetRunWarningAsync(
                operationId,
                new RunWarning(
                    "common.notifications.warnings.logPurgeProgramMissing",
                    new Dictionary<string, object?> { ["datasources"] = string.Join(", ", datasources.Select(datasource => datasource.Name)) }));
            return purged;
        }

        long totalLinesRemoved = 0;
        var totalDatasources = Math.Max(1, datasources.Count);
        var dsIndex = 0;
        var repairOwner = _serviceProvider.GetRequiredService<OperationStateService>();
        var runner = new LogPurgeRunner(
            _pathResolver,
            _rustProcessHelper,
            _nginxLogRotationService,
            _stateService,
            repairOwner,
            _logger);

        foreach (var datasource in datasources)
        {
            var dsSliceStart = options.ProgressStartPercent +
                (options.ProgressSpanPercent * dsIndex / totalDatasources);
            var dsSliceSize = options.ProgressSpanPercent / totalDatasources;
            dsIndex++;

            // The purge binary publishes no identity result when it has nothing to match, so it is not
            // started, and no rewrite is recorded for that datasource.
            var datasourceTargets = targets[datasource.Name];
            if (datasourceTargets.Urls.Count == 0 && datasourceTargets.DepotIds.Count == 0)
            {
                continue;
            }

            // A cancel seen here or in the purge's checks stores no started flag, so the repair neither
            // resets the positions nor redoes the step.
            cancellationToken.ThrowIfCancellationRequested();
            // The lines the import has not read stay for it, except in a datasource whose stopped purge the
            // repair redoes: its read position went back to the start, so every line there counts as unread.
            bool redoesPurge = RedoesPurge(redoSources, datasource.Name);
            var report = await runner.RunAsync(
                operationId,
                datasource,
                datasourceTargets,
                keepUnreadLines: !redoesPurge,
                reportProgress
                    ? progress => ReportRemovalProgressAsync(
                        operationId,
                        dsSliceStart + (progress.PercentComplete / 100.0) * dsSliceSize,
                        "purging_log_entries",
                        "signalr.evictionRemove.purgingLogs",
                        context: new Dictionary<string, object?>
                        {
                            ["count"] = datasourceTargets.Urls.Count + datasourceTargets.DepotIds.Count,
                            ["datasource"] = datasource.Name
                        })
                    : null,
                cancellationToken);
            totalLinesRemoved += report.LinesRemoved;
            if (report.LinesRemoved > 0)
            {
                onLogLinesRemoved();
            }
            purged.Add(datasource.Name);
            if (report.LinesKeptIn(datasource.Name) is { } named)
            {
                logLinesKept.Add(named);
            }
            _logger.LogInformation(
                "[EvictedRemoval] {SuccessDescription} removed {Lines} lines from access.log* in datasource '{Datasource}' ({Perms} permission errors)",
                options.SuccessDescription,
                report.LinesRemoved,
                datasource.Name,
                report.PermissionErrors);
        }

        // Lines a permission error kept stay in the log, and reading it again from the start can bring
        // their rows back; the removal's card names the datasources with their refused logs, a repair's
        // redo included (it runs under the same operation).
        if (logLinesKept.Count > 0)
        {
            await repairOwner.SetRunWarningAsync(operationId, new RunWarning(
                "common.notifications.warnings.logLinesKept",
                new Dictionary<string, object?> { ["datasources"] = string.Join(", ", logLinesKept) }));
        }

        _logger.LogInformation(
            "[EvictedRemoval] {SummaryDescription}: {Total} lines removed across {Ok} datasources",
            options.SummaryDescription,
            totalLinesRemoved,
            purged.Count);

        return purged;
    }

    /// <summary>
    /// Deletes all evicted Download records, their associated LogEntries, and their matching
    /// CachedGameDetections / CachedServiceDetections rows from the database. Called either
    /// from the scan flow (no operationId, mode == Remove) or from the controller's
    /// "Remove All Evicted" button (pre-registered operationId).
    /// <paramref name="notice"/> is the scan's mode and trigger for the scan-driven cleanup, which
    /// registers its own operation with it; the pre-registered path already has its operation.
    /// </summary>
    public async Task RemoveEvictedRecordsAsync(AppDbContext context, CancellationToken cancellationToken, Guid? operationId = null, RunNotice? notice = null)
    {
        // Revalidate immediately before mutation (never trust an earlier check): evicted-record
        // removal purges logs and deletes rows based on recipe-derived eviction evidence.
        var capabilityDenial = _capabilityService.CheckAllCanMapLogicalObjects();
        if (capabilityDenial != null)
        {
            throw new ValidationException(capabilityDenial) { StageKey = "errors.corruption.keySchemeUnavailable" };
        }

        CancellationTokenSource? cts = null;

        // Deliberately not using TrackedRemovalOperationRunner: this service can start from the background scan path without a controller HTTP lifecycle.
        if (operationId == null)
        {
            // A detection can un-evict a download after this removal reads its targets, which
            // would keep the row and purge its log lines.
            if (_operationTracker.GetActiveOperations(OperationType.GameDetection).Any())
            {
                _logger.LogInformation("[EvictionScan] A game detection is running, so the evicted records are removed by the next scan");
                return;
            }

            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // Run the removal work on the LINKED token: the universal cancel path
            // (/api/operations/{id}/cancel) drives the CTS registered with the tracker, so the
            // log purge and EF deletes below must observe cts.Token - not the caller's
            // cancellationToken - for a user cancel to actually stop the work. This mirrors the
            // pre-registered path, where the caller passes its tracker CTS token as
            // cancellationToken. Host/scan shutdown still propagates through the link.
            cancellationToken = cts.Token;
            var terminalState = new EvictionRemovalTerminalState();
            Guid selfRegisteredId = default;
            selfRegisteredId = _operationTracker.RegisterOperation(
                OperationType.EvictionRemoval,
                "Eviction Removal",
                cts,
                // Bulk removal - no specific scope/key.
                new EvictionRemovalMetadata(),
                // Terminal cleanup is the sole remover of the terminal-state entry so a universal
                // force-kill cannot leak it.
                onTerminalCleanup: () => _evictionRemovalTerminalStates.TryRemove(selfRegisteredId, out _),
                // Terminal EvictionRemovalComplete fires EXACTLY ONCE from inside CompleteOperation.
                onTerminalEmit: BuildTerminalEmit(() => selfRegisteredId, terminalState),
                notice: notice,
                ownerCompletes: true);
            _evictionRemovalTerminalStates[selfRegisteredId] = terminalState;
            operationId = selfRegisteredId;

            await _notifications.NotifyAllAsync(SignalREvents.EvictionRemovalStarted,
                new EvictionRemovalStarted(
                    "signalr.evictionRemove.starting.bulk",
                    operationId.Value));
        }

        // At this point operationId is guaranteed non-null; capture as non-nullable for the rest of the method.
        var opId = operationId.Value;
        var trackedOperation = _operationTracker.GetOperation(opId)
            ?? throw new InvalidOperationException($"Eviction removal {opId} is not tracked.");
        var selection = trackedOperation.Metadata as EvictionRemovalMetadata
            ?? throw new InvalidDataException($"Eviction removal {opId} has no typed selection.");
        var repairOwner = _serviceProvider.GetRequiredService<OperationStateService>();
        var repairPrepared = false;
        // Released in the finally below, the end of this removal's code.
        var hold = HoldEvictionRemoval(opId, selection);
        try
        {
            await repairOwner.PrepareRepairAsync(
                new OperationRepair
                {
                    Id = opId,
                    Type = OperationType.EvictionRemoval,
                    Name = trackedOperation.Name,
                    StartedAt = trackedOperation.StartedAt,
                    Notice = trackedOperation.Notice,
                    Sources = _datasourceService.GetDatasources()
                        .Select(source => new OperationRepairSource
                        {
                            Datasource = source.Name,
                            LogRoot = source.LogPath,
                            CacheRoot = source.CachePath,
                            KeyScheme = _capabilityService.GetKeySchemeWireValue(source),
                            ResetLogPositions = true,
                            RefreshDownloads = true,
                            RefreshDetection = true,
                            InvalidateCorruption = true
                        })
                        .ToList(),
                    EvictionRemoval = new EvictionRemovalRepair
                    {
                        Selection = selection,
                        StageKey = "signalr.evictionRemove.starting.bulk"
                    }
                },
                cancellationToken);
            repairPrepared = true;

            var (detectionGamesDeleted, detectionServicesDeleted, logEntriesDeleted, downloadsDeleted,
                prefillDepotsDeleted, prefillAppsDeleted) = await RunEvictionLogStepAsync(
                context,
                opId,
                selection,
                redoSources: null,
                cancellationToken);

            await repairOwner.SaveRepairAsync(
                opId,
                repair =>
                {
                    repair.EvictionRemoval = new EvictionRemovalRepair
                    {
                        Selection = selection,
                        StageKey = "signalr.evictionRemove.finalizingRemoval",
                        DownloadsRemoved = downloadsDeleted,
                        LogEntriesRemoved = logEntriesDeleted
                    };
                },
                CancellationToken.None);

            if (downloadsDeleted > 0 || logEntriesDeleted > 0 || detectionGamesDeleted > 0 || detectionServicesDeleted > 0)
            {
                _logger.LogInformation(
                    "[EvictionScan] Remove mode: deleted {Games} game detection rows + {Services} service detection rows, {Downloads} downloads, {LogEntries} log entries, {PrefillDepots} prefill cached-depot rows",
                    detectionGamesDeleted, detectionServicesDeleted, downloadsDeleted, logEntriesDeleted, prefillDepotsDeleted);
            }

            // The prefill game picker holds its "Cached" badges in memory, so an open browser would
            // keep showing the pre-removal ones until it is reloaded.
            if (prefillDepotsDeleted + prefillAppsDeleted > 0)
            {
                await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
            }

            // The disk-summary refresh can take a while on large caches; surface it as its own
            // progress stage so the notification doesn't sit frozen after the last delete step.
            await ReportRemovalProgressAsync(
                opId,
                90,
                "refreshing_detection",
                "signalr.evictionRemove.refreshingDetection",
                downloadsRemoved: downloadsDeleted,
                logEntriesRemoved: logEntriesDeleted);

            // The delete is committed, so the steps below take no token: a cancel now would report a
            // removal whose rows are already gone as canceled and skip the scan demotion.
            // Refresh persisted disk-summary totals so dashboard reads reflect post-removal state.
            await _gameCacheDetectionService.RefreshDiskSummaryAndInvalidateAsync(CancellationToken.None);
            _logger.LogDebug("[EvictedRemoval] Detection cache refreshed after bulk removal");

            // The current corruption scans are snapshots of cache files and access-log evidence
            // this operation just changed, so they may no longer authorize removals. Demote them
            // to view-only history (retained snapshots stay for reference) only after every
            // removal and derived-summary step has succeeded, immediately before publishing the
            // successful terminal state. The single atomic update means a failure before it
            // retains the previously authoritative scan.
            await DatabaseService.DemoteCachedCorruptionEvidenceAsync(context, CancellationToken.None);

            await FinishEvictionRemovalRepairAsync(
                opId,
                success: true,
                canceled: false,
                error: null);

            await CompleteRemovalAsync(
                opId,
                success: true,
                stageKey: "signalr.evictionRemove.complete",
                downloadsRemoved: downloadsDeleted,
                logEntriesRemoved: logEntriesDeleted);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A cancel is an expected outcome, not an error.
            _logger.LogInformation("[EvictionScan] Bulk eviction removal canceled (operation {OpId})", opId);
            if (repairPrepared)
            {
                await FinishEvictionRemovalRepairAsync(
                    opId,
                    success: false,
                    canceled: true,
                    error: null);
            }
            await CompleteRemovalAsync(
                opId,
                success: false,
                stageKey: "signalr.evictionRemove.canceled",
                error: null,
                canceled: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[EvictionScan] Error removing evicted records from database");
            // Keyed refusals keep their own stage key and context; other failures end on the fatal key
            // with the exception text as detail so a restart restores the card the live run showed.
            RunWarning? refusal = RefusalReason(ex);
            RunWarning failure = refusal ?? new RunWarning(
                "signalr.evictionRemove.error.fatal",
                new Dictionary<string, object?> { ["errorDetail"] = ex.Message });
            if (repairPrepared)
            {
                await FinishEvictionRemovalRepairAsync(
                    opId,
                    success: false,
                    canceled: false,
                    error: failure.StageKey,
                    failureReason: failure);
            }
            await CompleteRemovalAsync(
                opId,
                success: false,
                stageKey: failure.StageKey,
                error: refusal is not null ? null : ex.Message,
                failureReason: failure);
        }
        finally
        {
            cts?.Dispose();
            hold.Dispose();
        }
    }


    /// <summary>
    /// Removes the chosen orphaned download rows. Deleting Downloads rows must not run beside a log
    /// import or another job's log step, so it waits for the log lock; it has no operation of its own.
    /// </summary>
    public async Task<int> RemoveOrphanedDownloadsAsync(
        AppDbContext context,
        IReadOnlyCollection<long> downloadIds,
        CancellationToken cancellationToken)
    {
        OperationStateService operationState = _serviceProvider.GetRequiredService<OperationStateService>();
        operationState.EnsureNoUnmappedRemovalRunning();
        LogFileLock logLock = await operationState.LockLogFilesAsync(
            operationId: null,
            OperationType.DatabaseReset,
            LogFileLockKind.Rows,
            cancellationToken,
            personLogAction: true);
        try
        {
            await using (logLock)
            {
                return await OrphanedDownloadRecords.RemoveAsync(context, downloadIds, cancellationToken);
            }
        }
        finally
        {
            // Broadcast after the Rows lock releases so count pages that saw Unknown while the lock
            // was held refresh immediately on both success and failure.
            try
            {
                await _notifications.NotifyAllAsync(SignalREvents.ServiceCountsChanged);
            }
            catch (Exception countsException)
            {
                _logger.LogError(
                    countsException,
                    "[EvictionScan] Failed to broadcast service counts change after removing orphaned downloads");
            }
        }
    }

    /// <summary>
    /// Takes the evicted mark off every detected game and service that has a download that is not evicted,
    /// so they leave the evicted items as soon as a person resets the evictions.
    /// </summary>
    public async Task UnevictDetectionsAsync(AppDbContext context, CancellationToken cancellationToken)
    {
        await GameCacheDetectionDataService.DetectionRowWriteLock.WaitAsync(cancellationToken);
        try
        {
            await UnevictCachedGameDetectionsAsync(
                context,
                _logger,
                _cacheDetections,
                _evictedDetectionPreservationService,
                cancellationToken);
            await UnevictCachedServiceDetectionsAsync(context, _logger, _cacheDetections, cancellationToken);
        }
        finally
        {
            GameCacheDetectionDataService.DetectionRowWriteLock.Release();
        }
        await _gameCacheDetectionService.RefreshDiskSummaryAndInvalidateAsync(cancellationToken);
    }

    /// <summary>
    /// Partial-eviction safety (shared by the bulk <see cref="PurgeLogEntriesAsync"/> and the
    /// per-entity <see cref="PurgeLogEntriesForEntityAsync"/> paths). The Rust log purger matches
    /// access.log lines on URL OR depot_id; a depot present in BOTH an evicted and a still-cached
    /// Download would otherwise strip the still-cached copy's lines. Narrows <paramref name="evictedDepotIds"/>
    /// down to those that appear ONLY in evicted Downloads (i.e. not in <paramref name="cachedDepotIds"/>)
    /// and reports how many were skipped. Pure: each caller supplies its own scoped
    /// evicted/cached lists and owns the logging of the returned skip count.
    /// </summary>
    internal static (List<long> Safe, int Skipped) NarrowDepotsToExclusivelyEvicted(
        List<long> evictedDepotIds,
        List<long> cachedDepotIds)
    {
        if (evictedDepotIds.Count == 0)
        {
            return (evictedDepotIds, 0);
        }

        var cachedSet = new HashSet<long>(cachedDepotIds);
        var safe = evictedDepotIds.Where(d => !cachedSet.Contains(d)).ToList();
        return (safe, evictedDepotIds.Count - safe.Count);
    }

    /// <summary>
    /// Rewrites nginx access.log files to drop the entries belonging to evicted games, using the
    /// `cache_purge_log_entries` Rust binary. Runs once per configured datasource. A line the import has
    /// not read stays for it, because it can belong to a download that started again.
    ///
    /// Called by <see cref="RunEvictionLogStepAsync"/> BEFORE the DB LogEntries/Downloads deletes
    /// so a future `ResetLogPosition` + full log re-parse does not bring the evicted games back. A
    /// line whose URL or depot a download kept in the same datasource also holds stays, so a re-parse
    /// can still rebuild an evicted row from such a line.
    ///
    /// A failed Rust rewrite blocks the database deletion because a later full re-parse could
    /// recreate the removed rows.
    /// </summary>
    private async Task<List<string>> PurgeLogEntriesAsync(
        AppDbContext context,
        Guid operationId,
        IReadOnlyList<ResolvedDatasource> datasources,
        IReadOnlyCollection<OperationRepairSource>? redoSources,
        Action onLogLinesRemoved,
        DateTime removalStartedAtUtc,
        CancellationToken cancellationToken)
    {
        try
        {
            // Collect the ids of all currently-evicted Download rows. We need ids to join LogEntries;
            // URLs come from LogEntries, depot_ids come from Downloads.DepotId.
            var evictedDownloadIds = await context.Downloads
                .Where(d => d.IsEvicted)
                .Select(d => d.Id)
                .ToListAsync(cancellationToken);

            if (evictedDownloadIds.Count == 0)
            {
                _logger.LogDebug("[EvictedLogPurge] No evicted downloads - skipping log rewrite");
                return [];
            }

            // Collect candidate depot IDs from the evicted Downloads only.
            var evictedDepotIds = await context.Downloads
                .Where(d => d.IsEvicted && d.DepotId != null)
                .Select(d => d.DepotId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken);

            // Each purge rewrites one datasource's logs, so each datasource gets its own targets, read
            // against the downloads of that datasource only.
            var targetsByDatasource = new Dictionary<string, LogPurgeTargets>(StringComparer.OrdinalIgnoreCase);
            foreach (var datasource in datasources)
            {
                var datasourceName = datasource.Name.ToLowerInvariant();
                DateTime? maxTimestampUtc = null;
                if (RedoesPurge(redoSources, datasource.Name))
                {
                    maxTimestampUtc = await RedoPurgeLimitAsync(
                        context.Downloads.Where(d => d.IsEvicted),
                        datasourceName,
                        removalStartedAtUtc,
                        cancellationToken);
                }

                // IMPORTANT (partial-eviction safety): the Rust log purger matches lines on URL OR
                // depot_id. If a depot appears in BOTH an evicted and a still-cached Download of this
                // datasource (e.g. a game/service was downloaded twice and only the older copy was
                // evicted), sending that depot_id would also strip the still-cached copy's access.log
                // lines - data loss. Filter depot_ids down to those no still-cached Download of this
                // datasource carries. Shared narrowing lives in NarrowDepotsToExclusivelyEvicted; we
                // only fetch cached depot ids when there is something to narrow.
                var cachedDepotIds = evictedDepotIds.Count == 0
                    ? new List<long>()
                    : await context.Downloads
                        .Where(d => !d.IsEvicted && d.DepotId != null && d.Datasource.ToLower() == datasourceName)
                        .Select(d => d.DepotId!.Value)
                        .Distinct()
                        .ToListAsync(cancellationToken);

                var (depotIds, skippedCount) = NarrowDepotsToExclusivelyEvicted(evictedDepotIds, cachedDepotIds);
                if (skippedCount > 0)
                {
                    _logger.LogInformation(
                        "[EvictedLogPurge] Excluded {Skipped} depot ID(s) from bulk log purge of datasource '{Datasource}' because they also appear in still-cached downloads (partial-eviction safety)",
                        skippedCount,
                        datasource.Name);
                }

                // URLs cover the lines the depot list cannot: downloads with no depot (every non-Steam
                // service) and the partially evicted depots narrowed out above. A Steam line's depot is
                // parsed from its own URL, so the lines of a download whose depot is in the list already
                // match on the depot, and sending their URLs as well only multiplies the payload: one
                // bulk removal shipped 3.7 M URLs beside 337 depots and the purge was killed for memory.
                // A URL a still-cached download of the service in this datasource also requested keeps
                // its lines.
                var urls = await context.LogEntries
                    .Where(le => le.DownloadId != null && evictedDownloadIds.Contains(le.DownloadId.Value))
                    .Where(le => le.Download!.DepotId == null || !depotIds.Contains(le.Download.DepotId.Value))
                    .WhereUrlNoOtherDownloadHolds(context.LogEntries, evictedDownloadIds, datasourceName, matchService: false)
                    .Select(le => le.Url)
                    .Where(u => u != null && u != string.Empty)
                    .Distinct()
                    .ToListAsync(cancellationToken);
                targetsByDatasource[datasource.Name] = new LogPurgeTargets(urls, depotIds, Service: null, maxTimestampUtc);
            }

            if (targetsByDatasource.Values.All(targets => targets.Urls.Count == 0 && targets.DepotIds.Count == 0))
            {
                _logger.LogInformation(
                    "[EvictedLogPurge] {Count} evicted downloads have no URL/depot history - nothing to purge from logs",
                    evictedDownloadIds.Count);
                return [];
            }
            return await RunEvictedLogPurgeAsync(
                operationId,
                targetsByDatasource,
                datasources,
                redoSources,
                new EvictedLogPurgeRunOptions(
                    0,
                    30,
                    "Log purge",
                    "Log purge summary"),
                onLogLinesRemoved,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ApiException ex) when (ex.StageKey is not null)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Bulk evicted-log purge failed", ex);
        }
    }

    /// <summary>
    /// Fix 3 reverse-reconcile helper: finds <see cref="CachedGameDetection"/> rows marked
    /// <c>IsEvicted = true</c> whose underlying <see cref="Download"/> rows have since been
    /// flipped back to <c>IsEvicted = false</c> (by `cache_eviction_scan.rs` when cache files
    /// reappear on disk) and clears the flag.
    ///
    /// Called from three trigger points:
    ///   1. <see cref="ReconcileCacheFilesAsync"/> after a successful eviction scan that reported UnEvicted &gt; 0.
    ///   2. <see cref="GameCacheDetectionService.GetCachedDetectionAsync"/> before the three-layer filter.
    ///   3. <see cref="GameCacheDetectionService.SaveGamesToDatabaseAsync"/> upsert path (inline on the tracked entity).
    ///
    /// Static so <see cref="GameCacheDetectionService"/> can call it without a DI dependency on this service.
    /// </summary>
    public static async Task<int> UnevictCachedGameDetectionsAsync(
        AppDbContext context,
        ILogger logger,
        GameCacheDetectionDataService detectionDataService,
        EvictedDetectionPreservationService evictedDetectionPreservationService,
        CancellationToken cancellationToken)
    {
        CachedGameUnevictTargets gamesToUnevict = await detectionDataService.GetGamesToUnevictAsync(context, cancellationToken);
        if (gamesToUnevict.SteamGameAppIds.Count == 0
            && gamesToUnevict.EpicAppIds.Count == 0
            && gamesToUnevict.NamedGameKeys.Count == 0)
        {
            return 0;
        }

        var unpreserveResult = await evictedDetectionPreservationService.UnpreserveAsync(
            context,
            gamesToUnevict.SteamGameAppIds,
            gamesToUnevict.EpicAppIds,
            gamesToUnevict.NamedGameKeys,
            cancellationToken);

        if (unpreserveResult.SteamGamesUpdated > 0)
        {
            logger.LogInformation(
                "[GameDetection] Self-healed {Count} Steam games - Downloads no longer all evicted",
                unpreserveResult.SteamGamesUpdated);
        }

        if (unpreserveResult.EpicGamesUpdated > 0)
        {
            logger.LogInformation(
                "[GameDetection] Self-healed {Count} Epic games - Downloads no longer all evicted",
                unpreserveResult.EpicGamesUpdated);
        }

        if (unpreserveResult.NamedGamesUpdated > 0)
        {
            logger.LogInformation(
                "[GameDetection] Self-healed {Count} named (Blizzard/Riot) games - Downloads no longer all evicted",
                unpreserveResult.NamedGamesUpdated);
        }

        return unpreserveResult.TotalUpdated;
    }

    public static async Task<int> EvictCachedGameDetectionsAsync(
        AppDbContext context,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        int totalEvicted = 0;

        // Steam: rows matched by SteamAppId (EpicAppId is null). Exclude named (Blizzard/Riot) rows
        // (SteamAppId==0 && Service set) - those are handled by the named arm below.
        var unevictedSteamGameIds = await context.CachedGameDetections
            .Where(g => !g.IsEvicted && g.EpicAppId == null
                && !(g.SteamAppId == 0 && g.Service != null && g.GameName != ""))
            .Select(g => g.SteamAppId)
            .ToListAsync(cancellationToken);

        if (unevictedSteamGameIds.Count > 0)
        {
            // All three arms treat zero-byte Downloads as neutral: they never proved cache
            // content existed and are never flagged evicted, so they must not veto the
            // all-evicted test. At least one genuinely evicted row is still required so an
            // entity with ONLY zero-byte rows can never flip evicted.
            //
            // App 0 Downloads are skipped: 0 is the named-game sentinel on CachedGameDetection, and
            // the update below matches every row holding an id from this list with EpicAppId null.
            // Letting 0 through would flag every named (Blizzard/Riot/Xbox) row evicted whenever the
            // unrelated App 0 Downloads happened to be all evicted.
            var steamGamesToEvict = await context.Downloads
                .Where(d => d.SteamAppId != null
                         && d.SteamAppId > 0
                         && unevictedSteamGameIds.Contains(d.SteamAppId.Value))
                .GroupBy(d => d.SteamAppId!.Value)
                .Where(g => g.Any(d => d.IsEvicted)
                         && g.All(d => d.IsEvicted || (d.CacheHitBytes == 0 && d.CacheMissBytes == 0)))
                .Select(g => g.Key)
                .ToListAsync(cancellationToken);

            if (steamGamesToEvict.Count > 0)
            {
                var steamUpdated = await context.CachedGameDetections
                    .Where(g => g.EpicAppId == null && steamGamesToEvict.Contains(g.SteamAppId))
                    .ExecuteUpdateAsync(s => s.SetProperty(g => g.IsEvicted, true), cancellationToken);

                totalEvicted += steamUpdated;
                logger.LogInformation(
                    "[GameDetection] Marked {Count} Steam games as evicted - all Downloads now evicted",
                    steamUpdated);
            }
        }

        // Epic: rows matched by EpicAppId
        var unevictedEpicAppIds = await context.CachedGameDetections
            .Where(g => !g.IsEvicted && g.EpicAppId != null)
            .Select(g => g.EpicAppId!)
            .ToListAsync(cancellationToken);

        if (unevictedEpicAppIds.Count > 0)
        {
            var epicGamesToEvict = await context.Downloads
                .Where(d => d.EpicAppId != null
                         && unevictedEpicAppIds.Contains(d.EpicAppId))
                .GroupBy(d => d.EpicAppId!)
                .Where(g => g.Any(d => d.IsEvicted)
                         && g.All(d => d.IsEvicted || (d.CacheHitBytes == 0 && d.CacheMissBytes == 0)))
                .Select(g => g.Key)
                .ToListAsync(cancellationToken);

            if (epicGamesToEvict.Count > 0)
            {
                var epicUpdated = await context.CachedGameDetections
                    .Where(g => g.EpicAppId != null && epicGamesToEvict.Contains(g.EpicAppId!))
                    .ExecuteUpdateAsync(s => s.SetProperty(g => g.IsEvicted, true), cancellationToken);

                totalEvicted += epicUpdated;
                logger.LogInformation(
                    "[GameDetection] Marked {Count} Epic games as evicted - all Downloads now evicted",
                    epicUpdated);
            }
        }

        // Named (Blizzard/Riot/Xbox): rows matched by (Service, GameKey); SteamAppId always 0. A
        // renamed game's rows under both names are one game and two editions sharing a title stay
        // two. A Download or row without a key belongs to no game here.
        var unevictedNamedRows = await context.CachedGameDetections
            .Where(g => !g.IsEvicted && g.EpicAppId == null && g.SteamAppId == 0 && g.Service != null && g.GameName != "")
            .Select(g => new { Service = g.Service!.ToLower(), g.GameName })
            .ToListAsync(cancellationToken);

        if (unevictedNamedRows.Count > 0)
        {
            var unevictedNamedServices = unevictedNamedRows.Select(g => g.Service).Distinct().ToList();

            // (Service, GameName, key) groups of named Downloads with their evicted and live row counts;
            // a zero-byte row is neither.
            var nameKeyCounts = await context.Downloads
                .Where(d => d.SteamAppId == null
                         && d.EpicAppId == null
                         && d.Service != null
                         && d.GameName != null
                         && (d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId) != null
                         && unevictedNamedServices.Contains(d.Service!.ToLower()))
                .GroupBy(d => new
                {
                    Service = d.Service!.ToLower(),
                    GameName = d.GameName!,
                    GameKey = d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId
                })
                .Select(g => new
                {
                    g.Key.Service,
                    g.Key.GameName,
                    g.Key.GameKey,
                    EvictedCount = g.Count(d => d.IsEvicted),
                    LiveCount = g.Count(d => !d.IsEvicted && (d.CacheHitBytes != 0 || d.CacheMissBytes != 0))
                })
                .ToListAsync(cancellationToken);

            // A game is all evicted when none of its groups holds a live row and one holds an evicted row.
            var evictTargets = nameKeyCounts
                .GroupBy(group => NamedGameKey.For(group.Service, group.GameKey!))
                .Where(game => game.Any(group => group.EvictedCount > 0) && game.All(group => group.LiveCount == 0))
                .Select(game => game.Key)
                .ToHashSet();

            if (evictTargets.Count > 0)
            {
                var namedRowsToEvict = await context.CachedGameDetections
                    .Where(g => !g.IsEvicted && g.EpicAppId == null && g.SteamAppId == 0 && g.Service != null && g.GameName != ""
                        && (g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId) != null && unevictedNamedServices.Contains(g.Service!.ToLower()))
                    .ToListAsync(cancellationToken);

                var namedUpdated = 0;
                foreach (var row in namedRowsToEvict)
                {
                    if (evictTargets.Contains(NamedGameKey.For(row.Service!, (row.BattleNetAppId ?? row.RiotAppId ?? row.XboxAppId)!)))
                    {
                        row.IsEvicted = true;
                        namedUpdated++;
                    }
                }

                if (namedUpdated > 0)
                {
                    await context.SaveChangesAsync(cancellationToken);
                    totalEvicted += namedUpdated;
                    logger.LogInformation(
                        "[GameDetection] Marked {Count} named (Blizzard/Riot/Xbox) games as evicted - all Downloads now evicted",
                        namedUpdated);
                }
            }
        }

        return totalEvicted;
    }

    /// <summary>
    /// Inverse of <see cref="UnevictCachedServiceDetectionsAsync"/>: marks a service evicted when
    /// its byte-backed service Downloads are all evicted, zeroing the snapshot columns the way the
    /// full detection does. It reads exactly the Download set
    /// <see cref="GameCacheDetectionDataService.GetServicesToUnevictAsync"/> reads (named-game rows
    /// included, zero-byte rows ignored); with different sets a service would flip on every scan.
    /// </summary>
    public static async Task<int> EvictCachedServiceDetectionsAsync(
        AppDbContext context,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var unevictedServiceNames = await context.CachedServiceDetections
            .Where(s => !s.IsEvicted)
            .Select(s => s.ServiceName.ToLower())
            .Distinct()
            .ToListAsync(cancellationToken);

        if (unevictedServiceNames.Count == 0)
        {
            return 0;
        }

        var servicesToEvict = await context.Downloads
            .Where(d => d.SteamAppId == null
                     && d.EpicAppId == null
                     && d.Service != null
                     && (d.CacheHitBytes > 0 || d.CacheMissBytes > 0)
                     && unevictedServiceNames.Contains(d.Service!.ToLower()))
            .GroupBy(d => d.Service!.ToLower())
            .Where(g => g.All(d => d.IsEvicted))
            .Select(g => g.Key)
            .ToListAsync(cancellationToken);

        if (servicesToEvict.Count == 0)
        {
            return 0;
        }

        var updated = await context.CachedServiceDetections
            .Where(s => !s.IsEvicted && servicesToEvict.Contains(s.ServiceName.ToLower()))
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.IsEvicted, true)
                .SetProperty(x => x.CacheFilesFound, 0)
                .SetProperty(x => x.TotalSizeBytes, 0UL), cancellationToken);

        logger.LogInformation(
            "[ServiceDetection] Marked {Count} services as evicted - all Downloads now evicted",
            updated);

        return updated;
    }

    /// <summary>
    /// Self-heal: clears IsEvicted on CachedServiceDetection rows that have reappeared on disk
    /// (CacheFilesFound > 0). Services do not have a Downloads FK relationship so the check is
    /// simpler - if the Rust scan found cache files again, the service is no longer evicted.
    /// </summary>
    /// <summary>
    /// Downloads-keyed service self-heal: clears <see cref="CachedServiceDetection.IsEvicted"/> for any
    /// service whose service-scoped Downloads are no longer all evicted (cache files reappeared on disk).
    /// Mirrors <see cref="UnevictCachedGameDetectionsAsync"/>: keys off <c>Downloads.IsEvicted</c> (the
    /// disk-probe signal) via <see cref="GameCacheDetectionDataService.GetServicesToUnevictAsync"/> rather
    /// than the stale <see cref="CachedServiceDetection.CacheFilesFound"/> snapshot column (which the
    /// eviction scan never updates and the absence→evict path zeroes), so a re-cached service self-heals
    /// within the eviction scan instead of waiting for the next full detection scan.
    /// Services DO join Downloads via the <c>Service</c> string (SteamAppId/EpicAppId both null).
    /// </summary>
    public static async Task<int> UnevictCachedServiceDetectionsAsync(
        AppDbContext context,
        ILogger logger,
        GameCacheDetectionDataService detectionDataService,
        CancellationToken cancellationToken)
    {
        List<string> serviceNamesToUnevict = await detectionDataService.GetServicesToUnevictAsync(context, cancellationToken);
        if (serviceNamesToUnevict.Count == 0)
        {
            return 0;
        }

        var updated = await context.CachedServiceDetections
            .Where(s => s.IsEvicted && serviceNamesToUnevict.Contains(s.ServiceName.ToLower()))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEvicted, false), cancellationToken);

        if (updated > 0)
        {
            logger.LogInformation(
                "[ServiceDetection] Self-healed {Count} evicted services - Downloads no longer all evicted",
                updated);
        }

        return updated;
    }

    /// <summary>
    /// Removes evicted Downloads and their LogEntries for a single entity (Steam game, Epic game,
    /// or non-game service). Unlike <see cref="RemoveEvictedRecordsAsync"/>, this method:
    /// - Scopes ALL database operations to the specified entity.
    /// - DELETES the CachedGameDetection / CachedServiceDetection row for the entity outright
    ///   so the removal is durable - the next scan cannot resurrect it. A fresh row is
    ///   re-inserted only if the entity ever caches again.
    /// - Calls <see cref="UnevictCachedGameDetectionsAsync"/> / <see cref="UnevictCachedServiceDetectionsAsync"/>
    ///   at the end for defensive self-healing of unrelated rows.
    /// </summary>
    public async Task RemoveEvictedRecordsForEntityAsync(
        AppDbContext context,
        EvictionScope scope,
        string key,
        Guid operationId,
        CancellationToken cancellationToken,
        string? namedGameName = null)
    {
        // Revalidate immediately before mutation, same as the bulk path.
        var capabilityDenial = _capabilityService.CheckAllCanMapLogicalObjects();
        if (capabilityDenial != null)
        {
            throw new ValidationException(capabilityDenial) { StageKey = "errors.corruption.keySchemeUnavailable" };
        }

        if (scope == EvictionScope.Named && string.IsNullOrEmpty(namedGameName))
        {
            throw new ArgumentException(
                "namedGameName is required for EvictionScope.Named", nameof(namedGameName));
        }

        Guid opId = operationId;
        var trackedOperation = _operationTracker.GetOperation(opId)
            ?? throw new InvalidOperationException($"Eviction removal {opId} is not tracked.");
        var selection = trackedOperation.Metadata as EvictionRemovalMetadata
            ?? throw new InvalidDataException($"Eviction removal {opId} has no typed selection.");
        var repairOwner = _serviceProvider.GetRequiredService<OperationStateService>();
        var repairPrepared = false;
        // Released in the finally below, the end of this removal's code.
        var hold = HoldEvictionRemoval(opId, selection);
        try
        {
            await repairOwner.PrepareRepairAsync(
                new OperationRepair
                {
                    Id = opId,
                    Type = OperationType.EvictionRemoval,
                    Name = trackedOperation.Name,
                    StartedAt = trackedOperation.StartedAt,
                    Notice = trackedOperation.Notice,
                    Sources = _datasourceService.GetDatasources()
                        .Select(source => new OperationRepairSource
                        {
                            Datasource = source.Name,
                            LogRoot = source.LogPath,
                            CacheRoot = source.CachePath,
                            KeyScheme = _capabilityService.GetKeySchemeWireValue(source),
                            ResetLogPositions = true,
                            RefreshDownloads = true,
                            RefreshDetection = true,
                            InvalidateCorruption = true
                        })
                        .ToList(),
                    EvictionRemoval = new EvictionRemovalRepair
                    {
                        Selection = selection,
                        StageKey = EvictionRemovalStartStageKey(scope)
                    }
                },
                cancellationToken);
            repairPrepared = true;

            var (_, _, logEntriesDeleted, downloadsDeleted, prefillDepotsDeleted, prefillAppsDeleted) =
                await RunEvictionLogStepAsync(
                    context,
                    opId,
                    selection,
                    redoSources: null,
                    cancellationToken);

            await repairOwner.SaveRepairAsync(
                opId,
                repair =>
                {
                    repair.EvictionRemoval = new EvictionRemovalRepair
                    {
                        Selection = selection,
                        StageKey = "signalr.evictionRemove.finalizingRemoval",
                        DownloadsRemoved = downloadsDeleted,
                        LogEntriesRemoved = logEntriesDeleted
                    };
                },
                CancellationToken.None);

            if (downloadsDeleted > 0 || logEntriesDeleted > 0)
            {
                _logger.LogInformation(
                    "[EvictionScan] Entity removal ({Scope} '{Key}'): deleted {Downloads} evicted downloads, {LogEntries} associated log entries and {PrefillDepots} prefill cached-depot rows",
                    scope, key, downloadsDeleted, logEntriesDeleted, prefillDepotsDeleted);
            }

            // The prefill game picker holds its "Cached" badges in memory, so an open browser would
            // keep showing the pre-removal one until it is reloaded.
            if (prefillDepotsDeleted + prefillAppsDeleted > 0)
            {
                await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
            }

            // The log step's delete is committed, so the steps below take no token: a cancel now would
            // report a removal whose rows are already gone as canceled and skip the scan demotion.
            // Step 3: Defensive self-heal - if all evicted rows for this entity are now gone, clear
            // the aggregate IsEvicted flag so Dashboard stats update on the next GetCachedDetectionAsync.
            await ReportRemovalProgressAsync(
                opId,
                75,
                "updating_status",
                "signalr.evictionRemove.updatingStatus",
                downloadsRemoved: downloadsDeleted,
                logEntriesRemoved: logEntriesDeleted);

            // Step 3a: Targeted un-evict - clear IsEvicted on the specific entity we just removed
            // downloads for. This is the equivalent of Game Cache Removal's row-delete for the
            // partial-eviction case: after the user removes the evicted portion, the entity is no
            // longer considered evicted regardless of CacheFilesFound (per CachedGameDetection.IsEvicted
            // docstring: "Games with no matching downloads are NOT considered evicted"). Any remaining
            // non-evicted downloads keep their row with IsEvicted=false. The next detection scan will
            // refresh CacheFilesFound / TotalSizeBytes if they drifted.
            // Removal-driven cleanup. Two cases:
            //   • Full removal - no Downloads with bytes remain for this entity after the delete
            //     above. DELETE the detection row so the next scan's flip-to-evicted logic cannot
            //     resurrect it. This is the WSUS case that used to come back after restart.
            //   • Partial eviction - some Downloads with bytes still exist and are NOT
            //     evicted (the entity has real cache files). Leave the detection row in
            //     place and just clear IsEvicted = false so the UI shows the entity as
            //     cached again. Deleting here would wipe a legitimately-cached entity.
            (int detectionRowsChanged, bool anyRemaining, bool deletedActiveDetectionRow) =
                await EndDetectionRowAsync(context, scope, key, selection.GameKey, CancellationToken.None);

            if (detectionRowsChanged > 0)
            {
                var verb = anyRemaining ? "cleared IsEvicted on" : "deleted";
                _logger.LogInformation(
                    "[EvictionRemoval] Targeted removal for {Scope} '{Key}': {Verb} {Count} detection row(s)",
                    scope, key, verb, detectionRowsChanged);
            }

            // Step 3b: Bulk self-heal helper stays for the separate "files reappeared on disk"
            // use case (background reconciliation). It now keys off Downloads.IsEvicted (via
            // GetServicesToUnevictAsync) so it stays correct for that scenario; the targeted
            // un-evict above handles the user-triggered removal.
            int unevictedRows;
            if (scope == EvictionScope.Service)
            {
            unevictedRows = await UnevictCachedServiceDetectionsAsync(context, _logger, _cacheDetections, CancellationToken.None);
            }
            else
            {
                unevictedRows = await UnevictCachedGameDetectionsAsync(
                    context,
                    _logger,
                _cacheDetections,
                    _evictedDetectionPreservationService,
                    CancellationToken.None);
            }

            var detectionService = _serviceProvider.GetService<GameCacheDetectionService>();
            if (detectionService != null)
            {
                // The disk-summary re-aggregation reads the sizes of the ACTIVE detection rows and
                // nothing from evicted ones, so deleting an evicted entity's rows cannot change
                // its result. It is needed only when this removal flipped rows back to active
                // (partial eviction clears IsEvicted, or the self-heal un-evicted entities whose
                // files reappeared). Otherwise invalidating the in-memory detection cache is
                // enough for the frontend refetch to see the deleted rows.
                var summaryDirty = (anyRemaining && detectionRowsChanged > 0)
                    || deletedActiveDetectionRow
                    || unevictedRows > 0;
                if (summaryDirty)
                {
                    await ReportRemovalProgressAsync(
                        opId,
                        90,
                        "refreshing_detection",
                        "signalr.evictionRemove.refreshingDetection",
                        downloadsRemoved: downloadsDeleted,
                        logEntriesRemoved: logEntriesDeleted);

                    await detectionService.RefreshDiskSummaryAndInvalidateAsync(CancellationToken.None);
                }
                else
                {
                    await ReportRemovalProgressAsync(
                        opId,
                        90,
                        "finalizing_removal",
                        "signalr.evictionRemove.finalizingRemoval",
                        downloadsRemoved: downloadsDeleted,
                        logEntriesRemoved: logEntriesDeleted);

                    detectionService.InvalidateDetectionCache();
                }
            }

            // The targeted cache/log mutation stales the current corruption scans, so demote them
            // to view-only history; retained snapshots survive as reference. This is deliberately
            // the last fallible step before success is published; the atomic update retains the
            // prior current scans if it fails.
            await DatabaseService.DemoteCachedCorruptionEvidenceAsync(context, CancellationToken.None);

            await FinishEvictionRemovalRepairAsync(
                opId,
                success: true,
                canceled: false,
                error: null);

            await CompleteRemovalAsync(
                opId,
                success: true,
                stageKey: "signalr.evictionRemove.complete",
                downloadsRemoved: downloadsDeleted,
                logEntriesRemoved: logEntriesDeleted);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A cancel is an expected outcome, not an error.
            _logger.LogInformation("[EvictionScan] Eviction removal for {Scope} '{Key}' canceled (operation {OpId})",
                scope, key, opId);
            if (repairPrepared)
            {
                await FinishEvictionRemovalRepairAsync(
                    opId,
                    success: false,
                    canceled: true,
                    error: null);
            }
            await CompleteRemovalAsync(
                opId,
                success: false,
                stageKey: "signalr.evictionRemove.canceled",
                error: null,
                canceled: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[EvictionScan] Error removing evicted records for {Scope} '{Key}'", scope, key);
            // Keyed refusals keep their own stage key and context; other failures end on the fatal key
            // with the exception text as detail so a restart restores the card the live run showed.
            RunWarning? refusal = RefusalReason(ex);
            RunWarning failure = refusal ?? new RunWarning(
                "signalr.evictionRemove.error.fatal",
                new Dictionary<string, object?> { ["errorDetail"] = ex.Message });
            if (repairPrepared)
            {
                await FinishEvictionRemovalRepairAsync(
                    opId,
                    success: false,
                    canceled: false,
                    error: failure.StageKey,
                    failureReason: failure);
            }
            await CompleteRemovalAsync(
                opId,
                success: false,
                stageKey: failure.StageKey,
                error: refusal is not null ? null : ex.Message,
                failureReason: failure);
        }
        finally
        {
            hold.Dispose();
        }
    }

    /// <summary>
    /// The evicted downloads the removal of one game or service deletes.
    /// </summary>
    private static IQueryable<Download> EvictedDownloadsOf(
        AppDbContext context,
        EvictionScope scope,
        string key,
        string? gameKey)
    {
        // Service names are stored lowercase, so the Service and Named queries compare with
        // plain == (Npgsql cannot translate an ignore-case string.Equals).
        string keyLower = key.ToLowerInvariant();
        IQueryable<Download> evicted = context.Downloads.Where(d => d.IsEvicted);
        return scope switch
        {
            EvictionScope.Steam => evicted.Where(d => d.SteamAppId == long.Parse(key) && d.EpicAppId == null),
            EvictionScope.Epic => evicted.Where(d => d.EpicAppId == key),
            EvictionScope.Named => evicted.WhereNamedGame(keyLower, gameKey!),
            EvictionScope.Service => evicted.WhereServiceWithoutGame().Where(d => d.Service == keyLower),
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        };
    }

    /// <summary>
    /// Ends the detection row of a game or service whose evicted downloads a removal deleted: with no
    /// download left the row goes, and with some left it is no longer marked evicted. A download that
    /// moved no bytes does not count, because it proves no cached file. Returns how many rows changed,
    /// whether downloads are left, and whether a deleted row was still active.
    /// </summary>
    private static async Task<(int RowsChanged, bool AnyRemaining, bool DeletedActiveRow)> EndDetectionRowAsync(
        AppDbContext context,
        EvictionScope scope,
        string key,
        string? gameKey,
        CancellationToken cancellationToken)
    {
        string keyLower = key.ToLowerInvariant();
        IQueryable<Download> withBytes = context.Downloads
            .Where(d => d.CacheHitBytes > 0 || d.CacheMissBytes > 0);
        bool anyRemaining = scope switch
        {
            EvictionScope.Steam => await withBytes
                .AnyAsync(d => d.SteamAppId == long.Parse(key) && d.EpicAppId == null, cancellationToken),
            EvictionScope.Epic => await withBytes
                .AnyAsync(d => d.EpicAppId == key, cancellationToken),
            // The log step refused a named selection without its key.
            EvictionScope.Named => await withBytes
                .WhereNamedGame(keyLower, gameKey!)
                .AnyAsync(cancellationToken),
            // A service whose only cached files belong to named games still has files, so a live download
            // of one keeps its row; an evicted game has a card of its own and does not.
            EvictionScope.Service => await withBytes
                .AnyAsync(d => d.SteamAppId == null
                            && d.EpicAppId == null
                            && d.Service == keyLower
                            && (d.GameName == null || !d.IsEvicted),
                    cancellationToken),
            _ => false
        };

        // Named detection rows always carry SteamAppId == 0 (never null) and EpicAppId == null.
        // Identity is (Service, GameKey); Service is stored lowercase.
        IQueryable<CachedGameDetection> namedDetectionRows = context.CachedGameDetections
            .Where(g => g.SteamAppId == 0
                     && g.EpicAppId == null
                     && g.Service != null
                     && g.Service.ToLower() == keyLower
                     && (g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId) == gameKey);

        int detectionRowsChanged;
        bool deletedActiveDetectionRow = false;
        if (!anyRemaining)
        {
            // The delete below removes the detection row regardless of its IsEvicted flag,
            // and a row can still be ACTIVE (contributing bytes to the persisted disk
            // summary) while every one of its downloads is evicted. Deleting such a row
            // dirties the summary, so capture that before the delete - it decides whether
            // the live removal can skip its expensive disk-summary refresh.
            deletedActiveDetectionRow = scope switch
            {
                EvictionScope.Steam => await context.CachedGameDetections
                    .AnyAsync(g => !g.IsEvicted
                                && g.SteamAppId == long.Parse(key)
                                && g.EpicAppId == null,
                        cancellationToken),

                EvictionScope.Epic => await context.CachedGameDetections
                    .AnyAsync(g => !g.IsEvicted && g.EpicAppId == key, cancellationToken),

                EvictionScope.Named => await namedDetectionRows
                    .AnyAsync(g => !g.IsEvicted, cancellationToken),

                EvictionScope.Service => await context.CachedServiceDetections
                    .AnyAsync(s => !s.IsEvicted && s.ServiceName == keyLower, cancellationToken),

                _ => false
            };

            // The evicted-game and evicted-service recoveries hold this lock from their read of the history
            // the log step deleted to their save, so the delete waits for a row that read is still to save.
            await GameCacheDetectionDataService.DetectionRowWriteLock.WaitAsync(cancellationToken);
            try
            {
                detectionRowsChanged = scope switch
                {
                    EvictionScope.Steam => await context.CachedGameDetections
                        .Where(g => g.SteamAppId == long.Parse(key) && g.EpicAppId == null)
                        .ExecuteDeleteAsync(cancellationToken),

                    EvictionScope.Epic => await context.CachedGameDetections
                        .Where(g => g.EpicAppId == key)
                        .ExecuteDeleteAsync(cancellationToken),

                    EvictionScope.Named => await namedDetectionRows
                        .ExecuteDeleteAsync(cancellationToken),

                    EvictionScope.Service => await context.CachedServiceDetections
                        .Where(s => s.ServiceName == keyLower)
                        .ExecuteDeleteAsync(cancellationToken),

                    _ => 0
                };
            }
            finally
            {
                GameCacheDetectionDataService.DetectionRowWriteLock.Release();
            }
        }
        else
        {
            // Taken for the same reason as the delete above: a recovery save that read the history before the log
            // step deleted it would otherwise land after this update and mark the entry evicted again.
            await GameCacheDetectionDataService.DetectionRowWriteLock.WaitAsync(cancellationToken);
            try
            {
                detectionRowsChanged = scope switch
                {
                    EvictionScope.Steam => await context.CachedGameDetections
                        .Where(g => g.IsEvicted
                                 && g.SteamAppId == long.Parse(key)
                                 && g.EpicAppId == null)
                        .ExecuteUpdateAsync(g => g.SetProperty(x => x.IsEvicted, false), cancellationToken),

                    EvictionScope.Epic => await context.CachedGameDetections
                        .Where(g => g.IsEvicted && g.EpicAppId == key)
                        .ExecuteUpdateAsync(g => g.SetProperty(x => x.IsEvicted, false), cancellationToken),

                    EvictionScope.Named => await namedDetectionRows
                        .Where(g => g.IsEvicted)
                        .ExecuteUpdateAsync(g => g.SetProperty(x => x.IsEvicted, false), cancellationToken),

                    EvictionScope.Service => await context.CachedServiceDetections
                        .Where(s => s.IsEvicted && s.ServiceName == keyLower)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEvicted, false), cancellationToken),

                    _ => 0
                };
            }
            finally
            {
                GameCacheDetectionDataService.DetectionRowWriteLock.Release();
            }
        }

        return (detectionRowsChanged, anyRemaining, deletedActiveDetectionRow);
    }

    /// <summary>
    /// Entity-scoped variant of <see cref="PurgeLogEntriesAsync"/>. Rewrites nginx access.log
    /// files to drop the specified entity's evicted downloads' entries, except a line whose URL or
    /// depot another download of the same datasource still holds (that one stays, so a re-parse can
    /// rebuild a row from it). A failed rewrite blocks the database deletion.
    /// </summary>
    private async Task<List<string>> PurgeLogEntriesForEntityAsync(
        AppDbContext context,
        EvictionScope scope,
        string key,
        Guid operationId,
        IReadOnlyList<ResolvedDatasource> datasources,
        IReadOnlyCollection<OperationRepairSource>? redoSources,
        string? namedGameKey,
        Action onLogLinesRemoved,
        DateTime removalStartedAtUtc,
        CancellationToken cancellationToken)
    {
        try
        {
            // Collect IDs of evicted Downloads scoped to this entity.
            List<long> evictedDownloadIds = await EvictedDownloadsOf(context, scope, key, namedGameKey)
                .Select(d => d.Id).ToListAsync(cancellationToken);

            if (evictedDownloadIds.Count == 0)
            {
                _logger.LogDebug("[EvictedLogPurge] No evicted downloads for {Scope} '{Key}' - skipping log rewrite", scope, key);
                return [];
            }

            // Collect candidate depot IDs from the evicted Downloads only.
            List<long> evictedDepotIds = await EvictedDownloadsOf(context, scope, key, namedGameKey)
                .Where(d => d.DepotId != null).Select(d => d.DepotId!.Value).Distinct().ToListAsync(cancellationToken);

            // Each purge rewrites one datasource's logs, so each datasource gets its own targets, read
            // against the downloads of that datasource only.
            var targetsByDatasource = new Dictionary<string, LogPurgeTargets>(StringComparer.OrdinalIgnoreCase);
            foreach (var datasource in datasources)
            {
                var datasourceName = datasource.Name.ToLowerInvariant();
                DateTime? maxTimestampUtc = null;
                if (RedoesPurge(redoSources, datasource.Name))
                {
                    maxTimestampUtc = await RedoPurgeLimitAsync(
                        EvictedDownloadsOf(context, scope, key, namedGameKey),
                        datasourceName,
                        removalStartedAtUtc,
                        cancellationToken);
                }

                // The Rust log purger matches lines on URL OR depot_id. A download this removal keeps (a cached
                // copy of the same game, or another game's, evicted or not) still owns the lines of its depot,
                // so that depot is left out and the removed downloads' lines of it go by URL below. The other
                // depots go whole, which also takes the lines that have no LogEntry row.
                List<long> keptDepotIds = evictedDepotIds.Count == 0
                    ? []
                    : await context.Downloads
                        .Where(d => d.Datasource.ToLower() == datasourceName
                                 && d.DepotId != null
                                 && evictedDepotIds.Contains(d.DepotId.Value)
                                 && !evictedDownloadIds.Contains(d.Id))
                        .Select(d => d.DepotId!.Value)
                        .Distinct()
                        .ToListAsync(cancellationToken);

                var (depotIds, skippedCount) = NarrowDepotsToExclusivelyEvicted(evictedDepotIds, keptDepotIds);
                if (skippedCount > 0)
                {
                    _logger.LogInformation(
                        "[EvictedLogPurge] Excluded {Skipped} depot ID(s) from log purge for {Scope} '{Key}' in datasource '{Datasource}' because downloads this removal keeps also carry them",
                        skippedCount, scope, key, datasource.Name);
                }

                // Collect distinct URLs from LogEntries belonging to these evicted downloads. The purge
                // matches lines by URL alone, so a URL another download of the same service in this
                // datasource also requested is left out, whether that download is still cached or an
                // evicted one of another entity: its lines belong to that download too.
                var urls = await context.LogEntries
                    .Where(le => le.DownloadId != null && evictedDownloadIds.Contains(le.DownloadId.Value))
                    .WhereUrlNoOtherDownloadHolds(context.LogEntries, evictedDownloadIds, datasourceName, matchService: false)
                    .Select(le => le.Url)
                    .Where(u => u != null && u != string.Empty)
                    .Distinct()
                    .ToListAsync(cancellationToken);
                targetsByDatasource[datasource.Name] = new LogPurgeTargets(urls, depotIds, Service: null, maxTimestampUtc);
            }

            if (targetsByDatasource.Values.All(targets => targets.Urls.Count == 0 && targets.DepotIds.Count == 0))
            {
                _logger.LogInformation(
                    "[EvictedLogPurge] {Count} evicted downloads for {Scope} '{Key}' have no URL/depot history - nothing to purge from logs",
                    evictedDownloadIds.Count, scope, key);
                return [];
            }
            return await RunEvictedLogPurgeAsync(
                operationId,
                targetsByDatasource,
                datasources,
                redoSources,
                new EvictedLogPurgeRunOptions(
                    10,
                    15,
                    "Entity log purge",
                    $"Entity log purge summary ({scope} '{key}')"),
                onLogLinesRemoved,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ApiException ex) when (ex.StageKey is not null)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Evicted-log purge failed for {scope} '{key}'",
                ex);
        }
    }
}
