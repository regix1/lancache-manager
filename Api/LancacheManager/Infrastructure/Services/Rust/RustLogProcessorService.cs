// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.ComponentModel;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Hubs;
using LancacheManager.Core.Interfaces;
using LancacheManager.Models;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using Microsoft.EntityFrameworkCore;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Service that spawns the Rust log processor and monitors its progress
/// </summary>
public class RustLogProcessorService
{
    private readonly ILogger<RustLogProcessorService> _logger;
    private readonly IPathResolver _pathResolver;
    private readonly ISignalRNotificationService _notifications;
    private readonly StateService _stateService;
    private readonly IServiceProvider _serviceProvider;
    private readonly RustProcessHelper _rustProcessHelper;
    private readonly DatasourceService _datasourceService;
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly TimeProvider _clock;

    // A child that reads new lines reports them at least every 5,000 records. One that unpacks archives
    // to find its place reports none, but it uses processor time. Two minutes without either is a stall.
    // A stopped pass saves nothing and the next pass reads those lines again.
    private static readonly TimeSpan _livePassStallWindow = TimeSpan.FromMinutes(2);
    private CancellationTokenSource? _cancellationTokenSource;
    private Guid? _currentOperationId;
    private string? _currentDatasourceName;
    private string? _currentProgressPath;
    private LogProcessingBatchState? _currentBatch;
    private Task? _progressMonitorTask;
    private readonly SemaphoreSlim _startLock = new(1, 1);

    // The image/banner pass that runs detached after each log pass can take many seconds, and
    // IsProcessing clears before it finishes, so the next tick would start another one and nothing
    // would bound how many are alive. A tick that loses this gate does no work and returns.
    private readonly SemaphoreSlim _postPassLock = new(1, 1);

    // The PrefillSessionService marking reset generation the stored cursors belong to. It starts at 0
    // like the generation, so a restart keeps the stored cursors.
    private long _markingResetGenerationSeen;

    internal Func<Task>? MarkingCursorWriting { get; set; }

    private long? _steamNamesDrainedAtMaxId;
    private (long MaxDownloadId, int Catalog, DateTime? CatalogSeenUtc)? _lastEpicImageScan;

    // An image task that loses _postPassLock does no image work. Keep the pending resolve across
    // tasks until one takes the lock and runs the Epic image scan.
    private int _epicRowsResolvedPending;

    // Each start's own registration signal. It flows into that start's background task only, so a
    // start that overlaps another, or the live ingest starting directly, cannot answer its caller.
    private readonly AsyncLocal<TaskCompletionSource<Guid>?> _operationRegisteredTcs = new();

    private readonly record struct LogProcessingTerminalMetrics(
        long EntriesProcessed,
        long LinesProcessed,
        double? Elapsed,
        string? Message,
        string? StageKey)
    {
        public string? Datasource { get; init; }
        public string? DatabaseError { get; init; }
        public RunWarning? FailureReason { get; init; }
    }

    public bool IsProcessing { get; private set; }
    public Guid? CurrentOperationId => _currentOperationId;

    public Task<Guid?> StartAllInBackgroundAsync()
    {
        var datasources = _datasourceService.GetDatasources();
        if (datasources.Count == 0)
        {
            _logger.LogWarning("No datasources configured for log processing");
            throw new ServiceUnavailableException("No datasources configured for log processing")
            {
                StageKey = "errors.logs.startFailed"
            };
        }

        return RunBackgroundAsync(
            RunAllDatasourcesAsync,
            "processing all datasources",
            new ServiceUnavailableException("Failed to start log processing") { StageKey = "errors.logs.startFailed" });
    }

    // The caller holds _startLock, so the run's id, cancellation source and busy flag are set as one step.
    private Guid BeginOperation()
    {
        _cancellationTokenSource = new CancellationTokenSource();
        Guid operationId = Guid.Empty;
        operationId = _operationTracker.RegisterOperation(
            OperationType.LogProcessing,
            "Log Processing",
            _cancellationTokenSource,
            // No terminal cleanup: a force stop ends the card while the batch may still be saving, so the busy
            // state is freed only by EndOperation at the end of the batch's own code.
            // The batch path is never live ingest, so the terminal SignalR emitter is always wired here.
            onTerminalEmit: BuildTerminalEmit(() => operationId),
            ownerCompletes: true);
        _currentOperationId = operationId;
        IsProcessing = true;
        _operationRegisteredTcs.Value?.TrySetResult(operationId);
        return operationId;
    }

    /// <summary>
    /// Keeps an interactive log pass visible to every conflict check until its own code ends. A force stop ends the
    /// card at once while the pass may still be saving; without this a second pass could start beside it.
    /// </summary>
    private IDisposable HoldLogRun(Guid operationId) =>
        _serviceProvider.GetRequiredService<IOperationConflictChecker>().HoldRun(
            OperationType.LogProcessing, [ConflictScope.Bulk()], () => operationId);

    private Func<OperationTerminalInfo, Task> BuildTerminalEmit(Func<Guid?> getOperationId)
    {
        return info =>
        {
            var operationId = getOperationId();
            OperationInfo? operation = operationId.HasValue
                ? _operationTracker.GetOperation(operationId.Value)
                : null;
            LogProcessingTerminalMetrics metrics = operation?.Metadata is LogProcessingTerminalMetrics current
                ? current : default;

            if (info.Canceled)
            {
                // Cancellation keeps the accepted counts without reusing a datasource's success text.
                return _notifications.NotifyAllAsync(
                    SignalREvents.LogProcessingComplete,
                    new LogProcessingComplete(
                        OperationId: operationId,
                        Success: false,
                        Status: OperationStatus.Canceled,
                        Message: "signalr.generic.canceled",
                        Canceled: true,
                        EntriesProcessed: metrics.EntriesProcessed,
                        LinesProcessed: metrics.LinesProcessed,
                        Elapsed: metrics.Elapsed,
                        StageKey: metrics.StageKey));
            }

            if (info.Success)
            {
                return _notifications.NotifyAllAsync(
                    SignalREvents.LogProcessingComplete,
                    new LogProcessingComplete(
                        OperationId: operationId,
                        Success: true,
                        Status: OperationStatus.Completed,
                        Message: metrics.Message ?? "Log processing completed successfully",
                        Canceled: false,
                        EntriesProcessed: metrics.EntriesProcessed,
                        LinesProcessed: metrics.LinesProcessed,
                        Elapsed: metrics.Elapsed,
                        StageKey: metrics.StageKey));
            }

            RunWarning? failureReason = operation?.FailureReason;
            return _notifications.NotifyAllAsync(
                SignalREvents.LogProcessingComplete,
                new LogProcessingComplete(
                    OperationId: operationId,
                    Success: false,
                    Status: OperationStatus.Failed,
                    // Every failed log processing run is completed with its reason key as the error: each ending
                    // in this class passes one, and the restart replay passes the key its record stored.
                    Message: info.Error!,
                    Canceled: false,
                    EntriesProcessed: metrics.EntriesProcessed,
                    LinesProcessed: metrics.LinesProcessed,
                    Elapsed: metrics.Elapsed,
                    StageKey: metrics.StageKey,
                    Context: failureReason is null ? null : new Dictionary<string, object?>(failureReason.Context),
                    Datasource: metrics.Datasource,
                    DatabaseError: metrics.DatabaseError));
        };
    }

    /// <summary>
    /// Frees the state a run installed, once its code has ended. A run frees the busy flag before it completes its
    /// operation, so the next run can hold the state by now; that one keeps it. The busy flag is freed last.
    /// </summary>
    private void EndOperation(Guid? ownerOperationId)
    {
        _startLock.Wait();
        try
        {
            if (!OwnsOperationState(_currentOperationId, ownerOperationId))
            {
                return;
            }

            _currentOperationId = null;
            _currentDatasourceName = null;
            _currentProgressPath = null;
            _currentBatch = null;
            _cancellationTokenSource?.Dispose();
            _cancellationTokenSource = null;
            IsProcessing = false;
        }
        finally
        {
            _startLock.Release();
        }
    }

    internal static double ScaleBatchProgress(LogProcessingBatchState? batch, double childPercent)
    {
        var boundedChildPercent = Math.Clamp(childPercent, 0, 100);
        if (batch is null)
        {
            return boundedChildPercent;
        }

        var scaled = ((batch.CompletedChildren + boundedChildPercent / 100) / batch.ChildCount) * 100;
        batch.PercentComplete = Math.Max(batch.PercentComplete, scaled);
        return batch.PercentComplete;
    }

    internal static void RecordBatchChild(
        LogProcessingBatchState batch,
        string datasourceName,
        bool succeeded,
        LogProcessingProgress? progress)
    {
        batch.EntriesProcessed += Math.Max(batch.CurrentEntriesProcessed, progress?.EntriesSaved ?? 0);
        batch.LinesProcessed += Math.Max(batch.CurrentLinesProcessed, progress?.LinesParsed ?? 0);
        batch.TotalLines += Math.Max(batch.CurrentTotalLines, progress?.TotalLines ?? 0);
        batch.BytesProcessed += Math.Max(batch.CurrentBytesProcessed, progress?.BytesProcessed ?? 0);
        batch.TotalBytes += Math.Max(batch.CurrentTotalBytes, progress?.TotalBytes ?? 0);
        batch.CurrentEntriesProcessed = 0;
        batch.CurrentLinesProcessed = 0;
        batch.CurrentTotalLines = 0;
        batch.CurrentBytesProcessed = 0;
        batch.CurrentTotalBytes = 0;
        batch.CompletedChildren++;
        batch.PercentComplete = Math.Max(
            batch.PercentComplete,
            batch.CompletedChildren * 100.0 / batch.ChildCount);

        if (!succeeded)
        {
            batch.FailedDatasourceNames.Add(datasourceName);
        }

        if (!succeeded && batch.FailedDatasourceName is null)
        {
            batch.FailedDatasourceName = datasourceName;
            batch.DatabaseError = progress?.DatabaseError;
        }
    }

    internal void CompleteBatchOperation(
        Guid operationId,
        LogProcessingBatchState batch,
        long entriesProcessed,
        long linesProcessed,
        bool canceled,
        bool batchFinished)
    {
        if (_operationTracker.GetOperation(operationId)?.Status.IsTerminal() == true)
        {
            return;
        }

        ReleaseProcessingState(operationId);

        if (canceled)
        {
            var metrics = new LogProcessingTerminalMetrics(
                entriesProcessed,
                linesProcessed,
                null,
                "signalr.generic.canceled",
                null);
            _operationTracker.CompleteOperation(
                operationId,
                false,
                "signalr.generic.canceled",
                canceled: true,
                onCompleting: operation => operation.Metadata = metrics);
            return;
        }

        if (batch.FailedDatasourceName is { } failedDatasourceName && !(batchFinished && EndedPartly(batch)))
        {
            var message = DatasourceFailureKey(batch);
            RunWarning? failureReason = batch.DatabaseError is null ? batch.FailureReason : null;
            var metrics = new LogProcessingTerminalMetrics(
                entriesProcessed,
                linesProcessed,
                null,
                message,
                null)
            {
                Datasource = failedDatasourceName,
                DatabaseError = batch.DatabaseError,
                FailureReason = failureReason
            };
            _operationTracker.CompleteOperation(
                operationId,
                false,
                message,
                onCompleting: operation =>
                {
                    operation.Metadata = metrics;
                    operation.FailedDatasource = failedDatasourceName;
                    operation.DatabaseError = batch.DatabaseError;
                    operation.FailureReason = failureReason;
                });
            return;
        }

        if (batchFinished)
        {
            var metrics = new LogProcessingTerminalMetrics(
                entriesProcessed,
                linesProcessed,
                null,
                "Log processing completed successfully",
                "signalr.logProcessing.complete");
            _operationTracker.CompleteOperation(
                operationId,
                true,
                onCompleting: operation => operation.Metadata = metrics);
            return;
        }

        var incompleteMetrics = new LogProcessingTerminalMetrics(
            entriesProcessed,
            linesProcessed,
            null,
            "signalr.logProcessing.failed",
            null);
        _operationTracker.CompleteOperation(
            operationId,
            false,
            "signalr.logProcessing.failed",
            onCompleting: operation => operation.Metadata = incompleteMetrics);
    }

    /// <summary>
    /// The warning a log processing run that skipped files with errors ends with: each file's name
    /// (the processor reports "path: reason") and the entries the other files saved.
    /// </summary>
    private static RunWarning SkippedLogFilesWarning(IEnumerable<string> filesWithErrors, long entriesSaved) =>
        new(
            "common.notifications.warnings.logFilesSkipped",
            new Dictionary<string, object?>
            {
                ["fileNames"] = string.Join(", ", filesWithErrors.Select(entry =>
                    Path.GetFileName(entry[..entry.IndexOf(": ", StringComparison.Ordinal)]))),
                ["entriesSaved"] = entriesSaved
            });

    private static RunWarning DatabaseErrorAfterSavingWarning(long entriesSaved, string error) =>
        new(
            "common.notifications.warnings.databaseErrorAfterSaving",
            new Dictionary<string, object?> { ["entriesSaved"] = entriesSaved, ["error"] = error });

    // A finished batch worked, with errors, when another datasource finished or the failed one saved
    // entries before it stopped; nothing done is a failure.
    private static bool EndedPartly(LogProcessingBatchState batch) =>
        batch.FailedDatasourceName is not null
        && (batch.CompletedChildren > batch.FailedDatasourceNames.Count || batch.EntriesProcessed > 0);

