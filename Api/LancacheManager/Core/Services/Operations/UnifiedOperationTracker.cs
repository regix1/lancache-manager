using System.Collections.Concurrent;
using System.Diagnostics;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Infrastructure.Services.Scheduling;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using LancacheManager.Security;

namespace LancacheManager.Core.Services;

/// <summary>
/// Unified operation tracker that manages all long-running operations across the application.
/// Provides cancellation support, progress tracking, and force kill capabilities.
/// </summary>
public class UnifiedOperationTracker : IUnifiedOperationTracker
{
    private readonly ConcurrentDictionary<Guid, OperationInfo> _operations = new();

    /// <summary>
    /// old operation id -> the operation that took over its work (see <see cref="RecordHandoff"/>).
    /// Entries outlive reaped waiting rows until their resolved terminal target is reaped.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, Handoff> _handoffs = new();

    // A link from an id to the operation that took over its work. A cancel follows it unless it is a join:
    // a waiting card that closed into another run's card.
    private readonly record struct Handoff(Guid To, bool CancelFollows);

    /// <summary>
    /// A step of a multi-step run (see <see cref="ExpectNextStep"/>) -> how far the run's next step has come. A cancel
    /// that reaches a step after it ended and before the next step registers has no live operation to stop, so the next
    /// step's registration must find it here. The entry stays until the step's row is reaped or the run has no next step.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, NextStepState> _stepsAwaitingNext = new();

    private enum NextStepState
    {
        // The next step has not registered and no cancel reached this step after it ended.
        Awaiting,
        // A cancel reached this step after it ended and before the next step registered.
        CancelReached,
        // The next step registered and a cancel aimed at this step follows the link to it.
        HandedOff
    }

    /// <summary>
    /// How a dropped run ended, for a browser that missed its ending event and asks after the drop. The setup wizard's
    /// watchdog reads a run up to 35 s after it ended (30 s with no event, then its next 5 s tick); each entry stays at
    /// 5 minutes, which also covers that read failing while the network is out. An older entry is no longer answered and is
    /// pruned at a later drop.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, (OperationStatus Status, SessionAudience? Audience, DateTime ReapedAtUtc)> _reapedStatuses = new();

    private static readonly TimeSpan _reapedStatusRetention = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Bound on how far <see cref="ResolveHandoff"/> will follow a chain. A handoff always points at
    /// a freshly-registered id so a cycle cannot form, but a bounded walk means a bug upstream
    /// degrades to "cancel did nothing" instead of hanging the request thread.
    /// </summary>
    private const int MaxHandoffDepth = 8;

    /// <summary>
    /// True for a run whose card is drawn from its row alone, with no progress event beside it. Its
    /// row message is its stage key at every step, each progress update sends the row, and a
    /// success keeps the last stage key instead of the generic completion text.
    /// </summary>
    private static bool DrawsCardFromRow(OperationType type) =>
        type is OperationType.UnmappedFileRemoval or OperationType.CacheFileCount;

    private readonly ProcessManager _processManager;
    private readonly ILogger<UnifiedOperationTracker> _logger;
    private readonly ISignalRNotificationService? _notifications;

    // Revision of the last row stamped. Written only under _pendingRunsLock; GetRuns reads it
    // before listing so the browser can tell a run that ended from one it has not heard of yet.
    private long _revision;
    // Rows waiting to be sent, in revision order. Lock order on every path: the schedule
    // registry's kept-endings lock -> an operation lock -> _pendingRunsLock, and an operation
    // lock -> a notice lock (through token callbacks). Nothing takes an operation lock while
    // holding _pendingRunsLock or a notice lock, and no new path holds two operation locks.
    private readonly Queue<(OperationRun Run, SessionAudience? Audience)> _pendingRuns = new();
    private readonly object _pendingRunsLock = new();
    // Serializes the async sends so rows leave in the order their revisions were stamped.
    private readonly SemaphoreSlim _publishGate = new(1, 1);

    // The waiting operation whose start delegate is running in this async flow, so the run it
    // registers names it as its predecessor.
    private readonly AsyncLocal<(Guid WaitingId, OperationType Type)?> _promotion = new();

    internal Action? CancelMarked { get; set; }

    // Notifications are optional so the unit tests that construct the tracker directly keep
    // compiling; at runtime the DI container always supplies the registered singleton.
    public UnifiedOperationTracker(ProcessManager processManager, ILogger<UnifiedOperationTracker> logger, ISignalRNotificationService? notifications = null)
    {
        _processManager = processManager;
        _logger = logger;
        _notifications = notifications;
    }

    /// <inheritdoc />
    public event Action<OperationInfo>? OperationCompleting;

    /// <inheritdoc />
    public event Action<OperationInfo>? OperationTerminal;

    /// <inheritdoc />
    public event Action? BlockerCleared;

    /// <inheritdoc />
    public event Action<OperationInfo>? EndingKept;

    public Guid RegisterOperation(OperationType type, string name, CancellationTokenSource cts,
                                  object? metadata = null, Action? onTerminalCleanup = null,
                                  Func<OperationTerminalInfo, Task>? onTerminalEmit = null,
                                  OperationStatus initialStatus = OperationStatus.Running,
                                  Guid? parentOperationId = null, DateTime? startedAt = null,
                                  OperationInfo? blockedBy = null, RunNotice? notice = null,
                                  bool liveIngest = false, Guid? ownerSessionId = null,
                                  bool ownerCompletes = false, string? target = null,
                                  StructuralScanMode? scanMode = null, int? scanThreshold = null,
                                  int? scanLookbackDays = null, bool blockedByFullRepair = false,
                                  DetectionScanType? detectionScanType = null, bool waitingForDownload = false,
                                  string? datasource = null, ConflictScope? requestedScope = null)
    {
        var operationId = Guid.NewGuid();
        var operation = new OperationInfo
        {
            Id = operationId,
            ParentOperationId = parentOperationId,
            Type = type,
            Name = name,
            Target = target,
            Datasource = datasource,
            RequestedScope = requestedScope,
            ScanMode = scanMode,
            DetectionScanType = detectionScanType,
            ScanThreshold = scanThreshold,
            ScanLookbackDays = scanLookbackDays,
            Status = initialStatus,
            Message = type switch
            {
                OperationType.UnmappedFileRemoval => "signalr.unmappedRemove.running",
                OperationType.CacheFileCount => "signalr.cacheFileCount.running",
                _ => "signalr.generic.starting"
            },
            StartedAt = startedAt ?? DateTime.UtcNow,
            CancellationTokenSource = cts,
            Metadata = metadata,
            OnTerminalCleanup = onTerminalCleanup,
            OnTerminalEmit = onTerminalEmit,
            BlockedByName = blockedBy?.Name,
            BlockedByType = blockedBy?.Type,
            BlockedByTarget = blockedBy?.Target,
            BlockedByTargetKind = TargetKindOf(blockedBy),
            BlockedByDatasource = blockedBy?.Datasource,
            BlockedByFullRepair = blockedByFullRepair,
            WaitingForDownload = waitingForDownload,
            Notice = notice,
            LiveIngest = liveIngest,
            OwnerSessionId = ownerSessionId,
            Audience = notice?.Audience,
            OwnerCompletes = ownerCompletes,
            WorkerStarted = initialStatus != OperationStatus.Queued
        };

        // Held from before the insert until the first row is stamped, so a snapshot taken
        // meanwhile waits for it and never lists a run without a revision.
        lock (operation)
        {
            operation.PreviousOperationId = FindPreviousOperationId(type, notice);
            if (!_operations.TryAdd(operationId, operation))
            {
                _logger.LogError("Failed to register operation: {Name} (ID: {Id})", name, operationId);
                throw new InvalidOperationException($"Failed to register operation {operationId}");
            }

            Publish(operation);
        }

        _ = DrainRunsAsync();
        _logger.LogInformation("Registered {Type} operation: {Name} (ID: {Id})", type, name, operationId);
        return operationId;
    }

