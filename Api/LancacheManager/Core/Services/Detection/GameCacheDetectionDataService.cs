using System.Text.Json;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using DetectionOperationResponse = LancacheManager.Core.Services.GameCacheDetectionService.DetectionOperationResponse;

namespace LancacheManager.Core.Services;

public sealed partial class GameCacheDetectionDataService
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ILogger<GameCacheDetectionDataService> _logger;
    private readonly SemaphoreSlim _summaryRefreshLock = new(1, 1);

    // The writers of detection rows each look for a game's row and insert one when none exists. The
    // unique index cannot stop a second (appId, NULL) row, because PostgreSQL treats the NULLs as
    // distinct, so those look-then-write passes run one at a time. The service writers take it too:
    // a second insert of one service name fails the unique index and with it the whole save.
    internal static readonly SemaphoreSlim DetectionRowWriteLock = new(1, 1);

    public GameCacheDetectionDataService(
        IDbContextFactory<AppDbContext> dbContextFactory,
        ILogger<GameCacheDetectionDataService> logger)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
    }

    internal async Task<CachedGameUnevictTargets> GetGamesToUnevictAsync(
        AppDbContext context,
        CancellationToken cancellationToken)
    {
        var evictedSteamGameIds = await context.CachedGameDetections
            .Where(g => g.IsEvicted && g.EpicAppId == null)
            .Select(g => g.SteamAppId)
            .Distinct()
            .ToListAsync(cancellationToken);

        // All three un-evict arms require a BYTE-BACKED non-evicted Download as re-cache
        // evidence. A zero-byte row proves nothing about disk content, so it must neither
        // un-evict an entity here nor (symmetrically) block eviction in the evict/recovery
        // paths - otherwise one aborted session flips badges in whichever direction it sits.
        //
        // App 0 is not a Steam identity: 0 is the detection-side sentinel for named
        // (Blizzard/Riot/Xbox) rows, and the query above collects it alongside real appIds because
        // it filters on EpicAppId only. Without the > 0 test an unrelated App 0 Download becomes
        // re-cache evidence for id 0. Named games self-heal through the named arm below.
        var steamGameIdsToUnevict = evictedSteamGameIds.Count == 0
            ? new List<long>()
            : await context.Downloads
                .Where(d => d.SteamAppId != null
                         && d.SteamAppId > 0
                         && evictedSteamGameIds.Contains(d.SteamAppId.Value)
                         && !d.IsEvicted
                         && (d.CacheHitBytes > 0 || d.CacheMissBytes > 0))
                .Select(d => d.SteamAppId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken);

        var evictedEpicAppIds = await context.CachedGameDetections
            .Where(g => g.IsEvicted && g.EpicAppId != null)
            .Select(g => g.EpicAppId!)
            .Distinct()
            .ToListAsync(cancellationToken);

        var epicAppIdsToUnevict = evictedEpicAppIds.Count == 0
            ? new List<string>()
            : await context.Downloads
                .Where(d => d.EpicAppId != null
                         && evictedEpicAppIds.Contains(d.EpicAppId)
                         && !d.IsEvicted
                         && (d.CacheHitBytes > 0 || d.CacheMissBytes > 0))
                .Select(d => d.EpicAppId!)
                .Distinct()
                .ToListAsync(cancellationToken);

        // Named (Blizzard/Riot/Xbox) arm: evicted named detections by identity (service and key),
        // matched to non-evicted named Downloads (SteamAppId/EpicAppId both null, GameName set) of the
        // same identity. Without this a re-cached named game would never self-heal (the Steam arm
        // above only matches Downloads with a non-null SteamAppId, which named games never have).
        // Matching by key keeps a live edition from un-evicting another edition that shares its
        // title; a download without a key belongs to no game here.
        var evictedNamedKeys = (await context.CachedGameDetections
                .Where(g => g.IsEvicted && g.EpicAppId == null && g.SteamAppId == 0 && g.Service != null
                         && g.GameName != null && g.GameName != "" && (g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId) != null)
                .Select(g => new { g.Service, GameKey = g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId })
                .Distinct()
                .ToListAsync(cancellationToken))
            .Select(g => NamedGameKey.For(g.Service!, g.GameKey!))
            .ToHashSet();

        var namedKeysToUnevict = new List<NamedGameKey>();
        if (evictedNamedKeys.Count > 0)
        {
            var evictedNamedServices = evictedNamedKeys.Select(k => k.Service).Distinct().ToList();
            var liveNamedDownloads = await context.Downloads
                .Where(d => d.SteamAppId == null
                         && d.EpicAppId == null
                         && d.Service != null
                         && d.GameName != null
                         && d.GameName != ""
                         && (d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId) != null
                         && !d.IsEvicted
                         && (d.CacheHitBytes > 0 || d.CacheMissBytes > 0)
                         && evictedNamedServices.Contains(d.Service!.ToLower()))
                .Select(d => new
                {
                    Service = d.Service!.ToLower(),
                    GameKey = d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId
                })
                .Distinct()
                .ToListAsync(cancellationToken);

            namedKeysToUnevict = liveNamedDownloads
                .Select(d => NamedGameKey.For(d.Service, d.GameKey!))
                .Where(evictedNamedKeys.Contains)
                .Distinct()
                .ToList();
        }

        return new CachedGameUnevictTargets(steamGameIdsToUnevict, epicAppIdsToUnevict, namedKeysToUnevict);
    }

    /// <summary>
    /// Downloads-keyed service self-heal companion to <see cref="GetGamesToUnevictAsync"/>.
    /// Returns the lowercased names of services whose <see cref="CachedServiceDetection.IsEvicted"/>
    /// is currently true but which now have at least one non-evicted service-scoped Download
    /// (Service==name case-insensitive, SteamAppId==null &amp;&amp; EpicAppId==null) - i.e. the cache
    /// files reappeared on disk. Keying off Downloads.IsEvicted (the disk-probe signal) instead of
    /// the stale CachedServiceDetection.CacheFilesFound snapshot lets a re-cached service self-heal
    /// within the eviction scan, matching the games path.
    /// </summary>
    internal async Task<List<string>> GetServicesToUnevictAsync(
        AppDbContext context,
        CancellationToken cancellationToken)
    {
        var evictedServiceNames = await context.CachedServiceDetections
            .Where(s => s.IsEvicted)
            .Select(s => s.ServiceName.ToLower())
            .Distinct()
            .ToListAsync(cancellationToken);

        if (evictedServiceNames.Count == 0)
        {
            return new List<string>();
        }

        // Self-heal mirror of the alive test in SaveServicesAsync: a falsely-evicted service whose
        // named-game (GameName-bearing) cache is back on disk must un-evict. Count ALL non-evicted
        // service-scoped Downloads including named-game ones - do NOT filter GameName==null here.
        // Byte-backed rows only: a zero-byte Download is not re-cache evidence (see the alive test).
        return await context.Downloads
            .Where(d => d.SteamAppId == null
                     && d.EpicAppId == null
                     && d.Service != null
                     && !d.IsEvicted
                     && (d.CacheHitBytes > 0 || d.CacheMissBytes > 0)
                     && evictedServiceNames.Contains(d.Service!.ToLower()))
            .Select(d => d.Service!.ToLower())
            .Distinct()
            .ToListAsync(cancellationToken);
    }

    public async Task<DetectionOperationResponse?> LoadDetectionAsync(
        CancellationToken cancellationToken = default)
    {
        // A summary is derived state. Repair a missing row before returning cached detections so
        // existing detection rows can never be presented with authoritative zero totals.
        await ReconcileMissingDiskSummaryAsync(cancellationToken);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var cachedGames = await dbContext.CachedGameDetections.AsNoTracking().ToListAsync(cancellationToken);
        var cachedServices = await dbContext.CachedServiceDetections.AsNoTracking().ToListAsync(cancellationToken);

        var games = cachedGames.Select(ToGameCacheInfo).ToList();
        var services = cachedServices.Select(ToServiceCacheInfo).ToList();

        // Every Steam-keyed map below excludes App 0. A Download carrying SteamAppId 0 has no Steam
        // identity (0 is the named-game sentinel on the detection side), so pooling those rows under
        // key 0 would hand one detection row the evicted counts, byte sums, URLs and depot ids of
        // every unrelated App 0 download - and would let AppendMissingPartialEvictedProjectionsAsync
        // synthesize a whole game out of that pooled figure.
        var steamEvictedMap = await dbContext.Downloads
            .Where(d => d.IsEvicted && d.SteamAppId != null && d.SteamAppId > 0 && d.EpicAppId == null)
            .GroupBy(d => d.SteamAppId!.Value)
            .Select(g => new
            {
                Key = g.Key,
                Count = g.Count(),
                Bytes = (ulong)g.Sum(x => x.CacheHitBytes + x.CacheMissBytes)
            })
            .ToDictionaryAsync(x => x.Key, x => (x.Count, x.Bytes), cancellationToken);

        var epicEvictedMap = await dbContext.Downloads
            .Where(d => d.IsEvicted && d.EpicAppId != null)
            .GroupBy(d => d.EpicAppId!)
            .Select(g => new
            {
                Key = g.Key,
                Count = g.Count(),
                Bytes = (ulong)g.Sum(x => x.CacheHitBytes + x.CacheMissBytes)
            })
            .ToDictionaryAsync(x => x.Key, x => (x.Count, x.Bytes), cancellationToken);

        // Service evicted accounting: only NULL-GameName service-residual Downloads (shared/agnostic
        // paths). Named (Blizzard/Riot) games carry GameName, so they are excluded here and counted
        // separately via namedEvictedMap below - otherwise they'd be double-claimed by both the
        // service and the game eviction accounting.
        var serviceEvictedMap = await dbContext.Downloads
            .Where(d => d.IsEvicted && d.SteamAppId == null && d.EpicAppId == null && d.Service != null && d.GameName == null)
            .GroupBy(d => d.Service!.ToLower())
            .Select(g => new
            {
                Key = g.Key,
                Count = g.Count(),
                Bytes = (ulong)g.Sum(x => x.CacheHitBytes + x.CacheMissBytes)
            })
            .ToDictionaryAsync(x => x.Key, x => (x.Count, x.Bytes), cancellationToken);

        // Named (Blizzard/Riot/Xbox) evicted accounting by identity: a download counts under its
        // service and key, so a renamed game's card counts every name, and two editions sharing a
        // title count apart. A download without a key belongs to no card.
        var namedEvictedFlat = await dbContext.Downloads
            .Where(d => d.IsEvicted && d.SteamAppId == null && d.EpicAppId == null && d.Service != null && d.GameName != null
                && (d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId) != null)
            .GroupBy(d => new
            {
                Service = d.Service!.ToLower(),
                GameKey = d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId
            })
            .Select(g => new
            {
                g.Key.Service,
                g.Key.GameKey,
                Count = g.Count(),
                Bytes = (ulong)g.Sum(x => x.CacheHitBytes + x.CacheMissBytes)
            })
            .ToListAsync(cancellationToken);

        var namedEvictedMap = namedEvictedFlat
            .ToDictionary(x => NamedGameKey.For(x.Service, x.GameKey!), x => (x.Count, x.Bytes));

        foreach (var game in games)
        {
            if (game.EpicAppId != null)
            {
                if (epicEvictedMap.TryGetValue(game.EpicAppId, out var epicEntry))
                {
                    game.EvictedDownloadsCount = epicEntry.Count;
                    game.EvictedBytes = epicEntry.Bytes;
                }
            }
            else if (game.SteamAppId == 0 && game.Service != null)
            {
                if (namedEvictedMap.TryGetValue(NamedGameKey.For(game.Service, (game.BattleNetAppId ?? game.RiotAppId ?? game.XboxAppId)!), out var namedEntry))
                {
                    game.EvictedDownloadsCount = namedEntry.Count;
                    game.EvictedBytes = namedEntry.Bytes;
                }
            }
            else if (steamEvictedMap.TryGetValue(game.SteamAppId, out var steamEntry))
            {
                game.EvictedDownloadsCount = steamEntry.Count;
                game.EvictedBytes = steamEntry.Bytes;
            }
        }

        foreach (var service in services)
        {
            var key = service.ServiceName.ToLower();
            if (serviceEvictedMap.TryGetValue(key, out var svcEntry))
            {
                service.EvictedDownloadsCount = svcEntry.Count;
                service.EvictedBytes = svcEntry.Bytes;
            }
        }

        var steamEvictedUrlFlat = await dbContext.LogEntries
            .AsNoTracking()
            .Where(le => le.DownloadId != null
                && le.Download != null
                && le.Download.IsEvicted
                && le.Download.SteamAppId != null
                && le.Download.SteamAppId > 0
                && le.Download.EpicAppId == null)
            .Select(le => new { SteamAppId = le.Download!.SteamAppId!.Value, le.Url })
            .Distinct()
            .ToListAsync(cancellationToken);

        var steamEvictedUrlMap = steamEvictedUrlFlat
            .GroupBy(x => x.SteamAppId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Url).Take(20).ToList());

        var epicEvictedUrlFlat = await dbContext.LogEntries
            .AsNoTracking()
            .Where(le => le.DownloadId != null
                && le.Download != null
                && le.Download.IsEvicted
                && le.Download.EpicAppId != null)
            .Select(le => new { EpicAppId = le.Download!.EpicAppId!, le.Url })
            .Distinct()
            .ToListAsync(cancellationToken);

        var epicEvictedUrlMap = epicEvictedUrlFlat
            .GroupBy(x => x.EpicAppId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Url).Take(20).ToList());

        var serviceEvictedUrlFlat = await dbContext.LogEntries
            .AsNoTracking()
            .Where(le => le.DownloadId != null
                && le.Download != null
                && le.Download.IsEvicted
                && le.Download.SteamAppId == null
                && le.Download.EpicAppId == null
                && le.Download.Service != null
                && le.Download.GameName == null)
            .Select(le => new { le.Download!.Service, le.Url })
            .Distinct()
            .ToListAsync(cancellationToken);

        var serviceEvictedUrlMap = serviceEvictedUrlFlat
            .GroupBy(x => x.Service!.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.Select(x => x.Url).Take(20).ToList());

        var namedEvictedUrlFlat = await dbContext.LogEntries
            .AsNoTracking()
            .Where(le => le.DownloadId != null
                && le.Download != null
                && le.Download.IsEvicted
                && le.Download.SteamAppId == null
                && le.Download.EpicAppId == null
                && le.Download.Service != null
                && le.Download.GameName != null
                && (le.Download.BattleNetAppId ?? le.Download.RiotAppId ?? le.Download.XboxAppId) != null)
            .Select(le => new
            {
                le.Download!.Service,
                GameKey = le.Download.BattleNetAppId ?? le.Download.RiotAppId ?? le.Download.XboxAppId,
                le.Url
            })
            .Distinct()
            .ToListAsync(cancellationToken);

        var namedEvictedUrlMap = namedEvictedUrlFlat
            .GroupBy(x => NamedGameKey.For(x.Service, x.GameKey!))
            .ToDictionary(g => g.Key, g => g.Select(x => x.Url).Distinct().Take(20).ToList());

        var steamEvictedDepotFlat = await dbContext.Downloads
            .AsNoTracking()
            .Where(d => d.IsEvicted && d.SteamAppId != null && d.SteamAppId > 0 && d.EpicAppId == null && d.DepotId != null)
            .Select(d => new { SteamAppId = d.SteamAppId!.Value, DepotId = (uint)d.DepotId!.Value })
            .Distinct()
            .ToListAsync(cancellationToken);

        var steamEvictedDepotMap = steamEvictedDepotFlat
            .GroupBy(x => x.SteamAppId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.DepotId).ToList());

        foreach (var game in games)
        {
            if (game.EpicAppId != null)
            {
                if (epicEvictedUrlMap.TryGetValue(game.EpicAppId, out var epicUrls))
                {
                    game.EvictedSampleUrls = epicUrls;
                }
            }
            else if (game.SteamAppId == 0 && game.Service != null)
            {
                // Named (Blizzard/Riot/Xbox) game: no depots; sample URLs by the game's identity.
                if (namedEvictedUrlMap.TryGetValue(NamedGameKey.For(game.Service, (game.BattleNetAppId ?? game.RiotAppId ?? game.XboxAppId)!), out var namedUrls))
                {
                    game.EvictedSampleUrls = namedUrls;
                }
            }
            else
            {
                if (steamEvictedUrlMap.TryGetValue(game.SteamAppId, out var steamUrls))
                {
                    game.EvictedSampleUrls = steamUrls;
                }

                if (steamEvictedDepotMap.TryGetValue(game.SteamAppId, out var depotIds))
                {
                    game.EvictedDepotIds = depotIds;
                }
            }
        }

        foreach (var service in services)
        {
            var key = service.ServiceName.ToLower();
            if (serviceEvictedUrlMap.TryGetValue(key, out var svcUrls))
            {
                service.EvictedSampleUrls = svcUrls;
            }
        }

        // Response-only synthetics for partial evictions that have no persisted detection row.
        // Fully-evicted entities stay owned by RecoverEvicted*; do not invent full-eviction rows here.
        await AppendMissingPartialEvictedProjectionsAsync(
            dbContext,
            games,
            services,
            steamEvictedMap,
            epicEvictedMap,
            serviceEvictedMap,
            namedEvictedMap,
            steamEvictedUrlMap,
            epicEvictedUrlMap,
            serviceEvictedUrlMap,
            namedEvictedUrlMap,
            steamEvictedDepotMap,
            cancellationToken);

        await EnrichImageUrlsAsync(dbContext, games, cancellationToken);

        var (diskSummary, summaryComputedAt, unmappedServices) = await LoadDetectionSummaryAsync(dbContext, cancellationToken);

        // A full scan that claimed nothing still measured what is unclaimed, and that is the run
        // whose remainder covers the whole cache. Returning null on the row counts alone would
        // leave that bucket in the database with no way to reach the panel.
        if (games.Count == 0 && services.Count == 0 && unmappedServices == null)
        {
            return null;
        }

        var lastDetectedTime = DateTime.MinValue;
        if (cachedGames.Count > 0)
        {
            lastDetectedTime = cachedGames.Max(g => g.LastDetectedUtc);
        }

        if (cachedServices.Count > 0)
        {
            var servicesMaxTime = cachedServices.Max(s => s.LastDetectedUtc);
            if (servicesMaxTime > lastDetectedTime)
            {
                lastDetectedTime = servicesMaxTime;
            }
        }

        // Synthetics-only responses have no persisted LastDetectedUtc. StartTime is the
        // operation-envelope field both API call sites ship to the client — leave DateTime.MinValue
        // and they serialize 0001-01-01. UtcNow avoids that leak; scan staleness uses
        // SummaryComputedAtUtc / IsDetectionSummaryStaleAsync independently.
        if (lastDetectedTime == DateTime.MinValue)
        {
            lastDetectedTime = DateTime.UtcNow;
        }

        var loadedStageKey = games.Count > 0 && services.Count > 0
            ? "signalr.gameDetect.loaded.gamesAndServices"
            : "signalr.gameDetect.loaded.gamesOnly";

        // Active tallies exclude zero-file partial synthetics so dashboard/UI "detected" counts
        // are not inflated by response-only eviction projections.
        var activeGames = games.Count(g => !g.IsEvicted && g.CacheFilesFound > 0);
        var activeServices = services.Count(s => !s.IsEvicted && s.CacheFilesFound > 0);
        var steamCount = games.Count(g =>
            string.IsNullOrEmpty(g.EpicAppId) && !g.IsEvicted && g.CacheFilesFound > 0);
        var epicCount = games.Count(g =>
            !string.IsNullOrEmpty(g.EpicAppId) && !g.IsEvicted && g.CacheFilesFound > 0);
        var evictedCount = games.Count(g => g.IsEvicted || g.EvictedDownloadsCount > 0);
        _logger.LogDebug(
            "[GameDetection] === Detection Summary (cache load) === Steam: {Steam} | Epic: {Epic} | Total: {Total} | Evicted: {Evicted}",
            steamCount,
            epicCount,
            steamCount + epicCount,
            evictedCount);

        // Synthetics-only (no persisted detection rows) never produces a CachedDetectionSummary —
        // supply honest zeros so Build can succeed. Persisted rows without a summary remain an
        // integrity fault: leave diskSummary null and let CachedDetectionResponseBuilder throw.
        if (cachedGames.Count == 0 && cachedServices.Count == 0)
        {
            diskSummary ??= new IdentifiedCacheAggregate(0, 0, 0, 0, 0);
        }

        return new DetectionOperationResponse
        {
            OperationId = Guid.Empty,
            StartTime = lastDetectedTime,
            Status = OperationStatus.Completed,
            Message = loadedStageKey,
            Games = games,
            Services = services,
            TotalGamesDetected = activeGames,
            TotalServicesDetected = activeServices,
            DiskSummary = diskSummary,
            SummaryComputedAtUtc = summaryComputedAt,
            UnmappedServices = unmappedServices
        };
    }

    /// <summary>
    /// Appends response-only <see cref="GameCacheInfo"/> / <see cref="ServiceCacheInfo"/> entries for
    /// entities that have byte-backed evicted Downloads AND a byte-backed live sibling, but no
    /// matching persisted detection row. Keeps Evicted Items populated after an eviction scan
    /// without promoting partials via <c>RecoverEvicted*</c> (which must stay full-eviction-only).
    /// </summary>
    private static async Task AppendMissingPartialEvictedProjectionsAsync(
        AppDbContext dbContext,
        List<GameCacheInfo> games,
        List<ServiceCacheInfo> services,
        Dictionary<long, (int Count, ulong Bytes)> steamEvictedMap,
        Dictionary<string, (int Count, ulong Bytes)> epicEvictedMap,
        Dictionary<string, (int Count, ulong Bytes)> serviceEvictedMap,
        Dictionary<NamedGameKey, (int Count, ulong Bytes)> namedEvictedMap,
        Dictionary<long, List<string>> steamEvictedUrlMap,
        Dictionary<string, List<string>> epicEvictedUrlMap,
        Dictionary<string, List<string>> serviceEvictedUrlMap,
        Dictionary<NamedGameKey, List<string>> namedEvictedUrlMap,
        Dictionary<long, List<uint>> steamEvictedDepotMap,
        CancellationToken cancellationToken)
    {
        var existingSteamIds = games
            .Where(g => g.EpicAppId == null && g.SteamAppId > 0)
            .Select(g => g.SteamAppId)
            .ToHashSet();
        var existingEpicIds = games
            .Where(g => g.EpicAppId != null)
            .Select(g => g.EpicAppId!)
            .ToHashSet(StringComparer.Ordinal);
        var existingNamedKeys = games
            .Where(g => g.SteamAppId == 0 && g.Service != null && g.EpicAppId == null)
            .Select(g => NamedGameKey.For(g.Service!, (g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId)!))
            .ToHashSet();
        var existingServiceKeys = services
            .Select(s => s.ServiceName.ToLower())
            .ToHashSet(StringComparer.Ordinal);

        var missingSteamIds = steamEvictedMap.Keys.Where(id => !existingSteamIds.Contains(id)).ToList();
        var missingEpicIds = epicEvictedMap.Keys.Where(id => !existingEpicIds.Contains(id)).ToList();
        var missingNamedKeys = namedEvictedMap.Keys.Where(k => !existingNamedKeys.Contains(k)).ToList();
        var missingServiceKeys = serviceEvictedMap.Keys
            .Where(k => !existingServiceKeys.Contains(k))
            .ToList();

        if (missingSteamIds.Count == 0
            && missingEpicIds.Count == 0
            && missingNamedKeys.Count == 0
            && missingServiceKeys.Count == 0)
        {
            return;
        }

        // Partial predicate: byte-backed live sibling (same veto RecoverEvicted* uses). Zero-byte
        // !IsEvicted siblings do not make an entity partial. The Steam arm repeats the App 0
        // exclusion its caller applies, so the query states its own identity rule rather than
        // relying on the shape of the id list handed to it.
        var partialSteamIds = missingSteamIds.Count == 0
            ? new List<long>()
            : await dbContext.Downloads
                .AsNoTracking()
                .Where(d => d.SteamAppId != null
                         && d.SteamAppId > 0
                         && d.EpicAppId == null
                         && missingSteamIds.Contains(d.SteamAppId.Value)
                         && !d.IsEvicted
                         && (d.CacheHitBytes > 0 || d.CacheMissBytes > 0))
                .Select(d => d.SteamAppId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken);

        var partialEpicIds = missingEpicIds.Count == 0
            ? new List<string>()
            : await dbContext.Downloads
                .AsNoTracking()
                .Where(d => d.EpicAppId != null
                         && missingEpicIds.Contains(d.EpicAppId)
                         && !d.IsEvicted
                         && (d.CacheHitBytes > 0 || d.CacheMissBytes > 0))
                .Select(d => d.EpicAppId!)
                .Distinct()
                .ToListAsync(cancellationToken);

        var partialServiceKeys = missingServiceKeys.Count == 0
            ? new List<string>()
            : await dbContext.Downloads
                .AsNoTracking()
                .Where(d => d.SteamAppId == null
                         && d.EpicAppId == null
                         && d.Service != null
                         && d.GameName == null
                         && missingServiceKeys.Contains(d.Service.ToLower())
                         && !d.IsEvicted
                         && (d.CacheHitBytes > 0 || d.CacheMissBytes > 0))
                .Select(d => d.Service!.ToLower())
                .Distinct()
                .ToListAsync(cancellationToken);

        // Coarse SQL pre-filter on the missing named services (same pattern as the
        // Steam/Epic/service arms). Exact identity membership stays in memory.
        var missingNamedServices = missingNamedKeys
            .Select(k => k.Service)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var partialNamedFlat = missingNamedKeys.Count == 0
            ? new List<NamedGameKey>()
            : (await dbContext.Downloads
                .AsNoTracking()
                .Where(d => d.SteamAppId == null
                         && d.EpicAppId == null
                         && d.Service != null
                         && d.GameName != null
                         && (d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId) != null
                         && missingNamedServices.Contains(d.Service.ToLower())
                         && !d.IsEvicted
                         && (d.CacheHitBytes > 0 || d.CacheMissBytes > 0))
                .Select(d => new
                {
                    Service = d.Service!.ToLower(),
                    GameKey = d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId
                })
                .Distinct()
                .ToListAsync(cancellationToken))
                .Select(x => NamedGameKey.For(x.Service, x.GameKey!))
                .Where(k => missingNamedKeys.Contains(k))
                .Distinct()
                .ToList();

        if (partialSteamIds.Count > 0)
        {
            var steamIdentity = await dbContext.Downloads
                .AsNoTracking()
                .Where(d => d.SteamAppId != null
                         && d.SteamAppId > 0
                         && d.EpicAppId == null
                         && partialSteamIds.Contains(d.SteamAppId.Value))
                .GroupBy(d => d.SteamAppId!.Value)
                .Select(g => new
                {
                    SteamAppId = g.Key,
                    GameName = g.Max(d => d.GameName),
                    Service = g.Min(d => d.Service),
                    Datasource = g.Min(d => d.Datasource)
                })
                .ToListAsync(cancellationToken);

            foreach (var row in steamIdentity)
            {
                var (count, bytes) = steamEvictedMap[row.SteamAppId];
                steamEvictedUrlMap.TryGetValue(row.SteamAppId, out var urls);
                steamEvictedDepotMap.TryGetValue(row.SteamAppId, out var depots);
                games.Add(new GameCacheInfo
                {
                    SteamAppId = row.SteamAppId,
                    GameName = row.GameName ?? "Unknown",
                    // Downloads.SteamAppId is only ever an owning app from a depot mapping.
                    IsUnresolvedDepot = false,
                    Service = row.Service ?? "steam",
                    CacheFilesFound = 0,
                    TotalSizeBytes = 0,
                    IsEvicted = false,
                    EvictedDownloadsCount = count,
                    EvictedBytes = bytes,
                    EvictedSampleUrls = urls ?? [],
                    EvictedDepotIds = depots ?? [],
                    Datasources = string.IsNullOrEmpty(row.Datasource)
                        ? []
                        : [row.Datasource]
                });
            }
        }

        if (partialEpicIds.Count > 0)
        {
            var epicIdentity = await dbContext.Downloads
                .AsNoTracking()
                .Where(d => d.EpicAppId != null && partialEpicIds.Contains(d.EpicAppId))
                .GroupBy(d => d.EpicAppId!)
                .Select(g => new
                {
                    EpicAppId = g.Key,
                    GameName = g.Max(d => d.GameName),
                    Service = g.Min(d => d.Service),
                    Datasource = g.Min(d => d.Datasource)
                })
                .ToListAsync(cancellationToken);

            foreach (var row in epicIdentity)
            {
                var (count, bytes) = epicEvictedMap[row.EpicAppId];
                epicEvictedUrlMap.TryGetValue(row.EpicAppId, out var urls);
                games.Add(new GameCacheInfo
                {
                    SteamAppId = 0,
                    EpicAppId = row.EpicAppId,
                    GameName = row.GameName ?? "Unknown",
                    IsUnresolvedDepot = false,
                    Service = row.Service ?? "epicgames",
                    CacheFilesFound = 0,
                    TotalSizeBytes = 0,
                    IsEvicted = false,
                    EvictedDownloadsCount = count,
                    EvictedBytes = bytes,
                    EvictedSampleUrls = urls ?? [],
                    Datasources = string.IsNullOrEmpty(row.Datasource)
                        ? []
                        : [row.Datasource]
                });
            }
        }

        if (partialNamedFlat.Count > 0)
        {
            var namedKeySet = partialNamedFlat.ToHashSet();
            var partialNamedServices = partialNamedFlat
                .Select(k => k.Service)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var namedIdentity = await dbContext.Downloads
                .AsNoTracking()
                .Where(d => d.SteamAppId == null
                         && d.EpicAppId == null
                         && d.Service != null
                         && d.GameName != null
                         && (d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId) != null
                         && partialNamedServices.Contains(d.Service.ToLower()))
                .GroupBy(d => new
                {
                    Service = d.Service!.ToLower(),
                    GameName = d.GameName!,
                    d.BattleNetAppId,
                    d.RiotAppId,
                    d.XboxAppId
                })
                .Select(g => new
                {
                    g.Key.Service,
                    g.Key.GameName,
                    g.Key.BattleNetAppId,
                    g.Key.RiotAppId,
                    g.Key.XboxAppId,
                    DisplayService = g.Min(d => d.Service),
                    Datasource = g.Min(d => d.Datasource),
                    LastStartTimeUtc = g.Max(d => d.StartTimeUtc)
                })
                .ToListAsync(cancellationToken);

            // One card per identity: a renamed game's names fold into one card under its newest name.
            var namedIdentityGroups = namedIdentity.GroupBy(row => NamedGameKey.For(row.Service, (row.BattleNetAppId ?? row.RiotAppId ?? row.XboxAppId)!));
            foreach (var group in namedIdentityGroups)
            {
                var key = group.Key;
                if (!namedKeySet.Contains(key) || !namedEvictedMap.TryGetValue(key, out var entry))
                {
                    continue;
                }

                var row = group.MaxBy(name => name.LastStartTimeUtc)!;
                namedEvictedUrlMap.TryGetValue(key, out var urls);
                games.Add(new GameCacheInfo
                {
                    SteamAppId = 0,
                    GameName = row.GameName,
                    BattleNetAppId = row.BattleNetAppId,
                    RiotAppId = row.RiotAppId,
                    XboxAppId = row.XboxAppId,
                    IsUnresolvedDepot = false,
                    Service = row.DisplayService ?? row.Service,
                    CacheFilesFound = 0,
                    TotalSizeBytes = 0,
                    IsEvicted = false,
                    EvictedDownloadsCount = entry.Count,
                    EvictedBytes = entry.Bytes,
                    EvictedSampleUrls = urls ?? [],
                    Datasources = string.IsNullOrEmpty(row.Datasource)
                        ? []
                        : [row.Datasource]
                });
            }
        }

        if (partialServiceKeys.Count > 0)
        {
            var serviceIdentity = await dbContext.Downloads
                .AsNoTracking()
                .Where(d => d.SteamAppId == null
                         && d.EpicAppId == null
                         && d.Service != null
                         && d.GameName == null
                         && partialServiceKeys.Contains(d.Service.ToLower()))
                .GroupBy(d => d.Service!.ToLower())
                .Select(g => new
                {
                    Key = g.Key,
                    DisplayName = g.Min(d => d.Service)!,
                    Datasource = g.Min(d => d.Datasource)
                })
                .ToListAsync(cancellationToken);

            foreach (var row in serviceIdentity)
            {
                if (!serviceEvictedMap.TryGetValue(row.Key, out var entry))
                {
                    continue;
                }

                serviceEvictedUrlMap.TryGetValue(row.Key, out var urls);
                services.Add(new ServiceCacheInfo
                {
                    ServiceName = row.DisplayName,
                    CacheFilesFound = 0,
                    TotalSizeBytes = 0,
                    IsEvicted = false,
                    EvictedDownloadsCount = entry.Count,
                    EvictedBytes = entry.Bytes,
                    EvictedSampleUrls = urls ?? [],
                    Datasources = string.IsNullOrEmpty(row.Datasource)
                        ? []
                        : [row.Datasource]
                });
            }
        }
    }

    /// <summary>
    /// Rebuilds the derived singleton summary only when it is missing and detection rows exist.
    /// Used during application startup and as a read-path repair for older databases.
    /// </summary>
    /// <returns>True when a missing summary was rebuilt.</returns>
    public async Task<bool> ReconcileMissingDiskSummaryAsync(
        CancellationToken cancellationToken = default)
    {
        await _summaryRefreshLock.WaitAsync(cancellationToken);
        try
        {
            bool hasDetectionRows;
            await using (var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken))
            {
                var summaryExists = await dbContext.CachedDetectionSummaries
                    .AsNoTracking()
                    .AnyAsync(s => s.Id == CachedDetectionSummary.SingletonId, cancellationToken);
                if (summaryExists)
                {
                    return false;
                }

                hasDetectionRows = await dbContext.CachedGameDetections
                    .AsNoTracking()
                    .AnyAsync(cancellationToken);
                if (!hasDetectionRows)
                {
                    hasDetectionRows = await dbContext.CachedServiceDetections
                        .AsNoTracking()
                        .AnyAsync(cancellationToken);
                }
            }

            if (!hasDetectionRows)
            {
                return false;
            }

            await RefreshDiskSummaryCoreAsync(cancellationToken);
            _logger.LogInformation(
                "[GameDetection] Rebuilt missing cached detection summary from persisted detection rows");
            return true;
        }
        finally
        {
            _summaryRefreshLock.Release();
        }
    }

    /// <summary>
    /// Re-aggregates the singleton summary row from the sizes already persisted on the detection
    /// rows, zeroing rows the eviction flow has since marked evicted. Touches no cache file.
    /// Runs after detection mutations and when a read discovers that the derived row is missing.
    /// </summary>
    public async Task RefreshDiskSummaryAsync(
        CancellationToken cancellationToken = default)
    {
        await _summaryRefreshLock.WaitAsync(cancellationToken);
        try
        {
            await RefreshDiskSummaryCoreAsync(cancellationToken);
        }
        finally
        {
            _summaryRefreshLock.Release();
        }
    }

    /// <summary>
    /// Stores the per-service totals for cache files no detection row claims on the singleton
    /// summary row. Pass null for an incremental scan: it measures no cache index, and keeping the
    /// previous full scan's figures beside freshly saved detection rows would report a stale
    /// remainder as if it had just been measured.
    /// </summary>
    public async Task SaveUnmappedServicesAsync(
        IReadOnlyList<UnmappedService>? unmappedServices,
        CancellationToken cancellationToken = default)
    {
        await _summaryRefreshLock.WaitAsync(cancellationToken);
        try
        {
            await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

            var summary = await dbContext.CachedDetectionSummaries
                .FirstOrDefaultAsync(s => s.Id == CachedDetectionSummary.SingletonId, cancellationToken);

            if (summary == null)
            {
                // A full scan that matched nothing leaves no summary row (RefreshDiskSummaryCoreAsync
                // clears it), and that scan is exactly the one with unmapped totals worth reporting.
                if (unmappedServices == null)
                {
                    return;
                }

                summary = new CachedDetectionSummary { Id = CachedDetectionSummary.SingletonId };
                dbContext.CachedDetectionSummaries.Add(summary);
            }

            summary.UnmappedServicesJson = unmappedServices == null
                ? null
                : JsonSerializer.Serialize(unmappedServices);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _summaryRefreshLock.Release();
        }
    }

    private async Task RefreshDiskSummaryCoreAsync(CancellationToken cancellationToken)
    {
        // A scan save un-evicts a row and stores its new size. Zeroing from a read taken before that save
        // would overwrite the size, so this read and the save below run under the detection-row lock.
        await DetectionRowWriteLock.WaitAsync(cancellationToken);
        try
        {
            await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            var cachedGames = await dbContext.CachedGameDetections.OrderBy(g => g.Id).ToListAsync(cancellationToken);
            var cachedServices = await dbContext.CachedServiceDetections.OrderBy(s => s.Id).ToListAsync(cancellationToken);

            if (cachedGames.Count == 0 && cachedServices.Count == 0)
            {
                // The singleton summary row also carries UnmappedServicesJson - the Unmapped
                // bucket the last FULL scan measured. A cache holding only unrecognized content
                // legitimately has zero games and services while that bucket is non-empty, and
                // deleting the row here (this refresh runs on every scan, incremental included)
                // wiped the Unmapped section. Zero the aggregates and keep the bucket instead.
                await ClearDetectionSummaryPreservingUnmappedAsync(dbContext, cancellationToken);
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Sizes come from the last scan that measured them: detection already resolved which row
            // owns each shared cache file, so re-deriving sizes here would only repeat that work.
            // Eviction is the one state change this refresh knows about, so an evicted row drops to
            // zero and a partially evicted row keeps its scanned size until the next full detection.
            ulong gameBytes = 0;
            var activeGameCount = 0;

            foreach (var cached in cachedGames)
            {
                if (cached.IsEvicted)
                {
                    cached.TotalSizeBytes = 0;
                    continue;
                }

                gameBytes += cached.TotalSizeBytes;
                if (cached.TotalSizeBytes > 0)
                {
                    activeGameCount++;
                }
            }

            ulong serviceBytes = 0;
            var activeServiceCount = 0;

            foreach (var cached in cachedServices)
            {
                if (cached.IsEvicted)
                {
                    cached.TotalSizeBytes = 0;
                    continue;
                }

                serviceBytes += cached.TotalSizeBytes;
                if (cached.TotalSizeBytes > 0)
                {
                    activeServiceCount++;
                }
            }

            var aggregate = new IdentifiedCacheAggregate(
                gameBytes + serviceBytes,
                gameBytes,
                serviceBytes,
                activeGameCount,
                activeServiceCount);

            await UpsertDetectionSummaryAsync(dbContext, aggregate, cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "[GameDetection] Refreshed disk summary: {GameCount} games ({GameGb:F2} GB), {ServiceCount} services ({ServiceGb:F2} GB), {IdentifiedGb:F2} GB identified total",
                aggregate.ActiveGameCount,
                aggregate.GameBytes / 1_073_741_824.0,
                aggregate.ActiveServiceCount,
                aggregate.ServiceBytes / 1_073_741_824.0,
                aggregate.TotalBytes / 1_073_741_824.0);
        }
        finally
        {
            DetectionRowWriteLock.Release();
        }
    }

    private static async Task<(IdentifiedCacheAggregate? Aggregate, DateTime? ComputedAtUtc, List<UnmappedService>? UnmappedServices)> LoadDetectionSummaryAsync(
        AppDbContext dbContext,
        CancellationToken cancellationToken)
    {
        var summary = await dbContext.CachedDetectionSummaries
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == CachedDetectionSummary.SingletonId, cancellationToken);

        if (summary == null)
        {
            return (null, null, null);
        }

        return (
            new IdentifiedCacheAggregate(
                summary.IdentifiedCacheBytes,
                summary.GamesOnDiskBytes,
                summary.IdentifiedServiceBytes,
                summary.GamesOnDiskCount,
                summary.IdentifiedServiceCount),
            summary.ComputedAtUtc,
            string.IsNullOrEmpty(summary.UnmappedServicesJson)
                ? null
                : JsonSerializer.Deserialize<List<UnmappedService>>(summary.UnmappedServicesJson));
    }

    private static async Task UpsertDetectionSummaryAsync(
        AppDbContext dbContext,
        IdentifiedCacheAggregate aggregate,
        CancellationToken cancellationToken)
    {
        var summary = await dbContext.CachedDetectionSummaries
            .FirstOrDefaultAsync(s => s.Id == CachedDetectionSummary.SingletonId, cancellationToken);

        if (summary == null)
        {
            summary = new CachedDetectionSummary { Id = CachedDetectionSummary.SingletonId };
            dbContext.CachedDetectionSummaries.Add(summary);
        }

        summary.GamesOnDiskBytes = aggregate.GameBytes;
        summary.GamesOnDiskCount = aggregate.ActiveGameCount;
        summary.IdentifiedCacheBytes = aggregate.TotalBytes;
        summary.IdentifiedServiceBytes = aggregate.ServiceBytes;
        summary.IdentifiedServiceCount = aggregate.ActiveServiceCount;
        summary.ComputedAtUtc = DateTime.UtcNow;
    }

    private static async Task ClearDetectionSummaryAsync(
        AppDbContext dbContext,
        CancellationToken cancellationToken)
    {
        await dbContext.CachedDetectionSummaries
            .Where(s => s.Id == CachedDetectionSummary.SingletonId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    /// Zero-rows variant of <see cref="ClearDetectionSummaryAsync"/>: keeps the summary row
    /// alive when it still holds a measured unmapped bucket, zeroing only the aggregates.
    /// A row with no bucket is deleted exactly as before.
    /// </summary>
    private static async Task ClearDetectionSummaryPreservingUnmappedAsync(
        AppDbContext dbContext,
        CancellationToken cancellationToken)
    {
        var summary = await dbContext.CachedDetectionSummaries
            .FirstOrDefaultAsync(s => s.Id == CachedDetectionSummary.SingletonId, cancellationToken);
        if (summary == null)
        {
            return;
        }

        if (string.IsNullOrEmpty(summary.UnmappedServicesJson))
        {
            await ClearDetectionSummaryAsync(dbContext, cancellationToken);
            return;
        }

        summary.GamesOnDiskBytes = 0;
        summary.GamesOnDiskCount = 0;
        summary.IdentifiedCacheBytes = 0;
        summary.IdentifiedServiceBytes = 0;
        summary.IdentifiedServiceCount = 0;
        summary.ComputedAtUtc = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task InvalidateCacheAsync(CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        await dbContext.CachedGameDetections.ExecuteDeleteAsync(cancellationToken);
        await dbContext.CachedServiceDetections.ExecuteDeleteAsync(cancellationToken);
        await ClearDetectionSummaryAsync(dbContext, cancellationToken);
        _logger.LogInformation(
            "[GameDetection] Cache invalidated - all cached games and services deleted from database");
    }

    /// <summary>
    /// Keys loaded detection rows by game, keeping a live row first and then the lowest Id, and marking every
    /// other row of that key for deletion in the caller's next save. A pair stored before the writers
    /// were serialized would otherwise fail every lookup of that game.
    /// </summary>
    internal static Dictionary<TKey, CachedGameDetection> KeepOneRowPerKey<TKey>(
        AppDbContext dbContext,
        List<CachedGameDetection> rows,
        Func<CachedGameDetection, TKey> keyOf)
        where TKey : notnull
    {
        var kept = new Dictionary<TKey, CachedGameDetection>();
        foreach (var row in rows.OrderBy(r => r.IsEvicted).ThenBy(r => r.Id))
        {
            if (!kept.TryAdd(keyOf(row), row))
            {
                dbContext.CachedGameDetections.Remove(row);
            }
        }

        return kept;
    }

    public async Task SaveGamesAsync(
        List<GameCacheInfo> games,
        bool incremental,
        CancellationToken cancellationToken = default)
    {
        await DetectionRowWriteLock.WaitAsync(cancellationToken);
        try
        {
            await SaveGamesCoreAsync(games, incremental, cancellationToken);
        }
        finally
        {
            DetectionRowWriteLock.Release();
        }
    }

    private async Task SaveGamesCoreAsync(
        List<GameCacheInfo> games,
        bool incremental,
        CancellationToken cancellationToken)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        // Collapse an empty EpicAppId to null before anything below classifies these rows. Every
        // bucket test in this method compares the column against null, while the identity rule in
        // GamesOnDiskCalculator.GetGameKey that produced the incoming list treats an empty id as a
        // named game. Left as "", such a row takes the Epic arm here and two things break: the
        // GroupBy on EpicAppId collapses every empty-id game into a single surviving entry, and the
        // row persists as (SteamAppId 0, EpicAppId ""), which the unique
        // IX_CachedGameDetection_SteamAppId_EpicAppId index treats as one reusable slot instead of
        // letting PostgreSQL's NULLS-DISTINCT semantics keep the rows apart. Normalizing once here
        // makes every null test below agree with the identity rule.
        foreach (var game in games)
        {
            if (game.EpicAppId != null && game.EpicAppId.Length == 0)
            {
                game.EpicAppId = null;
            }
        }

        // Drop a service-scoped game that carries no Steam id, no Epic id and no name. GameName is a
        // non-nullable string on both GameCacheInfo and CachedGameDetection, so an empty name cannot
        // be collapsed to null the way an empty EpicAppId is; the row has to go instead. Left in, it
        // fails the IsNamed test below, takes the Steam arm, and claims the SteamAppId 0 slot in
        // existingSteamDict - overwriting an unrelated App-0 row's service, sizes and paths - even
        // though the detection queries that produced it selected it as a named game on a
        // "GameName IS NOT NULL" test. With no id and no title there is nothing to key on and
        // nothing to display, so keeping it can only cost another game its row.
        var incomingCount = games.Count;
        games = games
            .Where(g => !(g.EpicAppId == null
                          && g.SteamAppId == 0
                          && g.Service != null
                          && string.IsNullOrWhiteSpace(g.GameName)))
            .ToList();

        if (games.Count < incomingCount)
        {
            _logger.LogWarning(
                "[GameDetection] Dropped {Dropped} detected games that carried no app id and no name",
                incomingCount - games.Count);
        }

        // Discriminator for named (Blizzard/Riot/Xbox) games: SteamAppId==0 && EpicAppId==null && Service != null
        // && GameName != "". These have no Steam AppId and no Epic AppId; identity is NamedGameKey.For.
        static bool IsNamed(GameCacheInfo g) =>
            g.EpicAppId == null && g.SteamAppId == 0 && g.Service != null && g.GameName != "";

        // A named game is identified by its service and key alone, so a named result without a key
        // has no row to land in and is not stored.
        foreach (var keyless in games.Where(g => IsNamed(g) && string.IsNullOrWhiteSpace(g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId)))
        {
            _logger.LogDebug("[GameDetection] Skipped a detected {Service} game that carried no game key", keyless.Service);
        }

        games = games.Where(g => !IsNamed(g) || !string.IsNullOrWhiteSpace(g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId)).ToList();

        // An unknown depot carries its depot number in SteamAppId, so a Steam row is keyed on
        // (SteamAppId, IsUnresolvedDepot) to keep it apart from an app with the same number.
        if (!incremental)
        {
            var incomingSteamKeys = games
                .Where(g => g.EpicAppId == null && !IsNamed(g))
                .Select(g => (g.SteamAppId, g.IsUnresolvedDepot))
                .ToHashSet();
            var incomingEpicIds = games.Where(g => g.EpicAppId != null).Select(g => g.EpicAppId!).ToList();
            // Named identities present in this scan, so the non-incremental delete below preserves
            // them. A row of an edition that is gone is deleted even when another edition of the same
            // title is still detected.
            var incomingNamedKeys = games
                .Where(IsNamed)
                .Select(g => NamedGameKey.For(g.Service!, (g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId)!))
                .ToHashSet();

            // Materialize candidate-for-deletion rows, then filter named and Steam rows in memory (EF
            // can't translate the composite named identity or (SteamAppId, unknown) HashSet
            // membership) so incoming named and Steam games are preserved exactly like Epic.
            var deletionCandidates = await dbContext.CachedGameDetections
                .Where(g => !g.IsEvicted
                    && (g.EpicAppId == null || !incomingEpicIds.Contains(g.EpicAppId!)))
                .Select(g => new { g.Id, g.SteamAppId, g.EpicAppId, g.Service, GameKey = g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId, g.GameName, g.IsUnresolvedDepot })
                .ToListAsync(cancellationToken);

            var idsToDelete = deletionCandidates
                .Where(g => g.EpicAppId != null
                    || (g.SteamAppId == 0 && g.Service != null && g.GameName != ""
                        ? !incomingNamedKeys.Contains(NamedGameKey.For(g.Service!, g.GameKey!))
                        : !incomingSteamKeys.Contains((g.SteamAppId, g.IsUnresolvedDepot))))
                .Select(g => g.Id)
                .ToList();

            if (idsToDelete.Count > 0)
            {
                await dbContext.CachedGameDetections
                    .Where(g => idsToDelete.Contains(g.Id))
                    .ExecuteDeleteAsync(cancellationToken);
            }
        }

        var steamGames = games.Where(g => g.EpicAppId == null && !IsNamed(g)).ToList();
        var epicGames = games.Where(g => g.EpicAppId != null).ToList();
        var namedGames = games.Where(IsNamed).ToList();

        var uniqueSteamGames = steamGames
            .GroupBy(g => (g.SteamAppId, IsUnknown: g.IsUnresolvedDepot))
            .Select(group => group.Last())
            .ToList();

        var uniqueEpicGames = epicGames
            .GroupBy(g => g.EpicAppId!)
            .Select(group => group.Last())
            .ToList();

        var uniqueNamedGames = namedGames
            .GroupBy(g => NamedGameKey.For(g.Service!, (g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId)!))
            .Select(group => group.Last())
            .ToList();

        var uniqueGames = uniqueSteamGames
            .Concat(uniqueEpicGames)
            .Concat(uniqueNamedGames)
            .ToList();

        if (uniqueGames.Count < games.Count)
        {
            _logger.LogWarning(
                "[GameDetection] Removed {DuplicateCount} duplicate entries from detection results ({Steam} Steam, {Epic} Epic, {Named} named unique)",
                games.Count - uniqueGames.Count,
                uniqueSteamGames.Count,
                uniqueEpicGames.Count,
                uniqueNamedGames.Count);
        }

        var now = DateTime.UtcNow;
        var incomingSteamAppIds = uniqueSteamGames.Select(g => g.SteamAppId).ToList();
        var existingSteamDict = incomingSteamAppIds.Count == 0
            ? new Dictionary<(long SteamAppId, bool IsUnknown), CachedGameDetection>()
            : KeepOneRowPerKey(
                dbContext,
                await dbContext.CachedGameDetections
                    .Where(g => g.EpicAppId == null
                        && !(g.SteamAppId == 0 && g.Service != null && g.GameName != "")
                        && incomingSteamAppIds.Contains(g.SteamAppId))
                    .ToListAsync(cancellationToken),
                g => (g.SteamAppId, IsUnknown: g.IsUnresolvedDepot));

        var incomingEpicAppIds = uniqueEpicGames.Select(g => g.EpicAppId!).ToList();
        var existingEpicDict = incomingEpicAppIds.Count == 0
            ? new Dictionary<string, CachedGameDetection>()
            : KeepOneRowPerKey(
                dbContext,
                await dbContext.CachedGameDetections
                    .Where(g => g.EpicAppId != null && incomingEpicAppIds.Contains(g.EpicAppId!))
                    .ToListAsync(cancellationToken),
                g => g.EpicAppId!);

        // Existing named rows by identity, so two editions sharing a title keep both rows. EF can't
        // key a dictionary on a composite from SQL, so we pull the candidate rows (services in the
        // incoming set) and build the dict in memory. A stored named row without a key matches no
        // result, so the save removes it rather than leave it as a second card of its game.
        var incomingNamedServices = uniqueNamedGames.Select(g => g.Service!.ToLower()).Distinct().ToList();
        var existingNamedDict = new Dictionary<NamedGameKey, CachedGameDetection>();
        if (incomingNamedServices.Count > 0)
        {
            var storedNamedRows = await dbContext.CachedGameDetections
                .Where(g => g.EpicAppId == null
                    && g.SteamAppId == 0
                    && g.Service != null
                    && g.GameName != ""
                    && incomingNamedServices.Contains(g.Service!.ToLower()))
                .ToListAsync(cancellationToken);
            dbContext.CachedGameDetections.RemoveRange(storedNamedRows.Where(g => (g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId) == null));
            existingNamedDict = KeepOneRowPerKey(
                dbContext,
                storedNamedRows.Where(g => (g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId) != null).ToList(),
                g => NamedGameKey.For(g.Service!, (g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId)!));
        }

        foreach (var game in uniqueGames)
        {
            var cachedGame = new CachedGameDetection
            {
                SteamAppId = game.SteamAppId,
                GameName = game.GameName,
                IsUnresolvedDepot = game.IsUnresolvedDepot,
                CacheFilesFound = game.CacheFilesFound,
                TotalSizeBytes = game.TotalSizeBytes,
                DepotIdsJson = JsonSerializer.Serialize(game.DepotIds),
                SampleUrlsJson = JsonSerializer.Serialize(game.SampleUrls),
                DatasourcesJson = JsonSerializer.Serialize(game.Datasources),
                Service = game.Service,
                EpicAppId = game.EpicAppId,
                BattleNetAppId = game.BattleNetAppId,
                RiotAppId = game.RiotAppId,
                XboxAppId = game.XboxAppId,
                SliceSizes = game.SliceSizes,
                LastDetectedUtc = now,
                CreatedAtUtc = now
            };

            CachedGameDetection? existing = null;
            if (cachedGame.EpicAppId != null)
            {
                existingEpicDict.TryGetValue(cachedGame.EpicAppId, out existing);
            }
            else if (cachedGame.SteamAppId == 0 && cachedGame.Service != null && cachedGame.GameName != "")
            {
                // Named (Blizzard/Riot/Xbox) game: match on its service and key, not SteamAppId
                // (always 0), so a renamed game keeps its row and a second edition of the same
                // title gets its own.
                existingNamedDict.TryGetValue(
                    NamedGameKey.For(cachedGame.Service!, (cachedGame.BattleNetAppId ?? cachedGame.RiotAppId ?? cachedGame.XboxAppId)!),
                    out existing);
            }
            else
            {
                existingSteamDict.TryGetValue(
                    (cachedGame.SteamAppId, cachedGame.IsUnresolvedDepot),
                    out existing);
            }

            if (existing != null)
            {
                existing.GameName = cachedGame.GameName;
                existing.IsUnresolvedDepot = cachedGame.IsUnresolvedDepot;
                existing.CacheFilesFound = cachedGame.CacheFilesFound;
                existing.TotalSizeBytes = cachedGame.TotalSizeBytes;
                existing.DepotIdsJson = cachedGame.DepotIdsJson;
                existing.SampleUrlsJson = cachedGame.SampleUrlsJson;
                existing.DatasourcesJson = cachedGame.DatasourcesJson;
                existing.Service = cachedGame.Service;
                existing.EpicAppId = cachedGame.EpicAppId;
                existing.BattleNetAppId = cachedGame.BattleNetAppId;
                existing.RiotAppId = cachedGame.RiotAppId;
                existing.XboxAppId = cachedGame.XboxAppId;
                existing.SliceSizes = cachedGame.SliceSizes;
                existing.LastDetectedUtc = now;

                if (cachedGame.CacheFilesFound > 0 && existing.IsEvicted)
                {
                    existing.IsEvicted = false;
                    _logger.LogInformation(
                        "[GameDetection] Self-healed: game {SteamAppId} ({GameName}) un-evicted - Rust found {Files} cache files",
                        existing.SteamAppId,
                        existing.GameName,
                        cachedGame.CacheFilesFound);
                }
            }
            else
            {
                dbContext.CachedGameDetections.Add(cachedGame);
            }
        }

        while (true)
        {
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                dbContext.ChangeTracker.Clear();
                return;
            }
            catch (DbUpdateConcurrencyException ex)
            {
                // A row loaded above was deleted before this save (the scheduled cleanup drops
                // nameless rows without waiting for detection). That row stays deleted and the rest
                // of the scan is saved again; every retry has at least one fewer tracked row.
                foreach (var entry in ex.Entries)
                {
                    entry.State = EntityState.Detached;
                }

                _logger.LogWarning(
                    "[GameDetection] {Count} detected game row(s) were deleted before the save; saving the rest",
                    ex.Entries.Count);
            }
        }
    }

    public async Task<int> RecoverEvictedGamesAsync(CancellationToken cancellationToken = default)
    {
        await DetectionRowWriteLock.WaitAsync(cancellationToken);
        try
        {
            return await RecoverEvictedGamesCoreAsync(cancellationToken);
        }
        finally
        {
            DetectionRowWriteLock.Release();
        }
    }

    private async Task<int> RecoverEvictedGamesCoreAsync(CancellationToken cancellationToken)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        // The not-evicted sibling veto in all three arms only counts byte-backed Downloads.
        // Zero-byte rows (aborted or metadata-only sessions) never proved cache content existed,
        // are deliberately never flagged evicted, and so must not block an entity whose every
        // byte-backed Download IS evicted from surfacing in the Evicted Items UI.
        var evictedGames = await dbContext.Downloads
            .Where(d => d.SteamAppId != null
                     && d.SteamAppId > 0
                     && d.EpicAppId == null
                     && d.IsEvicted
                     && !dbContext.Downloads.Any(other =>
                         other.SteamAppId == d.SteamAppId
                         && other.EpicAppId == null
                         && !other.IsEvicted
                         && (other.CacheHitBytes > 0 || other.CacheMissBytes > 0))
                     && !dbContext.CachedGameDetections.Any(g => g.SteamAppId == d.SteamAppId!.Value))
            .GroupBy(d => d.SteamAppId!.Value)
            .Select(g => new
            {
                SteamAppId = g.Key,
                GameName = g.Max(d => d.GameName),
                Service = g.Min(d => d.Service),
                EpicAppId = g.Max(d => d.EpicAppId)
            })
            .ToListAsync(cancellationToken);

        var now = DateTime.UtcNow;
        var totalRecovered = 0;

        if (evictedGames.Count > 0)
        {
            foreach (var game in evictedGames)
            {
                dbContext.CachedGameDetections.Add(new CachedGameDetection
                {
                    SteamAppId = game.SteamAppId,
                    GameName = game.GameName ?? "Unknown",
                    // Downloads.SteamAppId is only ever an owning app from a depot mapping.
                    IsUnresolvedDepot = false,
                    CacheFilesFound = 0,
                    TotalSizeBytes = 0,
                    Service = game.Service ?? "steam",
                    EpicAppId = game.EpicAppId,
                    IsEvicted = true,
                    LastDetectedUtc = now,
                    CreatedAtUtc = now
                });
            }

            await dbContext.SaveChangesAsync(cancellationToken);

            totalRecovered += evictedGames.Count;
        }

        var evictedEpicGames = await dbContext.Downloads
            .Where(d => d.EpicAppId != null
                     && d.IsEvicted
                     && !dbContext.Downloads.Any(other =>
                         other.EpicAppId == d.EpicAppId
                         && !other.IsEvicted
                         && (other.CacheHitBytes > 0 || other.CacheMissBytes > 0))
                     && !dbContext.CachedGameDetections.Any(g => g.EpicAppId == d.EpicAppId))
            .GroupBy(d => d.EpicAppId!)
            .Select(g => new
            {
                EpicAppId = g.Key,
                GameName = g.Max(d => d.GameName),
                Service = g.Min(d => d.Service)
            })
            .ToListAsync(cancellationToken);

        if (evictedEpicGames.Count > 0)
        {
            foreach (var game in evictedEpicGames)
            {
                dbContext.CachedGameDetections.Add(new CachedGameDetection
                {
                    SteamAppId = 0,
                    GameName = game.GameName ?? "Unknown",
                    IsUnresolvedDepot = false,
                    CacheFilesFound = 0,
                    TotalSizeBytes = 0,
                    Service = game.Service ?? "epicgames",
                    EpicAppId = game.EpicAppId,
                    IsEvicted = true,
                    LastDetectedUtc = now,
                    CreatedAtUtc = now
                });
            }

            await dbContext.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "[GameDetection] Recovered {Count} evicted Epic games from already-evicted Downloads",
                evictedEpicGames.Count);
            totalRecovered += evictedEpicGames.Count;
        }

        // FIX (Q2): recover evicted NAMED games (xbox/blizzard/riot) as detection rows, one per
        // identity (service and key). The live-sibling veto and the existing-row test match by the
        // same identity, so a renamed game whose other name is still cached is not recovered, and
        // two editions sharing a title are recovered apart. A download without a key belongs to no
        // game and recovers no row.
        var evictedNamedNames = await dbContext.Downloads
            .Where(d => d.IsEvicted
                     && d.SteamAppId == null
                     && d.EpicAppId == null
                     && d.Service != null
                     && d.GameName != null
                     && (d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId) != null)
            .GroupBy(d => new
            {
                d.Service,
                GameName = d.GameName!,
                d.BattleNetAppId,
                d.RiotAppId,
                d.XboxAppId
            })
            .Select(g => new
            {
                g.Key.Service,
                g.Key.GameName,
                g.Key.BattleNetAppId,
                g.Key.RiotAppId,
                g.Key.XboxAppId,
                LastStartTimeUtc = g.Max(d => d.StartTimeUtc)
            })
            .ToListAsync(cancellationToken);

        var evictedNamedGames = new List<(NamedGameKey Identity, string Service, string GameName, string? BattleNetAppId, string? RiotAppId, string? XboxAppId)>();
        if (evictedNamedNames.Count > 0)
        {
            var liveNamedKeys = (await dbContext.Downloads
                    .Where(d => d.SteamAppId == null
                             && d.EpicAppId == null
                             && d.Service != null
                             && d.GameName != null
                             && (d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId) != null
                             && !d.IsEvicted
                             && (d.CacheHitBytes > 0 || d.CacheMissBytes > 0))
                    .Select(d => new
                    {
                        d.Service,
                        GameKey = d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId
                    })
                    .Distinct()
                    .ToListAsync(cancellationToken))
                .Select(d => NamedGameKey.For(d.Service, d.GameKey!))
                .ToHashSet();
            var detectedNamedKeys = (await dbContext.CachedGameDetections
                    .Where(g => g.SteamAppId == 0 && g.EpicAppId == null && g.Service != null
                        && (g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId) != null)
                    .Select(g => new { g.Service, GameKey = g.BattleNetAppId ?? g.RiotAppId ?? g.XboxAppId })
                    .ToListAsync(cancellationToken))
                .Select(g => NamedGameKey.For(g.Service!, g.GameKey!))
                .ToHashSet();

            // The newest name of each identity is the one its card shows.
            evictedNamedGames = evictedNamedNames
                .GroupBy(d => NamedGameKey.For(d.Service, (d.BattleNetAppId ?? d.RiotAppId ?? d.XboxAppId)!))
                .Where(group => !liveNamedKeys.Contains(group.Key) && !detectedNamedKeys.Contains(group.Key))
                .Select(group =>
                {
                    var newest = group.MaxBy(d => d.LastStartTimeUtc)!;
                    return (Identity: group.Key, newest.Service, newest.GameName,
                        newest.BattleNetAppId, newest.RiotAppId, newest.XboxAppId);
                })
                .ToList();
        }

        if (evictedNamedGames.Count > 0)
        {
            foreach (var game in evictedNamedGames)
            {
                dbContext.CachedGameDetections.Add(new CachedGameDetection
                {
                    SteamAppId = 0,                     // detection-side named sentinel (Downloads col is NULL; detection row is 0)
                    GameName = game.GameName,
                    IsUnresolvedDepot = false,
                    CacheFilesFound = 0,
                    TotalSizeBytes = 0,
                    Service = game.Service,           // 'xbox' | 'blizzard' | 'riot'
                    EpicAppId = null,
                    BattleNetAppId = game.BattleNetAppId,
                    RiotAppId = game.RiotAppId,
                    XboxAppId = game.XboxAppId,
                    IsEvicted = true,
                    LastDetectedUtc = now,
                    CreatedAtUtc = now
                });
            }

            await dbContext.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "[GameDetection] Recovered {Count} evicted named games from already-evicted Downloads",
                evictedNamedGames.Count);
            totalRecovered += evictedNamedGames.Count;
        }

        return totalRecovered;
    }

    public async Task<int> RecoverEvictedServicesAsync(CancellationToken cancellationToken = default)
    {
        await DetectionRowWriteLock.WaitAsync(cancellationToken);
        try
        {
            return await RecoverEvictedServicesCoreAsync(cancellationToken);
        }
        finally
        {
            DetectionRowWriteLock.Release();
        }
    }

    private async Task<int> RecoverEvictedServicesCoreAsync(CancellationToken cancellationToken)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var evictedServices = await dbContext.Downloads
            .Where(d => d.IsEvicted
                     && d.SteamAppId == null
                     && d.EpicAppId == null
                     && d.Service != null
                     && d.GameName == null            // FIX (Q2): named games recover as (Service,GameName), not a service row
                     && !dbContext.Downloads.Any(other =>
                         other.SteamAppId == null
                         && other.EpicAppId == null
                         && other.Service == d.Service
                         && other.GameName == null
                         && !other.IsEvicted
                         && (other.CacheHitBytes > 0 || other.CacheMissBytes > 0))
                     && !dbContext.CachedServiceDetections.Any(
                         s => s.ServiceName == d.Service!))
            .GroupBy(d => d.Service!)
            .Select(g => new
            {
                ServiceName = g.Key,
                Datasource = g.Min(d => d.Datasource)
            })
            .ToListAsync(cancellationToken);

        if (evictedServices.Count == 0)
        {
            return 0;
        }

        var now = DateTime.UtcNow;
        foreach (var svc in evictedServices)
        {
            dbContext.CachedServiceDetections.Add(new CachedServiceDetection
            {
                ServiceName = svc.ServiceName,
                CacheFilesFound = 0,
                TotalSizeBytes = 0,
                SampleUrlsJson = "[]",
                DatasourcesJson = $"[\"{svc.Datasource}\"]",
                IsEvicted = true,
                LastDetectedUtc = now,
                CreatedAtUtc = now
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "[ServiceDetection] Recovered {Count} evicted services from already-evicted Downloads",
            evictedServices.Count);

        return evictedServices.Count;
    }

    public async Task SaveServicesAsync(
        List<ServiceCacheInfo> services,
        bool incremental = false,
        CancellationToken cancellationToken = default)
    {
        await DetectionRowWriteLock.WaitAsync(cancellationToken);
        try
        {
            await SaveServicesCoreAsync(services, incremental, cancellationToken);
        }
        finally
        {
            DetectionRowWriteLock.Release();
        }
    }

    private async Task SaveServicesCoreAsync(
        List<ServiceCacheInfo> services,
        bool incremental,
        CancellationToken cancellationToken)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var now = DateTime.UtcNow;
        var incomingByName = services
            .GroupBy(s => s.ServiceName.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.Last());

        var existingDict = await dbContext.CachedServiceDetections
            .ToDictionaryAsync(s => s.ServiceName.ToLowerInvariant(), cancellationToken);

        // Positive-evidence gate for the absence→evict loop below. Mirror games'
        // `g.All(d => d.IsEvicted)` rule: a service must only be badged Evicted when ALL of its
        // service-scoped Downloads (Service==name, no SteamAppId/EpicAppId) are already evicted by
        // the disk-probing Rust scan. Absence from this scan's results alone is NOT proof the files
        // were removed (a present-on-disk service whose URLs don't hash-match the cache keys - e.g.
        // wsus host/path/normalization drift - is silently omitted from the Rust report).
        //
        // CASING: the gate key (`kvp.Key`) comes from `existingDict`/`incomingByName`, both keyed
        // with C# `.ToLowerInvariant()`. Build this set the SAME way so the membership check below
        // can never miss on a locale/collation-divergent name. We therefore select the RAW Service
        // string (translatable, no nested projection) and lowercase with `ToLowerInvariant()` in
        // C# AFTER materializing - NOT `.ToLower()` inside the LINQ-to-SQL query (which would key by
        // DB collation and re-introduce the mismatch).
        // ALIVE test: count ALL of a service's non-evicted Downloads, including named-game ones
        // (Blizzard/Riot carry GameName). A service like "riot" whose every Download maps to a named
        // game (League of Legends / Valorant / Legends of Runeterra) still has its 30+ GB of cache
        // present on disk - excluding GameName-bearing rows here would leave it with ZERO "live"
        // downloads and falsely flip it Evicted. The GameName==null filter therefore must NOT be
        // applied to this query. (The size/accounting queries above DO keep GameName==null to avoid
        // double-counting named bytes - that's correct and intentional; only the alive test differs.)
        // Zero-byte Downloads are NOT alive evidence: they never proved cache content existed
        // (aborted or metadata-only sessions - wsus accumulates these constantly), the eviction
        // paths deliberately never flag them, so counting them here would keep a fully evicted
        // service out of the Evicted list forever.
        var servicesWithLiveDownloadsList = await dbContext.Downloads
            .Where(d => d.SteamAppId == null
                     && d.EpicAppId == null
                     && d.Service != null
                     && !d.IsEvicted
                     && (d.CacheHitBytes > 0 || d.CacheMissBytes > 0))
            .Select(d => d.Service!)
            .Distinct()
            .ToListAsync(cancellationToken);
        var servicesWithLiveDownloads = new HashSet<string>(
            servicesWithLiveDownloadsList.Select(s => s.ToLowerInvariant()));

        foreach (var kvp in incomingByName)
        {
            var service = kvp.Value;
            if (existingDict.TryGetValue(kvp.Key, out var existing))
            {
                existing.CacheFilesFound = service.CacheFilesFound;
                existing.TotalSizeBytes = service.TotalSizeBytes;
                existing.SampleUrlsJson = JsonSerializer.Serialize(service.SampleUrls);
                existing.DatasourcesJson = JsonSerializer.Serialize(service.Datasources);
                existing.LastDetectedUtc = now;

                if (service.CacheFilesFound > 0 && existing.IsEvicted)
                {
                    existing.IsEvicted = false;
                    _logger.LogInformation(
                        "[ServiceDetection] Self-healed: service {Name} un-evicted - Rust found {Files} cache files",
                        existing.ServiceName,
                        service.CacheFilesFound);
                }
            }
            else
            {
                dbContext.CachedServiceDetections.Add(new CachedServiceDetection
                {
                    ServiceName = service.ServiceName,
                    CacheFilesFound = service.CacheFilesFound,
                    TotalSizeBytes = service.TotalSizeBytes,
                    SampleUrlsJson = JsonSerializer.Serialize(service.SampleUrls),
                    DatasourcesJson = JsonSerializer.Serialize(service.Datasources),
                    LastDetectedUtc = now,
                    CreatedAtUtc = now
                });
            }
        }

        // An incremental save carries only the services the run actually reached - a canceled
        // scan stops mid-way and hands over whatever it had. Absence from a list that was never
        // finished is not evidence of anything, so the whole absence pass below is skipped and the
        // rows the run never looked at keep the counts and the badge they already had. Only a full
        // scan, which enumerates every service, may read absence as eviction evidence.
        if (!incremental)
        {
            foreach (var kvp in existingDict)
            {
                if (!incomingByName.ContainsKey(kvp.Key))
                {
                    var existing = kvp.Value;

                    existing.LastDetectedUtc = now;

                    // Only flip the Evicted badge when there is POSITIVE eviction evidence: the service
                    // has no live (non-evicted) Download. If any service-scoped Download is still
                    // !IsEvicted, the files are believed present on disk and this absence is a scan
                    // false-negative (hash mismatch / lagged ingest / partial datasource) - leave the
                    // badge untouched. The Downloads-keyed self-heal (UnevictCachedServiceDetectionsAsync
                    // → GetServicesToUnevictAsync) recovers any that legitimately re-cache later.
                    if (!servicesWithLiveDownloads.Contains(kvp.Key))
                    {
                        // Positive eviction evidence: zero the snapshot columns and badge it Evicted so
                        // it moves to the Evicted list (CacheFilesFound=0 + IsEvicted=true are consistent).
                        existing.CacheFilesFound = 0;
                        existing.TotalSizeBytes = 0;
                        existing.IsEvicted = true;
                        _logger.LogInformation(
                            "[ServiceDetection] Marked {Name} as evicted - absent from latest scan and all Downloads already evicted",
                            existing.ServiceName);
                    }
                    else
                    {
                        // Scan false-negative: the service is absent from this scan's Rust report but
                        // still has non-evicted Downloads, so the files are believed present on disk.
                        // PRESERVE the last-known CacheFilesFound/TotalSizeBytes - zeroing them would drop
                        // the row below the frontend's active-list filter (getActiveServices requires
                        // cache_files_found > 0) and make the service silently vanish until the next full
                        // rescan re-detects it. Leave the badge and counts untouched; the Downloads-keyed
                        // self-heal reconciles any that legitimately change later.
                        _logger.LogDebug(
                            "[ServiceDetection] {Name} absent from latest scan but has non-evicted Downloads - preserving last-known counts (likely scan false-negative)",
                            existing.ServiceName);
                    }
                }
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Deserializes a persisted JSON string-array column. Returns an empty list both when the
    /// column is genuinely empty AND when the JSON fails to parse (logged as a warning) - the two
    /// cases are indistinguishable to callers by design: this backs best-effort display fields
    /// (sample URLs, datasources), not a required value.
    /// Every service that reads these columns shares this one implementation so the
    /// parse-failure logging cannot drift between them.
    /// </summary>
    internal static List<string> DeserializeStringList(string? json, ILogger logger)
    {
        if (string.IsNullOrEmpty(json))
        {
            return new List<string>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[GameDetection] Failed to deserialize JSON string list, treating as empty: {Json}", json);
            return new List<string>();
        }
    }

    /// <summary>
    /// Projects a persisted game-detection row onto the wire/domain shape. Single owner for the
    /// projection: the detection service reads the same rows and must produce identical output.
    /// </summary>
    internal GameCacheInfo ToGameCacheInfo(CachedGameDetection cached)
    {
        var datasourcesJson = string.IsNullOrWhiteSpace(cached.DatasourcesJson)
            ? "[]"
            : cached.DatasourcesJson;
        return new GameCacheInfo
        {
            SteamAppId = cached.SteamAppId,
            GameName = cached.GameName,
            IsUnresolvedDepot = cached.IsUnresolvedDepot,
            CacheFilesFound = cached.CacheFilesFound,
            TotalSizeBytes = cached.TotalSizeBytes,
            DepotIds = JsonSerializer.Deserialize<List<uint>>(cached.DepotIdsJson) ?? new List<uint>(),
            SampleUrls = DeserializeStringList(cached.SampleUrlsJson, _logger),
            Datasources = DeserializeStringList(datasourcesJson, _logger),
            Service = cached.Service,
            EpicAppId = cached.EpicAppId,
            BattleNetAppId = cached.BattleNetAppId,
            RiotAppId = cached.RiotAppId,
            XboxAppId = cached.XboxAppId,
            IsEvicted = cached.IsEvicted,
            SliceSizes = cached.SliceSizes
        };
    }

    /// <summary>
    /// Service-detection counterpart of <see cref="ToGameCacheInfo"/>, shared for the same reason.
    /// </summary>
    internal ServiceCacheInfo ToServiceCacheInfo(CachedServiceDetection cached)
    {
        var datasourcesJson = string.IsNullOrWhiteSpace(cached.DatasourcesJson)
            ? "[]"
            : cached.DatasourcesJson;
        return new ServiceCacheInfo
        {
            ServiceName = cached.ServiceName,
            CacheFilesFound = cached.CacheFilesFound,
            TotalSizeBytes = cached.TotalSizeBytes,
            SampleUrls = DeserializeStringList(cached.SampleUrlsJson, _logger),
            Datasources = DeserializeStringList(datasourcesJson, _logger),
            IsEvicted = cached.IsEvicted
        };
    }

    private static async Task EnrichImageUrlsAsync(
        AppDbContext db,
        List<GameCacheInfo> games,
        CancellationToken cancellationToken)
    {
        if (games.Count == 0)
        {
            return;
        }

        var steamAppIds = games
            .Where(g => !string.Equals(g.Service, "epicgames", StringComparison.OrdinalIgnoreCase)
                     && g.SteamAppId > 0)
            .Select(g => g.SteamAppId)
            .Distinct()
            .ToList();

        if (steamAppIds.Count > 0)
        {
            var bestUrlBySteamApp =
                await DownloadGameImageUrlQueries.GetLatestUrlsForSteamAppsAsync(db, steamAppIds, cancellationToken);

            foreach (var game in games.Where(g =>
                         !string.Equals(g.Service, "epicgames", StringComparison.OrdinalIgnoreCase)
                         && g.SteamAppId > 0))
            {
                if (!string.IsNullOrEmpty(game.ImageUrl))
                {
                    continue;
                }

                if (bestUrlBySteamApp.TryGetValue(game.SteamAppId, out var url))
                {
                    game.ImageUrl = url;
                }
            }
        }

        var epicIdsMissingUrl = games
            .Where(g => string.Equals(g.Service, "epicgames", StringComparison.OrdinalIgnoreCase)
                     && !string.IsNullOrEmpty(g.EpicAppId)
                     && string.IsNullOrEmpty(g.ImageUrl))
            .Select(g => g.EpicAppId!)
            .Distinct()
            .ToList();

        if (epicIdsMissingUrl.Count == 0)
        {
            return;
        }

        var mappings = await db.EpicGameMappings
            .AsNoTracking()
            .Where(m => epicIdsMissingUrl.Contains(m.AppId))
            .Select(m => new { m.AppId, m.ImageUrl })
            .ToListAsync(cancellationToken);

        var epicUrlByCatalogId = mappings
            .Where(m => !string.IsNullOrEmpty(m.ImageUrl))
            .GroupBy(m => m.AppId)
            .ToDictionary(g => g.Key, g => g.First().ImageUrl!);

        foreach (var game in games.Where(g =>
                     string.Equals(g.Service, "epicgames", StringComparison.OrdinalIgnoreCase)))
        {
            if (!string.IsNullOrEmpty(game.ImageUrl) || string.IsNullOrEmpty(game.EpicAppId))
            {
                continue;
            }

            if (epicUrlByCatalogId.TryGetValue(game.EpicAppId, out var url))
            {
                game.ImageUrl = EpicApiDirectClient.EnsureResizeParams(url);
            }
        }
    }
}
