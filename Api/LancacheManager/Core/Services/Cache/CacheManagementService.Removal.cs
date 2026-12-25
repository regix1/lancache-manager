using System.Runtime.ExceptionServices;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;

namespace LancacheManager.Core.Services;

public partial class CacheManagementService
{
    public Task RestoreRepairAsync(
        OperationRepair repair,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateRemovalRepair(repair);
        var metrics = repair.Removal!;
        var source = new CancellationTokenSource();
        var restored = _operationTracker.TryRestoreOperation(
            repair.Id,
            repair.Type,
            repair.Name,
            source,
            metrics,
            onTerminalEmit: terminal => EmitRestoredRemovalAsync(repair, metrics, terminal),
            startedAt: repair.StartedAt,
            notice: repair.Notice,
            ownerCompletes: true);
        if (!restored)
        {
            source.Dispose();
        }
        return Task.CompletedTask;
    }

    public async Task ResumeRepairAsync(
        OperationRepair repair,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateRemovalRepair(repair);

        // The job builds its selection from the names as given, the same ones the target keeps.
        var target = repair.Target!;
        var selection = repair.Type == OperationType.ServiceRemoval
            ? new RemovalSelection(
                [],
                RemovalKind.Service,
                Service: target.Service!.ToLowerInvariant())
            : target.SteamAppId is { } steamAppId
                ? new RemovalSelection([], RemovalKind.Steam, SteamAppId: steamAppId)
                : target.EpicGame is { } epicGame
                    ? new RemovalSelection(
                        [],
                        RemovalKind.Epic,
                        GameName: epicGame,
                        GameKey: target.GameKey)
                    : new RemovalSelection(
                        [],
                        RemovalKind.Named,
                        GameName: target.GameName!,
                        Service: target.Service!.ToLowerInvariant(),
                        GameKey: target.GameKey);

        // A log step that started is finished (the dispatch already reset its positions); a crash
        // or failure after a cache step rolls its log step forward, a cancel leaves the history.
        var redoneAny = false;
        Exception? firstFailure = null;
        foreach (var source in repair.Sources.Where(source => OperationStateService.NeedsLogStepRedo(repair, source)))
        {
            try
            {
                await RunRemovalLogStepAsync(
                    repair.Id,
                    _datasourceService.GetDatasource(source.Datasource)!,
                    selection with
                    {
                        DatasourceNames = [source.Datasource],
                        NewestLogEntryIdBefore = source.NewestLogEntryIdBefore
                    },
                    [],
                    onProgress: null,
                    cancellationToken);
                redoneAny = true;
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                _logger.LogError(
                    failure,
                    "{LogTag} The repair's log step failed for datasource '{Datasource}'",
                    repair.Type == OperationType.ServiceRemoval ? "[ServiceRemoval]" : "[GameRemoval]",
                    source.Datasource);
                firstFailure ??= failure;
            }
        }

        // The other datasources are done; the repair still counts as failed, so Retry stays.
        if (firstFailure is not null)
        {
            ExceptionDispatchInfo.Throw(firstFailure);
        }

        // Once every datasource's cache step deleted its files and every log step finished, drop
        // the detection and prefill rows through the same per-type helpers the live paths use.
        if (repair.Outcome != OperationStatus.Canceled)
        {
            var stored = _operationStateService.GetPendingRepairs().Single(pending => pending.Id == repair.Id);
            if (stored.Sources.Count > 0
                && stored.Sources.All(source => source.NativeCompletionAccepted && source.LogPositionsKept))
            {
                if (redoneAny || repair.Outcome != OperationStatus.Completed)
                {
                    await DeleteRemovalTargetDetectionAsync(repair);
                }
                else
                {
                    // A completed run deleted the rows already; the delete is repeated so one that faulted
                    // in the run is finished here, and a fault now is logged rather than holding the repair.
                    await DeleteDetectionAfterRemovalAsync(
                        repair.Type == OperationType.ServiceRemoval ? "[ServiceRemoval]" : "[GameRemoval]",
                        () => DeleteRemovalTargetDetectionAsync(repair));
                }
            }
        }
    }