    public bool TryRestoreOperation(Guid operationId, OperationType type, string name, CancellationTokenSource cts,
                                    object? metadata = null, Action? onTerminalCleanup = null,
                                    Func<OperationTerminalInfo, Task>? onTerminalEmit = null,
                                    Guid? parentOperationId = null, DateTime? startedAt = null,
                                    RunNotice? notice = null, bool ownerCompletes = false,
                                    bool liveIngest = false, DetectionScanType? detectionScanType = null,
                                    string? target = null, string? datasource = null)
    {
        var operation = new OperationInfo
        {
            Id = operationId,
            ParentOperationId = parentOperationId,
            Type = type,
            Name = name,
            Target = target,
            Datasource = datasource,
            DetectionScanType = detectionScanType,
            Status = OperationStatus.Running,
            Message = "signalr.generic.starting",
            StartedAt = startedAt ?? DateTime.UtcNow,
            CancellationTokenSource = cts,
            Metadata = metadata,
            OnTerminalCleanup = onTerminalCleanup,
            OnTerminalEmit = onTerminalEmit,
            Notice = notice,
            LiveIngest = liveIngest,
            OwnerCompletes = ownerCompletes,
            WorkerStarted = true
        };

        var restored = false;
        // Same reason as RegisterOperation: no snapshot may list the run before its first row.
        lock (operation)
        {
            operation.PreviousOperationId = FindPreviousOperationId(type, notice);
            if (_operations.TryAdd(operationId, operation))
            {
                Publish(operation);
                restored = true;
            }
        }

        if (restored)
        {
            _ = DrainRunsAsync();
            _logger.LogInformation("Restored {Type} operation: {Name} (ID: {Id})", type, name, operationId);
            return true;
        }

        // The tracker did NOT adopt this CTS (the ID was already in use). The tracker is the
        // single disposer ONLY for CTSs it adopts; an un-adopted CTS stays owned by the caller, which
        // disposes it in its repair restore's false-branch (see IUnifiedOperationTracker docs).
        _logger.LogWarning("Failed to restore operation: {Name} (ID: {Id}) - ID already registered", name, operationId);
        return false;
    }

    public void RecordHandoff(Guid fromOperationId, Guid toOperationId)
    {
        if (fromOperationId == toOperationId || toOperationId == Guid.Empty)
        {
            return;
        }

        _handoffs.TryAdd(fromOperationId, new Handoff(toOperationId, CancelFollows: true));
        _logger.LogDebug(
            "Operation {FromId} handed its work to {ToId}; cancels aimed at the old id now follow it",
            fromOperationId, toOperationId);
    }

    public void ExpectNextStep(Guid operationId) => _stepsAwaitingNext.TryAdd(operationId, NextStepState.Awaiting);

    public bool HandOffStep(Guid fromOperationId, Guid? toOperationId)
    {
        bool cancelReached;
        // Read and moved under the step's lock, the lock a cancel reads the entry under, so a cancel lands either
        // before this call (and is answered here) or after it (and follows the link). The row is present: an entry
        // that reads Awaiting or CancelReached holds its reap, and only this call moves it off those values.
        lock (_operations[fromOperationId])
        {
            cancelReached = _stepsAwaitingNext.TryGetValue(fromOperationId, out var state)
                && state == NextStepState.CancelReached;
            if (toOperationId is { } nextStepId)
            {
                RecordHandoff(fromOperationId, nextStepId);
                _stepsAwaitingNext[fromOperationId] = NextStepState.HandedOff;
            }
            else
            {
                _stepsAwaitingNext.TryRemove(fromOperationId, out _);
            }
        }

        // The reap scheduled at the step's completion may already have run and found the row held.
        ScheduleReaper(fromOperationId);
        return cancelReached;
    }

    public bool TryCloseInto(Guid waitingId, Guid runId)
    {
        if (waitingId == runId
            || !_operations.TryGetValue(runId, out var run)
            || !_operations.TryGetValue(waitingId, out var waiting)) return false;

        // Read under the run's lock, the lock a cancel marks it Canceling under, and released before the
        // card's lock is taken: no path holds two operation locks. A cancel of the run that lands after this
        // read ends both, the same as one that lands after the join.
        lock (run)
        {
            if (run.CompletedFlag != 0 || run.Status.IsTerminal() || run.Status == OperationStatus.Canceling)
                return false;
        }

        // The card's check and its link are one step under the card's lock. A cancel that lands first leaves
        // the card Canceling and the join refused; one that lands after finds the link (IsJoined) and
        // answers that the card already finished, so it never reaches the run.
        lock (waiting)
        {
            if (waiting.CompletedFlag != 0 || waiting.Status != OperationStatus.Queued || waiting.Canceled
                || !_handoffs.TryAdd(waitingId, new Handoff(runId, CancelFollows: false)))
                return false;
        }

        _logger.LogDebug(
            "Waiting operation {WaitingId} joined {RunId}; cancels aimed at it stop at its own card",
            waitingId, runId);
        CompleteOperation(waitingId, success: true);
        return true;
    }

    // A waiting card that closed into another run: it has finished, whatever its status reads until its
    // completion lands a moment later.
    private bool IsJoined(Guid operationId) => _handoffs.TryGetValue(operationId, out var link) && !link.CancelFollows;

    public bool BeginWaitingOperation(
        Guid operationId,
        object? state,
        Action? onTerminalCleanup,
        Func<OperationTerminalInfo, Task>? onTerminalEmit,
        bool ownerCompletes = false)
    {
        if (!_operations.TryGetValue(operationId, out var operation))
        {
            return false;
        }

        lock (operation)
        {
            // A cancel already claimed this operation, so refusing here leaves the queue's
            // parked-cancel path to finish it rather than starting work that must stop at once.
            if (operation.CompletedFlag != 0 || operation.Status != OperationStatus.Queued || operation.Canceled)
            {
                return false;
            }

            operation.Status = OperationStatus.Running;
            // A run that left the queue waits for nothing, so its card stops naming the job it waited for.
            operation.BlockedByName = null;
            operation.BlockedByType = null;
            operation.BlockedByTarget = null;
            operation.BlockedByTargetKind = null;
            operation.BlockedByDatasource = null;
            operation.BlockedByFullRepair = false;
            operation.WaitingForDownload = false;
            operation.Message = "signalr.generic.starting";
            operation.Metadata = state;
            // The running state names its own scope from here on.
            operation.RequestedScope = null;
            operation.OnTerminalCleanup = onTerminalCleanup;
            operation.OnTerminalEmit = onTerminalEmit;
            operation.OwnerCompletes = ownerCompletes;
            operation.WorkerStarted = true;
            Publish(operation);
        }

        _ = DrainRunsAsync();
        _logger.LogInformation(
            "Operation {Id} ({Type}: {Name}) left the queue and is running",
            operationId, operation.Type, operation.Name);
        return true;
    }

