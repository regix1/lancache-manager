// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.RegularExpressions;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services.Xbox;

/// <summary>
/// Re-maps EXISTING, already-ingested Xbox / Microsoft Store downloads to their game identity by
/// matching <c>Downloads.LastUrl</c> against the per-file CDN path fragments the authenticated
/// daemon contributed (stored as <see cref="XboxCdnPattern"/>).
///
/// Xbox content is delivered through <c>*.dl.delivery.mp.microsoft.com</c>, which lancache tags
/// <c>wsus</c> (SHARED with Windows Update / Office / Defender) as opaque
/// <c>/filestreamingservice/files/&lt;GUID&gt;</c> objects with no product id in the URL. Xbox rides
/// the NAMED-game model (like Blizzard/Riot): a matched row canonicalizes to
/// <c>Service='xbox'</c> + <c>GameName=&lt;title&gt;</c> + <c>XboxAppId=&lt;id&gt;</c> with
/// <c>SteamAppId</c>/<c>EpicAppId</c> NULL. <c>XboxAppId</c> is metadata only (art + GUID→name).
///
/// This backfill renames inactive rows only. Ingest can continue a row that ended within five
/// minutes of log time, so the write re-checks that each row is still inactive and unnamed after
/// matching. Unmatched <c>wsus</c> stays generic Windows Update and is never relabeled; the
/// fragment-shape guard below prevents an empty fragment from matching Windows Update traffic.
/// </summary>
public class XboxMappingService
{
    // Two distinct Xbox content-URL shapes reach the cache and must BOTH validate:
    //   1. Delivery-Optimization CLIENT traffic (dl.delivery.mp, tagged `wsus`): the opaque, stable
    //      /filestreamingservice/files/<36-char GUID> object (marker + exactly one GUID).
    //   2. Prefill-daemon traffic pulled direct from assets1.xboxlive.com (tagged `xboxlive`):
    //      /<digit>/<guid>/<guid>/<version>.<guid>/<packageName> (no filestreamingservice marker,
    //      but >=2 well-formed GUIDs). The daemon emits exactly this path.
    // A valid fragment MUST be one of these shapes, or matching it against generic wsus/xboxlive
    // URLs would mislabel unrelated Windows Update / Xbox Live traffic.
    private static readonly Regex _filestreamingFragmentRegex = new(
        @"/filestreamingservice/files/[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // A single canonical 8-4-4-4-12 hex GUID. The assets1 package path carries >=2 of these (a
    // content GUID + a version GUID), which generic wsus / Windows-Update / other-service paths do
    // not, so requiring two keeps the validator specific. Mirrors the Rust `is_guid_at` shape.
    private static readonly Regex _guidRegex = new(
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ISignalRNotificationService _notifications;
    private readonly XboxApiDirectClient _apiClient;
    private readonly ILogger<XboxMappingService> _logger;
    private UnmatchedResolveScan? _lastUnmatchedScan;

    // Serializes catalog merges. Two Xbox sessions authenticating concurrently each fire a detached
    // MergeDaemonCatalogAsync on its own DbContext; both would read empty dedup dicts, both INSERT the
    // same UrlFragment/ProductId, and the second SaveChangesAsync would hit the UNIQUE index
    // (IX_XboxCdnPatterns_UrlFragment / IX_XboxGameMappings_ProductId) and roll back the ENTIRE second
    // batch, dropping that session's whole catalog. The merge is infrequent and best-effort, so a
    // process-wide gate is the cheapest correct fix (the service is a singleton).
    private static readonly SemaphoreSlim _mergeGate = new(1, 1);

    public XboxMappingService(
        IDbContextFactory<AppDbContext> dbContextFactory,
        ISignalRNotificationService notifications,
        XboxApiDirectClient apiClient,
        ILogger<XboxMappingService> logger)
    {
        _dbContextFactory = dbContextFactory;
        _notifications = notifications;
        _apiClient = apiClient;
        _logger = logger;
    }

    /// <summary>
    /// Resolves INACTIVE downloads that are either still <c>wsus</c>/<c>xboxlive</c> or already an
    /// <c>xbox</c> row that lost its name, from the product id the row kept or else against stored
    /// Xbox CDN patterns. On match,
    /// canonicalizes the row to <c>Service='xbox'</c>, sets <c>GameName</c> + <c>XboxAppId</c>,
    /// best-effort fetches/stores the DisplayCatalog banner, persists, and emits
    /// <see cref="SignalREvents.XboxGameMappingsUpdated"/> + <see cref="SignalREvents.DownloadsRefresh"/>.
    /// Returns the number of downloads that were re-tagged.
    /// </summary>
    public async Task<int> ResolveDownloadsAsync(CancellationToken cancellationToken = default)
    {
        await using AppDbContext db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        // Load the contributed CDN patterns and keep only well-formed filestreaming fragments,
        // longest-first so the most specific pattern wins.
        var patterns = await db.XboxCdnPatterns
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        // A pattern with no title names nothing. Matching one would set GameName = "" on the
        // download, and an empty name is worse than no name: the candidate query above selects on
        // GameName == null, so the row can never be re-resolved once it holds "". Dropping the
        // pattern leaves the download generic and re-resolvable the moment a real title arrives.
        var validPatterns = patterns
            .Where(p => IsValidFragment(p.UrlFragment) && !string.IsNullOrWhiteSpace(p.Title))
            .OrderByDescending(p => p.UrlFragment.Length)
            .ToList();

        var titledMappings = await db.XboxGameMappings
            .AsNoTracking()
            .CountAsync(m => m.Title != null && m.Title.Trim() != "", cancellationToken);
        if (validPatterns.Count == 0 && titledMappings == 0)
        {
            // Nothing in either catalog can name a row. Keep product-id recovery available when a
            // titled mapping exists, without reading generic Windows Update download history.
            return 0;
        }

        // Candidate rows: still tagged wsus (DO-client traffic), OR any xbox-ish service with no game
        // name - that covers xboxlive (prefill-daemon traffic direct from assets1.xboxlive.com) and an
        // already-canonicalized xbox row whose GameName was wiped by a Steam PICS scan or a database
        // reset. Without the second case a wiped xbox row is never offered again and stays nameless
        // forever, which drops it out of the Rust named-game detection queries.
        // Re-tagging an active row would split the in-flight download (the Rust ingest path owns
        // active rows), so we never touch them here.
        const string wsusServicePattern = "%wsus%";
        const string xboxServicePattern = "%xbox%";
        // An active download's end moves on every pass, so only inactive candidates contribute an
        // end; the final URL of a session that ended is still examined once.
        var candidates = await db.Downloads
            .Where(d => (EF.Functions.Like(d.Service, wsusServicePattern)
                            || EF.Functions.Like(d.Service, xboxServicePattern))
                        && d.GameName == null
                        && d.LastUrl != null
                        && !d.IsActive)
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

        if (candidates == null)
        {
            return 0;
        }

        var titledMappingsSeenUtc = await db.XboxGameMappings
            .AsNoTracking()
            .Where(m => m.Title != null && m.Title.Trim() != "")
            .MaxAsync(m => (DateTime?)m.LastSeenAtUtc, cancellationToken);
        var patternSeenUtc = validPatterns.Count == 0
            ? null
            : validPatterns.Max(p => (DateTime?)p.LastSeenAtUtc);
        var catalogSeenUtc = patternSeenUtc is null
            || (titledMappingsSeenUtc is not null && titledMappingsSeenUtc > patternSeenUtc)
                ? titledMappingsSeenUtc
                : patternSeenUtc;
        var scan = new UnmatchedResolveScan(
            candidates.Count,
            candidates.InactiveCount,
            candidates.MaxId,
            candidates.IdSum,
            candidates.MaxInactiveEnd,
            validPatterns.Count + titledMappings,
            catalogSeenUtc);
        if (_lastUnmatchedScan == scan)
        {
            _logger.LogDebug("Xbox resolver skipped an unchanged unmatched scan");
            return 0;
        }

        var candidateRows = await db.Downloads
            .AsNoTracking()
            .Where(d => (EF.Functions.Like(d.Service, wsusServicePattern)
                            || EF.Functions.Like(d.Service, xboxServicePattern))
                        && d.GameName == null
                        && d.LastUrl != null
                        && !d.IsActive)
            .Select(d => new { d.Id, d.LastUrl, d.XboxAppId })
            .ToListAsync(cancellationToken);

        if (candidateRows.Count == 0)
        {
            return 0;
        }

        // A row that kept its XboxAppId through a name wipe already says which game it is: the
        // title is one lookup away and needs no URL match. The Downloads page resolves such a row's
        // name from this same table at read time, so without this step it shows a title the
        // detection queries never see.
        var productIds = candidateRows
            .Where(d => !string.IsNullOrEmpty(d.XboxAppId))
            .Select(d => d.XboxAppId!)
            .Distinct()
            .ToList();
        var titlesByProductId = productIds.Count == 0
            ? new Dictionary<string, string>()
            : (await db.XboxGameMappings
                .AsNoTracking()
                .Where(m => productIds.Contains(m.ProductId))
                .ToListAsync(cancellationToken))
                .Where(m => !string.IsNullOrWhiteSpace(m.Title))
                .ToDictionary(m => m.ProductId, m => m.Title);

        var matches = new List<(long Id, string Title, string? ProductId, string? LastUrl, string? ResolvedProductId)>();
        var unmatchedSampleLogged = false;

        foreach (var download in candidateRows)
        {
            if (!string.IsNullOrEmpty(download.XboxAppId)
                && titlesByProductId.TryGetValue(download.XboxAppId, out var storedTitle))
            {
                matches.Add((download.Id, storedTitle, null, download.LastUrl, download.XboxAppId));
                continue;
            }

            if (string.IsNullOrEmpty(download.LastUrl)) continue;

            var match = validPatterns.FirstOrDefault(p =>
                download.LastUrl.Contains(p.UrlFragment, StringComparison.OrdinalIgnoreCase));

            if (match == null)
            {
                if (!unmatchedSampleLogged)
                {
                    _logger.LogDebug("Unmatched wsus/xbox download stays generic (sample url: '{Url}')", download.LastUrl);
                    unmatchedSampleLogged = true;
                }
                continue;
            }

            // Canonicalize to the Xbox named-game identity. SteamAppId/EpicAppId stay NULL; the
            // detection-side sentinel of 0 is applied where detection rows are created, not here.
            matches.Add((download.Id, match.Title, match.ProductId, download.LastUrl, match.ProductId));
        }

        if (matches.Count == 0)
        {
            _lastUnmatchedScan = scan;
            return 0;
        }

        var resolvedCount = 0;
        var resolvedProductIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var group in matches.GroupBy(match => (match.Title, match.ProductId)))
            {
                var ids = group.Select(match => match.Id).ToList();
                var title = group.Key.Title;
                var productId = group.Key.ProductId;
                var rows = db.Downloads
                    .Where(d => ids.Contains(d.Id) && !d.IsActive && d.GameName == null);
                if (productId != null)
                {
                    var urls = group.Select(match => match.LastUrl).Distinct().ToList();
                    rows = rows.Where(d => urls.Contains(d.LastUrl!));
                }

                var renamed = await rows.ExecuteUpdateAsync(setters => setters
                    .SetProperty(d => d.Service, "xbox")
                    .SetProperty(d => d.GameName, title)
                    .SetProperty(d => d.XboxAppId, d => productId ?? d.XboxAppId), cancellationToken);
                resolvedCount += renamed;
                if (renamed > 0)
                {
                    foreach (var resolvedProductId in group
                                 .Select(match => match.ResolvedProductId)
                                 .Where(id => id != null))
                    {
                        resolvedProductIds.Add(resolvedProductId!);
                    }
                }
            }

            if (resolvedCount == 0)
            {
                // A merge or ingest update changed the rows after projection. Reload them next pass.
                _lastUnmatchedScan = null;
                return 0;
            }

            _lastUnmatchedScan = null;
            _logger.LogInformation(
                "Re-tagged {Count}/{Total} wsus/xbox downloads to Xbox titles",
                resolvedCount, candidateRows.Count);

            // Best-effort: fetch banner art for the newly-resolved products via DisplayCatalog and
            // store it on the XboxGameMapping (keyed by ProductId). A failure here never blocks the
            // re-tag - the row already has its GameName.
            await EnsureBannerArtAsync(db, resolvedProductIds, cancellationToken);
        }
        finally
        {
            // Each group's rename committed on its own, so a cancel or failure in a later group or in
            // the banner step still leaves renamed rows the open pages must show. On success the
            // sends follow the banner step, so the mappings list reads the stored art.
            if (resolvedCount > 0)
            {
                await _notifications.NotifyAllAsync(SignalREvents.XboxGameMappingsUpdated, new
                {
                    source = "xbox-download-resolution",
                    resolvedCount
                });

                // DownloadsRefresh so the dashboard re-pulls the re-tagged rows.
                await _notifications.NotifyAllAsync(SignalREvents.DownloadsRefresh, new SignalRNotifications.HistoryRefresh());
                await _notifications.NotifyAllAsync(SignalREvents.DownloadHistoryChanged);
            }
        }

        return resolvedCount;
    }

