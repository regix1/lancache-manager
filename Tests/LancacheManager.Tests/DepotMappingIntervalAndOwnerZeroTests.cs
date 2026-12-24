using System.Collections.Concurrent;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

[Collection(nameof(GameImageExecutionLockCollection))]
public sealed class DepotMappingIntervalAndOwnerZeroTests
{
    [Theory]
    [InlineData("schedules-restart", 6.0)]
    [InlineData("schedules-restart", 0.0)]
    [InlineData("schedules-restart", -1.0)]
    [InlineData("github-import", 0.0)]
    [InlineData("github-import", -1.0)]
    [InlineData("interval-route-restart", 0.0)]
    public async Task DepotMappingIntervalSurvivesRestartAndPeriodicEnableAsync(string scenario, double intervalHours)
    {
        await using DepotImportTests.Fixture fixture = await DepotImportTests.Fixture.CreateAsync();

        using ServiceProvider services = new ServiceCollection()
            .AddSingleton(fixture.Service)
            .AddSingleton(fixture.Pics)
            .AddSingleton(fixture.State)
            .AddSingleton<ILogger<DepotsController>>(NullLogger<DepotsController>.Instance)
            .AddSingleton<IOperationConflictChecker>(OperationConflictTestServices.Create(fixture.Tracker, NullLogger<OperationConflictChecker>.Instance))
            .AddSingleton(fixture.Queue)
            .AddSingleton<IServiceScheduleRegistry>(fixture._schedules)
            .BuildServiceProvider();
        DepotsController controller = ActivatorUtilities.CreateInstance<DepotsController>(services);

        if (scenario == "github-import")
        {
            await fixture.SeedAsync();
            fixture._schedules.SetInterval("depotMapping", intervalHours);
            ActionResult<DepotImportResponse> import = await controller.ImportDepotMappingsAsync("github");
            Assert.IsType<OkObjectResult>(import.Result);

            Assert.Equal(TimeSpan.FromHours(intervalHours), fixture.Service.ConfiguredInterval);
            Assert.Equal(intervalHours, fixture._schedules.Get("depotMapping")!.IntervalHours);
            return;
        }

        if (scenario == "schedules-restart")
        {
            fixture._schedules.SetInterval("depotMapping", intervalHours);
        }
        else
        {
            System.Reflection.MethodInfo action = typeof(DepotsController)
                .GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
                .Single(method => System.Reflection.CustomAttributeExtensions.GetCustomAttribute<HttpPutAttribute>(method)?.Template == "rebuild/config/interval");
            object?[] arguments = action.GetParameters()
                .Select(parameter => parameter.ParameterType == typeof(double) ? (object?)intervalHours : fixture._schedules)
                .ToArray();
            object? returned = action.Invoke(controller, arguments);
            ActionResult<CrawlIntervalResponse> response = returned is Task<ActionResult<CrawlIntervalResponse>> pending
                ? await pending
                : Assert.IsType<ActionResult<CrawlIntervalResponse>>(returned);
            Assert.IsType<OkObjectResult>(response.Result);
        }

        using SteamKit2Service restarted = fixture.Restart();
        StateService restartedState = DepotImportTests.Get<StateService>(restarted, "_stateService");
        ServiceScheduleRegistry restartedSchedules = new(
            [restarted],
            restartedState,
            (ISignalRNotificationService)(object)fixture.Events,
            ScheduleExecutionTestService.Create(),
            fixture.Tracker);
        try
        {
            await (Task)DepotImportTests.Invoke(restarted, "InitializeAsync", CancellationToken.None)!;

            Assert.Equal(TimeSpan.FromHours(intervalHours), restarted.ConfiguredInterval);
            Assert.Equal(intervalHours, restartedSchedules.Get("depotMapping")!.IntervalHours);
        }
        finally
        {
            ScheduleExecutionTestService.DetachRunEvents(restartedSchedules);
        }
    }

    [Fact]
    public async Task DepotFromAppZeroUsesListingAppAsOwnerAsync()
    {
        await using DepotImportTests.Fixture fixture = await DepotImportTests.Fixture.CreateAsync();
        await fixture.SeedAsync();
        fixture.StoreAnswer = "{}";
        await DepotImportTests.SeedDownloadAsync(fixture, 101);
        DepotImportTests.Set(fixture.Service, "_lastChangeNumberSeen", 200u);
        DepotImportTests.Get<ConcurrentDictionary<uint, HashSet<uint>>>(fixture.Service, "_depotToAppMappings").Clear();
        DepotImportTests.Get<ConcurrentDictionary<uint, uint>>(fixture.Service, "_depotOwners").Clear();
        DepotImportTests.Get<ConcurrentDictionary<uint, string>>(fixture.Service, "_appNames").Clear();
        DepotImportTests.Get<ConcurrentDictionary<uint, string>>(fixture.Service, "_depotNames").Clear();

        DepotImportTests.Invoke(
            fixture.Service,
            "ProcessAppDepots",
            DepotImportTests.PicsApp(100, DepotImportTests.AppText(100, "Game A", "game", """ "101" { "depotfromapp" "0" } """)));

        using var source = new CancellationTokenSource();
        await using MappingOperationReporter reporter = await DepotImportTests.StartReporterAsync(fixture, source);
        await (Task)DepotImportTests.Invoke(fixture.Service, "FinalizeAndNotifyAsync", false, reporter.Token)!;

        await using AppDbContext db = fixture.Database.Factory.CreateDbContext();
        List<SteamDepotMapping> rows = await db.SteamDepotMappings
            .Where(row => row.DepotId == 101)
            .OrderBy(row => row.AppId)
            .ToListAsync();
        Assert.DoesNotContain(rows, row => row.AppId == 0);
        SteamDepotMapping owner = Assert.Single(rows, row => row.IsOwner);
        Assert.Equal(100L, owner.AppId);
        Assert.Equal("Game A", owner.AppName);

        Download download = await db.Downloads.SingleAsync(item => item.DepotId == 101);
        Assert.Equal(100, download.SteamAppId);
        Assert.Equal("Game A", download.GameName);

        using JsonDocument json = JsonDocument.Parse(await File.ReadAllTextAsync(fixture.MappingFile));
        JsonElement depot = json.RootElement.GetProperty("depotMappings").GetProperty("101");
        Assert.Equal(100u, depot.GetProperty("ownerId").GetUInt32());
        Assert.Equal([100u], depot.GetProperty("appIds").EnumerateArray().Select(item => item.GetUInt32()).ToArray());
    }
}