    // A prefill or a scan can run between the removal and a Retry of its repair, so only what was
    // recorded before the run ended is deleted.
    private Task DeleteRemovalTargetDetectionAsync(OperationRepair repair)
    {
        CacheRepairTarget target = repair.Target!;
        if (repair.Type == OperationType.ServiceRemoval)
        {
            return DeleteServiceDetectionAsync(target.Service!, endedBeforeUtc: repair.RunEndedAt);
        }

        if (target.SteamAppId is { } steamAppId)
        {
            return DeleteSteamGameDetectionAsync(steamAppId, repair.RunEndedAt);
        }

        if (target.EpicGame is not null && !string.IsNullOrWhiteSpace(target.GameKey))
        {
            return DeleteEpicGameDetectionAsync(target.GameKey, endedBeforeUtc: repair.RunEndedAt);
        }

        if (target.GameName is not null
            && !string.IsNullOrWhiteSpace(target.Service)
            && !string.IsNullOrWhiteSpace(target.GameKey))
        {
            return DeleteNamedGameDetectionAsync(target.Service, target.GameKey, endedBeforeUtc: repair.RunEndedAt);
        }

        return Task.CompletedTask;
    }

    private Task EmitRestoredRemovalAsync(
        OperationRepair repair,
        RemovalRepair metrics,
        OperationTerminalInfo terminal)
    {
        // A run that kept the entry carries the warning on its record and has a source whose cache
        // step was not accepted (or no recorded sources). A log-only failure deleted every cache
        // file and does not keep the entry.
        var hasFailedCacheSource = repair.Sources.Count == 0
            || repair.Sources.Any(source => !source.NativeCompletionAccepted);
        var entityKept = hasFailedCacheSource
            && repair.Warnings is { } warnings
            && warnings.Any(warning => warning.StageKey == "common.notifications.warnings.datasourcesFailed");
        var target = repair.Target!;
        // A failure is worded by its key with the values its run kept (the error text as errorDetail), and sends no
        // error, which the browser would show ahead of the key. A saved refusal or restart key is the ending itself, as
        // on the live run; only the unkeyed failure takes the removal's own key, whose sentence names the server log,
        // and the text goes along as errorDetail. Read here, inside the completion, before the run can be reaped.
        var failureValues = terminal.Success || terminal.Canceled
            ? null
            : _operationTracker.GetOperation(repair.Id)?.FailureReason?.Context;
        var savedKey = terminal.Success || terminal.Canceled || terminal.Error == "signalr.generic.failedWithDetail"
            ? null
            : terminal.Error;
        if (repair.Type == OperationType.ServiceRemoval)
        {
            var stageKey = terminal.Success
                ? "signalr.serviceRemove.success"
                : terminal.Canceled
                    ? "signalr.serviceRemove.canceled"
                    : savedKey is not null
                        ? savedKey
                        : failureValues?.ContainsKey("errorDetail") == true
                            ? "signalr.serviceRemove.error.default"
                            : "signalr.serviceRemove.failed.generic";
            return _notifications.NotifyAllAsync(
                SignalREvents.ServiceRemovalComplete,
                new ServiceRemovalComplete(
                    terminal.Success,
                    target.Service!,
                    repair.Id,
                    stageKey,
                    metrics.FilesDeleted,
                    metrics.BytesFreed,
                    metrics.LogEntriesRemoved,
                    WithFailureValues(new Dictionary<string, object?> { ["name"] = target.Service }, failureValues),
                    null,
                    terminal.Canceled,
                    EntityKept: entityKept));
        }

        var epic = target.EpicGame is not null;
        var named = target.GameName is not null;
        var gameStageKey = terminal.Success
            ? epic
                ? "signalr.epicRemove.complete"
                : named
                    ? "signalr.namedRemove.complete"
                    : "signalr.gameRemove.complete"
            : terminal.Canceled
                ? epic
                    ? "signalr.epicRemove.canceled"
                    : "signalr.gameRemove.canceled"
                : savedKey is not null
                    ? savedKey
                    : epic
                        ? "signalr.epicRemove.error.fatal"
                        : "signalr.gameRemove.error.fatal";
        var gameName = epic ? target.EpicGame : named ? target.GameName : metrics.EntityName;
        var context = RemovalContext(
            gameName!,
            target.SteamAppId,
            epic ? metrics.EpicAppId : null,
            filesDeleted: metrics.FilesDeleted,
            bytesFreed: metrics.BytesFreed,
            logEntriesRemoved: metrics.LogEntriesRemoved);
        context["service"] = target.Service;
        return _notifications.NotifyAllAsync(
            SignalREvents.GameRemovalComplete,
            new GameRemovalComplete(
                terminal.Success,
                repair.Id,
                target.SteamAppId,
                epic ? metrics.EpicAppId : null,
                gameStageKey,
                gameName,
                metrics.FilesDeleted,
                metrics.BytesFreed,
                metrics.LogEntriesRemoved,
                WithFailureValues(context, failureValues),
                null,
                terminal.Canceled,
                EntityKept: entityKept));
    }

