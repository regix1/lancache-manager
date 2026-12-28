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
    public async Task ALaterLoginAfterAFailedMarkClear_SurvivesRestartWhenStateRemainsUnwritableAsync()
    {
        string stateRoot = NewTempRoot();
        OperationRepairTests.FailingStateService firstState = OperationRepairTests.CreateFailingStateService(stateRoot);
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        firstState.SetScheduledPrefillConfig(config);
        (DbContextOptions<AppDbContext> options, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, _, _) = SeedOwnedRunningPersistentContainer(firstState, sessionId);
        string containerId = $"container-{sessionId}";
        PrefillSession rowBeforeClear = (await GetRowAsync(options, sessionId))!;

        int loginCallsAfterClear = int.MaxValue;
        var firstClient = new ScriptedLoginDaemonClient(alreadyLoggedIn: true);
        firstClient.StatusHandler = _ =>
        {
            if (firstClient.LogoutCount > 0 && firstClient.StartLoginCallCount <= loginCallsAfterClear)
            {
                firstState.FailStateWrites = true;
                return Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "not-logged-in" });
            }

            return Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "logged-in" });
        };

        using (var first = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = firstState },
            gateway,
            () => firstClient))
        {
            UseOperationTracker(first);
            await first.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
            DaemonSession session = first.GetActivePersistentSession()!;

            List<ClearPersistentLoginServiceResultDto> clearResults =
                await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(new SingleDaemonServiceProvider(first), CancellationToken.None);
            Assert.True(Assert.Single(clearResults).Success);
            Assert.Equal(1, firstClient.LogoutCount);
            Assert.True(firstState.FailStateWrites);
            Assert.True(firstState.IsPersistentLoginClearOwed(PrefillPlatform.Steam));

            loginCallsAfterClear = firstClient.StartLoginCallCount;
            await first.StartPersistentLoginAsync(
                session.Id, TimeSpan.FromSeconds(30), () => { }, Guid.NewGuid(), loginId: Guid.NewGuid())
                .WaitAsync(TimeSpan.FromSeconds(30));
            await first.GetSessionStatusAsync(session.Id);
            Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);

            // Writes stay refused through shutdown, as when the file cannot be written until the process ends.
            await first.StopAsync(CancellationToken.None).WaitAsync(TestTimeout);
        }

        PrefillSession rowAfterLogin = (await GetRowAsync(options, sessionId))!;
        Assert.True(rowAfterLogin.LastLoginAtUtc > rowBeforeClear.LastLoginAtUtc);
        Assert.True(rowAfterLogin.LastLoginAtUtc > rowAfterLogin.CreatedAtUtc);

        OperationRepairTests.FailingStateService secondState = OperationRepairTests.CreateFailingStateService(stateRoot);
        Assert.True(secondState.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
        var secondClient = new ScriptedLoginDaemonClient(alreadyLoggedIn: true)
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "logged-in" })
        };
        using var second = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = secondState },
            gateway,
            () => secondClient);
        await second.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(0, secondClient.LogoutCount);
        Assert.Equal(DaemonAuthState.Authenticated, second.GetActivePersistentSession()?.AuthState);
        Assert.True(gateway.ContainsContainer(containerId));
        Assert.False(secondState.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
    }

    [Fact]
    public async Task AClearCutOffBeforeSignOut_StillSignsOutAcrossRestartGuardAsync()
    {
        string stateRoot = NewTempRoot();
        OperationRepairTests.FailingStateService firstState = OperationRepairTests.CreateFailingStateService(stateRoot);
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        firstState.SetScheduledPrefillConfig(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, string volumeName, _) = SeedOwnedRunningPersistentContainer(firstState, sessionId);
        string containerId = $"container-{sessionId}";
        var logoutStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdLogout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstClient = new FakeReconnectDaemonClient
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "logged-in" }),
            LogoutHandler = async cancellationToken =>
            {
                logoutStarted.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await holdLogout.Task.WaitAsync(cancellationToken);
                return true;
            }
        };

        using var first = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = firstState },
            gateway,
            () => firstClient);
        await first.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        Task<List<ClearPersistentLoginServiceResultDto>> clearTask =
            PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(new SingleDaemonServiceProvider(first), CancellationToken.None);
        await logoutStarted.Task.WaitAsync(TestTimeout);

        bool secondLoggedOut = false;
        var secondClient = new FakeReconnectDaemonClient
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(
                new DaemonStatus { Status = secondLoggedOut ? "not-logged-in" : "logged-in" }),
            LogoutHandler = _ =>
            {
                secondLoggedOut = true;
                return Task.FromResult(true);
            }
        };
        OperationRepairTests.FailingStateService secondState = OperationRepairTests.CreateFailingStateService(stateRoot);
        using var second = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = secondState },
            gateway,
            () => secondClient);
        try
        {
            await second.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
            Assert.True(IsOwedContainerSignedOutOrRemoved(gateway, containerId, volumeName, secondClient, second));
            Assert.False(secondState.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
        }
        finally
        {
            PrefillDaemonServiceBase.BeginStopBudget([first]);
            holdLogout.TrySetResult();
            await Record.ExceptionAsync(() => clearTask.WaitAsync(TestTimeout));
        }
    }

    [Fact]
    public async Task ALaterLoginAfterAFailedMarkClear_SurvivesRestartAfterImageUpdateAsync()
    {
        string stateRoot = NewTempRoot();
        OperationRepairTests.FailingStateService firstState = OperationRepairTests.CreateFailingStateService(stateRoot);
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        firstState.SetScheduledPrefillConfig(config);
        (DbContextOptions<AppDbContext> options, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, _, _) = SeedOwnedRunningPersistentContainer(firstState, sessionId);
        gateway.ResolvedImageId = "sha256:image-a";
        gateway.FindByName($"steam-daemon-{firstState.GetOrCreatePrefillInstallId()}-persistent")!.ImageId = "sha256:image-a";
        PrefillSession rowBeforeClear = (await GetRowAsync(options, sessionId))!;

        string daemonInstanceId = Guid.NewGuid().ToString();
        int loginCallsAfterClear = int.MaxValue;
        var firstClient = new ScriptedLoginDaemonClient(alreadyLoggedIn: true);
        firstClient.StatusHandler = _ =>
        {
            if (firstClient.LogoutCount > 0 && firstClient.StartLoginCallCount <= loginCallsAfterClear)
            {
                firstState.FailStateWrites = true;
                return Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "not-logged-in" });
            }

            return Task.FromResult<DaemonStatus?>(IdleStatus(daemonInstanceId));
        };

        string successorContainerId;
        using (var first = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = firstState },
            gateway,
            () => firstClient))
        {
            UseOperationTracker(first);
            await first.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
            DaemonSession session = first.GetActivePersistentSession()!;

            List<ClearPersistentLoginServiceResultDto> clearResults =
                await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(new SingleDaemonServiceProvider(first), CancellationToken.None);
            Assert.True(Assert.Single(clearResults).Success);
            Assert.Equal(1, firstClient.LogoutCount);
            Assert.True(firstState.FailStateWrites);
            Assert.True(firstState.IsPersistentLoginClearOwed(PrefillPlatform.Steam));

            loginCallsAfterClear = firstClient.StartLoginCallCount;
            await first.StartPersistentLoginAsync(
                session.Id, TimeSpan.FromSeconds(30), () => { }, Guid.NewGuid(), loginId: Guid.NewGuid())
                .WaitAsync(TimeSpan.FromSeconds(30));
            await first.GetSessionStatusAsync(session.Id);
            Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);

            gateway.ResolvedImageId = "sha256:image-b";
            await first.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TestTimeout);
            DaemonSession successor = first.GetActivePersistentSession()!;
            Assert.NotEqual(sessionId, successor.Id);
            Assert.Equal("sha256:image-b", successor.ImageId);
            successorContainerId = successor.ContainerId;

            PrefillSession successorRow = (await GetRowAsync(options, successor.Id))!;
            Assert.True(successorRow.LastLoginAtUtc > rowBeforeClear.LastLoginAtUtc);
            Assert.True(successorRow.CreatedAtUtc >= successorRow.LastLoginAtUtc);

            await first.StopAsync(CancellationToken.None).WaitAsync(TestTimeout);
        }

        OperationRepairTests.FailingStateService secondState = OperationRepairTests.CreateFailingStateService(stateRoot);
        Assert.True(secondState.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
        var secondClient = new ScriptedLoginDaemonClient(alreadyLoggedIn: true)
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(IdleStatus(daemonInstanceId))
        };
        using var second = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = secondState },
            gateway,
            () => secondClient);
        await second.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(0, secondClient.LogoutCount);
        Assert.Equal(DaemonAuthState.Authenticated, second.GetActivePersistentSession()?.AuthState);
        Assert.True(gateway.ContainsContainer(successorContainerId));
        Assert.False(secondState.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
    }
}
