using System.Runtime.ExceptionServices;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Core.Services;

public partial class CacheManagementService
{
    /// <summary>
    /// Fails closed when any datasource cannot map logical objects to cache keys: every cache
    /// removal and file count requires an unambiguous key scheme across every datasource, rather
    /// than partially deleting a mixed or unknown fleet. The refusal names its reason by key, so
    /// each card shows it in the reader's language.
    /// </summary>
    private void RequireUnambiguousKeyScheme()
    {
        var keyCapabilityDenial = _capabilityService.CheckAllCanMapLogicalObjects();
        if (keyCapabilityDenial != null)
        {
            throw new ValidationException(keyCapabilityDenial) { StageKey = "errors.corruption.keySchemeUnavailable" };
        }
    }

    /// <summary>
    /// The per-datasource removal loop every game-removal flavor (Steam, Epic, named) runs: plans
    /// the datasources, runs the Rust remover once per datasource with scaled progress, then that
    /// datasource's log step, and folds the per-datasource reports into
    /// <paramref name="aggregatedReport"/>. A datasource that fails does not stop the next; when
    /// another finished, the report keeps the game listed. Callers hold the cache lock and do their
    /// own per-service detection cleanup afterwards.
    /// </summary>
    /// <param name="target">The identity argument handed to the Rust binary (app id or game name), already sanitized.</param>
    /// <param name="targetDescription">How log lines name the target (e.g. "game 12345", "Epic game 'X'").</param>
    /// <param name="aggregateExtras">Optional per-datasource fold for report fields only one flavor carries (Steam's depot ids).</param>
    private async Task<GameCacheRemovalReport> RunGameRemovalAcrossDatasourcesAsync(
        string logTag,
        string rustBinaryPath,
        string planDescription,
        string planName,
        string target,
        string targetDescription,
        string rustProcessName,
        string outputReadLabel,
        RemovalSelection removalSelection,
        GameCacheRemovalReport aggregatedReport,
        CancellationToken cancellationToken,
        Func<double, string, Dictionary<string, object?>?, int, long, Task>? onProgress,
        Guid? operationId,
        Action<GameCacheRemovalReport, GameCacheRemovalReport>? aggregateExtras = null)
    {
        _logger.LogInformation("{LogTag} Starting removal for {Target}", logTag, targetDescription);

        // Re-reading every datasource's folders waits no longer than the log mount answers, so a stalled mount
        // does not hold the cache lock.
        await LogMount.AskAsync(() =>
        {
            _datasourceService.RefreshPermissions();
            return true;
        }, string.Join(", ", _datasourceService.GetDatasources().Select(source => source.LogPath)), cancellationToken);
        var executionPlan = PrepareRemovalExecutionPlan(
            logTag,
            rustBinaryPath,
            planDescription,
            planName,
            planName + "_progress",
            target,
            requireWritableLogs: true);
        if (executionPlan.RunnableDatasources.Count == 0)
        {
            throw new InvalidOperationException("No enabled datasource can run this removal");
        }
        if (executionPlan.DatasourcesSkipped > 0)
        {
            throw new InvalidOperationException(
                "Every enabled datasource must pass root and permission preflight before removal");
        }

        removalSelection = removalSelection with
        {
            DatasourceNames = executionPlan.RunnableDatasources
                .Select(execution => execution.Datasource.Name)
                .ToList()
        };
        await ValidateRemovalSelectionAsync(removalSelection, cancellationToken);

        int datasourcesProcessed = 0;
        // A datasource that fails does not stop the others, as in the cache clear: what finished is
        // kept and the card names the datasources that did not finish.
        var failedDatasources = new List<string>();
        Exception? firstFailure = null;
        string? sweepKey = removalSelection is { Kind: RemovalKind.Named, GameKey: { } namedGameKey, Service: { } sweepService }
            ? $"named:{sweepService.ToLowerInvariant()}:{namedGameKey}"
            : null;
        var operationsDirectory = sweepKey != null ? _pathResolver.GetOperationsDirectory() : null;
        ArmedSweep? launchArmed = null;
        if (sweepKey != null)
        {
            _armedSweeps.TryGetValue(sweepKey, out launchArmed);
        }
        var deletedDatasources = new List<(RemovalDatasourceContext Execution, GameCacheRemovalReport Report, long NewestLogEntryIdBefore)>();
        try
        {
            foreach (var execution in executionPlan.RunnableDatasources)
            {
                var datasource = execution.Datasource;
                var sweepFilePath = sweepKey != null
                    ? CountSweepFilePath(operationsDirectory!, sweepKey, datasource.Name)
                    : null;
                try
                {
                    if (operationId.HasValue)
                    {
                        await _operationStateService.StartWorkAsync(
                            operationId.Value,
                            datasource.Name,
                            cancellationToken);
                    }

                    var newestLogEntryIdBefore = await ReadNewestLogEntryIdAsync(cancellationToken);

                    // The binary only deletes cache files; the log lines go in the log-step loop after all deletes.
                    GameCacheRemovalReport dsReport;
                    try
                    {
                        dsReport = await RunRustRemovalProcessAsync<GameRemovalProgress, GameCacheRemovalReport>(
                            logTag,
                            execution,
                            () =>
                            {
                                // One entry per argument, so a game name reaches the remover exactly as stored.
                                List<string> arguments =
                                [
                                    .. RemoverArguments(datasource),
                                    "--skip-db-delete"
                                ];
                                if (operationId.HasValue)
                                {
                                    arguments.AddRange(["--operation-id", operationId.Value.ToString()]);
                                }
                                // The named remover takes a key and the Epic remover an app id; the Steam remover rejects both flags.
                                // `--flag=value` keeps a key that begins with "-" the flag's value.
                                // The named remover also takes the service the rows name, so it removes the
                                // files of the rows this removal deletes and no other service's.
                                if (removalSelection is { Kind: RemovalKind.Named, GameKey: { } gameKey, Service: { } namedService })
                                {
                                    arguments.Add("--game-key=" + gameKey);
                                    arguments.Add("--service=" + namedService);
                                    if (sweepFilePath != null
                                        && launchArmed != null
                                        && _armedSweeps.TryGetValue(sweepKey!, out var armed)
                                        && ReferenceEquals(armed, launchArmed)
                                        && _cacheScanGate.StartDownloadWatch() == armed.WatchStart
                                        && File.Exists(sweepFilePath)
                                        && _cacheScanGate.CheckDownloadRefusal() == null)
                                    {
                                        arguments.AddRange(["--sweep-file", sweepFilePath]);
                                    }
                                }
                                if (removalSelection is { Kind: RemovalKind.Epic, GameKey: { } epicAppId })
                                {
                                    arguments.Add("--epic-app-id=" + epicAppId);
                                }
                                // Every game remover keeps the file of a URL a download logged after this cut
                                // requested, the same cut the log step reads.
                                arguments.Add("--newest-log-entry-id=" + newestLogEntryIdBefore);
                                // clap reads every entry after `--` as a value, so a game name that begins
                                // with "-" is never taken for a flag.
                                arguments.AddRange(["--", datasource.LogPath, datasource.CachePath, target, execution.OutputJsonPath, execution.ProgressJsonPath]);
                                var process = _rustProcessHelper.CreateProcessStartInfo(rustBinaryPath, arguments);
                                _logger.LogInformation("{LogTag} Running removal for datasource '{DatasourceName}': {Binary} {Args}",
                                    logTag, datasource.Name, rustBinaryPath, process.ArgumentList);
                                return process;
                            },
                            rustProcessName,
                            cancellationToken,
                            operationId,
                            async progress =>
                            {
                                if (onProgress != null)
                                {
                                    var scaledProgress = ScaleRemovalProgress(
                                        execution.ExecutionIndex,
                                        execution.TotalConfiguredDatasources,
                                        progress.PercentComplete,
                                        rangeStart: 0d,
                                        rangeEnd: 50d);
                                    await onProgress(
                                        scaledProgress,
                                        progress.StageKey,
                                        progress.Context,
                                        aggregatedReport.CacheFilesDeleted,
                                        checked((long)aggregatedReport.TotalBytesFreed));
                                }
                            },
                            result => _rustProcessHelper.ReadOutputJsonAsync<GameCacheRemovalReport>(
                                result.OutputJsonPath,
                                outputReadLabel));
                    }
                    finally
                    {
                        if (sweepFilePath != null)
                        {
                            await _rustProcessHelper.DeleteTempFileAsync(sweepFilePath);
                        }
                    }

                    // Accepted before anything else can throw, so a failure after the cache step rolls
                    // this datasource's log step forward in the repair.
                    await SaveRemovalSourceAsync(
                        operationId,
                        datasource.Name,
                        aggregatedReport.CacheFilesDeleted + dsReport.CacheFilesDeleted,
                        checked((long)(aggregatedReport.TotalBytesFreed + dsReport.TotalBytesFreed)),
                        dsReport.PurgeDepotIds,
                        newestLogEntryIdBefore);

                    // Aggregate results from this datasource
                    aggregatedReport.CacheFilesDeleted += dsReport.CacheFilesDeleted;
                    aggregatedReport.TotalBytesFreed += dsReport.TotalBytesFreed;
                    aggregatedReport.EmptyDirsRemoved += dsReport.EmptyDirsRemoved;
                    if (!string.IsNullOrEmpty(dsReport.GameName))
                    {
                        aggregatedReport.GameName = dsReport.GameName;
                    }
                    aggregateExtras?.Invoke(aggregatedReport, dsReport);

                    deletedDatasources.Add((execution, dsReport, newestLogEntryIdBefore));
                }
                catch (Exception failure) when (failure is not OperationCanceledException)
                {
                    _logger.LogError(failure, "{LogTag} Removal failed for datasource '{DatasourceName}'", logTag, datasource.Name);
                    failedDatasources.Add(datasource.Name);
                    firstFailure ??= failure;
                }
                catch (OperationCanceledException) when (failedDatasources.Count > 0 && operationId.HasValue)
                {
                    // A datasource that already failed keeps its files and history; the canceled card names it.
                    await _operationStateService.SetRunWarningAsync(operationId.Value, new RunWarning(
                        "common.notifications.warnings.datasourcesFailed",
                        new Dictionary<string, object?> { ["datasources"] = string.Join(", ", failedDatasources) }));
                    throw;
                }
            }

            var workCommitted = false;
            foreach (var (execution, dsReport, newestLogEntryIdBefore) in deletedDatasources)
            {
                var datasource = execution.Datasource;
                var datasourceName = datasource.Name;
                try
                {
                    if (operationId.HasValue)
                    {
                        await _operationStateService.StartWorkAsync(
                            operationId.Value,
                            datasource: null,
                            cancellationToken);
                        if (!workCommitted)
                        {
                            // Marked before the log step's purge and history commit: a force stop after this line becomes a
                            // cancel, which stops a log child that has not published and lets one that has finish with the
                            // tail; one that came first canceled the token the step checks.
                            _operationTracker.MarkWorkCommitted(operationId.Value);
                            workCommitted = true;
                        }
                        aggregatedReport.LogEntriesRemoved += await RunRemovalLogStepAsync(
                            operationId.Value,
                            datasource,
                            removalSelection with
                            {
                                DatasourceNames = [datasourceName],
                                NewestLogEntryIdBefore = newestLogEntryIdBefore
                            },
                            dsReport.PurgeUrls,
                            async purgeProgress =>
                            {
                                if (onProgress != null)
                                {
                                    await onProgress(
                                        ScaleRemovalProgress(
                                            execution.ExecutionIndex,
                                            execution.TotalConfiguredDatasources,
                                            purgeProgress.PercentComplete,
                                            rangeStart: 50d,
                                            rangeEnd: 100d),
                                        "signalr.gameRemove.logs.removing",
                                        null,
                                        aggregatedReport.CacheFilesDeleted,
                                        checked((long)aggregatedReport.TotalBytesFreed));
                                }
                            },
                            cancellationToken);
                    }

                    datasourcesProcessed++;

                    if (onProgress != null)
                    {
                        var scaledProgress = ScaleRemovalProgress(
                            execution.ExecutionIndex + 1,
                            execution.TotalConfiguredDatasources,
                            rangeStart: 50d,
                            rangeEnd: 100d);
                        // Synthetic per-datasource completion tick; Rust has already written its own
                        // "completed" progress entry. Pass an empty stageKey so the frontend falls
                        // through to the registry's default completed message.
                        await onProgress(
                            scaledProgress,
                            string.Empty,
                            null,
                            aggregatedReport.CacheFilesDeleted,
                            checked((long)aggregatedReport.TotalBytesFreed));
                    }

                    _logger.LogInformation(
                        "{LogTag} Datasource '{DatasourceName}': removed {Files} files ({Bytes} bytes) for {Target}",
                        logTag, datasource.Name, dsReport.CacheFilesDeleted, dsReport.TotalBytesFreed, targetDescription);
                }
                catch (Exception failure) when (failure is not OperationCanceledException)
                {
                    _logger.LogError(failure, "{LogTag} Removal failed for datasource '{DatasourceName}'", logTag, datasource.Name);
                    failedDatasources.Add(datasource.Name);
                    firstFailure ??= failure;
                }
                catch (OperationCanceledException) when (failedDatasources.Count > 0 && operationId.HasValue)
                {
                    // A datasource that already failed keeps its files and history; the canceled card names it.
                    await _operationStateService.SetRunWarningAsync(operationId.Value, new RunWarning(
                        "common.notifications.warnings.datasourcesFailed",
                        new Dictionary<string, object?> { ["datasources"] = string.Join(", ", failedDatasources) }));
                    throw;
                }
            }
        }
        finally
        {
            if (sweepKey != null)
            {
                await (launchArmed != null
                    ? DisarmSavedSweepAsync(sweepKey, launchArmed)
                    : DeleteSavedSweepFilesAsync(sweepKey));
            }
        }

        // Nothing finished anywhere: the run fails with the first error, as it did before.
        if (firstFailure is not null && failedDatasources.Count == executionPlan.RunnableDatasources.Count)
        {
            ExceptionDispatchInfo.Throw(firstFailure);
        }

        // The game's files remain on the datasources that failed, so it keeps its detection row and stays
        // listed until a removal finishes everywhere.
        if (failedDatasources.Count > 0)
        {
            aggregatedReport.EntityKept = true;
            if (operationId.HasValue)
            {
                await _operationStateService.SetRunWarningAsync(operationId.Value, new RunWarning(
                    "common.notifications.warnings.datasourcesFailed",
                    new Dictionary<string, object?> { ["datasources"] = string.Join(", ", failedDatasources) }));
            }
        }

        _logger.LogInformation(
            "{LogTag} Completed for {Target}: {Processed} datasource(s) processed, {Skipped} skipped. " +
            "Total: {Files} files removed, {Bytes} bytes freed",
            logTag, targetDescription, datasourcesProcessed, executionPlan.DatasourcesSkipped,
            aggregatedReport.CacheFilesDeleted, aggregatedReport.TotalBytesFreed);

        return aggregatedReport;
    }

    /// <summary>
    /// The shared tail of every game removal, run after the Rust phase and the per-service
    /// detection cleanup: refresh the persisted disk summary, invalidate the service counts the
    /// log purge changed, and signal nginx to reopen its log files.
    /// </summary>
    private async Task FinalizeGameRemovalAsync(CancellationToken cancellationToken)
    {
        // Refresh persisted disk-summary totals so dashboard reads reflect post-removal state
        await _gameCacheDetectionService.RefreshDiskSummaryAndInvalidateAsync(cancellationToken);

        // Invalidate service counts cache since logs were modified
        await InvalidateServiceCountsAsync();

    }
}
