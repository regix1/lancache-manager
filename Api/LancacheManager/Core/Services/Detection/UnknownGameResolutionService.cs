// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services;

public sealed class UnknownGameResolutionService
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ILogger<UnknownGameResolutionService> _logger;

    private static readonly Dictionary<long, (int FailureCount, DateTime? BlacklistedUntil)>
        _unresolvedDepotTracker = new();

    private static readonly object _unresolvedDepotTrackerLock = new();
    private const int MaxResolutionAttempts = 3;
    private static readonly TimeSpan _blacklistDuration = TimeSpan.FromHours(48);

    public UnknownGameResolutionService(
        IDbContextFactory<AppDbContext> dbContextFactory,
        ILogger<UnknownGameResolutionService> logger)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
    }

    /// <summary>
    /// Puts names to the games already in the cache that detection could not identify.
    /// </summary>
    /// <returns>
    /// How many unknown games were resolved. Zero both when there was nothing to resolve and when
    /// the pass failed part-way; anything already resolved before the failure stays resolved, and
    /// the next detection run picks up the rest. Cancellation is not folded in here - it
    /// propagates.
    /// </returns>
    public async Task<int> ResolveUnknownGamesAsync(CancellationToken cancellationToken = default)
    {
        // Resolving rewrites a row's SteamAppId to the owning app, so it can pair with a row another
        // detection writer inserts for that app; the shared lock keeps those passes apart.
        await GameCacheDetectionDataService.DetectionRowWriteLock.WaitAsync(cancellationToken);
        try
        {
            await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

            var unknownGames = await GetUnknownGamesCachedAsync(dbContext, cancellationToken);
            if (unknownGames.Count == 0)
            {
                return 0;
            }

            List<long> storedDepotIds = unknownGames.Select(g => g.SteamAppId).ToList();
            List<SteamDepotMapping> depotMappingRows = await dbContext.SteamDepotMappings
                .Where(m => storedDepotIds.Contains(m.DepotId) && m.IsOwner)
                .AsNoTracking()
                .ToListAsync(cancellationToken);
            // A depot can carry more than one owner row (prefill used to claim shared and DLC
            // depots), so the winner is picked per depot instead of keyed directly.
            Dictionary<long, SteamDepotMapping> depotMappingsDict = depotMappingRows
                .GroupBy(m => m.DepotId)
                .ToDictionary(group => group.Key, SteamDepotMapping.SelectOwner);

            var now = DateTime.UtcNow;
            var blacklistedCount = 0;
            Dictionary<long, (int FailureCount, DateTime? BlacklistedUntil)> unresolvedDepotTrackerSnapshot;
            lock (_unresolvedDepotTrackerLock)
            {
                unresolvedDepotTrackerSnapshot = new(_unresolvedDepotTracker);
            }

            var expiredBlacklistedDepotIds = new List<long>();
            unknownGames = unknownGames.Where(g =>
            {
                if (unresolvedDepotTrackerSnapshot.TryGetValue(g.SteamAppId, out var tracker))
                {
                    // An owner row that arrived since the last failed try names the depot now.
                    if (tracker.BlacklistedUntil.HasValue && tracker.BlacklistedUntil.Value > now
                        && !depotMappingsDict.ContainsKey(g.SteamAppId))
                    {
                        blacklistedCount++;
                        return false;
                    }

                    if (tracker.BlacklistedUntil.HasValue)
                    {
                        expiredBlacklistedDepotIds.Add(g.SteamAppId);
                    }
                }

                return true;
            }).ToList();

            if (expiredBlacklistedDepotIds.Count > 0)
            {
                lock (_unresolvedDepotTrackerLock)
                {
                    foreach (var depotId in expiredBlacklistedDepotIds)
                    {
                        _unresolvedDepotTracker.Remove(depotId);
                    }
                }
            }

            if (unknownGames.Count == 0)
            {
                if (blacklistedCount > 0)
                {
                    _logger.LogDebug(
                        "[GameDetection] {Count} unknown depot(s) are blacklisted, skipping resolution",
                        blacklistedCount);
                }

                return 0;
            }

            _logger.LogInformation(
                "[GameDetection] Found {Count} unknown games in cache, attempting to resolve{Blacklisted}",
                unknownGames.Count,
                blacklistedCount > 0 ? $" ({blacklistedCount} blacklisted, skipped)" : "");

            var unknownDepotIds = unknownGames.Select(g => g.SteamAppId).ToList();
            var unknownDepotIdSet = unknownDepotIds.ToHashSet();

            var downloadsLookup = await dbContext.Downloads
                .Where(d => d.GameName != null && d.SteamAppId != null && d.SteamAppId > 0 && d.DepotId != null)
                .Select(d => new { d.SteamAppId, d.GameName, d.DepotId })
                .Distinct()
                .ToListAsync(cancellationToken);

            // The scanner names a depot by its owner row, so a download that carries another app does not.
            var depotToGameFromDownloads = downloadsLookup
                .Where(d => d.DepotId.HasValue && unknownDepotIdSet.Contains(d.DepotId.Value)
                    && (!depotMappingsDict.TryGetValue(d.DepotId.Value, out SteamDepotMapping? owner) || owner.AppId == d.SteamAppId))
                .GroupBy(d => d.DepotId!.Value)
                .ToDictionary(g => g.Key, g => g.First());

            if (depotToGameFromDownloads.Count > 0)
            {
                _logger.LogInformation(
                    "[GameDetection] Downloads table pre-lookup found {Count} depot(s) with resolved names",
                    depotToGameFromDownloads.Count);
            }

            var resolvedAppIds = depotToGameFromDownloads.Values
                .Select(d => d.SteamAppId!.Value)
                .Concat(depotMappingsDict.Values.Select(m => m.AppId))
                .Distinct()
                .ToList();

            var existingGamesByAppId = resolvedAppIds.Count == 0
                ? new Dictionary<long, CachedGameDetection>()
                : GameCacheDetectionDataService.KeepOneRowPerKey(
                    dbContext,
                    // An unknown depot's SteamAppId is its depot number, not an app id, so it is
                    // never a merge target for an app with the same number.
                    await dbContext.CachedGameDetections
                        .Where(g => resolvedAppIds.Contains(g.SteamAppId) && !g.IsUnresolvedDepot)
                        .ToListAsync(cancellationToken),
                    g => g.SteamAppId);

            var resolvedCount = 0;
            var newlyFailedDepots = new List<long>();
            var entriesToRemove = new List<CachedGameDetection>();
            var pendingAppIdAssignments = new Dictionary<long, CachedGameDetection>();

            foreach (var unknownGame in unknownGames)
            {
                var depotId = unknownGame.SteamAppId;

                if (depotToGameFromDownloads.TryGetValue(depotId, out var downloadsMatch))
                {
                    var resolvedAppId = downloadsMatch.SteamAppId!.Value;
                    var resolvedName = downloadsMatch.GameName!;

                    _logger.LogInformation(
                        "[GameDetection] Resolved depot {DepotId} -> {AppId} ({Name}) via Downloads table",
                        depotId,
                        resolvedAppId,
                        resolvedName);

                    if (pendingAppIdAssignments.TryGetValue(resolvedAppId, out var pendingGame))
                    {
                        MergeUnknownGameIntoTarget(pendingGame, unknownGame);
                        entriesToRemove.Add(unknownGame);
                        _logger.LogInformation(
                            "[GameDetection] Merged depot {DepotId} into pending game {AppId} ({Name}) via Downloads table",
                            depotId,
                            resolvedAppId,
                            resolvedName);
                        resolvedCount++;
                        continue;
                    }

                    existingGamesByAppId.TryGetValue(resolvedAppId, out var existingGame);
                    if (existingGame != null && existingGame.Id != unknownGame.Id)
                    {
                        MergeUnknownGameIntoTarget(existingGame, unknownGame);
                        entriesToRemove.Add(unknownGame);
                        pendingAppIdAssignments[resolvedAppId] = existingGame;
                        _logger.LogInformation(
                            "[GameDetection] Merged depot {DepotId} into existing game {AppId} ({Name}) via Downloads table",
                            depotId,
                            resolvedAppId,
                            resolvedName);
                    }
                    else
                    {
                        unknownGame.GameName = resolvedName;
                        unknownGame.SteamAppId = resolvedAppId;
                        unknownGame.IsUnresolvedDepot = false;
                        pendingAppIdAssignments[resolvedAppId] = unknownGame;
                    }

                    resolvedCount++;
                    continue;
                }

                depotMappingsDict.TryGetValue(depotId, out var depotMapping);
                if (depotMapping != null)
                {
                    var resolvedAppId = depotMapping.AppId;
                    // Same order as the scanner's own query, so both store one name for the game.
                    string resolvedName = depotMapping.AppName ?? depotMapping.DepotName ?? $"App {resolvedAppId}";

                    _logger.LogInformation(
                        "[GameDetection] Resolved depot {DepotId} -> {AppId} ({Name}) via SteamDepotMappings",
                        depotId,
                        resolvedAppId,
                        resolvedName);

                    if (pendingAppIdAssignments.TryGetValue(resolvedAppId, out var pendingGame))
                    {
                        MergeUnknownGameIntoTarget(pendingGame, unknownGame);
                        entriesToRemove.Add(unknownGame);
                        resolvedCount++;
                        continue;
                    }

                    existingGamesByAppId.TryGetValue(resolvedAppId, out var existingGame);
                    if (existingGame != null && existingGame.Id != unknownGame.Id)
                    {
                        MergeUnknownGameIntoTarget(existingGame, unknownGame);
                        entriesToRemove.Add(unknownGame);
                        pendingAppIdAssignments[resolvedAppId] = existingGame;
                    }
                    else
                    {
                        unknownGame.GameName = resolvedName;
                        unknownGame.SteamAppId = resolvedAppId;
                        unknownGame.IsUnresolvedDepot = false;
                        pendingAppIdAssignments[resolvedAppId] = unknownGame;
                    }

                    resolvedCount++;
                    continue;
                }

                newlyFailedDepots.Add(depotId);
            }

            if (entriesToRemove.Count > 0)
            {
                dbContext.CachedGameDetections.RemoveRange(entriesToRemove);
                _logger.LogInformation(
                    "[GameDetection] Removed {Count} duplicate entries after merging",
                    entriesToRemove.Count);
            }

            if (resolvedCount > 0)
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                _logger.LogInformation(
                    "[GameDetection] Resolved {Count} unknown games in cache",
                    resolvedCount);

                var resolvedDepotIds = unknownDepotIds.Except(newlyFailedDepots).ToList();
                lock (_unresolvedDepotTrackerLock)
                {
                    foreach (var depotId in resolvedDepotIds)
                    {
                        _unresolvedDepotTracker.Remove(depotId);
                    }
                }
            }

            if (newlyFailedDepots.Count > 0)
            {
                var blacklisted = new List<long>();
                var retrying = new List<long>();
                int? retryAttempt = null;

                lock (_unresolvedDepotTrackerLock)
                {
                    foreach (var depotId in newlyFailedDepots)
                    {
                        var current = _unresolvedDepotTracker.GetValueOrDefault(depotId);
                        var newCount = current.FailureCount + 1;

                        if (newCount >= MaxResolutionAttempts)
                        {
                            _unresolvedDepotTracker[depotId] =
                                (newCount, DateTime.UtcNow + _blacklistDuration);
                            blacklisted.Add(depotId);
                            continue;
                        }

                        _unresolvedDepotTracker[depotId] = (newCount, null);
                        retrying.Add(depotId);
                        retryAttempt ??= newCount;
                    }
                }

                if (retrying.Count > 0)
                {
                    _logger.LogInformation(
                        "[GameDetection] Could not resolve {Count} depot(s), will retry (attempt {Attempts}/{Max}): {DepotIds}",
                        retrying.Count,
                        retryAttempt ?? 1,
                        MaxResolutionAttempts,
                        string.Join(", ", retrying));
                }

                if (blacklisted.Count > 0)
                {
                    _logger.LogInformation(
                        "[GameDetection] Blacklisted {Count} depot(s) for {Hours}h after {Max} failed attempts: {DepotIds}",
                        blacklisted.Count,
                        _blacklistDuration.TotalHours,
                        MaxResolutionAttempts,
                        string.Join(", ", blacklisted));
                }
            }

            return resolvedCount;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[GameDetection] Failed to resolve unknown games in cache");
            return 0;
        }
        finally
        {
            GameCacheDetectionDataService.DetectionRowWriteLock.Release();
        }
    }

    private static async Task<List<CachedGameDetection>> GetUnknownGamesCachedAsync(
        AppDbContext dbContext,
        CancellationToken cancellationToken)
    {
        return await dbContext.CachedGameDetections
            .Where(g => g.IsUnresolvedDepot)
            .ToListAsync(cancellationToken);
    }

    private void MergeUnknownGameIntoTarget(CachedGameDetection target, CachedGameDetection source)
    {
        // An evicted depot's old file count is not in the cache any more.
        if (source.IsEvicted && !target.IsEvicted)
        {
            return;
        }

        // A cached depot brings an evicted game back with its own files only.
        if (target.IsEvicted && !source.IsEvicted)
        {
            target.IsEvicted = false;
            target.CacheFilesFound = 0;
            target.TotalSizeBytes = 0;
            target.DepotIdsJson = "[]";
            target.SliceSizes = null;
            target.DatasourcesJson = source.DatasourcesJson;
        }

        var targetDepots = JsonSerializer.Deserialize<List<uint>>(target.DepotIdsJson) ?? new List<uint>();
        // An unknown row's SteamAppId is its depot number. A target measured with that depot already
        // counts its files, for example when a quick scan measured the depot again.
        if (!targetDepots.Contains((uint)source.SteamAppId))
        {
            target.CacheFilesFound += source.CacheFilesFound;
            target.TotalSizeBytes += source.TotalSizeBytes;
        }

        target.SliceSizes = GameCacheInfoMergeHelper.UnionSliceSizes(target.SliceSizes, source.SliceSizes);
        target.LastDetectedUtc = target.LastDetectedUtc > source.LastDetectedUtc
            ? target.LastDetectedUtc
            : source.LastDetectedUtc;

        var sourceDepots = JsonSerializer.Deserialize<List<uint>>(source.DepotIdsJson) ?? new List<uint>();
        targetDepots.AddRange(sourceDepots);
        target.DepotIdsJson = JsonSerializer.Serialize(targetDepots.Distinct().ToList());
    }
}