    internal static Dictionary<string, object?> RemovalContext(
        string displayName,
        long? steamAppId = null,
        string? epicAppId = null,
        int? filesDeleted = null,
        long? bytesFreed = null,
        ulong? logEntriesRemoved = null,
        string? errorDetail = null)
    {
        var context = new Dictionary<string, object?>
        {
            ["gameName"] = displayName
        };

        if (steamAppId.HasValue)
        {
            context["steamAppId"] = steamAppId.Value;
        }

        if (!string.IsNullOrWhiteSpace(epicAppId))
        {
            context["epicAppId"] = epicAppId;
        }

        if (filesDeleted.HasValue)
        {
            context["files"] = filesDeleted.Value;
        }

        if (bytesFreed.HasValue)
        {
            context["bytesFreed"] = bytesFreed.Value;
            context["gb"] = Math.Round(bytesFreed.Value / (1024d * 1024d * 1024d), 2);
        }

        if (logEntriesRemoved.HasValue)
        {
            context["logEntries"] = logEntriesRemoved.Value;
        }

        if (!string.IsNullOrWhiteSpace(errorDetail))
        {
            context["errorDetail"] = errorDetail;
        }

        return context;
    }

    // The ending's own values win; the failure adds the ones it names (errorDetail, a refusal's values).
    internal static Dictionary<string, object?> WithFailureValues(
        Dictionary<string, object?> context,
        IReadOnlyDictionary<string, object?>? failureValues)
    {
        if (failureValues is null)
        {
            return context;
        }

        foreach (var (name, value) in failureValues)
        {
            context.TryAdd(name, value);
        }
        return context;
    }

    private static void ValidateRemovalRepair(OperationRepair repair)
    {
        if (repair.Type is not (OperationType.GameRemoval or OperationType.ServiceRemoval)
            || repair.Removal is null
            || repair.Target is null)
        {
            throw new InvalidDataException(
                $"Operation repair {repair.Id} has no targeted-removal contract.");
        }
    }

    internal OperationRepair BuildRemovalRepair(
        Guid operationId,
        OperationType operationType,
        string name,
        RemovalMetrics metrics,
        CacheRepairTarget target)
    {
        return new OperationRepair
        {
            Id = operationId,
            Type = operationType,
            Name = name,
            StartedAt = DateTime.UtcNow,
            Target = target,
            Removal = CopyRemovalRepair(metrics),
            Sources = _datasourceService.GetDatasources()
                .Select(datasource => new OperationRepairSource
                {
                    Datasource = datasource.Name,
                    LogRoot = datasource.LogPath,
                    CacheRoot = datasource.CachePath,
                    KeyScheme = _capabilityService.GetKeySchemeWireValue(datasource),
                    ReceiptPath = Path.Combine(
                        datasource.CachePath,
                        $".lancache-repair-{operationId:N}.json"),
                    ResetLogPositions = true,
                    RefreshDownloads = true,
                    ReconcileCache = true,
                    RefreshDetection = true,
                    InvalidateCorruption = true
                })
                .ToList()
        };
    }

