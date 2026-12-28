using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using Docker.DotNet;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    [Fact]
    public async Task APaidMark_IsRetriedWhenStopLockWaitCancelsAsync()
    {
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        ThrowingOwedSetterState state = ThrowingOwedSetterState.New(config);
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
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

        SemaphoreSlim startLock = (SemaphoreSlim)typeof(PrefillDaemonServiceBase)
            .GetField("_persistentStartLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(daemon)!;
        await startLock.WaitAsync(TestTimeout);
        try
        {
            state.ThrowOnClear = false;
            using var canceledStop = new CancellationTokenSource();
            canceledStop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => daemon.StopAsync(canceledStop.Token));
        }
        finally
        {
            startLock.Release();
        }

        Assert.False(state.Service.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
    }

    [Fact]
    public async Task OrderPersistentLoginClear_UsesActiveSessionLastLoginAtWhenClockIsBehindAsync()
    {
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        IStateService state = OrchestrationStateService.New(config, validityDays: 90);
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, _, _) = SeedOwnedRunningPersistentContainer(state, sessionId);
        var client = new FakeReconnectDaemonClient
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "logged-in" })
        };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state },
            gateway,
            () => client);

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        DaemonSession session = daemon.GetActivePersistentSession()!;
        DateTime futureLoginAt = DateTime.UtcNow.AddHours(1);
        session.LastLoginAt = futureLoginAt;

        var services = new SingleDaemonServiceProvider(daemon);
        List<PrefillDaemonServiceBase> ordered = PrefillDaemonServiceBase.OrderPersistentLoginClear(services);
        PersistentLoginClearOrder? record = state.GetPersistentLoginClearOrder(PrefillPlatform.Steam);
        Assert.NotNull(record);
        Assert.True(record.OrderedAtUtc >= futureLoginAt);

        PrefillDaemonServiceBase.SettlePersistentLoginClear(ordered, clearStarted: false);
    }

    [Fact]
    public async Task ASecondWipeOverAnUnknownWipe_KeepsFirstCallerIdAndDoesNotDowngradeUnconditionalMarkAsync()
    {
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        IStateService state = OrchestrationStateService.New(config, validityDays: 90);
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state },
            new RecordingContainerGateway());
        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        var services = new SingleDaemonServiceProvider(daemon);
        Guid firstCallerId = Guid.NewGuid();
        Guid secondCallerId = Guid.NewGuid();
        var initialOrder = new PersistentLoginClearOrder(DateTime.UtcNow.AddMinutes(-5), firstCallerId);
        state.SetPersistentLoginClearOrder(PrefillPlatform.Steam, initialOrder);

        List<PrefillDaemonServiceBase> secondWipe = PrefillDaemonServiceBase.OrderPersistentLoginClear(services, secondCallerId);
        Assert.Equal(firstCallerId, state.GetPersistentLoginClearOrder(PrefillPlatform.Steam)?.WipeCallerAccountId);
        PrefillDaemonServiceBase.SettlePersistentLoginClear(secondWipe, clearStarted: false, unknownWipeCallerId: secondCallerId);
        Assert.Equal(initialOrder, state.GetPersistentLoginClearOrder(PrefillPlatform.Steam));

        state.SetPersistentLoginClearOrder(PrefillPlatform.Steam, new PersistentLoginClearOrder(DateTime.UtcNow.AddMinutes(-3), null));
        List<PrefillDaemonServiceBase> thirdWipe = PrefillDaemonServiceBase.OrderPersistentLoginClear(services, secondCallerId);
        Assert.Null(state.GetPersistentLoginClearOrder(PrefillPlatform.Steam)?.WipeCallerAccountId);
        PrefillDaemonServiceBase.SettlePersistentLoginClear(thirdWipe, clearStarted: false, unknownWipeCallerId: secondCallerId);
        Assert.Null(state.GetPersistentLoginClearOrder(PrefillPlatform.Steam)?.WipeCallerAccountId);
    }

    [Fact]
    public async Task AFailedClearStoredLoginsAfterSettledUnknownWipe_RestoresCallerQuestionAndStaysBusyAsync()
    {
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        IStateService state = OrchestrationStateService.New(config, validityDays: 90);
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, _, _) = SeedOwnedRunningPersistentContainer(state, sessionId);
        gateway.OnRemoveVolume = () => throw new DockerApiException(HttpStatusCode.Conflict, "volume is in use");
        gateway.FailNextRemoveContainer(new IOException("simulated remove failure"));
        var client = new FakeReconnectDaemonClient
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "logged-in" }),
            LogoutHandler = _ => Task.FromResult(false)
        };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state },
            gateway,
            () => client);

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        var unknownOrder = new PersistentLoginClearOrder(DateTime.UtcNow.AddMinutes(-2), Guid.NewGuid());
        state.SetPersistentLoginClearOrder(PrefillPlatform.Steam, unknownOrder);
        Assert.True(daemon.CannotTakeRunNow);

        List<ClearPersistentLoginServiceResultDto> results =
            await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(new SingleDaemonServiceProvider(daemon), CancellationToken.None);
        Assert.False(Assert.Single(results).Success);
        Assert.Equal(unknownOrder, state.GetPersistentLoginClearOrder(PrefillPlatform.Steam));
        Assert.True(daemon.CannotTakeRunNow);
    }

    [Fact]
    public async Task ANormalOpenWipeWhenStartWorkFinished_DoesNotReportBusyBeforeDeleteAsync()
    {
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        IStateService state = OrchestrationStateService.New(config, validityDays: 90);
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, _, _) = SeedOwnedRunningPersistentContainer(state, sessionId);
        var client = new FakeReconnectDaemonClient
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "logged-in" })
        };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state },
            gateway,
            () => client);

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        Guid callerId = Guid.NewGuid();
        List<PrefillDaemonServiceBase> ordered =
            PrefillDaemonServiceBase.OrderPersistentLoginClear(new SingleDaemonServiceProvider(daemon), callerId);
        Assert.False(daemon.CannotTakeRunNow);

        PrefillDaemonServiceBase.SettlePersistentLoginClear(ordered, clearStarted: false, unknownWipeCallerId: callerId);
        Assert.True(daemon.CannotTakeRunNow);
    }

    [Fact]
    public void PersistentLoginClearsOwed_SalvagesValidEntriesAndDropsMissingOrBadOrderTime()
    {
        string stateRoot = NewTempRoot();
        StateService writer = CreateStateService(stateRoot);
        writer.SetPersistentLoginClearOrder(
            PrefillPlatform.Steam,
            new PersistentLoginClearOrder(new DateTime(2034, 6, 7, 8, 9, 10, DateTimeKind.Utc), null));
        string statePath = Path.Combine(stateRoot, nameof(IPathResolver.GetStateDirectory), "state.json");
        JsonObject root = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
        JsonObject owed = root["PersistentLoginClearsOwed"]!.AsObject();
        owed["Epic"] = JsonNode.Parse("""{"WipeCallerAccountId":"11111111-2222-3333-4444-555555555555"}""");
        owed["Xbox"] = JsonNode.Parse("""{"OrderedAtUtc":"not-a-date"}""");
        File.WriteAllText(statePath, root.ToJsonString());

        StateService reader = CreateStateService(stateRoot);
        Assert.True(reader.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
        Assert.False(reader.IsPersistentLoginClearOwed(PrefillPlatform.Epic));
        Assert.False(reader.IsPersistentLoginClearOwed(PrefillPlatform.Xbox));
    }
}