    public bool CancelParkedOperation(Guid operationId)
    {
        if (!_operations.TryGetValue(operationId, out var operation))
        {
            return false;
        }

        lock (operation)
        {
            // Once an operation runs under its own id, its worker reports the terminal after
            // releasing whatever gate it holds. Ending it here would close the card while the
            // work is still unwinding and free the queue to promote into a held gate.
            if (operation.CompletedFlag != 0 || !IsParked(operation))
            {
                return false;
            }
        }

        CompleteOperation(operationId, success: false, canceled: true);
        return true;
    }

    /// <summary>
    /// True while an operation is its parker's to finish: registered as waiting and never begun by a
    /// worker. A cancel moves it to <see cref="OperationStatus.Canceling"/> without giving it one,
    /// so that state still counts as parked; once <see cref="BeginWaitingOperation"/> runs it, its
    /// worker reports the terminal.
    /// </summary>
    private static bool IsParked(OperationInfo operation) =>
        !operation.WorkerStarted &&
        (operation.Status == OperationStatus.Queued || operation.Status == OperationStatus.Canceling);

    /// <summary>
    /// Follow any recorded handoff to the operation actually doing the work. Returns the id
    /// unchanged when nothing has taken over. With <paramref name="throughJoins"/> false the walk stops
    /// at a join, the link a cancel does not follow.
    /// </summary>
    private Guid ResolveHandoff(Guid operationId, bool throughJoins)
    {
        var resolved = operationId;
        for (var hop = 0; hop < MaxHandoffDepth; hop++)
        {
            if (!_handoffs.TryGetValue(resolved, out var next) || next.To == resolved
                || (!throughJoins && !next.CancelFollows))
            {
                return resolved;
            }
            resolved = next.To;
        }

        _logger.LogWarning(
            "Handoff chain from operation {Id} exceeded {MaxDepth} hops — canceling the last one reached",
            operationId, MaxHandoffDepth);
        return resolved;
    }

    public OperationCancelResult CancelOperation(Guid requestedOperationId, bool followHandoff = true)
    {
        // The caller's card may still carry the id of an operation that has already handed its work
        // to another one (the wait-queue promoting a parked operation is the case that matters).
        // Canceling the id as given would stop nothing while reporting success.
        var operationId = followHandoff ? ResolveHandoff(requestedOperationId, throughJoins: false) : requestedOperationId;
        if (operationId != requestedOperationId)
        {
            _logger.LogInformation(
                "Cancel for operation {RequestedId} follows its handoff to {ActualId}",
                requestedOperationId, operationId);
        }

        if (!_operations.TryGetValue(operationId, out var operation))
        {
            _logger.LogWarning("Operation {Id} not found for cancellation", operationId);
            return OperationCancelResult.NotFound;
        }

        CancellationTokenSource? cts = null;
        Process? process = null;
        Guid? nextStepId = null;
        var keptForNextStep = false;
        lock (operation)
        {
            if (operation.CompletedFlag != 0 || operation.Status.IsTerminal() || IsJoined(operationId))
            {
                // An operation that is no step of a multi-step run has nothing after it to stop,
                // unless a handoff landed after ResolveHandoff ran and before this lock was acquired.
                if (!_stepsAwaitingNext.TryGetValue(operationId, out var nextStep))
                {
                    if (followHandoff
                        && _handoffs.TryGetValue(operationId, out var handoff)
                        && handoff.CancelFollows
                        && handoff.To != operationId)
                    {
                        nextStepId = handoff.To;
                    }
                    else
                    {
                        return OperationCancelResult.AlreadyFinished;
                    }
                }
                else
                {
                    // The next step has not registered: its HandOffStep reads this and cancels it. A second X before
                    // the next step registers finds the first one's cancel still kept for it.
                    if (KeepCancelForNextStep(operationId))
                    {
                        return OperationCancelResult.KeptForNextStep;
                    }

                    if (nextStep == NextStepState.HandedOff && followHandoff
                        && _handoffs.TryGetValue(operationId, out var link) && link.CancelFollows
                        && link.To != operationId)
                    {
                        // The next step's link landed after this call resolved the id and before it took the lock.
                        nextStepId = link.To;
                    }

                    // A link the caller does not follow (its own retry follows it), or one already removed because the
                    // run's later step was reaped: the run is over.
                    if (nextStepId is null)
                    {
                        return OperationCancelResult.AlreadyFinished;
                    }
                }
            }
            else
            {
                cts = operation.CancellationTokenSource;
                // A committed run's child is stopped through its own token, which lets a log child that has
                // published its rewrite finish; killing it here would end that work as canceled.
                process = operation.WorkCommitted ? null : operation.AssociatedProcess;
                operation.Status = OperationStatus.Canceling;
                operation.Canceled = true;
                operation.Message = "signalr.generic.canceling";
                // The step can still end without canceled, green when its work was already done; its next step
                // reads this when it registers and starts canceled.
                keptForNextStep = KeepCancelForNextStep(operationId);
                Publish(operation);
            }
        }

        // Taken after this step's lock is released: no path holds two operation locks.
        if (nextStepId is { } next)
        {
            return CancelOperation(next);
        }

        _ = DrainRunsAsync();
        CancelMarked?.Invoke();
        try
        {
            _logger.LogInformation(
                "Requesting aggressive cancellation for operation {Id} ({Type}: {Name})",
                operationId, operation.Type, operation.Name);

            // Cancel before killing so the token is already signaled by the time the child dies.
            // Killing first leaves a window where the run sees a non-zero exit with a live token and
            // reports a process failure. Cancel() itself kills through the token-cancel registration
            // every tracked run installs, and the explicit kill below covers a run without one.
            cts?.Cancel();
            TryKillAssociatedProcess(operation, operationId, process);
        }
        catch (ObjectDisposedException)
        {
            // The operation completed concurrently and CompleteOperation disposed the CTS. A step whose next step
            // had not registered keeps this cancel for it (recorded above), so the run still stops, also when its
            // HandOffStep has since read the cancel and moved the entry on; any other operation reached its end
            // while we were canceling, and the request stopped nothing.
            _logger.LogDebug("Operation {Id} completed concurrently during cancel — CTS already disposed", operationId);
            return keptForNextStep
                ? OperationCancelResult.KeptForNextStep
                : OperationCancelResult.AlreadyFinished;
        }

        // The token callback can complete the operation before Cancel returns. That completion
        // does not undo the cancellation accepted by this call.
        return OperationCancelResult.Requested;
    }

    public void AssociateProcess(Guid operationId, Process process)
    {
        if (_operations.TryGetValue(operationId, out var operation))
        {
            lock (operation)
            {
                if (operation.CompletedFlag != 0 || operation.Status.IsTerminal()) return;
                operation.AssociatedProcess = process;
            }
            // A small pass can finish before its child is linked here, and ProcessName throws
            // once the child has exited; Id stays readable until the Process is disposed.
            _logger.LogDebug(
                "Associated process (PID: {Pid}) with operation {Id}",
                process.Id, operationId);
        }
    }

    public void DisassociateProcess(Guid operationId, Process process)
    {
        if (_operations.TryGetValue(operationId, out var operation))
        {
            lock (operation)
            {
                if (operation.CompletedFlag == 0 && !operation.Status.IsTerminal()
                    && ReferenceEquals(operation.AssociatedProcess, process))
                {
                    operation.AssociatedProcess = null;
                }
            }
        }
    }

