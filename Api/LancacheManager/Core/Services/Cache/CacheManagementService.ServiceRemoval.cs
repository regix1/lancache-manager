using System.Runtime.ExceptionServices;
using LancacheManager.Hubs;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services;

public partial class CacheManagementService
{
    /// <summary>
    /// Verifies that a whole-service logged-URL removal is allowed right now and returns the
    /// removal mode it was checked under.
    /// </summary>
    public async Task<CacheRemovalMode> EnsureServiceRemovalAllowedAsync(
        string serviceName,
        CancellationToken cancellationToken = default)
    {
        RequireUnambiguousKeyScheme();
        return await RemovalPaths.RequirePathAsync(serviceName, ServiceRemovalPath.Logged, cancellationToken);
    }

    /// <summary>
    /// Remove all cache files for a specific service across all datasources
    /// </summary>
    public async Task<ServiceCacheRemovalReport> RemoveServiceFromCacheAsync(
        string serviceName,
        CancellationToken cancellationToken = default,
        Func<double, string, Dictionary<string, object?>?, int, long, Task>? onProgress = null,
        Guid? operationId = null,
        CacheRemovalMode? removalMode = null)
    {
        // Service-scoped cache removal requires an unambiguous key scheme; fail closed
        // across every datasource rather than partially deleting a mixed or unknown fleet. The
        // shared launch helper revalidates again after the lock wait, immediately before
        // each native mutation.
        RequireUnambiguousKeyScheme();

        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            var mode = removalMode ?? await EnsureServiceRemovalAllowedAsync(serviceName, cancellationToken);
            _logger.LogInformation("[ServiceRemoval] Starting service cache removal for '{Service}'", serviceName);

            var planArgs = ServiceRemovalPlanArgs(serviceName);
            var (executionPlan, removalSelection) = await ValidateRemovalSelectionAsync(
                planArgs,
                cancellationToken);
            var aggregatedReport = new ServiceCacheRemovalReport
            {
                ServiceName = serviceName
            };

            int datasourcesProcessed = 0;
            // A datasource that fails does not stop the others, as in the cache clear: what finished is
            // kept and the card names the datasources that did not finish. Cache-step failures stay
            // apart from log-step failures because only a failed cache step leaves files on disk.
            var failedCacheDatasources = new List<string>();
            var failedLogDatasources = new List<string>();
            Exception? firstFailure = null;
            Exception? firstKeyedLogFailure = null;
            var deletedDatasources = new List<(RemovalDatasourceContext Execution, ServiceCacheRemovalReport Report, long NewestLogEntryIdBefore)>();
            foreach (var execution in executionPlan.RunnableDatasources)
            {
                var datasource = execution.Datasource;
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
                    var dsReport = await RunRustRemovalProcessAsync<ServiceRemovalProgress, ServiceCacheRemovalReport>(
                        "[ServiceRemoval]",
                        execution,
                        () =>
                        {
                            // One entry per argument, so the service reaches the remover as given.
                            // clap reads every entry after `--` as a value, so a service that begins
                            // with "-" is never taken for a flag.
                            var startInfo = _rustProcessHelper.CreateProcessStartInfo(
                                planArgs.RustBinaryPath,
                                [
                                    .. RemoverArguments(datasource, mode),
                                    "--skip-db-delete",
                                    "--newest-log-entry-id=" + newestLogEntryIdBefore,
                                    .. operationId.HasValue ? new[] { "--operation-id", operationId.Value.ToString() } : [],
                                    "--",
                                    datasource.LogPath,
                                    datasource.CachePath,
                                    serviceName,
                                    execution.OutputJsonPath,
                                    execution.ProgressJsonPath
                                ]);
                            _logger.LogInformation("[ServiceRemoval] Running removal for datasource '{DatasourceName}': {Binary} {Args}",
                                datasource.Name, planArgs.RustBinaryPath, startInfo.ArgumentList);
                            return startInfo;
                        },
                        "service_remover",
                        cancellationToken,
                        operationId,
                        async progressData =>
                        {
                            if (onProgress != null)
                            {
                                await onProgress(
                                    ScaleRemovalProgress(
                                        execution.ExecutionIndex,
                                        execution.TotalConfiguredDatasources,
                                        progressData.PercentComplete,
                                        rangeStart: 0d,
                                        rangeEnd: 50d),
                                    progressData.StageKey,
                                    progressData.Context,
                                    aggregatedReport.CacheFilesDeleted,
                                    checked((long)aggregatedReport.TotalBytesFreed));
                            }
                        },
                        async result =>
                        {
                            // The report JSON carries the cache counts and the URLs for the log step; the
                            // stderr parse is the fallback for a run that died before writing it, whose
                            // URLs the log step still reads from the rows it deletes.
                            try
                            {
                                return await _rustProcessHelper.ReadOutputJsonAsync<ServiceCacheRemovalReport>(
                                    result.OutputJsonPath,
                                    "ServiceRemoval");
                            }
                            catch (Exception readEx)
                            {
                                _logger.LogWarning(readEx,
                                    "[ServiceRemoval] Output JSON unreadable for '{Service}'; falling back to stderr summary parse",
                                    serviceName);
                                var report = new ServiceCacheRemovalReport { ServiceName = serviceName };
                                if (!string.IsNullOrEmpty(result.StdErr))
                                {
                                    ExtractServiceRemovalStats(result.StdErr, report);
                                }

                                return report;
                            }
                        });

                    // Accepted before anything else can throw, so a failure after the cache step rolls
                    // this datasource's log step forward in the repair.
                    await SaveRemovalSourceAsync(
                        operationId,
                        datasource.Name,
                        aggregatedReport.CacheFilesDeleted + dsReport.CacheFilesDeleted,
                        checked((long)(aggregatedReport.TotalBytesFreed + dsReport.TotalBytesFreed)),
                        [],
                        newestLogEntryIdBefore);

                    // Aggregate results from this datasource
                    aggregatedReport.CacheFilesDeleted += dsReport.CacheFilesDeleted;
                    aggregatedReport.TotalBytesFreed += dsReport.TotalBytesFreed;
                    aggregatedReport.DatabaseEntriesDeleted += dsReport.DatabaseEntriesDeleted;

                    deletedDatasources.Add((execution, dsReport, newestLogEntryIdBefore));
                }
                catch (Exception failure) when (failure is not OperationCanceledException)
                {
                    _logger.LogError(failure, "[ServiceRemoval] Removal failed for datasource '{DatasourceName}'", datasource.Name);
                    failedCacheDatasources.Add(datasource.Name);
                    firstFailure ??= failure;
                }
                catch (OperationCanceledException) when (failedCacheDatasources.Count > 0 && operationId.HasValue)
                {
                    // A datasource that already failed keeps its files and history; the canceled card names it.
                    await _operationStateService.SetRunWarningAsync(operationId.Value, new RunWarning(
                        "common.notifications.warnings.datasourcesFailed",
                        new Dictionary<string, object?> { ["datasources"] = string.Join(", ", failedCacheDatasources) }));
                    throw;
                }
            }

