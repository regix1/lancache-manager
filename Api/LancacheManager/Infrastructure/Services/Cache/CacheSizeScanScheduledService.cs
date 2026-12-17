using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Scheduled service that walks the cache directory and refreshes the persisted
/// Rust cache-size scan used by the dashboard Cache Files stat and unmapped-cache totals.
/// </summary>
public class CacheSizeScanScheduledService : ScheduledBackgroundService
{
    private readonly CacheManagementService _cacheService;
    private readonly IPathResolver _pathResolver;
    private readonly IOperationWaitlist _operationQueue;
    private readonly RustProcessHelper _rustProcessHelper;
    private readonly TimeSpan _defaultInterval;

    protected override string ServiceName => "CacheSizeScan";
    protected override TimeSpan StartupDelay => TimeSpan.Zero;
    protected override TimeSpan Interval => _defaultInterval;

    // The tracked scan already emits Started/Progress/Complete lifecycle events; opting in lets the
    // Schedules UI expose the Notifications control and lets a run be gated to silent per the mode.
    protected override bool SupportsNotifications => true;

    public override bool DefaultRunOnStartup => false;
    public override string ServiceKey => "cacheSizeScan";

    public CacheSizeScanScheduledService(
        CacheManagementService cacheService,
        IPathResolver pathResolver,
        IOperationWaitlist operationQueue,
        IStateService stateService,
        RustProcessHelper rustProcessHelper,
        ILogger<CacheSizeScanScheduledService> logger,
        IConfiguration configuration)
        : base(logger, configuration)
    {
        _cacheService = cacheService;
        _pathResolver = pathResolver;
        _operationQueue = operationQueue;
        _rustProcessHelper = rustProcessHelper;
        _defaultInterval = TimeSpan.FromHours(configuration.GetValue("CacheSizeScan:IntervalHours", 24));
        LoadStateOverrides(stateService);
    }

    protected override async Task OnStartupAsync(CancellationToken cancellationToken)
    {
        await ScanAsync("Startup", cancellationToken);
    }

    protected override async Task ExecuteWorkAsync(CancellationToken cancellationToken)
    {
        await ScanAsync("Scheduled", cancellationToken);
    }

    private async Task ScanAsync(string trigger, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var rustBinaryPath = _pathResolver.GetRustCacheSizePath();
        if (!File.Exists(rustBinaryPath))
        {
            // A Run Now fails loudly so the person who clicked sees why nothing ran; the base loop
            // reports the throw as this run's failure. Automatic runs only log.
            if (CurrentRunNotice.Trigger == RunTrigger.Manual)
                _rustProcessHelper.EnsureBinaryExists(rustBinaryPath, "Rust cache-size");
            _logger.LogWarning(
                "[CacheSizeScan] Rust cache-size binary not found at {Path} - scan skipped",
                rustBinaryPath);
            return;
        }

        try
        {
            var notice = CurrentRunNotice;

            Task<Guid?> StartScanAsync() => _cacheService.StartCacheSizeScanInBackgroundAsync(notice);

            var outcome = await _operationQueue.EnqueueAsync(
                OperationType.CacheSizeScan,
                ConflictScope.Bulk(),
                "Cache File Scan",
                StartScanAsync,
                OperationRequestKey.Plain,
                reportRefusal: true,
                notice: notice,
                target: null,
                cancellationToken);

            if (outcome.Status == OperationStartStatus.Queued)
            {
                _logger.LogInformation(
                    "[CacheSizeScan] Cache file scan waiting (trigger: {Trigger}, waiting operation: {OperationId})",
                    trigger,
                    outcome.OperationId);
            }
            else if (outcome.Status == OperationStartStatus.AlreadyRunning)
            {
                _logger.LogInformation(
                    "[CacheSizeScan] Cache file scan already requested (trigger: {Trigger}, operation: {OperationId})",
                    trigger,
                    outcome.OperationId);
            }
            else
            {
                _logger.LogInformation(
                    "[CacheSizeScan] Cache file scan started (trigger: {Trigger}, operation: {OperationId})",
                    trigger,
                    outcome.OperationId);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("[CacheSizeScan] Scan request canceled (trigger: {Trigger})", trigger);
        }
        // A download that began after the gate said yes: the queue has already recorded the decline, and
        // the schedule holds the run until downloads stop, so it is not a failure of this run.
        catch (DownloadInProgressException ex)
        {
            _logger.LogInformation("[CacheSizeScan] Cache file scan held for a download: {Reason}", ex.Message);
        }
        // A refused start (no datasource enabled) and any failure of a Run Now go on to the schedule's failure
        // handling, which ends the run on the refusal's key; other automatic failures are only logged.
        catch (Exception ex) when (ex is not ValidationException && CurrentRunNotice.Trigger != RunTrigger.Manual)
        {
            _logger.LogError(ex, "[CacheSizeScan] Cache file scan failed (trigger: {Trigger})", trigger);
        }
    }

    // The refusal repeats until a person enables a datasource, so it waits for the next scheduled run.
    protected override bool ShouldRetryFailure(Exception error) =>
        error is not ApiException { StageKey: "management.datasources.noActiveDatasources" };
}
