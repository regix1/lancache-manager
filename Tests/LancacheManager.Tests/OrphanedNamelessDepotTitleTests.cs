using LancacheManager.Core.Cache;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// A Steam app imported from PICS before its name was known keeps owner mappings with no app name, and a later
/// prefill names only the depots it downloaded. Two orphaned rows of that game then resolve to two names: the named
/// depot's row to the game's title and the nameless depot's row to the bare service. The Downloads recent-games
/// section folds the bare-service row out of the game and shows the title, so the orphaned list must show the title
/// too, never "steam".
/// </summary>
public sealed class OrphanedNamelessDepotTitleTests
{
    [Fact]
    public async Task AGameWithANamelessDepotIsListedUnderItsTitleAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"orphaned_nameless_depot_{Guid.NewGuid():N}")
            .Options;
        await using (var seed = new AppDbContext(options))
        {
            seed.SteamDepotMappings.AddRange(
                new SteamDepotMapping { DepotId = 571, AppId = 570, AppName = "Dota 2", IsOwner = true, Source = "Prefill" },
                new SteamDepotMapping { DepotId = 572, AppId = 570, AppName = null, IsOwner = true });
            seed.Downloads.AddRange(
                Orphan(depotId: 571, hitBytes: 100),
                Orphan(depotId: 572, hitBytes: 200));
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var groups = await OrphanedDownloadRecords.ListAsync(db, CancellationToken.None);

        var group = Assert.Single(groups);
        Assert.True(group.GameName == "Dota 2",
            $"the orphaned list names the game \"{group.GameName}\" while the recent-games section names it \"Dota 2\"");
        Assert.Equal(2, group.DownloadCount);
    }

    private static Download Orphan(long depotId, long hitBytes)
        => new()
        {
            Service = "steam",
            ClientIp = "10.0.0.5",
            StartTimeUtc = DateTime.UtcNow.AddHours(-2),
            EndTimeUtc = DateTime.UtcNow.AddHours(-1),
            CacheHitBytes = hitBytes,
            IsActive = false,
            IsEvicted = false,
            GameName = null,
            SteamAppId = 570,
            DepotId = depotId,
            Datasource = "default"
        };
}
