// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Collections.Concurrent;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services;

public partial class OperationStateService
{
    // A key, so every card and reloaded row shows it in the reader's language.
    internal const string InterruptedByRestartError = "signalr.generic.interruptedByRestart";
    private static readonly TimeSpan _repairRetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _completedRepairRetention = TimeSpan.FromHours(48);
    // A repair program that prints no progress and uses no CPU time is blocked on one call. Every
    // database statement the app runs is bounded at 30 minutes (CacheManagementService.Removal.cs)
    // except the download history upgrade's index rebuild (DownloadHistoryUpgradeService.cs), which
    // cannot overlap a repair: a pending repair keeps the upgrade waiting, and a retried repair waits
    // for a running one. Log rewrites and cache walks use CPU, so they never look silent.
    private readonly TimeSpan _repairSilenceLimit = TimeSpan.FromMinutes(30);

    private readonly IServiceScopeFactory _scopes;
    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly ProcessManager _processManager;
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly SemaphoreSlim _admissionGate = new(1, 1);
    private readonly SemaphoreSlim _repairStateGate = new(1, 1);
    private readonly SemaphoreSlim _repairGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, OperationRepair> _repairs = new();
    private readonly ConcurrentDictionary<Guid, Lazy<Task>> _repairTasks = new();
    private readonly ConcurrentDictionary<Guid, byte> _startupRepairs = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _completedRepairs = new();
    private readonly ConcurrentDictionary<Guid, Func<Task>> _pendingOutcomes = new();
    private readonly ConcurrentDictionary<Guid, Action<OperationRepair>> _unsavedChanges = new();
    private readonly ConcurrentDictionary<Guid, byte> _forceStoppedOwners = new();
    private readonly ConcurrentDictionary<Guid, int> _repairFailures = new();
    private readonly TaskCompletionSource<bool> _recoveryOwnership =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<bool> _workChanged =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _recoveryTask;
    private IReadOnlyList<OperationRepair> _droppedKeylessRepairs = [];

    /// <summary>
    /// The runs the conflict checker holds, as steps; a force-stopped run stays listed until its own code ends. The
    /// checker sets it when it is built (it takes this service, so this service cannot take it); until then no run can
    /// be held.
    /// </summary>
    internal Func<List<OperationInfo>> HeldSteps { get; set; } = () => [];

