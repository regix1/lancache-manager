// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Scheduled service that runs game cache detection on a user-configurable interval.
/// Whether it also runs at startup is controlled by the Schedules UI
/// (persisted in IStateService.GetServiceRunOnStartup) - defaults to false.
/// Game detection is never triggered by other services (depot mapping, Epic refresh, etc.).
/// </summary>
public class GameDetectionService : ScheduledBackgroundService
{
    private readonly GameCacheDetectionService _detectionService;
    private readonly IStateService _stateService;
    private readonly IPathResolver _pathResolver;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly CacheReconciliationService _cacheReconciliationService;
    private readonly IOperationWaitlist _operationQueue;

    public GameDetectionService(
        GameCacheDetectionService detectionService,
        IStateService stateService,
        IPathResolver pathResolver,
        IServiceScopeFactory scopeFactory,
        CacheReconciliationService cacheReconciliationService,
        IOperationWaitlist operationQueue,
        ILogger<GameDetectionService> logger,
        IConfiguration configuration)
        : base(logger, configuration)
    {
        _detectionService = detectionService;
        _stateService = stateService;
        _pathResolver = pathResolver;
        _scopeFactory = scopeFactory;
        _cacheReconciliationService = cacheReconciliationService;
        _operationQueue = operationQueue;

        LoadStateOverrides(stateService);
    }

    /// <summary>
    /// The scan the schedule would request now. The schedule registry asks the same question to tell
    /// whether a running detection is the scan this schedule would run.
    /// </summary>
    public static DetectionScanType ResolveScanType(IStateService stateService)
        => stateService.GetGameDetectionScanMode().IsIncremental(stateService.GetGameDetectionLastFullScan(), DateTime.UtcNow)
            ? DetectionScanType.Incremental
            : DetectionScanType.Full;

    protected internal override DetectionScanType? ScanTypeOf(RunNotice notice)
        => notice.RequestedScanType ?? notice.HeldScanType ?? ResolveScanType(_stateService);

    /// <summary>
    /// Route automatic detection through the same heavy-operation queue as manual requests.
    /// This closes the conflict-check/start race and gives a blocked scheduled run a cancelable
    /// purple waiting card in the universal notification menu instead of silently skipping it.
    /// </summary>
    private async Task QueueDetectionAsync(string runKind, CancellationToken cancellationToken)
    {
        // The effective mode and the trigger that produced this run; the tracker draws the run from it.
        var notice = CurrentRunNotice;

        // Resolve the run once. Hybrid picks incremental or full from the clock, so asking twice could
        // log one scan and start the other. Read at the top of each run rather than held on this
        // instance, so a mode saved while a run is in flight takes effect on the next run and not
        // partway through this one. A run held for a download on a person's Games-page request keeps the
        // type that person asked for, and any other held run keeps the type its waiting card named.
        // ScanTypeOf's rule, kept as a value because the request key needs a scan type.
        var scanType = notice.RequestedScanType ?? notice.HeldScanType ?? ResolveScanType(_stateService);
        var incremental = scanType == DetectionScanType.Incremental;

        // Reported where the mode is resolved rather than beside the outcome below. A run the
        // detection service refuses - a datasource whose cache-key scheme cannot be determined -
        // throws out of EnqueueAsync, so the outcome line never runs and the scan a refused run
        // would have performed was the one thing the log could not answer.
        _logger.LogInformation(
            "[GameDetection] {RunKind} run resolved to the {ScanMode} scan",
            runKind,
            incremental ? "incremental" : "full");

        // Exceptions must PROPAGATE to the queue: a thrown start (capability denial) is a
        // permanent refusal for this run, and the queue fails the waiting card immediately with
        // the real reason. Mapping it to null instead re-labels it as the transient
        // gate-still-unwinding signal, which the queue retries for 30 seconds while the card
        // shows a stale blocker, before failing with an unrelated "start gate" error. A null
        // return stays reserved for the genuinely transient case (a detection already active).
        Task<Guid?> StartDetectionAsync() =>
            _detectionService.StartDetectionAsync(notice, incremental: incremental);

        var outcome = await _operationQueue.EnqueueAsync(
            OperationType.GameDetection,
            ConflictScope.Bulk(),
            "Game Detection",
            StartDetectionAsync,
            new GameDetectionRequestKey(scanType),
            reportRefusal: true,
            notice: notice,
            target: null,
            cancellationToken);

        var disposition = outcome.Status switch
        {
            OperationStartStatus.Queued => "waiting",
            OperationStartStatus.AlreadyRunning => "already requested",
            _ => "started"
        };
        _logger.LogInformation(
            "[GameDetection] {RunKind} detection {Disposition} (operation: {OperationId})",
            runKind,
            disposition,
            outcome.OperationId);
    }

    protected override string ServiceName => "GameDetection";

    protected override bool SupportsNotifications => true;

    public override bool DefaultRunOnStartup => false;

    protected override TimeSpan StartupDelay => TimeSpan.Zero;

    protected override TimeSpan Interval => TimeSpan.FromHours(6);

    public override string ServiceKey => "gameDetection";

