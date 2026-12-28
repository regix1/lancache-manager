// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;

namespace LancacheManager.Core.Interfaces;

public interface IEventsService : ICrudRepository<Event, long>
{
    // Entity-specific methods
    Task<List<Event>> GetActiveEventsAsync(CancellationToken cancellationToken = default);
    Task<List<Event>> GetByDateRangeAsync(DateTime startUtc, DateTime endUtc, CancellationToken cancellationToken = default);
    Task<List<Download>> GetEventDownloadsAsync(long eventId, CancellationToken cancellationToken = default);
}
