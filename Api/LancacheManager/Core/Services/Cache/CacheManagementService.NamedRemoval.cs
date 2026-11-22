using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services;

public partial class CacheManagementService
{
    /// <summary>
    /// Remove all cache files, log entries, and database records for a named game
    /// (Blizzard/Riot/Xbox, with SteamAppId/EpicAppId both null). Its identity is Service plus the game's
    /// typed key (product code, patchline or product id); the name only labels the run.
    /// Dispatches to the per-service Rust binary (cache_{service}_remove), each a thin wrapper
    /// over the shared named-removal core, which mirrors the Epic game removal flow:
    /// 1. Deletes cache files from disk (via MD5 cache path calculation)
    /// 2. Removes matching lines from access log text files
    /// 3. Deletes LogEntry and Download records from the database
    /// </summary>
    public async Task<GameCacheRemovalReport> RemoveNamedGameFromCacheAsync(
        string service,
        string gameName,
        string gameKey,
        CancellationToken cancellationToken = default,
        Func<double, string, Dictionary<string, object?>?, int, long, Task>? onProgress = null,
        Guid? operationId = null)
    {
        RequireUnambiguousKeyScheme();

        var loweredService = service.ToLowerInvariant();

        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

            var platform = service.ToPrefillPlatform();
            var appIds = await PrefillCacheService.MatchingCachedApps(dbContext,
                dbContext.Downloads.WhereNamedGame(loweredService, gameKey))
                .Select(a => a.Id).ToListAsync(cancellationToken);
            // Rust positional args (LOCKED CONTRACT): log_dir cache_dir game_name output_json progress_json.
            // The owning service is pinned by the per-service binary (cache_{service}_remove), so it is
            // NOT passed as a positional arg - the contract matches the Epic remover.
            var rustBinaryPath = _pathResolver.GetRustNamedGameRemoverPath(service);
            var aggregatedReport = await RunGameRemovalAcrossDatasourcesAsync(
                logTag: "[NamedGameRemoval]",
                rustBinaryPath: rustBinaryPath,
                planDescription: "Named game cache remover",
                planName: "named_removal",
                target: gameName,
                targetDescription: $"named game '{service}' / '{gameName}'",
                rustProcessName: Path.GetFileNameWithoutExtension(rustBinaryPath),
                outputReadLabel: "NamedGameRemoval",
                removalSelection: new RemovalSelection(
                    Array.Empty<string>(),
                    RemovalKind.Named,
                    GameName: gameName,
                    Service: loweredService,
                    GameKey: gameKey),
                aggregatedReport: new GameCacheRemovalReport { SteamAppId = 0, GameName = gameName },
                cancellationToken: cancellationToken,
                onProgress: onProgress,
                operationId: operationId);

            // Remove this named game from cached detection results so page reload shows correct data.
            // Identity is (Service, key), with both Steam and Epic ids null. Mirrors the Steam
            // removal's detection-row cleanup; without it the (xbox/blizzard/riot) detection row
            // survives and the game keeps showing in the Game Cache Detection grid after the frontend
            // refetch (the Xbox cache-split stores Service='xbox' lowercase, matched case-insensitively).
            // A datasource that failed still holds the game's files, so the game keeps its detection row.
            if (!aggregatedReport.EntityKept)
            {
                await _gameCacheDetectionService.RemoveNamedGameFromCacheAsync(service, gameKey);

                // The record is the key's own, so a second edition sharing the title keeps its record.
                // A kept game still has files on a datasource, so its prefill record of them stays true.
                var removedApps = platform.HasValue
                    ? await dbContext.PrefillCachedApps
                        .Where(a => a.Platform == platform.Value && appIds.Contains(a.Id))
                        .ExecuteDeleteAsync(cancellationToken) : 0;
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
