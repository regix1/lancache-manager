using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.EventWindowLinkTests;
using static LancacheManager.Tests.GameDetectionDuplicateRowTests;

namespace LancacheManager.Tests;

/// <summary>
/// A named depot's row joins the row of its game. The game then shows the files that are in the cache:
/// each depot's once, and none of an evicted row.
/// </summary>
[Collection(nameof(DetectionRowLockCollection))]
public sealed class UnknownDepotMergeTests
{
    [Fact]
    public async Task ANamedDepotAddsOnlyItsCachedFilesAndOnlyOnceAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        CachedGameDetection cachedGame = NewRow(700, "Evicted Into Cached", "steam", null, isEvicted: false);
        CachedGameDetection evictedDepot = NewUnknownDepotRow(7_001_001, 0, 1200);
        evictedDepot.IsEvicted = true;

        CachedGameDetection evictedGame = NewRow(710, "Cached Into Evicted", "steam", null, isEvicted: true);
        evictedGame.CacheFilesFound = 1200;
        evictedGame.DepotIdsJson = "[7101001,7101002]";
        CachedGameDetection cachedDepot = NewUnknownDepotRow(7_101_001, 1000, 10);
        cachedDepot.DepotIdsJson = "[7101001]";

        CachedGameDetection otherEvictedGame = NewRow(720, "Evicted Into Evicted", "steam", null, isEvicted: true);
        CachedGameDetection otherEvictedDepot = NewUnknownDepotRow(7_201_001, 0, 1200);
        otherEvictedDepot.IsEvicted = true;

        // A Quick Scan measured the depot again after its first row had taken the game's name.
        CachedGameDetection namedBefore = NewRow(730, "Measured Twice", "steam", null, isEvicted: false);
        namedBefore.DepotIdsJson = "[7301001]";
        CachedGameDetection measuredAgain = NewUnknownDepotRow(7_301_001, 100, 1);
        measuredAgain.DepotIdsJson = "[7301001]";

        await SeedAsync(
            database,
            cachedGame, evictedDepot, evictedGame, cachedDepot, otherEvictedGame, otherEvictedDepot, namedBefore, measuredAgain,
            NewDownload(700, "Evicted Into Cached", 7_001_001, isEvicted: true),
            NewDownload(710, "Cached Into Evicted", 7_101_001, isEvicted: false),
            NewDownload(720, "Evicted Into Evicted", 7_201_001, isEvicted: true),
            NewDownload(730, "Measured Twice", 7_301_001, isEvicted: false));

        Assert.Equal(4, await NamingPass(database).ResolveUnknownGamesAsync());

        await using AppDbContext check = database.Factory.CreateDbContext();
        List<CachedGameDetection> rows = await check.CachedGameDetections.OrderBy(row => row.SteamAppId).ToListAsync();
        Assert.Equal(
            [
                "Evicted Into Cached: 1 files, 100 bytes, evicted False",
                "Cached Into Evicted: 10 files, 1000 bytes, evicted False",
                "Evicted Into Evicted: 1200 files, 0 bytes, evicted True",
                "Measured Twice: 1 files, 100 bytes, evicted False"
            ],
            rows.Select(row => $"{row.GameName}: {row.CacheFilesFound} files, {row.TotalSizeBytes} bytes, evicted {row.IsEvicted}"));
        Assert.Equal("[7101001]", rows.Single(row => row.SteamAppId == 710).DepotIdsJson);
    }

    // The scanner measures a depot as its owner's app, so a name from a download of another app would list
    // the depot's files under two games.
    [Fact]
    public async Task ADepotTakesItsOwnersNameWhenADownloadCarriesAnotherAppAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedAsync(
            database,
            NewUnknownDepotRow(7_401_001, 1000, 10),
            NewDownload(750, "Guessed Game", 7_401_001, isEvicted: false),
            new SteamDepotMapping { DepotId = 7_401_001, AppId = 740, AppName = "Owner Game", IsOwner = true });

        Assert.Equal(1, await NamingPass(database).ResolveUnknownGamesAsync());

        await using AppDbContext check = database.Factory.CreateDbContext();
        CachedGameDetection row = Assert.Single(await check.CachedGameDetections.ToListAsync());
        Assert.Equal((740L, "Owner Game"), (row.SteamAppId, row.GameName));
    }

    private static UnknownGameResolutionService NamingPass(TestDatabase database) =>
        new(database.Factory, NullLogger<UnknownGameResolutionService>.Instance);
}
