// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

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

    /// <summary>
    /// Deletes the service detection row and its platform prefill cache rows inside one transaction
    /// under <see cref="DetectionRowWriteLock"/>. When <paramref name="requireNoLoggedUrls"/> is true,
    /// locks <c>LogEntries</c> in <c>SHARE</c> mode on PostgreSQL before checking for logged URLs so
    /// concurrent log inserts cannot commit a first logged URL before the deletes commit.
    /// When <paramref name="endedBeforeUtc"/> is given, only prefill records and a detection row from
    /// before it are deleted; an evicted row always goes.
    /// </summary>
    public async Task<(bool DetectionDeleted, bool PrefillChanged)> RemoveServiceFromCacheAsync(
        string serviceName,
        bool requireNoLoggedUrls = false,
        DateTime? endedBeforeUtc = null,
        CancellationToken cancellationToken = default)
    {
        await DetectionRowWriteLock.WaitAsync(cancellationToken);
        try
        {
            await using var retryContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
            if (retryContext.Database.IsRelational())
            {
                var execution = retryContext.Database.CreateExecutionStrategy();
                return await execution.ExecuteAsync(async () =>
                {
                    await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
                    await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
                    if (requireNoLoggedUrls && dbContext.Database.IsNpgsql())
                    {
                        await dbContext.Database.ExecuteSqlRawAsync(
                            "LOCK TABLE \"LogEntries\" IN SHARE MODE",
                            cancellationToken);
                    }

                    return await ExecuteRemoveServiceFromCacheAsync(
                        dbContext,
                        serviceName,
                        requireNoLoggedUrls,
                        endedBeforeUtc,
                        isRelational: true,
                        transaction,
                        cancellationToken);
                });
            }

            return await ExecuteRemoveServiceFromCacheAsync(
                retryContext,
                serviceName,
                requireNoLoggedUrls,
                endedBeforeUtc,
                isRelational: false,
                transaction: null,
                cancellationToken);
        }
        finally
        {
            DetectionRowWriteLock.Release();
        }
    }

    private async Task<(bool DetectionDeleted, bool PrefillChanged)> ExecuteRemoveServiceFromCacheAsync(
        Infrastructure.Data.AppDbContext dbContext,
        string serviceName,
        bool requireNoLoggedUrls,
        DateTime? endedBeforeUtc,
        bool isRelational,
        IDbContextTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (requireNoLoggedUrls
            && await ServiceRemovalPathService.HasLoggedServiceUrlsAsync(dbContext, serviceName, cancellationToken))
        {
            if (transaction != null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }

            return (false, false);
        }

        var normalizedServiceName = serviceName.ToLower();
        var service = await dbContext.CachedServiceDetections
            .FirstOrDefaultAsync(s => s.ServiceName.ToLower() == normalizedServiceName, cancellationToken);

        var detectionDeleted = false;
        // A row a later scan added stays; an evicted one names history that is gone.
        if (service != null
            && (endedBeforeUtc == null || service.IsEvicted || service.CreatedAtUtc < endedBeforeUtc))
        {
            dbContext.CachedServiceDetections.Remove(service);
            await dbContext.SaveChangesAsync(cancellationToken);
            detectionDeleted = true;
        }

        var platform = serviceName.ToPrefillPlatform();
        var prefillAppsDeleted = 0;
        var prefillDepotsDeleted = 0;
        if (platform.HasValue)
        {
            IQueryable<PrefillCachedApp> cachedApps = dbContext.PrefillCachedApps
                .Where(a => a.Platform == platform.Value
                    && (endedBeforeUtc == null || a.CachedAtUtc < endedBeforeUtc));
            IQueryable<PrefillCachedDepot> cachedDepots = dbContext.PrefillCachedDepots
                .Where(depot => endedBeforeUtc == null || depot.CachedAtUtc < endedBeforeUtc);
            if (isRelational)
            {
                prefillAppsDeleted = await cachedApps.ExecuteDeleteAsync(cancellationToken);
                if (platform == PrefillPlatform.Steam)
                {
                    prefillDepotsDeleted = await cachedDepots.ExecuteDeleteAsync(cancellationToken);
                }
            }
            else
            {
                List<PrefillCachedApp> apps = await cachedApps.ToListAsync(cancellationToken);
                prefillAppsDeleted = apps.Count;
                if (apps.Count > 0)
                {
                    dbContext.PrefillCachedApps.RemoveRange(apps);
                }

                if (platform == PrefillPlatform.Steam)
                {
                    List<PrefillCachedDepot> depots = await cachedDepots.ToListAsync(cancellationToken);
                    prefillDepotsDeleted = depots.Count;
                    if (depots.Count > 0)
                    {
                        dbContext.PrefillCachedDepots.RemoveRange(depots);
                    }
                }

                if (prefillAppsDeleted + prefillDepotsDeleted > 0)
                {
                    await dbContext.SaveChangesAsync(cancellationToken);
                }
            }
        }

        if (requireNoLoggedUrls
            && await ServiceRemovalPathService.HasLoggedServiceUrlsAsync(dbContext, serviceName, cancellationToken))
        {
            if (transaction != null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }

            _logger.LogInformation(
                "[GameDetection] Kept service '{ServiceName}' because a logged URL arrived before commit",
                serviceName);
            return (false, false);
        }

        if (transaction != null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        if (detectionDeleted)
        {
            _logger.LogInformation("[GameDetection] Removed service '{ServiceName}' from cache", serviceName);
        }

        return (detectionDeleted, prefillAppsDeleted + prefillDepotsDeleted > 0);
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
        DateTime? endedBeforeUtc = null,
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
                    && (g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId) == gameKey
                    && (endedBeforeUtc == null || g.IsEvicted || g.CreatedAtUtc < endedBeforeUtc))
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
        DateTime? endedBeforeUtc = null,
        CancellationToken cancellationToken = default)
    {
        await DetectionRowWriteLock.WaitAsync(cancellationToken);
        try
        {
            await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
            var rows = await dbContext.CachedGameDetections
                .Where(g => g.EpicAppId == epicAppId
                    && (endedBeforeUtc == null || g.IsEvicted || g.CreatedAtUtc < endedBeforeUtc))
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
