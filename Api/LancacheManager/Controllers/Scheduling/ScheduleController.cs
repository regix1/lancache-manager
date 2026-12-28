// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services.Scheduling;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Controllers;

[ApiController]
[Route("api/system/schedules")]
[Authorize]
public class ScheduleController : ControllerBase
{
    private readonly IServiceScheduleRegistry _registry;
    private readonly ScheduleExecutionService _scheduleExecutions;

    public ScheduleController(
        IServiceScheduleRegistry registry,
        ScheduleExecutionService scheduleExecutions)
    {
        _registry = registry;
        _scheduleExecutions = scheduleExecutions;
    }

    /// <summary>
    /// Returns all registered service schedules.
    /// </summary>
    [HttpGet("")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(IReadOnlyList<ServiceScheduleInfo>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<ServiceScheduleInfo>> GetAll()
    {
        return Ok(_registry.GetAll());
    }

    /// <summary>
    /// Returns one page of completed schedule runs, newest first.
    /// </summary>
    [HttpGet("history")]
    [Authorize(Policy = "AccountHolder", Roles = "admin")]
    [ProducesResponseType(typeof(ScheduleExecutionResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<ScheduleExecutionResponse>> GetHistoryAsync(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? serviceKey = null,
        [FromQuery] OperationStatus? status = null,
        [FromQuery] string? search = null,
        CancellationToken cancellationToken = default)
    {
        if (page < 1)
        {
            throw new ValidationException("Page must be at least 1.");
        }
        if (pageSize is < 1 or > 100)
        {
            throw new ValidationException("Page size must be between 1 and 100.");
        }
        if (status.HasValue
            && status.Value is not (OperationStatus.Completed
                or OperationStatus.Failed
                or OperationStatus.Canceled
                or OperationStatus.Skipped))
        {
            throw new ValidationException("Status must be completed, failed, canceled, or skipped.");
        }

        return Ok(await _scheduleExecutions.GetPageAsync(
            page,
            pageSize,
            serviceKey,
            status,
            search,
            cancellationToken));
    }

    /// <summary>
    /// Returns a single service schedule by its key.
    /// </summary>
    [HttpGet("{serviceKey}")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(ServiceScheduleInfo), StatusCodes.Status200OK)]
    public ActionResult<ServiceScheduleInfo> GetByKey(string serviceKey)
    {
        var info = _registry.Get(serviceKey);
        if (info == null)
        {
            return NotFound(ApiResponse.NotFound("Schedule"));
        }
        return Ok(info);
    }

    /// <summary>
    /// Updates the interval for a service schedule.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpPut("{serviceKey}")]
    public async Task<ActionResult> SetIntervalAsync(string serviceKey, [FromBody] UpdateScheduleIntervalRequest request)
    {
        var info = _registry.Get(serviceKey);
        if (info == null)
        {
            return NotFound(ApiResponse.NotFound("Schedule"));
        }

        _registry.SetInterval(info.Key, request.IntervalHours);
        await _registry.BroadcastSchedulesAsync();
        return NoContent();
    }

    /// <summary>
    /// Sets the custom schedule that decides when the service runs.
    /// </summary>
    /// <remarks>
    /// Send a null schedule to clear it, which returns the service to its interval.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPut("{serviceKey}/customSchedule")]
    public async Task<ActionResult> SetCustomScheduleAsync(string serviceKey, [FromBody] UpdateScheduleCustomScheduleRequest request)
    {
        var info = _registry.Get(serviceKey);
        if (info == null)
        {
            return NotFound(ApiResponse.NotFound("Schedule"));
        }

        // Refuse a schedule that can never fire here rather than at the loop, which would accept it,
        // idle forever and only say so in a log line the admin never sees.
        if (request.CustomSchedule is not null)
        {
            var problem = ScheduleTiming.Validate(request.CustomSchedule);
            if (problem is not null)
            {
                return BadRequest(problem);
            }
        }

        try
        {
            if (!_registry.SetCustomSchedule(info.Key, request.CustomSchedule, request.Expected))
            {
                return BadRequest("This service runs on a fixed interval and cannot take a custom schedule.");
            }
        }
        catch (ConflictException)
        {
            ServiceScheduleInfo? current = _registry.Get(info.Key);
            if (current is null)
            {
                return NotFound(ApiResponse.NotFound("Schedule"));
            }
            return Conflict(new ChangedElsewhereResponse<StoredTiming>
            {
                Current = new StoredTiming
                {
                    IntervalHours = current.IntervalHours,
                    CustomSchedule = current.CustomSchedule
                }
            });
        }

        await _registry.BroadcastSchedulesAsync();
        return NoContent();
    }

    /// <summary>
    /// Updates whether the service runs at app startup.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpPut("{serviceKey}/runOnStartup")]
    public async Task<ActionResult> SetRunOnStartupAsync(string serviceKey, [FromBody] UpdateScheduleRunOnStartupRequest request)
    {
        var info = _registry.Get(serviceKey);
        if (info == null)
        {
            return NotFound(ApiResponse.NotFound("Schedule"));
        }

        _registry.SetRunOnStartup(info.Key, request.RunOnStartup);
        await _registry.BroadcastSchedulesAsync();
        return NoContent();
    }

    /// <summary>
    /// Updates how the service surfaces its run notifications.
    /// </summary>
    [HttpPut("{serviceKey}/notificationMode")]
    [Authorize(Policy = "AccountHolder")]
    public async Task<ActionResult> SetNotificationModeAsync(string serviceKey, [FromBody] NotificationMode mode)
    {
        var info = _registry.Get(serviceKey);
        if (info == null)
        {
            return NotFound(ApiResponse.NotFound("Schedule"));
        }

        // A service that does not surface run notifications has no generic notification mode to set.
        // Persisting one would be dead state, and scheduledPrefill (whose mode is per-platform, so it
        // never opts in here) must be rejected rather than silently no-op'd.
        if (!info.SupportsNotifications)
        {
            return Conflict(ApiResponse.Conflict("This schedule does not support run notifications."));
        }

        _registry.SetNotificationMode(info.Key, mode);
        await _registry.BroadcastSchedulesAsync();
        return NoContent();
    }

    /// <summary>
    /// Updates how the service's run notifications render in the notification bar.
    /// </summary>
    /// <remarks>
    /// Full card vs a condensed status line. Unlike notification mode this is pure UI display
    /// state that no service behavior reads, so it carries no SupportsNotifications-style
    /// capability gate - every known service key is accepted, including scheduledPrefill (whose
    /// notification MODE is per-platform and therefore rejected above, but whose display mode is
    /// card-level).
    /// </remarks>
    [HttpPut("{serviceKey}/notificationDisplayMode")]
    [Authorize(Policy = "AccountHolder")]
    public async Task<ActionResult> SetNotificationDisplayModeAsync(string serviceKey, [FromBody] NotificationDisplayMode mode)
    {
        var info = _registry.Get(serviceKey);
        if (info == null)
        {
            return NotFound(ApiResponse.NotFound("Schedule"));
        }

        _registry.SetNotificationDisplayMode(info.Key, mode);
        await _registry.BroadcastSchedulesAsync();
        return NoContent();
    }

    /// <summary>
    /// Removes the service's own display style, so its notifications follow the global default.
    /// </summary>
    [HttpDelete("{serviceKey}/notificationDisplayMode")]
    [Authorize(Policy = "AccountHolder")]
    public async Task<ActionResult> ClearNotificationDisplayModeAsync(string serviceKey)
    {
        var schedule = _registry.Get(serviceKey);
        if (schedule == null)
        {
            return NotFound(ApiResponse.NotFound("Schedule"));
        }

        _registry.ClearNotificationDisplayMode(schedule.Key);
        await _registry.BroadcastSchedulesAsync();
        return NoContent();
    }

    /// <summary>
    /// Returns how every notification without a style of its own renders.
    /// </summary>
    [HttpGet("notification-display-mode")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(GlobalNotificationDisplayMode), StatusCodes.Status200OK)]
    public ActionResult<GlobalNotificationDisplayMode> GetGlobalNotificationDisplayMode()
    {
        return Ok(new GlobalNotificationDisplayMode(_registry.GetGlobalNotificationDisplayMode()));
    }

    /// <summary>
    /// Updates how every notification without a style of its own renders.
    /// </summary>
    /// <remarks>
    /// The registry pushes the new value and re-sends the schedule list itself, so this action does
    /// not broadcast the schedules a second time.
    /// </remarks>
    [HttpPut("notification-display-mode")]
    [Authorize(Policy = "AccountHolder")]
    public async Task<ActionResult> SetGlobalNotificationDisplayModeAsync([FromBody] NotificationDisplayMode mode)
    {
        await _registry.SetGlobalNotificationDisplayModeAsync(mode);
        return NoContent();
    }

    /// <summary>
    /// Updates the scan the schedule runs on each automatic tick and on Run Now.
    /// </summary>
    /// <remarks>
    /// Game detection is the only schedule with a scan mode, so every other key is refused rather
    /// than silently no-op'd: a direct call or a stale page storing a mode under another key would
    /// write a value the user can never see or clear, behind a card that shows no dropdown.
    /// </remarks>
    [HttpPut("{serviceKey}/scanMode")]
    [Authorize(Policy = "AccountHolder")]
    public async Task<ActionResult> SetScanModeAsync(string serviceKey, [FromBody] GameDetectionScanMode mode)
    {
        var info = _registry.Get(serviceKey);
        if (info == null)
        {
            return NotFound(ApiResponse.NotFound("Schedule"));
        }

        if (!_registry.SetScanMode(info.Key, mode))
        {
            return Conflict(ApiResponse.Conflict("This schedule does not have a scan mode."));
        }

        await _registry.BroadcastSchedulesAsync();
        return NoContent();
    }

    /// <summary>
    /// Returns the live run status for a service.
    /// </summary>
    /// <remarks>
    /// Used by the notification recovery pipeline to rehydrate an in-progress card after a page
    /// refresh. It reports a run only an account holder can start or configure, so it carries the
    /// same policy as the rest of the schedule surface rather than being readable by a guest.
    /// </remarks>
    [HttpGet("{serviceKey}/run-status")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(ScheduleRunStatus), StatusCodes.Status200OK)]
    public ActionResult<ScheduleRunStatus> GetRunStatus(string serviceKey)
    {
        var status = _registry.GetRunStatus(serviceKey);
        if (status == null)
        {
            return NotFound(ApiResponse.NotFound("Schedule"));
        }

        return Ok(status);
    }

    /// <summary>
    /// Triggers an immediate run of the service, bypassing the scheduled interval.
    /// </summary>
    /// <remarks>
    /// Reports whether this call actually armed a new run or collided with one already in
    /// progress, so a repeated click can be told apart from a real start.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("{serviceKey}/run")]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    public async Task<ActionResult<OperationStartResponse>> TriggerRunAsync(string serviceKey, CancellationToken cancellationToken = default)
    {
        var info = _registry.Get(serviceKey);
        if (info == null)
        {
            return NotFound(ApiResponse.NotFound("Schedule"));
        }

        var actor = await _scheduleExecutions.ResolveActorAsync(
            HttpContext.GetUserSession()?.AccountId,
            cancellationToken);
        // The route accepts any casing, but the registry's per-key rules compare the exact key.
        var (status, skippedReason, followUpWaiting) = await _registry.TriggerRunAsync(info.Key, actor);
        if (skippedReason is not null)
        {
            // The run is retained until downloads finish; its waiting row is what the browser draws.
            return Accepted(new OperationStartResponse
            {
                Status = OperationStartStatus.Skipped,
                FollowUpWaiting = followUpWaiting,
                SkippedReason = skippedReason
            });
        }

        // Don't broadcast a schedule snapshot here. The run's status dot is driven by the service
        // loop's own ServiceExecutionStateChanged broadcasts - a START fires the moment the woken loop
        // begins the run. A snapshot at this point would capture IsRunning=false (the loop hasn't
        // started yet) and could be delivered AFTER that START, leaving the dot gray for the whole run.
        if (status.IsRunning)
        {
            // OperationId defaults to Guid.Empty when it can't be parsed (e.g. a running service the
            // tracker hasn't attached an id to yet) - the caller reads Status, not this
            // field alone, so that default is an acceptable fallback rather than an error to surface.
            _ = Guid.TryParse(status.OperationId, out var activeOperationId);
            return Accepted(new OperationStartResponse
            {
                Status = OperationStartStatus.AlreadyRunning,
                FollowUpWaiting = followUpWaiting,
                OperationId = activeOperationId
            });
        }

        return Accepted(new OperationStartResponse
        {
            Status = OperationStartStatus.Started,
            FollowUpWaiting = followUpWaiting
        });
    }

    /// <summary>
    /// Resets all service schedules to their hardcoded defaults.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("reset")]
    public async Task<ActionResult> ResetToDefaultsAsync()
    {
        _registry.ResetToDefaults();
        await _registry.PublishGlobalNotificationDisplayModeAsync();
        await _registry.BroadcastSchedulesAsync();
        return Ok();
    }

    /// <summary>
    /// Triggers an immediate run of every registered service.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("run-all")]
    [ProducesResponseType(typeof(TriggerAllResponse), StatusCodes.Status202Accepted)]
    public async Task<ActionResult<TriggerAllResponse>> TriggerAllAsync(CancellationToken cancellationToken = default)
    {
        var actor = await _scheduleExecutions.ResolveActorAsync(
            HttpContext.GetUserSession()?.AccountId,
            cancellationToken);
        var (triggeredCount, alreadyRunningCount, skippedCount, skippedReason) =
            await _registry.TriggerAllAsync(actor);
        // As with the single-service run above, each woken service loop broadcasts its own run
        // start/end. A snapshot here would capture every service as not-yet-running and could race
        // those STARTs, so don't broadcast it.
        return Accepted(new TriggerAllResponse
        {
            TriggeredCount = triggeredCount,
            AlreadyRunningCount = alreadyRunningCount,
            SkippedCount = skippedCount,
            SkippedReason = skippedReason
        });
    }
}
