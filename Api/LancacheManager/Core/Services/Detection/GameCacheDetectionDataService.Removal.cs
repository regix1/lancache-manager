using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services;

// Each removal below deletes under DetectionRowWriteLock, the lock the evicted-game recovery holds from its read of
// the history to its save: a removal that deleted between the two would have its game saved back as evicted.
public sealed partial class GameCacheDetectionDataService
{
    public async Task RemoveGameFromCacheAsync(long steamAppId, CancellationToken cancellationToken = default)
    {
        await DetectionRowWriteLock.WaitAsync(cancellationToken);
        try
        {
            await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
            var game = await dbContext.CachedGameDetections
                .FirstOrDefaultAsync(g => g.SteamAppId == steamAppId, cancellationToken);

            if (game == null)
            {
                return;
            }

            dbContext.CachedGameDetections.Remove(game);
            await dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "[GameDetection] Removed game {AppId} ({GameName}) from cache",
                steamAppId,
                game.GameName);
        }
        finally
        {
            DetectionRowWriteLock.Release();
        }
    }

    public async Task RemoveServiceFromCacheAsync(
        string serviceName,
        CancellationToken cancellationToken = default)
    {
        await DetectionRowWriteLock.WaitAsync(cancellationToken);
        try
        {
            await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
            var normalizedServiceName = serviceName.ToLower();
            var service = await dbContext.CachedServiceDetections
                .FirstOrDefaultAsync(s => s.ServiceName.ToLower() == normalizedServiceName, cancellationToken);

            if (service == null)
            {
                return;
            }

            dbContext.CachedServiceDetections.Remove(service);
            await dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("[GameDetection] Removed service '{ServiceName}' from cache", serviceName);
        }
        finally
        {
            DetectionRowWriteLock.Release();
        }
    }

    /// <summary>
    /// Removes the cached detection rows of a named (Blizzard/Riot/Xbox) game, with both Steam and
    /// Epic ids null: the rows carrying the game's key, so a second edition sharing the title keeps
    /// its row. The named twin of
    /// <see cref="RemoveGameFromCacheAsync"/> (Steam, keyed by SteamAppId) and
    /// <see cref="RemoveServiceFromCacheAsync"/>. Service is matched case-insensitively because the
    /// Xbox cache-split stores <c>Service='xbox'</c> lowercase while callers may pass mixed case.
    /// </summary>
    public async Task RemoveNamedGameFromCacheAsync(
        string service,
        string gameKey,
        CancellationToken cancellationToken = default)
    {
        await DetectionRowWriteLock.WaitAsync(cancellationToken);
        try
        {
            await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
            var normalizedServiceName = service.ToLower();
            var rows = await dbContext.CachedGameDetections
                .Where(g => g.SteamAppId == 0
                    && g.EpicAppId == null
                    && g.Service != null
                    && g.Service.ToLower() == normalizedServiceName
                    && (g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId) == gameKey)
                .ToListAsync(cancellationToken);

            if (rows.Count == 0)
            {
                return;
            }

            dbContext.CachedGameDetections.RemoveRange(rows);
            await dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "[GameDetection] Removed named game '{Service}' / '{GameKey}' from cache ({Count} row(s))",
                service, gameKey, rows.Count);
        }
        finally
        {
            DetectionRowWriteLock.Release();
        }
    }

    /// <summary>
    /// Removes the cached detection row for an Epic game. Removal is keyed by EpicAppId, as the
    /// Rust <c>cache_epic_remove</c> selection is, because two Epic games can share a title. The Epic
    /// twin of <see cref="RemoveGameFromCacheAsync"/> (Steam) and <see cref="RemoveNamedGameFromCacheAsync"/>.
    /// </summary>
    public async Task RemoveEpicGameFromCacheAsync(
        string epicAppId,
        CancellationToken cancellationToken = default)
    {
        await DetectionRowWriteLock.WaitAsync(cancellationToken);
        try
        {
            await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
            var rows = await dbContext.CachedGameDetections
                .Where(g => g.EpicAppId == epicAppId)
                .ToListAsync(cancellationToken);

            if (rows.Count == 0)
            {
                return;
            }

            dbContext.CachedGameDetections.RemoveRange(rows);
            await dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "[GameDetection] Removed Epic game '{EpicAppId}' from cache ({Count} row(s))",
                epicAppId, rows.Count);
        }
        finally
        {
            DetectionRowWriteLock.Release();
        }
    }
}