    public async Task PrepareRepairAsync(OperationRepair repair, CancellationToken cancellationToken)
    {
        await WaitForRecoveryOwnershipAsync(cancellationToken);
        await _admissionGate.WaitAsync(cancellationToken);
        try
        {
            var replacement = CopyRepair(repair);
            ValidateNewRepair(replacement);

            await _repairStateGate.WaitAsync(cancellationToken);
            try
            {
                if (_repairs.ContainsKey(replacement.Id))
                {
                    throw new InvalidOperationException($"Operation repair {replacement.Id} is already prepared.");
                }

                PersistRepairs(replacement);
                _repairs[replacement.Id] = replacement;
            }
            finally
            {
                _repairStateGate.Release();
            }
        }
        finally
        {
            _admissionGate.Release();
        }

        // Before the run's first delete, and after the admission gate: the generation change waits for a Steam
        // Start's send (up to its 30 s answer), which must hold back no other repair and not the live ingest's log lock.
        if (RemovesCacheFiles(repair.Type))
        {
            // The repair is saved, so a failure here must not stop the run that owns it: a refused run would leave a
            // saved repair for the next start to replay. The end changes the generation and marks the figure again.
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<CacheManagementService>().MarkRemovalStartAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not mark the Cache Size figure outdated at the start of operation {OperationId}",
                    repair.Id);
            }
        }
    }

    public async Task StartWorkAsync(
        Guid operationId,
        string? datasource,
        CancellationToken cancellationToken)
    {
        await WaitForRecoveryOwnershipAsync(cancellationToken);

        while (true)
        {
            Task? blocker = null;
            await _admissionGate.WaitAsync(cancellationToken);
            try
            {
                var current = GetRequiredRepair(operationId);
                if (current.Phase == OperationRepairPhase.Running)
                {
                    await SaveRepairCoreAsync(
                        current,
                        next => RecordWorkStart(next, datasource),
                        cancellationToken);
                    return;
                }
                if (current.Phase != OperationRepairPhase.Prepared)
                {
                    throw new InvalidOperationException(
                        $"Operation repair {operationId} cannot start mutation from phase {current.Phase}.");
                }

                // A log pass waits for no repair: the log file lock keeps it apart from a repair's
                // log steps.
                var pending = current.Type == OperationType.LogProcessing ? null : GetBlockingRepair();
                if (pending is not null)
                {
                    // An outcome that has not landed owes no repair yet, so it is waited for, never claimed.
                    blocker = _pendingOutcomes.ContainsKey(pending.Id)
                        ? _workChanged.Task
                        : ClaimRepairTask(pending.Id, _startupRepairs.ContainsKey(pending.Id));
                }
                else
                {
                    await SaveRepairCoreAsync(
                        current,
                        next =>
                        {
                            next.Phase = OperationRepairPhase.Running;
                            RecordWorkStart(next, datasource);
                        },
                        cancellationToken);
                    return;
                }
            }
            finally
            {
                _admissionGate.Release();
            }

            // _workChanged.Task and the shared repair task from ClaimRepairTask take no caller token
            await blocker.WaitAsync(cancellationToken);
        }
    }

    public async Task SaveRepairAsync(
        Guid operationId,
        Action<OperationRepair> update,
        CancellationToken cancellationToken)
    {
        await WaitForRecoveryOwnershipAsync(cancellationToken);

        await _repairStateGate.WaitAsync(cancellationToken);
        try
        {
            var current = GetRequiredRepair(operationId);
            try
            {
                // An earlier checkpoint whose write failed is written first by this save, so the newer one wins
                // and the outcome save does not replay the older one over it.
                _unsavedChanges.TryGetValue(operationId, out var kept);
                SaveRepairCore(
                    current,
                    next =>
                    {
                        kept?.Invoke(next);
                        update(next);
                        if (next.Phase != current.Phase)
                        {
                            throw new InvalidOperationException(
                                $"Operation repair {operationId} phase changes are owned by the lifecycle.");
                        }
                    });
                _unsavedChanges.TryRemove(operationId, out _);
            }
            catch (Exception exception) when (current.Phase == OperationRepairPhase.Running
                && exception is IOException or UnauthorizedAccessException)
            {
                // A checkpoint whose file write failed (a rejected change is never kept) is carried by
                // the outcome save, so the repair still sees what the owner recorded.
                _unsavedChanges.AddOrUpdate(operationId, update, (_, kept) => kept + update);
                throw;
            }
        }
        finally
        {
            _repairStateGate.Release();
        }
    }

    /// <summary>
    /// Sets a warning on a job's run and keeps it on the job's repair record, so a run restored while
    /// its repair still runs ends with it. A run with no record keeps it on the run only.
    /// </summary>
    public async Task SetRunWarningAsync(Guid operationId, RunWarning warning)
    {
        _operationTracker.SetWarning(operationId, warning);
        var stoppingToken = _applicationLifetime.ApplicationStopping;
        await WaitForRecoveryOwnershipAsync(stoppingToken);
        await _repairStateGate.WaitAsync(stoppingToken);
        try
        {
            // A completed log-processing record is dropped (ForgetCompletedLogRepairAsync); nothing restores it.
            if (!_repairs.TryGetValue(operationId, out var current))
            {
                return;
            }
            SaveRepairCore(current, next =>
            {
                next.Warnings ??= [];
                next.Warnings.RemoveAll(existing => existing.StageKey == warning.StageKey);
                next.Warnings.Add(warning);
            });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The run still shows the warning; only a restart before the record's next save loses it.
            _logger.LogWarning(
                exception,
                "Could not keep a warning on the repair record of operation {OperationId}",
                operationId);
        }
        finally
        {
            _repairStateGate.Release();
        }
    }

    /// <summary>
    /// Adds a datasource to the ones a job's warning already names. A job handles its datasources one
    /// after the other, and its card shows one warning for each key.
    /// </summary>
    public Task AddRunWarningDatasourceAsync(Guid operationId, string stageKey, string datasource)
    {
        // A value restored after a restart is a JSON element, so read its text.
        string? named = _operationTracker.GetOperation(operationId)?.Warnings
            .FirstOrDefault(warning => warning.StageKey == stageKey)
            ?.Context["datasources"]?.ToString();
        return SetRunWarningAsync(operationId, new RunWarning(
            stageKey,
            new Dictionary<string, object?> { ["datasources"] = named is null ? datasource : $"{named}, {datasource}" }));
    }

    public Task MarkLogRewriteStartedAsync(Guid operationId, string datasource)
    {
        // A step on a datasource with no start position yet has none to lower. Saved now, because the first-start
        // seed can store one before the repair runs. The answer holds for every later try of the step: the seeded
        // position is the line the install starts at, and a reset would import every line before it.
        bool startUnset = _stateService.IsLogStartUnset(datasource);
        // A later try of such a step can find the position the seed stored since. The rewrite can take out lines it
        // counts, and a stop before the lowered position is saved would skip as many new ones. So the seed counts the
        // log again after the rewrite.
        if (GetRequiredRepair(operationId).Sources.Any(source =>
            LogStepUnfinished(source)
            && !source.ResetLogPositions
            && string.Equals(source.Datasource, datasource, StringComparison.OrdinalIgnoreCase)))
        {
            _stateService.UnsetLogStart(datasource);
        }
        return SaveRepairSourceAsync(operationId, datasource, source =>
        {
            if (startUnset)
            {
                source.ResetLogPositions = false;
            }
            source.LogRewriteStarted = true;
        });
    }

    public Task MarkLogPositionsKeptAsync(Guid operationId, string datasource)
    {
        return SaveRepairSourceAsync(operationId, datasource, source => source.LogPositionsKept = true);
    }

    private Task SaveRepairSourceAsync(
        Guid operationId,
        string datasource,
        Action<OperationRepairSource> change)
    {
        return SaveRepairAsync(
            operationId,
            repair => change(repair.Sources.SingleOrDefault(
                    candidate => string.Equals(candidate.Datasource, datasource, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"Operation repair {repair.Id} does not contain datasource '{datasource}'.")),
            CancellationToken.None);
    }

    public Task FinishRepairAsync(
        Guid operationId,
        bool success,
        bool canceled,
        string? error)
    {
        return FinishRepairAsync(operationId, success, canceled, error, update: null);
    }

    internal async Task FinishRepairAsync(
        Guid operationId,
        bool success,
        bool canceled,
        string? error,
        Action<OperationRepair>? update,
        bool owesNoRepair = false)
    {
        var stoppingToken = _applicationLifetime.ApplicationStopping;
        await WaitForRecoveryOwnershipAsync(stoppingToken);
        await RecordOutcomeAsync(operationId, success, canceled, error, update, forceStop: false, owesNoRepair, stoppingToken);
        // A stop that saved its cancel first owns the ending, live as after a restart: a force stop's saved outcome, or
        // X or a force stop while the job's run went on after its outcome save. The run ends canceled before this
        // job's own completion can show another one.
        if (!canceled &&
            _repairs.TryGetValue(operationId, out var saved) &&
            (saved.Outcome == OperationStatus.Canceled || saved.RunCanceled) &&
            _operationTracker.GetOperation(operationId) is { CompletedFlag: 0 })
        {
            CompleteRunFromRecord(saved);
        }
    }

    // Force stop records the outcome in one call that never waits for a repair or a failed save, so
    // the request returns at once; the owner's own FinishRepairAsync still follows it. Returns true when the
    // job had already saved its final outcome (a log pass may have dropped its record already): its owner then
    // completes the run a few statements later with its own completion events, the same ending a restart restores,
    // so the force stop must not complete it. A job whose run goes on after its save gets the stop recorded and
    // false back, so the force stop ends the card at once.
    public async Task<bool> RecordForceStopAsync(Guid operationId)
    {
        if (!_repairs.ContainsKey(operationId) && !_completedRepairs.ContainsKey(operationId))
        {
            return false;
        }

        var stoppingToken = _applicationLifetime.ApplicationStopping;
        await WaitForRecoveryOwnershipAsync(stoppingToken);
        var ownerSaved = await RecordOutcomeAsync(
            operationId,
            success: false,
            canceled: true,
            error: null,
            update: null,
            forceStop: true,
            // The job may still be writing.
            owesNoRepair: false,
            stoppingToken);
        // The force stop completes the card before the owner's own run end, so the Cache Size cards read the
        // stopped run's scan rule on that Complete event; an owner that already saved applies it itself.
        // A record the stop finished (its work never started) deleted nothing.
        if (!ownerSaved
            && _repairs.TryGetValue(operationId, out var stopped)
            && stopped.Phase != OperationRepairPhase.Completed
            && ScansCacheAtRepair(stopped.Type))
        {
            await using var scope = _scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<CacheManagementService>()
                .UpdateCachedScanAfterRunAsync(operationId);
        }
        return ownerSaved;
    }

    // The jobs whose cache step deletes cache files: their repair scans the cache, and their run end applies the
    // Cache Size scan rule. Sibling cache-mutating OperationType lists: OperationConflictChecker
    // (IsCacheMutatingRemoval, UsesCacheLock, ConflictsWithCacheSizeScan, IsHeavyDataOp, RepairBlocks) and
    // CacheManagementService.ChangesCountedFiles.
    private static bool ScansCacheAtRepair(OperationType type) =>
        type is OperationType.CacheClearing
            or OperationType.GameRemoval
            or OperationType.ServiceRemoval
            or OperationType.CorruptionRemoval;

    // The jobs with a repair record that delete cache files (an unmapped removal keeps none and marks on its own run).
    // Each changes the cache generation and marks the Cache Size figure outdated when it starts and again when it
    // ends; log removal, detection and log processing do neither. See sibling OperationType lists noted above.
    internal static bool RemovesCacheFiles(OperationType type) =>
        ScansCacheAtRepair(type) || type == OperationType.EvictionRemoval;

    // X while a job's run goes on after its outcome save (an eviction scan's remove step) is saved at once, so an app
    // stop before the job's last save still restores the canceled card. Any other X is the owner's to record.
    public async Task RecordCancelAsync(Guid operationId)
    {
        // The record's flag is read under the admission gate, so an X that lands while the job's early save holds the
        // gate still finds the run going on once that save is done.
        if (!_repairs.ContainsKey(operationId))
        {
            return;
        }

        var stoppingToken = _applicationLifetime.ApplicationStopping;
        await _admissionGate.WaitAsync(stoppingToken);
        try
        {
            if (_repairs.TryGetValue(operationId, out var current) && current.RunContinues)
            {
                await SaveRunEndingAsync(current, next => next.RunCanceled = true, stoppingToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not save the cancel of operation {OperationId}", operationId);
        }
        finally
        {
            _admissionGate.Release();
        }
    }

    private async Task<bool> RecordOutcomeAsync(
        Guid operationId,
        bool success,
        bool canceled,
        string? error,
        Action<OperationRepair>? update,
        bool forceStop,
        bool owesNoRepair,
        CancellationToken cancellationToken)
    {
        OperationRepair? saved = null;
        var nextPhase = OperationRepairPhase.Repairing;
        var refreshDownloads = false;
        var saveFailed = false;
        var startRetry = false;
        await _admissionGate.WaitAsync(cancellationToken);
        try
        {
            var phase = _completedRepairs.ContainsKey(operationId)
                ? OperationRepairPhase.Completed
                : GetRequiredRepair(operationId).Phase;
            if (phase is OperationRepairPhase.Repairing or OperationRepairPhase.Completed)
            {
                // A job that saved its outcome before more work on the same run (an eviction scan's remove step and
                // tail) is still running: a stop is recorded at once, and the owner's last call records how the run
                // ended, so a restart restores the ending the session showed.
                var continuing = _repairs.TryGetValue(operationId, out var stored) && stored.RunContinues;
                if (continuing)
                {
                    // A real failure after the person's stop ends red, unless the stop already ended the run gray; a stop
                    // that came after the job's last token check still ends gray once the work is done.
                    var runEnded = _operationTracker.GetOperation(operationId) is { CompletedFlag: not 0 };
                    try
                    {
                        await SaveRunEndingAsync(
                            stored!,
                            next =>
                            {
                                if (forceStop)
                                {
                                    // A force stop ends the run here, so the job's last save finds no run going on and
                                    // keeps this stop, even when it lands before the force stop completes the card.
                                    next.RunContinues = false;
                                    next.RunCanceled = true;
                                    return;
                                }
                                next.RunContinues = false;
                                next.RunCanceled = canceled || next.RunCanceled && (success || runEnded);
                                next.RunError = success || canceled ? null : error;
                                // A failure's values are saved beside its key here as they are beside Error below.
                                if (!success && !canceled) update?.Invoke(next);
                            },
                            cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Could not save how the run of operation {OperationId} ended", operationId);
                    }
                }
                // A force stop that landed first saved no metrics, so the owner's final ones are saved
                // before the barrier opens and the repair reads them; a failed save still opens it.
                if (phase == OperationRepairPhase.Repairing && !forceStop && update is not null)
                {
                    try
                    {
                        await SaveRepairCoreAsync(GetRequiredRepair(operationId), update, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Could not save the final metrics for operation {OperationId}",
                            operationId);
                    }
                }
                if (!forceStop && _forceStoppedOwners.TryRemove(operationId, out _))
                {
                    SignalWorkChanged();
                }
                if (phase == OperationRepairPhase.Repairing)
                {
                    _ = ClaimRepairTask(operationId, _startupRepairs.ContainsKey(operationId));
                }
                return !continuing;
            }

            // A prepared record never started its work, so it owes no repair, and neither does a job that says it
            // left nothing half done; a log pass that owes only a downloads refresh sends it here instead of
            // through a repair.
            var current = GetRequiredRepair(operationId);
            // A force stop whose own save failed has already ended the run canceled; the job's later save keeps that
            // ending, so a restart restores the canceled card the session showed.
            if (!forceStop &&
                _operationTracker.GetOperation(operationId) is { CompletedFlag: not 0, Status: OperationStatus.Canceled })
            {
                success = false;
                canceled = true;
                error = null;
            }
            if (phase == OperationRepairPhase.Prepared || owesNoRepair || IsDownloadsRefreshOnly(current))
            {
                nextPhase = OperationRepairPhase.Completed;
            }
            try
            {
                await SaveRepairCoreAsync(
                    current,
                    next =>
                    {
                        if (!next.Outcome.HasValue)
                        {
                            _unsavedChanges.TryGetValue(operationId, out var kept);
                            (kept + update)?.Invoke(next);
                            // A person's stop that landed before this save found no run going on to record; a run that goes
                            // on after this save keeps it, so an app stop before the job's last save restores the canceled card.
                            if (next.RunContinues && _operationTracker.GetOperation(operationId) is { Canceled: true })
                            {
                                next.RunCanceled = true;
                            }
                            next.Outcome = success
                                ? OperationStatus.Completed
                                : canceled
                                    ? OperationStatus.Canceled
                                    : OperationStatus.Failed;
                            next.Error = error;
                            // The system clock, since the cache-size scan's save time it is compared with reads it.
                            next.RunEndedAt = DateTime.UtcNow;
                        }
                        next.Phase = nextPhase;
                        if (nextPhase == OperationRepairPhase.Completed)
                        {
                            next.CompletedAt = UtcNow;
                            refreshDownloads = NeedsDownloadsRefresh(next);
                        }
                        saved = next;
                    },
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed to save the repair outcome for operation {OperationId}",
                    operationId);
                saveFailed = true;
                _operationTracker.BeginRepair(operationId);
                // The owner's call carries the real outcome and its update, so it replaces a stored
                // force stop: a retry that landed with force stop's forceStop: true after the owner had
                // already called would add an owner barrier nobody removes.
                Func<Task> retry = () => RecordOutcomeAsync(
                    operationId,
                    success,
                    canceled,
                    error,
                    update,
                    forceStop,
                    owesNoRepair,
                    cancellationToken);
                startRetry = _pendingOutcomes.TryAdd(operationId, retry);
                if (!startRetry && !forceStop)
                {
                    _pendingOutcomes[operationId] = retry;
                }
            }

            if (!saveFailed)
            {
                _unsavedChanges.TryRemove(operationId, out _);
                if (phase == OperationRepairPhase.Running)
                {
                    SignalWorkChanged();
                }
                if (nextPhase == OperationRepairPhase.Repairing)
                {
                    if (forceStop)
                    {
                        _forceStoppedOwners.TryAdd(operationId, 0);
                    }
                    _operationTracker.BeginRepair(operationId);
                    _ = ClaimRepairTask(operationId, recovery: false);
                }
            }
        }
        finally
        {
            _admissionGate.Release();
        }

        if (startRetry)
        {
            _ = Task.Run(async () =>
            {
                var wait = true;
                while (true)
                {
                    if (wait)
                    {
                        await WaitUntilAsync(UtcNow.Add(_repairRetryDelay), cancellationToken);
                    }

                    Func<Task> call;
                    await _admissionGate.WaitAsync(cancellationToken);
                    try
                    {
                        // An owner's outcome that landed on its own already settled this retry.
                        if (!_pendingOutcomes.TryGetValue(operationId, out var pending))
                        {
                            return;
                        }
                        call = pending;
                    }
                    finally
                    {
                        _admissionGate.Release();
                    }
                    await call();

                    OperationRepairPhase? landed = null;
                    await _admissionGate.WaitAsync(cancellationToken);
                    try
                    {
                        var stored = _completedRepairs.ContainsKey(operationId)
                            ? OperationRepairPhase.Completed
                            : GetRequiredRepair(operationId).Phase;
                        wait = stored is not (OperationRepairPhase.Repairing or OperationRepairPhase.Completed);
                        // An owner's call that replaced the stored one while it ran still has to run.
                        if (!wait && _pendingOutcomes.TryRemove(KeyValuePair.Create(operationId, call)))
                        {
                            SignalWorkChanged();
                            landed = stored;
                        }
                    }
                    finally
                    {
                        _admissionGate.Release();
                    }

                    if (landed.HasValue)
                    {
                        _operationTracker.NotifyBlockerCleared();
                        if (landed == OperationRepairPhase.Completed)
                        {
                            // A skipped record or a log pass has no repair task to end its row.
                            _operationTracker.EndRepair(operationId, null);
                        }
                        return;
                    }
                }
            }, cancellationToken);
        }
        if (saveFailed)
        {
            return false;
        }

        if (nextPhase == OperationRepairPhase.Completed)
        {
            if (refreshDownloads)
            {
                await using var scope = _scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ISignalRNotificationService>()
                    .NotifyAllAsync(SignalREvents.DownloadsRefresh);
            }
            CleanupCompletedRepairReceipts(saved!);
            await ForgetCompletedLogRepairAsync(operationId, cancellationToken);
        }
        if (forceStop)
        {
            return false;
        }

        // The owner's landed outcome also settles a stored retry (a force stop whose save failed, or
        // this call replayed by the retry loop), so the record stops blocking now instead of after
        // that retry's delay. The outcome is already saved, so a stopping app still settles it.
        var settled = false;
        await _admissionGate.WaitAsync(CancellationToken.None);
        try
        {
            settled = _pendingOutcomes.TryRemove(operationId, out _);
            if (settled)
            {
                SignalWorkChanged();
            }
        }
        finally
        {
            _admissionGate.Release();
        }
        if (settled)
        {
            _operationTracker.NotifyBlockerCleared();
            if (nextPhase == OperationRepairPhase.Completed)
            {
                // A skipped record or a log pass has no repair task to end its row.
                _operationTracker.EndRepair(operationId, null);
            }
        }
        return false;
    }

    public async Task WaitForRecoveryOwnershipAsync(CancellationToken cancellationToken)
    {
        // _recoveryOwnership.Task is a TaskCompletionSource task and takes no token
        await _recoveryOwnership.Task.WaitAsync(cancellationToken);
    }

    public IReadOnlyList<OperationRepair> GetPendingRepairs()
    {
        return _repairs.Values
            .Where(repair => repair.Phase != OperationRepairPhase.Completed)
            .OrderBy(repair => repair.StartedAt)
            .Select(CopyRepair)
            .ToList();
    }

    public OperationRepair? GetBlockingRepair()
    {
        return _repairs.Values
            .Where(repair => repair.Phase == OperationRepairPhase.Repairing && !HasFailedOut(repair.Id)
                || _pendingOutcomes.ContainsKey(repair.Id))
            .OrderBy(repair => repair.StartedAt)
            .Select(CopyRepair)
            .FirstOrDefault();
    }

    /// <summary>
    /// Registers a scan only while no repair blocks it. Retry claims a repair under this gate and the
    /// repair reads running scans under it, so either the repair sees the scan's row or this check sees
    /// the repair. Returns null when a repair blocks the scan.
    /// </summary>
    public async Task<Guid?> RegisterUnlessRepairBlocksAsync(Func<Guid> register, CancellationToken cancellationToken)
    {
        await _admissionGate.WaitAsync(cancellationToken);
        try
        {
            return GetBlockingRepair() is null ? register() : null;
        }
        finally
        {
            _admissionGate.Release();
        }
    }

    public async Task<bool> RetryRepairAsync(Guid operationId)
    {
        var stoppingToken = _applicationLifetime.ApplicationStopping;
        // A prefill Start checks for a repair like this one and adds its run under the wait queue's gate, so the check below
        // and BeginRepair run under it too. That gate comes before the admission gate, the order a detection start
        // takes, so a Retry never waits for it while holding the admission gate.
        await using var scope = _scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IOperationWaitlist>().RunLockedAsync(async () =>
        {
            await WaitForRecoveryOwnershipAsync(stoppingToken);
            await _admissionGate.WaitAsync(stoppingToken);
            try
            {
                // The repair's log step would stop a running unmapped removal, so a person's Retry is
                // refused like their other log actions; the flag is set under this gate.
                EnsureNoUnmappedRemovalRunning();
                // While the failed run still holds its task entry, a claim would get that ending task
                // back and start nothing. A card closed elsewhere would leave the new run with no card.
                if (!_repairs.TryGetValue(operationId, out var repair)
                    || repair.Phase != OperationRepairPhase.Repairing
                    || !HasFailedOut(operationId)
                    || _repairTasks.ContainsKey(operationId)
                    || _operationTracker.GetOperation(operationId) is null or { Closed: true })
                {
                    return false;
                }

                if (PrefillRunsBeside(repair, scope.ServiceProvider))
                    throw new ConflictException("Another operation is touching the same cache files. Wait for it to finish.")
                    {
                        StageKey = OverlapRefusalKey
                    };

                _repairFailures.TryRemove(operationId, out _);
                _operationTracker.BeginRepair(operationId);
                _ = ClaimRepairTask(operationId, _startupRepairs.ContainsKey(operationId));
                return true;
            }
            finally
            {
                _admissionGate.Release();
            }
        }, stoppingToken);
    }

    private const string OverlapRefusalKey = "errors.conflict.overlappingEntity";

    // A clear's repair deletes every prefill cached record, and a service or game removal's repair those of its
    // platform, so a run going now would lose the records of games it saved, or record games afterwards whose files
    // were deleted. Once begun, the repair holds back new prefill starts itself. Read under the wait queue's gate,
    // where a prefill Start checks for the repair and adds its run.
    private static bool PrefillRunsBeside(OperationRepair repair, IServiceProvider services) =>
        repair.Type == OperationType.CacheClearing
            ? PrefillDaemonServiceBase.ResolveAllDaemons(services).Any(daemon => daemon.HasActiveRun())
            : repair.Removal is { } removal
                && PrefillDaemonServiceBase.RemovedPlatform(repair.Type, removal) is { } platform
                && PrefillDaemonServiceBase.ResolveDaemon(services, platform)?.HasActiveRun() == true;

    // The user-chosen limit: with one wait of _repairRetryDelay between attempts, a failing repair
    // holds the queue for about two minutes before it fails out.
    private const int RepairAttemptLimit = 3;

    private bool HasFailedOut(Guid operationId)
    {
        return _repairFailures.TryGetValue(operationId, out var failures) && failures >= RepairAttemptLimit;
    }

    public bool OwnsRepair(Guid operationId)
    {
        return _repairs.ContainsKey(operationId);
    }

    private async Task ClaimRecoveryOwnershipAsync(CancellationToken cancellationToken)
    {
        await _admissionGate.WaitAsync(cancellationToken);
        try
        {
            if (_recoveryOwnership.Task.IsCompleted)
            {
                await _recoveryOwnership.Task;
                return;
            }

            try
            {
                List<OperationRepair> loaded;
                var changed = false;
                Exception? unreadableFileError = null;
                try
                {
                    loaded = _stateService.LoadOperationRepairs().Select(CopyRepair).ToList();
                    foreach (var repair in loaded)
                    {
                        ValidateStoredRepair(repair);
                    }

                    var keyless = loaded.Where(SavedWithoutGameKey).ToList();
                    if (keyless.Count > 0)
                    {
                        // A finished one is forgotten; an unfinished one cannot tell which game to finish, so each
                        // datasource it touched gets a full repair, and every other record still resumes on its own.
                        var touched = keyless
                            .Where(repair => repair.Phase != OperationRepairPhase.Completed)
                            .SelectMany(repair => repair.Sources)
                            .Select(source => source.Datasource)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        // A saved full repair that has not reset its log positions yet still redoes everything a
                        // new one would.
                        touched.ExceptWith(loaded
                            .Where(repair => repair.CacheClearing is { FullRepair: true }
                                && repair.Phase != OperationRepairPhase.Completed)
                            .SelectMany(repair => repair.Sources)
                            .Where(LogStepUnfinished)
                            .Select(source => source.Datasource));
                        await using AsyncServiceScope scope = _scopes.CreateAsyncScope();
                        DatasourceCapabilityService capabilityService = scope.ServiceProvider.GetRequiredService<DatasourceCapabilityService>();
                        List<ResolvedDatasource> touchedDatasources = scope.ServiceProvider.GetRequiredService<DatasourceService>().GetDatasources()
                            .Where(datasource => touched.Contains(datasource.Name))
                            .ToList();
                        List<OperationRepair> fullRepairs = await NewFullRepairsAsync(touchedDatasources, capabilityService, cancellationToken);

                        foreach (var repair in keyless.Where(repair => repair.Phase != OperationRepairPhase.Completed))
                        {
                            // The full repair removes no game, so this line names the game that has to be removed again.
                            _logger.LogWarning(
                                "Dropped unfinished removal {OperationId} ({Name}) saved without its game key; the game stays listed until it is removed again",
                                repair.Id,
                                repair.Name);
                        }

                        // Each one stays in the file as finished until recovery has removed its root receipt and
                        // scan checkpoint, so a restart before then still cleans them and queues no second repair.
                        foreach (var repair in keyless.Where(repair => repair.Phase != OperationRepairPhase.Completed))
                        {
                            if (!repair.Outcome.HasValue)
                            {
                                repair.Outcome = OperationStatus.Failed;
                                repair.Error = InterruptedByRestartError;
                            }
                            repair.Phase = OperationRepairPhase.Completed;
                            repair.CompletedAt = UtcNow;
                            repair.RetryAtUtc = null;
                        }

                        _droppedKeylessRepairs = keyless;
                        loaded = loaded.Except(keyless).Concat(fullRepairs).ToList();
                        changed = true;
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException)
                {
                    // Salvaging the readable rows would silently drop whichever pending repair sat
                    // in a damaged one, so every datasource gets one full repair instead. Keep the
                    // unreadable file on disk until the replacement repairs are built and flushed,
                    // so a stalled log mount, host stop, or failed save leaves recovery intact for
                    // the next start.
                    unreadableFileError = ex;
                    await using AsyncServiceScope scope = _scopes.CreateAsyncScope();
                    DatasourceCapabilityService capabilityService = scope.ServiceProvider.GetRequiredService<DatasourceCapabilityService>();
                    loaded = await NewFullRepairsAsync(
                        scope.ServiceProvider.GetRequiredService<DatasourceService>().GetDatasources(),
                        capabilityService,
                        cancellationToken);
                    changed = true;
                }

                var replacements = new List<OperationRepair>(loaded.Count);
                foreach (var repair in loaded)
                {
                    if (repair.Phase != OperationRepairPhase.Completed)
                    {
                        _startupRepairs.TryAdd(repair.Id, 0);
                        if (!repair.Outcome.HasValue)
                        {
                            repair.Outcome = OperationStatus.Failed;
                            repair.Error = InterruptedByRestartError;
                        }
                        // No run goes on across a restart, so a record that saved no end ended by now.
                        repair.RunEndedAt ??= DateTime.UtcNow;
                        if (repair.Phase != OperationRepairPhase.Repairing)
                        {
                            repair.Phase = OperationRepairPhase.Repairing;
                        }
                        changed = true;
                    }

                    replacements.Add(repair);
                }

                if (changed)
                {
                    string? movedTo = _stateService.SaveOperationRepairs(
                        replacements.Concat(_droppedKeylessRepairs).ToList(),
                        setAsideUnreadable: unreadableFileError is not null);
                    if (movedTo is not null)
                    {
                        _logger.LogError(
                            unreadableFileError,
                            "Moved the unreadable operation repair file to {Path}; every datasource gets a full cache repair",
                            movedTo);
                    }
                }

                var forgotten = replacements
                    .Where(CanForgetCompletedLogRepair)
                    .ToList();
                var retained = replacements;
                if (forgotten.Count > 0)
                {
                    var forgottenIds = forgotten.Select(repair => repair.Id).ToHashSet();
                    var trimmed = replacements
                        .Where(repair => !forgottenIds.Contains(repair.Id))
                        .ToList();
                    try
                    {
                        _stateService.SaveOperationRepairs(trimmed.Concat(_droppedKeylessRepairs).ToList());
                        retained = trimmed;
                        foreach (var repair in forgotten)
                        {
                            _completedRepairs[repair.Id] = repair.CompletedAt!.Value;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Could not remove completed log-processing repairs during recovery ownership");
                    }
                }

                foreach (var repair in retained)
                {
                    _repairs[repair.Id] = repair;
                }
                _recoveryOwnership.TrySetResult(true);
            }
            catch (Exception ex)
            {
                _recoveryOwnership.TrySetException(ex);
                throw;
            }
        }
        finally
        {
            _admissionGate.Release();
        }
    }

    private async Task<List<OperationRepair>> NewFullRepairsAsync(
        IReadOnlyList<ResolvedDatasource> datasources,
        DatasourceCapabilityService capabilityService,
        CancellationToken cancellationToken)
    {
        DatasourceCapabilities[] capabilities = await Task.WhenAll(
            datasources.Select(datasource => capabilityService.GetCapabilitiesAsync(datasource, cancellationToken)));
        List<OperationRepair> repairs = new(datasources.Count);
        for (int index = 0; index < datasources.Count; index++)
        {
            repairs.Add(NewFullRepair(datasources[index], capabilities[index]));
        }

        return repairs;
    }

    private OperationRepair NewFullRepair(ResolvedDatasource datasource, DatasourceCapabilities capabilities)
    {
        return new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.CacheClearing,
            Name = "Full cache repair",
            StartedAt = UtcNow,
            Phase = OperationRepairPhase.Repairing,
            Outcome = OperationStatus.Canceled,
            Sources =
            [
                new OperationRepairSource
                {
                    Datasource = datasource.Name,
                    LogRoot = datasource.LogPath,
                    CacheRoot = datasource.CachePath,
                    // A datasource that cannot map cache files is not scanned,
                    // but still gets its detection and corruption refresh.
                    KeyScheme = capabilities.CanMapLogicalObjects
                        ? DatasourceCapabilityService.GetSchemeWireValue(capabilities)
                        : null,
                    NativeLaunchAuthorized = true,
                    LogRewriteStarted = true,
                    // Without a saved position there is none to set back, and a saved 0 would end a first start
                    // that has not found its start line yet. The list of datasources still to seed is written later.
                    ResetLogPositions = _stateService.GetLogSourcePositions(datasource.Name).Count > 0
                        || _stateService.GetLogPosition(datasource.Name) > 0,
                    RefreshDownloads = true,
                    ReconcileCache = true,
                    RefreshDetection = true,
                    InvalidateCorruption = true
                }
            ],
            CacheClearing = new CacheClearingRepair
            {
                EntityKey = datasource.Name,
                FullRepair = true
            }
        };
    }

    private void StartRecovery(CancellationToken cancellationToken)
    {
        _recoveryTask ??= RecoverAfterSetupAsync(cancellationToken);
        _ = ObserveRecoveryAsync(_recoveryTask, cancellationToken);
    }

    private async Task RecoverAfterSetupAsync(CancellationToken cancellationToken)
    {
        await _stateService.WaitForSetupCompletedAsync(cancellationToken);
        await ClearOrphanedCorruptionPresentationAsync(cancellationToken);

        var cleaned = new HashSet<Guid>();
        foreach (var repair in _droppedKeylessRepairs)
        {
            if (CleanupCompletedRepairReceipts(repair))
            {
                cleaned.Add(repair.Id);
            }
        }

        var scanIds = _droppedKeylessRepairs
            .Where(repair => repair.EvictionScanId.HasValue)
            .Select(repair => repair.EvictionScanId!.Value)
            .ToHashSet();
        var checkpointsDeleted = scanIds.Count == 0;
        if (scanIds.Count > 0)
        {
            // A record dropped during its repair scan left an unfinalized checkpoint, which the retention
            // prune never removes. No record names that scan any more, so a failure here stops no repair.
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var checkpoints = await context.EvictionScanCheckpoints
                    .Where(checkpoint => scanIds.Contains(checkpoint.OperationId))
                    .ToListAsync(cancellationToken);
                context.EvictionScanCheckpoints.RemoveRange(checkpoints);
                await context.SaveChangesAsync(cancellationToken);
                checkpointsDeleted = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Could not delete the scan checkpoints of dropped removals {OperationIds}",
                    string.Join(", ", _droppedKeylessRepairs.Select(repair => repair.Id)));
            }
        }

        if (!checkpointsDeleted)
        {
            cleaned.RemoveWhere(operationId => _droppedKeylessRepairs
                .Any(repair => repair.Id == operationId && repair.EvictionScanId.HasValue));
        }
        if (cleaned.Count > 0)
        {
            // A record whose cleanup is still pending stays in the file, so the next start tries again.
            await _repairStateGate.WaitAsync(cancellationToken);
            try
            {
                _droppedKeylessRepairs = _droppedKeylessRepairs
                    .Where(repair => !cleaned.Contains(repair.Id))
                    .ToList();
                PersistRepairsWithout([]);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Could not remove the cleaned dropped removals {OperationIds} from the repair file",
                    string.Join(", ", cleaned));
            }
            finally
            {
                _repairStateGate.Release();
            }
        }

        var repairs = _repairs.Values
            .Where(repair => _startupRepairs.ContainsKey(repair.Id))
            .OrderBy(repair => repair.StartedAt)
            .ToList();

        var running = new List<Task>();
        foreach (var repair in repairs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (repair.Phase == OperationRepairPhase.Completed)
            {
                CleanupCompletedRepairReceipts(repair);
                continue;
            }

            running.Add(ClaimRepairTask(repair.Id, recovery: true));
        }
        if (running.Count > 0)
        {
            await Task.WhenAll(running);
        }
    }

    protected virtual async Task ClearOrphanedCorruptionPresentationAsync(
        CancellationToken cancellationToken)
    {
        await using (var scope = _scopes.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<CorruptionDetectionService>()
                .ClearOrphanedPresentationAsync(cancellationToken);
        }
    }

    private async Task ObserveRecoveryAsync(Task recoveryTask, CancellationToken cancellationToken)
    {
        try
        {
            await recoveryTask;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Operation repair recovery stopped unexpectedly");
        }
    }

    private Task ClaimRepairTask(Guid operationId, bool recovery)
    {
        // A failed-out repair runs again only through RetryRepairAsync or a restart.
        if (HasFailedOut(operationId))
        {
            return Task.CompletedTask;
        }

        return _repairTasks.GetOrAdd(
            operationId,
            id => new Lazy<Task>(
                () => RunRepairAsync(id, recovery, _applicationLifetime.ApplicationStopping),
                LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    private async Task RunRepairAsync(
        Guid operationId,
        bool recovery,
        CancellationToken cancellationToken)
    {
        var completed = false;
        string? failure = null;
        RunWarning? failureReason = null;
        try
        {
            if (recovery)
            {
                await _stateService.WaitForSetupCompletedAsync(cancellationToken);
                await RestoreOwnerAsync(CopyRepair(GetRequiredRepair(operationId)), cancellationToken);
                // The restored card ends at once and shows the repair while it runs.
                var refused = false;
                var restored = GetRequiredRepair(operationId);
                if (restored.Phase != OperationRepairPhase.Completed
                    && restored.Type is OperationType.CacheClearing or OperationType.ServiceRemoval or OperationType.GameRemoval)
                {
                    // Checked and begun under the gate a prefill Start takes, as a Retry is. A refused repair is
                    // still begun, so its card shows the refusal with a Retry.
                    await using var scope = _scopes.CreateAsyncScope();
                    refused = await scope.ServiceProvider.GetRequiredService<IOperationWaitlist>().RunLockedAsync(() =>
                    {
                        _operationTracker.BeginRepair(operationId);
                        return Task.FromResult(PrefillRunsBeside(restored, scope.ServiceProvider));
                    }, cancellationToken);
                }
                else if (restored.Phase != OperationRepairPhase.Completed)
                {
                    _operationTracker.BeginRepair(operationId);
                }
                CompleteRunFromRecord(GetRequiredRepair(operationId));
                if (refused)
                {
                    _repairFailures[operationId] = RepairAttemptLimit;
                    failure = OverlapRefusalKey;
                    await ResetRefusedRepairAsync(restored, cancellationToken);
                    return;
                }
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await WaitForRunningWorkAsync(operationId, cancellationToken);

                var repair = CopyRepair(GetRequiredRepair(operationId));
                if (repair.Phase == OperationRepairPhase.Completed)
                {
                    CleanupCompletedRepairReceipts(repair);
                    await ForgetCompletedLogRepairAsync(operationId, cancellationToken);
                    completed = true;
                    return;
                }

                if (repair.RetryAtUtc is { } scheduledRetryAt && scheduledRetryAt > UtcNow)
                {
                    await WaitUntilAsync(scheduledRetryAt, cancellationToken);
                    continue;
                }

                try
                {
                    await _repairGate.WaitAsync(cancellationToken);
                    try
                    {
                        repair = CopyRepair(GetRequiredRepair(operationId));
                        // Waited for only inside the gate: every child a repair starts runs under
                        // it, so this wait never sees another repair's own child.
                        await WaitForNativeProcessesAsync(repair, cancellationToken);
                        await ApplyRepairAsync(repair, cancellationToken);
                        await SaveRepairCoreAsync(
                            GetRequiredRepair(operationId),
                            next =>
                            {
                                next.Phase = OperationRepairPhase.Completed;
                                next.RetryAtUtc = null;
                                next.CompletedAt = UtcNow;
                            },
                            cancellationToken);
                        CleanupCompletedRepairReceipts(GetRequiredRepair(operationId));
                    }
                    finally
                    {
                        _repairGate.Release();
                    }

                    await ForgetCompletedLogRepairAsync(operationId, cancellationToken);
                    completed = true;
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Required repair failed for operation {OperationId}", operationId);
                    _repairFailures.AddOrUpdate(operationId, 1, (_, count) => count + 1);
                    if (HasFailedOut(operationId))
                    {
                        // The record stays Repairing on disk, so Retry or the next start runs it.
                        _logger.LogError(
                            "Repair for operation {OperationId} failed out and waits for a retry",
                            operationId);
                        // A refusal's key and values reach the card, which shows them in the reader's language;
                        // any other failure's own text is in the log above, and the card names only that.
                        failureReason = ScheduledServiceBase.RefusalReason(ex);
                        failure = failureReason is { } refusal ? refusal.StageKey : "errors.operations.repairFailed";
                        // An attempt can change rows or log positions before it fails, so the download and
                        // datasource views read again, as at a repair's finished end.
                        await using var scope = _scopes.CreateAsyncScope();
                        ISignalRNotificationService notifications = scope.ServiceProvider.GetRequiredService<ISignalRNotificationService>();
                        await notifications.NotifyAllAsync(SignalREvents.DownloadsRefresh, new SignalRNotifications.HistoryRefresh());
                        await notifications.NotifyAllAsync(SignalREvents.ServiceCountsChanged);
                        return;
                    }

                    var retryAt = UtcNow.Add(_repairRetryDelay);
                    try
                    {
                        await SaveRepairAsync(
                            operationId,
                            next => next.RetryAtUtc = retryAt,
                            cancellationToken);
                    }
                    catch (Exception saveException) when (!cancellationToken.IsCancellationRequested)
                    {
                        _logger.LogError(
                            saveException,
                            "Failed to save the retry time for operation repair {OperationId}",
                            operationId);
                    }

                    await WaitUntilAsync(retryAt, cancellationToken);
                }
            }
        }
        finally
        {
            // The only place the entry leaves, so a retry can start a new run only after this one
            // has ended; a run the stopping token ended leaves its card to the next start. Retry
            // takes the same gate, so it never starts a run between the removal and the row's end.
            await _admissionGate.WaitAsync(CancellationToken.None);
            try
            {
                _repairTasks.TryRemove(operationId, out _);
                if (completed)
                {
                    _repairFailures.TryRemove(operationId, out _);
                    _operationTracker.EndRepair(operationId, null);
                }
                else if (failure is not null)
                {
                    _operationTracker.EndRepair(operationId, failure, failureReason);
                }
            }
            finally
            {
                _admissionGate.Release();
            }
        }
    }

    /// <summary>
    /// A repair refused at the start waits for a Retry. Its unfinished log step can have left the log shorter than the
    /// saved position, so the import would skip new lines until then. An error is logged and leaves the refusal as it
    /// is, because the Retry resets the positions again.
    /// </summary>
    private async Task ResetRefusedRepairAsync(OperationRepair repair, CancellationToken cancellationToken)
    {
        try
        {
            await using AsyncServiceScope scope = _scopes.CreateAsyncScope();
            IServiceProvider services = scope.ServiceProvider;
            DatasourceService datasourceService = services.GetRequiredService<DatasourceService>();
            List<OperationRepairSource> launchedSources = repair.Sources
                .Where(source => source.NativeLaunchAuthorized
                    && UnchangedDatasource(repair.Id, source, datasourceService) is not null)
                .ToList();
            try
            {
                await ResetUnfinishedLogStepsAsync(repair, launchedSources, services, cancellationToken);
            }
            finally
            {
                // A Datasources row that asked while the reset held the log reads its count again.
                await services.GetRequiredService<ISignalRNotificationService>()
                    .NotifyAllAsync(SignalREvents.ServiceCountsChanged);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not reset the log positions of the refused repair of operation {OperationId}", repair.Id);
        }
    }

    private async Task WaitForRunningWorkAsync(Guid operationId, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task workChanged;
            await _admissionGate.WaitAsync(cancellationToken);
            try
            {
                // A retried repair skips job admission, and a failed-out repair let waiting jobs start,
                // so it waits here, the way a new job would, for a running job that has no repair record
                // to order it: a history upgrade, a database reset, or a corruption or cache size scan
                // (a scan that read the cache before this repair's deletes would save stale results).
                // A cache clear is ordered by its own repair record instead: while it runs, the check
                // below holds this wait, and before it starts work it waits for this repair, so also
                // waiting for its row would leave the two waiting on each other.
                // A force-stopped job whose code still runs is no longer active in the tracker; its hold still lists it.
                var jobRunning = _operationTracker.GetActiveOperations(null).Concat(HeldSteps())
                    .Any(operation => (OperationConflictChecker.IsGlobal(operation.Type)
                            || operation.Type is OperationType.CorruptionDetection or OperationType.CacheSizeScan)
                        && !_repairs.ContainsKey(operation.Id));
                // A force-stopped job may still be finishing its own writes, so its repair waits for
                // the job's FinishRepairAsync. A running log pass never holds a repair back: the log
                // file lock keeps the repair's log steps apart from it.
                if (!jobRunning
                    && !_forceStoppedOwners.ContainsKey(operationId)
                    && !_repairs.Values.Any(repair => repair.Id != operationId
                        && repair.Phase == OperationRepairPhase.Running
                        && repair.Type != OperationType.LogProcessing))
                {
                    return;
                }
                // A job that ends signals no repair work, so the wait looks again each second.
                workChanged = jobRunning
                    ? Task.WhenAny(_workChanged.Task, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken))
                    : _workChanged.Task;
            }
            finally
            {
                _admissionGate.Release();
            }

            // _workChanged.Task and Task.WhenAny take no token
            await workChanged.WaitAsync(cancellationToken);
        }
    }

    private async Task MaintainRepairsAsync(CancellationToken cancellationToken)
    {
        await WaitForRecoveryOwnershipAsync(cancellationToken);
        var cutoff = UtcNow - _completedRepairRetention;

        await _repairStateGate.WaitAsync(cancellationToken);
        try
        {
            var cleanupAccepted = _repairs.Values
                .Where(repair => repair.Phase == OperationRepairPhase.Completed)
                .ToDictionary(
                    repair => repair.Id,
                    CleanupCompletedRepairReceipts);
            var forgotten = _repairs.Values
                .Where(CanForgetCompletedLogRepair)
                .Select(repair => repair.Id)
                .ToHashSet();
            var expired = _repairs.Values
                .Where(repair => repair.Phase == OperationRepairPhase.Completed
                    && repair.CompletedAt < cutoff
                    && cleanupAccepted[repair.Id])
                .Select(repair => repair.Id)
                .ToHashSet();
            var removed = forgotten.Concat(expired).ToHashSet();
            if (removed.Count > 0)
            {
                PersistRepairsWithout(removed);
                foreach (var operationId in removed)
                {
                    if (forgotten.Contains(operationId)
                        && _repairs.TryGetValue(operationId, out var repair))
                    {
                        _completedRepairs[operationId] = repair.CompletedAt!.Value;
                    }
                    _repairs.TryRemove(operationId, out _);
                    _startupRepairs.TryRemove(operationId, out _);
                }
            }

            foreach (var operationId in _completedRepairs
                .Where(item => item.Value < cutoff)
                .Select(item => item.Key))
            {
                _completedRepairs.TryRemove(operationId, out _);
            }
        }
        finally
        {
            _repairStateGate.Release();
        }

        // Until its setup finishes, the database cannot be reached.
        if (!_configuration.GetValue<bool>("Runtime:DatabaseSetupPending"))
        {
            var retainedScanIds = _repairs.Values
                .Where(repair => repair.EvictionScanId.HasValue)
                .Select(repair => repair.EvictionScanId!.Value)
                .ToHashSet();
            await PruneEvictionScanCheckpointsAsync(cutoff, retainedScanIds, cancellationToken);
        }

        foreach (var repair in _repairs.Values.Where(repair => repair.Phase == OperationRepairPhase.Repairing))
        {
            _ = ClaimRepairTask(repair.Id, _startupRepairs.ContainsKey(repair.Id));
        }
    }

    private bool CleanupCompletedRepairReceipts(OperationRepair repair)
    {
        if (repair.Phase != OperationRepairPhase.Completed)
        {
            throw new InvalidOperationException(
                $"Operation repair {repair.Id} cannot remove root receipts before completion.");
        }

        var cleanupAccepted = true;
        foreach (var source in repair.Sources.Where(source => source.ReceiptPath is not null))
        {
            string receiptPath = source.ReceiptPath!;
            string receiptDirectory = Path.GetDirectoryName(receiptPath)!;
            try
            {
                cleanupAccepted &= LogMount.Ask(
                    () => CleanupCompletedRepairReceipt(repair.Id, source),
                    receiptDirectory,
                    MountKind.Cache);
            }
            catch (ServiceUnavailableException exception)
            {
                // A cache folder that does not answer is kept for the next cleanup, the same as one that is missing.
                _logger.LogWarning(
                    exception,
                    "Kept root receipt cleanup pending for completed operation {OperationId} because {ReceiptPath} is unavailable",
                    repair.Id,
                    receiptPath);
                cleanupAccepted = false;
            }
        }
        return cleanupAccepted;
    }

    private bool CleanupCompletedRepairReceipt(Guid operationId, OperationRepairSource source)
    {
        var receiptPath = source.ReceiptPath!;
        var receiptDirectory = Path.GetDirectoryName(receiptPath);
        if (string.IsNullOrWhiteSpace(receiptDirectory) || !Directory.Exists(receiptDirectory))
        {
            _logger.LogWarning(
                "Kept root receipt cleanup pending for completed operation {OperationId} because {ReceiptPath} is unavailable",
                operationId,
                receiptPath);
            return false;
        }

        byte[] receiptBytes;
        try
        {
            receiptBytes = File.ReadAllBytes(receiptPath);
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (IOException exception)
        {
            _logger.LogWarning(
                exception,
                "Kept root receipt cleanup pending for completed operation {OperationId} at {ReceiptPath}",
                operationId,
                receiptPath);
            return false;
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger.LogWarning(
                exception,
                "Kept root receipt cleanup pending for completed operation {OperationId} at {ReceiptPath}",
                operationId,
                receiptPath);
            return false;
        }

        if (!ReceiptMatches(receiptBytes, operationId, source.CacheRoot))
        {
            _logger.LogWarning(
                "Kept root receipt {ReceiptPath} because it does not match completed operation {OperationId}",
                receiptPath,
                operationId);
            return false;
        }

        try
        {
            if (!File.ReadAllBytes(receiptPath).SequenceEqual(receiptBytes))
            {
                _logger.LogWarning(
                    "Kept root receipt {ReceiptPath} because it changed during cleanup for operation {OperationId}",
                    receiptPath,
                    operationId);
                return false;
            }

            File.Delete(receiptPath);
            if (File.Exists(receiptPath))
            {
                _logger.LogWarning(
                    "Kept root receipt cleanup pending for completed operation {OperationId} at {ReceiptPath}",
                    operationId,
                    receiptPath);
                return false;
            }

            _logger.LogInformation(
                "Removed root receipt {ReceiptPath} for completed operation {OperationId}",
                receiptPath,
                operationId);
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (IOException exception)
        {
            _logger.LogWarning(
                exception,
                "Kept root receipt cleanup pending for completed operation {OperationId} at {ReceiptPath}",
                operationId,
                receiptPath);
            return false;
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger.LogWarning(
                exception,
                "Kept root receipt cleanup pending for completed operation {OperationId} at {ReceiptPath}",
                operationId,
                receiptPath);
            return false;
        }
    }

    private static bool ReceiptMatches(byte[] receiptBytes, Guid operationId, string? cacheRoot)
    {
        if (string.IsNullOrWhiteSpace(cacheRoot))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(receiptBytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || root.EnumerateObject().Count() != 4
                || !root.TryGetProperty("version", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var versionNumber)
                || versionNumber != 1
                || !root.TryGetProperty("operationId", out var storedOperationId)
                || storedOperationId.ValueKind != JsonValueKind.String
                || !Guid.TryParse(storedOperationId.GetString(), out var parsedOperationId)
                || parsedOperationId != operationId
                || !root.TryGetProperty("cachePath", out var storedCacheRoot)
                || storedCacheRoot.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("hadCacheFiles", out var hadCacheFiles)
                || hadCacheFiles.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !hadCacheFiles.GetBoolean())
            {
                return false;
            }

            var storedPath = storedCacheRoot.GetString();
            if (string.IsNullOrWhiteSpace(storedPath))
            {
                return false;
            }

            var expected = ResolveCacheRoot(cacheRoot);
            var actual = ResolveCacheRoot(storedPath);
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(expected, actual, comparison);
        }
        catch (Exception exception) when (exception is JsonException
            or ArgumentException
            or IOException
            or NotSupportedException
            or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string ResolveCacheRoot(string cacheRoot)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(cacheRoot));
        return Path.TrimEndingDirectorySeparator(
            directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? directory.FullName);
    }

    protected virtual async Task PruneEvictionScanCheckpointsAsync(
        DateTime cutoff,
        IReadOnlySet<Guid> retainedScanIds,
        CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = _scopes.CreateAsyncScope();
        AppDbContext context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        int removedCount;
        if (context.Database.IsRelational())
        {
            Guid[] retainedIds = retainedScanIds.ToArray();
            removedCount = await context.EvictionScanCheckpoints
                .Where(checkpoint => checkpoint.FinalizedAtUtc < cutoff
                    && !retainedIds.Contains(checkpoint.OperationId))
                .ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            List<EvictionScanCheckpoint> oldFinalized = await context.EvictionScanCheckpoints
                .Where(checkpoint => checkpoint.FinalizedAtUtc < cutoff)
                .ToListAsync(cancellationToken);
            List<EvictionScanCheckpoint> removable = oldFinalized
                .Where(checkpoint => !retainedScanIds.Contains(checkpoint.OperationId))
                .ToList();
            removedCount = removable.Count;
            if (removedCount > 0)
            {
                context.EvictionScanCheckpoints.RemoveRange(removable);
                await context.SaveChangesAsync(cancellationToken);
            }
        }

        if (removedCount == 0)
        {
            return;
        }

        _logger.LogInformation(
            "Removed {Count} finalized eviction scan checkpoints older than the repair retention window",
            removedCount);
    }

    private async Task SaveRepairCoreAsync(
        OperationRepair current,
        Action<OperationRepair> update,
        CancellationToken cancellationToken)
    {
        await _repairStateGate.WaitAsync(cancellationToken);
        try
        {
            SaveRepairCore(current, update);
        }
        finally
        {
            _repairStateGate.Release();
        }
    }

    // How a job's run ended is kept in memory before the state file is written, so a failed write still leaves the live
    // ending right and the record's next save writes it; a restart before that save restores the older record.
    private async Task SaveRunEndingAsync(
        OperationRepair current,
        Action<OperationRepair> update,
        CancellationToken cancellationToken)
    {
        await _repairStateGate.WaitAsync(cancellationToken);
        try
        {
            var latest = GetRequiredRepair(current.Id);
            var replacement = CopyRepair(latest);
            update(replacement);
            ValidateRepairChange(latest, replacement);
            _repairs[replacement.Id] = replacement;
            PersistRepairs(replacement);
        }
        finally
        {
            _repairStateGate.Release();
        }
    }

    private void SaveRepairCore(OperationRepair current, Action<OperationRepair> update)
    {
        var latest = GetRequiredRepair(current.Id);
        var replacement = CopyRepair(latest);
        update(replacement);
        ValidateRepairChange(latest, replacement);
        PersistRepairs(replacement);
        _repairs[replacement.Id] = replacement;
    }

    private void PersistRepairs(OperationRepair replacement)
    {
        var snapshot = _repairs.Values
            .Where(repair => repair.Id != replacement.Id)
            .Append(replacement)
            .Concat(_droppedKeylessRepairs)
            .OrderBy(repair => repair.StartedAt)
            .Select(CopyRepair)
            .ToList();
        _stateService.SaveOperationRepairs(snapshot);
    }

    private void PersistRepairsWithout(HashSet<Guid> operationIds)
    {
        var snapshot = _repairs.Values
            .Where(repair => !operationIds.Contains(repair.Id))
            .Concat(_droppedKeylessRepairs)
            .OrderBy(repair => repair.StartedAt)
            .Select(CopyRepair)
            .ToList();
        _stateService.SaveOperationRepairs(snapshot);
    }

    private async Task ForgetCompletedLogRepairAsync(
        Guid operationId,
        CancellationToken cancellationToken)
    {
        await _repairStateGate.WaitAsync(cancellationToken);
        try
        {
            if (!_repairs.TryGetValue(operationId, out var repair)
                || !CanForgetCompletedLogRepair(repair))
            {
                return;
            }

            try
            {
                PersistRepairsWithout(new HashSet<Guid> { operationId });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Could not remove completed log-processing repair {OperationId}",
                    operationId);
                return;
            }

            _completedRepairs[operationId] = repair.CompletedAt!.Value;
            _repairs.TryRemove(operationId, out _);
            _startupRepairs.TryRemove(operationId, out _);
        }
        finally
        {
            _repairStateGate.Release();
        }
    }

    private static bool CanForgetCompletedLogRepair(OperationRepair repair)
    {
        return repair.Type == OperationType.LogProcessing
            && repair.Phase == OperationRepairPhase.Completed
            && !repair.EvictionScanId.HasValue
            && repair.Sources.All(source => source.ReceiptPath is null);
    }

    private OperationRepair GetRequiredRepair(Guid operationId)
    {
        return _repairs.TryGetValue(operationId, out var repair)
            ? repair
            : throw new KeyNotFoundException($"Operation repair {operationId} was not prepared.");
    }

    private void SignalWorkChanged()
    {
        var previous = _workChanged;
        _workChanged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult(true);
    }

    private static void RecordWorkStart(OperationRepair repair, string? datasource)
    {
        if (datasource is null)
        {
            repair.DatabaseWriteStarted = true;
            return;
        }

        var source = repair.Sources.SingleOrDefault(
            candidate => string.Equals(candidate.Datasource, datasource, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"Operation repair {repair.Id} does not contain datasource '{datasource}'.");
        source.NativeLaunchAuthorized = true;
    }

    private static OperationRepair CopyRepair(OperationRepair repair)
    {
        var json = JsonSerializer.Serialize(repair);
        return JsonSerializer.Deserialize<OperationRepair>(json)
            ?? throw new InvalidDataException($"Operation repair {repair.Id} could not be copied.");
    }

    private static void ValidateNewRepair(OperationRepair repair)
    {
        ValidateStoredRepair(repair);
        if (repair.Phase != OperationRepairPhase.Prepared
            || repair.Outcome.HasValue
            || repair.Error is not null
            || repair.RetryAtUtc.HasValue
            || repair.CompletedAt.HasValue
            || repair.DatabaseWriteStarted
            || repair.Sources.Any(source => source.NativeLaunchAuthorized || source.NativeCompletionAccepted)
            || StateService.HasConfirmedRepairCounters(repair))
        {
            throw new InvalidOperationException($"Operation repair {repair.Id} is not a new prepared repair.");
        }
    }

    private static void ValidateStoredRepair(OperationRepair repair)
    {
        StateService.ValidateOperationRepair(repair);
    }

    private static void ValidateRepairChange(OperationRepair current, OperationRepair replacement)
    {
        ValidateStoredRepair(replacement);
        if (current.Version != replacement.Version
            || current.Id != replacement.Id
            || current.Type != replacement.Type
            || !string.Equals(current.Name, replacement.Name, StringComparison.Ordinal)
            || current.StartedAt != replacement.StartedAt
            || !NoticeEqual(current.Notice, replacement.Notice)
            || !TargetEqual(current.Target, replacement.Target)
            || !CorruptionEqual(current.Corruption, replacement.Corruption)
            || current.Sources.Count != replacement.Sources.Count)
        {
            throw new InvalidOperationException($"Operation repair {current.Id} changed immutable identity.");
        }
        if (!MetricIdentityEqual(current, replacement))
        {
            throw new InvalidOperationException($"Operation repair {current.Id} changed metric identity.");
        }
        if (ConfirmedCountersDecreased(current, replacement))
        {
            throw new InvalidOperationException($"Operation repair {current.Id} reduced confirmed counters.");
        }
        if (replacement.Phase < current.Phase)
        {
            throw new InvalidOperationException($"Operation repair {current.Id} moved to an earlier phase.");
        }
        if (current.Outcome.HasValue && current.Outcome != replacement.Outcome)
        {
            throw new InvalidOperationException($"Operation repair {current.Id} changed its original outcome.");
        }
        if (current.Error is not null && !string.Equals(current.Error, replacement.Error, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Operation repair {current.Id} changed its original error.");
        }
        if (current.CompletedAt.HasValue && current.CompletedAt != replacement.CompletedAt)
        {
            throw new InvalidOperationException($"Operation repair {current.Id} changed its completion time.");
        }
        if (current.DatabaseWriteStarted && !replacement.DatabaseWriteStarted)
        {
            throw new InvalidOperationException($"Operation repair {current.Id} cleared its work checkpoint.");
        }
        if (!EvictionScanPointerAllowed(current, replacement))
        {
            throw new InvalidOperationException($"Operation repair {current.Id} has an invalid scan attempt pointer.");
        }

        for (var index = 0; index < current.Sources.Count; index++)
        {
            var before = current.Sources[index];
            var after = replacement.Sources[index];
            if (!SourceScopeEqual(current.Type, before, after))
            {
                throw new InvalidOperationException($"Operation repair {current.Id} changed source scope.");
            }
            if (before.NativeLaunchAuthorized && !after.NativeLaunchAuthorized
                || before.NativeCompletionAccepted && !after.NativeCompletionAccepted
                || before.LogRewriteStarted && !after.LogRewriteStarted
                || before.LogPositionsKept && !after.LogPositionsKept)
            {
                throw new InvalidOperationException($"Operation repair {current.Id} cleared a source checkpoint.");
            }
            if (before.ReceiptPath is not null
                && !string.Equals(before.ReceiptPath, after.ReceiptPath, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Operation repair {current.Id} changed a root receipt.");
            }
            if (before.NativeCompletionAccepted
                && !before.CorruptionCandidateIds.SequenceEqual(after.CorruptionCandidateIds, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Operation repair {current.Id} changed accepted corruption candidates.");
            }
            // The log step writes its three counts until it keeps the log positions; a redo after a
            // reset writes them then.
            if (before.NativeCompletionAccepted
                && (!CorruptionCountsEqual(before.CorruptionCounts, after.CorruptionCounts)
                    || before.LogPositionsKept
                        && before.CorruptionCounts is { } keptCounts
                        && after.CorruptionCounts is { } nextCounts
                        && (keptCounts.LogLinesRemoved != nextCounts.LogLinesRemoved
                            || keptCounts.LogEntriesDeleted != nextCounts.LogEntriesDeleted
                            || keptCounts.DownloadsDeleted != nextCounts.DownloadsDeleted)))
            {
                throw new InvalidOperationException(
                    $"Operation repair {current.Id} changed accepted corruption counters.");
            }
        }
    }

    private static bool EvictionScanPointerAllowed(OperationRepair current, OperationRepair replacement)
    {
        if (current.EvictionScanId == replacement.EvictionScanId)
        {
            return true;
        }
        if (!replacement.EvictionScanId.HasValue || replacement.EvictionScanId == Guid.Empty)
        {
            return false;
        }
        if (current.Type == OperationType.EvictionScan)
        {
            return !current.EvictionScanId.HasValue
                && replacement.EvictionScanId == replacement.Id;
        }
        if (current.Type is OperationType.CacheClearing
            or OperationType.GameRemoval
            or OperationType.ServiceRemoval
            or OperationType.CorruptionRemoval
            or OperationType.EvictionRemoval)
        {
            return replacement.EvictionScanId != replacement.Id;
        }

        return false;
    }

    private static bool MetricIdentityEqual(OperationRepair left, OperationRepair right)
    {
        return (left.CacheClearing, right.CacheClearing) switch
            {
                (null, null) => true,
                ({ } first, { } second) =>
                    string.Equals(first.EntityKey, second.EntityKey, StringComparison.Ordinal)
                    && string.Equals(first.DatasourceName, second.DatasourceName, StringComparison.OrdinalIgnoreCase),
                _ => false
            }
            && (left.LogRemoval, right.LogRemoval) switch
            {
                (null, null) => true,
                ({ } first, { } second) =>
                    string.Equals(first.Service, second.Service, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(first.Datasource, second.Datasource, StringComparison.OrdinalIgnoreCase),
                _ => false
            }
            && (left.Removal, right.Removal) switch
            {
                (null, null) => true,
                ({ } first, { } second) =>
                    string.Equals(first.EntityKey, second.EntityKey, StringComparison.Ordinal)
                    && string.Equals(first.EntityName, second.EntityName, StringComparison.Ordinal)
                    && string.Equals(first.EntityKind, second.EntityKind, StringComparison.Ordinal)
                    && string.Equals(first.Service, second.Service, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(first.EpicAppId, second.EpicAppId, StringComparison.Ordinal)
                    && first.DetectionMethod == second.DetectionMethod
                    && first.CorruptionScanId == second.CorruptionScanId,
                _ => false
            }
            && (left.GameDetection, right.GameDetection) switch
            {
                (null, null) => true,
                ({ } first, { } second) =>
                    first.ParentOperationId == second.ParentOperationId
                    && first.ScanType == second.ScanType
                    && first.StartTime == second.StartTime,
                _ => false
            }
            && (left.EvictionRemoval, right.EvictionRemoval) switch
            {
                (null, null) => true,
                ({ } first, { } second) => EvictionSelectionEqual(first.Selection, second.Selection),
                _ => false
            };
    }

    private static bool ConfirmedCountersDecreased(OperationRepair before, OperationRepair after)
    {
        return before.CacheClearing is { } firstClearing && after.CacheClearing is { } nextClearing
                && (nextClearing.DirectoriesProcessed < firstClearing.DirectoriesProcessed
                    || nextClearing.TotalDirectories < firstClearing.TotalDirectories
                    || nextClearing.BytesDeleted < firstClearing.BytesDeleted
                    || nextClearing.FilesDeleted < firstClearing.FilesDeleted
                    || nextClearing.DatasourcesCleared < firstClearing.DatasourcesCleared)
            || before.LogProcessing is { } firstProcessing && after.LogProcessing is { } nextProcessing
                && (nextProcessing.EntriesProcessed < firstProcessing.EntriesProcessed
                    || nextProcessing.LinesProcessed < firstProcessing.LinesProcessed)
            || before.LogRemoval is { } firstLogRemoval && after.LogRemoval is { } nextLogRemoval
                && (nextLogRemoval.FilesProcessed < firstLogRemoval.FilesProcessed
                    || nextLogRemoval.LinesProcessed < firstLogRemoval.LinesProcessed
                    || nextLogRemoval.LinesRemoved < firstLogRemoval.LinesRemoved
                    || nextLogRemoval.DatabaseRecordsDeleted < firstLogRemoval.DatabaseRecordsDeleted)
            || before.Removal is { } firstRemoval && after.Removal is { } nextRemoval
                && (nextRemoval.FilesDeleted < firstRemoval.FilesDeleted
                    || nextRemoval.BytesFreed < firstRemoval.BytesFreed
                    || nextRemoval.FilesProcessed < firstRemoval.FilesProcessed
                    || nextRemoval.TotalFiles < firstRemoval.TotalFiles
                    || nextRemoval.LogEntriesRemoved < firstRemoval.LogEntriesRemoved)
            || before.GameDetection is { } firstDetection && after.GameDetection is { } nextDetection
                && (nextDetection.TotalGamesDetected < firstDetection.TotalGamesDetected
                    || nextDetection.TotalServicesDetected < firstDetection.TotalServicesDetected)
            || before.EvictionScan is { } firstScan && after.EvictionScan is { } nextScan
                && (nextScan.Processed < firstScan.Processed
                    || nextScan.Evicted < firstScan.Evicted
                    || nextScan.UnEvicted < firstScan.UnEvicted)
            || before.EvictionRemoval is { } firstEviction && after.EvictionRemoval is { } nextEviction
                && (nextEviction.DownloadsRemoved < firstEviction.DownloadsRemoved
                    || nextEviction.LogEntriesRemoved < firstEviction.LogEntriesRemoved);
    }

    private static bool SourceScopeEqual(
        OperationType operationType,
        OperationRepairSource left,
        OperationRepairSource right)
    {
        return string.Equals(left.Datasource, right.Datasource, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.LogRoot, right.LogRoot, StringComparison.Ordinal)
            && string.Equals(left.CacheRoot, right.CacheRoot, StringComparison.Ordinal)
            && string.Equals(left.KeyScheme, right.KeyScheme, StringComparison.Ordinal)
            && (left.ResetLogPositions == right.ResetLogPositions
                || right.LogRewriteStarted && !left.LogPositionsKept)
            && (left.RefreshDownloads == right.RefreshDownloads
                || operationType == OperationType.LogProcessing
                    && left.RefreshDownloads
                    && !right.RefreshDownloads
                    && right.NativeCompletionAccepted)
            && left.ReconcileCache == right.ReconcileCache
            && left.RefreshDetection == right.RefreshDetection
            && left.InvalidateCorruption == right.InvalidateCorruption
            && left.ApplyCorruptionCandidates == right.ApplyCorruptionCandidates;
    }

    private static bool TargetEqual(CacheRepairTarget? left, CacheRepairTarget? right)
    {
        return (left, right) switch
        {
            (null, null) => true,
            // The Steam removal stores its safe depot set once, after its native step reports it.
            ({ } first, { } second) => first.SteamAppId == second.SteamAppId
                && (first.SteamDepotIds.Count == 0 || first.SteamDepotIds.SequenceEqual(second.SteamDepotIds))
                && string.Equals(first.GameKey, second.GameKey, StringComparison.Ordinal)
                && string.Equals(first.Service, second.Service, StringComparison.Ordinal),
            _ => false
        };
    }

    private static bool CorruptionEqual(CorruptionRepair? left, CorruptionRepair? right)
    {
        return (left, right) switch
        {
            (null, null) => true,
            ({ } first, { } second) => first.ScanId == second.ScanId
                && first.ContractVersion == second.ContractVersion
                && first.DetectionMethod == second.DetectionMethod
                && string.Equals(first.Service, second.Service, StringComparison.Ordinal),
            _ => false
        };
    }

    private static bool CorruptionCountsEqual(CorruptionRemovalCounts? left, CorruptionRemovalCounts? right)
    {
        return (left, right) switch
        {
            (null, null) => true,
            ({ } first, { } second) => first.UrlsRemoved == second.UrlsRemoved
                && first.FilesDeleted == second.FilesDeleted
                && first.AlreadyMissing == second.AlreadyMissing
                && first.Healed == second.Healed
                && first.BytesFreed == second.BytesFreed,
            _ => false
        };
    }

    private static bool EvictionSelectionEqual(EvictionRemovalMetadata left, EvictionRemovalMetadata right)
    {
        return string.Equals(left.Scope, right.Scope, StringComparison.Ordinal)
            && string.Equals(left.Key, right.Key, StringComparison.Ordinal)
            && string.Equals(left.GameKey, right.GameKey, StringComparison.Ordinal);
    }

    private static bool NoticeEqual(RunNotice? left, RunNotice? right)
    {
        return (left, right) switch
        {
            (null, null) => true,
            ({ } first, { } second) => first.Mode == second.Mode
                && first.Trigger == second.Trigger
                && first.Actor == second.Actor
                && first.RestoredOrigin == second.RestoredOrigin,
            _ => false
        };
    }

    protected virtual DateTime UtcNow => DateTime.UtcNow;

    protected virtual Task WaitUntilAsync(DateTime retryAtUtc, CancellationToken cancellationToken)
    {
        var remaining = retryAtUtc - UtcNow;
        return remaining > TimeSpan.Zero
            ? Task.Delay(remaining, cancellationToken)
            : Task.CompletedTask;
    }

    private async Task WaitForNativeProcessesAsync(OperationRepair repair, CancellationToken cancellationToken)
    {
        if (!repair.Sources.Any(source => source.NativeLaunchAuthorized))
        {
            return;
        }

        // rsync is not this app's binary, and on a pid: host install the name matches host
        // processes, so only a startup repair, which cannot know what its job left, waits for it.
        var processNames = ProcessNames(repair)
            .Where(name => name != "rsync" || _startupRepairs.ContainsKey(repair.Id))
            .ToList();
        // A killed binary stuck in uninterruptible IO must not hold the queue forever.
        using CancellationTokenSource bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bound.CancelAfter(_repairRetryDelay);
        try
        {
            await _processManager.WaitForProcessesExitAsync(processNames, bound.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The key reaches the repair card when the repair fails out; the text stays for the log.
            throw new ServiceUnavailableException(
                $"Native processes {string.Join(", ", processNames)} did not exit for operation repair {repair.Id}.")
            {
                StageKey = "signalr.generic.nativeProcessesStillRunning"
            };
        }
    }

    internal static IReadOnlyCollection<string> ProcessNames(OperationRepair repair)
    {
        return repair.Type switch
        {
            OperationType.CacheClearing => ["cache_clear", "rsync", "cache_eviction_scan"],
            OperationType.EvictionScan => ["cache_game_detect", "cache_eviction_scan"],
            OperationType.EvictionRemoval => ["cache_purge_log_entries", "cache_eviction_scan"],
            OperationType.CorruptionDetection or OperationType.CorruptionRemoval =>
                ["cache_corruption", "cache_eviction_scan"],
            OperationType.GameDetection => ["cache_game_detect"],
            OperationType.LogProcessing => ["log_processor"],
            OperationType.LogRemoval => ["log_service_manager"],
            OperationType.ServiceRemoval =>
                ["cache_service_remove", "cache_purge_log_entries", "cache_eviction_scan"],
            OperationType.GameRemoval => GameRemovalProcessNames(repair),
            _ => []
        };
    }

    // A removal's log step runs cache_purge_log_entries after its cache step.
    private static IReadOnlyCollection<string> GameRemovalProcessNames(OperationRepair repair)
    {
        if (repair.Target?.SteamAppId.HasValue == true)
        {
            return ["cache_steam_remove", "cache_purge_log_entries", "cache_eviction_scan"];
        }
        if (!string.IsNullOrWhiteSpace(repair.Target?.EpicGame))
        {
            return ["cache_epic_remove", "cache_purge_log_entries", "cache_eviction_scan"];
        }
        return repair.Target?.Service?.ToLowerInvariant() switch
        {
            var lower when BannerSource.NormalizeService(lower) == BannerSource.BlizzardService
                => ["cache_blizzard_remove", "cache_purge_log_entries", "cache_eviction_scan"],
            var lower when BannerSource.NormalizeService(lower) == BannerSource.RiotService
                => ["cache_riot_remove", "cache_purge_log_entries", "cache_eviction_scan"],
            "xbox" => ["cache_xbox_remove", "cache_purge_log_entries", "cache_eviction_scan"],
            _ => throw new InvalidDataException(
                $"Game removal repair {repair.Id} has no supported native target.")
        };
    }

    protected virtual Task RestoreOwnerAsync(OperationRepair repair, CancellationToken cancellationToken)
    {
        return DispatchRestoreRepairAsync(repair, cancellationToken);
    }

    protected virtual Task ApplyRepairAsync(OperationRepair repair, CancellationToken cancellationToken)
    {
        return DispatchRepairAsync(repair, cancellationToken);
    }

    private async Task DispatchRestoreRepairAsync(OperationRepair repair, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        switch (repair.Type)
        {
            case OperationType.CacheClearing:
                await services.GetRequiredService<CacheClearingService>()
                    .RestoreRepairAsync(repair, cancellationToken);
                break;
            case OperationType.LogProcessing:
                await services.GetRequiredService<RustLogProcessorService>()
                    .RestoreRepairAsync(repair, cancellationToken);
                break;
            case OperationType.LogRemoval:
                await services.GetRequiredService<RustLogRemovalService>()
                    .RestoreRepairAsync(repair, cancellationToken);
                break;
            case OperationType.GameRemoval:
            case OperationType.ServiceRemoval:
                await services.GetRequiredService<CacheManagementService>()
                    .RestoreRepairAsync(repair, cancellationToken);
                break;
            case OperationType.CorruptionRemoval:
                await services.GetRequiredService<CorruptionDetectionService>()
                    .RestoreRepairAsync(repair, cancellationToken);
                break;
            case OperationType.GameDetection:
                await services.GetRequiredService<GameCacheDetectionService>()
                    .RestoreRepairAsync(repair, cancellationToken);
                break;
            case OperationType.EvictionScan:
            case OperationType.EvictionRemoval:
                await services.GetRequiredService<CacheReconciliationService>()
                    .RestoreRepairAsync(repair, cancellationToken);
                break;
            default:
                throw new InvalidDataException($"Operation type {repair.Type} has no repair owner.");
        }
    }

    private async Task DispatchRepairAsync(OperationRepair repair, CancellationToken cancellationToken)
    {
        // Only this attempt's own steps see the limit; children of other jobs keep running
        // unbounded. It is set inside this async method because the caller ends the repair, and
        // ending it starts waiting jobs on tasks that would copy the value. A job that this
        // attempt's steps let the queue start runs unbounded too: the queue clears the value
        // before it promotes.
        RustProcessHelper.ChildSilenceLimit.Value = _repairSilenceLimit;
        await using var scope = _scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        // Steps act on this copy; it is never saved.
        var applied = CopyRepair(repair);

        // Datasources the repair leaves out, named on the job's card when it ends.
        var removedOrChanged = new List<string>();
        var layoutChanged = new List<string>();
        if (!IsDownloadsRefreshOnly(repair))
        {
            var datasourceService = services.GetRequiredService<DatasourceService>();
            var capabilityService = services.GetRequiredService<DatasourceCapabilityService>();
            var sourcesToVerify = new List<(OperationRepairSource Source, ResolvedDatasource Current)>();
            foreach (OperationRepairSource source in applied.Sources.Where(source => source.NativeLaunchAuthorized).ToList())
            {
                ResolvedDatasource? current = UnchangedDatasource(repair.Id, source, datasourceService);
                if (current is null)
                {
                    applied.Sources.Remove(source);
                    removedOrChanged.Add(source.Datasource);
                }
                else if (source.KeyScheme is not null
                    || (applied.Type == OperationType.CacheClearing && !source.NativeCompletionAccepted))
                {
                    sourcesToVerify.Add((source, current));
                }
            }

            if (sourcesToVerify.Count > 0)
            {
                DatasourceCapabilities[] capabilities = await Task.WhenAll(
                    sourcesToVerify.Select(pair => capabilityService.GetCapabilitiesAsync(pair.Current, cancellationToken)));
                for (int index = 0; index < sourcesToVerify.Count; index++)
                {
                    OperationRepairSource source = sourcesToVerify[index].Source;
                    DatasourceCapabilities currentCapabilities = capabilities[index];
                    if (source.KeyScheme is null)
                    {
                        if (currentCapabilities.CanMapLogicalObjects)
                        {
                            source.KeyScheme = DatasourceCapabilityService.GetSchemeWireValue(currentCapabilities);
                        }
                    }
                    else if (!string.Equals(
                        source.KeyScheme,
                        DatasourceCapabilityService.GetSchemeWireValue(currentCapabilities),
                        StringComparison.Ordinal))
                    {
                        // Its log files no longer prove the key recipe it launched with (mixed or unknown
                        // evidence), so the cache scan leaves it out and the next eviction scan rechecks it. The
                        // log step, the row cleanup and the position reset still run; a corruption removal's log
                        // step reads the stored launch recipe, never this copy.
                        _logger.LogWarning(
                            "Skipped the cache scan of datasource {Datasource} in operation repair {OperationId} because its log layout changed after the repair was prepared",
                            source.Datasource,
                            repair.Id);
                        source.KeyScheme = null;
                        layoutChanged.Add(source.Datasource);
                    }
                }
            }

            if (removedOrChanged.Count > 0)
            {
                _operationTracker.SetWarning(repair.Id, new RunWarning(
                    "common.notifications.warnings.datasourcesNotRepaired",
                    new Dictionary<string, object?> { ["datasources"] = string.Join(", ", removedOrChanged) }));
            }
        }

        var launchedSources = applied.Sources
            .Where(source => source.NativeLaunchAuthorized)
            .ToList();

        await ResetUnfinishedLogStepsAsync(repair, launchedSources, services, cancellationToken);

        // A clean in-session removal changed only what its own steps recorded, so the repair
        // refreshes that and skips the full scan; a startup repair cannot prove what happened and
        // keeps it; a structural corruption removal cannot tell which downloads lost their last
        // file, and a cache clear can tell only when no download touched its datasources while it ran.
        var skipsCacheScan = (applied.Type is OperationType.GameRemoval
                    or OperationType.ServiceRemoval
                    or OperationType.CacheClearing
                || applied.Type == OperationType.CorruptionRemoval
                    && applied.Corruption?.DetectionMethod != CorruptionDetectionMethod.Structural)
            && !_startupRepairs.ContainsKey(applied.Id)
            && applied.Outcome == OperationStatus.Completed
            && launchedSources.All(source => source.NativeCompletionAccepted
                && (!source.ResetLogPositions || source.LogPositionsKept));
        if (skipsCacheScan && applied.Type == OperationType.CacheClearing)
        {
            // A cache clear knows what it deleted only when nothing downloaded into its roots while it ran:
            // a download that ended during the clear may have lost its files after the walk passed, and one
            // that refilled a cleared directory makes older rows cached again. Zero-byte rows never change
            // eviction state, so only byte-backed finished rows count; a running row counts at any size.
            var clearedNames = launchedSources
                .Select(source => source.Datasource.ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var clearSawTraffic = await services.GetRequiredService<AppDbContext>().Downloads
                .AnyAsync(download =>
                    clearedNames.Contains(download.Datasource.ToLower())
                    && (download.IsActive
                        || (download.EndTimeUtc >= applied.StartedAt
                            && (download.CacheHitBytes > 0 || download.CacheMissBytes > 0))),
                    cancellationToken);
            skipsCacheScan = !clearSawTraffic;
        }

        try
        {
            switch (applied.Type)
            {
                case OperationType.CacheClearing:
                    await services.GetRequiredService<CacheClearingService>()
                        .ResumeRepairAsync(applied, cancellationToken);
                    if (repair.Sources.Any(source => source.NativeLaunchAuthorized))
                    {
                        await services.GetRequiredService<CacheReconciliationService>()
                            .EvictClearedSourcesAsync(applied, skipsCacheScan, cancellationToken);
                    }
                    break;
                case OperationType.LogProcessing:
                    await services.GetRequiredService<RustLogProcessorService>()
                        .ResumeRepairAsync(applied, cancellationToken);
                    break;
                case OperationType.LogRemoval:
                    await services.GetRequiredService<RustLogRemovalService>()
                        .ResumeRepairAsync(applied, cancellationToken);
                    break;
                case OperationType.GameRemoval:
                case OperationType.ServiceRemoval:
                    await services.GetRequiredService<CacheManagementService>()
                        .ResumeRepairAsync(applied, cancellationToken);
                    break;
                case OperationType.CorruptionRemoval:
                    await services.GetRequiredService<CorruptionDetectionService>()
                        .ResumeRepairAsync(applied, cancellationToken);
                    break;
                case OperationType.GameDetection:
                    await services.GetRequiredService<GameCacheDetectionService>()
                        .ResumeRepairAsync(applied, cancellationToken);
                    break;
                case OperationType.EvictionScan:
                case OperationType.EvictionRemoval:
                    await services.GetRequiredService<CacheReconciliationService>()
                        .ResumeRepairAsync(applied, cancellationToken);
                    break;
                default:
                    throw new InvalidDataException($"Operation type {applied.Type} has no repair owner.");
            }
        }
        finally
        {
            // Also after a failed attempt: a redo that rewrote one datasource's log before another
            // failed changed the counts the Log Removal panel shows.
            if (launchedSources.Any(source => source.ResetLogPositions || source.LogRewriteStarted))
            {
                // The count program recounts once a log file is newer than its saved counts, so failing
                // to clear them must not replace the repair's own error.
                try
                {
                    await services.GetRequiredService<CacheManagementService>()
                        .InvalidateServiceCountsAsync();
                }
                catch (Exception countsException)
                {
                    _logger.LogError(
                        countsException,
                        "Failed to invalidate the service counts after the repair of operation {OperationId}",
                        repair.Id);
                }
            }
        }

        // Only sources with a key scheme can be scanned (ReconcileRepairAsync drops the rest).
        var scansCache = ScansCacheAtRepair(applied.Type) && !skipsCacheScan;
        var scannedSources = scansCache
            ? launchedSources.Where(source => source.ReconcileCache && source.KeyScheme is not null).ToList()
            : [];
        // A datasource whose log layout changed is left out of a cache scan this repair runs, so the card
        // says its cache was not rechecked; a repair that runs no scan skipped nothing.
        var layoutSkipped = scansCache
            ? launchedSources
                .Where(source => source.ReconcileCache && layoutChanged.Contains(source.Datasource))
                .Select(source => source.Datasource)
                .ToList()
            : [];
        if (layoutSkipped.Count > 0)
        {
            _operationTracker.SetWarning(repair.Id, new RunWarning(
                "common.notifications.warnings.cacheScansSkipped",
                new Dictionary<string, object?> { ["datasources"] = string.Join(", ", layoutSkipped) }));
        }
        if (scannedSources.Count > 0)
        {
            await services.GetRequiredService<CacheReconciliationService>()
                .ReconcileRepairAsync(applied, cancellationToken);
        }
        var unscannedSources = launchedSources.Except(scannedSources).ToList();

        var evictionTailOwned = applied.Type is OperationType.EvictionScan or OperationType.EvictionRemoval;
        var projectionsChanged = false;
        if (!evictionTailOwned && unscannedSources.Any(source => source.InvalidateCorruption))
        {
            await services.GetRequiredService<CorruptionDetectionService>()
                .InvalidateRepairAsync(applied, cancellationToken);
            projectionsChanged = true;
        }

        // Game detection owns only its own summary, which a completed run already refreshed; no
        // detection clears the cache-file scan the Cache Files card shows.
        var refreshDetection = applied.Type == OperationType.GameDetection
            ? applied.DatabaseWriteStarted && applied.Outcome != OperationStatus.Completed
            : unscannedSources.Any(source => source.RefreshDetection);
        if (!evictionTailOwned && refreshDetection)
        {
            await services.GetRequiredService<GameCacheDetectionService>()
                .RefreshDiskSummaryAndInvalidateAsync(cancellationToken);
            if (applied.Type != OperationType.GameDetection)
            {
                await services.GetRequiredService<CacheManagementService>().UpdateCachedScanAfterRepairAsync(applied);
            }
            projectionsChanged = true;
        }

        // The dashboard and download views refetch once after the repair changed what they show. A cache scan
        // moves eviction flags. The rows changed after the run's Complete event, so every range's cached batch
        // expires here, before the repair's end is published.
        if (projectionsChanged || scannedSources.Count > 0 || NeedsDownloadsRefresh(applied))
        {
            await services.GetRequiredService<ISignalRNotificationService>()
                .NotifyAllAsync(SignalREvents.DownloadsRefresh, new SignalRNotifications.HistoryRefresh());
        }
    }

    /// <summary>The source's datasource, or null when it was removed or has other folders than the stored ones.</summary>
    private ResolvedDatasource? UnchangedDatasource(
        Guid operationId,
        OperationRepairSource source,
        DatasourceService datasourceService)
    {
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        ResolvedDatasource? current = datasourceService.GetDatasource(source.Datasource);
        if (current is null
            || (source.LogRoot is not null
                && !string.Equals(source.LogRoot, current.LogPath, pathComparison))
            || (source.CacheRoot is not null
                && !string.Equals(source.CacheRoot, current.CachePath, pathComparison)))
        {
            // Repairing it now would touch another datasource's files or log, so it abstains and
            // nothing else waits for it.
            _logger.LogWarning(
                "Skipped datasource {Datasource} in operation repair {OperationId} because it was removed or changed after the repair was prepared",
                source.Datasource,
                operationId);
            return null;
        }
        return current;
    }

    private async Task ResetUnfinishedLogStepsAsync(
        OperationRepair repair,
        List<OperationRepairSource> launchedSources,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        // A log step that started and did not keep its positions imports from the start again: other
        // removals redo it, and an eviction removal skips the redo once another source kept its
        // positions. Only such a source takes the lock, so a clean repair never pauses the import.
        if (launchedSources.Any(source => source.ResetLogPositions && LogStepUnfinished(source)))
        {
            await using (await LockLogFilesAsync(repair.Id, repair.Type, LogFileLockKind.Rows, cancellationToken))
            {
                // Read again under the lock: an owner marks its source kept before it releases it.
                HashSet<string> appliedNames = launchedSources
                    .Select(source => source.Datasource)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                RustLogProcessorService logProcessor = services.GetRequiredService<RustLogProcessorService>();
                foreach (OperationRepairSource source in GetRequiredRepair(repair.Id).Sources
                    .Where(source => source.ResetLogPositions
                        && LogStepUnfinished(source)
                        && appliedNames.Contains(source.Datasource)))
                {
                    await logProcessor.ResetLogPosition(source.Datasource, cancellationToken);
                    // A cache clear has no log step to redo, so its reset is the whole step and a
                    // retried attempt leaves the positions the import has read since.
                    if (repair.Type == OperationType.CacheClearing)
                    {
                        await MarkLogPositionsKeptAsync(repair.Id, source.Datasource);
                    }
                }
            }
        }
    }

    // A log step that started and did not keep its positions is always finished by the repair.
    internal static bool LogStepUnfinished(OperationRepairSource source) =>
        source.LogRewriteStarted && !source.LogPositionsKept;

    // A crash or failure after a cache step also rolls its log step forward; a cancel leaves the history.
    internal static bool NeedsLogStepRedo(OperationRepair repair, OperationRepairSource source) =>
        LogStepUnfinished(source)
        || source.NativeCompletionAccepted
            && !source.LogRewriteStarted
            && repair.Outcome != OperationStatus.Canceled;

    // 1.10.7 saved an Epic or named game selection by its title alone, which selects no game, so the repair
    // load replaces such a record instead of resuming it.
    internal static bool SavedWithoutGameKey(OperationRepair repair) =>
        repair.Type == OperationType.GameRemoval
            && repair.Target is { SteamAppId: null }
            && string.IsNullOrWhiteSpace(repair.Target.GameKey)
        || repair.Type == OperationType.EvictionRemoval
            && repair.EvictionRemoval?.Selection is { GameKey: null } selection
            && string.Equals(selection.Scope, nameof(EvictionScope.Named), StringComparison.OrdinalIgnoreCase);

    private static bool IsDownloadsRefreshOnly(OperationRepair repair)
    {
        return repair.Type == OperationType.LogProcessing
            && repair.LogProcessing is not null
            && !repair.EvictionScanId.HasValue
            && repair.Sources
                .Where(source => source.NativeLaunchAuthorized)
                .All(source => source.ReceiptPath is null
                    && !source.ResetLogPositions
                    && !source.ReconcileCache
                    && !source.RefreshDetection
                    && !source.InvalidateCorruption
                    && !source.ApplyCorruptionCandidates);
    }

    internal static bool NeedsDownloadsRefresh(OperationRepair repair)
    {
        var refreshRequested = repair.Sources.Any(
                source => source.NativeLaunchAuthorized && source.RefreshDownloads)
            || (repair.Type is OperationType.EvictionRemoval or OperationType.CacheClearing
                && repair.Sources.Any(source => source.RefreshDownloads));
        return refreshRequested
            && repair.Type != OperationType.EvictionScan;
    }

    private void CompleteRunFromRecord(OperationRepair repair)
    {
        if (_operationTracker.GetOperation(repair.Id) is null)
        {
            return;
        }

        // The run ends with the warnings and the ending its record holds, the same ending a restart restores: a run that
        // completed amber stays completed even though the repair keeps a failed outcome.
        if (repair.Warnings is { } warnings)
        {
            foreach (var warning in warnings)
            {
                _operationTracker.SetWarning(repair.Id, warning);
            }
        }

        // A force stop the person asked for stays canceled even when the owner's later save marked the job's
        // own work as done.
        var canceled = repair.Outcome == OperationStatus.Canceled || repair.RunCanceled;
        // A run that went on after its job saved its outcome ends failed when that later work failed, or when a restart
        // stopped it before its last save: the app stopped it, so it is not the saved success.
        var runError = repair.RunContinues ? InterruptedByRestartError : repair.RunError;
        var success = !canceled && runError is null
            && (repair.Outcome == OperationStatus.Completed || repair.RunCompleted);
        string? error = null;
        if (!success)
        {
            // A canceled run keeps the record's own error, as before; only a failed run shows the run's error.
            error = canceled || runError is null ? repair.Error : runError;
        }
        _operationTracker.CompleteOperation(
            repair.Id,
            success,
            error,
            canceled,
            // A log processing run that failed for one datasource keeps the values its error key's text names, and any
            // failure keeps the values its saved key names, so the restored card words it as the live one did.
            onCompleting: operation =>
            {
                operation.FailedDatasource = repair.LogProcessing?.Datasource;
                operation.DatabaseError = repair.LogProcessing?.DatabaseError;
                if (!success && !canceled && repair.FailureReason is { } reason && reason.StageKey == error)
                {
                    operation.FailureReason = reason;
                }
            });
    }
}
