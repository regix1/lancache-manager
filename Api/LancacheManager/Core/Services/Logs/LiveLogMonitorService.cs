using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;

namespace LancacheManager.Core.Services;

/// <summary>
/// Background service that continuously monitors log files for new entries
/// and processes them using the Rust processor. This enables live/automatic updates
/// without requiring manual "Process All Logs" button clicks.
/// Supports multiple datasources - monitors each datasource's log directory.
/// </summary>
public class LiveLogMonitorService : ScheduledBackgroundService
{
    private readonly RustLogProcessorService _rustLogProcessorService;
    private readonly StateService _stateService;
    private readonly DatasourceService _datasourceService;
    private readonly IOperationConflictChecker _conflictChecker;
    private readonly RustProcessHelper _rustProcessHelper;
    private readonly OperationStateService _operationStateService;
    // Per-source watermarks keyed "<datasource>::<stem>": on-disk size of each stem's
    // CURRENT file at the last successful processing pass (rotations never grow).
    private readonly Dictionary<string, long> _lastFileSizes = new();
    private bool _isProcessing = false;

    // Per-datasource permission error tracking for exponential backoff
    private readonly Dictionary<string, int> _consecutivePermissionErrors = new();
    private readonly Dictionary<string, DateTime> _lastPermissionErrorLogTime = new();

    // Per-datasource missing-source warning state (backoff-throttled, clears on reopen)
    private readonly Dictionary<string, DateTime> _lastMissingSourcesWarnTime = new();
    private readonly HashSet<string> _missingSourcesWarned = new();
    private static readonly TimeSpan _missingSourcesWarnInterval = TimeSpan.FromMinutes(5);

    // Configuration - optimized for real-time updates with minimal latency
    private readonly long _minFileSizeIncrease = 10_000; // 10 KB minimum increase to trigger processing (very responsive)
    private readonly Dictionary<string, DateTime> _lastProcessTime = new();
    private readonly int _minSecondsBetweenProcessing = 1; // Minimum 1 second between processing runs (near-instant updates)

    // Time half of the size-or-time flush pair: pending growth below the 10 KB threshold is
    // ingested once it is this old. Must clear nginx's own access_log flush (5s in the stock
    // lancache config) with margin, so a wakeup never races an unflushed nginx buffer.
    //
    // 7s rather than 15s: this is the wait a SMALL download pays before its row exists, and it is
    // what made a newly started download take noticeably longer to appear than an established one
    // took to update. A download big enough to push 10 KB of log crosses the size half of the pair
    // first and never waits on this at all, so the change only affects quiet starts and trickles.
    // It cannot go to 3s: that is below nginx's own 5s flush, so a wakeup would find a buffer that
    // has not been written yet and spend a Rust run on nothing, repeatedly. 7s keeps a 2s margin
    // over that floor.
    internal const int MaxSecondsBeforeTrickleFlush = 7;

    protected override string ServiceName => "LiveLogMonitor";
    protected override TimeSpan Interval => TimeSpan.FromSeconds(1);
    protected override TimeSpan StartupDelay => TimeSpan.Zero;
    public override bool DefaultRunOnStartup => true;

    public LiveLogMonitorService(
        ILogger<LiveLogMonitorService> logger,
        IConfiguration configuration,
        RustLogProcessorService rustLogProcessorService,
        StateService stateService,
        DatasourceService datasourceService,
        IOperationConflictChecker conflictChecker,
        RustProcessHelper rustProcessHelper,
        OperationStateService operationStateService)
        : base(logger, configuration)
    {
        _rustLogProcessorService = rustLogProcessorService;
        _stateService = stateService;
        _datasourceService = datasourceService;
        _conflictChecker = conflictChecker;
        _rustProcessHelper = rustProcessHelper;
        _operationStateService = operationStateService;
    }

