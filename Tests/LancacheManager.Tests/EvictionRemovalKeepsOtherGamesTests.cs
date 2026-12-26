using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Removing the evicted records of one service or game takes the records its dialog counted and nothing of another
/// entity: a service's own named games keep their download history, and a game that used the same Steam depot keeps
/// its access log lines, which are what a log import from the start rebuilds its history from.
/// </summary>
public sealed class EvictionRemovalKeepsOtherGamesTests
{
    private const long SharedDepot = 571;
    private const long OwnDepot = 572;

    [Fact]
    public async Task RemovingAServicesEvictedRecordsKeepsTheHistoryOfItsGamesAsync()
    {
        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log"], false));
        // The services whose games are named by the service and a key, so a game's download has no Steam or Epic id.
        var services = new (string Name, bool HasCachedGame, Action<Download> SetKey)[]
        {
            ("blizzard", false, download => download.BattleNetAppId = "fenris"),
            ("riot", false, download => download.RiotAppId = "valorant"),
            ("xbox", true, download => download.XboxAppId = "9N1")
        };
        foreach ((string name, bool hasCachedGame, Action<Download> setKey) in services)
        {
            await CacheScanDetectionPhaseTests.SeedDownloadAsync(
                run.Database, NewDownload("alpha", isEvicted: true, service: name), OwnUrl(name));
            Download evictedGame = NewDownload("alpha", isEvicted: true, service: name, gameName: "Evicted Game");
            setKey(evictedGame);
            await CacheScanDetectionPhaseTests.SeedDownloadAsync(run.Database, evictedGame, GameUrl(name));
            await using var seed = new AppDbContext(run.Database.Options);
            if (hasCachedGame)
            {
                Download cachedGame = NewDownload("alpha", isEvicted: false, service: name, gameName: "Cached Game");
                cachedGame.XboxAppId = "9N2";
                seed.Downloads.Add(cachedGame);
            }
            seed.CachedServiceDetections.Add(new CachedServiceDetection
            {
                ServiceName = name,
                CacheFilesFound = 1,
                TotalSizeBytes = 1024,
                IsEvicted = true
            });
            await seed.SaveChangesAsync();
        }

        var wrong = new List<string>();
        foreach ((string name, bool hasCachedGame, _) in services)
        {
            // The number the dialog shows is the one the service's card carries.
            var detections = new GameCacheDetectionDataService(
                run.Database.Factory, NullLogger<GameCacheDetectionDataService>.Instance);
            GameCacheDetectionService.DetectionOperationResponse? detection = await detections.LoadDetectionAsync();
            int counted = Assert.Single(detection!.Services!, service => service.ServiceName == name).EvictedDownloadsCount;
            Assert.Equal(1, counted);

            Guid removalId = await run.Scan.StartScopedEvictionRemovalAsync(
                EvictionScope.Service, name, null, null, CancellationToken.None);
            EvictionRemovalComplete ended = Assert.IsType<EvictionRemovalComplete>(await run.Notifications.WaitForAsync(
                SignalREvents.EvictionRemovalComplete,
                value => value is EvictionRemovalComplete complete && complete.OperationId == removalId));
            Assert.True(ended.Success, $"{name}: the removal ended with {ended.StageKey}, so the test proves nothing");
            await run.WaitForCompletedRepairAsync(removalId);

            await using var check = new AppDbContext(run.Database.Options);
            if (!await check.Downloads.AnyAsync(download => download.Service == name && download.GameName == "Evicted Game"))
            {
                wrong.Add($"{name}: the evicted download history of its game was deleted");
            }
            if (!await check.LogEntries.AnyAsync(entry => entry.Url == GameUrl(name)))
            {
                wrong.Add($"{name}: the log entries of its game were deleted");
            }
            if (run.Rust.PurgedFrom("alpha").Contains(GameUrl(name)))
            {
                wrong.Add($"{name}: the access log lines of its game were purged");
            }
            if (ended.DownloadsRemoved != counted || ended.LogEntriesRemoved != counted)
            {
                wrong.Add($"{name}: the dialog counted {counted} evicted download with one log entry, and the card says "
                    + $"{ended.DownloadsRemoved} downloads and {ended.LogEntriesRemoved} log entries were removed");
            }
            if (await check.Downloads.AnyAsync(download => download.Service == name && download.GameName == null)
                || !run.Rust.PurgedFrom("alpha").Contains(OwnUrl(name)))
            {
                wrong.Add($"{name}: the evicted records the dialog counted were not all removed");
            }
            // The service keeps its card only while a download of it is still cached.
            bool listed = await check.CachedServiceDetections.AnyAsync(service => service.ServiceName == name);
            if (listed != hasCachedGame)
            {
                wrong.Add($"{name}: the service is {(listed ? "still" : "no longer")} listed after its evicted records went, "
                    + $"and it has {(hasCachedGame ? "a" : "no")} game that is still cached");
            }
        }

        Assert.True(wrong.Count == 0,
            "removing a service's evicted records took more or less than its dialog counted: " + string.Join("; ", wrong));
    }

