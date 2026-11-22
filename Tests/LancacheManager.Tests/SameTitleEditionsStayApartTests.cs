using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Two editions of one title, or one title sold in two stores, are separate games with separate
/// files. The grouped Downloads views and the dashboard's recent section therefore key a game on
/// its app id, Epic app id or named game key, and every group carries the key the browser looks
/// its disk size up by. A row that has no key never gets an id built from its title.
/// </summary>
public sealed class SameTitleEditionsStayApartTests
{
    private static readonly DateTime Anchor = DateTime.UtcNow.AddHours(-1);

    [Fact]
    public async Task TwoXboxEditionsAreTwoRetroGroupsWithMergeAcrossServicesOn()
    {
        var page = await GetRetroPageAsync(
            new RetroDownloadQuery { GroupByGame = true, MergeAcrossServices = true },
            TwoHaloEditions());

        Assert.Equal(2, page.TotalItems);
        Assert.Equal("9N1", Assert.Single(page.Items, i => i.Id == "game-xbox-9N1").XboxAppId);
        Assert.Equal("9N2", Assert.Single(page.Items, i => i.Id == "game-xbox-9N2").XboxAppId);
    }

    [Fact]
    public async Task TwoXboxEditionsAreTwoRetroGroupsWithMergeAcrossServicesOff()
    {
        var page = await GetRetroPageAsync(
            new RetroDownloadQuery { GroupByGame = true },
            TwoHaloEditions());

        Assert.Equal(2, page.TotalItems);
        Assert.Equal("9N1", Assert.Single(page.Items, i => i.Id == "xbox-key-9N1").XboxAppId);
        Assert.Equal("9N2", Assert.Single(page.Items, i => i.Id == "xbox-key-9N2").XboxAppId);
    }

    [Fact]
    public async Task TwoXboxEditionsAreTwoDashboardGroups()
    {
        var options = NewDatabase();
        await using (var seed = new AppDbContext(options))
        {
            seed.Downloads.AddRange(TwoHaloEditions());
            await seed.SaveChangesAsync();
        }

        var groups = await RecentGroupsAsync(options);

        Assert.Equal(2, groups.Count);
        Assert.Equal("9N1", Assert.Single(groups, g => g.Id == "game-xbox-9N1").XboxAppId);
        Assert.Equal("9N2", Assert.Single(groups, g => g.Id == "game-xbox-9N2").XboxAppId);
    }

    [Fact]
    public void TheDashboardDetectionRowsCarryTheirGameKey()
    {
        var response = CachedDetectionResponseBuilder.Build(
            [
                new GameCacheInfo { GameName = "Halo", Service = "xbox", XboxAppId = "9N1", TotalSizeBytes = 100 },
                new GameCacheInfo { GameName = "Halo", Service = "xbox", XboxAppId = "9N2", TotalSizeBytes = 200 }
            ],
            [],
            0,
            Anchor,
            slimForDashboard: true,
            diskSummary: new IdentifiedCacheAggregate(0, 0, 0, 0, 0));

        var rows = JsonSerializer.SerializeToElement(response.Games).EnumerateArray().ToList();

        Assert.Equal(
            ["9N1", "9N2"],
            rows.Select(row => row.GetProperty("xbox_app_id").GetString()));
    }

    /// <summary>
    /// The pick pass decides which games are listed and the total pass builds them, and a group
    /// is kept only when both passes give it the same id. A finished Blizzard download is the case
    /// where they could disagree, because its key lives in a column only some passes read.
    /// </summary>
    [Fact]
    public async Task AFinishedBlizzardDownloadIsListedUnderItsOwnGame()
    {
        var options = NewDatabase();
        await using (var seed = new AppDbContext(options))
        {
            var wow = Row("blizzard", "10.0.0.1", Anchor);
            wow.GameName = "World of Warcraft";
            wow.BattleNetAppId = "wow";
            seed.Downloads.Add(wow);
            await seed.SaveChangesAsync();
        }

        var group = Assert.Single(await RecentGroupsAsync(options));

        Assert.Equal("game-blizzard-wow", group.Id);
        Assert.Equal("wow", group.BattleNetAppId);
        Assert.Equal(1, group.Count);
    }