    protected override async Task OnStartupAsync(CancellationToken stoppingToken)
    {
        // Wait for setup to complete so datasources are configured
        await _stateService.WaitForSetupCompletedAsync(stoppingToken);

        var datasources = _datasourceService.GetDatasources();

        if (datasources.Count == 0)
        {
            _logger.LogWarning("No datasources configured, LiveLogMonitorService will not monitor any log files");
            return;
        }

        // The install's first start lists the datasources it seeds; no later start lists them again, so a
        // restart never undoes a reset to the beginning made after the first start.
        try
        {
            _stateService.StartLogSeed(_stateService.HasProcessedLogs()
                ? Array.Empty<string>()
                : datasources.Select(ds => ds.Name));
        }
        catch (Exception ex)
        {
            // The list changed in memory; only a restart before the next save loses it.
            _logger.LogWarning(ex, "Failed to save the datasources still to seed");
        }

        // Initialize per-source watermarks for each datasource
        foreach (var ds in datasources)
        {
            // Validate log directory exists before monitoring. The folder check, the listing and the sizes are one
            // read of the log mount, which waits no longer than the mount answers. Null: no log directory.
            var initialSizes = await LogMount.AskAsync<List<(string FilePath, long Size)>?>(() =>
            {
                if (!Directory.Exists(ds.LogPath))
                {
                    return null;
                }

                ds.RefreshLogSources();
                var sizes = new List<(string FilePath, long Size)>();
                foreach (var filePath in ds.LogFilePaths)
                {
                    try
                    {
                        sizes.Add((filePath, new FileInfo(filePath).Length));
                    }
                    catch (IOException)
                    {
                        // logrotate renamed or removed the file since the listing; the main loop reads its
                        // size on its first tick, and the seed below still counts the whole series.
                    }
                }
                return sizes;
            }, ds.LogPath, stoppingToken);
            if (initialSizes is null)
            {
                _logger.LogWarning("Datasource '{Name}': Log directory does not exist at '{LogPath}', skipping monitoring for this datasource", ds.Name, ds.LogPath);
            }
            else
            {
                foreach (var (filePath, size) in initialSizes)
                {
                    _lastFileSizes[WatermarkKey(ds.Name, Path.GetFileName(filePath))] = size;
                    _logger.LogInformation("Datasource '{Name}': Initial {Stem} size: {Size:N0} bytes",
                        ds.Name, Path.GetFileName(filePath), size);
                }

                // Only a datasource still pending from the install's first start is set to the end of its
                // logs. EOF-seed covers EVERY source stem (access.log AND per-service files), series-wide,
                // at the last complete record of each stem.
                var sourcePositions = _stateService.GetLogSourcePositions(ds.Name);
                var legacyPosition = _stateService.GetLogPosition(ds.Name);
                // Stem set, not current-file list: a source caught between rename and reopen
                // (rotations only on disk) still needs its series seeded to EOF.
                if (_stateService.IsLogSeedPending(ds.Name) && sourcePositions.Count == 0 && legacyPosition == 0 &&
                    ds.LogSourceStems.Count > 0)
                {
                    try
                    {
                        // Held through the count and the writes, so a log delete or reset cannot land
                        // between them and be overwritten with the old file's line counts.
                        await using var logLock = await _operationStateService.LockLogFilesAsync(
                            null,
                            OperationType.LogProcessing,
                            LogFileLockKind.Rows,
                            stoppingToken);
                        // Asked again under the lock: a "Process" pass for this datasource can hold the logs
                        // first and save its own end positions, and a reset to the beginning settles the
                        // datasource; a count taken after either would skip lines it kept.
                        if (_stateService.IsLogSeedPending(ds.Name) &&
                            _stateService.GetLogSourcePositions(ds.Name).Count == 0 &&
                            _stateService.GetLogPosition(ds.Name) == 0)
                        {
                            var count = await _rustProcessHelper.CountLogLinesAsync(ds.LogPath, stoppingToken);
                            // An empty series gets no key: the importer reads a missing key as 0, and a
                            // stored 0 would read as a missing series once its empty file is gone.
                            _stateService.SetLogSourcePositions(ds.Name, count.SourceLineCounts
                                .Where(source => source.Value > 0)
                                .ToDictionary(source => source.Key, source => source.Value));
                            _stateService.SetLogTotalLines(ds.Name, count.LinesProcessed);
                            _logger.LogInformation(
                                "Datasource '{Name}': Fresh install - initialized {SourceCount} source position(s) to end of file ({LineCount} lines total)",
                                ds.Name, count.SourceLineCounts.Count, count.LinesProcessed);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // The app is stopping: the datasource stays pending, so the next start seeds it.
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Datasource '{Name}': Failed to seed fresh-install positions; sources start at 0 (dedup absorbs any overlap)",
                            ds.Name);
                    }
                }
            }

            // Reached and not seeded (no log folder, no logs yet, positions already saved, or a failed
            // count): nothing on disk is skipped, so a later reset or import reads it from line 1.
            try
            {
                _stateService.RemoveLogSeedPending(ds.Name);
            }
            catch (Exception ex)
            {
                // Removed in memory; only a restart before the next save brings it back.
                _logger.LogWarning(ex, "Failed to save the seed state of datasource '{Name}'", ds.Name);
            }
        }

        _logger.LogInformation("LiveLogMonitorService started - monitoring {Count} datasource(s) for new entries as live ingest", datasources.Count);

        await Task.CompletedTask;
    }

