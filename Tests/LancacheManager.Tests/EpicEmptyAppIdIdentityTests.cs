using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An Epic app id is either absent (null) or a real id. The empty string is neither, and the two
/// halves of the codebase disagree about it: GamesOnDiskCalculator.GetDownloadGameKey buckets an
/// empty id as a named game (see GameMetricsKeyTests.EmptyEpicAppIdIsNotAnEpicIdentity), while the
/// detection and persistence layers test the column against null and would bucket the same row as
/// Epic. These tests pin the guards that keep the empty value from ever entering the system, and
/// the normalization that stops one from being mis-persisted if it already has.
/// </summary>
public class EpicEmptyAppIdIdentityTests
{
    private static DbContextOptions<AppDbContext> NewInMemoryOptions()
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"epic_empty_appid_{Guid.NewGuid():N}")
            .Options;

    /// <summary>
    /// Only MergeCdnPatternsAsync and ResolveDownloadsAsync are exercised here, which touch nothing on
    /// the auth/session dependencies, so those are stand-ins: a NullReturningProxy for interfaces and
    /// an uninitialized EpicAuthStorageService, matching EpicMappingBannerArtTests.
    /// </summary>
    internal static EpicMappingService NewMappingService(DbContextOptions<AppDbContext> options)
    {
        var epicApiClient = new EpicApiDirectClient(new HttpClient(), NullLogger<EpicApiDirectClient>.Instance);
        var notifications = (ISignalRNotificationService)DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        var tracker = (IUnifiedOperationTracker)DispatchProxy.Create<IUnifiedOperationTracker, NullReturningProxy>();
        var scopeFactory = (IServiceScopeFactory)DispatchProxy.Create<IServiceScopeFactory, NullReturningProxy>();
        var stateService = (IStateService)DispatchProxy.Create<IStateService, NullReturningProxy>();

        return new EpicMappingService(
            NullLogger<EpicMappingService>.Instance,
            epicApiClient,
            (EpicAuthStorageService)RuntimeHelpers.GetUninitializedObject(typeof(EpicAuthStorageService)),
            notifications,
            new TestDbContextFactory(options),
            tracker,
            scopeFactory,
            stateService);
    }

    private static GameCacheDetectionDataService NewDataService(DbContextOptions<AppDbContext> options)
        => new GameCacheDetectionDataService(
            new TestDbContextFactory(options),
            NullLogger<GameCacheDetectionDataService>.Instance);

    private static GameCacheInfo NewEpicGame(string? epicAppId, string gameName)
        => new()
        {
            SteamAppId = 0,
            GameName = gameName,
            Service = "epicgames",
            EpicAppId = epicAppId,
            CacheFilesFound = 1,
            TotalSizeBytes = 1024,
            Datasources = new List<string> { "default" }
        };

    // -----------------------------------------------------------------------------------------
    // The write path: the daemon's get-cdn-info reply is not filtered, and CdnInfo.AppId defaults
    // to string.Empty, so an entry with a chunk URL but no app id would otherwise be persisted.
    // -----------------------------------------------------------------------------------------

    [Fact]
    public async Task MergeCdnPatternsAsync_RejectsEntryWithNoAppId()
    {
        var options = NewInMemoryOptions();
        var service = NewMappingService(options);

        await service.MergeCdnPatternsAsync(new List<CdnInfo>
        {
            new() { AppId = string.Empty, Name = "Chunk With No App", ChunkBaseUrl = "/Builds/no-app/" }
        });

        using var db = new AppDbContext(options);
        Assert.Empty(await db.EpicCdnPatterns.ToListAsync());
    }

    [Fact]
    public async Task MergeCdnPatternsAsync_RejectsWhitespaceAppId()
    {
        var options = NewInMemoryOptions();
        var service = NewMappingService(options);

        await service.MergeCdnPatternsAsync(new List<CdnInfo>
        {
            new() { AppId = "   ", Name = "Chunk With Blank App", ChunkBaseUrl = "/Builds/blank-app/" }
        });

        using var db = new AppDbContext(options);
        Assert.Empty(await db.EpicCdnPatterns.ToListAsync());
    }

    [Fact]
    public async Task MergeCdnPatternsAsync_KeepsEntryWithRealAppId()
    {
        var options = NewInMemoryOptions();
        var service = NewMappingService(options);

        await service.MergeCdnPatternsAsync(new List<CdnInfo>
        {
            new() { AppId = "Fortnite", Name = "Fortnite", ChunkBaseUrl = "/Builds/fortnite/" },
            new() { AppId = string.Empty, Name = "Chunk With No App", ChunkBaseUrl = "/Builds/no-app/" }
        });

        using var db = new AppDbContext(options);
        var stored = await db.EpicCdnPatterns.ToListAsync();
        var kept = Assert.Single(stored);
        Assert.Equal("Fortnite", kept.AppId);
    }

    // -----------------------------------------------------------------------------------------
    // The persistence buckets: an empty id must not take the Epic arm, because that arm groups on
    // EpicAppId and collapses every empty-id game into one surviving row.
    // -----------------------------------------------------------------------------------------

    [Fact]
    public async Task SaveGamesAsync_EmptyEpicAppIdIsNotBucketedAsEpic()
    {
        var options = NewInMemoryOptions();
        var service = NewDataService(options);
        var fortnite = NewEpicGame(string.Empty, "Fortnite");
        // Epic has no store column of its own; the Xbox one gives each result the key it needs to be saved.
        fortnite.XboxAppId = "fortnite";
        var rocketLeague = NewEpicGame(string.Empty, "Rocket League");
        rocketLeague.XboxAppId = "rocket-league";

        await service.SaveGamesAsync(
            new List<GameCacheInfo> { fortnite, rocketLeague },
            incremental: false);

        using var db = new AppDbContext(options);
        var rows = await db.CachedGameDetections.ToListAsync();

        // Both games survive. Grouping them on an empty EpicAppId would keep only the last.
        Assert.Equal(2, rows.Count);

        // Neither row stores the empty value: (SteamAppId 0, EpicAppId "") is a single reusable slot
        // under the unique IX_CachedGameDetection_SteamAppId_EpicAppId index, whereas null rows stay
        // distinct under PostgreSQL's NULLS-DISTINCT semantics.
        Assert.All(rows, row => Assert.Null(row.EpicAppId));
        Assert.Equal(
            new[] { "Fortnite", "Rocket League" },
            rows.Select(r => r.GameName).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task SaveGamesAsync_RealEpicAppIdStillBucketsAsEpic()
    {
        var options = NewInMemoryOptions();
        var service = NewDataService(options);

        await service.SaveGamesAsync(
            new List<GameCacheInfo> { NewEpicGame("Fortnite", "Fortnite") },
            incremental: false);

        using var db = new AppDbContext(options);
        var row = Assert.Single(await db.CachedGameDetections.ToListAsync());
        Assert.Equal("Fortnite", row.EpicAppId);
    }

    // -----------------------------------------------------------------------------------------
    // The shipped resolver on PostgreSQL: both changed predicates run on the server, where EF Core
    // throws rather than silently evaluating a Where clause on the client.
    // -----------------------------------------------------------------------------------------

    [Fact]
    public async Task ResolveDownloadsAsync_ReResolvesARowStampedWithAnEmptyId()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.EpicCdnPatterns.Add(new EpicCdnPattern
            {
                AppId = "Fortnite",
                Name = "Fortnite",
                ChunkBaseUrl = "/Builds/fortnite/",
                LastSeenAtUtc = DateTime.UtcNow
            });
            // Named, but stamped with an empty id by an older pattern row.
            seed.Downloads.Add(new Download
            {
                Service = "epicgames",
                ClientIp = "127.0.0.1",
                StartTimeUtc = DateTime.UtcNow.AddMinutes(-10),
                EndTimeUtc = DateTime.UtcNow.AddMinutes(-5),
                EpicAppId = string.Empty,
                GameName = "Fortnite",
                LastUrl = "http://epicgames-download1.akamaized.net/Builds/fortnite/CloudDir/ChunksV4/00.chunk",
                IsActive = false,
                CacheHitBytes = 1024
            });
            await seed.SaveChangesAsync();
        }

        // The shipped resolver runs its candidate query on PostgreSQL, so the empty id is selected
        // for re-resolution by the database, not in memory.
        Assert.Equal(1, await NewMappingService(database.Options).ResolveDownloadsAsync());

        await using var db = database.Factory.CreateDbContext();
        Assert.Equal("Fortnite", (await db.Downloads.SingleAsync()).EpicAppId);
    }

    [Fact]
    public async Task ResolveDownloadsAsync_SkipsAPatternStoredWithAnEmptyAppId()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.EpicCdnPatterns.Add(new EpicCdnPattern
            {
                AppId = "Fortnite",
                Name = "Fortnite",
                ChunkBaseUrl = "/Builds/fortnite/",
                LastSeenAtUtc = DateTime.UtcNow
            });
            // Stored before MergeCdnPatternsAsync rejected empty ids. Its longer base URL would be
            // tried first and stamp its empty id onto the download.
            seed.EpicCdnPatterns.Add(new EpicCdnPattern
            {
                AppId = string.Empty,
                Name = "Chunk With No App",
                ChunkBaseUrl = "/Builds/fortnite/CloudDir/",
                LastSeenAtUtc = DateTime.UtcNow
            });
            seed.Downloads.Add(new Download
            {
                Service = "epicgames",
                ClientIp = "127.0.0.1",
                StartTimeUtc = DateTime.UtcNow.AddMinutes(-10),
                EndTimeUtc = DateTime.UtcNow.AddMinutes(-5),
                LastUrl = "http://epicgames-download1.akamaized.net/Builds/fortnite/CloudDir/ChunksV4/00.chunk",
                IsActive = false,
                CacheHitBytes = 1024
            });
            await seed.SaveChangesAsync();
        }

        // The shipped resolver loads its patterns on PostgreSQL, so the empty id is left out by the
        // database, not in memory.
        Assert.Equal(1, await NewMappingService(database.Options).ResolveDownloadsAsync());

        await using var db = database.Factory.CreateDbContext();
        var download = await db.Downloads.SingleAsync();
        Assert.Equal("Fortnite", download.EpicAppId);
        Assert.Equal("Fortnite", download.GameName);
    }

    [Fact]
    public async Task ACdnPatternWithoutATitleNamesTheDownloadByItsEpicIdAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using (AppDbContext seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.Add(new Download
            {
                Service = "epicgames",
                ClientIp = "127.0.0.1",
                StartTimeUtc = DateTime.UtcNow.AddMinutes(-10),
                EndTimeUtc = DateTime.UtcNow.AddMinutes(-5),
                LastUrl = "http://epicgames-download1.akamaized.net/Builds/delisted/CloudDir/ChunksV4/00.chunk",
                IsActive = false,
                CacheHitBytes = 1024
            });
            await seed.SaveChangesAsync();
        }
        EpicMappingService service = NewMappingService(database.Options);

        await service.MergeCdnPatternsAsync([new CdnInfo { AppId = "DelistedApp", Name = string.Empty, ChunkBaseUrl = "/Builds/delisted/" }]);
        Assert.Equal(1, await service.ResolveDownloadsAsync());

        await using (AppDbContext db = database.Factory.CreateDbContext())
        {
            Download download = await db.Downloads.SingleAsync();
            Assert.Equal("DelistedApp", download.EpicAppId);
            Assert.Equal("DelistedApp", download.GameName);
        }

        await service.MergeCdnPatternsAsync([new CdnInfo { AppId = "DelistedApp", Name = "Listed Again", ChunkBaseUrl = "/Builds/delisted/" }]);
        await using AppDbContext renamed = database.Factory.CreateDbContext();
        Assert.Equal("Listed Again", (await renamed.EpicCdnPatterns.SingleAsync(pattern => pattern.ChunkBaseUrl == "/Builds/delisted/")).Name);
    }
}