    public bool ForceKillOperation(Guid requestedOperationId, bool followHandoff = true)
    {
        // Same reasoning as CancelOperation: follow the work, not the id the caller happens to hold.
        var operationId = followHandoff ? ResolveHandoff(requestedOperationId, throughJoins: false) : requestedOperationId;
        if (!_operations.TryGetValue(operationId, out var operation))
        {
            _logger.LogWarning("Operation {Id} not found for force kill", operationId);
            return false;
        }

        CancellationTokenSource? cts = null;
        Process? process = null;
        Guid? nextStepId = null;
        lock (operation)
        {
            if (operation.CompletedFlag != 0 || operation.Status.IsTerminal() || IsJoined(operationId))
            {
                if (followHandoff
                    && _handoffs.TryGetValue(operationId, out var handoff)
                    && handoff.CancelFollows
                    && handoff.To != operationId)
                {
                    nextStepId = handoff.To;
                }
                else
                {
                    return true;
                }
            }
            else
            {
                cts = operation.CancellationTokenSource;
                process = operation.AssociatedProcess;
                operation.Status = OperationStatus.Canceling;
                operation.Canceled = true;
                operation.Message = "signalr.generic.canceling";
                // The step's work can still end green; its next step reads this when it registers and starts canceled.
                KeepCancelForNextStep(operationId);
                Publish(operation);
            }
        }

        if (nextStepId is { } next)
        {
            return ForceKillOperation(next);
        }

        _ = DrainRunsAsync();
        _logger.LogWarning(
            "Force killing operation {Id} ({Type}: {Name})",
            operationId, operation.Type, operation.Name);

        try
        {
            cts?.Cancel();
            TryKillAssociatedProcess(operation, operationId, process);
        }
        catch (ObjectDisposedException)
        {
            _logger.LogDebug("Operation {Id} completed concurrently during force kill — CTS already disposed", operationId);
        }

        return true;
    }

    /// <summary>
    /// Keeps a stop that reached a step of a multi-step run for the run's next step, when that step has not registered:
    /// its <see cref="HandOffStep"/> reads the mark and starts it canceled. True when the stop was kept. Called under the
    /// step's lock, the lock HandOffStep reads the entry under.
    /// </summary>
    private bool KeepCancelForNextStep(Guid operationId)
    {
        if (!_stepsAwaitingNext.TryGetValue(operationId, out var nextStep)
            || nextStep is not (NextStepState.Awaiting or NextStepState.CancelReached))
        {
            return false;
        }

        _stepsAwaitingNext[operationId] = NextStepState.CancelReached;
        return true;
    }

    private bool TryKillAssociatedProcess(OperationInfo operation, Guid operationId, Process? process)
    {
        if (process == null)
        {
            return false;
        }

        // No HasExited pre-check here: the run's own thread disposes the process the moment its work
        // ends, and HasExited throws on a disposed process, so the guard threw out of a method whose
        // name promises it cannot. KillProcessTree makes the same check safely and returns false for
        // an exited or disposed process, which drops through to the same cleanup below.
        var killed = _processManager.KillProcessTree(
            process,
            $"operation {operationId} ({operation.Type}: {operation.Name})");
        if (!killed)
        {
            DisassociateProcess(operationId, process);
        }

        return killed;
    }

    public OperationInfo? GetOperation(Guid operationId, bool followHandoff = false)
    {
        if (followHandoff) operationId = ResolveHandoff(operationId, throughJoins: false);
        return _operations.TryGetValue(operationId, out var operation) ? operation : null;
    }

    public OperationStatus? GetReapedStatus(Guid operationId)
        => _reapedStatuses.TryGetValue(operationId, out (OperationStatus Status, SessionAudience? Audience, DateTime ReapedAtUtc) reaped) && DateTime.UtcNow - reaped.ReapedAtUtc <= _reapedStatusRetention
            ? reaped.Status
            : null;

    public SessionAudience? GetReapedAudience(Guid operationId)
        => _reapedStatuses.TryGetValue(operationId, out (OperationStatus Status, SessionAudience? Audience, DateTime ReapedAtUtc) reaped) && DateTime.UtcNow - reaped.ReapedAtUtc <= _reapedStatusRetention
            ? reaped.Audience
            : null;

    public IEnumerable<OperationInfo> GetActiveOperations(OperationType? filterType = null)
    {
        // Waiting ops have not started: they must not block conflict checks and must
        // stay invisible to the per-type status/recovery endpoints (see IUnifiedOperationTracker).
        var operations = _operations.Values.Where(op => !op.Status.IsTerminal() && !IsParked(op));

        if (filterType.HasValue)
        {
            operations = operations.Where(op => op.Type == filterType.Value);
        }

        return operations.ToList();
    }

    public IEnumerable<OperationInfo> GetWaitingOperations()
    {
        return _operations.Values.Where(IsParked).ToList();
    }

    public OperationRunsSnapshot GetRuns(VisibleAccounts visible = default)
    {
        // Read before listing: a run that is missing from the list is dropped by the browser only
        // when its own last revision is not newer than this one.
        long revision = Volatile.Read(ref _revision);
        var runs = new List<OperationRun>();
        foreach (OperationInfo operation in _operations.Values)
        {
            if (operation.Audience is { } audience && !visible.Includes(audience)) continue;
            lock (operation)
            {
                if (ToRun(operation) is { } run) runs.Add(run);
            }
        }

        return new OperationRunsSnapshot(runs, revision);
    }

    public void SetBlockedByName(Guid operationId, OperationInfo? blocker, bool fullRepair = false,
        bool waitingForLogLock = false)
    {
        if (!_operations.TryGetValue(operationId, out var operation)) return;
        string? name = blocker?.Name;
        OperationType? type = blocker?.Type;
        string? target = blocker?.Target;
        string? targetKind = TargetKindOf(blocker);
        string? datasource = blocker?.Datasource;
        lock (operation)
        {
            if (operation.Status.IsTerminal()
                || (operation.BlockedByName == name && operation.BlockedByType == type && operation.BlockedByTarget == target
                    && operation.BlockedByTargetKind == targetKind
                    && operation.BlockedByDatasource == datasource
                    && operation.BlockedByFullRepair == fullRepair && operation.WaitingForLogLock == waitingForLogLock
                    && !operation.WaitingForDownload))
                return;
            // A new or cleared blocker means the download no longer holds this run back.
            operation.WaitingForDownload = false;
            operation.BlockedByName = name;
            operation.BlockedByType = type;
            operation.BlockedByTarget = target;
            operation.BlockedByTargetKind = targetKind;
            operation.BlockedByDatasource = datasource;
            operation.BlockedByFullRepair = fullRepair;
            operation.WaitingForLogLock = waitingForLogLock;
            Publish(operation);
        }

        _ = DrainRunsAsync();
    }

    public void RefreshRun(Guid operationId)
    {
        if (!_operations.TryGetValue(operationId, out var operation)) return;
        lock (operation)
        {
            if (operation.Status.IsTerminal()) return;
            Publish(operation);
        }

        _ = DrainRunsAsync();
    }

    public void UpdateKeptEnding(Guid operationId, int consecutiveFailures, bool latestRunSucceeded)
    {
        if (!_operations.TryGetValue(operationId, out var operation)) return;
        lock (operation)
        {
            if (!KeepsUntilClosed(operation) || operation.Closed
                || (operation.ConsecutiveFailures == consecutiveFailures && operation.LatestRunSucceeded == latestRunSucceeded))
            {
                return;
            }

            operation.ConsecutiveFailures = consecutiveFailures;
            operation.LatestRunSucceeded = latestRunSucceeded;
            Publish(operation);
        }

        _ = DrainRunsAsync();
    }

