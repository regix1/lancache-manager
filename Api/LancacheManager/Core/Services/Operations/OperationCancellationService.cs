// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using LancacheManager.Infrastructure.Services;

namespace LancacheManager.Core.Services;

/// <summary>
/// Centralizes aggressive operation cancellation and force-kill for ALL operation types so the dead
/// per-service <c>ForceKill*</c> endpoints are no longer needed. Force-kill flow:
/// graceful CANCEL to the Rust child (await its real exit, escalate to a hard kill on timeout) →
/// token cancel → single SignalR completion → tracker cleanup (which runs the owning service's
/// <see cref="Models.OperationInfo.OnTerminalCleanup"/> and disposes the CTS exactly once).
/// </summary>
public class OperationCancellationService
{
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly ProcessManager _processManager;
    private readonly OperationStateService _operationStateService;
    private readonly ILogger<OperationCancellationService> _logger;

    public OperationCancellationService(
        IUnifiedOperationTracker operationTracker,
        ProcessManager processManager,
        OperationStateService operationStateService,
        ILogger<OperationCancellationService> logger)
    {
        _operationTracker = operationTracker;
        _processManager = processManager;
        _operationStateService = operationStateService;
        _logger = logger;
    }

    /// <summary>
    /// Aggressive cancel — terminates any associated process tree, then cancels the token. A run
    /// whose work has committed keeps its child, which the token stops, so a log child that has
    /// published its rewrite is left to finish.
    /// Delegates to <see cref="IUnifiedOperationTracker.CancelOperation"/>, which writes
    /// <c>CANCEL</c> to the Rust child's stdin (graceful exit) and then cancels the managed
    /// <see cref="System.Threading.CancellationToken"/> — the universal cancel path exposed via
    /// <c>POST /operations/{id}/cancel</c>.
    /// </summary>
    public OperationCancelResult Cancel(Guid operationId)
    {
        return _operationTracker.CancelOperation(operationId);
    }

    public OperationCancelResult Cancel(Guid operationId, IntegrationCaller caller)
    {
        var operation = _operationTracker.GetOperation(operationId, followHandoff: true);
        if (operation is null) return OperationCancelResult.NotFound;
        OperationCancelResult result;
        lock (operation)
        {
            ValidateCaller(operation, caller);
            result = _operationTracker.CancelOperation(operation.Id, followHandoff: false);
        }
        if (result != OperationCancelResult.AlreadyFinished) return result;

        // The queue may have promoted the waiting card between the lookup and the lock: it records the handoff
        // before it completes the card, so a card that reads finished here names the run now doing its work.
        var successor = _operationTracker.GetOperation(operation.Id, followHandoff: true);
        if (successor is null || successor.Id == operation.Id) return result;
        lock (successor)
        {
            ValidateCaller(successor, caller);
            return _operationTracker.CancelOperation(successor.Id, followHandoff: false);
        }
    }

    private static void ValidateCaller(OperationInfo operation, IntegrationCaller caller)
    {
        if (UnifiedOperationTracker.ReadIntegrationLogin(operation.Metadata) is { } login)
            IntegrationLease.ValidateCaller(login, caller);
    }

    /// <summary>
    /// Force kill fallback when cancel alone does not unblock the UI (e.g. stuck managed post-processing).
    /// </summary>
    public Task<bool> ForceKillAsync(Guid operationId) => ForceKillAsync(operationId, null);

    public async Task<bool> ForceKillAsync(Guid operationId, IntegrationCaller? caller)
    {
        var operation = _operationTracker.GetOperation(operationId, followHandoff: true);
        if (operation == null)
        {
            _logger.LogWarning("Force kill requested for unknown operation {Id}", operationId);
            return false;
        }

        operationId = operation.Id;
        System.Diagnostics.Process? process = null;
        bool finished;
        var committed = false;
        var cancelRequested = false;
        lock (operation)
        {
            if (caller is not null) ValidateCaller(operation, caller);
            finished = operation.CompletedFlag != 0 || operation.Status.IsTerminal();
            if (!finished)
            {
                if (operation.WorkCommitted)
                {
                    // Once the operation's deletes or log rewrites committed, degrade force stop to a soft cancel
                    // so the owner finishes its post-commit tail and records the Completed outcome. A log child that
                    // has not published its rewrite is still stopped by the cancel, and that run ends canceled.
                    committed = true;
                    cancelRequested = _operationTracker.CancelOperation(operationId, followHandoff: false)
                        == OperationCancelResult.Requested;
                }
                else
                {
                    process = operation.AssociatedProcess;
                    _logger.LogWarning(
                        "Force killing operation {Id} ({Type}: {Name})",
                        operationId, operation.Type, operation.Name);

                    // Cancel the run and its token before the child is stopped, in the order CancelOperation uses:
                    // a child stopped while the token is live reads as a failed exit, and the run would end red.
                    // The card is marked canceled under the same lock that read it as live, so a promotion that
                    // completes it afterwards reads the cancel and stops the run it started. The id was resolved
                    // through its handoff above, and following it again here would hold two operation locks.
                    _operationTracker.ForceKillOperation(operationId, followHandoff: false);
                }
            }
        }
        if (committed)
        {
            if (cancelRequested)
            {
                await _operationStateService.RecordCancelAsync(operationId);
            }
            return true;
        }
        if (finished)
        {
            // An ended step whose next step has not registered yet keeps the stop for it, as a cancel does.
            _operationTracker.CancelOperation(operationId, followHandoff: false);
            // A promotion between the lookup and the lock completed the waiting card after recording its handoff.
            var successor = _operationTracker.GetOperation(operationId, followHandoff: true);
            return successor is null || successor.Id == operationId || await ForceKillAsync(successor.Id, caller);
        }

        try
        {
            if (process is { HasExited: false })
            {
                // ForceKillOperation above already canceled the token and killed the process tree, so the CANCEL line this
                // writes reaches no reader; the call waits up to the grace period for the real exit and kills the tree again if
                // it is still alive.
                await _processManager.GracefulCancelAsync(process, TimeSpan.FromSeconds(5), $"force-kill op {operationId}");
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // A racing CompleteOperation disposed the Process between capture and the HasExited
            // check (or during GracefulCancelAsync). The op is already finishing — treat as exited.
            // A disposed Process reports that state as InvalidOperationException from every member,
            // HasExited included, so the ObjectDisposedException arm alone never caught this.
            _logger.LogDebug(ex, "Process for operation {Id} was disposed concurrently during force kill — treating as already exited", operationId);
        }

        var current = _operationTracker.GetOperation(operationId);
        // ForceKillOperation marks every operation it stops Canceling. One it left alone, a card that has
        // joined a running job, or one that already ended (the worker observed the cancellation and completed
        // it) is not this force stop's to complete, and completing it again would send a second completion.
        if (current is not { Status: OperationStatus.Canceling })
        {
            return true;
        }

        // Force stop ends the job but never its repair: the outcome is recorded first, so the card
        // turns to repairing (or ends when nothing is owed) at once. A job that saved its final outcome before
        // this force stop completes its run itself, a few statements after that save; a job whose run goes on after
        // its save ends here.
        if (await _operationStateService.RecordForceStopAsync(operationId))
        {
            return true;
        }
        _operationTracker.CompleteOperation(operationId, success: false, canceled: true);
        return true;
    }
}
