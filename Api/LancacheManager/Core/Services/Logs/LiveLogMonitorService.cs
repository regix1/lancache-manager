// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Globalization;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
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
    private readonly ISignalRNotificationService _notifications;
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
    private readonly HashSet<string> _seedMountStallWarned = new(StringComparer.OrdinalIgnoreCase);
    // A seed that could not read the logs is tried again at DueAt, not on the next tick, so it does not take the
    // Rows log lock again at once. After a stalled log mount the tick reports that stall until then; Stall is null
    // when the mount answered and a log could not be read.
    private readonly Dictionary<string, (DateTime DueAt, ServiceUnavailableException? Stall)> _seedRetries = new(StringComparer.OrdinalIgnoreCase);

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
        OperationStateService operationStateService,
        ISignalRNotificationService notifications)
        : base(logger, configuration)
    {
        _rustLogProcessorService = rustLogProcessorService;
        _stateService = stateService;
        _datasourceService = datasourceService;
        _conflictChecker = conflictChecker;
        _rustProcessHelper = rustProcessHelper;
        _operationStateService = operationStateService;
        _notifications = notifications;
    }

    protected override async Task OnStartupAsync(CancellationToken cancellationToken)
    {
        // Wait for setup to complete so datasources are configured
        await _stateService.WaitForSetupCompletedAsync(cancellationToken);

        var datasources = _datasourceService.GetDatasources();

        if (datasources.Count == 0)
        {
            _logger.LogWarning("No datasources configured, LiveLogMonitorService will not monitor any log files");
            // Datasources are read once per start, so a later start seeds the first one from this moment.
            try
            {
                _stateService.StoreFirstStartTime();
            }
            catch (Exception ex)
            {
                // Nothing was stored; the next start stores its own time.
                _logger.LogWarning(ex, "Failed to save the time of the first start");
            }
            return;
        }

        // The install's first start lists the datasources it seeds; no later start lists them again, so a
        // restart never undoes a reset to the beginning made after the first start. A datasource that only a
        // later search of the folders finds is added then.
        try
        {
            _stateService.StartLogSeed(
                _stateService.HasProcessedLogs() && !_stateService.IsLogSeedListOpen()
                    ? Array.Empty<string>()
                    : datasources.Select(ds => ds.Name),
                _datasourceService.DatasourcesSearched);
        }
        catch (Exception ex)
        {
            // Nothing was stored; each tick asks again before it touches a datasource.
            _logger.LogWarning(ex, "Failed to save the datasources still to seed");
        }

        bool heldLogLock = false;
        try
        {
            // Initialize per-source watermarks for each datasource
            foreach (ResolvedDatasource ds in datasources)
            {
                (bool datasourceHeldLogLock, _) = await InitializeDatasourceAsync(ds, cancellationToken);
                if (datasourceHeldLogLock)
                {
                    heldLogLock = true;
                }
            }
        }
        finally
        {
            if (heldLogLock && !cancellationToken.IsCancellationRequested)
            {
                await _notifications.NotifyAllAsync(SignalREvents.ServiceCountsChanged);
            }
        }

        _logger.LogInformation("LiveLogMonitorService started - monitoring {Count} datasource(s) for new entries as live ingest", datasources.Count);

        await Task.CompletedTask;
    }

    private void WarnMountStallOnce(string datasourceName, ServiceUnavailableException ex)
    {
        if (_seedMountStallWarned.Add(datasourceName))
        {
            _logger.LogWarning(
                ex,
                "Datasource '{Name}': Log mount did not answer; skipping until the mount answers",
                datasourceName);
        }
    }

    private async Task<(bool HeldLogLock, ServiceUnavailableException? MountStall)> InitializeDatasourceAsync(
        ResolvedDatasource ds,
        CancellationToken cancellationToken)
    {
        // Validate log directory exists before monitoring. The folder check, the listing and the sizes are one
        // read of the log mount, which waits no longer than the mount answers. Null: no log directory.
        List<(string FilePath, long Size)>? measuredSizes;
        try
        {
            measuredSizes = await LogMount.AskAsync<List<(string FilePath, long Size)>?>(() =>
            {
                IReadOnlyList<string>? listed = ds.RefreshLogSources();
                if (!LogFolderExists(ds.LogPath))
                {
                    return null;
                }

                if (listed is null && _stateService.IsLogStartUnset(ds.Name))
                {
                    // The folder answers again by now, but the stems the failed listing left can miss a source.
                    throw new IOException($"The log files in '{ds.LogPath}' could not be listed");
                }
                if (ds.LogSourceStems.Count == 0 && _stateService.IsLogSeedPending(ds.Name))
                {
                    // Bare-metal logs sit in this child, and the refresh answers "no logs" for one it may not list.
                    _ = LogFolderExists(Path.Combine(ds.LogPath, "http"));
                }
                var sizes = new List<(string FilePath, long Size)>();
                foreach (string filePath in ds.LogFilePaths)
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
            }, ds.LogPath, cancellationToken);
        }
        catch (ServiceUnavailableException ex)
        {
            // Log mount did not answer in time: leave the datasource pending so the monitor loop seeds it
            // once the mount answers rather than importing existing log history from line 0.
            WarnMountStallOnce(ds.Name, ex);
            return (false, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder is there but its files are unknown: leave the datasource pending, as for a stalled mount.
            _logger.LogWarning(
                ex,
                "Datasource '{Name}': The log folder '{LogPath}' could not be read; live import waits until it can. Check PUID/PGID settings",
                ds.Name,
                ds.LogPath);
            _seedRetries[ds.Name] = (DateTime.UtcNow + ErrorRetryDelay, null);
            return (false, null);
        }

        _seedMountStallWarned.Remove(ds.Name);
        bool heldLogLock = false;
        if (measuredSizes is null)
        {
            _logger.LogWarning("Datasource '{Name}': Log directory does not exist at '{LogPath}', skipping monitoring for this datasource", ds.Name, ds.LogPath);
            if (_stateService.IsLogStartUnset(ds.Name))
            {
                // The folder can come back with the old log in it, so the datasource waits for its start position.
                _seedRetries[ds.Name] = (DateTime.UtcNow + ErrorRetryDelay, null);
                return (false, null);
            }
        }
        else
        {
            // -1 makes the first tick run one pass from the stored position, which reads the lines written
            // while the app was stopped. A datasource without a start position keeps the real sizes: a pass
            // for it would read the old log from line 1.
            bool startUnset = _stateService.IsLogStartUnset(ds.Name);
            foreach ((string filePath, long size) in measuredSizes)
            {
                _lastFileSizes[WatermarkKey(ds.Name, Path.GetFileName(filePath))] = startUnset ? size : -1;
                _logger.LogInformation("Datasource '{Name}': Initial {Stem} size: {Size:N0} bytes",
                    ds.Name, Path.GetFileName(filePath), size);
            }

            // Only a datasource still pending from the install's first start is seeded from the stored
            // start moment onward. Seeding covers EVERY source stem (access.log AND per-service files),
            // series-wide, starting at the first complete record at or after that moment (or the end
            // when none exists).
            // Stem set, not current-file list: a source caught between rename and reopen
            // (rotations only on disk) still needs its series seeded to EOF.
            if (_stateService.IsLogStartUnset(ds.Name) && ds.LogSourceStems.Count > 0)
            {
                try
                {
                    // Saves the start moment when the first start could not. Before the lock, because a log removal
                    // can hold it until the app stops, and the next start would then save a later moment.
                    _stateService.StartLogSeed([ds.Name]);
                    // Held through the count and the writes, so a log delete or reset cannot land
                    // between them and be overwritten with the old file's line counts.
                    await using LogFileLock logLock = await _operationStateService.LockLogFilesAsync(
                        null,
                        OperationType.LogProcessing,
                        LogFileLockKind.Rows,
                        cancellationToken);
                    heldLogLock = true;
                    // Asked again under the lock: a "Process" pass for this datasource can hold the logs
                    // first and save its own end positions, and a reset to the beginning settles the
                    // datasource; a count taken after either would skip lines it kept.
                    if (_stateService.IsLogStartUnset(ds.Name))
                    {
                        // Bound a silent seed count child so it cannot hold the Rows log lock indefinitely.
                        RustProcessHelper.ChildSilenceLimit.Value = RustProcessHelper.LogCountSilenceLimit;
                        DateTime sinceUtc = _stateService.GetSeedPendingSinceUtc()!.Value;
                        LogLineCountResult count = await _rustProcessHelper.CountLogLinesAsync(
                            ds.LogPath,
                            sinceUtc: sinceUtc,
                            cancellationToken: cancellationToken);
                        if (count.UnreadableSources.Count > 0)
                        {
                            throw new IOException(
                                $"The current log file of {string.Join(", ", count.UnreadableSources)} could not be read");
                        }
                        var positions = new Dictionary<string, long>();
                        var stemsToImport = new List<string>();
                        long pendingLines = 0;
                        foreach ((string stem, long totalLines) in count.SourceLineCounts)
                        {
                            long linesSince = Math.Clamp(count.SourceLinesSince.GetValueOrDefault(stem, 0), 0, Math.Max(0, totalLines));
                            long startPosition = totalLines - linesSince;
                            // An empty series gets no key: the importer reads a missing key as 0, and a
                            // stored 0 would read as a missing series once its empty file is gone.
                            if (startPosition > 0)
                            {
                                positions[stem] = startPosition;
                            }
                            if (linesSince > 0)
                            {
                                stemsToImport.Add(stem);
                                pendingLines += linesSince;
                            }
                            else
                            {
                                _logger.LogInformation(
                                    "Datasource '{Name}': Source '{Source}' has no readable record at or after {SinceUtc}; starting at end of file",
                                    ds.Name, stem, sinceUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                            }
                        }
                        // A log counted again can have a resume record from before its rewrite.
                        _rustLogProcessorService.ClearResume(ds.Name);
                        _stateService.SetLogSourcePositions(ds.Name, positions);
                        _stateService.SetLogTotalLines(ds.Name, count.LinesProcessed);
                        // Remember -1 so the next tick sees growth even when rotation left the current
                        // file at 0 bytes; a successful import overwrites it with the current size.
                        foreach (string stem in stemsToImport)
                        {
                            _lastFileSizes[WatermarkKey(ds.Name, stem)] = -1;
                        }
                        if (pendingLines > 0)
                        {
                            _logger.LogInformation(
                                "Datasource '{Name}': Fresh install - initialized {SourceCount} source position(s) ({LineCount} lines total, {PendingLines} line(s) since {SinceUtc})",
                                ds.Name,
                                count.SourceLineCounts.Count,
                                count.LinesProcessed,
                                pendingLines,
                                sinceUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            _logger.LogInformation(
                                "Datasource '{Name}': Fresh install - initialized {SourceCount} source position(s) to end of file ({LineCount} lines total)",
                                ds.Name, count.SourceLineCounts.Count, count.LinesProcessed);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // The app is stopping: the datasource stays pending, so the next start seeds it.
                    throw;
                }
                catch (ServiceUnavailableException ex)
                {
                    // The log mount stalled while counting lines: keep the datasource pending so the
                    // monitor loop retries the seed once the mount answers.
                    WarnMountStallOnce(ds.Name, ex);
                    _seedRetries[ds.Name] = (DateTime.UtcNow + ErrorRetryDelay, ex);
                    return (heldLogLock, ex);
                }
                catch (Exception ex)
                {
                    // Lines that could not be counted are not 0 lines: starting at 0 would import the whole old
                    // log. The datasource stays pending and is counted again after the retry delay.
                    _logger.LogWarning(ex,
                        "Datasource '{Name}': Failed to seed fresh-install positions; live import waits until the logs can be counted. Check PUID/PGID settings",
                        ds.Name);
                    _seedRetries[ds.Name] = (DateTime.UtcNow + ErrorRetryDelay, null);
                    return (heldLogLock, null);
                }
            }
        }

        // Reached and not seeded (a folder with no logs yet, or positions already saved): nothing on
        // disk is skipped, so a later reset or import reads it from line 1.
        try
        {
            _stateService.RemoveLogSeedPending(ds.Name);
        }
        catch (Exception ex)
        {
            // The datasource is still pending; the next tick reads it again.
            _logger.LogWarning(ex, "Failed to save the seed state of datasource '{Name}'", ds.Name);
        }

        return (heldLogLock, null);
    }

    /// <summary>
    /// Whether the folder is there. A folder the app may not enter or list throws, where Directory.Exists answers
    /// false as for a missing one, so the old lines in it are not taken for new ones later.
    /// </summary>
    private static bool LogFolderExists(string path)
    {
        try
        {
            _ = Directory.GetFiles(path);
            return true;
        }
        // Linux throws the same exception when something that is not a folder is there.
        catch (DirectoryNotFoundException) when (!Path.Exists(path))
        {
            return false;
        }
    }

    protected override async Task ExecuteWorkAsync(CancellationToken cancellationToken)
    {
        // Monitor each datasource for access.log changes
        IReadOnlyList<ResolvedDatasource> datasources = _datasourceService.GetDatasources();
        if (datasources.Count > 0 && (!_stateService.HasProcessedLogs() || _stateService.IsLogSeedListOpen()))
        {
            _stateService.StartLogSeed(datasources.Select(ds => ds.Name), _datasourceService.DatasourcesSearched);
        }
        ServiceUnavailableException? mountStall = null;
        bool anyAnswered = false;
        foreach (ResolvedDatasource ds in datasources)
        {
            if (!ds.Enabled) continue;
            ServiceUnavailableException? stall = await ProcessDatasourceAsync(ds, cancellationToken);
            if (stall is not null)
            {
                mountStall ??= stall;
            }
            else
            {
                anyAnswered = true;
            }
        }

        if (!anyAnswered && mountStall is not null)
        {
            throw mountStall;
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

    private async Task<ServiceUnavailableException?> ProcessDatasourceAsync(ResolvedDatasource datasource, CancellationToken cancellationToken)
    {
        // Skip if already processing
        if (_isProcessing)
        {
            return null;
        }

        // Complete any fresh-install seed deferred by a slow or unreadable log before live ingest reads from 0.
        bool seedPending = _stateService.IsLogSeedPending(datasource.Name);
        if (seedPending)
        {
            if (_seedRetries.TryGetValue(datasource.Name, out (DateTime DueAt, ServiceUnavailableException? Stall) seedRetry)
                && DateTime.UtcNow < seedRetry.DueAt)
            {
                if (seedRetry.Stall is not null)
                {
                    return seedRetry.Stall;
                }
            }
            else
            {
                (bool heldLogLock, ServiceUnavailableException? seedStall) =
                    await InitializeDatasourceAsync(datasource, cancellationToken);
                if (heldLogLock && !cancellationToken.IsCancellationRequested)
                {
                    await _notifications.NotifyAllAsync(SignalREvents.ServiceCountsChanged);
                }
                seedPending = _stateService.IsLogSeedPending(datasource.Name);
                if (seedStall is not null || !seedPending)
                {
                    return seedStall;
                }
            }
        }

        // The listing waits no longer than the log mount answers, so a stalled mount skips only this datasource.
        bool hasSources;
        try
        {
            hasSources = await LogMount.AskAsync(() => CheckDatasourceSources(datasource), datasource.LogPath, cancellationToken);
        }
        catch (ServiceUnavailableException ex)
        {
            WarnMountStallOnce(datasource.Name, ex);
            return ex;
        }

        _seedMountStallWarned.Remove(datasource.Name);
        if (!hasSources)
        {
            return null;
        }

        // Check if we should skip this datasource due to permission error backoff
        if (_consecutivePermissionErrors.TryGetValue(datasource.Name, out var errorCount) && errorCount > 0)
        {
            // Exponential backoff: skip for 2^(errorCount-1) seconds, capped at 60 seconds
            var backoffSeconds = Math.Min(Math.Pow(2, errorCount - 1), 60);
            var lastErrorTime = _lastPermissionErrorLogTime.GetValueOrDefault(datasource.Name, DateTime.MinValue);
            if ((DateTime.UtcNow - lastErrorTime).TotalSeconds < backoffSeconds)
            {
                return null; // Still in backoff period
            }
        }

        try
        {
            // Per-source watermark check (fast: one FileInfo per current source file).
            // A shrunken current file means a rename rotation happened: its whole new
            // content is pending. Growth on ANY source triggers one processing pass.
            long sizeIncrease = 0;
            // The sizes are read in one wait on the log mount; a stalled mount skips only this datasource, as the listing does.
            Dictionary<string, long> currentSizes;
            try
            {
                currentSizes = await LogMount.AskAsync(
                    () => datasource.LogFilePaths.ToDictionary(
                        filePath => WatermarkKey(datasource.Name, Path.GetFileName(filePath)),
                        filePath => new FileInfo(filePath).Length),
                    datasource.LogPath,
                    cancellationToken);
            }
            catch (ServiceUnavailableException ex)
            {
                WarnMountStallOnce(datasource.Name, ex);
                return ex;
            }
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
            // A datasource still to seed has no start position yet, so it only gets the source and permission checks.
            if (!seedPending && (sizeIncrease >= _minFileSizeIncrease || trickleFlushDue))
            {
                // Rate limiting: Don't process if we just processed recently
                if (timeSinceLastProcess < _minSecondsBetweenProcessing)
                {
                    return null;
                }

                // Check if manual processing is already running
                if (_rustLogProcessorService.IsProcessing)
                {
                    _logger.LogDebug("Manual processing is already running, skipping live update for '{Name}'", datasource.Name);
                    return null;
                }

                // Only another log processing run conflicts; other jobs' log steps take turns with a pass at the log file lock.
                OperationConflictResponse? conflict = await _conflictChecker.CheckForLogPassAsync(cancellationToken);
                if (conflict != null)
                {
                    _logger.LogDebug(
                        "Active {ActiveType} operation holds the heavy-op slot, skipping live update for '{Name}'",
                        conflict.ActiveOperationType, datasource.Name);
                    return null;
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
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Error checking log file size for datasource '{Name}'", datasource.Name);
            _isProcessing = false;
        }

        return null;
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