    [Fact]
    public async Task AKeylessSteamRowLandsInItsServiceBucket()
    {
        var unmapped = Row("steam", "10.0.0.1", new DateTime(2026, 8, 31, 10, 0, 0, DateTimeKind.Utc));
        unmapped.Id = 1;
        unmapped.DepotId = 2002;

        var perService = await GetRetroPageAsync(new RetroDownloadQuery { GroupByGame = true }, [unmapped]);
        var merged = await GetRetroPageAsync(
            new RetroDownloadQuery { GroupByGame = true, MergeAcrossServices = true },
            [unmapped]);

        var perServiceRow = Assert.Single(perService.Items);
        Assert.Equal("steam-unknown", perServiceRow.Id);
        Assert.Null(perServiceRow.BattleNetAppId ?? perServiceRow.RiotAppId ?? perServiceRow.XboxAppId);
        Assert.Equal("service-steam", Assert.Single(merged.Items).Id);
    }

    private static List<Download> TwoHaloEditions()
    {
        var first = Row("xboxlive", "10.0.0.1", Anchor);
        first.Id = 1;
        first.GameName = "Halo";
        first.XboxAppId = "9N1";
        var second = Row("xboxlive", "10.0.0.1", Anchor.AddMinutes(-5));
        second.Id = 2;
        second.GameName = "Halo";
        second.XboxAppId = "9N2";
        return [first, second];
    }

    private static Download Row(string service, string clientIp, DateTime start) => new()
    {
        Service = service,
        ClientIp = clientIp,
        StartTimeUtc = start,
        EndTimeUtc = start.AddMinutes(1),
        CacheHitBytes = 2048,
        CacheMissBytes = 1024
    };

    private static DbContextOptions<AppDbContext> NewDatabase() =>
        new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

    private static async Task<List<DashboardBatchService.DashboardGameGroup>> RecentGroupsAsync(
        DbContextOptions<AppDbContext> options)
    {
        var service = (DashboardBatchService)RuntimeHelpers.GetUninitializedObject(typeof(DashboardBatchService));
        typeof(DashboardBatchService)
            .GetField("_dbContextFactory", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new TestDbContextFactory(options));

        var method = typeof(DashboardBatchService)
            .GetMethod("GetRecentDownloadsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var section = await (Task<object>)method.Invoke(
            service,
            [null, null, new List<long>(), new List<string>(),"show", new List<ClientExclusionRule>(), null, null, CancellationToken.None])!;

        return (List<DashboardBatchService.DashboardGameGroup>)section.GetType()
            .GetProperty("groups")!.GetValue(section)!;
    }

    private static async Task<RetroDownloadResponse> GetRetroPageAsync(RetroDownloadQuery query, List<Download> rows)
    {
        var options = NewDatabase();
        await using (var seed = new AppDbContext(options))
        {
            seed.Downloads.AddRange(rows);
            await seed.SaveChangesAsync();
        }

        var stateService = CreateProxy<IStateService>((method, _) => method.Name switch
        {
            nameof(IStateService.GetHiddenClientIps) => new List<string>(),
            nameof(IStateService.GetEvictedDataMode) => "show",
            nameof(IStateService.GetHiddenPrefillRules) => new List<ClientExclusionRule>(),
            _ => DefaultReturn(method.ReturnType)
        });

        var controller = new DownloadsController(
            new AppDbContext(options),
            stateService,
            CreateProxy<IEventsService>((method, _) => DefaultReturn(method.ReturnType)),
            NullLogger<DownloadsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.GetRetroDownloadsAsync(query);
        return Assert.IsType<RetroDownloadResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
    }

    private static T CreateProxy<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, ProxyDispatch<T>>();
        ((ProxyDispatch<T>)(object)proxy).Handler = handler;
        return proxy;
    }

    private static object? DefaultReturn(Type returnType)
    {
        if (returnType == typeof(void))
        {
            return null;
        }

        if (returnType == typeof(Task))
        {
            return Task.CompletedTask;
        }

        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var resultType = returnType.GetGenericArguments()[0];
            var fromResult = typeof(Task)
                .GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(resultType);
            return fromResult.Invoke(null, [DefaultValue(resultType)]);
        }

        return DefaultValue(returnType);
    }

    private static object? DefaultValue(Type type)
        => !type.IsValueType || Nullable.GetUnderlyingType(type) != null
            ? null
            : Activator.CreateInstance(type);

    private class ProxyDispatch<T> : DispatchProxy where T : class
    {
        public Func<MethodInfo, object?[]?, object?>? Handler { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler!(targetMethod!, args);
    }
}
