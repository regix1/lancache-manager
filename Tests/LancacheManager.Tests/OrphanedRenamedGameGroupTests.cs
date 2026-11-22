using LancacheManager.Core.Cache;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// The orphaned-download list groups rows by the game's store key, never by its title. One game's rows can carry two
/// stored titles: an Epic catalog rename leaves the older rows on the old title, and Steam names each row from
/// whichever source answered. Each store's game must still list once, holding every one of its rows and bytes, so the
/// person cleans it up with one pick. Every store key the list groups on is checked; the setup is the one of
/// OrphanedStoreKeyGroupTests.cs.
/// </summary>
public sealed class OrphanedRenamedGameGroupTests
{
    [Fact]
    public async Task AGameWhoseRowsCarryTwoTitlesIsListedOnceAsync()
    {
        var games = new (string Service, string OldTitle, string NewTitle, Func<string, long, Download> Row)[]
        {
            ("steam", "Dota 2 Beta", "Dota 2", (title, bytes) => Orphan("steam", title, bytes, steamAppId: 570)),
            ("epicgames", "Fortnite Before Rename", "Fortnite", (title, bytes) => Orphan("epicgames", title, bytes, epicAppId: "fn-app")),
            ("xboxlive", "Halo Infinite Preview", "Halo Infinite", (title, bytes) => Orphan("xboxlive", title, bytes, xboxAppId: "9PP5G1F0C2B6")),
            ("blizzard", "Diablo IV Beta", "Diablo IV", (title, bytes) => Orphan("blizzard", title, bytes, battleNetAppId: "fenris")),
            ("riot", "VALORANT Episode 8", "VALORANT", (title, bytes) => Orphan("riot", title, bytes, riotAppId: "live"))
        };
        Assert.NotEmpty(games);
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"orphaned_renamed_games_{Guid.NewGuid():N}")
            .Options;
        await using (var seed = new AppDbContext(options))
        {
            foreach (var game in games)
            {
                seed.Downloads.AddRange(game.Row(game.OldTitle, 100), game.Row(game.NewTitle, 200));
            }
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var groups = await OrphanedDownloadRecords.ListAsync(db, CancellationToken.None);

        var wrong = new List<string>();
        foreach (var game in games)
        {
            var listed = groups.Where(group => group.Service == game.Service).ToList();
            if (listed.Count != 1 || listed[0].DownloadCount != 2 || listed[0].TotalBytes != 300)
                wrong.Add($"{game.Service}: one game is listed as {listed.Count} entr(ies) ("
                    + string.Join(", ", listed.Select(group => $"{group.GameName}: {group.DownloadCount} row(s), {group.TotalBytes} B"))
                    + ")");
        }
        Assert.True(wrong.Count == 0,
            "the orphaned-download list split a game whose rows carry two titles: " + string.Join("; ", wrong));
    }

    private static Download Orphan(
        string service,
        string title,
        long hitBytes,
        long? steamAppId = null,
        string? epicAppId = null,
        string? xboxAppId = null,
        string? battleNetAppId = null,
        string? riotAppId = null)
        => new()
        {
            Service = service,
            ClientIp = "10.0.0.5",
            StartTimeUtc = DateTime.UtcNow.AddHours(-2),
            EndTimeUtc = DateTime.UtcNow.AddHours(-1),
            CacheHitBytes = hitBytes,
            IsActive = false,
            IsEvicted = false,
            GameName = title,
            SteamAppId = steamAppId,
            EpicAppId = epicAppId,
            XboxAppId = xboxAppId,
            BattleNetAppId = battleNetAppId,
            RiotAppId = riotAppId,
            Datasource = "default"
        };
}