    public bool CloseRun(Guid operationId)
    {
        if (!_operations.TryGetValue(operationId, out var operation)) return false;
        lock (operation)
        {
            if (!KeepsUntilClosed(operation) || operation.Closed) return false;
            operation.Closed = true;
            Publish(operation);
        }

        _ = DrainRunsAsync();
        ReapOperation(operationId);
        return true;
    }

    public bool ShowCard(Guid operationId)
    {
        if (!_operations.TryGetValue(operationId, out var operation)) return false;
        var published = false;
        lock (operation)
        {
            if (operation.CompletedFlag != 0
                || operation.Status.IsTerminal()
                || operation.Canceled
                || operation.Status == OperationStatus.Canceling)
            {
                return false;
            }

            var before = ReadVisibility(operation);
            if (RunVisibility.Card < before)
            {
                operation.VisibilityFloor = RunVisibility.Card;
                if (ReadVisibility(operation) != before)
                {
                    Publish(operation);
                    published = true;
                }
            }
        }

        if (published) _ = DrainRunsAsync();
        return true;
    }

    private void RaiseVisibilityFloor(OperationInfo operation, RunVisibility floor)
    {
        lock (operation)
        {
            if (operation.CompletedFlag != 0 || operation.Status.IsTerminal()) return;
            var before = ReadVisibility(operation);
            if (floor >= before) return;
            operation.VisibilityFloor = floor;
            if (ReadVisibility(operation) == before) return;
            Publish(operation);
        }

        _ = DrainRunsAsync();
    }

    public void BeginRepair(Guid operationId)
    {
        if (!_operations.TryGetValue(operationId, out var operation)) return;
        lock (operation)
        {
            operation.Repairing = true;
            operation.RepairError = null;
            operation.RepairFailureReason = null;
            Publish(operation);
        }

        _ = DrainRunsAsync();
    }

    public void MarkWorkCommitted(Guid operationId)
    {
        if (!_operations.TryGetValue(operationId, out var operation)) return;
        lock (operation)
        {
            operation.WorkCommitted = true;
        }
    }

    public void EndRepair(Guid operationId, string? error, RunWarning? reason = null)
    {
        if (_operations.TryGetValue(operationId, out var operation))
        {
            var reap = false;
            lock (operation)
            {
                if (operation.Repairing)
                {
                    operation.Repairing = false;
                    operation.RepairError = error;
                    operation.RepairFailureReason = reason;
                    Publish(operation);
                    // The reaper scheduled at completion, and the reap CloseRun runs, both leave a
                    // repairing row in place, so the row is reaped from here instead.
                    reap = error is null && operation.Status.IsTerminal()
                        && (!KeepsUntilClosed(operation) || operation.Closed);
                }
            }

            _ = DrainRunsAsync();
            if (reap) ScheduleReaper(operationId);
        }

        // The queue can be parked on a repair whose operation the tracker no longer holds (reaped,
        // or a repair restored after a restart).
        NotifyBlockerCleared();
    }

    public void SetWarning(Guid operationId, RunWarning warning)
    {
        if (!_operations.TryGetValue(operationId, out var operation)) return;
        bool endingKept;
        lock (operation)
        {
            var keptBefore = KeepsUntilClosed(operation);
            operation.Warnings.RemoveAll(existing => existing.StageKey == warning.StageKey);
            operation.Warnings.Add(warning);
            // A repair's warning can arrive after the run ended and its terminal handlers read it as not kept.
            endingKept = operation.CompletedFlag != 0 && !operation.Closed && !keptBefore && KeepsUntilClosed(operation);
            Publish(operation);
        }

        _ = DrainRunsAsync();
        if (endingKept && EndingKept is { } subscribers)
        {
            // Fire-and-forget off the caller's stack, like OperationTerminal; handler faults are contained.
            _ = Task.Run(() =>
            {
                try { subscribers(operation); }
                catch (Exception ex) { _logger.LogWarning(ex, "EndingKept handler threw for operation {Id}", operationId); }
            });
        }
    }

    public void SetResultExpiry(Guid operationId, DateTime expiresAt)
    {
        if (!_operations.TryGetValue(operationId, out var operation)) return;
        lock (operation)
        {
            operation.ResultExpiresAt = expiresAt;
            Publish(operation);
        }

        _ = DrainRunsAsync();
    }

    public void NotifyBlockerCleared()
    {
        // Fire-and-forget off the caller's stack, like OperationTerminal; handler faults are contained.
        if (BlockerCleared is { } subscribers)
        {
            _ = Task.Run(() =>
            {
                try { subscribers(); }
                catch (Exception ex) { _logger.LogWarning(ex, "BlockerCleared handler threw"); }
            });
        }
    }

    public IDisposable BeginPromotion(Guid waitingOperationId, OperationType type)
    {
        // Set here, in a synchronous call, so the value flows into the start delegate the caller
        // awaits next and is restored when the scope is disposed.
        var scope = new PromotionScope(_promotion, _promotion.Value);
        _promotion.Value = (waitingOperationId, type);
        return scope;
    }

    private sealed class PromotionScope(
        AsyncLocal<(Guid WaitingId, OperationType Type)?> promotion,
        (Guid WaitingId, OperationType Type)? previous) : IDisposable
    {
        public void Dispose() => promotion.Value = previous;
    }

    /// <summary>
    /// The waiting operation a new registration takes over from: the promotion running in this
    /// async flow for the same type, otherwise the still-waiting operation its run notice was
    /// attached to (a held or acknowledged schedule run).
    /// </summary>
    private Guid? FindPreviousOperationId(OperationType type, RunNotice? notice)
    {
        if (_promotion.Value is { } promotion && promotion.Type == type) return promotion.WaitingId;
        return notice?.OperationId is { } noticeId
            && _operations.TryGetValue(noticeId, out var previous)
            && previous.Status == OperationStatus.Queued
                ? noticeId
                : null;
    }