    protected override async Task ExecuteWorkAsync(CancellationToken stoppingToken)
    {
        // Monitor each datasource for access.log changes
        var datasources = _datasourceService.GetDatasources();
        foreach (var ds in datasources)
        {
            if (!ds.Enabled) continue;
            await ProcessDatasourceAsync(ds, stoppingToken);
        }
    }

    private static string WatermarkKey(string datasourceName, string stem) => $"{datasourceName}::{stem}";

    /// <summary>
    /// Missing-source handling: when a datasource directory holds NO access-log sources at
    /// all, warn once (then backoff-throttled), naming the path and the *.log files that ARE
    /// present; persist the warning for the UI. Clears (with an info line) when a source
    /// reopens. Returns true when sources are present.
    /// </summary>
    internal bool CheckDatasourceSources(ResolvedDatasource datasource)
    {
        datasource.RefreshLogSources();

        if (datasource.LogFilePaths.Count > 0)
        {
            // Clear the persisted warning too when it survived a restart (the source may
            // have reopened while the manager was down; the in-memory set alone cannot
            // know that).
            var hadPersistedWarning =
                _stateService.GetLogIngestDiagnostics(datasource.Name)?.MissingSourcesMessage != null;
            if (_missingSourcesWarned.Remove(datasource.Name) || hadPersistedWarning)
            {
                _lastMissingSourcesWarnTime.Remove(datasource.Name);
                _stateService.SetLogMissingSourcesWarning(datasource.Name, null);
                _logger.LogInformation("Datasource '{Name}': Log source(s) now exist. Resuming live monitoring.", datasource.Name);
            }
            return true;
        }

        var now = DateTime.UtcNow;
        var lastWarn = _lastMissingSourcesWarnTime.GetValueOrDefault(datasource.Name, DateTime.MinValue);
        if (now - lastWarn >= _missingSourcesWarnInterval)
        {
            string[] otherLogFiles;
            try
            {
                otherLogFiles = Directory.GetFiles(datasource.LogPath, "*.log", SearchOption.TopDirectoryOnly)
                    .Select(f => Path.GetFileName(f)!)
                    .ToArray();
            }
            catch
            {
                otherLogFiles = Array.Empty<string>();
            }

            var found = otherLogFiles.Length > 0
                ? $"found only: {string.Join(", ", otherLogFiles)}"
                : "no .log files present";
            var message =
                $"No access-log source found in '{datasource.LogPath}' ({found}). " +
                "Expected access.log or per-service files like steam-access.log.";

            _logger.LogWarning("Datasource '{Name}': {Message}", datasource.Name, message);
            _lastMissingSourcesWarnTime[datasource.Name] = now;
            _missingSourcesWarned.Add(datasource.Name);
            _stateService.SetLogMissingSourcesWarning(datasource.Name, message);
        }

        return false;
    }

