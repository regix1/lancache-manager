using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Every Blizzard, Riot or Xbox detection row the current version saves carries its edition's key, so the
/// eviction scan, a cache clear and a removal reach it through that key. A row with no key would leave it
/// reachable only through its title. Every case runs on PostgreSQL.
/// </summary>
public sealed class KeylessNamedDetectionRowTests
{
    /// <summary>
    /// A full scan finds files of both Halo editions (9N1 and 9N2) plus files of a Halo download with no product
    /// id. The scan's save must store each Xbox row under an edition's key; it must never store a row with no
    /// key.
    /// </summary>
    [Fact]
    public async Task AScanSavesEveryNamedRowUnderAnEditionsKeyAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.AddRange(
                Row("xbox", "Halo", "9N1", isEvicted: false),
                Row("xbox", "Halo", "9N2", isEvicted: false),
                Row("xbox", "Halo", null, isEvicted: false));
            await seed.SaveChangesAsync();
        }
        var detectionRows = new GameCacheDetectionDataService(database.Factory, NullLogger<GameCacheDetectionDataService>.Instance);

        // What the scan hands the save for these downloads: one result per edition, and one for the files of
        // the download with no product id.
        await detectionRows.SaveGamesAsync(
            [Found("9N1"), Found("9N2"), Found(null)],
            incremental: false);

        Assert.Equal(new string?[] { "9N1", "9N2" }, await StoredXboxKeysAsync(database));
    }

    /// <summary>
    /// Every Halo download is evicted: both editions (9N1 and 9N2) and one download with no product id. The
    /// recovery of evicted games must store each Xbox row it writes under an edition's key; it must never store
    /// a row with no key.
    /// </summary>
    [Fact]
    public async Task AnEvictedGameRecoverySavesEveryNamedRowUnderAnEditionsKeyAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.AddRange(
                Row("xbox", "Halo", "9N1", isEvicted: true),
                Row("xbox", "Halo", "9N2", isEvicted: true),
                Row("xbox", "Halo", null, isEvicted: true));
            await seed.SaveChangesAsync();
        }
        var detectionRows = new GameCacheDetectionDataService(database.Factory, NullLogger<GameCacheDetectionDataService>.Instance);

        await detectionRows.RecoverEvictedGamesAsync(CancellationToken.None);

        Assert.Equal(new string?[] { "9N1", "9N2" }, await StoredXboxKeysAsync(database));
    }

    /// <summary>
    /// Halo had two editions plus keyless downloads, so a full scan saved a keyless card and one card per edition.
    /// After the 9N2 edition is removed, the next incremental scan folds the keyless files into 9N1. The Game
    /// Cache list must then show one Halo card, not the 9N1 card and a stale keyless card counting the same files.
    /// </summary>
    [Fact]
    public async Task AnIncrementalScanThatFoldsTheKeylessFilesIntoAKeyLeavesOneCardAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.CachedGameDetections.AddRange(
                Detection("xbox", "Halo", null),
                Detection("xbox", "Halo", "9N1"));
            seed.Downloads.AddRange(
                Row("xbox", "Halo", null, isEvicted: false),
                Row("xbox", "Halo", "9N1", isEvicted: false));
            await seed.SaveChangesAsync();
        }
        var detectionRows = new GameCacheDetectionDataService(database.Factory, NullLogger<GameCacheDetectionDataService>.Instance);

        await detectionRows.SaveGamesAsync(
            [new GameCacheInfo
            {
                SteamAppId = 0,
                Service = "xbox",
                GameName = "Halo",
                XboxAppId = "9N1",
                CacheFilesFound = 2,
                TotalSizeBytes = 300
            }],
            incremental: true);

        var detection = await detectionRows.LoadDetectionAsync();
        var haloCards = detection!.Games!
            .Where(game => game.Service == "xbox" && game.GameName == "Halo")
            .Select(game => game.XboxAppId)
            .ToList();
        Assert.Equal(new string?[] { "9N1" }, haloCards);
    }

    /// <summary>The keys of every stored Xbox detection row, in order, a row with no key as null.</summary>
    private static async Task<List<string?>> StoredXboxKeysAsync(TestDatabase database)
    {
        await using var read = database.Factory.CreateDbContext();
        var keys = await read.CachedGameDetections
            .Where(row => row.Service == "xbox")
            .Select(row => row.XboxAppId)
            .ToListAsync();
        return keys.OrderBy(key => key, StringComparer.Ordinal).ToList();
    }

    /// <summary>A scan result for Halo under <paramref name="gameKey"/>, or with no key.</summary>
    private static GameCacheInfo Found(string? gameKey) => new()
    {
        SteamAppId = 0,
        Service = "xbox",
        GameName = "Halo",
        XboxAppId = gameKey,
        CacheFilesFound = 1,
        TotalSizeBytes = 100
    };

    private static CachedGameDetection Detection(string service, string gameName, string? gameKey) => new()
    {
        SteamAppId = 0,
        EpicAppId = null,
        Service = service,
        GameName = gameName,
        XboxAppId = gameKey,
        CacheFilesFound = 1,
        TotalSizeBytes = 1,
        LastDetectedUtc = DateTime.UtcNow,
        CreatedAtUtc = DateTime.UtcNow
    };

    private static Download Row(string service, string gameName, string? xboxAppId, bool isEvicted) => new()
    {
        Service = service,
        GameName = gameName,
        CacheMissBytes = 100,
        IsEvicted = isEvicted,
        XboxAppId = xboxAppId,
        Datasource = "alpha",
        ClientIp = "10.0.0.5",
        StartTimeUtc = DateTime.UtcNow.AddMinutes(-1),
        EndTimeUtc = DateTime.UtcNow
    };
}
