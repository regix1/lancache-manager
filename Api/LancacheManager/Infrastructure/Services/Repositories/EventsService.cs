// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Infrastructure.Services;

public class EventsService : IEventsService
{
    private readonly AppDbContext _context;
    private readonly ILogger<EventsService> _logger;
    private readonly IStateService _stateService;

    public EventsService(AppDbContext context, ILogger<EventsService> logger, IStateService stateService)
    {
        _context = context;
        _logger = logger;
        _stateService = stateService;
    }

    public async Task<List<Event>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        return (await _context.Events
            .AsNoTracking()
            .OrderByDescending(e => e.StartTimeUtc)
            .ToListAsync(cancellationToken))
            .WithUtcMarking();
    }

    public async Task<List<Event>> GetActiveEventsAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        return (await _context.Events
            .AsNoTracking()
            .Where(e => e.StartTimeUtc <= now && e.EndTimeUtc >= now)
            .OrderBy(e => e.StartTimeUtc)
            .ToListAsync(cancellationToken))
            .WithUtcMarking();
    }

    public async Task<List<Event>> GetByDateRangeAsync(DateTime startUtc, DateTime endUtc, CancellationToken cancellationToken = default)
    {
        return (await _context.Events
            .AsNoTracking()
            .Where(e =>
                (e.StartTimeUtc >= startUtc && e.StartTimeUtc <= endUtc) ||
                (e.EndTimeUtc >= startUtc && e.EndTimeUtc <= endUtc) ||
                (e.StartTimeUtc <= startUtc && e.EndTimeUtc >= endUtc))
            .OrderBy(e => e.StartTimeUtc)
            .ToListAsync(cancellationToken))
            .WithUtcMarking();
    }

    public async Task<Event?> GetByIdAsync(long id, CancellationToken cancellationToken = default)
    {
        return (await _context.Events
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == id, cancellationToken))
            ?.WithUtcMarking();
    }

    public async Task<Event> CreateAsync(Event evt, CancellationToken cancellationToken = default)
    {
        evt.CreatedAtUtc = DateTimeExtensions.StoredNow();
        _context.Events.Add(evt);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created event: {Name} (ID: {Id})", evt.Name, evt.Id);
        return evt.WithUtcMarking();
    }

    public async Task<Event> UpdateAsync(Event evt, CancellationToken cancellationToken = default)
    {
        var existing = await _context.Events.FindAsync(new object[] { evt.Id }, cancellationToken);
        if (existing == null)
        {
            throw new NotFoundException($"Event with ID {evt.Id}")
            {
                StageKey = "errors.events.notFound",
                Context = new Dictionary<string, object?> { ["id"] = evt.Id }
            };
        }

        existing.Name = evt.Name;
        existing.Description = evt.Description;
        existing.StartTimeUtc = evt.StartTimeUtc;
        existing.EndTimeUtc = evt.EndTimeUtc;
        existing.ColorIndex = evt.ColorIndex;
        existing.UpdatedAtUtc = DateTimeExtensions.StoredNow();

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Updated event: {Name} (ID: {Id})", existing.Name, existing.Id);
        return existing.WithUtcMarking();
    }

    public async Task DeleteAsync(Event entity, CancellationToken cancellationToken = default)
    {
        Event? evt = await _context.Events.FindAsync(new object[] { entity.Id }, cancellationToken);
        if (evt == null)
        {
            throw new NotFoundException("Event");
        }

        _context.Events.Remove(evt);
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request deleted the row between FindAsync and SaveChangesAsync.
            throw new NotFoundException("Event");
        }

        _logger.LogInformation("Deleted event: {Name} (ID: {Id})", evt.Name, evt.Id);
    }

    public async Task<List<Download>> GetEventDownloadsAsync(long eventId, CancellationToken cancellationToken = default)
    {
        var evt = await _context.Events
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == eventId, cancellationToken);

        if (evt == null)
        {
            return new List<Download>();
        }

        var hiddenPrefillRules = _stateService.GetHiddenPrefillRules();
        var downloads = await _context.Downloads
            .AsNoTracking()
            .ApplyEventFilter([eventId], _context.Events)
            .ApplyClientFilters(_stateService.GetHiddenClientIps(), [], hiddenPrefillRules)
            .ApplyEvictedFilter(_stateService.GetEvictedDataMode())
            .OrderByDescending(d => d.StartTimeUtc)
            .ToListAsync(cancellationToken);

        return downloads.WithUtcMarking();
    }
}
