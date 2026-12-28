// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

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
        Func<double, string, Dictionary<string, object?>?, int, long, Task>? onProgress,
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        RequireUnambiguousKeyScheme();

        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
            var appIds = await PrefillCacheService.MatchingCachedApps(dbContext,
                dbContext.Downloads.Where(d => d.Service == "epicgames" && d.EpicAppId == epicAppId))
                .Select(a => a.Id).ToListAsync(cancellationToken);
            var planArgs = EpicRemovalPlanArgs(gameName, epicAppId);
            var aggregatedReport = await RunGameRemovalAcrossDatasourcesAsync(
                logTag: planArgs.LogTag,
                rustBinaryPath: planArgs.RustBinaryPath,
                planDescription: planArgs.BinaryDescription,
                outputPrefix: planArgs.OutputPrefix,
                progressPrefix: planArgs.ProgressPrefix,
                target: planArgs.Target,
                targetDescription: $"Epic game '{gameName}'",
                rustProcessName: "cache_epic_remove",
                outputReadLabel: "EpicGameRemoval",
                removalSelection: planArgs.Selection,
                aggregatedReport: new GameCacheRemovalReport { SteamAppId = 0, GameName = gameName },
                cancellationToken: cancellationToken,
                onProgress: onProgress,
                operationId: operationId);

            // Remove this Epic game from cached detection results so page reload shows correct data.
            // Epic detection rows carry EpicAppId; removal is keyed by it (mirrors the Rust
            // cache_epic_remove selection). Mirrors the Steam/named detection-row cleanup; without it
            // the Epic detection row only got pruned later by the Epic mapping loop's full re-detection.
            // A datasource whose cache step failed still holds the game's files, so the game keeps its detection row.
            if (!aggregatedReport.EntityKept)
            {
                await DeleteDetectionAfterRemovalAsync(planArgs.LogTag, () => DeleteEpicGameDetectionAsync(epicAppId, appIds));
            }

            return aggregatedReport;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private async Task DeleteEpicGameDetectionAsync(
        string epicAppId,
        IReadOnlyCollection<long>? matchedAppIds = null,
        DateTime? endedBeforeUtc = null)
    {
        await _gameCacheDetectionService.RemoveEpicGameFromCacheAsync(epicAppId, endedBeforeUtc);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
        var removedApps = matchedAppIds is not null
            ? await dbContext.PrefillCachedApps
                .Where(a => a.Platform == PrefillPlatform.Epic && matchedAppIds.Contains(a.Id))
                .ExecuteDeleteAsync()
            : await dbContext.PrefillCachedApps
                .Where(a => a.Platform == PrefillPlatform.Epic && a.AppId == epicAppId && a.CachedAtUtc < endedBeforeUtc)
                .ExecuteDeleteAsync();
        if (removedApps > 0)
        {
            await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
        }
    }
}