    internal Task PreflightServiceRemovalAsync(string serviceName, CancellationToken cancellationToken) =>
        ValidateRemovalSelectionAsync(ServiceRemovalPlanArgs(serviceName), cancellationToken);

    internal Task PreflightGameRemovalAsync(long steamAppId, CancellationToken cancellationToken) =>
        ValidateRemovalSelectionAsync(SteamRemovalPlanArgs(steamAppId), cancellationToken);

    internal Task PreflightEpicGameRemovalAsync(string gameName, string epicAppId, CancellationToken cancellationToken) =>
        ValidateRemovalSelectionAsync(EpicRemovalPlanArgs(gameName, epicAppId), cancellationToken);

    internal Task PreflightNamedGameRemovalAsync(
        string service,
        string gameName,
        string gameKey,
        CancellationToken cancellationToken) =>
        ValidateRemovalSelectionAsync(NamedRemovalPlanArgs(service, gameName, gameKey), cancellationToken);

    private (string LogTag, string RustBinaryPath, string BinaryDescription, string OutputPrefix, string ProgressPrefix, string Target, RemovalSelection Selection)
        ServiceRemovalPlanArgs(string serviceName) => (
            "[ServiceRemoval]",
            _pathResolver.GetRustServiceRemoverPath(),
            "Service remover",
            "service_removal_output",
            "service_removal",
            serviceName,
            new RemovalSelection(Array.Empty<string>(), RemovalKind.Service, Service: serviceName.ToLowerInvariant()));

    private (string LogTag, string RustBinaryPath, string BinaryDescription, string OutputPrefix, string ProgressPrefix, string Target, RemovalSelection Selection)
        SteamRemovalPlanArgs(long steamAppId) => (
            "[GameRemoval]",
            _pathResolver.GetRustSteamRemoverPath(),
            "Game cache remover",
            "game_removal",
            "game_removal_progress",
            steamAppId.ToString(),
            new RemovalSelection(Array.Empty<string>(), RemovalKind.Steam, SteamAppId: steamAppId));

    private (string LogTag, string RustBinaryPath, string BinaryDescription, string OutputPrefix, string ProgressPrefix, string Target, RemovalSelection Selection)
        EpicRemovalPlanArgs(string gameName, string epicAppId) => (
            "[EpicGameRemoval]",
            _pathResolver.GetRustEpicRemoverPath(),
            "Epic game cache remover",
            "epic_removal",
            "epic_removal_progress",
            gameName,
            new RemovalSelection(Array.Empty<string>(), RemovalKind.Epic, GameName: gameName, GameKey: epicAppId));

    private (string LogTag, string RustBinaryPath, string BinaryDescription, string OutputPrefix, string ProgressPrefix, string Target, RemovalSelection Selection)
        NamedRemovalPlanArgs(string service, string gameName, string gameKey) => (
            "[NamedGameRemoval]",
            _pathResolver.GetRustNamedGameRemoverPath(service),
            "Named game cache remover",
            "named_removal",
            "named_removal_progress",
            gameName,
            new RemovalSelection(Array.Empty<string>(), RemovalKind.Named, GameName: gameName, Service: service.ToLowerInvariant(), GameKey: gameKey));

    private Task<(RemovalExecutionPlan ExecutionPlan, RemovalSelection ValidatedSelection)>
        ValidateRemovalSelectionAsync(
            (string LogTag, string RustBinaryPath, string BinaryDescription, string OutputPrefix, string ProgressPrefix, string Target, RemovalSelection Selection) planArgs,
            CancellationToken cancellationToken) =>
        ValidateRemovalSelectionAsync(
            planArgs.LogTag,
            planArgs.RustBinaryPath,
            planArgs.BinaryDescription,
            planArgs.OutputPrefix,
            planArgs.ProgressPrefix,
            planArgs.Target,
            planArgs.Selection,
            cancellationToken);