    public void CompleteOperation(
        Guid operationId,
        bool success,
        string? error = null,
        bool canceled = false,
        bool skipped = false,
        Action<OperationInfo>? onCompleting = null,
        Action? commit = null)
    {
        if (!_operations.TryGetValue(operationId, out var operation))
        {
            _logger.LogWarning("Attempted to complete non-existent operation {Id}", operationId);
            return;
        }

        // Claim the single completion slot under lock (operation) while leaving Status non-terminal,
        // so duplicate CompleteOperation calls return without re-firing OperationCompleting while
        // the single OperationCompleting invocation still runs synchronously and lock-free while
        // GetActiveOperations() sees the operation as active.
        RunVisibility handedOn;
        lock (operation)
        {
            if (commit != null)
            {
                if (operation.CompletedFlag != 0 || operation.Status.IsTerminal()) return;
                if (!success || canceled || skipped)
                    throw new InvalidOperationException("A checkpoint requires successful completed work");
                if (operation.Canceled || operation.CancellationTokenSource?.IsCancellationRequested == true)
                    throw new OperationCanceledException("Operation canceled before its checkpoint");
                commit();
            }

            if (Interlocked.CompareExchange(ref operation.CompletedFlag, 1, 0) != 0) return;
            handedOn = ReadVisibility(operation);
        }

        // Notify synchronous listeners without holding any lock so invalidation runs while the
        // operation still counts as active; handler faults are logged and contained.
        var completingSubscribers = OperationCompleting;
        if (completingSubscribers != null)
        {
            try { completingSubscribers(operation); }
            catch (Exception ex) { _logger.LogWarning(ex, "OperationCompleting handler threw for {Id}", operationId); }
        }

        // A waiting run that handed its work on lifts the run doing it to its own visibility when
        // that is more visible, and that row goes out before this run's terminal row, so the
        // browser merges the waiting card into an entry that is already a card. The two locks are
        // taken one after the other, never nested; an ended successor reads its frozen
        // visibility, so the floor changes nothing there.
        var successorId = ResolveHandoff(operationId, throughJoins: true);
        if (successorId != operationId && _operations.TryGetValue(successorId, out var successor))
        {
            RaiseVisibilityFloor(successor, handedOn);
        }

        CancellationTokenSource? cts;
        Func<OperationTerminalInfo, Task>? emit;
        Action? cleanup;
        OperationTerminalInfo terminal;
        Action<OperationInfo>? terminalSubscribers;
        Exception? publicationError = null;
        bool keep;
        lock (operation)
        {
            // Frozen now so no later write (the terminal callback below replacing the metadata the
            // flags live in, a notice trigger raised without this lock, a handoff floor, the link
            // removed when the successor is reaped) changes how the ended run is drawn or whether it
            // is kept; every later KeepsUntilClosed call gives this answer, except that a repair that
            // fails out after completion, or a warning set after it (SetWarning, which then raises
            // EndingKept), keeps the row until it is closed.
            operation.CompletedVisibility = ReadVisibility(operation);
            try { onCompleting?.Invoke(operation); }
            catch (Exception ex) { publicationError = ex; }

            // The owner says whether its run ended by a cancel. X marks the run (CancelOperation), but a
            // real failure the owner reports after X is a failure, and the card reads it red. A success
            // keeps the latch: the queue reads it after a promotion handoff completes the waiting run.
            if (!success) operation.Canceled = canceled;

            // Skipped is successful but did no work.
            operation.Status = success
                ? (skipped ? OperationStatus.Skipped : OperationStatus.Completed)
                : (canceled ? OperationStatus.Canceled : OperationStatus.Failed);
            operation.Message = success
                ? (skipped ? (error ?? ScheduledRunReporter.NothingToDoStageKey) : (DrawsCardFromRow(operation.Type) ? operation.Message : "signalr.generic.complete"))
                : (error ?? (canceled ? "signalr.generic.canceled" : "signalr.generic.failed"));
            operation.Success = success;
            operation.CompletedAt = DateTime.UtcNow;

            var nextId = ResolveHandoff(operationId, throughJoins: true);
            operation.NextOperationId = nextId != operationId ? nextId : null;
            keep = KeepsUntilClosed(operation);
            Publish(operation);

            // Detach resources and callbacks atomically; disposal and outward effects happen below.
            cts = operation.CancellationTokenSource;
            operation.CancellationTokenSource = null;
            operation.AssociatedProcess = null;
            emit = operation.OnTerminalEmit;
            operation.OnTerminalEmit = null;
            cleanup = operation.OnTerminalCleanup;
            operation.OnTerminalCleanup = null;
            // A successful ending reports no cancel even when X or a force stop set the latch: the card is green, so
            // the completion event must say what finished (a removed game leaves its list).
            terminal = new OperationTerminalInfo(success, !success && operation.Canceled, error, skipped);
            terminalSubscribers = OperationTerminal;
        }

        _ = DrainRunsAsync();
        // Live log ingest keeps one failure card. This failure's row is already waiting to be sent, so closing
        // the older ones after it lets the browser replace the older card in the same update.
        if (keep && operation.LiveIngest)
        {
            foreach (var other in _operations.Values)
            {
                bool older;
                lock (other) older = other.CompletedRevision < operation.CompletedRevision && other.LiveIngest;
                if (older) CloseRun(other.Id);
            }
        }
        if (publicationError != null)
        {
            _logger.LogWarning(publicationError, "Terminal publication threw for operation {Id}", operationId);
        }
        cts?.Dispose();
        if (emit != null)
        {
            _ = SafeEmitTerminalAsync(operationId, emit, terminal);
        }

        // Invoke the owning service's local-state reset BEFORE we log/remove. Best-effort: never throw.
        try { cleanup?.Invoke(); }
        catch (Exception ex) { _logger.LogWarning(ex, "OnTerminalCleanup threw for operation {Id}", operationId); }

        _logger.LogInformation("Completed operation {Id} ({Type}: {Name}), Status: {Status}",
            operationId, operation.Type, operation.Name, operation.Status);

        // Notify queue/listeners that an operation reached terminal state (exactly once via the
        // CompletedFlag gate above). Fire-and-forget off this stack; handler faults are contained.
        if (terminalSubscribers != null)
        {
            _ = Task.Run(() =>
            {
                try { terminalSubscribers(operation); }
                catch (Exception ex) { _logger.LogWarning(ex, "OperationTerminal handler threw for {Id}", operationId); }
            });
        }

        // A kept ending stays tracked, so the run list still returns it after a reload or
        // reconnect, until someone closes its card (CloseRun reaps it).
        if (!keep) ScheduleReaper(operationId); // delayed cleanup, see ScheduleReaper
    }

    /// <summary>
    /// Fire-and-forget wrapper around an operation's <see cref="OperationInfo.OnTerminalEmit"/>:
    /// awaits the emit Task off the CompleteOperation call stack and swallows/logs any exception so a
    /// faulty terminal-emit closure can never crash the tracker or leave the op un-reaped. Mirrors the
    /// best-effort handling of <see cref="OperationInfo.OnTerminalCleanup"/>.
    /// </summary>
    private async Task SafeEmitTerminalAsync(Guid operationId,
        Func<OperationTerminalInfo, Task> emit, OperationTerminalInfo info)
    {
        try
        {
            await emit(info).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OnTerminalEmit threw for operation {Id}", operationId);
        }
    }

