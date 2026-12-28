// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Cache;

/// <summary>
/// Download records that no log entry backs any more, typically left behind by a log purge, a
/// cache clear or a reprocess. The eviction scan probes a download through its log entries, so
/// these rows can never be verified or flagged evicted; they are listed here, grouped the way the
/// Downloads page groups them, so the user can remove the ones they do not want to keep.
/// </summary>
public static class OrphanedDownloadRecords
{
    /// <summary>
    /// A download the log processor is still filling in has no log entries for a moment; rows that
    /// ended inside this window are left alone.
    /// </summary>
    private static readonly TimeSpan _settleWindow = TimeSpan.FromMinutes(5);

    public static async Task<List<OrphanedDownloadGroup>> ListAsync(AppDbContext context, CancellationToken cancellationToken)
    {
        var rows = await Orphans(context)
            .Select(d => new OrphanRow
            {
                Id = d.Id,
                Service = d.Service,
                SteamAppId = d.SteamAppId,
                DepotId = d.DepotId,
                EpicAppId = d.EpicAppId,
                XboxAppId = d.XboxAppId,
                BattleNetAppId = d.BattleNetAppId,
                RiotAppId = d.RiotAppId,
                GameName = d.GameName,
                EndTimeUtc = d.EndTimeUtc,
                TotalBytes = d.CacheHitBytes + d.CacheMissBytes
            })
            .ToListAsync(cancellationToken);

        // The resolver writes a name into every row it fills, the bare service when nothing names
        // the row, so which rows were saved with a name is read before it runs.
        var namedIds = rows.Where(r => !string.IsNullOrEmpty(r.GameName)).Select(r => r.Id).ToHashSet();

        // Same read-time resolution as every Downloads view, run on each row before grouping: a
        // Steam row stored under its depot alone gets its app id here, so it joins the game its
        // depot belongs to, and a row whose stored name was wiped still lists under its title.
        await GameNameResolver.ResolveAsync(context, rows, cancellationToken);

        // One entry per game, keyed by its store key, never its title: one game's rows can carry
        // several stored titles (a catalog rename, or Steam naming each row from whichever source
        // answered). The entry shows the greatest stored title, and the greatest resolved one only
        // when no row of the game stored any, the same rule as the Downloads recent-games section.
        // Like that section, it counts only names that name a game: a row named by the bare service
        // or the service's own label is folded into the service's bucket there, so here it names the
        // entry only when no row of the game has a better name.
        return rows
            .GroupBy(r => (r.Service, r.SteamAppId, r.EpicAppId, r.XboxAppId, r.BattleNetAppId, r.RiotAppId))
            .Select(g =>
            {
                var titled = g.Where(r => DownloadsController.IsRealGameName(r.GameName!, r.Service)).ToList();
                var candidates = titled.Count > 0 ? titled : g.ToList();
                var named = candidates.Where(r => namedIds.Contains(r.Id)).ToList();
                var titleRow = (named.Count > 0 ? named : candidates)
                    .MaxBy(r => r.GameName, StringComparer.Ordinal)!;
                return new OrphanedDownloadGroup
                {
                    Key = string.Join('|', g.Key.Service, g.Key.SteamAppId, g.Key.EpicAppId, g.Key.XboxAppId, g.Key.BattleNetAppId, g.Key.RiotAppId),
                    Service = g.Key.Service,
                    GameName = titleRow.GameName!,
                    DownloadCount = g.Count(),
                    TotalBytes = g.Sum(r => r.TotalBytes),
                    LastSeenUtc = g.Max(r => r.EndTimeUtc),
                    DownloadIds = g.Select(r => r.Id).ToList()
                };
            })
            .OrderByDescending(g => g.TotalBytes)
            .ToList();
    }

    /// <summary>
    /// Deletes the chosen rows, re-checking each one still has no log entries: a row that gained
    /// history between the listing and the click is a real download again and stays.
    /// </summary>
    public static async Task<int> RemoveAsync(AppDbContext context, IReadOnlyCollection<long> downloadIds, CancellationToken cancellationToken)
    {
        var removed = 0;
        foreach (var batch in downloadIds.Chunk(500))
        {
            var rows = await Orphans(context)
                .Where(d => batch.Contains(d.Id))
                .ToListAsync(cancellationToken);
            context.Downloads.RemoveRange(rows);
            removed += rows.Count;
        }

        if (removed > 0)
        {
            await context.SaveChangesAsync(cancellationToken);
        }

        return removed;
    }

    // Evicted rows are excluded on purpose: they already have their own removal path (Remove
    // evicted deletes their detection rows too), and deleting them here would strand those rows
    // in the Evicted Items list.
    private static IQueryable<Download> Orphans(AppDbContext context)
    {
        var settledBeforeUtc = DateTime.UtcNow - _settleWindow;
        return context.Downloads.Where(d => !d.IsActive
                                          && !d.IsEvicted
                                          && d.EndTimeUtc < settledBeforeUtc
                                          && !context.LogEntries.Any(le => le.DownloadId == d.Id));
    }

    /// <summary>
    /// One orphaned download. <see cref="GameName"/> and <see cref="SteamAppId"/> are filled in by
    /// <see cref="GameNameResolver"/> when the row was saved without them.
    /// </summary>
    private sealed record OrphanRow : IGameNameRow
    {
        public long Id { get; init; }
        public required string Service { get; init; }
        public long? SteamAppId { get; set; }
        public long? DepotId { get; init; }
        public string? EpicAppId { get; init; }
        public string? XboxAppId { get; init; }
        public string? BattleNetAppId { get; init; }
        public string? RiotAppId { get; init; }
        public string? GameName { get; set; }
        public DateTime EndTimeUtc { get; init; }
        public long TotalBytes { get; init; }
    }
}
