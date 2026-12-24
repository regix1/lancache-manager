using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using static LancacheManager.Tests.EventWindowLinkTests;
using static LancacheManager.Tests.GameDetectionDuplicateRowTests;
using DetectionRun = LancacheManager.Tests.GameDetectionVisibilityRaceTests.DetectionRun;
using DetectionPage = LancacheManager.Core.Services.GameCacheDetectionService.DetectionOperationResponse;

namespace LancacheManager.Tests;

/// <summary>
/// A Quick Scan measures only the games no stored row names, so everything the last scan stored has to
/// come through it unchanged: the services, the Unmapped list, each game's size and its evicted mark.
/// </summary>
public sealed class QuickScanStoredDetectionsTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    // A cached depot as the log knows it: whose app it is comes from the owner row stored for the depot.
    private sealed record CachedDepot(long DepotId, int Files, ulong Bytes);

    [Fact]
    public async Task AQuickScanKeepsTheServicesTheUnmappedListAndEachGamesSizeAsync()
    {
        var wrong = new List<string>();

        // Nothing is stored yet, so the scan measures the services too.
        await using (DetectionRun first = await DetectionRun.CreateAsync())
        {
            PutOnDisk(first, new CachedDepot(731, 10, 1000));
            await SeedAsync(first.Database, Owner(731, 730, "Some Game"));

            DetectionPage page = await QuickScanAsync(first);

            AddDifference(wrong, "the first scan, games", ["730: 10 files, 1000 bytes"], Games(page));
            AddDifference(wrong, "the first scan, services", ["wsus: 7 files, 700 bytes"], Services(page));
        }

        // Three unknown depots, one of which has an owner by now.
        await using (DetectionRun named = await DetectionRun.CreateAsync())
        {
            PutOnDisk(named, new CachedDepot(9001, 10, 1000), new CachedDepot(9002, 2, 200), new CachedDepot(9003, 3, 300));
            await SeedAsync(
                named.Database,
                NewUnknownDepotRow(9001, 1000, 10),
                NewUnknownDepotRow(9002, 200, 2),
                NewUnknownDepotRow(9003, 300, 3),
                new CachedServiceDetection { ServiceName = "wsus", CacheFilesFound = 7, TotalSizeBytes = 700 },
                new CachedDetectionSummary
                {
                    UnmappedServicesJson = JsonSerializer.Serialize(
                        new List<UnmappedService> { new() { Service = "riot", FileCount = 4, TotalSizeBytes = 400 } })
                },
                Owner(9001, 4000, "Some Game"));

            DetectionPage page = await QuickScanAsync(named);

            AddDifference(
                wrong,
                "three unknown games with one name, games",
                ["4000: 10 files, 1000 bytes", "9002: 2 files, 200 bytes", "9003: 3 files, 300 bytes"],
                Games(page));
            AddDifference(wrong, "three unknown games with one name, services", ["wsus: 7 files, 700 bytes"], Services(page));
            AddDifference(
                wrong,
                "three unknown games with one name, Unmapped list",
                ["riot: 4 files, 400 bytes"],
                (page.UnmappedServices ?? []).Select(entry => $"{entry.Service}: {entry.FileCount} files, {entry.TotalSizeBytes} bytes"));
        }

        // One unknown depot gets an owner whose game has no row of its own. The owner row may carry no app
        // name, and earlier scans may have tried the depot in vain.
        foreach ((string name, string? appName, int scansBeforeTheOwner) in new (string, string?, int)[]
        {
            ("one unknown game with a name", "Some Game", 0),
            ("one unknown game whose owner has no app name", null, 0),
            ("one unknown game named after three scans in vain", "Some Game", 3)
        })
        {
            await using DetectionRun single = await DetectionRun.CreateAsync();
            PutOnDisk(single, new CachedDepot(731, 10, 1000));
            await SeedAsync(single.Database, NewUnknownDepotRow(731, 1000, 10));
            for (int scan = 0; scan < scansBeforeTheOwner; scan++)
            {
                await QuickScanAsync(single);
            }
            await SeedAsync(single.Database, Owner(731, 730, appName));

            DetectionPage page = await QuickScanAsync(single);

            AddDifference(wrong, $"{name}, games", ["730: 10 files, 1000 bytes"], Games(page));
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task AQuickScanLeavesEvictedGamesEvictedUnlessItMeasuresThemAsync()
    {
        await using DetectionRun run = await DetectionRun.CreateAsync();
        // The Steam game 440, the Epic game and the Battle.net game have no files left; 730 was downloaded again.
        PutOnDisk(run, new CachedDepot(731, 10, 1000));
        CachedGameDetection battleNet = NewRow(0, "Evicted Battle.net Game", "blizzard", null, isEvicted: true);
        battleNet.BattleNetAppId = "wow";
        CachedGameDetection[] evicted =
        [
            NewRow(440, "Evicted Steam Game", "steam", null, isEvicted: true),
            NewRow(0, "Evicted Epic Game", "epicgames", "epic-app", isEvicted: true),
            battleNet,
            NewRow(730, "Game Downloaded Again", "steam", null, isEvicted: true)
        ];
        // An eviction sets the mark and the size, and leaves the file count of the last scan.
        foreach (CachedGameDetection row in evicted)
        {
            row.CacheFilesFound = 1200;
        }
        await SeedAsync(run.Database, [.. evicted, Owner(731, 730, "Game Downloaded Again")]);

        DetectionPage page = await QuickScanAsync(run);

        var wrong = new List<string>();
        AddDifference(
            wrong,
            "the cached games after a Quick Scan",
            ["Game Downloaded Again: 10 files, 1000 bytes"],
            page.Games!.Where(game => !game.IsEvicted)
                .Select(game => $"{game.GameName}: {game.CacheFilesFound} files, {game.TotalSizeBytes} bytes"));
        AddDifference(
            wrong,
            "the evicted games after a Quick Scan",
            ["Evicted Battle.net Game", "Evicted Epic Game", "Evicted Steam Game"],
            page.Games!.Where(game => game.IsEvicted).Select(game => game.GameName));
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    // The scanner's own rule: a depot with an owner row is measured as that app and any other depot as an
    // unknown game under its depot number, unless the scan was told to leave that number out.
    private static void PutOnDisk(DetectionRun run, params CachedDepot[] depots)
        => run.Measure = (leftOut, skipServices) =>
        {
            using AppDbContext context = run.CreateContext();
            var games = new List<GameCacheInfo>();
            foreach (CachedDepot depot in depots)
            {
                SteamDepotMapping? owner = context.SteamDepotMappings.SingleOrDefault(row => row.DepotId == depot.DepotId && row.IsOwner);
                long appId = owner?.AppId ?? depot.DepotId;
                if (leftOut.Contains(appId))
                {
                    continue;
                }

                games.Add(new GameCacheInfo
                {
                    SteamAppId = appId,
                    GameName = owner is null ? $"Unknown Game (Depot {depot.DepotId})" : owner.AppName ?? $"App {appId}",
                    IsUnresolvedDepot = owner is null,
                    Service = "steam",
                    CacheFilesFound = depot.Files,
                    TotalSizeBytes = depot.Bytes,
                    DepotIds = [(uint)depot.DepotId]
                });
            }

            List<ServiceCacheInfo> services = skipServices
                ? []
                : [new ServiceCacheInfo { ServiceName = "wsus", CacheFilesFound = 7, TotalSizeBytes = 700 }];
            return (games, services);
        };

    // Runs one Quick Scan to its end and returns what the Games on Disk page then loads.
    private static async Task<DetectionPage> QuickScanAsync(DetectionRun run)
    {
        Guid id = (await run.Detection.StartDetectionAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual), incremental: true))!.Value;
        OperationInfo ended = await run.WaitForTerminalAsync(id).WaitAsync(Bound);
        Assert.Equal(OperationStatus.Completed, ended.Status);
        return Assert.IsType<DetectionPage>(await run.Detection.GetCachedDetectionAsync(CancellationToken.None).WaitAsync(Bound));
    }

    private static SteamDepotMapping Owner(long depotId, long appId, string? appName)
        => new() { DepotId = depotId, AppId = appId, AppName = appName, IsOwner = true };

    private static IEnumerable<string> Games(DetectionPage page)
        => page.Games!.Select(game => $"{game.SteamAppId}: {game.CacheFilesFound} files, {game.TotalSizeBytes} bytes");

    private static IEnumerable<string> Services(DetectionPage page)
        => (page.Services ?? []).Select(service => $"{service.ServiceName}: {service.CacheFilesFound} files, {service.TotalSizeBytes} bytes");

    private static void AddDifference(List<string> wrong, string what, string[] expected, IEnumerable<string> shown)
    {
        List<string> sorted = shown.Order(StringComparer.Ordinal).ToList();
        if (!sorted.SequenceEqual(expected))
        {
            wrong.Add($"{what}: expected [{string.Join(", ", expected)}] but the page shows [{string.Join(", ", sorted)}]");
        }
    }
}
