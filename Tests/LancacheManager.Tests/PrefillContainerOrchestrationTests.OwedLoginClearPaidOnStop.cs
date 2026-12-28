using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    [Fact]
    public async Task APaidMarkWhileAnotherOrderIsOpen_IsClearedWhenStoppingSettlesAsync()
    {
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        ThrowingOwedSetterState state = ThrowingOwedSetterState.New(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, _, _) = SeedOwnedRunningPersistentContainer(state.Service, sessionId);
        state.ThrowOnClear = true;

        bool loggedOut = false;
        var client = new FakeReconnectDaemonClient
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(
                new DaemonStatus { Status = loggedOut ? "not-logged-in" : "logged-in" }),
            LogoutHandler = _ =>
            {
                loggedOut = true;
                return Task.FromResult(true);
            }
        };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state.Service },
            gateway,
            () => client);

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        var services = new SingleDaemonServiceProvider(daemon);
        List<PrefillDaemonServiceBase> ordered = PrefillDaemonServiceBase.OrderPersistentLoginClear(services);

        var clearResults = new List<ClearPersistentLoginServiceResultDto>();
        await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(
            services, signedOut: null, clearResults, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Single(clearResults);
        Assert.True(clearResults[0].Success);
        Assert.True(state.Service.IsPersistentLoginClearOwed(PrefillPlatform.Steam));

        // Simulate shutdown arriving while the wipe is still settling another service.
        PrefillDaemonServiceBase.BeginStopBudget([daemon]);
        state.ThrowOnClear = false;
        PrefillDaemonServiceBase.SettlePersistentLoginClear(ordered, clearStarted: true);

        Assert.False(state.Service.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
    }

    [Fact]
    public async Task AReopenedOrderAfterPaidMark_DoesNotTreatPaidMarkAsOwedBeforeAsync()
    {
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        ThrowingOwedSetterState state = ThrowingOwedSetterState.New(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, _, _) = SeedOwnedRunningPersistentContainer(state.Service, sessionId);
        state.Service.SetPersistentLoginClearOrder(PrefillPlatform.Steam, new PersistentLoginClearOrder(DateTime.UtcNow));
        state.ThrowOnClear = true;

        bool loggedOut = false;
        var client = new FakeReconnectDaemonClient
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(
                new DaemonStatus { Status = loggedOut ? "not-logged-in" : "logged-in" }),
            LogoutHandler = _ =>
            {
                loggedOut = true;
                return Task.FromResult(true);
            }
        };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state.Service },
            gateway,
            () => client);

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        Assert.True(state.Service.IsPersistentLoginClearOwed(PrefillPlatform.Steam));

        var services = new SingleDaemonServiceProvider(daemon);
        List<PrefillDaemonServiceBase> ordered = PrefillDaemonServiceBase.OrderPersistentLoginClear(services);
        state.ThrowOnClear = false;
        PrefillDaemonServiceBase.SettlePersistentLoginClear(ordered, clearStarted: false);

        Assert.False(state.Service.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
    }

    [Fact]
    public async Task APaidMark_IsRetriedByStopAsync()
    {
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        ThrowingOwedSetterState state = ThrowingOwedSetterState.New(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, _, _) = SeedOwnedRunningPersistentContainer(state.Service, sessionId);
        state.Service.SetPersistentLoginClearOrder(PrefillPlatform.Steam, new PersistentLoginClearOrder(DateTime.UtcNow));
        state.ThrowOnClear = true;

        bool loggedOut = false;
        var client = new FakeReconnectDaemonClient
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(
                new DaemonStatus { Status = loggedOut ? "not-logged-in" : "logged-in" }),
            LogoutHandler = _ =>
            {
                loggedOut = true;
                return Task.FromResult(true);
            }
        };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state.Service },
            gateway,
            () => client);

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        Assert.True(state.Service.IsPersistentLoginClearOwed(PrefillPlatform.Steam));

        state.ThrowOnClear = false;
        await daemon.StopAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(state.Service.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
    }
}