    /// <summary>
    /// Persists the Xbox catalog an authenticated daemon session contributed via <c>get-cdn-info</c>:
    /// upserts an <see cref="XboxGameMapping"/> per product (ProductId-&gt;Title) and an
    /// <see cref="XboxCdnPattern"/> per well-formed <c>/filestreamingservice/files/&lt;GUID&gt;</c>
    /// fragment (de-duplicated on UrlFragment). This is the PRODUCER side that fills the tables
    /// <see cref="ResolveDownloadsAsync"/> reads; without it the resolver never matches and Xbox
    /// downloads never auto-name. Mirrors Epic's <c>MergeOwnedGamesAsync</c> + <c>MergeCdnPatternsAsync</c>
    /// (same contract, Xbox-correct body). Malformed fragments are rejected by the SAME shape guard
    /// the resolver uses, so a bad fragment can never relabel generic Windows Update traffic.
    /// Returns the number of CDN patterns newly persisted.
    /// </summary>
    public async Task<int> MergeDaemonCatalogAsync(List<CdnInfo> cdnInfos, CancellationToken cancellationToken = default)
    {
        if (cdnInfos.Count == 0) return 0;

        // Serialize against any concurrent merge so the read-then-insert dedup below cannot race a
        // second caller into a UNIQUE-index violation that discards a whole catalog (see _mergeGate).
        await _mergeGate.WaitAsync(cancellationToken);
        try
        {
            return await MergeDaemonCatalogCoreAsync(cdnInfos, cancellationToken);
        }
        finally
        {
            _mergeGate.Release();
        }
    }

