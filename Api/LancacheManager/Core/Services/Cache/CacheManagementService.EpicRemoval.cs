using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services;

public partial class CacheManagementService
{
    /// <summary>
    /// Remove all cache files, log entries, and database records for an Epic game (keyed by
    /// EpicAppId, matching the Rust cache_epic_remove selection; two Epic games can share a title):
    /// 1. Deletes cache files from disk (via MD5 cache path calculation)
    /// 2. Removes matching lines from access log text files
    /// 3. Deletes LogEntry and Download records from the database
    /// </summary>
    /// <param name="gameName">The game's title, for the operation's display text only.</param>
    public async Task<GameCacheRemovalReport> RemoveEpicGameFromCacheAsync(
        string gameName,
        string epicAppId,
        CancellationToken cancellationToken = default,
        Func<double, string, Dictionary<string, object?>?, int, long, Task>? onProgress = null,
        Guid? operationId = null)
    {
        RequireUnambiguousKeyScheme();

        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
            var appIds = await PrefillCacheService.MatchingCachedApps(dbContext,
                dbContext.Downloads.Where(d => d.Service == "epicgames" && d.EpicAppId == epicAppId))
                .Select(a => a.Id).ToListAsync(cancellationToken);
            var aggregatedReport = await RunGameRemovalAcrossDatasourcesAsync(
                logTag: "[EpicGameRemoval]",
                rustBinaryPath: _pathResolver.GetRustEpicRemoverPath(),
                planDescription: "Epic game cache remover",
                planName: "epic_removal",
                target: gameName,
                targetDescription: $"Epic game '{gameName}'",
                rustProcessName: "cache_epic_remove",
                outputReadLabel: "EpicGameRemoval",
                removalSelection: new RemovalSelection(
                    Array.Empty<string>(),
                    RemovalKind.Epic,
                    GameName: gameName,
                    GameKey: epicAppId),
                aggregatedReport: new GameCacheRemovalReport { SteamAppId = 0, GameName = gameName },
                cancellationToken: cancellationToken,
                onProgress: onProgress,
                operationId: operationId);

            // Remove this Epic game from cached detection results so page reload shows correct data.
            // Epic detection rows carry EpicAppId; removal is keyed by it (mirrors the Rust
            // cache_epic_remove selection). Mirrors the Steam/named detection-row cleanup; without it
            // the Epic detection row only got pruned later by the Epic mapping loop's full re-detection.
            // A datasource that failed still holds the game's files, so the game keeps its detection row.
            if (!aggregatedReport.EntityKept)
            {
                await _gameCacheDetectionService.RemoveEpicGameFromCacheAsync(epicAppId);

                // A kept game still has files on a datasource, so its prefill record of them stays true.
                var removedApps = await dbContext.PrefillCachedApps
                    .Where(a => a.Platform == PrefillPlatform.Epic && appIds.Contains(a.Id))
                    .ExecuteDeleteAsync(cancellationToken);
                if (removedApps > 0)
                {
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
