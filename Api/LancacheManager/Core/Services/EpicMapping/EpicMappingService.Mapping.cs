// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Controllers;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services.EpicMapping;

public partial class EpicMappingService
{
    private UnmatchedResolveScan? _lastUnmatchedScan;

    /// <summary>
    /// Resolve Epic downloads that don't have game names yet.
    /// Matches download URLs against stored EpicCdnPatterns.
    /// Called after log processing to identify Epic game downloads.
    /// </summary>
    public async Task<int> ResolveDownloadsAsync(CancellationToken cancellationToken = default)
    {
        using var db = _dbContextFactory.CreateDbContext();
        const string epicServicePattern = "%epic%";

        // Service names are normalized to lowercase during log processing, so a lowercase LIKE
        // pattern preserves the intended matching while staying SQL-translatable.
        // Empty counts as unresolved, not as resolved. A download stamped with an empty id by an
        // older pattern row is not an Epic identity to GamesOnDiskCalculator.GetDownloadGameKey,
        // so a null-only test would leave it permanently stuck: never re-resolved here, yet still
        // treated as Epic by the layers that test the column against null.
        // A row that kept its app id but lost its name is a candidate too. Clearing every GameName
        // (a full Steam scan, or the mapping reset arm) left Epic rows with an id and no name, and
        // cache detection needs both columns filled to bucket the row, so re-offer them here.
        // Summarize the candidates before loading them: the log pass calls this after every run, and
        // on a cache with no Epic traffic there is never anything to name. An active download's end
        // moves on every pass, so only inactive candidates contribute an end; the final URL of a
        // session that ended is still examined once.
        var candidates = await db.Downloads
            .Where(d => EF.Functions.Like(d.Service, epicServicePattern) && (string.IsNullOrEmpty(d.EpicAppId) || d.GameName == null) && d.LastUrl != null)
            .GroupBy(d => 1)
            .Select(g => new
            {
                Count = g.Count(),
                InactiveCount = g.Sum(d => d.IsActive ? 0 : 1),
                MaxId = g.Max(d => d.Id),
                IdSum = g.Sum(d => d.Id),
                MaxInactiveEnd = g.Max(d => d.IsActive ? (DateTime?)null : d.EndTimeUtc)
            })
            .SingleOrDefaultAsync(cancellationToken);

        var unresolvedCount = candidates?.Count ?? 0;

        if (unresolvedCount == 0)
        {
            _logger.LogInformation("No unresolved Epic downloads to match against CDN patterns");
            return 0;
        }

        var catalog = await db.EpicCdnPatterns
            .CountAsync(p => !string.IsNullOrEmpty(p.AppId), cancellationToken);
        var catalogSeenUtc = await db.EpicCdnPatterns
            .Where(p => !string.IsNullOrEmpty(p.AppId))
            .MaxAsync(p => (DateTime?)p.LastSeenAtUtc, cancellationToken);
        var scan = new UnmatchedResolveScan(
            unresolvedCount,
            candidates!.InactiveCount,
            candidates.MaxId,
            candidates.IdSum,
            candidates.MaxInactiveEnd,
            catalog,
            catalogSeenUtc);
        if (_lastUnmatchedScan == scan)
        {
            _logger.LogDebug("Epic resolver skipped an unchanged unmatched scan");
            return 0;
        }

        // Seed well-known non-game patterns (Epic Games Launcher etc.) so launcher chunks
        // get labeled instead of falling through as Unknown. Idempotent.
        await EnsureWellKnownPatternsAsync(cancellationToken);

        var unresolvedDownloads = await db.Downloads
            .Where(d => EF.Functions.Like(d.Service, epicServicePattern) && (string.IsNullOrEmpty(d.EpicAppId) || d.GameName == null) && d.LastUrl != null)
            .ToListAsync(cancellationToken);

        if (unresolvedDownloads.Count == 0)
        {
            // A concurrent ingest pass can stamp the last candidate between the count and this load.
            return 0;
        }

        // An id without a name is counted as unresolved below, so keep it out of this number or the
        // two buckets in the same log line describe the same rows.
        var alreadyMapped = await db.Downloads
            .CountAsync(d => EF.Functions.Like(d.Service, epicServicePattern) && !string.IsNullOrEmpty(d.EpicAppId) && d.GameName != null, cancellationToken);
        var nullUrls = await db.Downloads
            .CountAsync(d => EF.Functions.Like(d.Service, epicServicePattern) && d.LastUrl == null, cancellationToken);

        _logger.LogInformation(
            "Epic downloads diagnostic: AlreadyMapped={Mapped}, NullUrl={NullUrl}, Unresolved={Unresolved}",
            alreadyMapped, nullUrls, unresolvedDownloads.Count);

        var sampleService = unresolvedDownloads.FirstOrDefault()?.Service;
        var sampleUrl = unresolvedDownloads.FirstOrDefault()?.LastUrl;
        if (sampleService != null)
            _logger.LogInformation("Sample Epic service name: '{Service}'", sampleService);
        if (sampleUrl != null)
            _logger.LogInformation("Sample Epic download URL: '{Url}'", sampleUrl);

        // Sort patterns by ChunkBaseUrl length descending so the longest (most specific) pattern matches first.
        // Patterns stored before MergeCdnPatternsAsync rejected empty app ids are excluded: matching one
        // stamps its empty AppId onto the download, which no layer agrees how to bucket.
        var patterns = await db.EpicCdnPatterns
            .Where(p => !string.IsNullOrEmpty(p.AppId))
            .OrderByDescending(p => p.ChunkBaseUrl.Length)
            .ToListAsync(cancellationToken);
        scan = scan with
        {
            Catalog = patterns.Count,
            CatalogSeenUtc = patterns.Count == 0
                ? null
                : patterns.Max(p => (DateTime?)p.LastSeenAtUtc)
        };
        if (patterns.Count == 0)
        {
            _lastUnmatchedScan = scan;
            _logger.LogWarning(
                "No Epic CDN patterns available for resolution. {Count} unresolved downloads exist but cannot be matched. " +
                "Log in with Epic in the Integrations section to collect CDN patterns.",
                unresolvedDownloads.Count);
            return 0;
        }

        var samplePattern = patterns.FirstOrDefault();
        if (samplePattern != null)
            _logger.LogInformation("Sample CDN pattern: ChunkBaseUrl='{Url}', AppId='{AppId}'",
                samplePattern.ChunkBaseUrl, samplePattern.AppId);

        Dictionary<string, EpicGameMapping> gameMappings = await db.EpicGameMappings.ToDictionaryAsync(m => m.AppId, cancellationToken);

        _logger.LogDebug("Loaded {PatternCount} CDN patterns and {MappingCount} game mappings for resolution", patterns.Count, gameMappings.Count);

        var resolvedCount = 0;
        var unmatchedSampleLogged = false;
        foreach (var download in unresolvedDownloads)
        {
            if (string.IsNullOrEmpty(download.LastUrl)) continue;

            var matchingPattern = patterns.FirstOrDefault(p =>
                download.LastUrl.Contains(p.ChunkBaseUrl.TrimEnd('/')));

            if (matchingPattern != null)
            {
                download.EpicAppId = matchingPattern.AppId;
                download.GameName = matchingPattern.Name;

                if (gameMappings.TryGetValue(matchingPattern.AppId, out var gameMapping))
                {
                    download.GameName = gameMapping.Name;
                }

                _logger.LogTrace("Resolved Epic download to game: {GameName} (AppId: {AppId})", download.GameName, matchingPattern.AppId);
                resolvedCount++;
            }
            else if (!unmatchedSampleLogged)
            {
                _logger.LogWarning("No CDN pattern matched download URL: '{Url}'", download.LastUrl);
                unmatchedSampleLogged = true;
            }
        }

        if (resolvedCount > 0)
        {
            // The picture list leaves out an Epic game nobody downloaded here, so an open page has to
            // read it again when a game whose picture is already stored gets its first download.
            List<string> namedAppIds = unresolvedDownloads
                .Where(download => !string.IsNullOrEmpty(download.EpicAppId))
                .Select(download => download.EpicAppId!.ToLowerInvariant())
                .Distinct()
                .ToList();
            bool picturesToList = await db.GameImages.AnyAsync(
                image => image.Service == "epicgames"
                    && namedAppIds.Contains(image.AppId.ToLower())
                    && !db.Downloads
                        .Where(download => download.EpicAppId != null)
                        .Select(download => download.EpicAppId!.ToLower())
                        .Contains(image.AppId.ToLower()),
                cancellationToken);

            while (true)
            {
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                    break;
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    // The one-time download-history merge can delete a loaded row in the background.
                    // That row stays deleted and the rest are saved again; every retry has at least
                    // one fewer tracked row.
                    foreach (var entry in ex.Entries)
                    {
                        entry.State = EntityState.Detached;
                    }

                    resolvedCount -= ex.Entries.Count;
                    _logger.LogInformation(
                        "Epic resolve: {Count} download(s) were merged or removed before the save; saving the rest",
                        ex.Entries.Count);
                }
            }

            _lastUnmatchedScan = null;
            _logger.LogInformation("Resolved {Count}/{Total} Epic downloads to game names",
                resolvedCount, unresolvedDownloads.Count);

            // Notify frontend to refresh downloads so resolved game names appear in the UI
            await _notifications.NotifyAllAsync(SignalREvents.DownloadsRefresh, new SignalRNotifications.HistoryRefresh());
            await _notifications.NotifyAllAsync(SignalREvents.DownloadHistoryChanged);
            if (picturesToList)
            {
                GameImagesController.IncrementCacheGeneration();
                await _notifications.NotifyAllAsync(SignalREvents.GameImagesUpdated, new
                {
                    cacheGeneration = GameImagesController.CacheGeneration
                });
            }
        }
        else
        {
            _lastUnmatchedScan = scan;
            _logger.LogWarning(
                "0 of {Count} unresolved Epic downloads matched any of {PatternCount} CDN patterns. " +
                "URL format may not match stored patterns.",
                unresolvedDownloads.Count, patterns.Count);
        }

        return resolvedCount;
    }
}
