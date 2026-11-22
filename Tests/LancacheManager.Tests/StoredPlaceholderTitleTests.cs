using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Controllers;
using LancacheManager.Core.Cache;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// Older versions stored the "Steam App 570" placeholder, or a service's own label such as "Epic Games", as a
/// download's title, and "App 7" as a depot mapping's or a prefilled depot's app name. One game's rows can then carry
/// that stand-in beside the game's own title under the same store key. The upgrade clears those stored stand-ins once,
/// so every view names such a game by its own title: the dashboard's recent-games section, the Downloads retro view,
/// the per-game metrics, the evicted-only entries of the Games page, the evicted games a recovery pass stores and the
/// Orphaned list. Each case brings a scratch PostgreSQL database to the schema before the upgrade, stores rows the way
/// older versions did, runs the upgrade and reads the view, so the SQL is the one an install runs.
/// </summary>
[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class StoredPlaceholderTitleTests
{
    private const string MigrationBeforeTheUpgrade = "20261118081235_SplitDetectionGameKey";
    private const string Client = "10.0.0.7";
    private static readonly string DotaOwnsDepot571 = Mapping(571, 570, "Dota 2");

    [Fact]
    public async Task RecentGamesSectionListsTheGameByItsOwnTitleAsync()
    {
        await UpgradeAsync(
            async options =>
            {
                var groups = await RecentGroupsAsync(options);

                var shown = Assert.Single(groups);
                Assert.True(shown.Id == "game-appid-570" && shown.Name == "Dota 2",
                    $"the recent-games section lists \"{shown.Id}\" named \"{shown.Name}\" instead of \"game-appid-570\" named \"Dota 2\"");
            },
            DotaOwnsDepot571, Steam("Dota 2"), Steam("Steam App 570"));
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("alphabetical")]
    public async Task RetroDepotGroupIsNamedByTheGamesOwnTitleAsync(string sort)
    {
        await UpgradeAsync(
            async options =>
            {
                var names = await RetroAppNamesAsync(options, sort);

                Assert.True(names.SequenceEqual(["Dota 2"]),
                    $"the depot group of Dota 2 with one row storing \"Steam App 570\" is shown as [{string.Join(", ", names)}] (sort {sort})");
            },
            DotaOwnsDepot571, Steam("Dota 2"), Steam("Steam App 570"));
    }

    [Fact]
    public async Task GameMetricsAreLabeledByTheGamesOwnTitleAsync()
    {
        await UpgradeAsync(
            async options =>
            {
                var service = new LancacheMetricsService(
                    new ServiceCollection().BuildServiceProvider(),
                    NullLogger<LancacheMetricsService>.Instance,
                    new ConfigurationBuilder().Build(),
                    Stopwatch.GetTimestamp,
                    () => new DownloadSpeedSnapshot { StreamId = "stored-placeholder-title-tests" });
                using var context = new AppDbContext(options);
                var services = new ServiceCollection()
                    .AddSingleton(context)
                    .AddSingleton((CacheManagementService)RuntimeHelpers.GetUninitializedObject(typeof(CacheManagementService)))
                    .AddSingleton(CacheScanGateHarness.CreateProxy<IStateService>((method, _) => method.Name switch
                    {
                        nameof(IStateService.GetHiddenClientIps) => new List<string>(),
                        nameof(IStateService.GetStatsExcludedOnlyClientIps) => new List<string>(),
                        nameof(IStateService.GetPrefillRules) => new List<ClientExclusionRule>(),
                        nameof(IStateService.GetTopGameCount) => 10,
                        _ => throw new NotSupportedException(method.Name)
                    }))
                    .BuildServiceProvider();
                await (Task)typeof(LancacheMetricsService)
                    .GetMethod("UpdateMetricsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(service, [services, CancellationToken.None])!;

                var games = (IDictionary)typeof(LancacheMetricsService)
                    .GetField("_gameMetrics", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(service)!;
                var labels = games.Values.Cast<object>()
                    .Select(game => (string)game.GetType().GetField("GameName")!.GetValue(game)!)
                    .Order(StringComparer.Ordinal)
                    .ToList();
                Assert.Contains("Dota 2", labels);
                Assert.True(labels.SequenceEqual(["Alan Wake 2", "Dota 2"]),
                    $"the per-game metrics are labeled [{string.Join(", ", labels)}] instead of [Alan Wake 2, Dota 2]");
            },
            DotaOwnsDepot571,
            Steam("Dota 2"),
            Steam("Steam App 570"),
            Epic("Alan Wake 2"),
            Epic("Epic Games"));
    }

    [Fact]
    public async Task EvictedOnlyGamesOfTheGamesPageAreNamedByTheGamesOwnTitleAsync()
    {
        // One evicted and one cached row of each game make it partly evicted, which the Games page lists with no
        // stored detection row.
        await UpgradeAsync(
            async options =>
            {
                var response = await new GameCacheDetectionDataService(
                        new TestDbContextFactory(options), NullLogger<GameCacheDetectionDataService>.Instance)
                    .LoadDetectionAsync();

                var names = response!.Games!.Select(game => game.GameName).Order(StringComparer.Ordinal).ToList();
                Assert.Contains("Dota 2", names);
                Assert.True(names.SequenceEqual(["Alan Wake 2", "Dota 2"]),
                    $"the Games page lists the partly evicted games as [{string.Join(", ", names)}] instead of [Alan Wake 2, Dota 2]");
            },
            DotaOwnsDepot571,
            Steam("Steam App 570", isEvicted: true),
            Steam("Dota 2"),
            Epic("Epic Games", isEvicted: true),
            Epic("Alan Wake 2"));
    }

    [Fact]
    public async Task RecoveredEvictedGamesAreStoredUnderTheGamesOwnTitleAsync()
    {
        await UpgradeAsync(
            async options =>
            {
                var contexts = new TestDbContextFactory(options);
                await new GameCacheDetectionDataService(contexts, NullLogger<GameCacheDetectionDataService>.Instance)
                    .RecoverEvictedGamesAsync();

                await using var context = contexts.CreateDbContext();
                var names = (await context.CachedGameDetections.Select(row => row.GameName).ToListAsync())
                    .Order(StringComparer.Ordinal)
                    .ToList();
                Assert.Contains("Dota 2", names);
                Assert.True(names.SequenceEqual(["Alan Wake 2", "Dota 2"]),
                    $"the recovered evicted games are stored as [{string.Join(", ", names)}] instead of [Alan Wake 2, Dota 2]");
            },
            DotaOwnsDepot571,
            Steam("Dota 2", isEvicted: true),
            Steam("Steam App 570", isEvicted: true),
            Epic("Alan Wake 2", isEvicted: true),
            Epic("Epic Games", isEvicted: true));
    }

    [Fact]
    public async Task StoredDetectionOfTheGameReadsItsOwnTitleAsync()
    {
        await UpgradeAsync(
            async options =>
            {
                await using var context = new AppDbContext(options);
                var detection = await context.CachedGameDetections.AsNoTracking().SingleAsync();

                Assert.True(detection.GameName == "Dota 2",
                    $"the stored detection of app 570 reads \"{detection.GameName}\" instead of \"Dota 2\"");
            },
            DotaOwnsDepot571,
            "INSERT INTO \"CachedGameDetections\" (\"SteamAppId\", \"Service\", \"GameName\", \"CacheFilesFound\", \"TotalSizeBytes\", " +
            "\"DepotIdsJson\", \"SampleUrlsJson\", \"DatasourcesJson\", \"IsEvicted\", \"IsUnresolvedDepot\", \"LastDetectedUtc\", " +
            "\"CreatedAtUtc\") VALUES (570, 'steam', 'Steam App 570', 1, 1, '[571]', '[]', '[]', false, false, now(), now())");
    }

    [Fact]
    public async Task OrphanedListNamesTheGameByItsOwnTitleAsync()
    {
        await UpgradeAsync(
            async options =>
            {
                await using var context = new AppDbContext(options);
                var names = (await OrphanedDownloadRecords.ListAsync(context, CancellationToken.None))
                    .Select(group => group.GameName)
                    .ToList();

                Assert.True(names.SequenceEqual(["Dota 2"]),
                    $"the Orphaned list names the rows of app 570 [{string.Join(", ", names)}] instead of [Dota 2]");
            },
            DotaOwnsDepot571, Steam("Dota 2"), Steam("Steam App 570"));
    }

    [Fact]
    public async Task UpgradeClearsOnlyThePlaceholdersOlderVersionsStoredAsync()
    {
        await UpgradeAsync(
            async options =>
            {
                await using var context = new AppDbContext(options);
                var titles = await context.Downloads.AsNoTracking().OrderBy(row => row.Id).Select(row => row.GameName).ToListAsync();
                Assert.Equal(new string?[] { "Dota 2", null, "Steam App Builder", "Alan Wake 2", null, "Epic Games" }, titles);

                var mappingNames = await context.SteamDepotMappings.AsNoTracking()
                    .OrderBy(row => row.AppId)
                    .Select(row => row.AppName)
                    .ToListAsync();
                Assert.Equal(new string?[] { null, "App Store Pro", null, "Dota 2" }, mappingNames);

                var prefilledName = await context.PrefillCachedDepots.AsNoTracking().Select(row => row.AppName).SingleAsync();
                Assert.Null(prefilledName);
            },
            DotaOwnsDepot571,
            Mapping(71, 7, "App 7"),
            Mapping(81, 8, "App Store Pro"),
            Mapping(91, 9, "Steam App 9"),
            "INSERT INTO \"PrefillCachedDepots\" (\"AppId\", \"AppName\", \"DepotId\", \"ManifestId\", \"TotalBytes\", \"CachedAtUtc\") " +
            "VALUES (7, 'App 7', 71, 1, 0, now())",
            // The depot's owner mapping names the game.
            Steam("Steam App 570"),
            // The owner mapping holds only the "App 7" placeholder, which the upgrade clears first.
            Steam("Steam App 7", appId: 7, depotId: 71),
            Steam("Steam App Builder", appId: 8, depotId: 81),
            Epic("Alan Wake 2"),
            Epic("Epic Games"),
            // A game whose stored rows hold only its service's label keeps the label.
            Epic("Epic Games", appId: "fortnite"));
    }

    [Fact]
    public async Task APlaceholderBesideAnUntitledRowIsListedUnderTheGamesOwnTitleAsync()
    {
        await UpgradeAsync(
            async options =>
            {
                var groups = await RecentGroupsAsync(options);
                var listed = string.Join(", ", groups.Select(group => $"\"{group.Id}\" named \"{group.Name}\""));
                Assert.True(groups.Count == 1 && groups[0].Id == "game-appid-570" && groups[0].Name == "Dota 2",
                    $"the recent-games section lists [{listed}] instead of \"game-appid-570\" named \"Dota 2\"");

                // "latest" pages the aggregate in SQL and "alphabetical" reads the whole grouped set, so both retro
                // paths run.
                foreach (var sort in new[] { "latest", "alphabetical" })
                {
                    var names = await RetroAppNamesAsync(options, sort);
                    Assert.True(names.SequenceEqual(["Dota 2"]),
                        $"the retro view (sort {sort}) shows [{string.Join(", ", names)}] instead of [Dota 2]");
                }
            },
            DotaOwnsDepot571, Steam("Steam App 570"), Steam(null));
    }

    private static async Task<List<DashboardBatchService.DashboardGameGroup>> RecentGroupsAsync(DbContextOptions<AppDbContext> options)
    {
        var service = (DashboardBatchService)RuntimeHelpers.GetUninitializedObject(typeof(DashboardBatchService));
        typeof(DashboardBatchService)
            .GetField("_dbContextFactory", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new TestDbContextFactory(options));
        var section = await (Task<object>)typeof(DashboardBatchService)
            .GetMethod("GetRecentDownloadsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(
                service,
                [null, null, new List<long>(), new List<string>(),"show", new List<ClientExclusionRule>(), null, null, CancellationToken.None])!;
        return (List<DashboardBatchService.DashboardGameGroup>)section.GetType().GetProperty("groups")!.GetValue(section)!;
    }

    private static async Task<List<string>> RetroAppNamesAsync(DbContextOptions<AppDbContext> options, string sort)
    {
        var controller = new DownloadsController(
            new AppDbContext(options),
            CacheScanGateHarness.VisibleClientsStateService(),
            CacheScanGateHarness.CreateProxy<IEventsService>((method, _) => throw new NotSupportedException(method.Name)),
            NullLogger<DownloadsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.GetRetroDownloadsAsync(new RetroDownloadQuery { Sort = sort });
        var page = Assert.IsType<RetroDownloadResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        return page.Items.Select(item => item.AppName).ToList();
    }

    /// <summary>
    /// Brings a scratch database to the schema before the upgrade, stores <paramref name="rows"/> there the way older
    /// versions did, runs the upgrade, hands the database to <paramref name="read"/> and drops it afterwards.
    /// </summary>
    private static async Task UpgradeAsync(Func<DbContextOptions<AppDbContext>, Task> read, params string[] rows)
    {
        await using var fixture = await TestDatabase.CreateAsync();
        var options = ScratchDatabase(fixture);
        await using var context = new AppDbContext(options);
        try
        {
            await context.GetService<IMigrator>().MigrateAsync(MigrationBeforeTheUpgrade);
            foreach (var row in rows)
            {
                await context.Database.ExecuteSqlRawAsync(row);
            }

            await context.Database.MigrateAsync();
            await read(options);
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    private static string Mapping(long depotId, long appId, string appName) =>
        "INSERT INTO \"SteamDepotMappings\" (\"DepotId\", \"AppId\", \"AppName\", \"IsOwner\", \"Source\", \"DiscoveredAt\") " +
        $"VALUES ({depotId}, {appId}, '{appName}', true, 'SteamKit2', now())";

    private static string Steam(string? title, bool isEvicted = false, long appId = 570, long depotId = 571) =>
        Download("steam", title, isEvicted, "\"SteamAppId\", \"DepotId\"", $"{appId}, {depotId}");

    private static string Epic(string title, bool isEvicted = false, string appId = "alanwake2") =>
        Download("epicgames", title, isEvicted, "\"EpicAppId\"", $"'{appId}'");

    private static string Download(string service, string? title, bool isEvicted, string keyColumns, string keys)
    {
        var storedTitle = title is null ? "NULL" : $"'{title}'";
        return $"INSERT INTO \"Downloads\" (\"Service\", \"ClientIp\", \"Datasource\", \"GameName\", {keyColumns}, " +
            "\"CacheHitBytes\", \"CacheMissBytes\", \"IsActive\", \"IsEvicted\", \"StartTimeUtc\", \"EndTimeUtc\") " +
            $"VALUES ('{service}', '{Client}', 'default', {storedTitle}, {keys}, 2048, 1024, false, {isEvicted}, " +
            "now() - interval '2 hours', now() - interval '119 minutes')";
    }

    // A scratch database, as the other migration tests use: CREATE DATABASE waits for a checkpoint.
    private static DbContextOptions<AppDbContext> ScratchDatabase(TestDatabase fixture)
    {
        using var existing = new AppDbContext(fixture.Options);
        var connection = new NpgsqlConnectionStringBuilder(existing.Database.GetConnectionString())
        {
            Database = $"lancache_migration_tests_{Guid.NewGuid():N}",
            SearchPath = "public",
            Pooling = false,
            CommandTimeout = 120
        };
        return new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connection.ConnectionString, options =>
                options.EnableRetryOnFailure(3, TimeSpan.FromSeconds(5), null)).Options;
    }
}
