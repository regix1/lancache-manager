using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Controllers;

/// <summary>
/// Controller for managing operations.
/// All endpoints require authentication to prevent unauthorized cancellation/termination of operations.
/// </summary>
[ApiController]
[Route("api/operations")]
[Authorize(Policy = "AccountHolder")]
public class OperationsController : ControllerBase
{
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly OperationCancellationService _cancellationService;
    private readonly OperationStateService _operationStateService;

    public OperationsController(
        IUnifiedOperationTracker operationTracker,
        OperationCancellationService cancellationService,
        OperationStateService operationStateService)
    {
        _operationTracker = operationTracker;
        _cancellationService = cancellationService;
        _operationStateService = operationStateService;
    }

    /// <summary>
    /// Gets the status of a single tracked operation.
    /// </summary>
    /// <remarks>
    /// Lightweight liveness/progress probe for a single tracked operation, usable by API
    /// consumers that cannot subscribe to SignalR.
    ///
    /// Returns 200 with { id, active, percentComplete, message }. active=false means the
    /// operation is no longer running; a run dropped in the last 5 minutes still answers how it ended in <c>status</c>.
    /// </remarks>
    [HttpGet("{id}")]
    [ProducesResponseType(typeof(OperationStatusResponse), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<OperationStatusResponse>> GetOperationStatus(Guid id, CancellationToken cancellationToken = default)
    {
        (_, VisibleAccounts visible) = await ResolveVisibilityAsync(cancellationToken);
        bool active = _operationTracker.GetActiveOperations().Any(o => o.Id == id);
        OperationInfo? op = _operationTracker.GetOperation(id);
        if (op is { Audience: { } audience } && !visible.Includes(audience))
        {
            return NotFound(ApiResponse.NotFound("Operation", id));
        }
        var next = _operationTracker.GetOperation(id, followHandoff: true);
        var response = new OperationStatusResponse
        {
            Id = id,
            Active = active,
            PercentComplete = 100.0
        };
        if (op != null)
        {
            lock (op)
            {
                response.Active = active && !op.Status.IsTerminal();
                response.PercentComplete = response.Active ? op.PercentComplete : 100.0;
                response.Message = response.Active ? op.Message : null;
                response.Status = op.Status;
                response.StartedAt = op.StartedAt;
                response.ParentOperationId = op.ParentOperationId;
                response.Error = op.Status == OperationStatus.Failed ? op.ErrorDetail ?? op.Message : null;
                response.FailedDatasource = op.FailedDatasource;
                response.DatabaseError = op.DatabaseError;
                response.Context = op.FailureReason?.Context;
            }
        }
        else
        {
            if (_operationTracker.GetReapedAudience(id) is { } reapedAudience && !visible.Includes(reapedAudience))
            {
                return NotFound(ApiResponse.NotFound("Operation", id));
            }
            response.Status = _operationTracker.GetReapedStatus(id);
        }
        if (next != null && next.Id != id && (next.Audience is not { } nextAudience || visible.Includes(nextAudience)))
        {
            lock (next)
            {
                response.NextOperationId = next.Id;
                response.NextStatus = next.Status;
            }
        }
        return Ok(response);
    }

    /// <summary>
    /// Lists operations parked in the wait queue.
    /// </summary>
    /// <remarks>
    /// Recovery endpoint for the purple waiting cards: page refresh re-creates them from this
    /// list. Waiting ops do not survive an app restart (in-memory queue), so after a restart this
    /// list is empty by design.
    /// </remarks>
    [HttpGet("waiting")]
    [ProducesResponseType(typeof(List<WaitingOperationResponse>), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<List<WaitingOperationResponse>>> GetWaitingOperations(CancellationToken cancellationToken = default)
    {
        (_, VisibleAccounts visible) = await ResolveVisibilityAsync(cancellationToken);
        List<WaitingOperationResponse> waiting = _operationTracker.GetWaitingOperations()
            .Where(op => op.Audience is not { } audience || visible.Includes(audience))
            .OrderBy(op => op.StartedAt)
            .Select(op => new WaitingOperationResponse
            {
                OperationId = op.Id,
                OperationType = op.Type.ToWireString(),
                Name = op.Name,
                Status = op.Status.ToWireString(),
                // Both owners that park operations (the queue and the schedule registry's download
                // hold) record the blocker on the tracked row, so one read covers both.
                BlockedByName = op.BlockedByName,
                BlockedByOperationType = op.BlockedByType?.ToWireString(),
                BlockedByTarget = op.BlockedByTarget,
                BlockedByFullRepair = op.BlockedByFullRepair
            })
            .ToList();

        return Ok(waiting);
    }

    /// <summary>
    /// Lists every tracked run the notification bar draws.
    /// </summary>
    /// <remarks>
    /// The browser's run list after page load, reconnect and tab return: live, waiting and
    /// background runs plus endings kept until someone closes their card. The snapshot's revision
    /// is read before the runs are listed, so the browser can merge it with the
    /// <c>OperationUpdated</c> rows it already has. Kept endings do not survive an app restart.
    /// </remarks>
    [HttpGet("runs")]
    [ProducesResponseType(typeof(OperationRunsSnapshot), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<OperationRunsSnapshot>> GetRuns(CancellationToken cancellationToken = default) =>
        Ok(_operationTracker.GetRuns((await ResolveVisibilityAsync(cancellationToken)).Visible));

    /// <summary>
    /// Cancels a running operation.
    /// </summary>
    /// <remarks>
    /// Aggressively cancels a running operation: kills any associated process tree, then cancels
    /// the token. A run whose work has committed keeps its child, which its own token stops: a log
    /// child that has published its rewrite is left to finish. Idempotent — returns 200 OK if
    /// already canceling (re-attempts the kill of an uncommitted run's process).
    /// A cancel that arrives after the operation finished is also 200, because the caller's
    /// intent is satisfied, but it carries <c>alreadyFinished: true</c> so the browser can drop
    /// the stale card instead of waiting for a cancellation that will never arrive.
    /// </remarks>
    [HttpPost("{id}/cancel")]
    [ProducesResponseType(typeof(OperationCancelResponse), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<OperationCancelResponse>> CancelOperation(Guid id)
    {
        // The caller is resolved before the lookup: a handoff recorded during that await would
        // otherwise leave this request holding the waiting record, already completed as promoted,
        // and answer "already finished" for a run the cancel actually reached.
        (IntegrationCaller caller, VisibleAccounts visible) = await ResolveVisibilityAsync();
        OperationInfo? operation = _operationTracker.GetOperation(id, followHandoff: true);
        if (operation == null || (operation.Audience is { } audience && !visible.Includes(audience)))
        {
            return NotFound(ApiResponse.NotFound("Operation", id));
        }

        try
        {
            var result = _cancellationService.Cancel(operation.Id, caller);
            if (result == OperationCancelResult.Requested)
            {
                await _operationStateService.RecordCancelAsync(operation.Id);
            }
            // The answer describes the operation the cancel reached, which a handoff may have moved.
            var target = _operationTracker.GetOperation(operation.Id, followHandoff: true) ?? operation;
            switch (result)
            {
                case OperationCancelResult.Requested:
                    return Ok(new OperationCancelResponse
                    {
                        OperationId = id,
                        Status = target.Status,
                        AlreadyFinished = target.Status.IsTerminal()
                    });

                case OperationCancelResult.AlreadyFinished:
                    // The tracker answers "already finished" for a card that has joined a running job a moment
                    // before the card's own completion lands, so the operation the cancel reached counts as
                    // finished whatever its status reads; a later operation a handoff moved to is judged by its
                    // status.
                    return Ok(new OperationCancelResponse
                    {
                        OperationId = id,
                        Status = target.Status,
                        AlreadyFinished = target.Id == operation.Id || target.Status.IsTerminal()
                    });

                case OperationCancelResult.KeptForNextStep:
                    // The step had ended, but the run's next step starts canceled, so the card stays and shows the stop.
                    return Ok(new OperationCancelResponse
                    {
                        OperationId = id,
                        Status = target.Status,
                        AlreadyFinished = false
                    });

                default:
                    // The tracker's cleanup reaper evicted the operation between the lookup above and
                    // the cancel. The browser shows this reason in its cancel-failed toast.
                    return BadRequest(new ErrorResponse
                    {
                        Error = "Operation cannot be canceled",
                        StageKey = "errors.operations.notCancelable"
                    });
            }
        }
        catch (ObjectDisposedException)
        {
            // The operation completed concurrently (its CTS was disposed) between
            // the lookup above and the cancel. The op is already terminal, so the user's intent is
            // satisfied — report success instead of leaking an unhandled 500. The disposed-Process
            // race is answered where the wait happens, in ProcessManager, because reporting every
            // InvalidOperationException as finished would drop the card on a live operation.
            var target = _operationTracker.GetOperation(operation.Id, followHandoff: true) ?? operation;
            return Ok(new OperationCancelResponse
            {
                OperationId = id,
                Status = target.Status,
                AlreadyFinished = target.Status.IsTerminal()
            });
        }
    }

    /// <summary>
    /// Closes a card that stays until someone closes it.
    /// </summary>
    /// <remarks>
    /// Called by the dismiss button of a kept ending (a failure, a success with a warning, or a
    /// canceled or skipped run that showed a card). Closing it removes it for every admin.
    /// Returns 404 when the run was already closed elsewhere, was never kept, or is unknown.
    /// </remarks>
    [HttpPost("{id}/close")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<IActionResult> CloseRun(Guid id) =>
        await HiddenFromCallerAsync(id) || !_operationTracker.CloseRun(id)
            ? NotFound(ApiResponse.NotFound("Operation", id))
            : NoContent();

    /// <summary>
    /// Runs a repair again after it failed three times.
    /// </summary>
    /// <remarks>
    /// Called by the Retry button of a red "Repair failed" card. Returns 404 when the operation
    /// has no repair that failed out, including while the failed attempt is still finishing.
    /// </remarks>
    [HttpPost("{id}/retry-repair")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> RetryRepairAsync(Guid id) =>
        !await HiddenFromCallerAsync(id) && await _operationStateService.RetryRepairAsync(id)
            ? NoContent()
            : NotFound(ApiResponse.NotFound("Operation", id));

    /// <summary>
    /// Force-kills a running operation when cancel alone does not unblock the UI.
    /// </summary>
    /// <remarks>
    /// This is the only force-kill surface for every operation type: kill process tree → wait →
    /// SignalR completion → tracker cleanup (which runs the owning service's OnTerminalCleanup).
    /// A run whose work has committed is canceled instead, so its child is left to finish its tail.
    /// </remarks>
    [HttpPost("{id}/force-kill")]
    [ProducesResponseType(typeof(OperationForceKillResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<OperationForceKillResponse>> ForceKillAsync(Guid id)
    {
        try
        {
            (IntegrationCaller caller, VisibleAccounts visible) = await ResolveVisibilityAsync();
            bool hidden = _operationTracker.GetOperation(id, followHandoff: true) is { Audience: { } audience } && !visible.Includes(audience);
            if (hidden || !await _cancellationService.ForceKillAsync(id, caller))
            {
                return NotFound(ApiResponse.Error("Operation not found or already completed"));
            }

            return Ok(new OperationForceKillResponse { OperationId = id });
        }
        catch (ObjectDisposedException)
        {
            // Same as the cancel endpoint: the operation completed concurrently (its CTS /
            // Process was disposed) during the force kill. The op is already terminal,
            // so the user's intent is satisfied — report success instead of leaking an unhandled 500.
            // The disposed-Process race is answered in ProcessManager, where the wait happens.
            return Ok(new OperationForceKillResponse { OperationId = id });
        }
    }

    // Runs carrying a session audience are filtered through VisibleAccounts so hidden runs read as not found.
    // Callers with no account (API key or sign-in off) receive default visibility and see every run.
    private async Task<(IntegrationCaller Caller, VisibleAccounts Visible)> ResolveVisibilityAsync(CancellationToken cancellationToken = default)
    {
        IntegrationCaller caller = await IntegrationLease.ResolveCallerAsync(HttpContext);
        if (caller.AccountId is null)
        {
            return (caller, default);
        }

        IDbContextFactory<AppDbContext> dbContexts = HttpContext.RequestServices.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using AppDbContext context = await dbContexts.CreateDbContextAsync(cancellationToken);
        return (caller, await MainAdminVisibility.VisibleAccountsAsync(context, HttpContext.GetUserSession(), cancellationToken));
    }

    private async Task<bool> HiddenFromCallerAsync(Guid id) =>
        _operationTracker.GetOperation(id) is { Audience: { } audience }
        && !(await ResolveVisibilityAsync()).Visible.Includes(audience);
}