    protected override async Task OnStartupAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Check for required binary upfront before waiting for setup
            var rustBinaryPath = _pathResolver.GetRustGameDetectorPath();
            if (!File.Exists(rustBinaryPath))
            {
                if (CurrentRunNotice.Trigger == RunTrigger.Manual)
                {
                    throw new FileNotFoundException(
                        $"Game cache detector binary not found at {rustBinaryPath}. Please ensure the Rust binaries are built.",
                        rustBinaryPath);
                }

                _logger.LogWarning("[GameDetection] Game detection binary not found at {Path}, game detection disabled", rustBinaryPath);
                return;
            }

            // Wait for setup/initialization to complete before running detection.
            // Uses async signaling - resumes instantly when setup completes, no polling.
            _logger.LogInformation("[GameDetection] Waiting for setup to complete...");
            await _stateService.WaitForSetupCompletedAsync(cancellationToken);
            _logger.LogInformation("[GameDetection] Setup completed");

            // Wait for log processing to complete before running detection.
            // Detection needs LogEntries in the database to map games to downloads.
            _logger.LogInformation("[GameDetection] Waiting for logs to be processed...");
            await _stateService.WaitForLogsProcessedAsync(cancellationToken);
            _logger.LogInformation("[GameDetection] Logs processed");

            // Wait for CacheReconciliationService to complete its first startup eviction scan.
            // This ensures evicted games are upserted into CachedGameDetections BEFORE we read from it,
            // so GetCachedDetectionAsync sees a consistent state even in "Remove" eviction mode.
            // A schedule without an interval still runs at the start, so only these two settings count.
            if (_cacheReconciliationService is { RunOnStartup: true, DisabledInConfiguration: false })
            {
                _logger.LogInformation("[GameDetection] Waiting for CacheReconciliationService first startup scan to complete...");
                var completionTask = _cacheReconciliationService.FirstStartupScanComplete;
                Task timeoutTask = Task.Delay(TimeSpan.FromSeconds(60), cancellationToken);
                if (await Task.WhenAny(completionTask, timeoutTask) == timeoutTask)
                {
                    _logger.LogWarning("[GameDetection] Timed out waiting for CacheReconciliationService first scan; proceeding anyway");
                }
                else
                {
                    _logger.LogInformation("[GameDetection] CacheReconciliationService first scan complete");
                }
            }

            // A request or an owed run taken as the startup run asks for its scan whatever is cached;
            // only the startup run itself skips when there is nothing to detect or detection is cached.
            var askedFor = CurrentRunNotice.Trigger != RunTrigger.Startup;

            // Skip detection if there are no downloads in the database yet
            using var scope = _scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!askedFor && !await context.Downloads.AnyAsync(cancellationToken))
            {
                _logger.LogInformation("[GameDetection] No downloads in database, skipping startup detection scan");
                return;
            }

            // Run recovery, self-healing, and cleanup ONCE on startup - not on every dashboard load.
            _logger.LogInformation("[GameDetection] Running detection data reconciliation...");
            await _detectionService.ReconcileDetectionDataAsync();

            // Gate on persisted detection rows, not a non-null GetCachedDetectionAsync() response.
            // LoadDetectionAsync may return response-only partial-eviction synthetics with no
            // CachedGameDetection/CachedServiceDetection rows; those must not suppress a real scan.
            var hasPersistedDetections =
                await context.CachedGameDetections.AnyAsync(cancellationToken)
                || await context.CachedServiceDetections.AnyAsync(cancellationToken);
            if (!askedFor && hasPersistedDetections)
            {
                _logger.LogInformation("[GameDetection] Game detection data already cached, skipping startup scan");
                // Warm the in-memory detection cache for subsequent dashboard reads.
                await _detectionService.GetCachedDetectionAsync(cancellationToken);
                return;
            }

            _logger.LogInformation("[GameDetection] Requesting a detection scan at startup");
            await QueueDetectionAsync("Startup", cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("[GameDetection] Canceled during startup wait");
        }
        // The queue has already recorded the decline and the schedule holds the run until downloads stop.
        catch (DownloadInProgressException ex)
        {
            _logger.LogInformation("[GameDetection] Startup detection held for a download: {Reason}", ex.Message);
        }
    }

    protected override async Task ExecuteWorkAsync(CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation("[GameDetection] Requesting scheduled game detection scan");
            await QueueDetectionAsync("Scheduled", cancellationToken);
        }
        // A download that began after the gate said yes: the queue has already recorded the decline, and
        // the schedule holds the run until downloads stop, so it is not a failure of this run.
        catch (DownloadInProgressException ex)
        {
            _logger.LogInformation("[GameDetection] Detection held for a download: {Reason}", ex.Message);
        }
        // A shutdown, or this run's card dismissed: the schedule loop ends the run as that, not as an error.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
    }

    // A refusal keyed by an ApiException (an unknown key scheme, no enabled datasource, or a mount
    // that did not answer) repeats the same a minute later, so wait for the next scheduled run.
    protected override bool ShouldRetryFailure(Exception error) => error is not ApiException;
}
