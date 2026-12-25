using System.Runtime.ExceptionServices;
using LancacheManager.Hubs;
using LancacheManager.Models;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Controllers;

/// <summary>
/// RESTful controller for log processing and management
/// Handles log position updates, processing operations, and service log removal
/// </summary>
[ApiController]
[Route("api/logs")]
[Authorize(Policy = "AccountHolder")]
public class LogsController : ControllerBase
{
    private readonly RustLogProcessorService _rustLogProcessorService;
    private readonly RustLogRemovalService _rustLogRemovalService;
    private readonly ILogger<LogsController> _logger;
    private readonly IPathResolver _pathResolver;
    private readonly RustProcessHelper _rustProcessHelper;
    private readonly DatasourceService _datasourceService;
    private readonly StateService _stateRepository;
    private readonly NginxLogRotationService _nginxLogRotationService;
    private readonly IOperationConflictChecker _conflictChecker;
    private readonly IOperationWaitlist _operationQueue;
    private readonly OperationStateService _operationStateService;
    private readonly CacheManagementService _cacheManagementService;
    private readonly ISignalRNotificationService _notifications;

    public LogsController(
        RustLogProcessorService rustLogProcessorService,
        RustLogRemovalService rustLogRemovalService,
        ILogger<LogsController> logger,
        IPathResolver pathResolver,
        RustProcessHelper rustProcessHelper,
        DatasourceService datasourceService,
        StateService stateRepository,
        NginxLogRotationService nginxLogRotationService,
        IOperationConflictChecker conflictChecker,
        IOperationWaitlist operationQueue,
        OperationStateService operationStateService,
        CacheManagementService cacheManagementService,
        ISignalRNotificationService notifications)
    {
        _rustLogProcessorService = rustLogProcessorService;
        _rustLogRemovalService = rustLogRemovalService;
        _logger = logger;
        _pathResolver = pathResolver;
        _rustProcessHelper = rustProcessHelper;
        _datasourceService = datasourceService;
        _stateRepository = stateRepository;
        _nginxLogRotationService = nginxLogRotationService;
        _conflictChecker = conflictChecker;
        _operationQueue = operationQueue;
        _operationStateService = operationStateService;
        _cacheManagementService = cacheManagementService;
        _notifications = notifications;
    }

    /// <summary>
    /// Returns the resolved logs directory path and whether it currently exists on disk.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(LogInfoResponse), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<LogInfoResponse>> GetLogInfo(CancellationToken cancellationToken)
    {
        var logsPath = _pathResolver.GetLogsDirectory();
        return Ok(new LogInfoResponse
        {
            Path = logsPath,
            Exists = await LogMount.AskAsync(() => Directory.Exists(logsPath), logsPath, cancellationToken)
        });
    }

    /// <summary>
    /// Gets log entry counts by service, aggregated from all datasources.
    /// </summary>
    [HttpGet("service-counts")]
    [ProducesResponseType(typeof(Dictionary<string, ulong>), StatusCodes.Status200OK)]
    public async Task<ActionResult<Dictionary<string, ulong>>> GetServiceCountsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<ResolvedDatasource> datasources = _datasourceService.GetDatasources();
        Dictionary<string, ServiceLogCounts?>? countsByDatasource =
            await _cacheManagementService.TryGetServiceLogCountsByDatasourceAsync(datasources, cancellationToken);
        if (countsByDatasource == null)
        {
            throw new ServiceUnavailableException(
                "Log counts are queued while another log operation is running. Try again once it finishes.")
            {
                StageKey = "errors.logs.countQueued"
            };
        }

        var aggregatedCounts = new Dictionary<string, ulong>();

        foreach (ResolvedDatasource ds in datasources)
        {
            // A total that leaves out a datasource or a log it could not count would read as complete.
            ServiceLogCounts? counts = countsByDatasource.TryGetValue(ds.Name, out ServiceLogCounts? dsCounts)
                ? dsCounts
                : null;
            if (counts is not { UnreadableLogs.Count: 0 })
            {
                throw CacheManagementService.LogCountFailed(ds.Name);
            }

            foreach (KeyValuePair<string, long> kvp in counts.Counts)
            {
                ulong value = kvp.Value > 0 ? (ulong)kvp.Value : 0UL;
                if (aggregatedCounts.ContainsKey(kvp.Key))
                    aggregatedCounts[kvp.Key] += value;
                else
                    aggregatedCounts[kvp.Key] = value;
            }
        }