    private async Task<int> MergeDaemonCatalogCoreAsync(List<CdnInfo> cdnInfos, CancellationToken cancellationToken)
    {
        await using AppDbContext db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;

        var existingMappings = await db.XboxGameMappings
            .ToDictionaryAsync(m => m.ProductId, StringComparer.OrdinalIgnoreCase, cancellationToken);
        var existingPatterns = await db.XboxCdnPatterns
            .ToDictionaryAsync(p => p.UrlFragment, StringComparer.OrdinalIgnoreCase, cancellationToken);

        var newMappings = 0;
        var newPatterns = 0;

        var skippedCount = 0;

        foreach (var info in cdnInfos)
        {
            // A catalog entry with no title cannot name anything. CdnInfo.Name defaults to
            // string.Empty and the daemon's get-cdn-info reply leaves it there when it reports a
            // product it has no title for, so an unguarded insert below stores Title = "" and
            // ResolveDownloadsAsync stamps that onto every download whose URL matches the fragment.
            // An empty GameName is the one value the two halves of the codebase disagree about:
            // GamesOnDiskCalculator.GetDownloadGameKey buckets it as steam:0 while the detection
            // queries test the column against null and bucket the same row as a named game. The
            // update branches below already refuse a blank title; the insert branches must too.
            if (string.IsNullOrWhiteSpace(info.AppId) || string.IsNullOrWhiteSpace(info.Name))
            {
                skippedCount++;
                continue;
            }

            // Upsert the product->title mapping (the catalog row; art is fetched lazily on resolve).
            if (existingMappings.TryGetValue(info.AppId, out var mapping))
            {
                mapping.LastSeenAtUtc = now;
                if (!string.IsNullOrWhiteSpace(info.Name))
                    mapping.Title = info.Name;
            }
            else
            {
                mapping = new XboxGameMapping
                {
                    ProductId = info.AppId,
                    Title = info.Name,
                    DiscoveredAtUtc = now,
                    LastSeenAtUtc = now
                };
                db.XboxGameMappings.Add(mapping);
                existingMappings[info.AppId] = mapping;
                newMappings++;
            }

            // Persist one CDN pattern per valid per-file fragment, rejecting any fragment that is not
            // a /filestreamingservice/files/<GUID> path (the resolver's Contains() would otherwise
            // mislabel unrelated wsus traffic).
            foreach (var fragment in info.FilePathFragments)
            {
                if (!IsValidFragment(fragment)) continue;

                if (existingPatterns.TryGetValue(fragment, out var pattern))
                {
                    pattern.LastSeenAtUtc = now;
                    if (!string.IsNullOrWhiteSpace(info.CdnHost))
                        pattern.CdnHost = info.CdnHost;

                    // First-writer-wins on the product binding: if a DIFFERENT product already owns
                    // this fragment (two Store products legitimately sharing a delivery GUID), do NOT
                    // flip it - that would make the same cached object resolve to a different title on
                    // every login (nondeterministic naming). Keep the original mapping and log once.
                    if (!string.Equals(pattern.ProductId, info.AppId, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogWarning(
                            "Xbox CDN fragment {Fragment} already mapped to product {ExistingProduct} ('{ExistingTitle}'); " +
                            "ignoring conflicting product {NewProduct} ('{NewTitle}') to keep naming deterministic",
                            fragment, pattern.ProductId, pattern.Title, info.AppId, info.Name);
                    }
                    else if (!string.IsNullOrWhiteSpace(info.Name))
                    {
                        // Same product: a title refresh is safe.
                        pattern.Title = info.Name;
                    }
                }
                else
                {
                    pattern = new XboxCdnPattern
                    {
                        ProductId = info.AppId,
                        Title = info.Name,
                        UrlFragment = fragment,
                        CdnHost = info.CdnHost,
                        DiscoveredAtUtc = now,
                        LastSeenAtUtc = now
                    };
                    db.XboxCdnPatterns.Add(pattern);
                    existingPatterns[fragment] = pattern;
                    newPatterns++;
                }
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Xbox daemon catalog merge: {NewMappings} new games, {NewPatterns} new CDN patterns ({Apps} apps reported)",
            newMappings, newPatterns, cdnInfos.Count);

        if (skippedCount > 0)
        {
            _logger.LogWarning(
                "Xbox daemon catalog merge skipped {Skipped} entries that carried no product id or no title",
                skippedCount);
        }

        if (newMappings > 0 || newPatterns > 0)
        {
            await _notifications.NotifyAllAsync(SignalREvents.XboxGameMappingsUpdated, new
            {
                source = "xbox-daemon-catalog",
                newMappings,
                newPatterns
            });
        }

        return newPatterns;
    }

    /// <summary>
    /// For each newly-resolved ProductId with an <see cref="XboxGameMapping"/> that has no
    /// <c>ImageUrl</c>, fetches the DisplayCatalog banner and stores it. Empty/failed lookups are
    /// skipped (the UI falls back to the service-icon placeholder, never a wrong image).
    /// </summary>
    private async Task EnsureBannerArtAsync(AppDbContext db, HashSet<string> productIds, CancellationToken cancellationToken)
    {
        if (productIds.Count == 0) return;

        var mappings = await db.XboxGameMappings
            .Where(m => productIds.Contains(m.ProductId) && (m.ImageUrl == null || m.ImageUrl == ""))
            .ToListAsync(cancellationToken);

        await FetchAndStoreBannerArtAsync(db, mappings, cancellationToken);
    }

    /// <summary>
    /// Backfills banner art for EVERY <see cref="XboxGameMapping"/> that still has no <c>ImageUrl</c>,
    /// not just the ones resolved in a given pass. Self-heals titles whose first banner fetch hiccupped
    /// transiently: <see cref="EnsureBannerArtAsync"/> only ever fetches for the products resolved in
    /// that single pass, so a transient miss would otherwise leave <c>ImageUrl</c> empty forever. Runs
    /// on the catalog-refresh path ONLY (12h schedule / on-login / startup), never per log ingest.
    /// Best-effort and idempotent: a mapping that already has art is skipped, so once a banner is stored
    /// it stops retrying; a title DisplayCatalog genuinely has no art for is retried each refresh, which
    /// is acceptable at the bounded refresh cadence.
    /// </summary>
    /// <returns>How many mappings had art stored (<see cref="WorkCount.Done"/>) and how many lookups threw
    /// (<see cref="WorkCount.Failed"/>). A caller that reports what its run did needs both: the backfill writes
    /// to the database, so a pass that stored art did not do nothing, and a pass with failures did not
    /// finish.</returns>
    public async Task<WorkCount> BackfillMissingBannerArtAsync(CancellationToken cancellationToken = default)
    {
        await using AppDbContext db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var mappings = await db.XboxGameMappings
            .Where(m => m.ImageUrl == null || m.ImageUrl == "")
            .ToListAsync(cancellationToken);

        if (mappings.Count == 0) return new WorkCount(0, 0);

        _logger.LogInformation("Backfilling Xbox banner art for {Count} mapping(s) missing art", mappings.Count);
        return await FetchAndStoreBannerArtAsync(db, mappings, cancellationToken);
    }

    /// <summary>
    /// Shared per-mapping banner fetch/store loop used by both <see cref="EnsureBannerArtAsync"/> (the
    /// newly-resolved set) and <see cref="BackfillMissingBannerArtAsync"/> (every art-less mapping).
    /// Each mapping is fetched best-effort: an empty lookup is skipped, and a lookup that throws is logged
    /// and counted, so one bad product cannot abort the batch. A cancel of <paramref name="cancellationToken"/> still ends
    /// the batch. Persists once, only if at least one banner was stored; a failed save throws.
    /// </summary>
    /// <returns>How many mappings had art stored and how many lookups threw, so a caller can tell whether the
    /// pass changed anything and whether it finished.</returns>
    private async Task<WorkCount> FetchAndStoreBannerArtAsync(AppDbContext db, List<XboxGameMapping> mappings, CancellationToken cancellationToken)
    {
        if (mappings.Count == 0) return new WorkCount(0, 0);

        var stored = 0;
        var failed = 0;
        foreach (var mapping in mappings)
        {
            try
            {
                string? imageUrl = await _apiClient.GetBannerImageUrlAsync(mapping.ProductId, cancellationToken);
                if (!string.IsNullOrEmpty(imageUrl))
                {
                    mapping.ImageUrl = imageUrl;
                    mapping.LastSeenAtUtc = DateTime.UtcNow;
                    stored++;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failed++;
                _logger.LogWarning(ex, "Failed to fetch Xbox banner art for ProductId {ProductId}", mapping.ProductId);
            }
        }

        if (stored > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return new WorkCount(stored, failed);
    }

    /// <summary>
    /// Fragment-shape guard: a fragment is usable ONLY if it is a well-formed Xbox content path,
    /// i.e. either the Delivery-Optimization <c>/filestreamingservice/files/&lt;GUID&gt;</c> marker
    /// (marker + 1 GUID), OR an assets1.xboxlive.com package path carrying &gt;=2 canonical
    /// 8-4-4-4-12 GUIDs. This rejects empty, bare "/", and generic single-/zero-GUID paths so a
    /// <c>Contains</c> can never match unrelated Windows Update / Xbox Live traffic. Kept
    /// behaviorally byte-for-byte equivalent to Rust <c>cache_utils::is_valid_xbox_fragment</c>.
    /// </summary>
    internal static bool IsValidFragment(string? fragment)
    {
        if (string.IsNullOrWhiteSpace(fragment)) return false;
        if (fragment == "/") return false;
        if (_filestreamingFragmentRegex.IsMatch(fragment)) return true; // DO-client path (marker + 1 GUID)
        return _guidRegex.Count(fragment) >= 2;                         // assets1 package path (>=2 GUIDs)
    }
}
