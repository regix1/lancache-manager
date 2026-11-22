using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Core.Cache;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// One game's rows can carry several titles: a catalog rename leaves older rows on the old one, and two depots of one
/// app can resolve to two names. The Downloads recent-games panel and the orphaned-download list name the game the
/// same way: the greatest stored title, and the greatest resolved title only when no row stored one.
/// </summary>
public sealed class GameTitleAgreementTests
{
    private static readonly DateTime Anchor = DateTime.UtcNow.AddHours(-2);

    [Theory]
    [InlineData("one client, two stored titles", "Dota 2 Beta")]
    [InlineData("two clients, two stored titles", "Dota 2 Beta")]
    [InlineData("a newer client stored none", "Fortnite")]
    [InlineData("no row stored a title", "Dota 2 Workshop")]
    public async Task BothViewsNameTheGameByTheSameRuleAsync(string setup, string expected)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"game_title_agreement_{Guid.NewGuid():N}")
            .Options;
        await using (var seed = new AppDbContext(options))
        {
            switch (setup)
            {
                case "one client, two stored titles":
                    seed.Downloads.AddRange(
                        Steam("10.0.0.1", Anchor, steamAppId: 570, depotId: null, "Dota 2 Beta"),
                        Steam("10.0.0.1", Anchor.AddMinutes(30), steamAppId: 570, depotId: null, "Dota 2"));
                    break;
                case "two clients, two stored titles":
                    seed.Downloads.AddRange(
                        Steam("10.0.0.2", Anchor, steamAppId: 570, depotId: null, "Dota 2 Beta"),
                        Steam("10.0.0.1", Anchor.AddMinutes(30), steamAppId: 570, depotId: null, "Dota 2"));
                    break;
                case "a newer client stored none":
                    seed.EpicGameMappings.Add(new EpicGameMapping { AppId = "fn-app", Name = "Fortnite Zero Build" });
                    seed.Downloads.AddRange(
                        Epic("10.0.0.2", Anchor, "Fortnite"),
                        Epic("10.0.0.1", Anchor.AddMinutes(30), null));
                    break;
                case "no row stored a title":
                    seed.SteamDepotMappings.AddRange(
                        new SteamDepotMapping { DepotId = 571, AppId = 570, AppName = "Dota 2", IsOwner = true },
                        new SteamDepotMapping { DepotId = 573, AppId = 570, AppName = "Dota 2 Workshop", IsOwner = true });
                    seed.Downloads.AddRange(
                        Steam("10.0.0.1", Anchor, steamAppId: null, depotId: 573, null),
                        Steam("10.0.0.1", Anchor.AddMinutes(30), steamAppId: null, depotId: 571, null));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(setup), setup, null);
            }
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var orphaned = Assert.Single(await OrphanedDownloadRecords.ListAsync(db, CancellationToken.None));
        var recent = Assert.Single(await RecentGroupsAsync(options));

        Assert.True(recent.HasRealGameName);
        Assert.Equal(expected, orphaned.GameName);
        Assert.Equal(expected, recent.Name);
        Assert.Equal(expected, recent.GameName);
    }

    private static Download Steam(string clientIp, DateTime start, long? steamAppId, long? depotId, string? title) => new()
    {
        Service = "steam",
        ClientIp = clientIp,
        StartTimeUtc = start,
        EndTimeUtc = start.AddMinutes(1),
        CacheHitBytes = 2048,
        CacheMissBytes = 1024,
        SteamAppId = steamAppId,
        DepotId = depotId,
        GameName = title
    };

    private static Download Epic(string clientIp, DateTime start, string? title) => new()
    {
        Service = "epicgames",
        ClientIp = clientIp,
        StartTimeUtc = start,
        EndTimeUtc = start.AddMinutes(1),
        CacheHitBytes = 2048,
        CacheMissBytes = 1024,
        EpicAppId = "fn-app",
        GameName = title
    };

    private static async Task<List<DashboardBatchService.DashboardGameGroup>> RecentGroupsAsync(
        DbContextOptions<AppDbContext> options)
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
}
