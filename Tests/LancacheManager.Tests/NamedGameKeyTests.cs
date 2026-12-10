using System.Reflection;
using LancacheManager.Core;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A Blizzard, Riot or Xbox game is removed by its typed key (product code, patchline or product id),
/// so a renamed game goes under every name, and a second edition sharing the title and a keyless row
/// carrying it keep their rows. Every case runs on PostgreSQL, so each query also proves
/// it translates through the provider.
/// </summary>
// The eviction removal cases run on the removal fixture of CacheScanDetectionPhaseTests, so this class
// shares that fixture's collection.
[Collection(nameof(DownloadsEndedEventCollection))]
public class NamedGameKeyTests
{
    private readonly ITestOutputHelper _output;

    public NamedGameKeyTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task KeyedSelection_TakesEveryNameOfTheKeyAndNoKeylessRowOfItsTitleAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedOverwatchRowsAsync(database);
        await using var context = database.Factory.CreateDbContext();

        var selected = await SelectedRowsAsync(context, new RemovalSelection(
            ["alpha"],
            RemovalKind.Named,
            GameName: "Overwatch 2",
            Service: "blizzard",
            GameKey: "pro"));

        Assert.Equal(
            new[] { ("blizzard", "Overwatch", (string?)"pro"), ("blizzard", "Overwatch 2", "pro") },
            selected);
    }

    [Fact]
    public async Task KeyedSelection_FindsTheKeyOnADatasourceThatHoldsOnlyTheOtherNameAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.AddRange(
                Row("blizzard", "Overwatch", "pro"),
                Row("blizzard", "Overwatch 2", "pro", datasource: "beta"));
            await seed.SaveChangesAsync();
        }
        await using var context = database.Factory.CreateDbContext();

        var selected = await SelectedRowsAsync(context, new RemovalSelection(
            ["beta"],
            RemovalKind.Named,
            GameName: "Overwatch",
            Service: "blizzard",
            GameKey: "pro"));

        Assert.Equal(new[] { ("blizzard", "Overwatch 2", (string?)"pro") }, selected);
    }

    [Fact]
    public async Task KeyedDetectionDelete_RemovesTheRowsOfEveryNameOfTheKeyAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.CachedGameDetections.AddRange(
                DetectionRow("blizzard", "Overwatch", "pro"),
                DetectionRow("blizzard", "Overwatch 2", "pro"),
                DetectionRow("blizzard", "World of Warcraft", "wow"),
                DetectionRow("xbox", "Overwatch", "9N3"));
            await seed.SaveChangesAsync();
        }
        var detectionRows = new GameCacheDetectionDataService(
            database.Factory,
            NullLogger<GameCacheDetectionDataService>.Instance);

        await detectionRows.RemoveNamedGameFromCacheAsync("blizzard", "pro");

        await using var context = database.Factory.CreateDbContext();
        var remaining = await context.CachedGameDetections
            .Select(row => row.Service + "/" + row.GameName)
            .OrderBy(name => name)
            .ToListAsync();
        Assert.Equal(new[] { "blizzard/World of Warcraft", "xbox/Overwatch" }, remaining);
    }

    [Fact]
    public async Task TwoEditionsSharingATitle_AreSelectedApartWithTheirPrefillRecordsAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.AddRange(
                Row("xbox", "Halo", "9N1"),
                Row("xbox", "Halo", "9N2"),
                Row("xbox", "Halo", null));
            seed.PrefillCachedApps.AddRange(
                CachedApp("9N1", "Halo"),
                CachedApp("9N2", "Halo"));
            await seed.SaveChangesAsync();
        }
        await using var context = database.Factory.CreateDbContext();

        var selected = await SelectedRowsAsync(context, new RemovalSelection(
            ["alpha"],
            RemovalKind.Named,
            GameName: "Halo",
            Service: "xbox",
            GameKey: "9N1"));
        Assert.Equal(new[] { ("xbox", "Halo", (string?)"9N1") }, selected);

        var keyedRecords = await PrefillCacheService.MatchingCachedApps(
                context,
                context.Downloads.WhereNamedGame("xbox", "9N1"))
            .Select(app => app.AppId)
            .ToListAsync();
        Assert.Equal(new[] { "9N1" }, keyedRecords);
    }

    [Fact]
    public void KeyedSelection_TranslatesTheKeyForPostgres()
    {
        using var context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql("Host=localhost;Database=named_game_key_translation_smoke_test")
                .Options);

        var sql = context.Downloads
            .WhereNamedGame("blizzard", "pro")
            .ToQueryString();

        Assert.Contains("COALESCE", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoEditionsSharingATitle_SaveAsTwoRowsAndKeepTheirIdsOnTheNextSaveAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var detectionRows = DetectionRows(database);

        await detectionRows.SaveGamesAsync([Result("xbox", "Halo", "9N1", 100), Result("xbox", "Halo", "9N2", 200)], incremental: false);
        var first = await SavedRowsAsync(database);
        await detectionRows.SaveGamesAsync([Result("xbox", "Halo", "9N1", 100), Result("xbox", "Halo", "9N2", 200)], incremental: false);
        var second = await SavedRowsAsync(database);

        Assert.Equal(new[] { ("9N1", 100UL), ("9N2", 200UL) }, first.Select(row => (row.XboxAppId!, row.TotalSizeBytes)));
        Assert.Equal(first.Select(row => row.Id), second.Select(row => row.Id));
    }

    [Fact]
    public async Task FullSave_DeletesTheRowOfAnEditionThatIsGoneAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var detectionRows = DetectionRows(database);

        await detectionRows.SaveGamesAsync([Result("xbox", "Halo", "9N1", 100), Result("xbox", "Halo", "9N2", 200)], incremental: false);
        await detectionRows.SaveGamesAsync([Result("xbox", "Halo", "9N1", 100)], incremental: false);

        var rows = await SavedRowsAsync(database);
        Assert.Equal(new[] { "9N1" }, rows.Select(row => row.XboxAppId));
    }

    [Fact]
    public async Task EvictedRecovery_SkipsAnOldNameWhoseKeyIsStillCachedAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.AddRange(
                Row("blizzard", "Overwatch 2", "pro", bytes: 100),
                Row("blizzard", "Overwatch", "pro", bytes: 100, isEvicted: true));
            await seed.SaveChangesAsync();
        }

        var recovered = await DetectionRows(database).RecoverEvictedGamesAsync();

        Assert.Equal(0, recovered);
        Assert.Empty(await SavedRowsAsync(database));
    }

    [Fact]
    public async Task EvictedRecovery_KeepsTwoEditionsOfATitleApartAndARenamedGameAsOneCardAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.AddRange(
                Row("xbox", "Halo", "9N1", bytes: 100, isEvicted: true),
                Row("xbox", "Halo", "9N2", bytes: 100, isEvicted: true),
                Row("blizzard", "Overwatch", "pro", bytes: 100, isEvicted: true),
                Row("blizzard", "Overwatch 2", "pro", bytes: 100, isEvicted: true));
            await seed.SaveChangesAsync();
        }

        var recovered = await DetectionRows(database).RecoverEvictedGamesAsync();

        Assert.Equal(3, recovered);
        var rows = await SavedRowsAsync(database);
        Assert.Equal(
            new[] { ("xbox", "9N1"), ("xbox", "9N2"), ("blizzard", "pro") },
            rows.Select(row => (row.Service!, (row.BattleNetAppId ?? row.RiotAppId ?? row.XboxAppId)!)));
        Assert.All(rows, row => Assert.True(row.IsEvicted));
        var overwatch = rows.Single(row => row.Service == "blizzard");
        Assert.Equal(("pro", null, null), (overwatch.BattleNetAppId, overwatch.RiotAppId, overwatch.XboxAppId));
    }

    [Fact]
    public async Task EvictedCounts_FollowTheKeyOfEachCardAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.CachedGameDetections.AddRange(
                DetectionRow("xbox", "Halo", "9N1"),
                DetectionRow("xbox", "Halo", "9N2"),
                DetectionRow("blizzard", "Overwatch 2", "pro"));
            seed.Downloads.AddRange(
                Row("xbox", "Halo", "9N1", bytes: 10, isEvicted: true),
                Row("xbox", "Halo", "9N1", bytes: 10, isEvicted: true),
                Row("xbox", "Halo", "9N2", bytes: 10, isEvicted: true),
                Row("xbox", "Halo", "9N2", bytes: 10, isEvicted: true),
                Row("xbox", "Halo", "9N2", bytes: 10, isEvicted: true),
                Row("blizzard", "Overwatch", "pro", bytes: 10, isEvicted: true),
                Row("blizzard", "Overwatch 2", "pro", bytes: 10, isEvicted: true));
            await seed.SaveChangesAsync();
        }

        var detection = await DetectionRows(database).LoadDetectionAsync();

        var counts = detection!.Games!
            .Select(game => (GameKey: game.BattleNetAppId ?? game.RiotAppId ?? game.XboxAppId, game.EvictedDownloadsCount))
            .OrderBy(card => card.GameKey, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(new[] { ((string?)"9N1", 2), ("9N2", 3), ("pro", 2) }, counts);
    }

    [Fact]
    public async Task CachedEdition_DoesNotUnevictTheOtherEditionAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            var evicted = DetectionRow("xbox", "Halo", "9N2");
            evicted.IsEvicted = true;
            seed.CachedGameDetections.Add(evicted);
            seed.Downloads.Add(Row("xbox", "Halo", "9N1", bytes: 100));
            await seed.SaveChangesAsync();
        }
        await using var context = database.Factory.CreateDbContext();

        var targets = await DetectionRows(database).GetGamesToUnevictAsync(context, CancellationToken.None);

        Assert.Empty(targets.NamedGameKeys);

        context.Downloads.Add(Row("xbox", "Halo", "9N2", bytes: 100));
        await context.SaveChangesAsync();
        var recached = await DetectionRows(database).GetGamesToUnevictAsync(context, CancellationToken.None);
        Assert.Equal(new[] { NamedGameKey.For("xbox", "9N2") }, recached.NamedGameKeys);
    }

    [Fact]
    public void TwoEditionsFromOneDatasource_AggregateAsTwoGamesWithTheirOwnBytes()
    {
        var aggregated = new Dictionary<string, GameCacheInfo>(StringComparer.Ordinal);
        foreach (var (datasource, game) in new[]
                 {
                     ("alpha", Result("xbox", "Halo", "9N1", 100)),
                     ("alpha", Result("xbox", "Halo", "9N2", 200)),
                     ("beta", Result("xbox", "Halo", "9N1", 50))
                 })
        {
            if (!aggregated.TryAdd(GamesOnDiskCalculator.GetGameKey(game), game))
            {
                GameCacheInfoMergeHelper.MergeGame(aggregated[GamesOnDiskCalculator.GetGameKey(game)], game, datasource);
            }
        }

        var sizes = aggregated.Values
            .Select(game => (game.XboxAppId, game.TotalSizeBytes))
            .OrderBy(game => game.XboxAppId, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(new[] { ((string?)"9N1", 150UL), ("9N2", 200UL) }, sizes);
    }

    [Fact]
    public async Task KeyedEvictedRemoval_TakesTheRowsOfTheKeyAndLeavesAKeylessRowOfTheTitleAsync()
    {
        await using var run = await EvictionRun.CreateAsync();
        await SeedWithLogEntriesAsync(
            run.Database,
            Row("blizzard", "Overwatch 2", "pro", bytes: 100, isEvicted: true),
            Row("blizzard", "Overwatch", "pro", bytes: 100, isEvicted: true),
            Row("blizzard", "Overwatch", null, bytes: 100, isEvicted: true),
            Row("blizzard", "World of Warcraft", "wow", bytes: 100, isEvicted: true),
            Row("steam", "Overwatch", null, steamAppId: 2357570, bytes: 100, isEvicted: true),
            Row("xbox", "Overwatch", null, bytes: 100, isEvicted: true));
        await using (var seed = run.Database.Factory.CreateDbContext())
        {
            var removed = DetectionRow("blizzard", "Overwatch 2", "pro");
            removed.IsEvicted = true;
            seed.CachedGameDetections.AddRange(removed, DetectionRow("blizzard", "World of Warcraft", "wow"));
            await seed.SaveChangesAsync();
        }

        var removalId = await run.Scan.StartScopedEvictionRemovalAsync(
            EvictionScope.Named,
            "blizzard",
            resolvedGameName: "Overwatch 2",
            resolvedGameAppId: "0",
            CancellationToken.None,
            namedGameName: "Overwatch 2",
            namedGameKey: "pro");

        Assert.Equal(OperationStatus.Completed, (await run.WaitForCompletedRepairAsync(removalId)).Outcome);
        // The keyless "Overwatch" row carries no key, so only its title would tie it to "pro".
        Assert.Equal(
            new[] { "blizzard/Overwatch/", "blizzard/World of Warcraft/wow", "steam/Overwatch/", "xbox/Overwatch/" },
            await DownloadRowsAsync(run.Database));
        await using var context = run.Database.Factory.CreateDbContext();
        Assert.Equal(
            new[] { "blizzard/World of Warcraft" },
            await context.CachedGameDetections.Select(row => row.Service + "/" + row.GameName).ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EvictedRemoval_KeepsTheLogLinesOfAUrlAStillCachedGameOfTheServiceAlsoRequestedAsync(bool bulk)
    {
        await using var run = await EvictionRun.CreateAsync();
        var evicted = Row("blizzard", "Overwatch 2", "pro", bytes: 100, isEvicted: true);
        var cached = Row("blizzard", "World of Warcraft", "wow", bytes: 100);
        await SeedWithLogEntriesAsync(run.Database, evicted, cached);
        await using (var seed = run.Database.Factory.CreateDbContext())
        {
            // Both games requested one archive file, which stays on disk for the cached game.
            seed.LogEntries.AddRange(new[] { evicted, cached }.Select(download => new LogEntryRecord
            {
                Timestamp = DateTime.UtcNow,
                ClientIp = download.ClientIp,
                Service = download.Service,
                Method = "GET",
                Url = "/blizzard/shared/index",
                StatusCode = 200,
                Datasource = download.Datasource,
                DownloadId = download.Id
            }));
            await seed.SaveChangesAsync();
        }

        var removalId = bulk
            ? await run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None)
            : await run.Scan.StartScopedEvictionRemovalAsync(
                EvictionScope.Named,
                "blizzard",
                resolvedGameName: "Overwatch 2",
                resolvedGameAppId: "0",
                CancellationToken.None,
                namedGameName: "Overwatch 2",
                namedGameKey: "pro");

        Assert.Equal(OperationStatus.Completed, (await run.WaitForCompletedRepairAsync(removalId)).Outcome);
        var purged = Assert.Single(run.PurgeRuns).Input;
        Assert.Contains("/blizzard/Overwatch 2/pro", purged, StringComparison.Ordinal);
        Assert.DoesNotContain("/blizzard/shared/index", purged, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RestoredEvictedRemoval_SelectsByTheStoredKeyAsync()
    {
        await using var run = await EvictionRun.CreateAsync();
        await SeedWithLogEntriesAsync(
            run.Database,
            Row("blizzard", "Overwatch 2", "pro", bytes: 100, isEvicted: true),
            Row("blizzard", "Overwatch", null, bytes: 100, isEvicted: true),
            Row("xbox", "Overwatch", null, bytes: 100, isEvicted: true));
        var alpha = Assert.Single(run.Datasources.GetDatasources());
        // A removal stopped inside its log step: its repair finishes that step from the stored selection.
        var repair = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.EvictionRemoval,
            Name = "Eviction Removal",
            StartedAt = DateTime.UtcNow.AddMinutes(-1),
            Sources =
            [
                new OperationRepairSource
                {
                    Datasource = alpha.Name,
                    LogRoot = alpha.LogPath,
                    CacheRoot = alpha.CachePath,
                    KeyScheme = LogSourceLayout.LayoutMonolithic,
                    ResetLogPositions = true,
                    RefreshDownloads = true,
                    RefreshDetection = true,
                    InvalidateCorruption = true
                }
            ],
            EvictionRemoval = new EvictionRemovalRepair
            {
                Selection = new EvictionRemovalMetadata
                {
                    Scope = "named",
                    Key = "blizzard",
                    GameName = "Overwatch 2",
                    GameKey = "pro"
                },
                StageKey = "signalr.evictionRemove.starting.entity"
            }
        };
        await run.Repairs.PrepareRepairAsync(repair, CancellationToken.None);
        await run.Repairs.StartWorkAsync(repair.Id, alpha.Name, CancellationToken.None);
        await run.Repairs.StartWorkAsync(repair.Id, datasource: null, CancellationToken.None);
        await run.Repairs.MarkLogRewriteStartedAsync(repair.Id, alpha.Name);
        await run.Repairs.FinishRepairAsync(repair.Id, success: false, canceled: true, error: null);

        await run.WaitForCompletedRepairAsync(repair.Id);

        Assert.Equal(new[] { "blizzard/Overwatch/", "xbox/Overwatch/" }, await DownloadRowsAsync(run.Database));
        var purged = Assert.Single(run.PurgeRuns).Input;
        Assert.Contains("/blizzard/Overwatch 2/pro", purged, StringComparison.Ordinal);
        Assert.DoesNotContain("/blizzard/Overwatch/", purged, StringComparison.Ordinal);
        Assert.DoesNotContain("/xbox/", purged, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeyedConflictScope_MeetsSameGameAndServiceAndOtherEditionAsOverlapAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-named-key-conflict-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var repairs = await OperationRepairTests.RepairHarness.CreateAsync(root);
            OperationConflictChecker CheckerOver(UnifiedOperationTracker tracker) =>
                new(tracker, repairs.Owner, NullLogger<OperationConflictChecker>.Instance);

            // A removal of "pro" started from the card under its old name, and a "Remove evicted" of
            // "pro" sent from the card under its new name: the route builds the scope from the key.
            var keyedRemoval = NewTracker();
            keyedRemoval.RegisterOperation(
                OperationType.GameRemoval,
                "Game Removal: Overwatch",
                new CancellationTokenSource(),
                new RemovalMetrics
                {
                    EntityKind = "named",
                    EntityKey = ConflictScope.NamedGame("blizzard", "pro").Key,
                    EntityName = "Overwatch",
                    Service = "blizzard",
                    GameKey = "pro"
                });
            var evictedBehindRemoval = await CheckerOver(keyedRemoval).CheckAsync(
                OperationType.EvictionRemoval,
                ConflictScope.NamedGame("blizzard", "pro"),
                CancellationToken.None) is not null;

            // The other way round: a running "Remove evicted" holds the scope of its stored selection.
            var keyedEviction = NewTracker();
            RegisterNamedEviction(keyedEviction, "blizzard", "Overwatch 2", "pro");
            var removalBehindEvicted = await CheckerOver(keyedEviction).CheckAsync(
                OperationType.GameRemoval,
                ConflictScope.NamedGame("blizzard", "pro"),
                CancellationToken.None) is not null;

            // A named "Remove evicted" is a game of its service, so a service removal waits for it.
            var namedEviction = NewTracker();
            RegisterNamedEviction(namedEviction, "blizzard", "Diablo", "fenris");
            var serviceBehindEvicted = await CheckerOver(namedEviction).CheckAsync(
                OperationType.ServiceRemoval,
                ConflictScope.Service("blizzard"),
                CancellationToken.None) is not null;

            // One assert, so a failure shows every case.
            Assert.Equal((true, true, true), (evictedBehindRemoval, removalBehindEvicted, serviceBehindEvicted));

            // Two editions sharing a title keep separate scopes: another game removal waits on the
            // cache lock as overlappingEntity (not duplicate), while evicted removal stays clear.
            var firstEdition = NewTracker();
            firstEdition.RegisterOperation(
                OperationType.GameRemoval,
                "Game Removal: Halo",
                new CancellationTokenSource(),
                new RemovalMetrics
                {
                    EntityKind = "named",
                    EntityKey = ConflictScope.NamedGame("xbox", "9N1").Key,
                    EntityName = "Halo",
                    Service = "xbox",
                    GameKey = "9N1"
                });
            RegisterNamedEviction(firstEdition, "xbox", "Halo", "9N1");
            var otherEditionGameConflict = await CheckerOver(firstEdition).CheckAsync(
                OperationType.GameRemoval,
                ConflictScope.NamedGame("xbox", "9N2"),
                CancellationToken.None);
            Assert.NotNull(otherEditionGameConflict);
            Assert.Equal("errors.conflict.overlappingEntity", otherEditionGameConflict!.StageKey);
            Assert.Null(await CheckerOver(firstEdition).CheckAsync(
                OperationType.EvictionRemoval,
                ConflictScope.NamedGame("xbox", "9N2"),
                CancellationToken.None));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EvictionMark_GroupsTheDownloadsOfEachDetectionRowByItsKeyAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.CachedGameDetections.AddRange(
                DetectionRow("xbox", "Halo", "9N1"),
                DetectionRow("xbox", "Halo", "9N2"),
                DetectionRow("blizzard", "Overwatch 2", "pro"));
            seed.Downloads.AddRange(
                Row("xbox", "Halo", "9N1", bytes: 10, isEvicted: true),
                Row("xbox", "Halo", "9N2", bytes: 10),
                Row("blizzard", "Overwatch 2", "pro", bytes: 10, isEvicted: true),
                Row("blizzard", "Overwatch", "pro", bytes: 10));
            await seed.SaveChangesAsync();
        }
        await using var context = database.Factory.CreateDbContext();

        await CacheReconciliationService.EvictCachedGameDetectionsAsync(context, NullLogger.Instance, CancellationToken.None);

        // Only the edition whose own downloads are all evicted; "pro" still has its "Overwatch" rows.
        var evicted = await context.CachedGameDetections
            .Where(row => row.IsEvicted)
            .Select(row => row.BattleNetAppId ?? row.RiotAppId ?? row.XboxAppId)
            .ToListAsync();
        Assert.Equal(new[] { "9N1" }, evicted);
    }

    [Fact]
    public async Task NamedEvictedRemoval_DeletesOnlyThePrefillRecordOfTheRemovedEditionAsync()
    {
        await using var run = await EvictionRun.CreateAsync();
        var recordedAt = DateTime.UtcNow.AddHours(-2);
        var halo1 = Row("xbox", "Halo", "9N1", bytes: 100, isEvicted: true);
        var halo2 = Row("xbox", "Halo", "9N2", bytes: 100, isEvicted: true);
        halo1.EvictedAtUtc = recordedAt.AddHours(1);
        halo2.EvictedAtUtc = recordedAt.AddHours(1);
        await SeedWithLogEntriesAsync(run.Database, halo1, halo2);
        await using (var seed = run.Database.Factory.CreateDbContext())
        {
            var first = CachedApp("9N1", "Halo");
            var second = CachedApp("9N2", "Halo");
            first.CachedAtUtc = recordedAt;
            second.CachedAtUtc = recordedAt;
            seed.PrefillCachedApps.AddRange(first, second);
            await seed.SaveChangesAsync();
        }

        var removalId = await run.Scan.StartScopedEvictionRemovalAsync(
            EvictionScope.Named,
            "xbox",
            resolvedGameName: "Halo",
            resolvedGameAppId: "0",
            CancellationToken.None,
            namedGameName: "Halo",
            namedGameKey: "9N1");

        Assert.Equal(OperationStatus.Completed, (await run.WaitForCompletedRepairAsync(removalId)).Outcome);
        await using var context = run.Database.Factory.CreateDbContext();
        Assert.Equal(new[] { "9N2" }, await context.PrefillCachedApps.Select(app => app.AppId).ToListAsync());
    }

    // Each prefill record matches a download of its own key; a keyless download carrying the record's
    // title is not that record's game.
    [Fact]
    public async Task PrefillRecords_MatchDownloadsByTheirKeyOnlyAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.AddRange(
                Row("blizzard", "World of Warcraft", null),
                Row("riot", "VALORANT", null),
                Row("xbox", "Halo", null));
            seed.PrefillCachedApps.AddRange(
                CachedApp("wow", "World of Warcraft", PrefillPlatform.BattleNet),
                CachedApp("valorant", "VALORANT", PrefillPlatform.Riot),
                CachedApp("9N1", "Halo"));
            await seed.SaveChangesAsync();
        }
        await using var context = database.Factory.CreateDbContext();

        var byTitle = await PrefillCacheService.MatchingCachedApps(context, context.Downloads)
            .Select(app => app.AppId)
            .ToListAsync();
        Assert.Empty(byTitle);

        context.Downloads.AddRange(
            Row("blizzard", "World of Warcraft", "wow"),
            Row("riot", "VALORANT", "valorant"),
            Row("xbox", "Halo", "9N1"));
        await context.SaveChangesAsync();
        var byKey = await PrefillCacheService.MatchingCachedApps(context, context.Downloads)
            .Select(app => app.AppId)
            .OrderBy(appId => appId)
            .ToListAsync();
        Assert.Equal(new[] { "9N1", "valorant", "wow" }, byKey);
    }

    [Fact]
    public async Task Upgrade_GivesAnOldNamedRowTheOneKeyOfItsDownloadsAndClearsATwoEditionRowAsync()
    {
        await using var fixture = await TestDatabase.CreateAsync();
        await using var context = new AppDbContext(fixture.ScratchOptions());
        try
        {
            await context.GetService<IMigrator>().MigrateAsync("20261117082023_AddDownloadsEvictedAtUtc");
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"CachedGameDetections\" (\"GameAppId\", \"EpicAppId\", \"Service\", \"GameName\", \"CacheFilesFound\", " +
                "\"TotalSizeBytes\", \"DepotIdsJson\", \"SampleUrlsJson\", \"DatasourcesJson\", \"IsEvicted\", \"IsUnresolvedDepot\", " +
                "\"LastDetectedUtc\", \"CreatedAtUtc\") VALUES " +
                "(0, NULL, 'blizzard', 'World of Warcraft', 1, 1, '[]', '[]', '[]', true, false, now(), now()), " +
                "(0, NULL, 'xbox', 'Halo', 1, 1, '[]', '[]', '[]', false, false, now(), now()), " +
                "(0, NULL, 'riot', 'Legends', 1, 1, '[]', '[]', '[]', false, false, now(), now())");
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"Downloads\" (\"Service\", \"GameName\", \"BattleNetProductCode\", \"RiotPatchline\", \"XboxProductId\", " +
                "\"ClientIp\", \"Datasource\", \"CacheHitBytes\", \"CacheMissBytes\", \"IsActive\", \"IsEvicted\", \"StartTimeUtc\", " +
                "\"EndTimeUtc\") VALUES " +
                "('blizzard', 'World of Warcraft', 'wow', NULL, NULL, '10.0.0.5', 'alpha', 0, 100, false, false, now(), now()), " +
                "('blizzard', 'World of Warcraft', NULL, NULL, NULL, '10.0.0.5', 'alpha', 0, 100, false, true, now(), now()), " +
                "('xbox', 'Halo', NULL, NULL, '9N1', '10.0.0.5', 'alpha', 0, 100, false, false, now(), now()), " +
                "('xbox', 'Halo', NULL, NULL, '9N2', '10.0.0.5', 'alpha', 0, 100, false, false, now(), now()), " +
                "('riot', 'Legends', NULL, NULL, NULL, '10.0.0.5', 'alpha', 0, 100, false, false, now(), now())");

            await context.Database.MigrateAsync();

            var rows = await context.CachedGameDetections
                .AsNoTracking()
                .OrderBy(row => row.Service)
                .Select(row => new { row.Service, GameKey = row.BattleNetAppId ?? row.RiotAppId ?? row.XboxAppId })
                .ToListAsync();
            Assert.Equal(
                new[] { ("blizzard", (string?)"wow") },
                rows.Select(row => (row.Service!, row.GameKey)));
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Upgrade_KeysANamedDownloadFromItsNameOrClearsTheNameForTheMappingAsync()
    {
        await using var fixture = await TestDatabase.CreateAsync();
        var options = fixture.ScratchOptions();
        await using var context = new AppDbContext(options);
        try
        {
            await context.GetService<IMigrator>().MigrateAsync("20261117081936_AddPrefillAddressProbes");
            // The World of Warcraft row's last request was a shared path: before this version the ingest
            // named a row from its batch's main product but kept the batch's last URL.
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"Downloads\" (\"Service\", \"GameName\", \"XboxProductId\", \"LastUrl\", \"ClientIp\", \"Datasource\", " +
                "\"CacheHitBytes\", \"CacheMissBytes\", \"IsActive\", \"IsEvicted\", \"StartTimeUtc\", \"EndTimeUtc\") VALUES " +
                "('riot', 'Valorant', NULL, '/channels/public/bundles/A.bundle', '10.0.0.5', 'alpha', 0, 100, false, false, now(), now()), " +
                "('blizzard', 'World of Warcraft', NULL, '/tpr/configs/data/ab/cd/abcdef', '10.0.0.5', 'alpha', 0, 100, false, false, now(), now()), " +
                "('blizzard', 'Battle.net (shared)', NULL, '/tpr/configs/data/ab/cd/abcdef', '10.0.0.5', 'alpha', 0, 100, false, false, now(), now()), " +
                "('blizzard', 'Old Blizzard Title', NULL, '/tpr/agent/data/ab/cd/abcdef', '10.0.0.5', 'alpha', 0, 100, false, false, now(), now()), " +
                "('xbox', 'Halo', NULL, '/filestreamingservice/files/halo/abc', '10.0.0.5', 'alpha', 0, 100, false, false, now(), now()), " +
                "('xbox', 'Forza', '9N1', '/filestreamingservice/files/forza/abc', '10.0.0.5', 'alpha', 0, 100, false, false, now(), now())");
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"CachedGameDetections\" (\"GameAppId\", \"EpicAppId\", \"Service\", \"GameName\", \"CacheFilesFound\", " +
                "\"TotalSizeBytes\", \"DepotIdsJson\", \"SampleUrlsJson\", \"DatasourcesJson\", \"IsEvicted\", \"IsUnresolvedDepot\", " +
                "\"LastDetectedUtc\", \"CreatedAtUtc\") VALUES " +
                "(0, NULL, 'riot', 'Valorant', 1, 1, '[]', '[]', '[]', false, false, now(), now()), " +
                "(0, NULL, 'blizzard', 'Old Blizzard Title', 1, 1, '[]', '[]', '[]', false, false, now(), now())");

            await context.Database.MigrateAsync();

            Assert.Equal(
                new DownloadKeys[]
                {
                    new("riot", "Valorant", null, "valorant", null),
                    new("blizzard", "World of Warcraft", "wow", null, null),
                    new("blizzard", "Battle.net (shared)", "shared", null, null),
                    new("blizzard", null, null, null, null),
                    new("wsus", null, null, null, null),
                    new("xbox", "Forza", null, null, "9N1")
                },
                await ReadDownloadKeysAsync(context));
            // The Valorant row takes the key its downloads now carry; the row no download keys goes for
            // the next detection scan to write keyed.
            Assert.Equal(
                new[] { ("riot", (string?)"valorant") },
                (await context.CachedGameDetections.AsNoTracking()
                    .Select(row => new { row.Service, GameKey = row.BattleNetAppId ?? row.RiotAppId ?? row.XboxAppId })
                    .ToListAsync())
                    .Select(row => (row.Service!, row.GameKey)));

            // The start-up Blizzard pass names only rows without a name, so the World of Warcraft row keeps
            // its game's key and the cleared row is named from its last URL.
            var mapping = new BattleNetMappingService(
                new TestDbContextFactory(options),
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                NewTracker(),
                NullLogger<BattleNetMappingService>.Instance);
            Assert.Equal(1, await mapping.ResolveDownloadsAsync(new RunNotice(NotificationMode.Hidden, RunTrigger.Startup)));
            var blizzard = (await ReadDownloadKeysAsync(context))
                .Where(row => row.Service == "blizzard")
                .Select(row => (row.GameName, row.BattleNetAppId));
            Assert.Equal(
                new (string?, string?)[]
                {
                    ("World of Warcraft", "wow"),
                    ("Battle.net (shared)", "shared"),
                    ("Battle.net (shared)", "shared")
                },
                blizzard);
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Upgrade_CountsOnlyTheNamedRowsItClearsAsync()
    {
        await using var fixture = await TestDatabase.CreateAsync();
        await using var context = new AppDbContext(fixture.ScratchOptions());
        try
        {
            await context.GetService<IMigrator>().MigrateAsync("20261117081936_AddPrefillAddressProbes");
            // s1 and s2 carry catalog names; s3 a name in no catalog; s4 an Xbox URL a titled pattern
            // matches; s5 an Xbox URL none matches; s6 no URL.
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"Downloads\" (\"Service\", \"GameName\", \"LastUrl\", \"ClientIp\", \"Datasource\", " +
                "\"CacheHitBytes\", \"CacheMissBytes\", \"IsActive\", \"IsEvicted\", \"StartTimeUtc\", \"EndTimeUtc\") VALUES " +
                "('blizzard', 'Overwatch', NULL, '10.0.0.5', 'alpha', 0, 100, false, false, now(), now()), " +
                "('blizzard', 'Diablo IV', '/tpr/fenris/data/ab/cd/abcdef', '10.0.0.5', 'alpha', 0, 100, false, false, now(), now()), " +
                "('blizzard', 'Old Blizzard Title', '/tpr/configs/data/ab/cd/abcdef', '10.0.0.5', 'alpha', 0, 100, false, false, now(), now()), " +
                "('xbox', 'Halo', '/filestreamingservice/files/halo-fragment/abc', '10.0.0.5', 'alpha', 0, 100, false, false, now(), now()), " +
                "('xbox', 'Forza', '/filestreamingservice/files/other/abc', '10.0.0.5', 'alpha', 0, 100, false, false, now(), now()), " +
                "('xbox', 'Gears', NULL, '10.0.0.5', 'alpha', 0, 100, false, false, now(), now())");
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"XboxCdnPatterns\" (\"ProductId\", \"Title\", \"UrlFragment\", \"CdnHost\", \"DiscoveredAtUtc\", \"LastSeenAtUtc\") " +
                "VALUES ('9N1', 'Halo', 'halo-fragment', 'assets1.xboxlive.com', now(), now())");

            // Before the upgrade: the rows the upgrade clears with no URL to name them again, the Xbox rows
            // no titled pattern matches, and the Blizzard rows whose name no catalog holds.
            var noUrl = await CountAsync(context, $"""
                SELECT count(*) FILTER (WHERE "LastUrl" IS NULL)::int AS "Value" FROM "Downloads"
                WHERE "GameAppId" IS NULL AND "EpicAppId" IS NULL AND "GameName" IS NOT NULL
                  AND "XboxProductId" IS NULL AND lower("Service") IN ('blizzard','xbox')
                  AND NOT (lower("Service") = 'blizzard' AND "GameName" IN ({FrozenCatalogNames}))
                """);
            var unmatchedXbox = await CountAsync(context, """
                SELECT count(*)::int AS "Value" FROM "Downloads" d
                WHERE lower(d."Service") = 'xbox' AND d."GameName" IS NOT NULL AND d."XboxProductId" IS NULL
                  AND d."GameAppId" IS NULL AND d."EpicAppId" IS NULL
                  AND NOT EXISTS (SELECT 1 FROM "XboxCdnPatterns" p
                                  WHERE p."Title" <> '' AND d."LastUrl" ILIKE concat('%', p."UrlFragment", '%'))
                """);
            var offCatalogBlizzard = await CountAsync(context, $"""
                SELECT count(*)::int AS "Value" FROM "Downloads"
                WHERE lower("Service") = 'blizzard' AND "GameAppId" IS NULL AND "EpicAppId" IS NULL
                  AND "GameName" IS NOT NULL AND "GameName" NOT IN ({FrozenCatalogNames})
                """);
            _output.WriteLine($"no_url={noUrl} unmatched_xbox={unmatchedXbox} off_catalog_blizzard={offCatalogBlizzard}");
            Assert.Equal((1, 2, 1), (noUrl, unmatchedXbox, offCatalogBlizzard));

            await context.Database.MigrateAsync();

            var rows = await ReadDownloadKeysAsync(context);
            foreach (var row in rows.Where(row => row.GameName == null))
            {
                _output.WriteLine($"unnamed until the start-up passes: service={row.Service}");
            }
            Assert.Equal(
                new (string, string?, string?)[]
                {
                    ("blizzard", "Overwatch", "pro"),
                    ("blizzard", "Diablo IV", "fenris"),
                    ("blizzard", null, null),
                    ("wsus", null, null),
                    ("wsus", null, null),
                    ("wsus", null, null)
                },
                rows.Select(row => (row.Service, row.GameName, row.BattleNetAppId)));
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>
    /// The Blizzard names the upgrade keys from, as frozen in 20261117082001_AddDownloadsRiotAndBattleNetKeys.
    /// </summary>
    private const string FrozenCatalogNames =
        "'Blizzard Arcade Collection', 'Diablo', 'Diablo Immortal', 'Diablo II: Resurrected', 'Diablo III', " +
        "'Diablo IV', 'Hearthstone', 'Heroes of the Storm', 'StarCraft: Remastered', 'StarCraft II', 'Overwatch', " +
        "'Warcraft I: Remastered', 'Warcraft II: Battle.net Edition', 'Warcraft II: Remastered', 'Warcraft III: Reforged', " +
        "'Warcraft Rumble', 'World of Warcraft', 'Call of Duty: Black Ops 4', 'Call of Duty: Black Ops 6', " +
        "'Call of Duty: Black Ops Cold War', 'Call of Duty: Modern Warfare (2019)', 'Call of Duty: Modern Warfare II', " +
        "'Call of Duty: Modern Warfare III', 'Call of Duty', 'Call of Duty: Modern Warfare 2 Remastered', " +
        "'Call of Duty: Vanguard', 'Crash Bandicoot 4', 'Tony Hawk''s Pro Skater 3 + 4', 'Avowed', 'DOOM: The Dark Ages', " +
        "'The Outer Worlds 2', 'Sea of Thieves', 'The Witcher 3: Wild Hunt — Remastered', 'Cyberpunk 2077', " +
        "'Battle.net (shared)'";

    private static async Task<List<DownloadKeys>> ReadDownloadKeysAsync(AppDbContext context) =>
        await context.Downloads
            .AsNoTracking()
            .OrderBy(download => download.Id)
            .Select(download => new DownloadKeys(
                download.Service,
                download.GameName,
                download.BattleNetAppId,
                download.RiotAppId,
                download.XboxAppId))
            .ToListAsync();

    private static async Task<int> CountAsync(AppDbContext context, string sql) =>
        (await context.Database.SqlQueryRaw<int>(sql).ToListAsync()).Single();

    private sealed record DownloadKeys(
        string Service,
        string? GameName,
        string? BattleNetAppId,
        string? RiotAppId,
        string? XboxAppId);

    private static UnifiedOperationTracker NewTracker() =>
        new(new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance);

    private static void RegisterNamedEviction(UnifiedOperationTracker tracker, string service, string gameName, string gameKey) =>
        tracker.RegisterOperation(
            OperationType.EvictionRemoval,
            $"Evicted Data Removal (named: {service}:{gameName})",
            new CancellationTokenSource(),
            new EvictionRemovalMetadata { Scope = "named", Key = service, GameName = gameName, GameKey = gameKey });

    private static async Task SeedWithLogEntriesAsync(TestDatabase database, params Download[] downloads)
    {
        await using var seed = database.Factory.CreateDbContext();
        seed.Downloads.AddRange(downloads);
        await seed.SaveChangesAsync();
        seed.LogEntries.AddRange(downloads.Select(download => new LogEntryRecord
        {
            Timestamp = DateTime.UtcNow,
            ClientIp = download.ClientIp,
            Service = download.Service,
            Method = "GET",
            Url = $"/{download.Service}/{download.GameName}/{download.BattleNetAppId ?? download.XboxAppId}",
            StatusCode = 200,
            Datasource = download.Datasource,
            DownloadId = download.Id
        }));
        await seed.SaveChangesAsync();
    }

    private static async Task<List<string>> DownloadRowsAsync(TestDatabase database)
    {
        await using var context = database.Factory.CreateDbContext();
        var rows = await context.Downloads
            .Select(download => download.Service + "/" + download.GameName + "/"
                + (download.BattleNetAppId ?? download.RiotAppId ?? download.XboxAppId ?? ""))
            .ToListAsync();
        return rows.Order(StringComparer.Ordinal).ToList();
    }

    private static GameCacheDetectionDataService DetectionRows(TestDatabase database) =>
        new(database.Factory, NullLogger<GameCacheDetectionDataService>.Instance);

    private static async Task<List<CachedGameDetection>> SavedRowsAsync(TestDatabase database)
    {
        await using var context = database.Factory.CreateDbContext();
        return await context.CachedGameDetections
            .AsNoTracking()
            .OrderBy(row => row.BattleNetAppId ?? row.RiotAppId ?? row.XboxAppId)
            .ThenBy(row => row.Id)
            .ToListAsync();
    }

    private static GameCacheInfo Result(string service, string gameName, string? gameKey, ulong bytes) => new()
    {
        SteamAppId = 0,
        Service = service,
        GameName = gameName,
        BattleNetAppId = service == "blizzard" ? gameKey : null,
        RiotAppId = service == "riot" ? gameKey : null,
        XboxAppId = service == "xbox" ? gameKey : null,
        CacheFilesFound = 1,
        TotalSizeBytes = bytes
    };

    private static async Task SeedOverwatchRowsAsync(TestDatabase database)
    {
        await using var seed = database.Factory.CreateDbContext();
        seed.Downloads.AddRange(
            Row("blizzard", "Overwatch 2", "pro"),
            Row("blizzard", "Overwatch", "pro"),
            Row("blizzard", "Overwatch", null),
            Row("blizzard", "World of Warcraft", "wow"),
            Row("steam", "Overwatch", null, steamAppId: 2357570),
            Row("xbox", "Overwatch", null));
        await seed.SaveChangesAsync();
    }

    private static async Task<List<(string Service, string GameName, string? GameKey)>> SelectedRowsAsync(
        AppDbContext context,
        RemovalSelection selection)
    {
        var rows = await CacheManagementService.SelectRemovalDownloads(context, selection).ToListAsync();
        return rows
            .Select(row => (row.Service, row.GameName!, row.BattleNetAppId ?? row.RiotAppId ?? row.XboxAppId))
            .OrderBy(row => row.Service, StringComparer.Ordinal)
            .ThenBy(row => row.Item2, StringComparer.Ordinal)
            .ThenBy(row => row.Item3, StringComparer.Ordinal)
            .ToList();
    }

    private static Download Row(
        string service,
        string gameName,
        string? gameKey,
        string datasource = "alpha",
        long? steamAppId = null,
        long bytes = 0,
        bool isEvicted = false) => new()
    {
        Service = service,
        GameName = gameName,
        SteamAppId = steamAppId,
        CacheMissBytes = bytes,
        IsEvicted = isEvicted,
        BattleNetAppId = service == "blizzard" ? gameKey : null,
        RiotAppId = service == "riot" ? gameKey : null,
        XboxAppId = service == "xbox" ? gameKey : null,
        Datasource = datasource,
        ClientIp = "10.0.0.5",
        StartTimeUtc = DateTime.UtcNow.AddMinutes(-1),
        EndTimeUtc = DateTime.UtcNow
    };

    private static CachedGameDetection DetectionRow(string service, string gameName, string? gameKey) => new()
    {
        SteamAppId = 0,
        EpicAppId = null,
        Service = service,
        GameName = gameName,
        BattleNetAppId = service == "blizzard" ? gameKey : null,
        RiotAppId = service == "riot" ? gameKey : null,
        XboxAppId = service == "xbox" ? gameKey : null,
        CacheFilesFound = 1,
        TotalSizeBytes = 1,
        LastDetectedUtc = DateTime.UtcNow,
        CreatedAtUtc = DateTime.UtcNow
    };

    private static PrefillCachedApp CachedApp(string appId, string appName, PrefillPlatform platform = PrefillPlatform.Xbox) => new()
    {
        Platform = platform,
        AppId = appId,
        AppName = appName,
        CachedAtUtc = DateTime.UtcNow.AddHours(-1)
    };

    /// <summary>
    /// The eviction removal fixture of <see cref="CacheScanDetectionPhaseTests"/> with one datasource,
    /// reached by reflection because it is private there.
    /// </summary>
    internal sealed class EvictionRun : IAsyncDisposable
    {
        private static readonly Type RunType = typeof(CacheScanDetectionPhaseTests)
            .GetNestedType("RepairRun", BindingFlags.NonPublic)!;

        private readonly IAsyncDisposable _run;

        private EvictionRun(IAsyncDisposable run) => _run = run;

        public CacheReconciliationService Scan => Get<CacheReconciliationService>("Scan");
        public TestDatabase Database => Get<TestDatabase>("Database");
        public OperationStateService Repairs => Get<OperationStateService>("Repairs");
        public DatasourceService Datasources => Get<DatasourceService>("Datasources");

        /// <summary>Each log purge the removal launched: the log folder and the input it was given.</summary>
        public IEnumerable<(string Logs, string Input)> PurgeRuns
        {
            get
            {
                var rust = RunType.GetProperty("Rust")!.GetValue(_run)!;
                return (IEnumerable<(string Logs, string Input)>)rust.GetType().GetProperty("Runs")!.GetValue(rust)!;
            }
        }

        public static async Task<EvictionRun> CreateAsync()
        {
            var created = (Task)RunType.GetMethod("CreateAsync", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, [new[] { ("alpha", new[] { "access.log" }, false) }])!;
            await created;
            return new EvictionRun((IAsyncDisposable)created.GetType().GetProperty("Result")!.GetValue(created)!);
        }

        public Task<OperationRepair> WaitForCompletedRepairAsync(Guid operationId) =>
            (Task<OperationRepair>)RunType.GetMethod("WaitForCompletedRepairAsync")!.Invoke(_run, [operationId])!;

        /// <summary>The startup recovery's save of an Evicted Items row for a game it found without one.</summary>
        public async Task SaveRecoveredRowAsync(long steamAppId)
        {
            await using var save = Database.Factory.CreateDbContext();
            var savedAt = DateTime.UtcNow;
            save.CachedGameDetections.Add(new CachedGameDetection
            {
                SteamAppId = steamAppId,
                GameName = "Dota 2",
                Service = "steam",
                IsEvicted = true,
                LastDetectedUtc = savedAt,
                CreatedAtUtc = savedAt
            });
            await save.SaveChangesAsync();
        }

        public ValueTask DisposeAsync() => _run.DisposeAsync();

        private T Get<T>(string name) => (T)RunType.GetProperty(name)!.GetValue(_run)!;
    }
}
