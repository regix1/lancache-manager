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
    public async Task AOwedClearWhenClearingMarkFailsAfterSignOut_RetriedByMinuteCheck_KeepsLaterLoginAcrossRestartAsync()
    {
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        ThrowingOwedSetterState state = ThrowingOwedSetterState.New(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, _, _) = SeedOwnedRunningPersistentContainer(state.Service, sessionId);
        string containerId = $"container-{sessionId}";
        state.Service.SetPersistentLoginClearOrder(PrefillPlatform.Steam, new PersistentLoginClearOrder(DateTime.UtcNow));
        state.ThrowOnClear = true;

        bool loggedOut = false;
        var firstClient = new FakeReconnectDaemonClient
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(
                new DaemonStatus { Status = loggedOut ? "not-logged-in" : "logged-in" }),
            LogoutHandler = _ =>
            {
                loggedOut = true;
                return Task.FromResult(true);
            }
        };

        bool owedAfterMinuteCheck;
        using (var first = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state.Service },
            gateway,
            () => firstClient))
        {
            await first.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
            Assert.Equal(1, firstClient.LogoutCount);
            Assert.True(state.Service.IsPersistentLoginClearOwed(PrefillPlatform.Steam));

            state.ThrowOnClear = false;
            await first.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TestTimeout);
            owedAfterMinuteCheck = state.Service.IsPersistentLoginClearOwed(PrefillPlatform.Steam);
        }

        var secondClient = new FakeReconnectDaemonClient
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "logged-in" })
        };
        using var second = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state.Service },
            gateway,
            () => secondClient);
        await second.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(0, secondClient.LogoutCount);
        Assert.Equal(DaemonAuthState.Authenticated, second.GetActivePersistentSession()?.AuthState);
        Assert.True(gateway.ContainsContainer(containerId));
        Assert.False(owedAfterMinuteCheck);
    }

    [Theory]
    [InlineData(PrefillPlatform.Epic)]
    [InlineData(PrefillPlatform.Xbox)]
    public async Task ARestartDuringAutomaticSignIn_RetriesOnceForEpicAndXboxAsync(PrefillPlatform platform)
    {
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        AdoptedContainer c = await AdoptSignedInAsync(platform, PersistenceMode.FullPersistence, DateTime.UtcNow, [], clock: clock);
        using PrefillDaemonServiceBase owned = c.Daemon;
        Assert.Equal(c.Instance, c.Session.Capabilities?.DaemonInstanceId);

        int starts = c.Client.StartLoginCallCount;
        string firstInstance = Guid.NewGuid().ToString();
        string secondInstance = Guid.NewGuid().ToString();
        string currentInstance = firstInstance;
        c.Client.HoldStartLogin = true;
        c.Client.HoldFirstStartLoginOnly = true;
        c.Client.NeverAuthenticates = true;
        c.Client.StatusHandler = _ =>
        {
            if (c.Client.StartLoginCallCount > starts + 1)
            {
                return Task.FromResult<DaemonStatus?>(SteamStatus(secondInstance, signedIn: true));
            }
            DaemonStatus status = LogOffStatus(currentInstance, platform);
            status.IsLoggingIn = false;
            return Task.FromResult<DaemonStatus?>(status);
        };

        await c.Daemon.RecoverRunsAsync(c.Session, LogOffStatus(firstInstance, platform), CancellationToken.None);
        Task? firstAttempt = c.Daemon.LastHeadlessSelfAuthAttempt;
        Assert.NotNull(firstAttempt);
        await c.Client.StartLoginEntered.Task.WaitAsync(TestTimeout);

        currentInstance = secondInstance;
        await c.Daemon.RecoverRunsAsync(c.Session, LogOffStatus(secondInstance, platform), CancellationToken.None);
        if (platform == PrefillPlatform.Xbox)
        {
            await c.Client.RaiseDisconnectedAsync();
        }
        c.Client.ReleaseStartLogin.SetResult();

        Task? seenAttempt = null;
        Task? seenStartup = null;
        while (true)
        {
            Task? nextAttempt = c.Daemon.LastHeadlessSelfAuthAttempt;
            Task? nextStartup = c.Session.StartupSignIn;
            if (ReferenceEquals(nextAttempt, seenAttempt) && ReferenceEquals(nextStartup, seenStartup))
            {
                break;
            }
            seenAttempt = nextAttempt;
            seenStartup = nextStartup;
            if (seenAttempt is not null)
            {
                await seenAttempt.WaitAsync(TestTimeout);
            }
            if (seenStartup is not null)
            {
                await seenStartup.WaitAsync(TestTimeout);
            }
        }

        Assert.Equal(starts + 2, c.Client.StartLoginCallCount);
        Assert.Equal(DaemonAuthState.Authenticated, c.Session.AuthState);
    }
}
