using LancacheManager.Models;

namespace LancacheManager.Core.Interfaces;

public interface IEventsService : ICrudRepository<Event, long>
{
    // Entity-specific methods
    Task<List<Event>> GetActiveEventsAsync(CancellationToken cancellationToken = default);
    Task<List<Event>> GetByDateRangeAsync(DateTime startUtc, DateTime endUtc, CancellationToken cancellationToken = default);
    Task<List<Download>> GetEventDownloadsAsync(long eventId, CancellationToken cancellationToken = default);
}
