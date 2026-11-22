using LancacheManager.Core.Cache;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// The orphaned-download list groups rows the way the Downloads page does: by the game's store key. Two Blizzard
/// products or two Riot patchlines that share a title are two games, so their orphans are two groups, each holding
/// only its own rows.
/// </summary>
public sealed class OrphanedStoreKeyGroupTests
{
    [Fact]
    public async Task OrphansOfTwoStoreKeysThatShareATitleAreListedApartAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"orphaned_store_keys_{Guid.NewGuid():N}")
            .Options;
        await using (var seed = new AppDbContext(options))
        {
            seed.Downloads.AddRange(
                Orphan("blizzard", "Diablo IV", battleNetAppId: "fenris", hitBytes: 100),
                Orphan("blizzard", "Diablo IV", battleNetAppId: "fenrisb", hitBytes: 200),
                Orphan("riot", "VALORANT", riotAppId: "live", hitBytes: 300),
                Orphan("riot", "VALORANT", riotAppId: "pbe", hitBytes: 400));
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var groups = await OrphanedDownloadRecords.ListAsync(db, CancellationToken.None);

        var listed = groups
            .Select(group => $"{group.Service} {group.GameName}: {group.DownloadCount} row(s), {group.TotalBytes} B")
            .Order()
            .ToList();
        Assert.True(listed.Count == 4 && groups.Select(group => group.Key).Distinct().Count() == 4,
            "orphans of different Blizzard products and Riot patchlines that share a title were merged into one row: "
            + string.Join("; ", listed));
    }

    /// <summary>
    /// A Steam row ingested before its depot was mapped is stored with the depot alone. Once the depot is mapped it
    /// belongs to that depot's game, as on the Downloads page: it joins the rows stored under the app id, and two
    /// depot-only rows of two different games list apart, each under its own game.
    /// </summary>
    [Fact]
    public async Task DepotOnlyOrphansJoinTheGameTheirDepotBelongsToAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"orphaned_depot_only_{Guid.NewGuid():N}")
            .Options;
        await using (var seed = new AppDbContext(options))
        {
            seed.SteamDepotMappings.AddRange(
                new SteamDepotMapping { DepotId = 731, AppId = 730, AppName = "Counter-Strike 2", IsOwner = true },
                new SteamDepotMapping { DepotId = 441, AppId = 440, AppName = "Team Fortress 2", IsOwner = true });
            seed.Downloads.AddRange(
                Orphan("steam", "Counter-Strike 2", 100, steamAppId: 730, depotId: 731),
                Orphan("steam", null, 200, depotId: 731),
                Orphan("steam", null, 400, depotId: 441));
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var groups = await OrphanedDownloadRecords.ListAsync(db, CancellationToken.None);

        var listed = groups
            .Select(group => $"{group.GameName}: {group.DownloadCount} row(s), {group.TotalBytes} B")
            .Order()
            .ToList();
        Assert.Equal(
            ["Counter-Strike 2: 2 row(s), 300 B", "Team Fortress 2: 1 row(s), 400 B"],
            listed);
        Assert.Equal(2, groups.Select(group => group.Key).Distinct().Count());
    }

    /// <summary>
    /// The entry takes its title from the rows that stored one. A newer row of the same game whose name was never
    /// stored, and that no catalog entry names, does not turn the whole entry into the bare service.
    /// </summary>
    [Fact]
    public async Task ANewerUnnamedRowKeepsTheStoredTitleAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"orphaned_unnamed_newer_{Guid.NewGuid():N}")
            .Options;
        await using (var seed = new AppDbContext(options))
        {
            seed.Downloads.AddRange(
                Orphan("epicgames", "Fortnite", 100, epicAppId: "fn-app", endedAgo: TimeSpan.FromHours(3)),
                Orphan("epicgames", null, 200, epicAppId: "fn-app", endedAgo: TimeSpan.FromHours(1)));
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var groups = await OrphanedDownloadRecords.ListAsync(db, CancellationToken.None);

        var group = Assert.Single(groups);
        Assert.Equal("Fortnite", group.GameName);
        Assert.Equal(2, group.DownloadCount);
        Assert.Equal(300, group.TotalBytes);
    }

    private static Download Orphan(
        string service,
        string? title,
        long hitBytes,
        string? battleNetAppId = null,
        string? riotAppId = null,
        string? epicAppId = null,
        long? steamAppId = null,
        long? depotId = null,
        TimeSpan? endedAgo = null)
        => new()
        {
            Service = service,
            ClientIp = "10.0.0.5",
            StartTimeUtc = DateTime.UtcNow - (endedAgo ?? TimeSpan.FromHours(1)) - TimeSpan.FromHours(1),
            EndTimeUtc = DateTime.UtcNow - (endedAgo ?? TimeSpan.FromHours(1)),
            CacheHitBytes = hitBytes,
            IsActive = false,
            IsEvicted = false,
            GameName = title,
            BattleNetAppId = battleNetAppId,
            RiotAppId = riotAppId,
            EpicAppId = epicAppId,
            SteamAppId = steamAppId,
            DepotId = depotId,
            Datasource = "default"
        };
}