    private async Task<(RemovalExecutionPlan ExecutionPlan, RemovalSelection ValidatedSelection)>
        ValidateRemovalSelectionAsync(
            string logTag,
            string rustBinaryPath,
            string binaryDescription,
            string outputPrefix,
            string progressPrefix,
            string target,
            RemovalSelection selection,
            CancellationToken cancellationToken)
    {
        RequireUnambiguousKeyScheme();

        // Re-reading every datasource's folders waits no longer than each mount answers, so a stalled
        // mount does not hold the cache lock.
        await _datasourceService.RefreshPermissionsAsync(cancellationToken);

        RemovalExecutionPlan executionPlan = await PrepareRemovalExecutionPlan(
            logTag,
            rustBinaryPath,
            binaryDescription,
            outputPrefix,
            progressPrefix,
            target,
            requireWritableLogs: true,
            cancellationToken);
        if (executionPlan.RunnableDatasources.Count == 0)
        {
            throw new InvalidOperationException("No enabled datasource can run this removal");
        }
        if (executionPlan.DatasourcesSkipped > 0)
        {
            throw new InvalidOperationException(
                "Every enabled datasource must pass root and permission preflight before removal");
        }

        var validatedSelection = selection with
        {
            DatasourceNames = executionPlan.RunnableDatasources
                .Select(execution => execution.Datasource.Name)
                .ToList()
        };
        await ValidateRemovalSelectionAsync(validatedSelection, cancellationToken);
        return (executionPlan, validatedSelection);
    }

    internal Task PrepareRepairAsync(
        OperationRepair repair,
        CancellationToken cancellationToken)
    {
        return _operationStateService.PrepareRepairAsync(repair, cancellationToken);
    }

    internal async Task FinishRemovalRepairAsync(
        Guid operationId,
        bool success,
        bool canceled,
        string? error,
        RunWarning? failureReason)
    {
        await _operationStateService.FinishRepairAsync(
            operationId,
            success,
            canceled,
            error,
            update: failureReason is null ? null : repair => repair.FailureReason = failureReason);
        await UpdateCachedScanAfterRunAsync(operationId);
    }