    private async Task<bool> RunAllDatasourcesAsync()
    {
        var datasources = _datasourceService.GetDatasources();
        if (datasources.Count == 0)
        {
            _logger.LogWarning("No datasources configured for log processing");
            return false;
        }

        // Same atomic gate the single-datasource path takes: without it the batch could
        // race a live-monitor start and overwrite the singleton's CTS/operation fields.
        Guid batchOperationId;
        CancellationToken batchToken;
        await _startLock.WaitAsync();
        try
        {
            if (IsProcessing)
            {
                _logger.LogWarning("Rust log processor is already running; batch start rejected");
                return false;
            }

            batchOperationId = BeginOperation();
            batchToken = _cancellationTokenSource!.Token;
        }
        finally
        {
            _startLock.Release();
        }

        // Disposed after the finally below runs EndOperation, so a pass waiting on this batch starts once its code ends.
        using var hold = HoldLogRun(batchOperationId);
        var batch = new LogProcessingBatchState
        {
            ChildCount = datasources.Count,
            StartUnsetDatasources = datasources
                .Select(datasource => datasource.Name)
                .Where(_stateService.IsLogStartUnset)
                .ToList()
        };
        _currentBatch = batch;
        var repairOwner = _serviceProvider.GetRequiredService<OperationStateService>();
        var repairPrepared = false;
        var repairFinished = false;
        try
        {
            await repairOwner.PrepareRepairAsync(
                BuildRepair(
                    batchOperationId,
                    notice: null,
                    datasources.Select(datasource => new OperationRepairSource
                    {
                        Datasource = datasource.Name,
                        LogRoot = datasource.LogPath,
                        RefreshDownloads = true
                    })),
                batchToken);
            repairPrepared = true;

            var allSuccess = true;
            for (var i = 0; i < datasources.Count; i++)
            {
                // Stop spawning Rust children for the remaining datasources once the shared
                // operation has been canceled. The in-flight
                // datasource handles its own cancellation via the shared CTS token.
                if (batchToken.IsCancellationRequested
                    || _operationTracker.GetOperation(batchOperationId)?.Status.IsTerminal() == true)
                {
                    _logger.LogInformation("Log processing batch canceled; skipping remaining datasources");
                    allSuccess = false;
                    break;
                }

                var datasource = datasources[i];
                var logPosition = _stateService.GetLogPosition(datasource.Name);
                _logger.LogInformation("Processing datasource '{DatasourceName}' from position {Position}",
                    datasource.Name, logPosition);

                var success = await StartProcessingAsync(
                    datasource.LogPath,
                    datasourceName: datasource.Name,
                    sharedOperationId: batchOperationId,
                    finalizeOperation: false,
                    batch: batch);
                if (!success)
                {
                    allSuccess = false;
                    _logger.LogWarning("Processing failed for datasource '{DatasourceName}'", datasource.Name);
                }
            }

            var outcome = GetBatchRepairOutcome(
                batch,
                batchToken.IsCancellationRequested,
                batchFinished: true);
            var confirmed = await FinishProcessingRepairAsync(
                repairOwner,
                batchOperationId,
                outcome.Metrics,
                outcome.Success,
                outcome.Canceled,
                outcome.Error);
            repairFinished = true;
            // Files an earlier datasource skipped are named on every ending: completed, canceled or failed.
            if (batch.FailedFiles.Count > 0)
            {
                await repairOwner.SetRunWarningAsync(
                    batchOperationId,
                    SkippedLogFilesWarning(batch.FailedFiles, confirmed.EntriesProcessed));
            }
            if (EndedPartly(batch))
            {
                await repairOwner.SetRunWarningAsync(
                    batchOperationId,
                    batch.DatabaseError is { } databaseError && batch.EntriesProcessed > 0
                        ? DatabaseErrorAfterSavingWarning(confirmed.EntriesProcessed, databaseError)
                        : new RunWarning(
                            "common.notifications.warnings.datasourcesFailed",
                            new Dictionary<string, object?> { ["datasources"] = string.Join(", ", batch.FailedDatasourceNames) }));
            }
            // The batch ends with the outcome it saved: a force stop that lands after the save leaves the ending to this owner.
            CompleteBatchOperation(
                batchOperationId,
                batch,
                confirmed.EntriesProcessed,
                confirmed.LinesProcessed,
                canceled: outcome.Canceled,
                batchFinished: true);
            return allSuccess && !outcome.Canceled;
        }
        finally
        {
            // Completion backstop. BeginOperation registered the batch operation, but only the
            // FINAL datasource's run finalizes it - a cancellation break before that iteration,
            // or an exception between registration and the loop (which the background runner
            // swallows with a log line), otherwise leaves the operation active forever, and the
            // operation queue then parks every later run behind the ghost. If nothing reached a
            // terminal state, fail the operation here so the queue can move on.
            var finalOutcome = GetBatchRepairOutcome(
                batch,
                batchToken.IsCancellationRequested,
                batchFinished: false);
            var finalMetrics = finalOutcome.Metrics;
            if (repairPrepared && !repairFinished)
            {
                finalMetrics = await FinishProcessingRepairAsync(
                    repairOwner,
                    batchOperationId,
                    finalOutcome.Metrics,
                    finalOutcome.Success,
                    finalOutcome.Canceled,
                    finalOutcome.Error);
                repairFinished = true;
            }

            if (_operationTracker.GetOperation(batchOperationId)?.Status.IsTerminal() != true)
            {
                if (batch.FailedFiles.Count > 0)
                {
                    await repairOwner.SetRunWarningAsync(
                        batchOperationId,
                        SkippedLogFilesWarning(batch.FailedFiles, finalMetrics.EntriesProcessed));
                }
                CompleteBatchOperation(
                    batchOperationId,
                    batch,
                    finalMetrics.EntriesProcessed,
                    finalMetrics.LinesProcessed,
                    canceled: batchToken.IsCancellationRequested,
                    batchFinished: false);
            }

            EndOperation(batchOperationId);
        }
    }

    public Task<Guid?> StartInBackgroundAsync(string logDirectory, string? datasourceName = null)
    {
        var displayedDatasource = datasourceName ?? "default";
        return RunBackgroundAsync(
            () => StartProcessingAsync(logDirectory, datasourceName: datasourceName),
            $"processing datasource '{displayedDatasource}'",
            new ServiceUnavailableException($"Failed to start log processing for '{displayedDatasource}'")
            {
                StageKey = "errors.logs.startFailedForDatasource",
                Context = new Dictionary<string, object?> { ["datasource"] = displayedDatasource }
            });
    }

    private async Task<Guid?> RunBackgroundAsync(Func<Task<bool>> processor, string description, ApiException startFailure)
    {
        var registered = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        _operationRegisteredTcs.Value = registered;

        var backgroundTask = Task.Run(async () =>
        {
            try
            {
                return await processor();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error while {Description}", description);
                // Before the run registered nobody else reports this failure, so it is the caller's answer.
                if (!registered.Task.IsCompleted) throw startFailure;
                return false;
            }
            finally
            {
                // Unblocks the outer wait if the processor exited without reaching RegisterOperation
                // (e.g. IsProcessing guard returned false, or an early exception). Harmless if already set.
                registered.TrySetCanceled();
            }
        });

        await Task.WhenAny(registered.Task, backgroundTask);
        if (registered.Task.IsCompletedSuccessfully)
        {
            return registered.Task.Result;
        }

        // A busy start returned false and stays a null start, which the queue parks; awaiting the
        // finished start rethrows a failure before registration.
        await backgroundTask;
        return null;
    }

    /// <summary>
    /// Resets the log position to 0 to reprocess all logs (all datasources)
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing method name is retained.")]
    public async Task ResetLogPosition(CancellationToken cancellationToken = default)
    {
        var datasources = _datasourceService.GetDatasources();
        // Every series is listed before anything is reset, so a log mount that does not answer or cannot
        // be read leaves every datasource as it was.
        var listed = new List<(ResolvedDatasource Datasource, IReadOnlyList<string> Stems)>();
        foreach (var ds in datasources)
        {
            listed.Add((ds, await ListLogSourcesAsync(ds, cancellationToken)));
        }
        // Reset every per-source-stem checkpoint of the series on disk; a stale offset left behind
        // would resurrect it via the positions file.
        foreach (var (ds, stems) in listed)
        {
            ClearResume(ds.Name);
            _stateService.SetLogSourcePositions(
                ds.Name, PositionsAfterReset(_stateService.GetLogSourcePositions(ds.Name), stems));
            _stateService.SetLogPosition(ds.Name, 0);
        }
        // Also reset legacy position for backward compatibility
        _stateService.SetLogPosition(0);
        // Reprocessed logs can bring back rows of runs that ended long ago, so the next marking
        // pass reads the whole window.
        _serviceProvider.GetRequiredService<PrefillSessionService>().ResetMarkingPass(_stateService);
        _logger.LogInformation("Log position reset to 0 for all datasources");
    }

    /// <summary>
    /// Resets the log position for a specific datasource
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing method name is retained.")]
    public async Task ResetLogPosition(string datasourceName, CancellationToken cancellationToken = default)
    {
        var datasource = _datasourceService.GetDatasource(datasourceName)!;
        // A repair passes the name stored before the restart; the saved lines are under the name in use now.
        datasourceName = datasource.Name;
        // Listed before anything is reset, so a log mount that does not answer or cannot be read leaves the
        // datasource as it was.
        IReadOnlyList<string> stems = await ListLogSourcesAsync(datasource, cancellationToken);
        ClearResume(datasourceName);
        _stateService.SetLogSourcePositions(
            datasourceName,
            PositionsAfterReset(_stateService.GetLogSourcePositions(datasourceName), stems));
        _stateService.SetLogPosition(datasourceName, 0);
        // Reprocessed logs can bring back rows of runs that ended long ago, so the next marking
        // pass reads the whole window.
        _serviceProvider.GetRequiredService<PrefillSessionService>().ResetMarkingPass(_stateService);
        _logger.LogInformation("Log position reset to 0 for datasource '{DatasourceName}'", datasourceName);
    }