    [Theory]
    [InlineData(EvictionScope.Steam, true)]
    [InlineData(EvictionScope.Steam, false)]
    [InlineData(EvictionScope.Service, true)]
    [InlineData(EvictionScope.Service, false)]
    public async Task RemovingEvictedRecordsKeepsTheLogLinesOfAnotherGameOnTheSameDepotAsync(
        EvictionScope scope, bool otherGameIsEvicted)
    {
        await using CacheScanDetectionPhaseTests.RepairRun run = await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(
            ("alpha", ["access.log"], false),
            ("beta", ["access.log"], false));
        // A Steam game, or the Steam downloads whose depot had no known game when they were stored.
        long? removedAppId = scope == EvictionScope.Steam ? 570 : null;
        foreach (long depot in new[] { SharedDepot, OwnDepot })
        {
            Download removed = NewDownload("alpha", isEvicted: true, steamAppId: removedAppId);
            removed.DepotId = depot;
            await CacheScanDetectionPhaseTests.SeedDownloadAsync(run.Database, removed, $"/depot/{depot}/chunk/removed");
        }
        // The depot's owner became known later, so newer downloads of the shared depot belong to another game. That
        // game's download of the other depot is in beta, whose lines are in beta's log.
        foreach ((string datasource, long depot) in new[] { ("alpha", SharedDepot), ("beta", OwnDepot) })
        {
            Download other = NewDownload(datasource, otherGameIsEvicted, steamAppId: 440);
            other.DepotId = depot;
            await CacheScanDetectionPhaseTests.SeedDownloadAsync(run.Database, other, $"/depot/{depot}/chunk/other");
        }

        Guid removalId = await run.Scan.StartScopedEvictionRemovalAsync(
            scope, scope == EvictionScope.Steam ? "570" : "steam", null, null, CancellationToken.None);
        OperationInfo ended = await EvictedRemovalWithARefusedLogTests.WaitForRemovalAsync(run.Tracker, removalId);
        Assert.Equal(OperationStatus.Completed, ended.Status);

        List<string> purged = run.Rust.PurgedFrom("alpha", "depot_ids");
        Assert.True(purged.Contains(OwnDepot.ToString()),
            $"alpha's purge left depot {OwnDepot}, which no download kept in alpha holds");
        Assert.False(purged.Contains(SharedDepot.ToString()),
            $"the {scope} removal purged every access log line of depot {SharedDepot}, the lines of another game's "
            + $"{(otherGameIsEvicted ? "evicted" : "cached")} download included, so a log import from the start does not "
            + "bring that download back");
    }

    private static Download NewDownload(
        string datasource, bool isEvicted, string service = "steam", string? gameName = null, long? steamAppId = null) =>
        CacheScanDetectionPhaseTests.ClearedDownload(
            "10.0.0.5",
            datasource,
            DateTime.UtcNow.AddHours(-2),
            steamAppId: steamAppId,
            service: service,
            gameName: gameName,
            isEvicted: isEvicted);

    private static string OwnUrl(string service) => $"/{service}/own";

    private static string GameUrl(string service) => $"/{service}/game";
}