    private async Task ProcessDatasourceAsync(ResolvedDatasource datasource, CancellationToken cancellationToken)
    {
        // Skip if already processing
        if (_isProcessing)
        {
            return;
        }

        // The listing waits no longer than the log mount answers, so a stalled mount ends the run.
        if (!await LogMount.AskAsync(() => CheckDatasourceSources(datasource), datasource.LogPath, cancellationToken))
        {
            return;
        }

        // Check if we should skip this datasource due to permission error backoff
        if (_consecutivePermissionErrors.TryGetValue(datasource.Name, out var errorCount) && errorCount > 0)
        {
            // Exponential backoff: skip for 2^(errorCount-1) seconds, capped at 60 seconds
            var backoffSeconds = Math.Min(Math.Pow(2, errorCount - 1), 60);
            var lastErrorTime = _lastPermissionErrorLogTime.GetValueOrDefault(datasource.Name, DateTime.MinValue);
            if ((DateTime.UtcNow - lastErrorTime).TotalSeconds < backoffSeconds)
            {
                return; // Still in backoff period
            }
        }

        try
        {
            // Per-source watermark check (fast: one FileInfo per current source file).
            // A shrunken current file means a rename rotation happened: its whole new
            // content is pending. Growth on ANY source triggers one processing pass.
            long sizeIncrease = 0;
            // The sizes are read in one wait on the log mount.
            var currentSizes = await LogMount.AskAsync(
                () => datasource.LogFilePaths.ToDictionary(
                    filePath => WatermarkKey(datasource.Name, Path.GetFileName(filePath)),
                    filePath => new FileInfo(filePath).Length),
                datasource.LogPath,
                cancellationToken);
            foreach (var (key, currentFileSize) in currentSizes)
            {
                var lastFileSize = _lastFileSizes.GetValueOrDefault(key, 0);
                sizeIncrease += currentFileSize >= lastFileSize
                    ? currentFileSize - lastFileSize
                    : currentFileSize;
            }

            // Two triggers, whichever fires first (the standard size-or-time flush pair):
            // the size threshold keeps busy periods batched, and the time flush stops a
            // sub-threshold trickle from sitting un-ingested until 10 KB of traffic
            // accumulates - on a quiet cache that wait was unbounded, and it is why a few
            // log lines could take arbitrarily long to reach the database. The flush window
            // must exceed nginx's own access_log buffering (lancache ships buffer=128k
            // flush=5s, so a line can sit inside nginx up to 5s); anything shorter burns
            // ingest runs racing a buffer that has not flushed yet.
            var now = DateTime.UtcNow;
            var timeSinceLastProcess = SecondsSinceLastProcess(_lastProcessTime, datasource.Name, now);
            var trickleFlushDue = sizeIncrease > 0
                && timeSinceLastProcess >= MaxSecondsBeforeTrickleFlush;
            if (sizeIncrease >= _minFileSizeIncrease || trickleFlushDue)
            {
                // Rate limiting: Don't process if we just processed recently
                if (timeSinceLastProcess < _minSecondsBetweenProcessing)
                {
                    return;
                }

                // Check if manual processing is already running
                if (_rustLogProcessorService.IsProcessing)
                {
                    _logger.LogDebug("Manual processing is already running, skipping live update for '{Name}'", datasource.Name);
                    return;
                }

                // Only another log processing run conflicts; other jobs' log steps take turns with a pass at the log file lock.
                var conflict = await _conflictChecker.CheckForLogPassAsync(CancellationToken.None);
                if (conflict != null)
                {
                    _logger.LogDebug(
                        "Active {ActiveType} operation holds the heavy-op slot, skipping live update for '{Name}'",
                        conflict.ActiveOperationType, datasource.Name);
                    return;
                }

                // Start processing
                _isProcessing = true;

                try
                {
                    // Start the Rust processor as live ingest. Per-stem offsets come from the
                    // positions file the processor service writes from persisted checkpoints.
                    var success = await _rustLogProcessorService.StartProcessingAsync(
                        datasource.LogPath,
                        liveIngest: true,
                        datasourceName: datasource.Name);

                    if (success)
                    {
                        // Update per-source watermarks after successful processing
                        foreach (var (key, size) in currentSizes)
                        {
                            _lastFileSizes[key] = size;
                        }
                    }
                    else
                    {
                        _logger.LogWarning("Live processing for datasource '{Name}' did not complete successfully, will retry on next interval", datasource.Name);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error during live log processing for datasource '{Name}'", datasource.Name);
                }
                finally
                {
                    // The minimum gap and trickle window count from the end of the previous pass,
                    // so a pass slower than the trickle window is not followed by another at once.
                    _lastProcessTime[datasource.Name] = DateTime.UtcNow;
                    _isProcessing = false;
                }
            }

            // If we got here without exception, the datasource is accessible - reset error tracking
            if (_consecutivePermissionErrors.TryGetValue(datasource.Name, out var prevErrors) && prevErrors > 0)
            {
                _logger.LogInformation("Datasource '{Name}': Log file permissions restored, resuming normal monitoring", datasource.Name);
                _consecutivePermissionErrors[datasource.Name] = 0;
            }
        }
        catch (UnauthorizedAccessException)
        {
            _isProcessing = false;

            // Track consecutive permission errors for this datasource
            _consecutivePermissionErrors.TryGetValue(datasource.Name, out var currentErrors);
            _consecutivePermissionErrors[datasource.Name] = currentErrors + 1;

            // Throttle logging: warn on first error, then once per minute
            var lastLogTime = _lastPermissionErrorLogTime.GetValueOrDefault(datasource.Name, DateTime.MinValue);
            var timeSinceLastLog = (DateTime.UtcNow - lastLogTime).TotalSeconds;

            if (currentErrors == 0 || timeSinceLastLog >= 60)
            {
                _logger.LogWarning(
                    "Datasource '{Name}': Permission denied reading log file. Check PUID/PGID settings. " +
                    "Backing off (consecutive errors: {ErrorCount})",
                    datasource.Name, currentErrors + 1);
                _lastPermissionErrorLogTime[datasource.Name] = DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error checking log file size for datasource '{Name}'", datasource.Name);
            _isProcessing = false;
        }
    }

    internal static double SecondsSinceLastProcess(
        IReadOnlyDictionary<string, DateTime> lastProcessTimes,
        string datasourceName,
        DateTime now)
    {
        var lastProcessTime = lastProcessTimes.TryGetValue(datasourceName, out var recorded)
            ? recorded
            : DateTime.MinValue;
        return (now - lastProcessTime).TotalSeconds;
    }
}
