using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Core.Cache;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// One game's rows can carry two stored titles after a store rename: the older rows keep the old title. The
/// dashboard's recent-games section and the orphaned-download list both group those rows into one game by its store
/// key, and both must then name that game the same way, so the person sees one title for one game. Here the old
/// title sorts after the new one, so a view that shows the alphabetically last title and a view that shows the newest
/// one disagree. The recent section is read as SameTitleEditionsStayApartTests.cs reads it (GetRecentDownloadsAsync
/// on an in-memory database), and the orphaned list as OrphanedRenamedGameGroupTests.cs reads it.
/// </summary>
public sealed class RecentAndOrphanedTitleAgreementTests
{
    [Fact]
    public async Task AGameRenamedInItsStoreHasOneTitleInTheRecentSectionAndTheOrphanedListAsync()
    {
        var games = new (string Service, string OldTitle, string NewTitle, Action<Download> Key)[]
        {
            ("steam", "Zeta Arena Beta", "Arena", row => row.SteamAppId = 570),
            ("epicgames", "Zeta Battle Royale", "Battle Royale", row => row.EpicAppId = "fn-app")
        };
        Assert.NotEmpty(games);
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"recent_orphaned_titles_{Guid.NewGuid():N}")
            .Options;
        var newest = DateTime.UtcNow.AddMinutes(-30);
        await using (var seed = new AppDbContext(options))
        {
            foreach (var game in games)
            {
                seed.Downloads.AddRange(
                    Row(game.Service, game.OldTitle, newest.AddHours(-3), game.Key),
                    Row(game.Service, game.NewTitle, newest, game.Key));
            }
            await seed.SaveChangesAsync();
        }

        List<OrphanedDownloadGroup> orphaned;
        await using (var db = new AppDbContext(options))
            orphaned = await OrphanedDownloadRecords.ListAsync(db, CancellationToken.None);
        var recent = await RecentGroupsAsync(options);

        var wrong = new List<string>();
        foreach (var game in games)
        {
            var listed = orphaned.Where(group => group.Service == game.Service).ToList();
            var shown = recent.Where(group => group.Service == game.Service).ToList();
            if (listed.Count != 1 || shown.Count != 1)
            {
                wrong.Add($"{game.Service}: the orphaned list holds {listed.Count} entr(ies) and the recent section "
                    + $"{shown.Count} group(s) for one game, so this case proves nothing");
                continue;
            }
            if (!string.Equals(listed[0].GameName, shown[0].Name, StringComparison.Ordinal))
                wrong.Add($"{game.Service}: the recent section names the game \"{shown[0].Name}\" while the orphaned list "
                    + $"names it \"{listed[0].GameName}\"");
        }

        Assert.True(wrong.Count == 0,
            "one game renamed in its store carries two titles in two views: " + string.Join("; ", wrong));
    }

    private static Download Row(string service, string title, DateTime end, Action<Download> key)
    {
        var row = new Download
        {
            Service = service,
            ClientIp = "10.0.0.5",
            StartTimeUtc = end.AddMinutes(-10),
            EndTimeUtc = end,
            CacheHitBytes = 100,
            IsActive = false,
            IsEvicted = false,
            GameName = title
        };
        key(row);
        return row;
    }

    private static async Task<List<DashboardBatchService.DashboardGameGroup>> RecentGroupsAsync(
        DbContextOptions<AppDbContext> options)
    {
        var service = (DashboardBatchService)RuntimeHelpers.GetUninitializedObject(typeof(DashboardBatchService));
        typeof(DashboardBatchService)
            .GetField("_dbContextFactory", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new TestDbContextFactory(options));
        var section = await (Task<object>)typeof(DashboardBatchService)
            .GetMethod("GetRecentDownloadsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, [null, null, new List<long>(), new List<string>(),"show",
                new List<ClientExclusionRule>(), null, null, CancellationToken.None])!;
        return (List<DashboardBatchService.DashboardGameGroup>)section.GetType().GetProperty("groups")!.GetValue(section)!;
    }
}
