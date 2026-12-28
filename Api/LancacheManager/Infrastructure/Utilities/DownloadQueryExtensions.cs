// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;

namespace LancacheManager.Infrastructure.Utilities;

public static class DownloadQueryExtensions
{
    public static IQueryable<Download> ApplyEvictedFilter(this IQueryable<Download> query, string evictedMode)
    {
        if (evictedMode == EvictedDataMode.Hide.ToWireString() || evictedMode == EvictedDataMode.Remove.ToWireString())
        {
            return query.Where(d => !d.IsEvicted);
        }
        return query;
    }

    /// <summary>
    /// Drops the rows the client settings keep off a reader: downloads from hidden clients, from
    /// clients excluded from stats only (they stay visible in lists), and prefill rows a prefill rule
    /// covers (its address, or any address when empty; its services, or every service when empty).
    /// A reader passes the lists it applies and <c>[]</c> for each part it does not. Added to cache
    /// figures pass no prefill rules: a prefill still fills the cache.
    /// </summary>
    public static IQueryable<Download> ApplyClientFilters(
        this IQueryable<Download> query,
        List<string> hiddenClientIps,
        List<string> statsExcludedOnlyIps,
        List<ClientExclusionRule> prefillRules)
    {
        if (hiddenClientIps.Count > 0)
        {
            query = query.Where(d => !hiddenClientIps.Contains(d.ClientIp));
        }

        if (statsExcludedOnlyIps.Count > 0)
        {
            query = query.Where(d => !statsExcludedOnlyIps.Contains(d.ClientIp));
        }

        foreach (var rule in prefillRules)
        {
            var ip = rule.Ip;
            var services = rule.Services.SelectMany(platform => platform.ToRawServices()).ToList();
            query = query.Where(d => !(d.IsPrefill && (ip == "" || d.ClientIp == ip) && (services.Count == 0 || services.Contains(d.Service))));
        }
        return query;
    }

    /// <summary>
    /// Bounds a query to an optional unix-seconds window. A download is in the window when it was
    /// active in it; the start-time arm keeps rows whose end was never set. This matches the
    /// sparkline, hourly, and event-compare queries. Either bound may be absent.
    /// </summary>
    public static IQueryable<Download> ApplyTimeRange(this IQueryable<Download> query, long? startTime, long? endTime)
    {
        if (startTime.HasValue)
        {
            var startDate = startTime.Value.FromUnixSeconds();
            query = query.Where(d => d.EndTimeUtc >= startDate || d.StartTimeUtc >= startDate);
        }

        if (endTime.HasValue)
        {
            var endDate = endTime.Value.FromUnixSeconds();
            query = query.Where(d => d.StartTimeUtc <= endDate);
        }

        return query;
    }

    /// <summary>
    /// Hides inactive zero-byte sessions from download lists. These are metadata-only polls or
    /// aborted connections (Windows Update produces them constantly): they carry no transfer
    /// data, contribute nothing to any byte-based aggregation, and are deliberately neutral in
    /// eviction, so a list entry for one is a permanent "0 B" row that matches nothing else in
    /// the UI. Active downloads always pass because every live session starts at zero bytes.
    /// </summary>
    public static IQueryable<Download> ApplyEmptySessionFilter(this IQueryable<Download> query)
    {
        return query.Where(d => d.IsActive || d.CacheHitBytes > 0 || d.CacheMissBytes > 0);
    }

    /// <summary>
    /// Hides the two service tags that name no service. Both are placeholders the log parser
    /// substitutes for a hostname it could not use: <c>localhost</c> for traffic tagged 127.x, and
    /// <c>ip-address</c> for a client that reached the cache by address instead of by name. Neither
    /// can ever be attributed to files on disk, because a cache filename hashes the service
    /// identifier nginx wrote and these two replace that identifier rather than repeat it, so a
    /// service row for either is a name with nothing behind it.
    ///
    /// Aggregate service rows only. Their individual downloads and their client IPs stay visible,
    /// which is how a client misconfigured to use an address remains noticeable.
    /// </summary>
    public static IQueryable<Download> ApplyPlaceholderServiceFilter(this IQueryable<Download> query)
    {
        return query.Where(d => !_placeholderServices.Contains(d.Service.ToLower()));
    }

    private static readonly string[] _placeholderServices = ["localhost", "ip-address"];

    public static IQueryable<Download> ApplyEventFilter(this IQueryable<Download> query, List<long> eventIds, IQueryable<Event> events)
    {
        if (eventIds.Count == 0)
            return query;

        // A download belongs to an event when its time overlaps the event's start and end, both inclusive.
        return query.Where(d => events.Any(e => eventIds.Contains(e.Id)
            && d.StartTimeUtc <= e.EndTimeUtc && d.EndTimeUtc >= e.StartTimeUtc));
    }

    /// <summary>
    /// The downloads of one Blizzard, Riot or Xbox game: no Steam or Epic id, the lowercased
    /// <paramref name="service"/>, and the game's key (product code, patchline or product id). A
    /// renamed game matches under every name, and a second edition sharing the title, or a download
    /// that carries no key, is never selected.
    /// </summary>
    public static IQueryable<Download> WhereNamedGame(
        this IQueryable<Download> downloads,
        string service,
        string gameKey)
    {
        return downloads.Where(d => d.SteamAppId == null
            && d.EpicAppId == null
            && d.Service.ToLower() == service
            && (d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId) == gameKey);
    }

    /// <summary>
    /// The downloads that belong to a service and to no game, for every service: no Steam or Epic id
    /// and no game name. The service's evicted card counts these rows; a named game's downloads have
    /// a card of their own.
    /// </summary>
    public static IQueryable<Download> WhereServiceWithoutGame(this IQueryable<Download> downloads)
    {
        return downloads.Where(d => d.SteamAppId == null
            && d.EpicAppId == null
            && d.GameName == null);
    }

    /// <summary>
    /// The log rows whose URL no download outside <paramref name="downloadIds"/> in
    /// <paramref name="datasource"/> (and of the same service when <paramref name="matchService"/>
    /// is true) also requested. Game and entity purges match lines by URL alone, and World of
    /// Warcraft products or multi-service Epic downloads can request the same URL, so purging a
    /// shared URL would delete the lines of a download that keeps its rows and its cache file. A
    /// whole-service purge matches the service as well, so only a download of the same service
    /// holds its lines. A purge rewrites one datasource's logs, so only a download of that
    /// datasource holds its lines.
    /// </summary>
    /// <param name="datasource">The lowercased name of the datasource whose logs the purge rewrites.</param>
    /// <param name="matchService">True only when the purge itself restricts matches to one service.</param>
    public static IQueryable<LogEntryRecord> WhereUrlNoOtherDownloadHolds(
        this IQueryable<LogEntryRecord> entries,
        IQueryable<LogEntryRecord> allEntries,
        IEnumerable<long> downloadIds,
        string datasource,
        bool matchService)
    {
        string storedDatasource = LogEntryRecord.StoredDatasource(datasource);
        return entries.Where(entry => !allEntries.Any(other =>
            other.Url == entry.Url
            && other.DownloadId != null
            && !downloadIds.Contains(other.DownloadId.Value)
            && other.Datasource.ToLower() == storedDatasource
            // Service names are stored lowercase, so both sides compare as stored.
            && (!matchService || other.Download!.Service == entry.Download!.Service)));
    }
}
