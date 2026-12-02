using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services;

public partial class CacheManagementService
{
    /// <summary>
    /// Remove all cache files for a specific game across all datasources
    /// </summary>
    public async Task<GameCacheRemovalReport> RemoveGameFromCacheAsync(
        long steamAppId,
        CancellationToken cancellationToken = default,
        Func<double, string, Dictionary<string, object?>?, int, long, Task>? onProgress = null,
        Guid? operationId = null)
    {
        RequireUnambiguousKeyScheme();

        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            var aggregatedReport = await RunGameRemovalAcrossDatasourcesAsync(
                logTag: "[GameRemoval]",
                rustBinaryPath: _pathResolver.GetRustSteamRemoverPath(),
                planDescription: "Game cache remover",
                planName: "game_removal",
                target: steamAppId.ToString(),
                targetDescription: $"AppID {steamAppId}",
                rustProcessName: "game_cache_remover",
                outputReadLabel: "GameRemoval",
                removalSelection: new RemovalSelection(
                    Array.Empty<string>(),
                    RemovalKind.Steam,
                    SteamAppId: steamAppId),
                aggregatedReport: new GameCacheRemovalReport { SteamAppId = steamAppId },
                cancellationToken: cancellationToken,
                onProgress: onProgress,
                operationId: operationId,
                aggregateExtras: (aggregated, dsReport) =>
                {
                    foreach (long depotId in dsReport.DepotIds)
                    {
                        if (!aggregated.DepotIds.Contains(depotId))
                        {
                            aggregated.DepotIds.Add(depotId);
                        }
                    }
                });

            // The Rust phase is done but the operation is not: detection-entry delete,
            // disk-summary refresh, service-counts invalidation, and the nginx log reopen
            // below can take noticeably longer than the Rust run itself on a game with few
            // cache files. Surface that phase instead of leaving the notification on its
            // last Rust message.
            if (onProgress != null)
            {
                await onProgress(100.0, "signalr.gameRemove.finalizing", null, aggregatedReport.CacheFilesDeleted, (long)aggregatedReport.TotalBytesFreed);
            }

            await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
            // A datasource that failed still holds the game's files, so the game keeps its detection row.
            if (!aggregatedReport.EntityKept)
            {
                // Remove this game from cached game detection results so page reload shows correct data
                // Direct DbContext delete is deliberate: removal drops the detection row outright instead of the load/upsert flow GameCacheDetectionDataService owns.
                // The evicted-game recovery holds this lock from its read of the history deleted above to its save, so
                // the delete waits for a row that read is still to save.
                await GameCacheDetectionDataService.DetectionRowWriteLock.WaitAsync();
                try
                {
                    await dbContext.CachedGameDetections
                        .Where(CachedGameDetection => CachedGameDetection.SteamAppId == steamAppId)
                        .ExecuteDeleteAsync();
                }
                finally
                {
                    GameCacheDetectionDataService.DetectionRowWriteLock.Release();
                }
                _logger.LogInformation("[GameRemoval] Removed cached game detection entry for AppID: {AppId}", steamAppId);

                // The prefill "Cached" badges are a record of what prefill put on disk for this app, so
                // the removal that just deleted those files falsifies them. Left behind, the prefill
                // game picker keeps calling the game cached and the daemon skips it on the next run.
                // Same rule the cache clear follows in CacheClearingService, scoped to one app id.
                // A kept detection row means a cache still holds the game's files, so the prefill record of them stays true.
                var prefillDepotsDeleted = await dbContext.PrefillCachedDepots
                    .Where(depot => depot.AppId == steamAppId)
                    .ExecuteDeleteAsync();
                var appId = steamAppId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var prefillAppsDeleted = await dbContext.PrefillCachedApps
                    .Where(a => a.Platform == PrefillPlatform.Steam && a.AppId == appId).ExecuteDeleteAsync();
                if (prefillDepotsDeleted + prefillAppsDeleted > 0)
                {
                    _logger.LogInformation("[GameRemoval] Removed {Count} prefill cached-depot rows for AppID: {AppId}", prefillDepotsDeleted, steamAppId);
                    await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
                }
            }

            if (!operationId.HasValue)
            {
                await FinalizeGameRemovalAsync(cancellationToken);
            }

            return aggregatedReport;
        }
        finally
        {
            _cacheLock.Release();
        }
    }
}