    /// <summary>
    /// Lists the log series of a datasource for a position reset. A log folder that cannot be read is refused: its
    /// series would keep their old positions while the reset reports that it moved them.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ListLogSourcesAsync(
        ResolvedDatasource datasource,
        CancellationToken cancellationToken) =>
        await LogMount.AskAsync(datasource.RefreshLogSources, datasource.LogPath, cancellationToken)
            ?? throw CacheManagementService.LogCountFailed(datasource.Name);

    /// <summary>The importer's byte-offset resume record for a datasource.</summary>
    public static string ResumePath(IPathResolver pathResolver, string datasourceName) => Path.Combine(
        pathResolver.GetOperationsDirectory(),
        $"rust_resume_{datasourceName}.json");

    public void ClearResume(string datasourceName)
    {
        File.Delete(ResumePath(_pathResolver, datasourceName));
    }

    /// <summary>
    /// Starts log processing for all configured datasources
    /// </summary>
    public async Task<bool> StartProcessingAsync()
    {
        return await RunAllDatasourcesAsync();
    }

    /// <summary>
    /// Gets the current processing status including progress data from Rust
    /// </summary>
    public LogProcessingStatusResponse GetStatus()
    {
        if (!IsProcessing)
        {
            return new LogProcessingStatusResponse
            {
                IsProcessing = false,
                Status = "idle",
                OperationId = _currentOperationId,
                DatasourceName = null
            };
        }

        // Read progress from the active datasource's progress file.
        if (_currentDatasourceName is null)
        {
            if (_currentBatch is not { } betweenChildren)
            {
                return new LogProcessingStatusResponse
                {
                    IsProcessing = true,
                    Status = "starting",
                    OperationId = _currentOperationId,
                    DatasourceName = null
                };
            }

            return new LogProcessingStatusResponse
            {
                IsProcessing = true,
                Status = "running",
                OperationId = _currentOperationId,
                DatasourceName = null,
                PercentComplete = betweenChildren.PercentComplete,
                MbProcessed = Math.Round(betweenChildren.BytesProcessed / (1024.0 * 1024.0), 1),
                MbTotal = Math.Round(betweenChildren.TotalBytes / (1024.0 * 1024.0), 1),
                EntriesProcessed = betweenChildren.EntriesProcessed,
                TotalLines = betweenChildren.TotalLines
            };
        }

        var operationsDir = _pathResolver.GetOperationsDirectory();
        var progressPath = _currentProgressPath;
        if (progressPath is null)
        {
            return new LogProcessingStatusResponse
            {
                IsProcessing = true,
                Status = "starting",
                OperationId = _currentOperationId,
                DatasourceName = _currentDatasourceName,
                PercentComplete = _currentBatch?.PercentComplete,
                EntriesProcessed = _currentBatch?.EntriesProcessed,
                TotalLines = _currentBatch?.TotalLines
            };
        }
        var legacyProgressPath = Path.Combine(operationsDir, "rust_progress.json");

        LogProcessingProgress? progress = null;
        try
        {
            if (!File.Exists(progressPath) && File.Exists(legacyProgressPath))
            {
                progressPath = legacyProgressPath;
            }

            if (File.Exists(progressPath))
            {
                var json = File.ReadAllText(progressPath);
                progress = System.Text.Json.JsonSerializer.Deserialize<LogProcessingProgress>(json);
            }
        }
        catch
        {
            // Ignore read errors - file may be being written
        }

        if (progress == null)
        {
            return new LogProcessingStatusResponse
            {
                IsProcessing = true,
                Status = "starting",
                OperationId = _currentOperationId,
                DatasourceName = _currentDatasourceName,
                PercentComplete = _currentBatch?.PercentComplete,
                EntriesProcessed = _currentBatch?.EntriesProcessed,
                TotalLines = _currentBatch?.TotalLines
            };
        }

        // The Rust processor reports real byte counts across ALL discovered log files
        // (access.log + rotated + compressed), replacing the old single-file estimate.
        var percentComplete = ScaleBatchProgress(_currentBatch, progress.PercentComplete);
        var entriesProcessed = progress.EntriesSaved;
        var totalLines = progress.TotalLines;
        var bytesProcessed = progress.BytesProcessed;
        var totalBytes = progress.TotalBytes;
        if (_currentBatch is { } batch)
        {
            batch.CurrentEntriesProcessed = Math.Max(batch.CurrentEntriesProcessed, progress.EntriesSaved);
            batch.CurrentLinesProcessed = Math.Max(batch.CurrentLinesProcessed, progress.LinesParsed);
            batch.CurrentTotalLines = Math.Max(batch.CurrentTotalLines, progress.TotalLines);
            batch.CurrentBytesProcessed = Math.Max(batch.CurrentBytesProcessed, progress.BytesProcessed);
            batch.CurrentTotalBytes = Math.Max(batch.CurrentTotalBytes, progress.TotalBytes);
            entriesProcessed = batch.EntriesProcessed + batch.CurrentEntriesProcessed;
            totalLines = batch.TotalLines + batch.CurrentTotalLines;
            bytesProcessed = batch.BytesProcessed + batch.CurrentBytesProcessed;
            totalBytes = batch.TotalBytes + batch.CurrentTotalBytes;
        }

        var mbTotal = totalBytes / (1024.0 * 1024.0);
        var mbProcessed = bytesProcessed / (1024.0 * 1024.0);

        return new LogProcessingStatusResponse
        {
            IsProcessing = true,
            OperationId = _currentOperationId,
            DatasourceName = _currentDatasourceName,
            Status = progress.Status,
            PercentComplete = percentComplete,
            MbProcessed = Math.Round(mbProcessed, 1),
            MbTotal = Math.Round(mbTotal, 1),
            EntriesProcessed = entriesProcessed,
            TotalLines = totalLines,
            StageKey = progress.StageKey
        };
    }

    public RustLogProcessorService(
        ILogger<RustLogProcessorService> logger,
        IPathResolver pathResolver,
        ISignalRNotificationService notifications,
        StateService stateService,
        IServiceProvider serviceProvider,
        RustProcessHelper rustProcessHelper,
        DatasourceService datasourceService,
        IUnifiedOperationTracker operationTracker,
        TimeProvider clock)
    {
        _logger = logger;
        _pathResolver = pathResolver;
        _notifications = notifications;
        _stateService = stateService;
        _serviceProvider = serviceProvider;
        _rustProcessHelper = rustProcessHelper;
        _datasourceService = datasourceService;
        _operationTracker = operationTracker;
        _clock = clock;
    }

    public Task RestoreRepairAsync(
        OperationRepair repair,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var retained = repair.LogProcessing
            ?? throw new InvalidDataException(
                $"Operation repair {repair.Id} has no log-processing metrics.");
        // A live pass interrupted by a restart has nothing the user started; restoring its row
        // would only end as a failed Log Processing card. Its repair runs without one.
        if (repair.Notice is { Mode: NotificationMode.Hidden, Trigger: RunTrigger.Scheduled })
        {
            return Task.CompletedTask;
        }
        var metrics = new LogProcessingTerminalMetrics(
            retained.EntriesProcessed,
            retained.LinesProcessed,
            retained.Elapsed,
            retained.Message,
            retained.StageKey)
        {
            Datasource = retained.Datasource,
            DatabaseError = retained.DatabaseError
        };
        var source = new CancellationTokenSource();
        var restored = _operationTracker.TryRestoreOperation(
            repair.Id,
            OperationType.LogProcessing,
            repair.Name,
            source,
            metrics,
            onTerminalEmit: BuildTerminalEmit(() => repair.Id),
            startedAt: repair.StartedAt,
            notice: repair.Notice,
            ownerCompletes: true);
        if (!restored)
        {
            source.Dispose();
        }
        return Task.CompletedTask;
    }

    public Task ResumeRepairAsync(
        OperationRepair repair,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (repair.Type != OperationType.LogProcessing || repair.LogProcessing is null)
        {
            throw new InvalidDataException(
                $"Operation repair {repair.Id} has no log-processing contract.");
        }
        return Task.CompletedTask;
    }

    private static OperationRepair BuildRepair(
        Guid operationId,
        RunNotice? notice,
        IEnumerable<OperationRepairSource> sources)
    {
        return new OperationRepair
        {
            Id = operationId,
            Type = OperationType.LogProcessing,
            Name = "Log Processing",
            StartedAt = DateTime.UtcNow,
            Notice = notice,
            Sources = sources.ToList(),
            LogProcessing = new LogProcessingRepair()
        };
    }

    private async Task SaveProcessingSourceAsync(
        OperationStateService repairOwner,
        Guid operationId,
        string datasource,
        LogProcessingProgress progress,
        bool refreshSatisfied)
    {
        await repairOwner.SaveRepairAsync(
            operationId,
            repair =>
            {
                var source = repair.Sources.Single(candidate =>
                    string.Equals(
                        candidate.Datasource,
                        datasource,
                        StringComparison.OrdinalIgnoreCase));
                if (!source.NativeCompletionAccepted)
                {
                    source.NativeCompletionAccepted = true;
                    var retained = repair.LogProcessing
                        ?? throw new InvalidDataException(
                            $"Operation repair {repair.Id} has no log-processing metrics.");
                    repair.LogProcessing = new LogProcessingRepair
                    {
                        EntriesProcessed = retained.EntriesProcessed + progress.EntriesSaved,
                        LinesProcessed = retained.LinesProcessed + progress.LinesParsed,
                        Elapsed = retained.Elapsed,
                        Message = retained.Message,
                        StageKey = progress.StageKey,
                        Datasource = retained.Datasource,
                        DatabaseError = retained.DatabaseError
                    };
                }
                if (refreshSatisfied)
                {
                    source.RefreshDownloads = false;
                }
            },
            CancellationToken.None);
    }

    private async Task<LogProcessingTerminalMetrics> FinishProcessingRepairAsync(
        OperationStateService repairOwner,
        Guid operationId,
        LogProcessingTerminalMetrics metrics,
        bool success,
        bool canceled,
        string? error)
    {
        // Freed BEFORE the operation completes so polling can detect completion; the setup wizard's
        // log processing step waits for exactly this.
        ReleaseProcessingState(operationId);
        var confirmed = metrics;
        await repairOwner.FinishRepairAsync(
            operationId,
            success,
            canceled,
            error,
            repair =>
            {
                var retained = repair.LogProcessing
                    ?? throw new InvalidDataException(
                        $"Operation repair {repair.Id} has no log-processing metrics.");
                confirmed = new LogProcessingTerminalMetrics(
                    retained.EntriesProcessed,
                    retained.LinesProcessed,
                    metrics.Elapsed,
                    metrics.Message,
                    metrics.StageKey)
                {
                    Datasource = metrics.Datasource,
                    DatabaseError = metrics.DatabaseError,
                    FailureReason = metrics.FailureReason
                };
                repair.FailureReason = metrics.FailureReason;
                repair.LogProcessing = new LogProcessingRepair
                {
                    EntriesProcessed = confirmed.EntriesProcessed,
                    LinesProcessed = confirmed.LinesProcessed,
                    Elapsed = confirmed.Elapsed,
                    Message = confirmed.Message,
                    StageKey = confirmed.StageKey,
                    Datasource = confirmed.Datasource,
                    DatabaseError = confirmed.DatabaseError
                };
            });
        return confirmed;
    }

    private void ReleaseProcessingState(Guid operationId)
    {
        _startLock.Wait();
        try
        {
            if (_currentOperationId != operationId)
            {
                return;
            }

            IsProcessing = false;
            _currentDatasourceName = null;
            _currentProgressPath = null;
            _currentBatch = null;
        }
        finally
        {
            _startLock.Release();
        }
    }

    private static string DatasourceFailureKey(LogProcessingBatchState batch)
    {
        if (batch.DatabaseError is not null)
        {
            return "signalr.logProcessing.failedForDatasourceWithError";
        }
        return batch.FailureReason is { } reason
            ? reason.StageKey
            : "signalr.logProcessing.failedForDatasource";
    }

    private static (
        LogProcessingTerminalMetrics Metrics,
        bool Success,
        bool Canceled,
        string? Error) GetBatchRepairOutcome(
            LogProcessingBatchState batch,
            bool canceled,
            bool batchFinished)
    {
        if (canceled)
        {
            return (
                new LogProcessingTerminalMetrics(
                    batch.EntriesProcessed,
                    batch.LinesProcessed,
                    null,
                    "signalr.generic.canceled",
                    null),
                false,
                true,
                null);
        }

        if (batch.FailedDatasourceName is { } failedDatasourceName && !(batchFinished && EndedPartly(batch)))
        {
            var message = DatasourceFailureKey(batch);
            RunWarning? failureReason = batch.DatabaseError is null ? batch.FailureReason : null;
            return (
                new LogProcessingTerminalMetrics(
                    batch.EntriesProcessed,
                    batch.LinesProcessed,
                    null,
                    message,
                    null)
                {
                    Datasource = failedDatasourceName,
                    DatabaseError = batch.DatabaseError,
                    FailureReason = failureReason
                },
                false,
                false,
                message);
        }

        if (batchFinished)
        {
            return (
                new LogProcessingTerminalMetrics(
                    batch.EntriesProcessed,
                    batch.LinesProcessed,
                    null,
                    "Log processing completed successfully",
                    "signalr.logProcessing.complete"),
                true,
                false,
                null);
        }

        return (
            new LogProcessingTerminalMetrics(
                batch.EntriesProcessed,
                batch.LinesProcessed,
                null,
                "signalr.logProcessing.failed",
                null),
            false,
            false,
            "signalr.logProcessing.failed");
    }

    private static readonly string[] _validTerminalStatuses =
    {
        "completed", "completed_with_warnings", "partial", "failed", "canceled"
    };

    /// <summary>
    /// True when the final progress file is a valid terminal checkpoint from the new
    /// contract writer: known schema version and a recognized terminal status.
    /// </summary>
    private static bool IsValidTerminalCheckpoint(LogProcessingProgress? progress) =>
        progress is { SchemaVersion: 1 } &&
        _validTerminalStatuses.Contains(progress.TerminalStatus);

    /// <summary>
    /// True when a run's terminal checkpoint proves committed download rows exist: a valid
    /// terminal checkpoint with at least one saved entry. Rust commits every batch transaction
    /// before writing the checkpoint, so an event emitted on this predicate can never precede
    /// the rows it announces. Partial and canceled runs with committed batches qualify; a
    /// missing or invalid checkpoint never does (its entry count cannot be trusted).
    /// </summary>
    public static bool HasCommittedDownloads(LogProcessingProgress? progress) =>
        IsValidTerminalCheckpoint(progress) && progress!.EntriesSaved > 0;

    internal static bool SatisfiesDownloadsRefresh(LogProcessingProgress? progress) =>
        IsValidTerminalCheckpoint(progress)
        && progress is
        {
            EntriesSaved: 0,
            TerminalStatus: "completed" or "completed_with_warnings"
        };

    /// <summary>
    /// True when a pass's terminal checkpoint says the processor read every log it handles to the
    /// end. A partial pass qualifies only when its file errors are all rotated logs it read up to a
    /// damaged or unfinished part; the processor moves past those and never imports the rest.
    /// A pass of any status that left a log unread does not qualify: a pass that resumes past a
    /// rotated log an earlier pass could not open ends completed while that log stays unread.
    /// </summary>
    internal static bool ReadEveryLog(LogProcessingProgress? progress) =>
        ReadEveryLogItMayOpen(progress) && progress!.FilesLeftUnread == 0;

    /// <summary>
    /// <see cref="ReadEveryLog"/>, or every log the pass left unread is one the app has no permission for.
    /// </summary>
    private static bool ReadEveryLogItMayOpen(LogProcessingProgress? progress) =>
        IsValidTerminalCheckpoint(progress)
        && progress!.FilesLeftUnread == progress.RefusedFilesLeftUnread
        && progress.TerminalStatus is "completed" or "completed_with_warnings" or "partial";

    /// <summary>
    /// True when no log is found at all, or a saved log series is not found now, including a
    /// series stored at 0. That is an empty or unmounted log folder, or a series moved away
    /// while another series remains. The lines in a log out of sight are not in the Downloads
    /// table, so every log cannot count as read.
    /// </summary>
    internal static bool LogsOutOfSight(IReadOnlyDictionary<string, long> savedPositions, IEnumerable<string> foundStems) =>
        !foundStems.Any() || MissingSeriesPositions(savedPositions, foundStems).Count > 0;

    /// <summary>
    /// Refuses a removal's log step when the import pass left readable logs unread or a saved log
    /// series missing. A folder with no log files and no saved series has nothing to purge and proceeds.
    /// </summary>
    internal static async Task EnsureLogsReadableAsync(
        LogReadOutcome outcome,
        ResolvedDatasource datasource,
        IStateService stateService,
        CancellationToken cancellationToken)
    {
        if (outcome != LogReadOutcome.SomethingElseLeft)
        {
            return;
        }
        // A saved series that is missing now keeps lines the purge cannot reach, including
        // one a reset left at 0 while another series remains. A folder with no log hides
        // every saved series, so any saved series refuses it. A folder with no log and no
        // saved series has nothing to purge, so the step goes on. The listing waits no longer
        // than the log mount answers, so a stalled mount does not hold the log lock.
        await LogMount.AskAsync(() =>
        {
            datasource.RefreshLogSources();
            return true;
        }, datasource.LogPath, cancellationToken);
        Dictionary<string, long> savedPositions = stateService.GetLogSourcePositions(datasource.Name);
        if (MissingSeriesPositions(savedPositions, datasource.LogSourceStems).Count > 0
            || (datasource.LogSourceStems.Count == 0 && savedPositions.Count > 0))
        {
            throw new ConflictException(
                $"A log series of datasource '{datasource.Name}' is missing; mount or restore its log folder.")
            {
                StageKey = "errors.unmappedRemoval.logsMissing"
            };
        }
        if (datasource.LogSourceStems.Count > 0)
        {
            throw LogsBehind(datasource.Name);
        }
    }

    internal static ConflictException LogsBehind(string datasourceName) =>
        new($"Log ingestion is behind for datasource '{datasourceName}'; wait for it to catch up.")
        {
            StageKey = "errors.unmappedRemoval.logsBehind"
        };

    /// <summary>
    /// The saved positions of the log series not found now. A saved 0 still names a series, so a
    /// reset to the end keeps it and a removal still treats the series as missing until it is
    /// back or a log delete clears it.
    /// </summary>
    internal static Dictionary<string, long> MissingSeriesPositions(
        IReadOnlyDictionary<string, long> savedPositions,
        IEnumerable<string> foundStems) =>
        savedPositions
            .Where(saved => !foundStems.Contains(saved.Key))
            .ToDictionary(saved => saved.Key, saved => saved.Value);

    /// <summary>
    /// The saved positions a reset to the beginning leaves: each series found now at 0, and each
    /// series saved before and not found now at its saved value. The reset forgets no series, so a
    /// removal's log step after it still finds a log folder that emptied out of sight.
    /// </summary>
    internal static Dictionary<string, long> PositionsAfterReset(
        IReadOnlyDictionary<string, long> savedPositions,
        IReadOnlyList<string> foundStems)
    {
        var positions = savedPositions
            .Where(saved => !foundStems.Contains(saved.Key))
            .ToDictionary(saved => saved.Key, saved => saved.Value);
        foreach (var stem in foundStems)
        {
            positions[stem] = 0;
        }
        return positions;
    }

    /// <summary>
    /// Runs one import pass of the datasource, after any pass already running, and returns what it
    /// left unread of the logs the processor handles.
    /// </summary>
    internal virtual async Task<LogReadOutcome> ReadToEndAsync(ResolvedDatasource datasource, CancellationToken cancellationToken)
    {
        while (true)
        {
            // The first-start seed has not set where this log starts: a pass would import the lines from before
            // the install, so the log counts as not read until the live monitor has seeded it.
            if (_stateService.IsLogStartUnset(datasource.Name))
            {
                return LogReadOutcome.SomethingElseLeft;
            }

            // A start refused while another pass runs logs a warning, so the wait does not ask for one.
            if (IsProcessing)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), _clock, cancellationToken);
                continue;
            }

            var started = false;
            LogProcessingProgress? result = null;
            await StartProcessingAsync(
                datasource.LogPath,
                liveIngest: true,
                datasource.Name,
                onFinished: progress =>
                {
                    started = true;
                    result = progress;
                });
            if (started)
            {
                // A pass publishes a position for each log series it found. No position at all, or a
                // missing series read before, leaves lines unread.
                if (!ReadEveryLogItMayOpen(result)
                    || LogsOutOfSight(_stateService.GetLogSourcePositions(datasource.Name), result!.SourcePositions.Keys))
                {
                    return LogReadOutcome.SomethingElseLeft;
                }
                return ReadEveryLog(result) ? LogReadOutcome.EveryLogRead : LogReadOutcome.OnlyRefusedLogsLeft;
            }

            // Another pass holds the processor; this one has to start after it.
            await Task.Delay(TimeSpan.FromMilliseconds(250), _clock, cancellationToken);
        }
    }

    /// <summary>
    /// True when a run may clear the shared operation state: the busy flags, the current operation
    /// id, the current cancellation source and the datasource/progress paths. This service is a
    /// singleton and the interactive path clears <see cref="IsProcessing"/> before its display
    /// delay, so a second run can pass the re-entry guard and install its own id while the first is
    /// still finishing. Ownership is what separates the three states: the field still holds this
    /// run's id, so this run installed what is there and clears it; the field holds a newer id, so
    /// that run owns the state and clearing it would leave it running with nothing able to cancel
    /// it; or both are absent, which is a run that set the busy flag and never got as far as
    /// registering, and must still clear the flag it set.
    /// </summary>
    internal static bool OwnsOperationState(Guid? currentOperationId, Guid? ownerOperationId) =>
        currentOperationId == ownerOperationId;

    /// <summary>
    /// Emits the committed-boundary <see cref="SignalREvents.DownloadsRefresh"/>: fired once
    /// per run, immediately after terminal-checkpoint validation and BEFORE the
    /// mapping post-passes, so the frontend refetches inserted rows at commit latency instead
    /// of post-pass latency. Must stay on NotifyAllAsync: it bumps the dashboard batch cache
    /// generation before the hub send, which is what guarantees the event-driven refetch can
    /// never be served a stale cached batch. The payload is diagnostic only; the frontend must
    /// not depend on any of its fields.
    /// </summary>
    private async Task NotifyCommittedDownloadsAsync(LogProcessingProgress? finalProgress)
    {
        if (!HasCommittedDownloads(finalProgress))
        {
            return;
        }

        await _notifications.NotifyAllAsync(SignalREvents.DownloadsRefresh, new
        {
            source = "rust-insert-early",
            terminalStatus = finalProgress!.TerminalStatus,
            logEntriesSaved = finalProgress.EntriesSaved,
            runId = finalProgress.RunId,
            timestamp = DateTime.UtcNow
        });
    }

    public async Task<bool> StartProcessingAsync(
        string logDirectory,
        bool liveIngest = false,
        string? datasourceName = null,
        Guid? sharedOperationId = null,
        bool finalizeOperation = true,
        LogProcessingBatchState? batch = null,
        Action<LogProcessingProgress?>? onFinished = null)
    {
        // Taken before the child starts reading. Once the pass reads to the end of its logs, every
        // line it missed was written after this time, so the next marking pass of this datasource
        // reads runs that ended since.
        var ingestStartedUtc = DateTime.UtcNow;
        datasourceName ??= _datasourceService.GetDefaultDatasource()?.Name ?? "default";

        var shouldFinalizeOperation = finalizeOperation;
        RiotMappingRunReporter? riotMappingRun = null;

        // This run's own operation id, captured where the operation is registered. Every completion
        // below uses it instead of re-reading _currentOperationId: the interactive path clears
        // IsProcessing before it completes its operation, so a live ingest tick can pass the
        // re-entry guard and reassign the field before this run has finished.
        Guid? ownerOperationId = null;
        LogProcessingTerminalMetrics terminalMetrics = default;
        LogProcessingProgress? finalProgress = null;
        var childSucceeded = false;
        OperationStateService? repairOwner = null;
        var repairPrepared = sharedOperationId.HasValue;
        var repairFinished = false;
        LogFileLock? logLock = null;
        // Set only for an interactive run of its own; a batch child and a live pass hold nothing.
        IDisposable? hold = null;
        // A person's run that begins before the first-start seed reads the log from line 1. A live pass never does.
        bool startUnset = !liveIngest
            && (batch?.StartUnsetDatasources.Contains(datasourceName) ?? _stateService.IsLogStartUnset(datasourceName));

        await _startLock.WaitAsync();
        if (IsProcessing && sharedOperationId == null)
        {
            _startLock.Release();
            _logger.LogWarning("Rust log processor is already running");
            return false;
        }

        try
        {
            CancellationToken processingToken;
            // The start lock is still held, so the end of an earlier run finds this run's id, busy flag and
            // cancellation source all set or none of them.
            try
            {
                if (sharedOperationId != null)
                {
                    ownerOperationId = sharedOperationId;
                    if (_currentOperationId != sharedOperationId
                        || _operationTracker.GetOperation(sharedOperationId.Value)?.Status.IsTerminal() != false)
                        return false;
                }
                else
                {
                    IsProcessing = true;
                    _cancellationTokenSource = new CancellationTokenSource();
                    // The local is assigned in the same breath as the field, with nothing between them
                    // that can throw. A run that reaches this point always knows its own id, so the
                    // teardown checks below can never mistake it for a run that installed nothing.
                    ownerOperationId = _operationTracker.RegisterOperation(
                        OperationType.LogProcessing,
                        "Log Processing",
                        _cancellationTokenSource,
                        // Live ingest is started by no one, so it runs Hidden and the tracker sends
                        // nothing for it unless it fails. An interactive run has no notice: a full card.
                        notice: liveIngest ? new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled) : null,
                        liveIngest: liveIngest,
                        // No terminal cleanup: a force stop ends the card while the pass may still be saving, so the
                        // busy state is freed only by EndOperation in the finally below, at the end of this run's code.
                        // Live ingest runs about once a second and every LogProcessingComplete refreshes
                        // the dashboard, so only interactive runs wire the emitter. The single terminal
                        // event then fires exactly once from CompleteOperation (success / OCE / force-kill).
                        onTerminalEmit: liveIngest ? null : BuildTerminalEmit(() => ownerOperationId),
                        ownerCompletes: true);
                    _currentOperationId = ownerOperationId;
                }

                processingToken = _cancellationTokenSource?.Token
                    ?? _operationTracker.GetOperation(ownerOperationId!.Value)?.CancellationTokenSource?.Token
                    ?? CancellationToken.None;
            }
            finally
            {
                _startLock.Release();
            }

            if (sharedOperationId == null)
            {
                // A live pass takes no hold: a held step carries no live flag, so the queue would answer a full
                // pass's request as a duplicate of a live pass, which covers only the logs with new lines.
                if (!liveIngest) hold = HoldLogRun(ownerOperationId!.Value);
                _operationRegisteredTcs.Value?.TrySetResult(ownerOperationId!.Value);
            }

            riotMappingRun = new RiotMappingRunReporter(
                _notifications,
                _operationTracker,
                _logger,
                liveIngest
                    ? new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled)
                    : new RunNotice(NotificationMode.All, RunTrigger.Manual),
                cancelOwner: () =>
                {
                    if (ownerOperationId.HasValue)
                    {
                        _operationTracker.CancelOperation(ownerOperationId.Value);
                    }
                },
                processingToken);

            var operationsDir = _pathResolver.GetOperationsDirectory();
            var progressPath = Path.Combine(operationsDir, $"rust_progress_{datasourceName}.json");
            var rustExecutablePath = _pathResolver.GetRustLogProcessorPath();
            var positionsPath = Path.Combine(operationsDir, $"rust_positions_{datasourceName}.json");

            // The processor ends well on a missing folder ("no log files") and names no reason for a closed one, and the
            // folder above can hold another datasource's logs, so a folder that does not open ends the run here.
            try
            {
                if (!await LogMount.AskAsync(() => FilePresence.IsThere(logDirectory), logDirectory, processingToken))
                {
                    throw new ValidationException($"Logs directory does not exist for datasource '{datasourceName}'")
                    {
                        StageKey = "errors.logs.directoryMissing",
                        Context = new Dictionary<string, object?> { ["datasource"] = datasourceName }
                    };
                }
                await LogMount.AskAsync(
                    () => Directory.EnumerateFileSystemEntries(logDirectory).Any(), logDirectory, processingToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ServiceUnavailableException($"Cannot open the logs directory of datasource '{datasourceName}'", ex)
                {
                    StageKey = "signalr.logProcessing.failedForDatasourceWithError",
                    Context = new Dictionary<string, object?> { ["datasource"] = datasourceName }
                };
            }

            repairOwner = _serviceProvider.GetRequiredService<OperationStateService>();
            if (!repairPrepared)
            {
                await repairOwner.PrepareRepairAsync(
                    BuildRepair(
                        ownerOperationId!.Value,
                        liveIngest
                            ? new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled)
                            : null,
                        new[]
                        {
                            new OperationRepairSource
                            {
                                Datasource = datasourceName,
                                LogRoot = logDirectory,
                                RefreshDownloads = true
                            }
                        }),
                    processingToken);
                repairPrepared = true;
            }

            // Delete old progress file
            if (File.Exists(progressPath))
            {
                File.Delete(progressPath);
            }

            if (_currentOperationId == ownerOperationId)
            {
                _currentDatasourceName = datasourceName;
                _currentProgressPath = progressPath;
            }

            _logger.LogInformation("Starting Rust log processor");
            _logger.LogInformation("Log directory: {LogDirectory}", logDirectory);
            _logger.LogInformation("Progress file: {ProgressPath}", progressPath);

            // Live ingest sends no started event: it runs about once a second, and every browser
            // listener of the LogProcessing events would refresh on each pass.
            if (!liveIngest)
            {
                await _notifications.NotifyAllAsync(SignalREvents.LogProcessingStarted, new
                {
                    OperationId = ownerOperationId,
                    StageKey = "signalr.logProcessing.starting",
                    Context = new Dictionary<string, object?>()
                });
            }

            // A live pass runs about once a second, and this count exists only for the log line.
            if (!liveIngest)
            {
                // Auto-import PICS data if database is sparse but JSON file exists
                // Depot mappings should be set up via initialization flow before log processing
                // Check depot count asynchronously without blocking startup
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var scopedDb = _serviceProvider.CreateScopedDbContext();
                        var depotCount = await scopedDb.DbContext.SteamDepotMappings.CountAsync();
                        _logger.LogInformation("Starting log processing with {DepotCount} depot mappings available", depotCount);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to check depot count before log processing");
                    }
                });
            }

            // Start Rust process
            // Now passing log directory instead of single file path
            // Rust processor will discover all access.log* files (including .1, .2, .gz, .zst)
            // Pass auto_map_depots flag: Always 1 to map depots during processing (avoids showing "Unknown Game" in Active tab)
            // This ensures downloads are properly mapped before appearing in the UI
            // Pass datasource name for multi-datasource support (records will be tagged with this name)
            var autoMapDepots = 1;
            var startInfo = _rustProcessHelper.CreateProcessStartInfo(
                rustExecutablePath,
                $"\"{logDirectory}\" \"{progressPath}\" {autoMapDepots} \"{datasourceName}\" \"{positionsPath}\"",
                Path.GetDirectoryName(rustExecutablePath));

            // Pass TZ environment variable to Rust processor so it uses the correct timezone
            var tz = Environment.GetEnvironmentVariable("TZ");
            if (!string.IsNullOrEmpty(tz))
            {
                startInfo.EnvironmentVariables["TZ"] = tz;
                _logger.LogInformation("Passing TZ={TimeZone} to Rust processor", tz);
            }

            var startTime = DateTime.UtcNow;

            // Snapshotted inside the run callback BEFORE the monitor-stopping Cancel() call
            // below poisons the token: "canceled" is an intent this host expressed, and the
            // terminal checkpoint alone must not be able to claim it (C# owns intent).
            var cancelRequestedDuringRun = false;
            var stoppedAtLimit = false;

            await repairOwner.StartWorkAsync(
                ownerOperationId!.Value,
                datasourceName,
                processingToken);
            // Held from the positions read until this pass's positions persist, so a step that
            // rewrites the log or lowers positions waits for that persist and this pass starts
            // from what such a step left. A batch child waits under the batch's card.
            logLock = await repairOwner.LockLogFilesAsync(
                ownerOperationId!.Value,
                OperationType.LogProcessing,
                LogFileLockKind.Ingest,
                processingToken);

            // A removal's later try can unset the start position while this pass waits for the logs. Reading from
            // line 1 would import the lines from before the install, so the pass ends and the live monitor counts first.
            if (!startUnset && _stateService.IsLogStartUnset(datasourceName))
            {
                await logLock.DisposeAsync();
                _logger.LogInformation(
                    "Log processing for datasource '{DatasourceName}' read nothing: its start position has to be counted again",
                    datasourceName);
                if (shouldFinalizeOperation)
                {
                    terminalMetrics = new LogProcessingTerminalMetrics(
                        EntriesProcessed: 0,
                        LinesProcessed: 0,
                        Elapsed: Math.Round((DateTime.UtcNow - startTime).TotalMinutes, 1),
                        Message: "Log processing completed successfully",
                        StageKey: "signalr.logProcessing.complete");
                    terminalMetrics = await FinishProcessingRepairAsync(
                        repairOwner,
                        ownerOperationId.Value,
                        terminalMetrics,
                        success: true,
                        canceled: false,
                        error: null);
                    repairFinished = true;
                    _operationTracker.CompleteOperation(ownerOperationId.Value, true, onCompleting: operation => operation.Metadata = terminalMetrics);
                }
                childSucceeded = true;
                // The live monitor keeps the log sizes it remembers on false.
                return !liveIngest;
            }

            // Per-source positions file: the single source of stem offsets for this run.
            // When no per-source checkpoint exists yet (pre-upgrade state), migrate the legacy
            // aggregate position onto the access.log stem so monolithic behavior is
            // unchanged; other stems default to 0 inside the processor.
            var sourcePositions = _stateService.GetLogSourcePositions(datasourceName);
            if (sourcePositions.Count == 0)
            {
                var legacyPosition = _stateService.GetLogPosition(datasourceName);
                if (legacyPosition > 0)
                {
                    sourcePositions[LogSourceLayout.MonolithicStem] = legacyPosition;
                }
            }
            var startPositions = new Dictionary<string, long>(sourcePositions);
            var positionsJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                schema_version = 1,
                sources = sourcePositions
            });
            await File.WriteAllTextAsync(positionsPath, positionsJson);
            _logger.LogInformation("Start positions (unlisted sources start at 0): {StartPositions}",
                string.Join(", ", sourcePositions.Select(pair => $"{pair.Key}={pair.Value}")));

            // The end of this pass's first no-progress window, set when its child starts.
            var windowEndsAtUtc = _clock.GetUtcNow() + _livePassStallWindow;

            var exitCode = await _rustProcessHelper.RunTrackedProcessAsync(
                startInfo,
                ownerOperationId,
                async process =>
                {
                    // log_processor.rs's stdout NDJSON protocol only emits started/complete/failed
                    // lifecycle events (confirmed by reading log_processor.rs directly) — unlike
                    // cache_clear/cache_game_detect it does NOT emit intermediate percent ticks
                    // over stdout, so MonitorProgressAsync's file poll below remains the only
                    // source of granular line/byte progress and stays unchanged. Consuming stdout
                    // via the new structured event parser (instead of the old raw-line stdout logger's
                    // "log every raw JSON line at Info") turns what used to be raw-JSON log spam
                    // into clean, low-noise lifecycle log lines; stderr keeps its own line logger.
                    var stdoutTask = _rustProcessHelper.ConsumeStdoutProgressEventsAsync(
                        process,
                        onProgressEvent: evt =>
                        {
                            _logger.LogInformation("[Rust log processor] {Event} ({StageKey})", evt.Event, evt.StageKey);
                            return Task.CompletedTask;
                        },
                        processLabel: "log_processor",
                        processingToken);

                    var stderrTask = Task.Run(async () =>
                    {
                        string? line;
                        while ((line = await process.StandardError.ReadLineAsync(processingToken)) != null)
                        {
                            if (!string.IsNullOrEmpty(line))
                            {
                                _logger.LogInformation("[Rust log processor stderr] {Line}", line);
                            }
                        }
                    });

                    // The progress monitor gets its OWN linked token: canceling the shared
                    // operation CTS after a child exits used to make a multi-datasource batch
                    // abort before its remaining datasources ever ran.
                    using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(processingToken);

                    // Same load guard as the started event: a live pass reports no progress.
                    if (!liveIngest)
                    {
                        var startingPercent = ScaleBatchProgress(batch, 0);
                        var startingEntries = batch?.EntriesProcessed ?? 0;
                        var startingLines = batch?.LinesProcessed ?? 0;
                        var startingTotalLines = batch?.TotalLines ?? 0;
                        var startingBytes = batch?.BytesProcessed ?? 0;
                        var startingTotalBytes = batch?.TotalBytes ?? 0;
                        var accepted = false;
                        _operationTracker.UpdateProgress(
                            ownerOperationId!.Value,
                            startingPercent,
                            "signalr.logProcessing.starting",
                            onProgress: operation =>
                            {
                                operation.Metadata = new LogProcessingTerminalMetrics(
                                    startingEntries,
                                    startingLines,
                                    null,
                                    null,
                                    "signalr.logProcessing.starting");
                                accepted = true;
                            });
                        if (accepted)
                        {
                            await _notifications.NotifyAllAsync(SignalREvents.LogProcessingProgress, new
                            {
                                OperationId = ownerOperationId,
                                PercentComplete = startingPercent,
                                Status = OperationStatus.Running,
                                StageKey = "signalr.logProcessing.starting",
                                Context = new Dictionary<string, object?>(),
                                TotalLines = startingTotalLines,
                                LinesParsed = startingLines,
                                EntriesSaved = startingEntries,
                                MbProcessed = Math.Round(startingBytes / (1024.0 * 1024.0), 1),
                                MbTotal = Math.Round(startingTotalBytes / (1024.0 * 1024.0), 1)
                            });
                        }
                    }
                    _progressMonitorTask = Task.Run(
                        async () => await MonitorProgressAsync(
                            progressPath,
                            emitLogProgress: !liveIngest,
                            riotMappingRun,
                            ownerOperationId!.Value,
                            batch,
                            monitorCts.Token));

                    if (liveIngest)
                    {
                        var exited = process.WaitForExitAsync(processingToken);
                        using var waitStop = CancellationTokenSource.CreateLinkedTokenSource(processingToken);
                        long linesSeen = 0;
                        TimeSpan processorTimeSeen = TimeSpan.Zero;
                        var readAgain = false;
                        while (true)
                        {
                            var windowEnd = Task.Delay(
                                readAgain
                                    ? TimeSpan.FromSeconds(1)
                                    : TimeSpan.FromTicks(Math.Max(0, (windowEndsAtUtc - _clock.GetUtcNow()).Ticks)),
                                _clock, waitStop.Token);
                            if (await Task.WhenAny(exited, windowEnd) == exited || !windowEnd.IsCompletedSuccessfully)
                            {
                                break;
                            }
                            // A read that meets the child's own write is no reading: on Windows the child
                            // replaces the file by copying when a reader holds it open. Read again in a second.
                            // A second unreadable read in a row is no new line, since a child that never
                            // writes its file would otherwise hold the logs for good.
                            var progress = await ReadProgressFileAsync(progressPath);
                            if (progress is null && !readAgain)
                            {
                                readAgain = true;
                                continue;
                            }
                            readAgain = false;
                            TimeSpan processorTime = processorTimeSeen;
                            try
                            {
                                processorTime = process.TotalProcessorTime;
                            }
                            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                            {
                                // The child is gone, so it used no more processor time.
                            }
                            if (progress?.LinesParsed > linesSeen
                                || processorTime - processorTimeSeen >= TimeSpan.FromSeconds(1))
                            {
                                linesSeen = Math.Max(linesSeen, progress?.LinesParsed ?? 0);
                                processorTimeSeen = processorTime;
                                windowEndsAtUtc = _clock.GetUtcNow() + _livePassStallWindow;
                                continue;
                            }

                            stoppedAtLimit = true;
                            _logger.LogWarning(
                                "Live log pass for datasource '{DatasourceName}' read no new lines for {Window}; asking it to stop",
                                datasourceName, _livePassStallWindow);
                            try
                            {
                                await process.StandardInput.WriteLineAsync("CANCEL");
                                await process.StandardInput.FlushAsync();
                            }
                            catch (Exception ex) when (ex is IOException or InvalidOperationException)
                            {
                                // The child exited between the check and the write, or a stop that arrived
                                // during the read already wrote CANCEL and closed its input.
                            }
                            // The same 5 s wait the app gives every stopped Rust child before it kills it.
                            if (await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(5), _clock, waitStop.Token)) != exited)
                            {
                                _operationTracker.CancelOperation(ownerOperationId!.Value);
                            }
                            break;
                        }
                        waitStop.Cancel();
                        await exited;
                    }
                    else
                    {
                        await process.WaitForExitAsync(processingToken);
                    }

                    cancelRequestedDuringRun = processingToken.IsCancellationRequested;

                    _logger.LogInformation("Rust processor exited with code {ExitCode}", process.ExitCode);

                    await _rustProcessHelper.AwaitOutputTasksAsync(stdoutTask, stderrTask, TimeSpan.FromSeconds(5));

                    monitorCts.Cancel();
                    if (_progressMonitorTask != null)
                    {
                        try
                        {
                            await _progressMonitorTask;
                        }
                        catch (OperationCanceledException) when (monitorCts.IsCancellationRequested)
                        {
                            // Expected
                        }
                    }

                    return process.ExitCode;
                },
                processLabel: "log_processor",
                cancellationToken: processingToken);

            // The polled progress file is the single authority on the run outcome. The
            // typed terminal_status decides success/warning/partial/failure; "canceled"
            // additionally requires that this host asked for the stop, by a cancel or at a stall.
            finalProgress = await ReadProgressFileAsync(progressPath);
            var hasTerminalCheckpoint = IsValidTerminalCheckpoint(finalProgress);
            var wasCanceled = (cancelRequestedDuringRun || stoppedAtLimit) &&
                ((hasTerminalCheckpoint && finalProgress!.TerminalStatus == "canceled") ||
                 finalProgress?.Status == OperationStatus.Canceled.ToWireString() ||
                 exitCode != 0);

            if (finalProgress is not null)
            {
                await riotMappingRun.ReportAsync(
                    finalProgress.RiotHostsProcessed,
                    finalProgress.RiotHostsMapped,
                    finalProgress.PercentComplete);
            }

            var riotSuccess = exitCode == 0
                && hasTerminalCheckpoint
                && finalProgress!.TerminalStatus is "completed" or "completed_with_warnings";
            // Warnings still count as success, but they stop the run claiming there was nothing to
            // resolve when it in fact tried and got nowhere.
            var riotCompletedCleanly = exitCode == 0
                && hasTerminalCheckpoint
                && finalProgress!.TerminalStatus is "completed";
            if (!riotSuccess && !wasCanceled)
            {
                _logger.LogWarning(
                    "Log processing under a Riot mapping run ended with terminal status {TerminalStatus} and exit code {ExitCode}",
                    finalProgress?.TerminalStatus,
                    exitCode);
            }
            var riotError = riotSuccess || wasCanceled ? null : "signalr.logProcessing.failed";
            await riotMappingRun.CompleteAsync(
                riotSuccess,
                wasCanceled,
                // No attribution: this run's token is linked to the host's, so a shutdown mid-run
                // reaches here identically to someone pressing cancel.
                wasCanceled ? null : riotError,
                riotCompletedCleanly);

            // Committed rows become visible NOW, before any cancellation/partial/success
            // branching and before the post-passes below (the Epic/Blizzard/Xbox
            // resolves each emit their own conditional refresh when they change rows). A
            // partial or canceled run whose earlier batches committed still exposes that
            // data here without ever being reported as a completed operation.
            var refreshSatisfied = SatisfiesDownloadsRefresh(finalProgress);
            // Prefill rows are marked before the refresh below, so the dashboard's next read
            // already leaves them out. Its own catch: a failed marking must never cost the
            // refresh, the checkpoint save or the cancel cleanup that follow. This runs before
            // the interactive and live branches split, so it covers both. A canceled, stalled,
            // partial or failed pass still marks, but records no start time: lines it did not
            // reach may belong to runs that ended before it began. riotSuccess above is that test for
            // every pass, Riot run or not: exit 0 with a completed terminal checkpoint.
            try
            {
                var prefillSessions = _serviceProvider.GetRequiredService<PrefillSessionService>();
                var generation = prefillSessions.MarkingResetGeneration;
                if (generation != _markingResetGenerationSeen)
                {
                    _stateService.ClearPrefillMarkingCursors();
                    _markingResetGenerationSeen = generation;
                }
                // The address the cache logged for each new run's tagged request; rows ingested before it
                // arrived are marked in this pass. It is read whatever riotSuccess says: the Rust child wrote
                // its rows before it exited, and an address is written once.
                var measured = await prefillSessions.ReadMeasuredAddressesAsync(datasourceName, CancellationToken.None);
                var cursor = await prefillSessions.MarkPrefillRowsAsync(datasourceName, riotSuccess ? ingestStartedUtc : null,
                    _stateService.GetPrefillMarkingCursorUtc(datasourceName), measured.Addresses, CancellationToken.None);
                // Written only after the marking returned, so a failed marking finds the same hits next pass.
                await prefillSessions.CommitMeasuredAddressesAsync(measured, CancellationToken.None);
                PrefillDaemonServiceBase.ApplyMeasuredAddresses(_serviceProvider, measured.Addresses);
                // A reset during the pass means the runs it read may have changed; the next pass starts over.
                if (cursor is DateTime value)
                {
                    if (MarkingCursorWriting is not null)
                    {
                        await MarkingCursorWriting();
                    }
                    prefillSessions.SetMarkingCursorUnlessReset(_stateService, datasourceName, value, generation);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Prefill row marking failed after an accepted log-processing checkpoint for datasource {DatasourceName}",
                    datasourceName);
            }
            try
            {
                await NotifyCommittedDownloadsAsync(finalProgress);
                refreshSatisfied |= HasCommittedDownloads(finalProgress);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Downloads refresh failed after an accepted log-processing checkpoint for datasource {DatasourceName}",
                    datasourceName);
            }
            if (hasTerminalCheckpoint)
            {
                await SaveProcessingSourceAsync(
                    repairOwner,
                    ownerOperationId!.Value,
                    datasourceName,
                    finalProgress!,
                    refreshSatisfied);
            }

            if (wasCanceled)
            {
                await logLock.DisposeAsync();
                _logger.LogInformation("Processing was canceled (exit code: {ExitCode}, progress: {Progress}%)",
                    exitCode, finalProgress?.PercentComplete ?? 0);

                // Complete the operation with cancellation status. The single terminal
                // LogProcessingComplete event is emitted by the onTerminalEmit closure (interactive
                // ops only); snapshot the final metrics by value first so the closure can read them.
                if (ownerOperationId.HasValue && shouldFinalizeOperation)
                {
                    terminalMetrics = new LogProcessingTerminalMetrics(
                        EntriesProcessed: hasTerminalCheckpoint ? finalProgress!.EntriesSaved : 0,
                        LinesProcessed: hasTerminalCheckpoint ? finalProgress!.LinesParsed : 0,
                        Elapsed: null,
                        Message: "signalr.generic.canceled",
                        StageKey: null);
                    terminalMetrics = await FinishProcessingRepairAsync(
                        repairOwner!,
                        ownerOperationId.Value,
                        terminalMetrics,
                        success: false,
                        canceled: true,
                        error: null);
                    repairFinished = true;
                    _operationTracker.CompleteOperation(ownerOperationId.Value, false, "signalr.generic.canceled", canceled: true, onCompleting: operation => operation.Metadata = terminalMetrics);
                }

                return false;
            }

            if (exitCode == 0)
            {
                // Check if Rust reported a failure status despite exit code 0
                // This catches edge cases where errors were logged but the process still exited cleanly
                if (finalProgress?.Status == OperationStatus.Failed.ToWireString() ||
                    (hasTerminalCheckpoint && finalProgress!.TerminalStatus == "failed"))
                {
                    await logLock.DisposeAsync();
                    _logger.LogError("Rust processor exited with code 0 but reported failure: {StageKey}", finalProgress!.StageKey);

                    // Snapshot failure metrics for the onTerminalEmit closure, then complete the op
                    // (CompleteOperation fires the single terminal LogProcessingComplete event).
                    if (ownerOperationId.HasValue && shouldFinalizeOperation)
                    {
                        terminalMetrics = new LogProcessingTerminalMetrics(
                            EntriesProcessed: 0,
                            LinesProcessed: finalProgress.LinesParsed,
                            Elapsed: null,
                            Message: "signalr.logProcessing.failed",
                            StageKey: finalProgress.StageKey);
                        terminalMetrics = await FinishProcessingRepairAsync(
                            repairOwner!,
                            ownerOperationId.Value,
                            terminalMetrics,
                            success: false,
                            canceled: false,
                            error: "signalr.logProcessing.failed");
                        repairFinished = true;
                        _operationTracker.CompleteOperation(ownerOperationId.Value, false, "signalr.logProcessing.failed", onCompleting: operation => operation.Metadata = terminalMetrics);
                    }

                    return false;
                }

                // Exit code 0 without a valid terminal checkpoint means the processor died
                // between its last progress tick and its terminal write (or an incompatible
                // binary is installed). Positions must NOT be persisted from a non-terminal
                // snapshot, so this is a failure, not a quiet success.
                if (!hasTerminalCheckpoint)
                {
                    await logLock.DisposeAsync();
                    _logger.LogError(
                        "Rust processor exited with code 0 but left no valid terminal checkpoint (schema {Schema}, terminal '{Terminal}')",
                        finalProgress?.SchemaVersion ?? 0, finalProgress?.TerminalStatus ?? "<none>");
                    if (ownerOperationId.HasValue && shouldFinalizeOperation)
                    {
                        terminalMetrics = new LogProcessingTerminalMetrics(
                            EntriesProcessed: 0,
                            LinesProcessed: 0,
                            Elapsed: null,
                            Message: "signalr.logProcessing.failed",
                            StageKey: null);
                        terminalMetrics = await FinishProcessingRepairAsync(
                            repairOwner!,
                            ownerOperationId.Value,
                            terminalMetrics,
                            success: false,
                            canceled: false,
                            error: "signalr.logProcessing.failed");
                        repairFinished = true;
                        _operationTracker.CompleteOperation(ownerOperationId.Value, false,
                            "signalr.logProcessing.failed", onCompleting: operation => operation.Metadata = terminalMetrics);
                    }
                    return false;
                }

                // A partial run saved the entries of every file that read cleanly and the positions it
                // reached, so it completes with a warning naming the files that had errors.
                if (finalProgress!.TerminalStatus == "partial")
                {
                    // Rust reports what it read for each reached stem. A rotated member error can
                    // lower that value, while a current-file or database error never publishes a
                    // value below the pass's start. Saving the map avoids replaying completed files.
                    var mergedPositions = MergedSourcePositions(datasourceName!, finalProgress, completed: false);
                    // A run that read a log counts as a pass like a completed one; a run that read none, or
                    // that the database stopped, does not open the scans that need an import.
                    if (finalProgress.DatabaseError is null && ReadALog(finalProgress, startPositions))
                    {
                        _stateService.RecordLogIngestPass(
                            datasourceName!,
                            mergedPositions,
                            mergedPositions is null ? null : finalProgress.TotalLines,
                            IngestDiagnosticsFor(finalProgress, startPositions));
                    }
                    else
                    {
                        PersistIngestDiagnostics(datasourceName!, finalProgress, startPositions);
                        if (mergedPositions != null)
                        {
                            _stateService.SetLogSourcePositions(datasourceName!, mergedPositions);
                        }
                    }
                    await logLock.DisposeAsync();

                    // A database error stopped every source, so the files after it were never read and no
                    // log file is to blame. A pass that saved entries before the error worked, with errors:
                    // it completes amber naming the error; one that saved none fails with it. Either way it
                    // keeps the positions it reached, so the next pass reads on from them.
                    if (finalProgress.DatabaseError is { } databaseError)
                    {
                        _logger.LogError("Log processing stopped by a database error: {Error}", databaseError);
                        if (ownerOperationId.HasValue && shouldFinalizeOperation)
                        {
                            var savedSome = finalProgress.EntriesSaved > 0;
                            terminalMetrics = new LogProcessingTerminalMetrics(
                                EntriesProcessed: finalProgress.EntriesSaved,
                                LinesProcessed: finalProgress.LinesParsed,
                                Elapsed: null,
                                Message: savedSome ? databaseError : "signalr.logProcessing.failedForDatasourceWithError",
                                StageKey: null)
                            {
                                Datasource = savedSome ? null : datasourceName,
                                DatabaseError = savedSome ? null : databaseError
                            };
                            terminalMetrics = await FinishProcessingRepairAsync(
                                repairOwner!,
                                ownerOperationId.Value,
                                terminalMetrics,
                                success: savedSome,
                                canceled: false,
                                error: savedSome ? null : "signalr.logProcessing.failedForDatasourceWithError");
                            repairFinished = true;
                            if (savedSome)
                            {
                                await repairOwner!.SetRunWarningAsync(
                                    ownerOperationId.Value,
                                    DatabaseErrorAfterSavingWarning(finalProgress.EntriesSaved, databaseError));
                            }
                            _operationTracker.CompleteOperation(
                                ownerOperationId.Value,
                                savedSome,
                                savedSome ? null : "signalr.logProcessing.failedForDatasourceWithError",
                                onCompleting: operation =>
                                {
                                    operation.Metadata = terminalMetrics;
                                    operation.FailedDatasource = terminalMetrics.Datasource;
                                    operation.DatabaseError = terminalMetrics.DatabaseError;
                                });
                        }
                        return false;
                    }

                    var partialMessage =
                        $"Log processing finished with {finalProgress.FilesWithErrors.Count} file error(s); " +
                        $"{finalProgress.EntriesSaved} entries were saved";
                    _logger.LogWarning("{Message}: {Files}", partialMessage,
                        string.Join("; ", finalProgress.FilesWithErrors));
                    batch?.FailedFiles.AddRange(finalProgress.FilesWithErrors);
                    // The entries the clean files saved get the same naming as a completed pass's.
                    await RunPostPassesAsync(finalProgress.EntriesSaved, liveIngest);
                    if (ownerOperationId.HasValue && shouldFinalizeOperation)
                    {
                        terminalMetrics = new LogProcessingTerminalMetrics(
                            EntriesProcessed: finalProgress.EntriesSaved,
                            LinesProcessed: finalProgress.LinesParsed,
                            Elapsed: null,
                            Message: partialMessage,
                            StageKey: "signalr.logProcessing.complete");
                        terminalMetrics = await FinishProcessingRepairAsync(
                            repairOwner!,
                            ownerOperationId.Value,
                            terminalMetrics,
                            success: true,
                            canceled: false,
                            error: null);
                        repairFinished = true;
                        await repairOwner!.SetRunWarningAsync(
                            ownerOperationId.Value,
                            SkippedLogFilesWarning(finalProgress.FilesWithErrors, finalProgress.EntriesSaved));
                        _operationTracker.CompleteOperation(ownerOperationId.Value, true, onCompleting: operation => operation.Metadata = terminalMetrics);
                    }
                    childSucceeded = true;
                    // The live monitor keeps the log sizes it remembers on false and tries again, so a log whose
                    // rights are corrected is read without a new line in any log.
                    return !(liveIngest && finalProgress.SavedNothingBesideRefusedLog);
                }

                // Success is an ALLOWLIST, not "anything that wasn't rejected": a checkpoint
                // that says canceled without this host having requested cancellation (or any
                // future terminal value) must never persist positions or report success.
                if (finalProgress.TerminalStatus is not ("completed" or "completed_with_warnings"))
                {
                    PersistIngestDiagnostics(datasourceName!, finalProgress, startPositions);
                    await logLock.DisposeAsync();
                    var unexpectedMessage =
                        $"Log processing ended with unexpected status '{finalProgress.TerminalStatus}'";
                    _logger.LogError("{Message}", unexpectedMessage);
                    if (ownerOperationId.HasValue && shouldFinalizeOperation)
                    {
                        terminalMetrics = new LogProcessingTerminalMetrics(
                            EntriesProcessed: finalProgress.EntriesSaved,
                            LinesProcessed: finalProgress.LinesParsed,
                            Elapsed: null,
                            Message: "signalr.logProcessing.failed",
                            StageKey: null);
                        terminalMetrics = await FinishProcessingRepairAsync(
                            repairOwner!,
                            ownerOperationId.Value,
                            terminalMetrics,
                            success: false,
                            canceled: false,
                            error: "signalr.logProcessing.failed");
                        repairFinished = true;
                        _operationTracker.CompleteOperation(ownerOperationId.Value, false, "signalr.logProcessing.failed", onCompleting: operation => operation.Metadata = terminalMetrics);
                    }
                    return false;
                }

                // Normal completion - send completion with actual data
                if (finalProgress != null)
                {
                    var mergedPositions = MergedSourcePositions(datasourceName!, finalProgress, completed: true);
                    var diagnostics = IngestDiagnosticsFor(finalProgress, startPositions);
                    _stateService.RecordLogIngestPass(
                        datasourceName!,
                        mergedPositions,
                        mergedPositions is null ? null : finalProgress.TotalLines,
                        diagnostics);
                    // The post-passes and the repair below touch no log file or position, so a
                    // waiting step runs beside them.
                    await logLock.DisposeAsync();

                    // A live pass sends no final progress, for the same load reason as its started event.
                    if (!liveIngest)
                    {
                        var finalPercent = ScaleBatchProgress(batch, 100);
                        var finalEntries = (batch?.EntriesProcessed ?? 0) +
                            Math.Max(batch?.CurrentEntriesProcessed ?? 0, finalProgress.EntriesSaved);
                        var finalLines = (batch?.LinesProcessed ?? 0) +
                            Math.Max(batch?.CurrentLinesProcessed ?? 0, finalProgress.LinesParsed);
                        var finalTotalLines = (batch?.TotalLines ?? 0) +
                            Math.Max(batch?.CurrentTotalLines ?? 0, finalProgress.TotalLines);
                        var finalBytes = (batch?.BytesProcessed ?? 0) +
                            Math.Max(batch?.CurrentBytesProcessed ?? 0, finalProgress.BytesProcessed);
                        var finalTotalBytes = (batch?.TotalBytes ?? 0) +
                            Math.Max(batch?.CurrentTotalBytes ?? 0, finalProgress.TotalBytes);

                        await _notifications.NotifyAllAsync(SignalREvents.LogProcessingProgress, new
                        {
                            OperationId = ownerOperationId,
                            PercentComplete = finalPercent,
                            Status = batch is null ? OperationStatus.Completed : OperationStatus.Running,
                            StageKey = "signalr.logProcessing.complete",
                            Context = new Dictionary<string, object?>(),
                            TotalLines = finalTotalLines,
                            LinesParsed = finalLines,
                            EntriesSaved = finalEntries,
                            MbProcessed = Math.Round(finalBytes / (1024.0 * 1024.0), 1),
                            MbTotal = Math.Round(finalTotalBytes / (1024.0 * 1024.0), 1)
                        });
                    }
                }

                await RunPostPassesAsync(finalProgress!.EntriesSaved, liveIngest);

                if (!liveIngest && shouldFinalizeOperation)
                {
                    // Snapshot success metrics for the onTerminalEmit closure (the single terminal
                    // event fires from CompleteOperation below).
                    var finalElapsed = DateTime.UtcNow - startTime;
                    var completionMessage = finalProgress?.TerminalStatus == "completed_with_warnings"
                        ? $"Log processing completed with warnings: {finalProgress.UnparsedLines} unrecognized line(s), " +
                          $"{finalProgress.HintlessHttpDetailedLines} line(s) without a service, " +
                          $"{finalProgress.InvalidEncodingLines} line(s) with invalid encoding"
                        : "Log processing completed successfully";
                    terminalMetrics = new LogProcessingTerminalMetrics(
                        EntriesProcessed: finalProgress?.EntriesSaved ?? 0,
                        LinesProcessed: finalProgress?.LinesParsed ?? 0,
                        Elapsed: Math.Round(finalElapsed.TotalMinutes, 1),
                        Message: completionMessage,
                        StageKey: "signalr.logProcessing.complete");
                }

                // Complete the operation successfully. No trailing refresh for a live pass: the
                // committed-boundary DownloadsRefresh already fired, and the mapping passes emit
                // their own conditional refreshes when they change rows.
                if (ownerOperationId.HasValue && shouldFinalizeOperation)
                {
                    terminalMetrics = await FinishProcessingRepairAsync(
                        repairOwner!,
                        ownerOperationId.Value,
                        terminalMetrics,
                        success: true,
                        canceled: false,
                        error: null);
                    repairFinished = true;
                    _operationTracker.CompleteOperation(ownerOperationId.Value, true, onCompleting: operation => operation.Metadata = terminalMetrics);
                }

                childSucceeded = true;
                return true;
            }
            else
            {
                await logLock.DisposeAsync();
                // Non-zero exit code but not canceled - this is an actual error
                _logger.LogError("Rust processor failed with exit code {ExitCode}", exitCode);

                // Snapshot error metrics for the onTerminalEmit closure, then complete the op
                // (CompleteOperation fires the single terminal LogProcessingComplete event).
                if (ownerOperationId.HasValue && shouldFinalizeOperation)
                {
                    terminalMetrics = new LogProcessingTerminalMetrics(
                        EntriesProcessed: 0,
                        LinesProcessed: 0,
                        Elapsed: null,
                        Message: "signalr.logProcessing.failed",
                        StageKey: null);
                    terminalMetrics = await FinishProcessingRepairAsync(
                        repairOwner!,
                        ownerOperationId.Value,
                        terminalMetrics,
                        success: false,
                        canceled: false,
                        error: "signalr.logProcessing.failed");
                    repairFinished = true;
                    _operationTracker.CompleteOperation(ownerOperationId.Value, false, "signalr.logProcessing.failed", onCompleting: operation => operation.Metadata = terminalMetrics);
                }

                return false;
            }
        }
        catch (OperationCanceledException)
        {
            // Null when the cancel came before the grant, for example while waiting at the lock.
            if (logLock is not null)
            {
                await logLock.DisposeAsync();
            }
            _logger.LogInformation("Log processing was canceled for datasource '{DatasourceName}'", datasourceName);

            // This run's own id. It is null only when the cancellation arrived before the operation
            // was registered; a universal force-kill that already completed the run is caught by the
            // status check below instead.
            var cancelOpId = ownerOperationId;

            // If a universal force-kill already completed this op, suppress the duplicate SignalR completion + CompleteOperation so only ONE
            // terminal event is emitted.
            var alreadyTerminal = !cancelOpId.HasValue
                || _operationTracker.GetOperation(cancelOpId.Value)?.Status.IsTerminal() == true;

            if (!alreadyTerminal && cancelOpId.HasValue)
            {
                if (shouldFinalizeOperation)
                {
                    // Snapshot the canceled message for the onTerminalEmit closure, then complete
                    // (CompleteOperation fires the single terminal LogProcessingComplete event).
                    terminalMetrics = new LogProcessingTerminalMetrics(
                        EntriesProcessed: 0,
                        LinesProcessed: 0,
                        Elapsed: null,
                        Message: "signalr.generic.canceled",
                        StageKey: null);
                    if (repairPrepared && !repairFinished)
                    {
                        terminalMetrics = await FinishProcessingRepairAsync(
                            repairOwner!,
                            cancelOpId.Value,
                            terminalMetrics,
                            success: false,
                            canceled: true,
                            error: null);
                        repairFinished = true;
                    }
                    _operationTracker.CompleteOperation(cancelOpId.Value, false, "signalr.generic.canceled", canceled: true, onCompleting: operation => operation.Metadata = terminalMetrics);
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            if (logLock is not null)
            {
                await logLock.DisposeAsync();
            }
            _logger.LogError(ex, "Error starting Rust log processor");

            RunWarning? failureReason = ScheduledServiceBase.RefusalReason(ex);
            if (batch is not null && batch.FailedDatasourceName is null)
            {
                batch.FailureReason = failureReason;
            }

            // Snapshot error metrics for the onTerminalEmit closure, then complete the op
            // (CompleteOperation fires the single terminal LogProcessingComplete event).
            if (ownerOperationId.HasValue && shouldFinalizeOperation)
            {
                string message = failureReason is null ? "signalr.logProcessing.failed" : failureReason.StageKey;
                terminalMetrics = new LogProcessingTerminalMetrics(
                    EntriesProcessed: 0,
                    LinesProcessed: 0,
                    Elapsed: null,
                    Message: message,
                    StageKey: null)
                {
                    FailureReason = failureReason
                };
                if (repairPrepared && !repairFinished)
                {
                    terminalMetrics = await FinishProcessingRepairAsync(
                        repairOwner!,
                        ownerOperationId.Value,
                        terminalMetrics,
                        success: false,
                        canceled: false,
                        error: message);
                    repairFinished = true;
                }
                _operationTracker.CompleteOperation(
                    ownerOperationId.Value,
                    false,
                    message,
                    onCompleting: operation =>
                    {
                        operation.Metadata = terminalMetrics;
                        operation.FailureReason = failureReason;
                    });
            }

            return false;
        }
        finally
        {
            // Null when the pass failed or was canceled before its checkpoint was read.
            onFinished?.Invoke(finalProgress);

            if (logLock is not null)
            {
                await logLock.DisposeAsync();
            }

            if (riotMappingRun is not null)
            {
                await riotMappingRun.DisposeAsync();
            }

            if (batch is not null)
            {
                RecordBatchChild(batch, datasourceName!, childSucceeded, finalProgress);
            }

            if (shouldFinalizeOperation)
            {
                // Tears down only the state this run installed. A run that passed the re-entry guard
                // once this one freed the busy flag has registered its own operation and its own
                // cancellation source; disposing those here would leave that run with no way to be
                // canceled.
                EndOperation(ownerOperationId);
            }
            else if (_currentOperationId == ownerOperationId)
            {
                _currentDatasourceName = null;
                _currentProgressPath = null;
            }

            // Last: a pass waiting on this run starts only after the state above is free.
            hold?.Dispose();
        }
    }

    /// <summary>
    /// Registers a hidden LogProcessing run while reset-to-end counts the logs under the Rows lock,
    /// so every path that asks the conflict checker sees the count.
    /// </summary>
    internal Guid BeginResetToEndRun() =>
        _operationTracker.RegisterOperation(
            OperationType.LogProcessing,
            "Reset log position to end",
            new CancellationTokenSource(),
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual));

    /// <summary>
    /// Completes the hidden LogProcessing run registered by <see cref="BeginResetToEndRun"/>.
    /// </summary>
    internal void EndResetToEndRun(Guid runId) =>
        _operationTracker.CompleteOperation(runId, success: true);

    private Task MonitorProgressAsync(
        string progressPath,
        bool emitLogProgress,
        RiotMappingRunReporter riotMappingRun,
        Guid operationId,
        LogProcessingBatchState? batch,
        CancellationToken cancellationToken)
    {
        var loggedWarnings = new HashSet<string>();
        var loggedErrors = new HashSet<string>();

        var monitor = new RustProgressMonitor<LogProcessingProgress>(_rustProcessHelper, _logger);
        return monitor.MonitorAsync(progressPath, async (LogProcessingProgress progress) =>
        {
            await riotMappingRun.ReportAsync(
                progress.RiotHostsProcessed,
                progress.RiotHostsMapped,
                progress.PercentComplete);

            if (!emitLogProgress)
            {
                return;
            }

            // Log any new warnings
            foreach (var warning in progress.Warnings)
            {
                if (loggedWarnings.Add(warning))
                {
                    _logger.LogWarning("[Rust] {Warning}", warning);
                }
            }

            // Log any new errors
            foreach (var error in progress.Errors)
            {
                if (loggedErrors.Add(error))
                {
                    _logger.LogError("[Rust] {Error}", error);
                }
            }

            var percentComplete = ScaleBatchProgress(batch, progress.PercentComplete);
            var totalLines = progress.TotalLines;
            var linesProcessed = progress.LinesParsed;
            var entriesProcessed = progress.EntriesSaved;
            var bytesProcessed = progress.BytesProcessed;
            var totalBytes = progress.TotalBytes;
            if (batch is not null)
            {
                batch.CurrentEntriesProcessed = Math.Max(batch.CurrentEntriesProcessed, progress.EntriesSaved);
                batch.CurrentLinesProcessed = Math.Max(batch.CurrentLinesProcessed, progress.LinesParsed);
                batch.CurrentTotalLines = Math.Max(batch.CurrentTotalLines, progress.TotalLines);
                batch.CurrentBytesProcessed = Math.Max(batch.CurrentBytesProcessed, progress.BytesProcessed);
                batch.CurrentTotalBytes = Math.Max(batch.CurrentTotalBytes, progress.TotalBytes);
                totalLines = batch.TotalLines + batch.CurrentTotalLines;
                linesProcessed = batch.LinesProcessed + batch.CurrentLinesProcessed;
                entriesProcessed = batch.EntriesProcessed + batch.CurrentEntriesProcessed;
                bytesProcessed = batch.BytesProcessed + batch.CurrentBytesProcessed;
                totalBytes = batch.TotalBytes + batch.CurrentTotalBytes;
            }

            var mbTotal = totalBytes / (1024.0 * 1024.0);
            var mbProcessed = bytesProcessed / (1024.0 * 1024.0);

            var accepted = false;
            var metrics = new LogProcessingTerminalMetrics(entriesProcessed, linesProcessed,
                null, null, progress.StageKey);
            _operationTracker.UpdateProgress(operationId, percentComplete, progress.StageKey ?? "",
                onProgress: operation =>
                {
                    operation.Metadata = metrics;
                    accepted = true;
                });
            if (!accepted) return;

            // Send progress update via SignalR with standardized format
            await _notifications.NotifyAllAsync(SignalREvents.LogProcessingProgress, new
            {
                OperationId = operationId,
                PercentComplete = percentComplete,
                Status = OperationStatus.Running,
                StageKey = progress.StageKey,
                Context = progress.Context,
                TotalLines = totalLines,
                LinesParsed = linesProcessed,
                EntriesSaved = entriesProcessed,
                MbProcessed = Math.Round(mbProcessed, 1),
                MbTotal = Math.Round(mbTotal, 1)
            });
        }, cancellationToken);
    }

    private async Task<LogProcessingProgress?> ReadProgressFileAsync(string progressPath)
    {
        return await _rustProcessHelper.ReadProgressFileAsync<LogProcessingProgress>(progressPath);
    }

    /// <summary>
    /// Persists the run's diagnostic counters. Warning-clear rule: an anomaly-free run
    /// only overwrites (and thereby clears) previous warnings when it examined meaningful
    /// new input — a no-op run must never launder away a standing warning. "New input" is
    /// judged per stem (one stem growing while another shrinks must still count), and an
    /// incomplete final record is a real observation worth recording too.
    /// </summary>
    private void PersistIngestDiagnostics(
        string datasourceName, LogProcessingProgress progress, Dictionary<string, long> startPositions)
    {
        var diagnostics = IngestDiagnosticsFor(progress, startPositions);
        if (diagnostics != null)
        {
            _stateService.SetLogIngestDiagnostics(datasourceName, diagnostics);
        }
    }

    private static LogIngestDiagnostics? IngestDiagnosticsFor(
        LogProcessingProgress progress,
        Dictionary<string, long> startPositions)
    {
        var examinedNewInput = progress.SourcePositions.Count > 0
            ? progress.SourcePositions.Any(kvp =>
                kvp.Value > startPositions.GetValueOrDefault(kvp.Key, 0))
            : progress.LinesParsed > startPositions.Values.Sum();
        // IncompleteFinalRecords is deliberately NOT an anomaly trigger: a live file is
        // mid-line almost every tick, and letting that overwrite counters would clear a
        // standing warning without meaningful new input. It still persists (and displays)
        // whenever a run qualifies through the conditions below.
        var hasAnomalies = progress.UnparsedLines > 0
            || progress.HintlessHttpDetailedLines > 0
            || progress.InvalidEncodingLines > 0
            || progress.FilesWithErrors.Count > 0;

        if (!hasAnomalies && !examinedNewInput)
        {
            return null;
        }

        return new LogIngestDiagnostics
        {
            Layout = progress.Layout,
            TerminalStatus = progress.TerminalStatus,
            UnparsedLines = progress.UnparsedLines,
            HintlessHttpDetailedLines = progress.HintlessHttpDetailedLines,
            SkippedFallbackLines = progress.SkippedFallbackLines,
            InvalidEncodingLines = progress.InvalidEncodingLines,
            RecognizedIgnoredLines = progress.RecognizedIgnoredLines,
            IncompleteFinalRecords = progress.IncompleteFinalRecords,
            FilesWithErrors = new List<string>(progress.FilesWithErrors),
            LastRunUtc = DateTime.UtcNow
        };
    }

    private Dictionary<string, long>? MergedSourcePositions(
        string datasourceName,
        LogProcessingProgress progress,
        bool completed)
    {
        if (progress.SourcePositions.Count == 0)
        {
            return null;
        }

        var mergedPositions = _stateService.GetLogSourcePositions(datasourceName);
        HashSet<string> stemsWithFileErrors = StemsWithFileErrors(progress);
        foreach (var (stem, offset) in progress.SourcePositions)
        {
            // A pass reports a series once it reaches it, so one at 0 with no file error is empty and
            // gets no key: a stored 0 would read as a missing series once its empty file is gone.
            // A partial pass keeps the 0 of a series with a file error, which can hold unread records.
            if (offset == 0 && (completed || !stemsWithFileErrors.Contains(stem)))
            {
                mergedPositions.Remove(stem);
            }
            else
            {
                mergedPositions[stem] = offset;
            }
        }

        return mergedPositions;
    }

    private static HashSet<string> StemsWithFileErrors(LogProcessingProgress progress)
    {
        // Each entry is "<path>: <message>". The path and the message can both hold ": ", and a folder
        // name can end on a log file name, so the cut is the last one whose path ends on a log file name.
        // A message names a path only when it is the same file's own path.
        var stemsWithFileErrors = new HashSet<string>();
        foreach (var entry in progress.FilesWithErrors)
        {
            for (var cut = entry.LastIndexOf(": ", StringComparison.Ordinal); cut > 0;
                cut = entry.LastIndexOf(": ", cut - 1, StringComparison.Ordinal))
            {
                if (LogSourceLayout.LogicalStem(Path.GetFileName(entry[..cut])) is { } stem)
                {
                    stemsWithFileErrors.Add(stem);
                    break;
                }
            }
        }
        return stemsWithFileErrors;
    }

    /// <summary>
    /// True when a partial run read at least one log. The line count proves nothing: it also holds the records an
    /// earlier run read from a log that does not open now. A series the run reached has a position even when none
    /// of its logs opened, and the fallback series, which is never imported, names no error then.
    /// </summary>
    private static bool ReadALog(LogProcessingProgress progress, Dictionary<string, long> startPositions)
    {
        // Every file with an error that is not left unread was read up to its damaged part.
        if (progress.EntriesSaved > 0
            || progress.SavedNothingBesideRefusedLog
            || progress.FilesLeftUnread < progress.FilesWithErrors.Count)
        {
            return true;
        }

        HashSet<string> stemsWithFileErrors = StemsWithFileErrors(progress);
        return progress.SourcePositions.Any(source =>
            source.Key != "fallback-access.log"
            && (!stemsWithFileErrors.Contains(source.Key)
                || source.Value > startPositions.GetValueOrDefault(source.Key, 0)));
    }

    /// <summary>
    /// Fetches game names for downloads that have a SteamAppId but no GameName.
    /// Image bytes are fetched exclusively by <see cref="GameImageFetchService"/> (3-tier pipeline).
    /// This method only updates GameName, which GameImageFetchService does not enrich.
    /// </summary>
    private async Task<int> FetchMissingGameNamesAsync()
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var maxDownloadId = await context.Downloads.MaxAsync(d => (long?)d.Id) ?? 0;
            if (_steamNamesDrainedAtMaxId == maxDownloadId)
            {
                return 0;
            }

            var steamService = scope.ServiceProvider.GetRequiredService<SteamService>();
            var recentlyFailed = steamService.GetRecentlyFailedAppIds();

            // Find app ids that have downloads without a game name - image bytes are now
            // fetched exclusively by GameImageFetchService (3-tier pipeline). We only update
            // GameName here, since GameImageFetchService does not enrich Download.GameName.
            // Apps whose store lookup failed within the hour are left out so the batch moves on.
            var appIds = await context.Downloads
                .Where(d => d.SteamAppId.HasValue && string.IsNullOrEmpty(d.GameName) && !recentlyFailed.Contains(d.SteamAppId!.Value))
                .Select(d => d.SteamAppId!.Value)
                .Distinct()
                .Take(50)
                .ToListAsync();

            if (appIds.Count == 0)
            {
                _steamNamesDrainedAtMaxId = maxDownloadId;
                return 0;
            }

            // A failed store lookup stores no name, so its rows stay empty and are asked again. An
            // app the query left out does not block the drain marker: it is asked again on the first
            // pass after its failure is an hour old and a new download has cleared the marker. A
            // continuation can add an app id to an old row the same way.
            _logger.LogInformation("Fetching game names for {Count} apps", appIds.Count);

            int updated = 0;
            int named = 0;
            foreach (var appId in appIds)
            {
                try
                {
                    var game = await steamService.GetGameInfoAsync(appId);
                    if (game != null)
                    {
                        updated += await context.Downloads
                            .Where(d => d.SteamAppId == appId && string.IsNullOrEmpty(d.GameName))
                            .ExecuteUpdateAsync(s => s.SetProperty(d => d.GameName, game.Name));
                        named++;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to fetch game info for app {AppId}", appId);
                }
            }

            if (updated > 0)
            {
                _logger.LogInformation("Updated {Count} downloads with game names", updated);

                // NOTE: We do not trigger GameImageFetchService here - it runs on its own schedule
                // and will fetch image bytes after game detection has completed.
                // NOTE: We do not send DownloadsRefresh here - the main completion handler
                // already sends DownloadsRefresh (live ingest) or LogProcessingComplete (interactive).
            }

            _steamNamesDrainedAtMaxId = appIds.Count < 50 && named == appIds.Count ? maxDownloadId : null;
            return updated;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error fetching missing game names - this is non-critical");
            return 0;
        }
    }

    /// <summary>
    /// Sets GameImageUrl on Epic downloads that have been resolved to games but are missing images.
    /// Looks up image URLs from the EpicGameMappings table.
    /// </summary>
    private async Task FetchMissingEpicImagesAsync(bool epicRowsResolvedThisPass)
    {
        try
        {
            using var scopedDb = _serviceProvider.CreateScopedDbContext();
            var maxDownloadId = await scopedDb.DbContext.Downloads.MaxAsync(d => (long?)d.Id) ?? 0;
            var catalog = await scopedDb.DbContext.EpicGameMappings.CountAsync(m => m.ImageUrl != null);
            var catalogSeenUtc = await scopedDb.DbContext.EpicGameMappings
                .Where(m => m.ImageUrl != null)
                .MaxAsync(m => (DateTime?)m.LastSeenAtUtc);
            var scanKey = (MaxDownloadId: maxDownloadId, Catalog: catalog, CatalogSeenUtc: catalogSeenUtc);
            if (!epicRowsResolvedThisPass && _lastEpicImageScan == scanKey)
            {
                return;
            }

            // Find Epic downloads that miss the known image of their game. Without the check for a known image,
            // 100 downloads of games without one would fill every batch and the others would never get theirs.
            var downloadsNeedingImages = await scopedDb.DbContext.Downloads
                .Where(d => d.EpicAppId != null
                    && string.IsNullOrEmpty(d.GameImageUrl)
                    && scopedDb.DbContext.EpicGameMappings.Any(m => m.AppId == d.EpicAppId && m.ImageUrl != null))
                .Take(100)
                .ToListAsync();

            if (downloadsNeedingImages.Count == 0)
            {
                _lastEpicImageScan = scanKey;
                return;
            }

            // Load all Epic game mappings with image URLs for lookup
            var imageLookup = await scopedDb.DbContext.EpicGameMappings
                .Where(m => m.ImageUrl != null)
                .ToDictionaryAsync(m => m.AppId, m => m.ImageUrl);

            var updated = 0;
            foreach (var download in downloadsNeedingImages)
            {
                if (download.EpicAppId != null && imageLookup.TryGetValue(download.EpicAppId, out var imageUrl) && imageUrl != null)
                {
                    download.GameImageUrl = EpicApiDirectClient.EnsureResizeParams(imageUrl);
                    updated++;
                }
            }

            if (updated > 0)
            {
                await scopedDb.DbContext.SaveChangesAsync();
                _logger.LogInformation("Updated {Count} Epic downloads with game images", updated);
            }

            _lastEpicImageScan = updated == 0 ? scanKey : null;
        }
        catch (Exception ex)
        {
            if (epicRowsResolvedThisPass)
            {
                Interlocked.Exchange(ref _epicRowsResolvedPending, 1);
            }

            _logger.LogWarning(ex, "Error fetching missing Epic game images - this is non-critical");
        }
    }

    /// <summary>
    /// Runs after a pass that completed or partly completed has given the logs back: names Epic,
    /// Blizzard and Xbox downloads, then starts the missing-name and image pass in the background. It
    /// reads only saved rows, never a log file.
    /// </summary>
    private async Task RunPostPassesAsync(long entriesSaved, bool liveIngest)
    {
        // Rust processor automatically maps depots during processing (auto_map_depots = 1);
        // game images are fetched from the Steam API in the background task below.

        // Resolve Epic downloads BEFORE the UI refresh so downloads show with game names.
        // This runs unconditionally (not gated on EntriesSaved > 0) because new CDN patterns
        // may have been added since the last run (e.g., a new user contributed patterns),
        // allowing previously unresolved downloads to be matched. The method itself is
        // efficient and no-ops when there are no unresolved Epic downloads.
        try
        {
            using var epicScope = _serviceProvider.CreateScope();
            var epicMappingService = epicScope.ServiceProvider.GetRequiredService<EpicMappingService>();
            var resolved = await epicMappingService.ResolveDownloadsAsync();
            if (resolved > 0)
            {
                Interlocked.Exchange(ref _epicRowsResolvedPending, 1);
                _logger.LogInformation("Resolved {Count} Epic downloads to game names after log processing", resolved);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve Epic downloads (non-fatal)");
        }

        // Resolve Blizzard / Battle.net downloads the same way. Blizzard games are named
        // from the static, compiled-in TACT catalog at ingest, but downloads ingested
        // before a catalog entry existed stay unnamed; re-running the re-map after each
        // log process names them automatically (mirroring Epic above), so no manual
        // "Apply Now" card is needed. The service singleton no-ops when nothing is
        // unresolved and emits its own DownloadsRefresh when it renames rows.
        try
        {
            var battleNetMappingService = _serviceProvider.GetRequiredService<LancacheManager.Core.Services.BattleNet.BattleNetMappingService>();
            // An interactive pass shows the resolve as a background row; a live pass draws
            // nothing unless it fails.
            var resolvedBlizzard = await battleNetMappingService.ResolveDownloadsAsync(
                liveIngest
                    ? new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled)
                    : new RunNotice(NotificationMode.Silent, RunTrigger.Manual));
            if (resolvedBlizzard > 0)
            {
                _logger.LogInformation("Resolved {Count} Blizzard downloads to game names after log processing", resolvedBlizzard);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve Blizzard downloads (non-fatal)");
        }

        // Rust ingest continues rows that ended within five minutes of the log time. The Xbox
        // backfill renames a row only through a conditional update that re-checks that the row
        // is inactive and unnamed at write time.
        try
        {
            var xboxMappingService = _serviceProvider.GetRequiredService<LancacheManager.Core.Services.Xbox.XboxMappingService>();
            var resolvedXbox = await xboxMappingService.ResolveDownloadsAsync();
            if (resolvedXbox > 0)
            {
                _logger.LogInformation("Re-tagged {Count} wsus downloads to Xbox titles after log processing", resolvedXbox);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve Xbox downloads (non-fatal)");
        }

        // Image fetching can run in background as it's not critical for the UI refresh
        _ = Task.Run(async () =>
        {
            if (!await _postPassLock.WaitAsync(0))
            {
                _logger.LogDebug("Skipping image pass after log processing - one is already running");
                return;
            }

            try
            {
                // Brief settle delay so any final DB writes from the Rust process are durable
                // before we fetch images. (The live dashboard-batch cache is invalidated
                // synchronously in the finalize step below, before the UI refresh signal —
                // see InvalidateLiveCache.)
                await Task.Delay(500);

                var namedCount = entriesSaved > 0
                    ? await FetchMissingGameNamesAsync()
                    : 0;
                var epicRowsResolved = Interlocked.Exchange(ref _epicRowsResolvedPending, 0) != 0;
                await FetchMissingEpicImagesAsync(epicRowsResolved);

                // The Rust processor maps depots itself, so the SteamKit2 mapping trigger never
                // fires for games it identified. Start a banner pass when one of them has no
                // stored art yet, instead of leaving it blank until the next scheduled tick.
                try
                {
                    using var imageFetchScope = _serviceProvider.CreateScope();
                    var imageFetchService = imageFetchScope.ServiceProvider.GetRequiredService<GameImageFetchService>();
                    await imageFetchService.StartFetchForMissingArtAsync(
                        namedCount > 0,
                        CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Banner fetch trigger after log processing failed (non-fatal)");
                }
            }
            finally
            {
                _postPassLock.Release();
            }
        });
    }

}
