// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Infrastructure.Data;

/// <summary>
/// Shared queries for Steam banner URLs on <see cref="Models.Download.GameImageUrl"/>
/// (latest row per <see cref="Models.Download.SteamAppId"/> by <see cref="Models.Download.StartTimeUtc"/>).
///
/// <b>Writers</b> that populate <c>Download.GameImageUrl</c> (source of truth for <see cref="Services.GameImageFetchService"/>):
/// <list type="bullet">
///   <item>
///     <c>SteamKit2Service.Mapping.cs</c> - 4 sites in <c>UpdateDownloadsWithDepotMappingsAsync</c>:
///     sets <c>gameInfo.HeaderImage</c> for mapped depots, or <c>null</c> for unmapped/fallback cases.
///   </item>
///   <item>
///     <c>EpicMappingService.Persistence.cs</c> - <c>RefreshEpicImageUrlsAsync</c>:
///     propagates <c>EpicGameMapping.ImageUrl</c> to downloads whose <c>GameImageUrl</c> differs.
///   </item>
///   <item>
///     <c>RustLogProcessorService.cs</c> - <c>FetchMissingEpicGameImagesAsync</c>:
///     back-fills <c>GameImageUrl</c> on Epic downloads that have <c>EpicAppId</c> but no image yet.
///   </item>
///   <item>
///     <c>DatabaseService.cs</c> - bulk clears <c>GameImageUrl</c> to <c>null</c> when purging depot mappings.
///   </item>
///   <item>
///     <c>SteamKit2Service.Pics.cs</c> - a full PICS scan clears no <c>GameImageUrl</c> first; after the new
///     mappings are saved it rewrites a download only when they name its owner, and every other download keeps its URL.
///   </item>
/// </list>
///
/// <b>Readers</b>:
/// <list type="bullet">
///   <item>
///     <see cref="Services.GameImageFetchService"/> - calls <see cref="GetLatestUrlsForSteamAppsAsync"/>
///     to discover which CDN URLs to fetch image bytes from for apps that are missing cached images.
///   </item>
/// </list>
/// </summary>
public static class DownloadGameImageUrlQueries
{
    public static async Task<Dictionary<long, string>> GetLatestUrlsForSteamAppsAsync(
        AppDbContext db,
        IReadOnlyCollection<long> steamAppIds,
        CancellationToken cancellationToken = default)
    {
        if (steamAppIds.Count == 0)
        {
            return new Dictionary<long, string>();
        }

        var rows = await db.Downloads
            .AsNoTracking()
            .Where(d => d.SteamAppId != null
                        && steamAppIds.Contains(d.SteamAppId.Value)
                        && !string.IsNullOrEmpty(d.GameImageUrl))
            .Select(d => new { d.SteamAppId, d.GameImageUrl, d.StartTimeUtc })
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(x => x.SteamAppId!.Value)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(x => x.StartTimeUtc).First().GameImageUrl!);
    }
}
