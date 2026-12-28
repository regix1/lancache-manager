// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Controllers.Base;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Controllers;

/// <summary>
/// RESTful controller for event management
/// Handles CRUD operations for events
/// </summary>
[ApiController]
[Route("api/events")]
[Authorize]
public class EventsController : CrudControllerBase<Event, Event, CreateEventRequest, UpdateEventRequest, long>
{
    private readonly IEventsService _eventsService;

    // Held from the stamp check to the write it guards, so two saves started from the same copy
    // cannot both pass the check; the second reads the stamp the first wrote and is turned down.
    // Delete takes it too, so it cannot land between the read and the write of a save.
    // Hooks start their pushes without waiting for them under this lock.
    private static readonly SemaphoreSlim _stampedWriteLock = new(1, 1);

    protected override string ResourceName => "Event";

    public EventsController(
        IEventsService eventsService,
        ISignalRNotificationService notifications,
        ILogger<EventsController> logger)
        : base(eventsService, notifications, logger)
    {
        _eventsService = eventsService;
    }

    // ===== Abstract Method Implementations =====

    protected override Event ToDto(Event entity) => entity;

    protected override Event FromCreateRequest(CreateEventRequest request)
    {
        var startUtc = request.StartTime.FromUnixSeconds();
        var endUtc = request.EndTime.FromUnixSeconds();

        return new Event
        {
            Name = request.Name,
            Description = request.Description,
            StartTimeUtc = startUtc,
            EndTimeUtc = endUtc,
            ColorIndex = Math.Clamp(request.ColorIndex ?? 1, 1, 8)
        };
    }

    protected override void ApplyUpdate(Event entity, UpdateEventRequest request)
    {
        var startUtc = request.StartTime.FromUnixSeconds();
        var endUtc = request.EndTime.FromUnixSeconds();

        entity.Name = request.Name;
        entity.Description = request.Description;
        entity.StartTimeUtc = startUtc;
        entity.EndTimeUtc = endUtc;
        entity.ColorIndex = Math.Clamp(request.ColorIndex ?? entity.ColorIndex, 1, 8);
    }

    protected override Task ValidateCreateAsync(CreateEventRequest request)
        => Task.CompletedTask;

    protected override Task ValidateUpdateAsync(long id, UpdateEventRequest request, Event existingEntity)
        => Task.CompletedTask;

    // ===== SignalR Notifications =====

    protected override Task OnCreatedAsync(Event entity, Event dto)
    {
        PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.EventCreated, dto));
        return Task.CompletedTask;
    }

    protected override Task OnUpdatedAsync(Event entity, Event dto)
    {
        PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.EventUpdated, dto));
        return Task.CompletedTask;
    }

    protected override Task OnDeletedAsync(long id)
    {
        PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.EventDeleted, id));
        return Task.CompletedTask;
    }

    // ===== CRUD Endpoints =====

    /// <summary>
    /// Get all events
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(List<Event>), StatusCodes.Status200OK)]
    public override Task<IActionResult> GetAllAsync(CancellationToken cancellationToken = default)
        => base.GetAllAsync(cancellationToken);

    /// <summary>
    /// Get currently active events
    /// </summary>
    [HttpGet("active")]
    [ProducesResponseType(typeof(List<Event>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<Event>>> GetActiveAsync(CancellationToken cancellationToken = default)
    {
        List<Event> events = await _eventsService.GetActiveEventsAsync(cancellationToken);
        return Ok(events);
    }

    /// <summary>
    /// Get events for calendar view (by date range)
    /// </summary>
    [HttpGet("calendar")]
    [ProducesResponseType(typeof(List<Event>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<Event>>> GetCalendarEventsAsync(
        [FromQuery] long start,
        [FromQuery] long end,
        CancellationToken cancellationToken = default)
    {
        DateTime startUtc = start.FromUnixSeconds();
        DateTime endUtc = end.FromUnixSeconds();

        List<Event> events = await _eventsService.GetByDateRangeAsync(startUtc, endUtc, cancellationToken);
        return Ok(events);
    }

    /// <summary>
    /// Get a single event by ID
    /// </summary>
    [HttpGet("{id:long}")]
    [ProducesResponseType(typeof(Event), StatusCodes.Status200OK)]
    public override Task<IActionResult> GetByIdAsync(long id, CancellationToken cancellationToken = default)
        => base.GetByIdAsync(id, cancellationToken);

    /// <summary>
    /// Create a new event
    /// </summary>
    /// <remarks>
    /// Validation is handled automatically by FluentValidation (see CreateEventRequestValidator)
    /// </remarks>
    [HttpPost]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(Event), StatusCodes.Status201Created)]
    public override Task<IActionResult> CreateAsync([FromBody] CreateEventRequest request)
        => base.CreateAsync(request);

    /// <summary>
    /// Update an existing event
    /// </summary>
    /// <remarks>
    /// Validation is handled automatically by FluentValidation (see UpdateEventRequestValidator)
    /// </remarks>
    [HttpPut("{id:long}")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(Event), StatusCodes.Status200OK)]
    public override async Task<IActionResult> UpdateAsync(long id, [FromBody] UpdateEventRequest request)
    {
        await _stampedWriteLock.WaitAsync();
        try
        {
            Event stored = await _eventsService.GetByIdOrThrowAsync(id, ResourceName);

            DateTime currentStamp = stored.UpdatedAtUtc ?? stored.CreatedAtUtc;
            if (request.ExpectedUpdatedAtUtc is { } expectedUpdatedAt
                && !currentStamp.IsUnchangedSince(expectedUpdatedAt))
            {
                return Conflict(new ChangedElsewhereResponse<Event>
                {
                    Current = ToDto(stored)
                });
            }

            return await base.UpdateAsync(id, request);
        }
        finally
        {
            _stampedWriteLock.Release();
        }
    }

    /// <summary>
    /// Delete an event
    /// </summary>
    [HttpDelete("{id:long}")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public override async Task<IActionResult> DeleteAsync(long id)
    {
        await _stampedWriteLock.WaitAsync();
        try
        {
            return await base.DeleteAsync(id);
        }
        finally
        {
            _stampedWriteLock.Release();
        }
    }

    /// <summary>
    /// Get downloads for an event
    /// </summary>
    [HttpGet("{id:long}/downloads")]
    [ProducesResponseType(typeof(List<Download>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<Download>>> GetDownloadsAsync(long id, CancellationToken cancellationToken = default)
    {
        await _eventsService.GetByIdOrThrowAsync(id, "Event", cancellationToken);

        List<Download> downloads = await _eventsService.GetEventDownloadsAsync(id, cancellationToken);
        return Ok(downloads);
    }
}
