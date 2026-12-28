// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Data;
using System.Globalization;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace LancacheManager.Core.Services;

public partial class CacheManagementService
{
    /// <summary>
    /// Remove all cache files for a specific game across all datasources
    /// </summary>
    public async Task<GameCacheRemovalReport> RemoveGameFromCacheAsync(
        long steamAppId,
        Func<double, string, Dictionary<string, object?>?, int, long, Task>? onProgress,
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        RequireUnambiguousKeyScheme();

        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            var planArgs = SteamRemovalPlanArgs(steamAppId);
            var aggregatedReport = await RunGameRemovalAcrossDatasourcesAsync(
                logTag: planArgs.LogTag,
                rustBinaryPath: planArgs.RustBinaryPath,
                planDescription: planArgs.BinaryDescription,
                outputPrefix: planArgs.OutputPrefix,
                progressPrefix: planArgs.ProgressPrefix,
                target: planArgs.Target,
                targetDescription: $"AppID {steamAppId}",
                rustProcessName: "game_cache_remover",
                outputReadLabel: "GameRemoval",
                removalSelection: planArgs.Selection,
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

            // A datasource whose cache step failed still holds the game's files, so the game keeps its detection row.
            if (!aggregatedReport.EntityKept)
            {
                await DeleteDetectionAfterRemovalAsync(planArgs.LogTag, () => DeleteSteamGameDetectionAsync(steamAppId));
            }

            return aggregatedReport;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private async Task DeleteSteamGameDetectionAsync(long steamAppId, DateTime? endedBeforeUtc = null)
    {
        // Remove this game from cached game detection results so page reload shows correct data.
        // Direct DbContext delete is deliberate: removal drops the detection row outright instead of the load/upsert flow GameCacheDetectionDataService owns.
        // The evicted-game recovery holds this lock from its read of the history deleted above to its save, so
        // the delete waits for a row that read is still to save.
        await GameCacheDetectionDataService.DetectionRowWriteLock.WaitAsync();
        try
        {
            await using AppDbContext dbContext = await _dbContextFactory.CreateDbContextAsync();
            // A row a later scan added stays; an evicted one names history that is gone.
            await dbContext.CachedGameDetections
                .Where(CachedGameDetection => CachedGameDetection.SteamAppId == steamAppId
                    && (endedBeforeUtc == null
                        || CachedGameDetection.IsEvicted
                        || CachedGameDetection.CreatedAtUtc < endedBeforeUtc))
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
        // Same rule the cache clear follows in CacheReconciliationService.EvictClearedSourcesAsync, scoped to one app id.
        int prefillDepotsDeleted;
        int prefillAppsDeleted;
        await using (AppDbContext retryContext = await _dbContextFactory.CreateDbContextAsync())
        {
            IExecutionStrategy execution = retryContext.Database.CreateExecutionStrategy();
            (prefillDepotsDeleted, prefillAppsDeleted) = await execution.ExecuteAsync(async () =>
            {
                await using AppDbContext transactionContext = await _dbContextFactory.CreateDbContextAsync();
                bool relational = transactionContext.Database.IsRelational();
                await using IDbContextTransaction? transaction = relational
                    ? await transactionContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted)
                    : null;
                if (relational)
                {
                    long cacheLock = PrefillCacheService.SteamAppLockKey(steamAppId);
                    await transactionContext.Database.TakeAdvisoryLockAsync(
                        $"SELECT pg_advisory_xact_lock({cacheLock})",
                        default);
                }

                int depotsDeleted = await transactionContext.PrefillCachedDepots
                    .Where(depot => depot.AppId == steamAppId
                        && (endedBeforeUtc == null || depot.CachedAtUtc < endedBeforeUtc))
                    .ExecuteDeleteAsync();
                string appId = steamAppId.ToString(CultureInfo.InvariantCulture);
                int appsDeleted = await transactionContext.PrefillCachedApps
                    .Where(a => a.Platform == PrefillPlatform.Steam && a.AppId == appId
                        && (endedBeforeUtc == null || a.CachedAtUtc < endedBeforeUtc))
                    .ExecuteDeleteAsync();
                if (transaction != null)
                {
                    await transaction.CommitAsync();
                }

                return (depotsDeleted, appsDeleted);
            });
        }

        if (prefillDepotsDeleted + prefillAppsDeleted > 0)
        {
            _logger.LogInformation("[GameRemoval] Removed {Count} prefill cached-depot rows for AppID: {AppId}", prefillDepotsDeleted, steamAppId);
            await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
        }
    }
}