    /// <summary>
    /// Removes the operation after a short delay so final
    /// status queries can still observe the terminal state. The removal body is wrapped in try/catch
    /// and runs on <see cref="TaskScheduler.Default"/> so it cannot leak unobserved exceptions.
    /// </summary>
    private void ScheduleReaper(Guid operationId) =>
        _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_reaperTask =>
        {
            try
            {
                ReapOperation(operationId);
            }
            catch (Exception ex) { _logger.LogDebug(ex, "Reaper cleanup failed for {Id}", operationId); }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    private void ReapOperation(Guid operationId)
    {
        if (!_operations.TryGetValue(operationId, out var operation)) return;
        var links = _handoffs.ToArray();
        // A join's card ends at the join, so its cancel walk stops there; the link is stale once either walk
        // reaches this run.
        var stale = links.Where(link => ResolveHandoff(link.Key, throughJoins: true) == operationId
            || ResolveHandoff(link.Key, throughJoins: false) == operationId).ToArray();
        var followed = stale.Where(link => link.Value.CancelFollows
            && ResolveHandoff(link.Key, throughJoins: false) == operationId).ToArray();
        OperationStatus status;
        DateTime reapedAt;
        lock (operation)
        {
            // A repairing row stays until EndRepair, which schedules the reaper again. A row kept until
            // it is closed (a failed-out repair, or a warning set after the run ended) stays until it is
            // closed, also when the reaper scheduled at completion fires after that.
            if (operation.CompletedFlag == 0 || !operation.Status.IsTerminal() || operation.Repairing
                || (KeepsUntilClosed(operation) && !operation.Closed)) return;
            // A step whose run has not named its next step stays, so that HandOffStep finds it; HandOffStep schedules
            // the reaper again. Only the step's own entry is read: a later step's reap removes this step's link first.
            if (_stepsAwaitingNext.TryGetValue(operationId, out var nextStep) && nextStep != NextStepState.HandedOff) return;
            status = operation.Status;
            reapedAt = DateTime.UtcNow;
            // Written before the row leaves, so a status read never finds neither the row nor its ending. Every id handed
            // off to this run answers its ending too, because the links that led there are removed below.
            // A run that handed off answers its successor's ending; a successor reaped first already wrote it here.
            if (operation.NextOperationId is null) _reapedStatuses[operationId] = (status, operation.Audience, reapedAt);
            else _reapedStatuses.TryAdd(operationId, (status, operation.Audience, reapedAt));
            foreach (var link in followed)
            {
                // A joined card's ending was fixed when it joined, and its own reap records it; this run's
                // ending is never written for it, even when this run is reaped first. A link whose cancel
                // walk stops at a join before reaching this run belongs to that joined card.
                // Keep the linked run's own audience when it was reaped earlier or still lives.
                SessionAudience? linkAudience = _reapedStatuses.TryGetValue(link.Key, out (OperationStatus Status, SessionAudience? Audience, DateTime ReapedAtUtc) previous)
                    ? previous.Audience
                    : _operations.TryGetValue(link.Key, out OperationInfo? linked)
                        ? linked.Audience
                        : operation.Audience;
                _reapedStatuses[link.Key] = (status, linkAudience, reapedAt);
            }
            ((ICollection<KeyValuePair<Guid, OperationInfo>>)_operations).Remove(new(operationId, operation));
        }
        _stepsAwaitingNext.TryRemove(operationId, out _);
        foreach (var reaped in _reapedStatuses)
        {
            if (reapedAt - reaped.Value.ReapedAtUtc > _reapedStatusRetention) _reapedStatuses.TryRemove(reaped);
        }
        // A link that ends at a join stays until the joined card is reaped and writes its own ending.
        foreach (var link in followed.Concat(stale.Where(link => link.Value.To == operationId)).Distinct())
        {
            ((ICollection<KeyValuePair<Guid, Handoff>>)_handoffs).Remove(link);
        }
    }

    /// <summary>
    /// Stamps the next revision on the operation and queues its row. The caller holds
    /// <c>lock (operation)</c>, so the row and its revision describe one state, and runs
    /// <see cref="DrainRunsAsync"/> after releasing it. A revision is stamped only for a row that is
    /// sent, so the admin group sees revisions rise by exactly one in send order.
    /// </summary>
    private void Publish(OperationInfo operation)
    {
        if (HasNoRow(operation)) return;
        lock (_pendingRunsLock)
        {
            operation.Revision = ++_revision;
            if (operation.Status.IsTerminal() && operation.CompletedRevision == 0)
            {
                operation.CompletedRevision = operation.Revision;
            }

            if (_notifications != null) _pendingRuns.Enqueue((ToRun(operation)!, operation.Audience));
        }
    }

    // Same shape as ServiceScheduleRegistry.BroadcastSchedulesAsync: whichever caller wins the gate
    // sends the whole queue in order, including rows other callers added while it waited.
    private async Task DrainRunsAsync()
    {
        if (_notifications is null) return;
        await _publishGate.WaitAsync();
        try
        {
            while (true)
            {
                (OperationRun Run, SessionAudience? Audience)? next;
                lock (_pendingRunsLock)
                {
                    next = _pendingRuns.Count > 0 ? _pendingRuns.Dequeue() : null;
                }
                if (next is null)
                {
                    break;
                }

                // NotifySessionAsync and NotifyAdminAsync already swallow their own failures, so this only
                // guards a future change that lets one through: it must not strand every row waiting behind this one.
                try
                {
                    if (next.Value.Audience is { } audience)
                    {
                        await _notifications.NotifySessionAsync(
                            SignalREvents.OperationUpdated,
                            next.Value.Run,
                            audience with { OwnGroup = false });
                    }
                    else
                    {
                        await _notifications.NotifyAdminAsync(
                            SignalREvents.OperationUpdated,
                            next.Value.Run);
                    }
                }
                catch
                {
                    // Non-fatal - move on to whatever else is waiting rather than losing it too.
                }
            }
        }
        finally
        {
            _publishGate.Release();
        }
    }

    /// <summary>
    /// The browser's row for an operation, read under <c>lock (operation)</c>; null for an operation
    /// that is neither listed nor sent (see <see cref="HasNoRow"/>).
    /// </summary>
    private OperationRun? ToRun(OperationInfo operation)
    {
        if (HasNoRow(operation)) return null;
        var terminal = operation.Status.IsTerminal();
        Guid? nextId = operation.NextOperationId;
        if (!terminal)
        {
            var resolved = ResolveHandoff(operation.Id, throughJoins: true);
            nextId = resolved != operation.Id ? resolved : null;
        }

        var prefill = operation.Metadata as ScheduledPrefillServiceRunState;
        ConflictScope scope = ScopeOf(operation);
        var hasTargetScope = scope.Kind != "bulk";
        var removal = terminal ? operation.Metadata as RemovalMetrics : null;
        return new OperationRun(
            operation.Id,
            operation.Type.ToWireString(),
            operation.Name,
            operation.Target,
            ScheduleOperationTypes.FindServiceKey(operation.Type),
            operation.Status.ToWireString(),
            ReadVisibility(operation),
            operation.PercentComplete,
            operation.Message,
            // Only a run that kept its error text apart from a keyed message sets the detail; every other run's error is its message.
            operation.Status == OperationStatus.Failed ? operation.ErrorDetail ?? operation.Message : null,
            operation.BlockedByName,
            operation.BlockedByType?.ToWireString(),
            operation.BlockedByTarget,
            operation.BlockedByTargetKind,
            operation.BlockedByDatasource,
            operation.PreviousOperationId,
            operation.ParentOperationId,
            nextId,
            ReadWarnings(operation),
            KeepsUntilClosed(operation),
            operation.Closed,
            operation.Repairing,
            operation.RepairError,
            operation.RepairFailureReason,
            operation.Metadata is CacheClearingRepair { FullRepair: true },
            operation.ConsecutiveFailures,
            operation.LatestRunSucceeded,
            prefill?.ScheduleId,
            operation.Metadata switch
            {
                ScheduledPrefillServiceRunState run => run.ServiceId,
                // The prefill sign-in registers its platform as its metadata.
                PrefillPlatform platform => platform,
                _ => null
            },
            operation.LiveIngest,
            ReadIntegrationLogin(operation.Metadata) is not null,
            operation.OwnerSessionId,
            terminal ? operation.CompletedRevision : null,
            operation.StartedAt,
            operation.Revision,
            operation.DetectionScanType is { } detectionScan ? detectionScan.ToWireString() : operation.ScanMode?.ToWireString(),
            operation.BlockedByFullRepair,
            // Only a repeated-miss scan is drawn with a threshold and lookback; the queue keeps both on a
            // structural scan too, because the scan service compares them for its identity.
            operation.ScanMode is null ? operation.ScanThreshold : null,
            operation.ScanMode is null ? operation.ScanLookbackDays : null,
            operation.WaitingForDownload,
            operation.FailedDatasource,
            operation.Datasource,
            operation.DatabaseError,
            operation.Status == OperationStatus.Failed ? operation.FailureReason : null,
            operation.WaitingForLogLock,
            hasTargetScope ? scope.Kind : null,
            hasTargetScope ? scope.Key : null,
            operation.ResultExpiresAt,
            removal?.FilesDeleted,
            removal?.BytesFreed);
    }

    // A waiting run names the scope it asked for: its metadata names none until it runs, and the scope it is
    // parked on may be another service's (a Remove all parks on one of its services).
    private static ConflictScope ScopeOf(OperationInfo operation) =>
        operation.RequestedScope ?? OperationConflictChecker.DeriveScope(operation);

    // The kind of the target a blocker works on, read by the same rule as a run's own kind; null for a bulk scope.
    private static string? TargetKindOf(OperationInfo? blocker) =>
        blocker is not null && ScopeOf(blocker) is { Kind: not "bulk" } scope ? scope.Kind : null;

    /// <summary>
    /// The two operation types the notification bar never draws a card for, so none of their
    /// endings is kept until closed.
    /// </summary>
    private static readonly HashSet<OperationType> _operationTypesWithoutCard = new() { OperationType.StatusCheck, OperationType.PerformanceOptimization };

    /// <summary>
    /// True for an ending the browser draws as a red or amber card that stays until someone closes
    /// it: a failure, a success or a cancel with a warning, or a skip that showed a full card. A
    /// plain cancel and a plain success are not kept; the browser lets them leave on their own unless Keep
    /// Notifications Visible holds them. A backgrounded cache file count is kept on completion or
    /// failure while its dialog-held count stays hidden and is never kept. Phases (operations with a
    /// parent) are not kept, except a per-platform scheduled prefill run, which owns its card even
    /// when restored under its run-level container. A run whose repair failed out is always kept, a
    /// phase included, so its Retry stays until someone closes it.
    /// </summary>
    internal static bool KeepsUntilClosed(OperationInfo operation) =>
        operation.Type == OperationType.CacheFileCount
            ? ReadVisibility(operation) == RunVisibility.Card
                && operation.Status is OperationStatus.Completed or OperationStatus.Failed
            : operation.RepairError is not null
                || ((operation.ParentOperationId == null || operation.Metadata is ScheduledPrefillServiceRunState)
                    && !(operation.Metadata is ScheduledPrefillOperationMetadata)
                    && !_operationTypesWithoutCard.Contains(operation.Type)
                    && operation.Status switch
                    {
                        OperationStatus.Failed => true,
                        OperationStatus.Completed or OperationStatus.Canceled => ReadWarnings(operation).Count > 0,
                        OperationStatus.Skipped => ReadVisibility(operation) == RunVisibility.Card,
                        _ => false
                    });

    /// <summary>
    /// True for an operation the browser gets no row for: the scheduled-prefill run-level container,
    /// whose platforms carry the cards, or a live-ingest pass that is not a kept ending. Running,
    /// succeeded, and canceled live-ingest passes are neither sent nor listed; a failed pass stays
    /// visible because it is a kept ending.
    /// </summary>
    private static bool HasNoRow(OperationInfo operation) =>
        operation.Metadata is ScheduledPrefillOperationMetadata
        || (operation.LiveIngest && !KeepsUntilClosed(operation));

    /// <summary>
    /// The one place that turns an operation into a <see cref="RunVisibility"/>: the notice it was
    /// admitted with (none draws a full card), raised to <see cref="OperationInfo.VisibilityFloor"/>
    /// when that is more visible, or the value frozen at completion once it ended.
    /// </summary>
    private static RunVisibility ReadVisibility(OperationInfo operation)
    {
        if (operation.CompletedVisibility is { } frozen) return frozen;
        var own = operation.Notice is not { } notice ? RunVisibility.Card
            : notice.HideNotification ? RunVisibility.Hidden
            : notice.ShowNotification ? RunVisibility.Card
            : RunVisibility.Background;
        return own < operation.VisibilityFloor ? own : operation.VisibilityFloor;
    }

    // What a run left undone, in the order found: the eviction scan's failed game detection, which
    // its progress context carries, then every warning the job or its repair set.
    internal static List<RunWarning> ReadWarnings(OperationInfo operation)
    {
        var warnings = new List<RunWarning>();
        var context = ReadContext(operation.Metadata);
        if (context?.GetValueOrDefault("detectionError") is string { Length: > 0 } detectionError)
        {
            warnings.Add(new RunWarning(
                "signalr.gameDetect.error.fatal",
                new Dictionary<string, object?> { ["errorDetail"] = detectionError }));
        }
        if (context?.GetValueOrDefault("detectionStageKey") is string { Length: > 0 } detectionStageKey)
        {
            warnings.Add(new RunWarning(detectionStageKey, new Dictionary<string, object?>()));
        }
        warnings.AddRange(operation.Warnings);
        return warnings;
    }

    // The reporter mirrors each run's latest interpolation context into the operation metadata under
    // "context" so a mid-run page refresh can rehydrate the card with its {{processed}}/{{total}}
    // values instead of rendering a bare stage key.
    internal static IReadOnlyDictionary<string, object?>? ReadContext(object? state)
    {
        var value = state switch
        {
            IReadOnlyDictionary<string, object?> readOnly when readOnly.TryGetValue("context", out var v) => v,
            IDictionary<string, object> writable when writable.TryGetValue("context", out var v) => v,
            _ => null,
        };

        return value as IReadOnlyDictionary<string, object?>;
    }

    // A mapping sign-in run carries its login under "integrationLogin"; such a run belongs to no
    // schedule, and only its signed-in caller may cancel it.
    internal static IntegrationLogin? ReadIntegrationLogin(object? state)
    {
        var value = state switch
        {
            IReadOnlyDictionary<string, object?> readOnly when readOnly.TryGetValue("integrationLogin", out var v) => v,
            IDictionary<string, object> writable when writable.TryGetValue("integrationLogin", out var v) => v,
            _ => null,
        };

        return value as IntegrationLogin;
    }

    public void UpdateProgress(Guid operationId, double percent, string message, Action<OperationInfo>? onProgress = null)
    {
        if (_operations.TryGetValue(operationId, out var operation))
        {
            lock (operation)
            {
                if (operation.CompletedFlag != 0 || operation.Status.IsTerminal()) return;
                operation.PercentComplete = Math.Clamp(percent, 0, 100);
                operation.Message = message;
                onProgress?.Invoke(operation);
                if (DrawsCardFromRow(operation.Type)) Publish(operation);
            }

            if (DrawsCardFromRow(operation.Type)) _ = DrainRunsAsync();
        }
        else
        {
            _logger.LogDebug("Attempted to update progress for non-existent operation {Id}", operationId);
        }
    }

    public void UpdateMetadata(Guid operationId, Action<object> updater)
    {
        if (_operations.TryGetValue(operationId, out var operation))
        {
            lock (operation)
            {
                if (operation.CompletedFlag == 0 && !operation.Status.IsTerminal() && operation.Metadata != null)
                {
                    updater(operation.Metadata);
                }
            }
        }
    }
}