    private async Task<long> ReadNewestLogEntryIdAsync(CancellationToken cancellationToken)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await context.LogEntries.MaxAsync(logEntry => (long?)logEntry.Id, cancellationToken) ?? 0;
    }

    private async Task SaveRemovalSourceAsync(
        Guid operationId,
        string datasource,
        int filesDeleted,
        long bytesFreed,
        IReadOnlyCollection<uint> steamDepotIds,
        long newestLogEntryIdBefore)
    {
        await _operationStateService.SaveRepairAsync(
            operationId,
            repair =>
            {
                var source = repair.Sources.Single(candidate =>
                    string.Equals(
                        candidate.Datasource,
                        datasource,
                        StringComparison.OrdinalIgnoreCase));
                source.NativeCompletionAccepted = true;
                source.NewestLogEntryIdBefore = newestLogEntryIdBefore;

                var metrics = repair.Removal
                    ?? throw new InvalidDataException(
                        $"Operation repair {operationId} has no removal metrics.");
                metrics.FilesDeleted = filesDeleted;
                metrics.BytesFreed = bytesFreed;

                // The record takes the set once, so every later log step and the repair purge by
                // the set the first log step used.
                if (repair.Target!.SteamDepotIds.Count == 0)
                {
                    repair.Target.SteamDepotIds = steamDepotIds.ToList();
                }
            },
            CancellationToken.None);
    }

    /// <summary>
    /// One datasource's log step under the Rewrite log lock: removes the target's access.log lines
    /// (the binary's URLs, the URLs of the rows still there and the stored Steam depots no kept
    /// download carries), then deletes those rows, and keeps the positions with the count in one save. Rows the live import
    /// added while the cache step ran are read under the same lock, so their lines go with them.
    /// Only lines the importer has already read are removed; a line past its saved position stays
    /// and is imported as usual, so a download it has not seen yet is not lost.
    /// </summary>
    private async Task<ulong> RunRemovalLogStepAsync(
        Guid operationId,
        ResolvedDatasource datasource,
        RemovalSelection selection,
        IReadOnlyCollection<string> reportUrls,
        Func<PurgeLogProgressData, Task>? onProgress,
        CancellationToken cancellationToken)
    {
        // The purge counts a line as read against the importer's record of the logs. A rotation since
        // the last import can leave none of the recorded logs, and a crash mid-step resets the record;
        // either way the purge would keep the target's lines for the next import to bring back. An
        // import first records the logs as they are now. A log pass waits for no repair, so this also
        // runs inside a startup repair.
        // An import that did not read every log leaves target lines past its position, which the purge
        // keeps, so the step fails before it purges and the repair redoes it. A log the app may not open
        // does not stop it: the purge leaves that log as it is and the card names it. The pass takes no
        // token, so a cancel stops the wait and leaves the pass to finish on its own.
        LogReadOutcome logsRead = await _logProcessor.ReadToEndAsync(datasource, cancellationToken).WaitAsync(cancellationToken);
        if (logsRead == LogReadOutcome.SomethingElseLeft)
        {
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
            var savedPositions = _stateService.GetLogSourcePositions(datasource.Name);
            if (RustLogProcessorService.MissingSeriesPositions(savedPositions, datasource.LogSourceStems).Count > 0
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
        var repair = _operationStateService.GetPendingRepairs().Single(pending => pending.Id == operationId);
        await using var logLock = await _operationStateService.LockLogFilesAsync(
            operationId,
            repair.Type,
            LogFileLockKind.Rewrite,
            cancellationToken);

        // A Steam line's depot is parsed from its own URL, so a stored depot already covers the
        // lines of its rows and their URLs are left out of the input.
        var depotIds = repair.Target!.SteamDepotIds.Select(depotId => (long)depotId).ToList();
        var datasourceName = datasource.Name.ToLowerInvariant();
        List<string> rowUrls;
        List<string> lateUrls = [];
        await using (var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            var downloadIds = SelectRemovalDownloads(context, selection).Select(download => download.Id);

            // A download this removal keeps (another game's, or this game's logged after the cut) still
            // owns the lines of its depot, so that depot is left out and the removed rows' lines of it
            // go by URL through the filter below.
            var keptDepotIds = await context.Downloads
                .Where(download => download.Datasource.ToLower() == datasourceName
                    && download.DepotId != null
                    && depotIds.Contains(download.DepotId.Value)
                    && !downloadIds.Contains(download.Id))
                .Select(download => download.DepotId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken);
            depotIds = CacheReconciliationService.NarrowDepotsToExclusivelyEvicted(depotIds, keptDepotIds).Safe;

            // Every removal keeps the lines of a URL another download of the service in this datasource
            // still holds; a whole-service removal keeps the downloads logged after the cut.
            rowUrls = await context.LogEntries
                .Where(logEntry => logEntry.DownloadId != null && downloadIds.Contains(logEntry.DownloadId.Value))
                .Where(logEntry => logEntry.Download!.DepotId == null || !depotIds.Contains(logEntry.Download.DepotId.Value))
                .WhereUrlNoOtherDownloadHolds(context.LogEntries, downloadIds, datasourceName)
                .Select(logEntry => logEntry.Url)
                .Where(url => url != string.Empty)
                .Distinct()
                .ToListAsync(cancellationToken);

            // The removal binary read its keep set before the cut's later downloads were logged, so a URL
            // one of them requested leaves the binary's list too.
            if (selection.NewestLogEntryIdBefore is { } newestLogEntryIdBefore)
            {
                lateUrls = await context.LogEntries
                    .Where(logEntry => logEntry.Id > newestLogEntryIdBefore
                        && logEntry.Datasource.ToLower() == datasourceName
                        && (logEntry.DownloadId == null || !downloadIds.Contains(logEntry.DownloadId.Value)))
                    .Select(logEntry => logEntry.Url)
                    .Distinct()
                    .ToListAsync(cancellationToken);
            }
        }
        var targets = new LogPurgeTargets(
            reportUrls.Union(rowUrls, StringComparer.Ordinal).Except(lateUrls, StringComparer.Ordinal).ToList(),
            depotIds,
            selection.Kind == RemovalKind.Service ? selection.Service : null);

        // A cancel before this line leaves the history; the purge marks the step started once its checks
        // pass, and the repair finishes a step that started.
        cancellationToken.ThrowIfCancellationRequested();
        ulong linesRemoved = 0;
        string? linesKeptIn = null;
        // The purge binary publishes no identity result when it has nothing to match, so it is not started.
        if (targets.Urls.Count > 0 || targets.DepotIds.Count > 0)
        {
            var report = await new LogPurgeRunner(
                    _pathResolver,
                    _rustProcessHelper,
                    _nginxLogRotationService,
                    _stateService,
                    _operationStateService,
                    _logger)
                .RunAsync(operationId, datasource, targets, keepUnreadLines: true, onProgress, cancellationToken);
            linesRemoved = checked((ulong)report.LinesRemoved);
            linesKeptIn = report.LinesKeptIn(datasource.Name);
        }
        // No token: the purge already removed these rows' log lines, so a cancel that reaches here no longer
        // stops the history delete.
        await CleanupRemovalAsync(selection, CancellationToken.None);

        await _operationStateService.SaveRepairAsync(
            operationId,
            current =>
            {
                var source = current.Sources.Single(candidate =>
                    string.Equals(
                        candidate.Datasource,
                        datasource.Name,
                        StringComparison.OrdinalIgnoreCase));
                source.LogRewriteStarted = true;
                source.LogPositionsKept = true;
                var metrics = current.Removal
                    ?? throw new InvalidDataException(
                        $"Operation repair {operationId} has no removal metrics.");
                metrics.LogEntriesRemoved = checked(metrics.LogEntriesRemoved + linesRemoved);
            },
            CancellationToken.None);

        // Lines a permission error kept stay in the log, and reading it again from the start can bring
        // their rows back, so the card names each such datasource with its refused logs. Named only after the
        // save above: a step that fails before it runs again, and would name its datasource twice.
        if (linesKeptIn is { } named)
        {
            // A value restored after a restart is a JSON element, so read its text.
            string? kept = _operationTracker.GetOperation(operationId)?.Warnings
                .FirstOrDefault(warning => warning.StageKey == "common.notifications.warnings.logLinesKept")
                ?.Context["datasources"]?.ToString();
            await _operationStateService.SetRunWarningAsync(operationId, new RunWarning(
                "common.notifications.warnings.logLinesKept",
                new Dictionary<string, object?> { ["datasources"] = kept is null ? named : $"{kept}, {named}" }));
        }
        return linesRemoved;
    }

    private static RemovalRepair CopyRemovalRepair(RemovalMetrics metrics)
    {
        return new RemovalRepair
        {
            EntityKey = metrics.EntityKey,
            EntityName = metrics.EntityName,
            EntityKind = metrics.EntityKind,
            Service = metrics.Service,
            EpicAppId = metrics.EpicAppId,
            GameKey = metrics.GameKey,
            FilesDeleted = metrics.FilesDeleted,
            BytesFreed = metrics.BytesFreed,
            FilesProcessed = metrics.FilesProcessed,
            TotalFiles = metrics.TotalFiles,
            DetectionMethod = metrics.DetectionMethod,
            CorruptionScanId = metrics.CorruptionScanId
        };
    }

    private async Task ValidateRemovalSelectionAsync(
        RemovalSelection selection,
        CancellationToken cancellationToken)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        await ValidateRemovalSelectionAsync(context, selection, cancellationToken);
    }

    internal static async Task ValidateRemovalSelectionAsync(
        AppDbContext context,
        RemovalSelection selection,
        CancellationToken cancellationToken)
    {
        var downloads = SelectRemovalDownloads(context, selection);
        var mismatch = await (
            from download in downloads
            join logEntry in context.LogEntries on download.Id equals logEntry.DownloadId
            where logEntry.Datasource != download.Datasource
            select logEntry.Id).AnyAsync(cancellationToken);
        if (mismatch)
        {
            throw new InvalidDataException(
                "Selected removal history contains a log entry attributed to a different datasource");
        }
    }

    private async Task<RemovalCleanupResult> CleanupRemovalAsync(
        RemovalSelection selection,
        CancellationToken cancellationToken)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await CleanupRemovalAsync(context, selection, cancellationToken);
    }

    internal static async Task<RemovalCleanupResult> CleanupRemovalAsync(
        AppDbContext context,
        RemovalSelection selection,
        CancellationToken cancellationToken)
    {
        // Large set-based deletes can exceed Npgsql's 30-second default. A command timeout would
        // otherwise retry the whole transaction while the ordered table locks are held.
        context.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));

        // The pooled context can retry transient database failures only when it owns the complete
        // transaction. EF rejects a user transaction outside this retry block at the first query.
        return await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            if (context.Database.IsNpgsql())
            {
                await context.Database.ExecuteSqlRawAsync(
                    "LOCK TABLE \"Downloads\" IN SHARE ROW EXCLUSIVE MODE",
                    cancellationToken);
                await context.Database.ExecuteSqlRawAsync(
                    "LOCK TABLE \"LogEntries\" IN SHARE ROW EXCLUSIVE MODE",
                    cancellationToken);
            }

            await ValidateRemovalSelectionAsync(context, selection, cancellationToken);
            var datasourceNames = selection.DatasourceNames
                .Select(name => name.ToLowerInvariant())
                .ToList();
            var downloads = SelectRemovalDownloads(context, selection);
            var downloadIds = downloads.Select(download => download.Id);
            var logEntriesDeleted = await context.LogEntries
                .Where(logEntry =>
                    datasourceNames.Contains(logEntry.Datasource.ToLower()) &&
                    logEntry.DownloadId.HasValue &&
                    downloadIds.Contains(logEntry.DownloadId.Value))
                .ExecuteDeleteAsync(cancellationToken);
            var downloadsDeleted = await downloads.ExecuteDeleteAsync(cancellationToken);
            // No token: a cancel while the commit's answer is out cannot tell whether the rows are gone.
            await transaction.CommitAsync(CancellationToken.None);
            return new RemovalCleanupResult(downloadsDeleted, logEntriesDeleted);
        });
    }

    internal static IQueryable<Download> SelectRemovalDownloads(
        AppDbContext context,
        RemovalSelection selection)
    {
        var datasourceNames = selection.DatasourceNames
            .Select(name => name.ToLowerInvariant())
            .ToList();
        var downloads = context.Downloads.Where(download =>
            datasourceNames.Contains(download.Datasource.ToLower()));

        // A download logged after the cache step began may have files on disk again; keeping its
        // rows keeps those files claimed instead of orphaned.
        if (selection.NewestLogEntryIdBefore is { } newestLogEntryIdBefore)
        {
            downloads = downloads.Where(download => !context.LogEntries.Any(logEntry =>
                logEntry.DownloadId == download.Id && logEntry.Id > newestLogEntryIdBefore));
        }

        return selection.Kind switch
        {
            RemovalKind.Steam => downloads.Where(download =>
                download.SteamAppId == selection.SteamAppId),
            RemovalKind.Epic => downloads.Where(download => download.EpicAppId == selection.GameKey),
            RemovalKind.Named => downloads.WhereNamedGame(selection.Service!, selection.GameKey!),
            RemovalKind.Service => downloads.Where(download =>
                download.Service.ToLower() == selection.Service),
            _ => throw new ArgumentOutOfRangeException(nameof(selection))
        };
    }
}