        return Ok(aggregatedCounts);
    }

    /// <summary>
    /// Gets log entry counts by service, grouped by datasource.
    /// </summary>
    [HttpGet("service-counts/by-datasource")]
    [ProducesResponseType(typeof(List<DatasourceServiceCountsResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<DatasourceServiceCountsResponse>>> GetServiceCountsByDatasourceAsync(
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ResolvedDatasource> datasources = _datasourceService.GetDatasources();
        Dictionary<string, ServiceLogCounts?>? countsByDatasource =
            await _cacheManagementService.TryGetServiceLogCountsByDatasourceAsync(datasources, cancellationToken);
        var result = new List<DatasourceServiceCountsResponse>();

        if (countsByDatasource == null)
        {
            foreach (ResolvedDatasource ds in datasources)
            {
                result.Add(new DatasourceServiceCountsResponse
                {
                    Datasource = ds.Name,
                    LogsPath = ds.LogPath,
                    LogsWritable = ds.LogsWritable,
                    LogsDiskFull = ds.LogsWriteAccess == DirectoryWriteAccess.DiskFull,
                    Enabled = ds.Enabled,
                    CountFailed = false,
                    CountQueued = true,
                    ServiceCounts = new Dictionary<string, ulong>(),
                    UnreadableLogs = []
                });
            }

            return Ok(result);
        }

        // Asked only of mounts that answered the count, side by side so several stalled mounts
        // cost one limit instead of stacking.
        DirectoryWriteAccess?[] writeAccesses = await Task.WhenAll(datasources.Select(async ds =>
        {
            ServiceLogCounts? counts = countsByDatasource.TryGetValue(ds.Name, out ServiceLogCounts? dsCounts)
                ? dsCounts
                : null;
            if (counts == null)
            {
                return (DirectoryWriteAccess?)null;
            }

            try
            {
                return (DirectoryWriteAccess?)await LogMount.AskAsync(
                    () => PathResolverBase.ProbeWriteAccess(_pathResolver, ds.LogPath),
                    ds.LogPath,
                    cancellationToken);
            }
            catch (ServiceUnavailableException error)
            {
                _logger.LogWarning("Log directory for datasource '{Name}' did not answer: {Error}", ds.Name, error.Message);
                return null;
            }
        }));

        foreach ((ResolvedDatasource ds, DirectoryWriteAccess? writeAccess) in datasources.Zip(writeAccesses))
        {
            ServiceLogCounts? counts = countsByDatasource.TryGetValue(ds.Name, out ServiceLogCounts? dsCounts)
                ? dsCounts
                : null;
            Dictionary<string, ulong> serviceCounts = counts != null
                ? counts.Counts.ToDictionary(kvp => kvp.Key, kvp => kvp.Value > 0 ? (ulong)kvp.Value : 0UL)
                : new Dictionary<string, ulong>();

            result.Add(new DatasourceServiceCountsResponse
            {
                Datasource = ds.Name,
                LogsPath = ds.LogPath,
                LogsWritable = writeAccess == DirectoryWriteAccess.Writable,
                LogsDiskFull = writeAccess == DirectoryWriteAccess.DiskFull,
                Enabled = ds.Enabled,
                CountFailed = writeAccess == null,
                CountQueued = false,
                ServiceCounts = serviceCounts,
                UnreadableLogs = counts != null ? counts.UnreadableLogs : []
            });
        }

        return Ok(result);
    }

    /// <summary>
    /// Runs a call on the log mount through <see cref="LogMount.AskAsync{T}(Func{T}, string, CancellationToken)"/>: on a stalled mount the page
    /// read answers with false (the directory as missing) instead of waiting.
    /// </summary>
    private async Task<bool> AskLogMountAsync(Func<bool> check, string path, CancellationToken cancellationToken)
    {
        try
        {
            return await LogMount.AskAsync(check, path, cancellationToken);
        }
        catch (ServiceUnavailableException)
        {
            _logger.LogWarning(
                "Log directory {Path} did not answer within {Seconds:0} s",
                path,
                LogMount.AnswerLimit.TotalSeconds);
            return false;
        }
    }

    /// <summary>
    /// Updates the log position, resetting to the beginning or end.
    /// </summary>
    /// <remarks>
    /// PATCH is the proper method for partial updates. Request body: { "position": 0 } to reset
    /// to beginning, { "position": null } to reset to end.
    /// </remarks>
    [HttpPatch("position")]
    [ProducesResponseType(typeof(LogPositionResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ResetLogPositionAsync(
        [FromBody] UpdateLogPositionRequest? request)
    {
        return await ResetPositionCoreAsync(
            datasourceName: null,
            requestedPosition: request?.Position);
    }

    /// <summary>
    /// Gets log positions for all datasources.
    /// </summary>
    /// <remarks>
    /// Returns, per datasource, the current read position, total line count, and the ingest
    /// diagnostic counters (unparsed lines, encoding errors, missing sources) from the last run.
    /// </remarks>
    [HttpGet("positions")]
    [ProducesResponseType(typeof(List<DatasourceLogPositionResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetLogPositionsAsync(
        CancellationToken cancellationToken = default)
    {
        // Set inside this action, so only its first-run line counts see the limit.
        RustProcessHelper.ChildSilenceLimit.Value = RustProcessHelper.LogCountSilenceLimit;
        // One wait budget for the whole request (mount listings plus any first-run lock wait and count)
        // keeps the response inside the browser's 15 s abort regardless of datasource count.
        using var countBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        countBudget.CancelAfter(LogMount.AnswerLimit);
        IReadOnlyList<ResolvedDatasource> datasources = _datasourceService.GetDatasources();
        var positions = new List<DatasourceLogPositionResponse>();

        // The listing reads the log mount; on a stalled one the row keeps the sources listed last time. The
        // listings wait side by side, so stalled datasources cost one mount limit between them.
        bool[] listed = await Task.WhenAll(datasources.Select(ds => AskLogMountAsync(
            () =>
            {
                ds.RefreshLogSources();
                return true;
            },
            ds.LogPath,
            cancellationToken)));

        bool storedFirstRunTotal = false;
        foreach ((ResolvedDatasource ds, bool listingAnswered) in datasources.Zip(listed))
        {
            long position = _stateRepository.GetLogPosition(ds.Name);

            // Use saved totalLines from Rust processor (avoids recounting). On the first run,
            // count under the log Read lock and save conditionally when still 0/0 so concurrent
            // log writes or deletes cannot race the save. A mount that did not answer the listing
            // or a request whose budget ran out reports TotalLinesUnknown instead of a confirmed 0.
            long totalLines = _stateRepository.GetLogTotalLines(ds.Name);
            bool totalLinesUnknown = false;
            if (totalLines == 0 && position == 0)
            {
                if (!listingAnswered || countBudget.IsCancellationRequested)
                {
                    totalLinesUnknown = true;
                }
                else
                {
                    try
                    {
                        await using LogFileLock? logReadLock = ds.Enabled
                            ? await _operationStateService.LockLogFilesAsync(
                                operationId: null,
                                OperationType.LogProcessing,
                                LogFileLockKind.Read,
                                countBudget.Token)
                            : null;

                        if (ds.Enabled)
                        {
                            position = _stateRepository.GetLogPosition(ds.Name);
                            totalLines = _stateRepository.GetLogTotalLines(ds.Name);
                        }

                        if (totalLines == 0 && position == 0)
                        {
                            LogLineCountResult countResult = await _rustProcessHelper.CountLogLinesAsync(
                                ds.LogPath,
                                cancellationToken: countBudget.Token);
                            long countedLines = countResult.LinesProcessed;

                            if (countResult.UnreadableSources.Count > 0)
                            {
                                // An unread log counts 0 lines, so the count is short by an unknown number.
                                totalLinesUnknown = true;
                            }
                            else if (ds.Enabled && countedLines > 0)
                            {
                                string datasourceName = ds.Name;
                                bool savedTotal = false;
                                try
                                {
                                    _stateRepository.UpdateState(state =>
                                    {
                                        long currentPosition = state.LogProcessing.DatasourcePositions.TryGetValue(datasourceName, out long dsPos)
                                            ? dsPos
                                            : datasourceName == "default"
                                                ? state.LogProcessing.Position
                                                : 0;
                                        long currentTotal = state.LogProcessing.DatasourceTotalLines.TryGetValue(datasourceName, out long dsTotal)
                                            ? dsTotal
                                            : 0;
                                        if (currentPosition == 0 && currentTotal == 0)
                                        {
                                            state.LogProcessing.DatasourceTotalLines[datasourceName] = countedLines;
                                            state.LogProcessing.LastUpdated = DateTime.UtcNow;
                                            savedTotal = true;
                                        }
                                    });
                                    if (savedTotal)
                                    {
                                        storedFirstRunTotal = true;
                                    }
                                    position = _stateRepository.GetLogPosition(datasourceName);
                                    totalLines = _stateRepository.GetLogTotalLines(datasourceName);
                                }
                                catch (ServiceUnavailableException ex)
                                {
                                    // The lines were counted, so the read still answers them; nothing was saved, so the
                                    // next read counts again.
                                    _logger.LogWarning(ex, "Failed to save the first-run line count of datasource '{Name}'", datasourceName);
                                    totalLines = countedLines;
                                }
                            }
                            else
                            {
                                totalLines = countedLines;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        position = _stateRepository.GetLogPosition(ds.Name);
                        totalLines = _stateRepository.GetLogTotalLines(ds.Name);
                        totalLinesUnknown = totalLines == 0 && position == 0;
                    }
                    catch (RustProcessException ex)
                    {
                        // One datasource that cannot be counted leaves the rows of the others readable.
                        _logger.LogWarning(ex, "Failed to count the log lines of datasource '{Name}'", ds.Name);
                        totalLinesUnknown = true;
                    }
                }
            }

            var diagnostics = _stateRepository.GetLogIngestDiagnostics(ds.Name);
            var sourcePositions = _stateRepository.GetLogSourcePositions(ds.Name);

            positions.Add(new DatasourceLogPositionResponse
            {
                Datasource = ds.Name,
                Position = position,
                TotalLines = totalLines,
                TotalLinesUnknown = totalLinesUnknown,
                LogPath = ds.LogPath,
                Enabled = ds.Enabled,
                Layout = ds.Layout,
                SourceCount = ds.LogSourceStems.Count,
                SourcePositions = sourcePositions,
                UnparsedLines = diagnostics?.UnparsedLines ?? 0,
                HintlessHttpDetailedLines = diagnostics?.HintlessHttpDetailedLines ?? 0,
                InvalidEncodingLines = diagnostics?.InvalidEncodingLines ?? 0,
                SkippedFallbackLines = diagnostics?.SkippedFallbackLines ?? 0,
                IncompleteFinalRecords = diagnostics?.IncompleteFinalRecords ?? 0,
                FilesWithErrors = diagnostics?.FilesWithErrors ?? new List<string>(),
                LastRunTerminalStatus = diagnostics?.TerminalStatus ?? string.Empty,
                MissingSourcesMessage = diagnostics?.MissingSourcesMessage
            });
        }

        if (storedFirstRunTotal)
        {
            await _notifications.NotifyAllAsync(SignalREvents.ServiceCountsChanged);
        }

        return Ok(positions);
    }

    /// <summary>
    /// Resets the log position for a specific datasource.
    /// </summary>
    /// <remarks>
    /// Same beginning/end semantics as the all-datasources variant, scoped to one datasource.
    /// Returns 404 if the datasource name is not configured.
    /// </remarks>
    [HttpPatch("position/{datasourceName}")]
    [ProducesResponseType(typeof(LogPositionResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ResetDatasourceLogPositionAsync(
        string datasourceName,
        [FromBody] UpdateLogPositionRequest? request)
    {
        var datasource = _datasourceService.GetDatasource(datasourceName);
        if (datasource == null)
        {
            return NotFound(ApiResponse.NotFound($"Datasource '{datasourceName}'"));
        }

        datasourceName = datasource.Name;

        return await ResetPositionCoreAsync(
            datasourceName,
            request?.Position);
    }

    /// <summary>
    /// Starts processing logs from the current position for all datasources.
    /// </summary>
    /// <remarks>
    /// POST is acceptable here since this starts an asynchronous operation. Uses the position
    /// set by the PUT /api/logs/position endpoint (top or bottom).
    /// </remarks>
    [HttpPost("process")]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> ProcessAllLogsAsync()
    {
        // The queue checks and starts under one lock, so a log run never starts beside a cache clear,
        // database reset, history upgrade or another log run, in either order. A busy start parks
        // (visible waiting card); a refused one fails at once with its key.
        var queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.LogProcessing, ConflictScope.Bulk(), "Log Processing",
            () => _rustLogProcessorService.StartAllInBackgroundAsync(), OperationRequestKey.Plain,
            reportRefusal: false, notice: null, target: null);
        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        _logger.LogInformation("Started log processing for all datasources (Operation: {OperationId})", queueResponse.OperationId);

        return Accepted(new OperationResponse
        {
            OperationId = queueResponse.OperationId,
            Message = "Log processing started for all datasources",
            Status = OperationStatus.Running
        });
    }

    /// <summary>
    /// Starts processing logs for a specific datasource.
    /// </summary>
    /// <remarks>
    /// Uses the position saved for this datasource. Returns 404 if the datasource name is not
    /// configured; conflicting requests are parked in the wait queue rather than rejected.
    /// </remarks>
    [HttpPost("process/{datasourceName}")]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(OperationResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> ProcessDatasourceLogsAsync(string datasourceName)
    {
        var datasource = _datasourceService.GetDatasource(datasourceName);
        if (datasource == null)
        {
            return NotFound(ApiResponse.NotFound($"Datasource '{datasourceName}'"));
        }

        datasourceName = datasource.Name;

        // The queue checks and starts under one lock, so a log run never starts beside a cache clear,
        // database reset, history upgrade or another log run, in either order. A busy start parks
        // (visible waiting card); a refused one fails at once with its key.
        var queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.LogProcessing, ConflictScope.Bulk(), $"Log Processing ({datasourceName})",
            () => _rustLogProcessorService.StartInBackgroundAsync(datasource.LogPath, datasourceName: datasourceName),
            OperationRequestKey.Plain, reportRefusal: false, notice: null, target: datasourceName);
        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        _logger.LogInformation("Started log processing for datasource '{Name}' (Operation: {OperationId})", datasourceName, queueResponse.OperationId);
        return Accepted(new OperationResponse
        {
            OperationId = queueResponse.OperationId,
            Message = $"Log processing started for '{datasourceName}'",
            Status = OperationStatus.Running
        });
    }

    /// <summary>
    /// Gets the log processing status.
    /// </summary>
    /// <remarks>
    /// A snapshot of the current or most recent run's progress, for clients that poll instead
    /// of relying on the SignalR processing-progress events.
    /// </remarks>
    [HttpGet("process/status")]
    [ProducesResponseType(typeof(LogProcessingStatusResponse), StatusCodes.Status200OK)]
    public ActionResult<LogProcessingStatusResponse> GetProcessingStatus()
    {
        var status = _rustLogProcessorService.GetStatus();
        return Ok(status);
    }

    /// <summary>
    /// Whether a log position reset is in flight on the server, including while it waits for a log step.
    /// </summary>
    [HttpGet("reset-running")]
    [ProducesResponseType(typeof(LogResetRunningResponse), StatusCodes.Status200OK)]
    public ActionResult<LogResetRunningResponse> GetLogResetRunning()
    {
        return Ok(new LogResetRunningResponse { Running = _operationStateService.IsLogResetRunning });
    }

    /// <summary>
    /// Shared position-reset logic for both the all-datasources and single-datasource PATCH endpoints.
    /// When <paramref name="datasourceName"/> is null, operates across all datasources.
    /// If <paramref name="requestedPosition"/> is 0, resets to beginning; otherwise resets to end of file.
    /// </summary>
    private async Task<IActionResult> ResetPositionCoreAsync(
        string? datasourceName,
        long? requestedPosition)
    {
        var isSingleDatasource = datasourceName != null;
        _operationStateService.EnsureNoUnmappedRemovalRunning();

        // Taken before the wait for a step, so two resets released by one step never both report
        // done with the later one overwriting the first. One reset runs at a time across every
        // datasource, and the refusal names that reset, not log processing.
        if (!_operationStateService.TryBeginLogReset())
        {
            return Conflict(new ErrorResponse
            {
                Error = "Another log position reset is running. Try again once it finishes.",
                StageKey = "errors.logs.resetRunning"
            });
        }

        bool logLockTaken = false;
        try
        {
            // A pass waiting at the log lock during a step already holds IsProcessing, so wait for
            // the step first; the refusal below then answers only for a pass that is really reading.
            await _operationStateService.WaitForLogStepAsync(active: false, CancellationToken.None);

            // A reset while a processor is running would be silently undone when that run's
            // terminal checkpoint persists its snapshotted positions; make the user stop (or
            // wait out) processing first instead of returning a success that does not stick.
            if (_rustLogProcessorService.IsProcessing)
            {
                return Conflict(ProcessingActive());
            }

            // Position == 0 -> reset to beginning. This remains state-only and deliberately does not
            // launch the Rust line counter.
            if (requestedPosition == 0)
            {
                // Lowering stored positions must not interleave with an import or another job's step.
                await using (await _operationStateService.LockLogFilesAsync(
                    null,
                    OperationType.LogProcessing,
                    LogFileLockKind.Rows,
                    CancellationToken.None,
                    personLogAction: true))
                {
                    logLockTaken = true;
                    if (isSingleDatasource)
                    {
                        await _rustLogProcessorService.ResetLogPosition(datasourceName!);
                        _logger.LogInformation("Datasource '{Name}': Log position reset to beginning", datasourceName);
                    }
                    else
                    {
                        await _rustLogProcessorService.ResetLogPosition();
                        _logger.LogInformation("Log position reset to beginning for all datasources");
                    }
                }

                return Ok(new LogPositionResponse
                {
                    Message = isSingleDatasource
                        ? $"Log position reset to beginning for '{datasourceName}'"
                        : "Log position reset to beginning",
                    Position = 0
                });
            }

            var conflict = await _conflictChecker.CheckForLogPassAsync(CancellationToken.None);
            if (conflict != null)
            {
                // Only another log processing run conflicts here, and this request does not wait on the queue.
                return Conflict(ProcessingActive());
            }

            // The Rows lock keeps live passes and position reductions out while reset-to-end counts
            // and writes; the hidden LogProcessing run starts only after the lock is held so live
            // passes keep running while the reset waits behind a count.
            await using LogFileLock logLock = await _operationStateService.LockLogFilesAsync(
                null,
                OperationType.LogProcessing,
                LogFileLockKind.Rows,
                CancellationToken.None,
                personLogAction: true);
            logLockTaken = true;

            Guid resetRunId = _rustLogProcessorService.BeginResetToEndRun();
            try
            {
                IEnumerable<ResolvedDatasource> datasources = isSingleDatasource
                    ? new[] { _datasourceService.GetDatasource(datasourceName!)! }
                    : _datasourceService.GetDatasources();

                // Every datasource is counted before any position is written, so a count that fails
                // on a later datasource leaves the earlier ones where they were.
                // Bound silent line counts while the Rows lock and hidden run are held.
                RustProcessHelper.ChildSilenceLimit.Value = RustProcessHelper.LogCountSilenceLimit;
                var counts = new List<(ResolvedDatasource Datasource, LogLineCountResult Count, IReadOnlyList<string> Stems)>();
                foreach (var ds in datasources)
                {
                    // Counting can take seconds on large or compressed logs. The Rows lock prevents a
                    // live pass from ingesting the lines being skipped and a purge from lowering positions
                    // before this older count writes them.
                    LogLineCountResult count;
                    try
                    {
                        count = await _rustProcessHelper.CountLogLinesAsync(ds.LogPath);
                    }
                    catch (RustProcessException ex)
                    {
                        _logger.LogWarning(ex, "Failed to count the log lines of datasource '{Name}'", ds.Name);
                        throw CacheManagementService.LogCountFailed(ds.Name);
                    }
                    if (count.UnreadableSources.Count > 0)
                    {
                        // An unread log counts 0 lines, which would set its start to the beginning.
                        throw CacheManagementService.LogCountFailed(ds.Name);
                    }
                    // Listed here, still before any position is written, so a mount that stops
                    // answering or cannot be read ends the request with every datasource where it was.
                    counts.Add((ds, count, await RustLogProcessorService.ListLogSourcesAsync(ds, CancellationToken.None)));
                }

                long totalLines = 0;
                foreach (var (ds, countResult, foundStems) in counts)
                {
                    var lineCount = countResult.LinesProcessed;

                    _rustLogProcessorService.ClearResume(ds.Name);
                    // A series saved before and missing now keeps its position, including one stored
                    // at 0, so a removal still sees that the series is missing.
                    var positions = RustLogProcessorService.MissingSeriesPositions(
                        _stateRepository.GetLogSourcePositions(ds.Name), foundStems);
                    foreach (var (stem, lines) in countResult.SourceLineCounts)
                    {
                        // An empty series gets no key: the importer reads a missing key as 0, and a
                        // stored 0 would read as a missing series once its empty file is gone.
                        if (lines > 0)
                        {
                            positions[stem] = lines;
                        }
                    }
                    _stateRepository.SetLogSourcePositions(ds.Name, positions);
                    _stateRepository.SetLogPosition(ds.Name, lineCount);
                    _stateRepository.SetLogTotalLines(ds.Name, lineCount);
                    totalLines += lineCount;

                    if (lineCount > 0)
                        _logger.LogInformation("Datasource '{Name}': Log position set to end (line {LineCount})", ds.Name, lineCount);
                    else
                        _logger.LogInformation("Datasource '{Name}': No log files found, position set to 0", ds.Name);
                }

                if (!isSingleDatasource)
                    _logger.LogInformation("Log position reset to end for all datasources (total lines: {TotalLines})", totalLines);

                return Ok(new LogPositionResponse
                {
                    Message = isSingleDatasource
                        ? $"Log position reset to end of file for '{datasourceName}'"
                        : "Log position reset to end of file",
                    Position = totalLines
                });
            }
            finally
            {
                _rustLogProcessorService.EndResetToEndRun(resetRunId);
            }
        }
        finally
        {
            _operationStateService.EndLogReset();
            if (logLockTaken)
            {
                await _notifications.NotifyAllAsync(SignalREvents.ServiceCountsChanged);
            }
        }
    }

    /// <summary>
    /// Removes logs for a specific service from a specific datasource.
    /// </summary>
    /// <remarks>
    /// Deletes the matching log entries for the service via the Rust removal worker.
    /// Conflicting requests for the same service are parked in the wait queue rather than
    /// rejected.
    /// </remarks>
    [HttpDelete("datasources/{datasourceName}/services/{service}")]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(LogRemovalStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> RemoveServiceLogsFromDatasourceAsync(string datasourceName, string service)
    {
        if (string.IsNullOrWhiteSpace(service))
        {
            return BadRequest(ApiResponse.Invalid("Service name is required"));
        }

        var datasource = _datasourceService.GetDatasource(datasourceName);
        if (datasource == null)
        {
            return NotFound(ApiResponse.NotFound($"Datasource '{datasourceName}'"));
        }

        datasourceName = datasource.Name;

        var logsAccess = datasource.LogsWriteAccess;
        if (logsAccess != DirectoryWriteAccess.Writable)
        {
            return BadRequest(LogsReadOnly(datasourceName, logsAccess));
        }

        // Refused, not parked, like the other log actions during an unmapped removal. One that
        // passes here before the removal starts waits for the cache lock the removal holds.
        _operationStateService.EnsureNoUnmappedRemovalRunning();

        // Wait-queue model: the queue checks and starts under one lock, so two requests sent
        // together cannot both start; a conflicting one is parked (visible waiting card), never 409'd.
        // A start that finds a removal already running parks and is retried; a refused start fails at once with its key.
        Task<Guid?> StartDatasourceLogRemovalAsync() =>
            _rustLogRemovalService.StartRemovalForDatasourceInBackgroundAsync(service, datasourceName);

        var queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.LogRemoval, ConflictScope.Service(service),
            $"Log Removal ({service} @ {datasourceName})", StartDatasourceLogRemovalAsync,
            new LogRemovalRequestKey(datasourceName), reportRefusal: false, notice: null, target: service);
        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        _logger.LogInformation(
            "Started log removal for service: {Service} in datasource: {Datasource} (Operation: {OperationId})",
            service, datasourceName, queueResponse.OperationId);

        return Accepted(new LogRemovalStartResponse
        {
            Message = $"Started log removal for service: {service} from datasource: {datasourceName}",
            Service = service,
            OperationId = queueResponse.OperationId,
            Status = OperationStatus.Running
        });
    }

    /// <summary>
    /// Deletes a datasource's current log files.
    /// </summary>
    /// <remarks>
    /// Deletes the datasource's access.log, or every per-service log series with its rotations,
    /// and keeps the read position of any older log file left on disk.
    /// </remarks>
    [HttpDelete("datasources/{datasourceName}/file")]
    [ProducesResponseType(typeof(LogFileDeleteResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> DeleteLogFileAsync(
        string datasourceName)
    {
        var datasource = _datasourceService.GetDatasource(datasourceName);
        if (datasource == null)
        {
            return NotFound(ApiResponse.NotFound($"Datasource '{datasourceName}'"));
        }

        datasourceName = datasource.Name;

        // A delete needs no free space and is how a full logs disk gets space back, so only a denial refuses it.
        var logsAccess = datasource.LogsWriteAccess;
        if (!ResolvedDatasource.FilesRemovable(logsAccess == DirectoryWriteAccess.Writable, logsAccess))
        {
            return BadRequest(LogsReadOnly(datasourceName, logsAccess));
        }

        // The listing can move LogPath, so access.log is looked for in the directory it lists.
        bool accessLogExists;
        try
        {
            accessLogExists = await LogMount.AskAsync(
                () =>
                {
                    datasource.RefreshLogSources();
                    return FilePresence.IsThere(Path.Combine(datasource.LogPath, "access.log"));
                },
                datasource.LogPath,
                CancellationToken.None);
        }
        catch (UnauthorizedAccessException)
        {
            // The folder's rights changed after the last write probe, so its stored access still reads as writable.
            return BadRequest(LogsReadOnly(datasourceName, DirectoryWriteAccess.OwnershipOrModeDenied));
        }

        // A monolithic-only datasource keeps the original single-file delete. When
        // per-service sources exist (bare-metal / mixed layouts), the whole source SET is
        // the log file: Rust deletes every source series (rotations included) and every
        // stem checkpoint clears below.
        var hasPerServiceSources = datasource.LogSourceStems.Any(LogSourceLayout.IsPerServiceStem);
        var accessLogPath = Path.Combine(datasource.LogPath, "access.log");
        var deleteTarget = hasPerServiceSources ? datasource.LogPath : accessLogPath;
        if (!hasPerServiceSources && !accessLogExists)
        {
            return NotFound(new NotFoundResponse
            {
                Error = $"Log file not found: {accessLogPath}",
                StageKey = "errors.logs.fileNotFound",
                Context = new Dictionary<string, object?> { ["path"] = accessLogPath }
            });
        }
        _operationStateService.EnsureNoUnmappedRemovalRunning();
        // Held through the position update, so no import reads the files this deletes and no other
        // step rewrites them; the reopen check is prepared after this, against the files as they are now.
        LogFileLock logLock = await _operationStateService.LockLogFilesAsync(
            null,
            OperationType.LogProcessing,
            LogFileLockKind.Rewrite,
            CancellationToken.None,
            personLogAction: true);
        bool invalidateServiceCounts = false;
        LogFileDeletionResult? deletion = null;
        ExceptionDispatchInfo? deleteFailure = null;
        bool chosenFileKept = false;
        bool positionsNotSaved = false;
        bool totalLinesNotSaved = false;
        LogRotationResult reopen = default!;
        try
        {
            await using (logLock)
            {
        // Listed after the lock: a logrotate run during the wait renames and removes files.
        var logFiles = await LogMount.AskAsync(
            () =>
            {
                var listed = NginxLogRotationService.GetAffectedLogPaths(datasource);
                // The delete proves no writer holds a file before it removes it, and a file this app cannot
                // open cannot be checked, so the delete is refused with that file's name rather than removing
                // it unchecked.
                foreach (var path in hasPerServiceSources ? listed : new[] { accessLogPath })
                {
                    if (NginxWriterProbe.IsOpenRefused(path))
                    {
                        throw new ConflictException(
                            $"This app cannot open the log file {path}, so it cannot check that nothing is writing to it. Nothing was deleted.")
                        {
                            StageKey = "errors.logs.fileUnreadable",
                            Context = new Dictionary<string, object?> { ["path"] = path }
                        };
                    }
                }
                return listed;
            },
            datasource.LogPath,
            CancellationToken.None);
        var affectedPaths = hasPerServiceSources ? logFiles : new[] { accessLogPath };
        // The delete removes only files it proved no other program writes to. When that proof cannot be
        // made (logrotate compressing or copying a log, a file logrotate moved or replaced with one this app
        // cannot open during the check, or an nginx writer this app cannot confirm), nothing is deleted and
        // the reason is shown.
        NginxReopenCheck prepared;
        try
        {
            prepared = await _nginxLogRotationService.PrepareReopenCheckAsync(
                new[] { datasource },
                affectedPaths,
                expectsPublication: false);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            throw new ConflictException(
                $"The delete could not check that no other program is writing to the log files. Nothing was deleted. {error.Message}")
            {
                StageKey = "errors.logs.writerCheckFailed",
                Context = new Dictionary<string, object?> { ["reason"] = error.Message }
            };
        }
        await using var reopenCheck = prepared;

        // logrotate moved or replaced a chosen file since the check was prepared, moved it between the check's
        // existence test and its identity read, or left a file this app cannot open: the delete is refused
        // before anything is deleted, with the reason. A mount that does not answer ends the delete with
        // its reason, still before anything is deleted.
        async Task RefuseIfFilesChanged()
        {
            try
            {
                await LogMount.AskAsync(
                    () =>
                    {
                        _nginxLogRotationService.ValidateReopenCheck(reopenCheck);
                        return true;
                    },
                    datasource.LogPath,
                    CancellationToken.None);
            }
            catch (Exception changed) when (changed is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                throw new ConflictException(
                    $"The log files changed while the delete was getting ready. Nothing was deleted. {changed.Message}")
                {
                    StageKey = "errors.logs.filesChanged",
                    Context = new Dictionary<string, object?> { ["reason"] = changed.Message }
                };
            }
        }

        await RefuseIfFilesChanged();
        var positions = _stateRepository.GetLogSourcePositions(datasourceName);
        if (positions.Count == 0 && _stateRepository.GetLogPosition(datasourceName) is > 0 and var legacyPosition)
        {
            // The importer reads a datasource that has only a legacy total as that many lines of access.log.
            positions[LogSourceLayout.MonolithicStem] = legacyPosition;
        }

        // Counted before anything is deleted, so a count that fails leaves every file and position as
        // it was. Each file is remembered by identity and length: after the delete, a file that is gone,
        // or a current file nginx re-created on a reopen, holds none of the lines read before.
        var filesBefore = await LogMount.AskAsync(
            () =>
            {
                var remembered = new Dictionary<string, (NginxFileIdentity Identity, long Length)>();
                foreach (var path in logFiles)
                {
                    try
                    {
                        var identity = NginxWriterProbe.ReadIdentity(path);
                        remembered[path] = (identity, new FileInfo(path).Length);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        // Removed by logrotate since the listing, or a file this app cannot open. Neither is
                        // remembered, so neither counts as surviving, which lowers its series' position: rows
                        // the importer already has are skipped, and lines skipped on purpose in that file are
                        // read again.
                    }
                }
                return remembered;
            },
            datasource.LogPath,
            CancellationToken.None);
        // Bound the pre-delete count while the Rewrite lock is held, then clear the limit so the
        // delete child below cannot be stopped mid-delete.
        LogLineCountResult counted;
        RustProcessHelper.ChildSilenceLimit.Value = RustProcessHelper.LogCountSilenceLimit;
        try
        {
            counted = await _rustProcessHelper.CountLogLinesAsync(
                datasource.LogPath,
                RustLogProcessorService.ResumePath(_pathResolver, datasourceName));
        }
        catch (RustProcessException ex)
        {
            _logger.LogWarning(ex, "Failed to count the log lines of datasource '{Name}'", datasourceName);
            throw CacheManagementService.LogCountFailed(datasourceName);
        }
        finally
        {
            RustProcessHelper.ChildSilenceLimit.Value = null;
        }
        // Checked again after the count: a logrotate run during a long count moves the files the user
        // chose, and the delete must not remove the new file nginx opened in their place.
        await RefuseIfFilesChanged();

        invalidateServiceCounts = true;
        try
        {
            // The delete cannot be undone, so once the logs are held it runs to the end.
            deletion = await _rustProcessHelper.DeleteLogFileAsync(deleteTarget, CancellationToken.None);
        }
        catch (Exception error)
        {
            deleteFailure = ExceptionDispatchInfo.Capture(error);
        }

        try
        {
            // A position counts the lines of a series, oldest file first, that were imported or skipped
            // on purpose (the fresh-install seed, "Reset position to end"); skipped lines have no rows.
            // A series whose current file is still the same file lost nothing to this delete and keeps
            // its position. Any other series keeps the read lines still in its surviving files, less the
            // read lines the importer's resume record shows logrotate removed since the last import.
            // Written after the delete: a kill (power loss, an out-of-memory kill, or a container stop
            // that outlasts its grace period) between the first unlink and this write, or a state file
            // that cannot be written followed by a restart, leaves the old position on a series that lost
            // its current file, so the next import skips that many lines, less its older files' lines, of
            // the new file.
            // A remembered file survives, wherever logrotate moved it, when a file with its identity is on
            // disk and is at least as long as before: nginx only appends, so a file it still writes keeps
            // its identity and grows, and a new file that took a deleted file's inode starts shorter. A file
            // that is gone, replaced under its name, or shorter than before loses its read lines. Limits,
            // each needing logrotate to run during the delete: a copytruncate copy that takes the inode of
            // the rotation logrotate dropped, and is at least as long, keeps that rotation's lines; a
            // rotation compressed during the delete loses them.
            HashSet<(NginxFileIdentity Identity, long Length)> identitiesNow;
            try
            {
                // No request token: the delete already ran, so its positions are written whatever the
                // request does.
                identitiesNow = await LogMount.AskAsync(
                    () =>
                    {
                        var found = new HashSet<(NginxFileIdentity Identity, long Length)>();
                        foreach (var path in NginxLogRotationService.GetAffectedLogPaths(datasource))
                        {
                            try
                            {
                                var identity = NginxWriterProbe.ReadIdentity(path);
                                found.Add((identity, new FileInfo(path).Length));
                            }
                            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                            {
                                // Removed between the listing and this read, or a file this app cannot open
                                // and so never remembered above.
                            }
                        }
                        return found;
                    },
                    datasource.LogPath,
                    CancellationToken.None);
            }
            catch (ServiceUnavailableException error)
            {
                // A mount that stops answering after the delete counts no file as surviving, as a file this
                // app cannot read does above: read lines are read again, and rows the importer has are skipped.
                _logger.LogWarning(
                    "Log directory for datasource '{Datasource}' did not answer after the delete: {Error}",
                    datasourceName,
                    error.Message);
                identitiesNow = new HashSet<(NginxFileIdentity Identity, long Length)>();
            }
            var surviving = filesBefore
                .Where(pair => identitiesNow.Any(now =>
                    now.Identity == pair.Value.Identity && now.Length >= pair.Value.Length))
                .Select(pair => pair.Key)
                .ToList();
            // logrotate can move the chosen access.log after the last check and before the unlink by path,
            // which then removes the new file nginx opened in its place.
            chosenFileKept = !hasPerServiceSources && surviving.Contains(Path.GetFullPath(accessLogPath));
            if (surviving.Count < filesBefore.Count)
            {
                long LinesIn(string path) => counted.FileLineCounts.GetValueOrDefault(Path.GetFileName(path));
                foreach (var stem in positions.Keys.ToList())
                {
                    if (surviving.Contains(Path.GetFullPath(Path.Combine(datasource.LogPath, stem))))
                    {
                        continue;
                    }
                    var read = positions[stem];
                    if (counted.StaleReadRecords.TryGetValue(stem, out var stale) && stale.Position == read)
                    {
                        read -= stale.Records;
                    }
                    var keptLines = Math.Min(
                        read,
                        surviving
                            .Where(path => LogSourceLayout.LogicalStem(Path.GetFileName(path)) == stem)
                            .Sum(LinesIn));
                    // No read lines remain. Dropping the key clears the series: a reset stores 0
                    // to keep a series, so a delete must not leave that same 0 behind.
                    if (keptLines > 0)
                    {
                        positions[stem] = keptLines;
                    }
                    else
                    {
                        positions.Remove(stem);
                    }
                }
                // The log files are already deleted; a state-file save failure is reported as a warning
                // rather than failing the request with "your change was not saved". Each write is caught on
                // its own so the warning names the one that failed.
                try
                {
                    _stateRepository.SetLogSourcePositions(datasourceName, positions);
                }
                catch (ServiceUnavailableException ex)
                {
                    positionsNotSaved = true;
                    _logger.LogWarning(
                        ex,
                        "Log file(s) deleted for datasource '{Datasource}', but updated log positions could not be saved",
                        datasourceName);
                }
                try
                {
                    _stateRepository.SetLogTotalLines(datasourceName, surviving.Sum(LinesIn));
                }
                catch (ServiceUnavailableException ex)
                {
                    totalLinesNotSaved = true;
                    _logger.LogWarning(
                        ex,
                        "Log file(s) deleted for datasource '{Datasource}', but the updated log line total could not be saved",
                        datasourceName);
                }
            }
        }
        finally
        {
            if (deleteFailure != null)
            {
                try
                {
                    await _nginxLogRotationService.InvalidateReopenCheckAsync(
                        reopenCheck,
                        CancellationToken.None);
                }
                catch (Exception markerError)
                {
                    // The reopen and the count refresh below must still run: files may already be gone.
                    _logger.LogError(
                        markerError,
                        "Failed to mark the reopen check invalid after a failed log delete for datasource '{Datasource}'",
                        datasourceName);
                }
            }
            // Files may already be gone, so an aborted request or a failed position write must still
            // reopen nginx.
            reopen = await _nginxLogRotationService.CompleteReopenCheckAsync(
                reopenCheck,
                physicalChange: true,
                CancellationToken.None);
        }
            }
        }
        finally
        {
            // Broadcast after the Rewrite lock releases so count pages that saw Unknown while the lock
            // was held refresh immediately on both success and failure. When deletion ran, invalidate
            // the cached per-service counts before broadcasting.
            try
            {
                if (invalidateServiceCounts)
                {
                    await _cacheManagementService.InvalidateServiceCountsAsync();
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
                    "Failed to broadcast service counts change after log file delete for datasource '{Datasource}'",
                    datasourceName);
            }
        }

        if (deleteFailure != null)
        {
            if (!reopen.Success)
            {
                throw new AggregateException(
                    deleteFailure.SourceException,
                    new IOException(reopen.ErrorMessage!));
            }
            deleteFailure.Throw();
        }
        // Unsaved positions make the next import skip lines, so they are the ones named when both saves fail.
        var warningStageKey = positionsNotSaved
            ? "common.notifications.warnings.logFilePositionsNotSaved"
            : totalLinesNotSaved
                ? "common.notifications.warnings.logFileTotalLinesNotSaved"
                : null;
        if (chosenFileKept)
        {
            throw new ConflictException(
                "logrotate moved access.log while it was being deleted, so the new access.log nginx had just opened was deleted instead. The file you chose was kept as a rotated file.")
            {
                StageKey = "errors.logs.fileMovedDuringDelete",
                Context = warningStageKey is null
                    ? null
                    : new Dictionary<string, object?> { ["warningStageKey"] = warningStageKey }
            };
        }

        _logger.LogInformation(
            "Deleted log file(s) for datasource '{Datasource}': {Path} ({Size} bytes)",
            datasourceName,
            deleteTarget,
            deletion!.BytesDeleted);

        // The file is gone either way; a failed reopen or position save is named on an amber card rather than failing the request.
        return Ok(new LogFileDeleteResponse
        {
            Message = $"Log file deleted successfully for datasource '{datasourceName}'",
            ReopenError = reopen.Success ? null : reopen.ErrorMessage,
            WarningStageKey = warningStageKey
        });
    }

    /// <summary>
    /// Gets the status of a log removal operation.
    /// </summary>
    /// <remarks>
    /// A recovery endpoint for the active (or most recent) service log removal, used to rebuild
    /// the progress card on page reload instead of relying only on the SignalR events.
    /// </remarks>
    [HttpGet("remove/status")]
    [ProducesResponseType(typeof(LogRemovalStatusResponse), StatusCodes.Status200OK)]
    public ActionResult<LogRemovalStatusResponse> GetRemovalStatus()
    {
        var status = _rustLogRemovalService.GetRemovalStatus();
        return Ok(status);
    }

    private static ErrorResponse ProcessingActive() => new()
    {
        Error = "Log processing is currently running. Stop it or let it finish, then reset the position.",
        StageKey = "errors.logs.processingActive"
    };

    private static ErrorResponse LogsReadOnly(string datasourceName, DirectoryWriteAccess logsAccess) => logsAccess switch
    {
        // Rewriting a log writes a new file, which a full disk refuses; that needs space, not an ownership change.
        DirectoryWriteAccess.DiskFull => new ErrorResponse
        {
            Error = $"Cannot rewrite the logs of datasource '{datasourceName}': the logs directory has no free disk space. " +
                "Free some space, then try again; no ownership (PUID/PGID) change is needed.",
            StageKey = "errors.cache.diskFull"
        },
        // A missing folder needs its mount or path fixed, not a change to the mount's :ro flag.
        DirectoryWriteAccess.DirectoryMissing => new ErrorResponse
        {
            Error = $"Logs directory does not exist for datasource '{datasourceName}'",
            StageKey = "errors.logs.directoryMissing",
            Context = new Dictionary<string, object?> { ["datasource"] = datasourceName }
        },
        // Only an ownership or mode denial is fixed by matching PUID/PGID, and a folder the probe could not check is
        // named as unchecked; a read-only mount keeps the :ro text below.
        DirectoryWriteAccess.OwnershipOrModeDenied or DirectoryWriteAccess.Indeterminate => CacheRouteGuards.WriteRefusal(
            $"Cannot rewrite the logs of datasource '{datasourceName}': logs directory {CacheRouteGuards.FolderRefusal(logsAccess)}.",
            [logsAccess]),
        _ => new ErrorResponse
        {
            Error = $"Logs directory is read-only for datasource '{datasourceName}'",
            StageKey = "errors.logs.directoryReadOnly",
            Context = new Dictionary<string, object?> { ["datasource"] = datasourceName }
        }
    };
}
