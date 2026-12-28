// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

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
        Func<double, string, Dictionary<string, object?>?, int, long, Task>? onProgress,
        Guid operationId,
        CancellationToken cancellationToken = default)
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
            var planArgs = NamedRemovalPlanArgs(service, gameName, gameKey);
            var aggregatedReport = await RunGameRemovalAcrossDatasourcesAsync(
                logTag: planArgs.LogTag,
                rustBinaryPath: planArgs.RustBinaryPath,
                planDescription: planArgs.BinaryDescription,
                outputPrefix: planArgs.OutputPrefix,
                progressPrefix: planArgs.ProgressPrefix,
                target: planArgs.Target,
                targetDescription: $"named game '{service}' / '{gameName}'",
                rustProcessName: Path.GetFileNameWithoutExtension(planArgs.RustBinaryPath),
                outputReadLabel: "NamedGameRemoval",
                removalSelection: planArgs.Selection,
                aggregatedReport: new GameCacheRemovalReport { SteamAppId = 0, GameName = gameName },
                cancellationToken: cancellationToken,
                onProgress: onProgress,
                operationId: operationId);

            // Remove this named game from cached detection results so page reload shows correct data.
            // Identity is (Service, key), with both Steam and Epic ids null. Mirrors the Steam
            // removal's detection-row cleanup; without it the (xbox/blizzard/riot) detection row
            // survives and the game keeps showing in the Game Cache Detection grid after the frontend
            // refetch (the Xbox cache-split stores Service='xbox' lowercase, matched case-insensitively).
            // A datasource whose cache step failed still holds the game's files, so the game keeps its detection row.
            if (!aggregatedReport.EntityKept)
            {
                await DeleteDetectionAfterRemovalAsync(planArgs.LogTag, () => DeleteNamedGameDetectionAsync(service, gameKey, appIds));
            }

            return aggregatedReport;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private async Task DeleteNamedGameDetectionAsync(
        string service,
        string gameKey,
        IReadOnlyCollection<long>? matchedAppIds = null,
        DateTime? endedBeforeUtc = null)
    {
        await _gameCacheDetectionService.RemoveNamedGameFromCacheAsync(service, gameKey, endedBeforeUtc);

        var platform = service.ToPrefillPlatform();
        if (!platform.HasValue)
        {
            return;
        }

        // The record is the key's own, so a second edition sharing the title keeps its record.
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
        var removedApps = matchedAppIds is not null
            ? await dbContext.PrefillCachedApps
                .Where(a => a.Platform == platform.Value && matchedAppIds.Contains(a.Id))
                .ExecuteDeleteAsync()
            : await dbContext.PrefillCachedApps
                .Where(a => a.Platform == platform.Value && a.AppId == gameKey && a.CachedAtUtc < endedBeforeUtc)
                .ExecuteDeleteAsync();
        if (removedApps > 0)
        {
            await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
        }
    }
}