            var workCommitted = false;
            foreach (var (execution, dsReport, newestLogEntryIdBefore) in deletedDatasources)
            {
                var datasource = execution.Datasource;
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
                            // Marked before the log step's purge and history commit: a force stop after this line becomes
                            // a cancel, which stops a log child that has not published and lets one that has finish with
                            // the tail; one that came first canceled the token the step checks.
                            _operationTracker.MarkWorkCommitted(operationId.Value);
                            workCommitted = true;
                        }
                        aggregatedReport.LogEntriesRemoved += await RunRemovalLogStepAsync(
                            operationId.Value,
                            datasource,
                            removalSelection with
                            {
                                DatasourceNames = [datasource.Name],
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
                                        "signalr.serviceRemove.logs.removing",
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
                        // Synthetic completion tick after Rust exits; empty stageKey -> registry default.
                        await onProgress(
                            ScaleRemovalProgress(
                                execution.ExecutionIndex + 1,
                                execution.TotalConfiguredDatasources,
                                rangeStart: 50d,
                                rangeEnd: 100d),
                            string.Empty,
                            null,
                            aggregatedReport.CacheFilesDeleted,
                            checked((long)aggregatedReport.TotalBytesFreed));
                    }

                    _logger.LogInformation(
                        "[ServiceRemoval] Datasource '{DatasourceName}': removed {Files} files ({Bytes} bytes) for service '{Service}'",
                        datasource.Name, dsReport.CacheFilesDeleted, dsReport.TotalBytesFreed, serviceName);
                }
                catch (Exception failure) when (failure is not OperationCanceledException)
                {
                    _logger.LogError(
                        failure,
                        "[ServiceRemoval] Log step failed for datasource '{DatasourceName}' after cache files were deleted",
                        datasource.Name);
                    failedLogDatasources.Add(datasource.Name);
                    firstFailure ??= failure;
                    if (failure is ApiException { StageKey: not null })
                    {
                        firstKeyedLogFailure ??= failure;
                    }
                }
                catch (OperationCanceledException) when ((failedCacheDatasources.Count > 0 || failedLogDatasources.Count > 0) && operationId.HasValue)
                {
                    var failedOnCancel = failedCacheDatasources.Concat(failedLogDatasources);
                    await _operationStateService.SetRunWarningAsync(operationId.Value, new RunWarning(
                        "common.notifications.warnings.datasourcesFailed",
                        new Dictionary<string, object?> { ["datasources"] = string.Join(", ", failedOnCancel) }));
                    throw;
                }
            }

            var failedDatasources = failedCacheDatasources.Concat(failedLogDatasources).ToList();

            // Nothing finished anywhere: a datasource that kept its files ends the run by the first error,
            // and a log step refused by its key (its logs cannot be read to the end) ends it by that key,
            // so the card says why. An unkeyed fault in a log step after every cache step deleted its files
            // leaves the history to the repair and does not fail the removal.
            if (firstFailure is not null && failedDatasources.Count == executionPlan.RunnableDatasources.Count)
            {
                if (failedCacheDatasources.Count > 0)
                {
                    ExceptionDispatchInfo.Throw(firstFailure);
                }

                if (firstKeyedLogFailure is not null)
                {
                    ExceptionDispatchInfo.Throw(firstKeyedLogFailure);
                }
            }

            // Only a datasource whose cache step failed still holds the service's files on disk; a
            // failed log step leaves history cleanup to the repair and does not keep the service listed.
            if (failedCacheDatasources.Count > 0)
            {
                aggregatedReport.EntityKept = true;
            }

            if (failedDatasources.Count > 0 && operationId.HasValue)
            {
                await _operationStateService.SetRunWarningAsync(operationId.Value, new RunWarning(
                    "common.notifications.warnings.datasourcesFailed",
                    new Dictionary<string, object?> { ["datasources"] = string.Join(", ", failedDatasources) }));
            }

            _logger.LogInformation(
                "[ServiceRemoval] Completed for service '{Service}': {Processed} datasource(s) processed, {Skipped} skipped. " +
                "Total: {Files} files removed, {Bytes} bytes freed",
                serviceName, datasourcesProcessed, executionPlan.DatasourcesSkipped,
                aggregatedReport.CacheFilesDeleted, aggregatedReport.TotalBytesFreed);

            // The Rust phase is done but the operation is not: the detection-row delete, the
            // disk-summary refresh (minutes on large databases), the service-counts invalidation,
            // and the nginx log reopen below can dwarf the Rust runtime. Surface this phase instead
            // of leaving the notification on its last per-datasource message. (Same fix as game
            // removal's finalizing emit.)
            if (onProgress != null)
            {
                await onProgress(100.0, "signalr.serviceRemove.finalizing", null, aggregatedReport.CacheFilesDeleted, (long)aggregatedReport.TotalBytesFreed);
            }

            // A datasource that failed still holds the service's files, so the service keeps its detection row.
            if (!aggregatedReport.EntityKept)
            {
                await DeleteDetectionAfterRemovalAsync("[ServiceRemoval]", () => DeleteServiceDetectionAsync(serviceName));
            }

            if (!operationId.HasValue)
            {
                // Untracked internal callers do not enter the retained repair tail.
                await _gameCacheDetectionService.RefreshDiskSummaryAndInvalidateAsync(cancellationToken);
                await InvalidateServiceCountsAsync();
            }

            return aggregatedReport;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private async Task DeleteServiceDetectionAsync(string serviceName, bool requireNoLoggedUrls = false)
    {
        // Prefill records a depot and manifest per app, which is Steam's content model, so every
        // row in the table belongs to this one platform and removing its service deletes the
        // files behind all of them - the prefill game picker would otherwise keep showing
        // "Cached" for every game. Removing any other service leaves the Steam cache untouched
        // and those rows still true. A kept service still has files on a datasource, so its
        // prefill records of them stay true. Both deletes run in one transaction under
        // DetectionRowWriteLock so a logged URL arriving mid-delete rolls back both.
        var (detectionDeleted, prefillChanged) = await _gameCacheDetectionService
            .RemoveServiceFromCacheAsync(serviceName, requireNoLoggedUrls);
        if (detectionDeleted)
        {
            _logger.LogInformation("[ServiceRemoval] Removed cached service detection entry for: {Service}", serviceName);
        }

        if (prefillChanged)
        {
            await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
        }
    }

    private static void ExtractServiceRemovalStats(string stderr, ServiceCacheRemovalReport report)
    {
        // Extract statistics from stderr output
        // Format: "Cache files deleted: 123"
        var cacheFilesMatch = System.Text.RegularExpressions.Regex.Match(stderr, @"Cache files deleted:\s*(\d+)");
        if (cacheFilesMatch.Success && int.TryParse(cacheFilesMatch.Groups[1].Value, out var cacheFiles))
        {
            report.CacheFilesDeleted = cacheFiles;
        }

        // Format: "Bytes freed: 1.23 GB" or "Bytes freed: 123.45 MB"
        var bytesMatch = System.Text.RegularExpressions.Regex.Match(stderr, @"Bytes freed:\s*([\d.]+)\s*(GB|MB)");
        if (bytesMatch.Success && double.TryParse(bytesMatch.Groups[1].Value, out var bytes))
        {
            var unit = bytesMatch.Groups[2].Value;
            report.TotalBytesFreed = unit == "GB"
                ? (ulong)(bytes * 1_073_741_824.0)
                : (ulong)(bytes * 1_048_576.0);
        }

        // Format: "Database entries deleted: 789"
        var dbEntriesMatch = System.Text.RegularExpressions.Regex.Match(stderr, @"Database entries deleted:\s*(\d+)");
        if (dbEntriesMatch.Success && int.TryParse(dbEntriesMatch.Groups[1].Value, out var dbEntries))
        {
            report.DatabaseEntriesDeleted = dbEntries;
        }
    }
}
