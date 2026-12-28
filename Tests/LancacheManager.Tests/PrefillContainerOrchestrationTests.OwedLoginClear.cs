using System.Diagnostics;
using System.Net;
using System.Reflection;
using Docker.DotNet;
using Docker.DotNet.Models;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    private static bool IsOwedContainerSignedOutOrRemoved(
        RecordingContainerGateway gateway,
        string containerId,
        string volumeName,
        FakeReconnectDaemonClient client,
        TestSteamDaemon daemon)
    {
        if (!gateway.ContainsContainer(containerId))
        {
            return !gateway.Volumes.Contains(volumeName);
        }

        DaemonSession? session = daemon.GetActivePersistentSession();
        return client.LogoutCount > 0 && session is { AuthState: not DaemonAuthState.Authenticated };
    }

    private static (RecordingContainerGateway Gateway, string VolumeName, string InstallId) SeedOwnedRunningPersistentContainer(
        IStateService state,
        string sessionId,
        string? volumeName = null)
    {
        string installId = state.GetOrCreatePrefillInstallId();
        string resolvedVolume = volumeName ?? $"lancache-prefill-persistent-steam-{installId}";
        state.SetPersistentPrefillVolume(PrefillPlatform.Steam, resolvedVolume);
        var gateway = new RecordingContainerGateway();
        gateway.Volumes.Add(resolvedVolume);
        FakeContainer container = RunningPersistentContainer(sessionId, $"steam-daemon-{installId}-persistent");
        container.Labels["lancache.prefill.install"] = installId;
        gateway.AddContainer(container);
        return (gateway, resolvedVolume, installId);
    }

    private class ThrowingOwedSetterState : DispatchProxy
    {
        private ScheduledPrefillConfigDto? _config;
        private string _installId = TestInstallId;
        private readonly Dictionary<PrefillPlatform, string> _volumes = new();
        private readonly HashSet<PrefillPlatform> _owed = new();

        public bool ThrowOnClear { get; set; }

        public IStateService Service => (IStateService)(object)this;

        public void SetOwedDirectly(PrefillPlatform platform, bool owed)
        {
            if (owed)
            {
                _owed.Add(platform);
            }
            else
            {
                _owed.Remove(platform);
            }
        }

        public static ThrowingOwedSetterState New(ScheduledPrefillConfigDto config)
        {
            IStateService proxy = Create<IStateService, ThrowingOwedSetterState>();
            var self = (ThrowingOwedSetterState)(object)proxy;
            self._config = config;
            return self;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IStateService.GetScheduledPrefillConfig))
            {
                return _config;
            }
            if (targetMethod?.Name == nameof(IStateService.GetAdminPersistentLoginValidityDays))
            {
                return 90;
            }
            if (targetMethod?.Name is nameof(IStateService.GetPrefillInstallId) or nameof(IStateService.GetOrCreatePrefillInstallId))
            {
                return _installId;
            }
            if (targetMethod?.Name == nameof(IStateService.GetPersistentPrefillVolume))
            {
                return _volumes.TryGetValue((PrefillPlatform)args![0]!, out string? volume) ? volume : null;
            }
            if (targetMethod?.Name == nameof(IStateService.SetPersistentPrefillVolume))
            {
                _volumes[(PrefillPlatform)args![0]!] = (string)args[1]!;
                return null;
            }
            if (targetMethod?.Name == nameof(IStateService.IsPersistentLoginClearOwed))
            {
                return _owed.Contains((PrefillPlatform)args![0]!);
            }
            if (targetMethod?.Name == nameof(IStateService.SetPersistentLoginClearOwed))
            {
                PrefillPlatform platform = (PrefillPlatform)args![0]!;
                bool owed = (bool)args[1]!;
                if (!owed && ThrowOnClear)
                {
                    throw new ServiceUnavailableException("state.json cannot be written");
                }
                SetOwedDirectly(platform, owed);
                return null;
            }
            return OrchestrationStateService.DefaultReturn(targetMethod?.ReturnType);
        }
    }

    [Theory]
    [InlineData(PersistenceMode.KillOnRestart)]
    [InlineData(PersistenceMode.KeepAcrossRestart)]
    [InlineData(PersistenceMode.FullPersistence)]
    public async Task AClearCutOffBeforeLogoutEnds_IsFinishedByTheNextStartAsync(PersistenceMode mode)
    {
        string stateRoot = NewTempRoot();
        StateService firstState = CreateStateService(stateRoot);
        ScheduledPrefillConfigDto config = Config(mode, steamEnabled: true);
        firstState.SetScheduledPrefillConfig(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, string volumeName, string installId) = SeedOwnedRunningPersistentContainer(firstState, sessionId);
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
        StateService secondState = CreateStateService(stateRoot);
        using var second = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = secondState },
            gateway,
            () => secondClient);
        try
        {
            await second.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
            Assert.True(
                IsOwedContainerSignedOutOrRemoved(gateway, containerId, volumeName, secondClient, second),
                $"Mode {mode}: containerPresent={gateway.ContainsContainer(containerId)}, volumePresent={gateway.Volumes.Contains(volumeName)}, "
                + $"logoutCount={secondClient.LogoutCount}, authState={second.GetActivePersistentSession()?.AuthState}, install={installId}");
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
    public async Task AWipeWhoseClearFails_LeavesNoMarkAndNextStartSignsNothingOutAsync()
    {
        string stateRoot = NewTempRoot();
        StateService firstState = CreateStateService(stateRoot);
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        firstState.SetScheduledPrefillConfig(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, string volumeName, _) = SeedOwnedRunningPersistentContainer(firstState, sessionId);
        string containerId = $"container-{sessionId}";
        gateway.OnRemoveVolume = () =>
        {
            if (gateway.ContainsContainer(containerId) && gateway.Calls.LastOrDefault() == $"RemoveVolume:{volumeName}")
            {
                throw new DockerApiException(HttpStatusCode.Conflict, "volume is in use");
            }
            return Task.CompletedTask;
        };
        gateway.ListRefusal = Refused();
        using (var first = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = firstState },
            gateway))
        {
            await first.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
            var services = new SingleDaemonServiceProvider(first);
            List<PrefillDaemonServiceBase> ordered = PrefillDaemonServiceBase.OrderPersistentLoginClear(services);
            try
            {
                var results = new List<ClearPersistentLoginServiceResultDto>();
                await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(services, signedOut: null, results, CancellationToken.None);
                Assert.False(Assert.Single(results).Success);
            }
            finally
            {
                PrefillDaemonServiceBase.SettlePersistentLoginClear(ordered, clearStarted: true);
            }
        }

        Assert.False(firstState.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
        gateway.ListRefusal = null;
        var secondClient = new FakeReconnectDaemonClient
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "logged-in" })
        };
        StateService secondState = CreateStateService(stateRoot);
        using var second = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = secondState },
            gateway,
            () => secondClient);
        await second.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Equal(0, secondClient.LogoutCount);
        Assert.Contains(volumeName, gateway.Volumes);
        Assert.Equal(DaemonAuthState.Authenticated, second.GetActivePersistentSession()?.AuthState);
    }

    [Fact]
    public async Task AWipeCutOffByStopBudget_KeepsTheMarkWhenTheClearFailsAsync()
    {
        string stateRoot = NewTempRoot();
        StateService state = CreateStateService(stateRoot);
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        state.SetScheduledPrefillConfig(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, _, _) = SeedOwnedRunningPersistentContainer(state, sessionId);
        var failingClient = new FakeReconnectDaemonClient
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "logged-in" }),
            LogoutHandler = _ => Task.FromResult(false)
        };
        gateway.FailNextRemoveContainer(new IOException("simulated remove failure"));
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state },
            gateway,
            () => failingClient);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        PrefillDaemonServiceBase.BeginStopBudget([daemon]);
        var services = new SingleDaemonServiceProvider(daemon);
        List<PrefillDaemonServiceBase> ordered = PrefillDaemonServiceBase.OrderPersistentLoginClear(services);
        try
        {
            var results = new List<ClearPersistentLoginServiceResultDto>();
            await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(services, signedOut: null, results, CancellationToken.None);
            Assert.False(Assert.Single(results).Success);
        }
        finally
        {
            PrefillDaemonServiceBase.SettlePersistentLoginClear(ordered, clearStarted: true);
        }

        Assert.True(CreateStateService(stateRoot).IsPersistentLoginClearOwed(PrefillPlatform.Steam));
    }

    [Fact]
    public void TwoOpenClearOrders_KeepTheMarkUntilBothSettle()
    {
        string stateRoot = NewTempRoot();
        StateService state = CreateStateService(stateRoot);
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        state.SetScheduledPrefillConfig(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state },
            new RecordingContainerGateway());
        var services = new SingleDaemonServiceProvider(daemon);

        List<PrefillDaemonServiceBase> first = PrefillDaemonServiceBase.OrderPersistentLoginClear(services);
        List<PrefillDaemonServiceBase> second = PrefillDaemonServiceBase.OrderPersistentLoginClear(services);
        Assert.True(state.IsPersistentLoginClearOwed(PrefillPlatform.Steam));

        PrefillDaemonServiceBase.SettlePersistentLoginClear(first, clearStarted: true);
        Assert.True(state.IsPersistentLoginClearOwed(PrefillPlatform.Steam));

        PrefillDaemonServiceBase.SettlePersistentLoginClear(second, clearStarted: true);
        Assert.False(state.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
    }

    [Fact]
    public async Task AOwedClearWhoseLogoutNeverEnds_RemovesContainerAndVolumeAfterTwentySecondsAsync()
    {
        string stateRoot = NewTempRoot();
        StateService state = CreateStateService(stateRoot);
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        state.SetScheduledPrefillConfig(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, string volumeName, _) = SeedOwnedRunningPersistentContainer(state, sessionId);
        state.SetPersistentLoginClearOwed(PrefillPlatform.Steam, true);
        string containerId = $"container-{sessionId}";
        var hangingClient = new FakeReconnectDaemonClient
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "logged-in" }),
            LogoutHandler = async cancellationToken =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return true;
            }
        };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state },
            gateway,
            () => hangingClient);

        Stopwatch elapsed = Stopwatch.StartNew();
        await daemon.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(45));
        elapsed.Stop();

        Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(19), $"expected ~20s logout wait, got {elapsed.Elapsed}");
        Assert.False(gateway.ContainsContainer(containerId));
        Assert.DoesNotContain(volumeName, gateway.Volumes);
        Assert.False(state.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
    }

    [Fact]
    public async Task AOwedClearOnAnUnreachableContainer_RemovesContainerAndVolumeAndClearsMarkAsync()
    {
        string stateRoot = NewTempRoot();
        StateService state = CreateStateService(stateRoot);
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        state.SetScheduledPrefillConfig(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, string volumeName, _) = SeedOwnedRunningPersistentContainer(state, sessionId);
        state.SetPersistentLoginClearOwed(PrefillPlatform.Steam, true);
        string containerId = $"container-{sessionId}";
        var unreachableClient = new FakeReconnectDaemonClient
        {
            ConnectHandler = _ => throw new IOException("socket unreachable")
        };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state },
            gateway,
            () => unreachableClient);

        // Adopting retries the unreachable socket (2s + 4s) before removing the container and volume.
        await daemon.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(45));

        Assert.False(gateway.ContainsContainer(containerId));
        Assert.DoesNotContain(volumeName, gateway.Volumes);
        Assert.False(state.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
    }

    [Fact]
    public async Task AOwedClearWhenDockerRefusesWork_RefusesStartAndAlwaysOnPrefillUntilDockerWorksAsync()
    {
        string stateRoot = NewTempRoot();
        StateService state = CreateStateService(stateRoot);
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        state.SetScheduledPrefillConfig(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, string volumeName, _) = SeedOwnedRunningPersistentContainer(state, sessionId);
        string containerId = $"container-{sessionId}";
        gateway.OnRemoveVolume = () =>
        {
            if (gateway.ContainsContainer(containerId) && gateway.Calls.LastOrDefault() == $"RemoveVolume:{volumeName}")
            {
                throw new DockerApiException(HttpStatusCode.Conflict, "volume is in use");
            }
            return Task.CompletedTask;
        };
        state.SetPersistentLoginClearOwed(PrefillPlatform.Steam, true);
        gateway.ListRefusal = Refused();

        IDaemonClient persistentClientProxy = DispatchProxy.Create<IDaemonClient, RunClient>();
        var persistentClient = (RunClient)(object)persistentClientProxy;
        persistentClient.Status = RunClient.Capabilities(persistentClient.InstanceId);
        IDaemonClient ownClientProxy = DispatchProxy.Create<IDaemonClient, RunClient>();
        var ownClient = (RunClient)(object)ownClientProxy;
        ownClient.Status = RunClient.Capabilities(ownClient.InstanceId);

        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state },
            gateway,
            () => persistentClientProxy);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(daemon.CannotTakeRunNow);
        ConflictException startBusy = await Assert.ThrowsAsync<ConflictException>(
            () => daemon.AdoptRunningPersistentSessionAsync(CancellationToken.None));
        Assert.Equal("errors.prefill.persistentContainerBusy", startBusy.StageKey);

        var persistentSession = new DaemonSession
        {
            Id = sessionId,
            UserId = ScheduledPrefillConstants.DeriveSystemUserId(),
            Status = DaemonSessionStatus.Active,
            IsPersistent = true,
            AuthState = DaemonAuthState.Authenticated,
            Capabilities = persistentClient.Status,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(30),
            Client = persistentClientProxy
        };
        var ownSession = new DaemonSession
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            UserId = Guid.NewGuid(),
            Status = DaemonSessionStatus.Active,
            IsPersistent = false,
            AuthState = DaemonAuthState.Authenticated,
            Capabilities = ownClient.Status,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            Client = ownClientProxy
        };
        daemon.InjectSession(persistentSession);
        daemon.InjectSession(ownSession);

        ConflictException prefillBusy = await Assert.ThrowsAsync<ConflictException>(
            () => daemon.PrefillAsync(persistentSession.Id, appIds: ["20"]));
        Assert.Equal("errors.prefill.persistentContainerBusy", prefillBusy.StageKey);

        PrefillResult ownResult = await daemon.PrefillAsync(ownSession.Id, appIds: ["20"]);
        Assert.NotNull(ownResult.RunId);

        SessionsOf(daemon).TryRemove(persistentSession.Id, out _);
        gateway.ListRefusal = null;
        DaemonSession started = await daemon.StartPersistentSessionAsync(
            PrefillPlatform.Steam, ScheduledPrefillConstants.DeriveSystemUserId()).WaitAsync(TestTimeout);
        Assert.False(state.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
        Assert.False(daemon.CannotTakeRunNow);
        Assert.DoesNotContain(volumeName, gateway.Volumes);
        started.AuthState = DaemonAuthState.Authenticated;
        started.Capabilities = persistentClient.Status;
        PrefillResult persistentResult = await daemon.PrefillAsync(started.Id, appIds: ["20"]);
        Assert.NotNull(persistentResult.RunId);
    }

    [Fact]
    public async Task AOwedClearWhenDockerIsUnreachable_ReportsDockerUnavailableAndCannotTakeRunNowFalseAsync()
    {
        string stateRoot = NewTempRoot();
        StateService state = CreateStateService(stateRoot);
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        state.SetScheduledPrefillConfig(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway(available: false) { HoldGetVersion = true };
        state.SetPersistentLoginClearOwed(PrefillPlatform.Steam, true);
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state },
            gateway);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(daemon.CannotTakeRunNow);
        ServiceUnavailableException unavailable = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => daemon.AdoptRunningPersistentSessionAsync(CancellationToken.None));
        Assert.Equal("errors.prefill.dockerUnavailable", unavailable.StageKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AOwedClearWhenDockerIsNotReady_SurvivesAFailedClearOrWipeAndFinishesLaterAsync(bool wipeOrder)
    {
        string stateRoot = NewTempRoot();
        StateService state = CreateStateService(stateRoot);
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        state.SetScheduledPrefillConfig(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, _, _) = SeedOwnedRunningPersistentContainer(state, sessionId);
        gateway.Reset();
        state.SetPersistentLoginClearOwed(PrefillPlatform.Steam, true);
        gateway.HoldGetVersion = true;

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
            MakeDeps(database, sessions, config) with { StateService = state },
            gateway,
            () => client);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        var services = new SingleDaemonServiceProvider(daemon);
        if (wipeOrder)
        {
            List<PrefillDaemonServiceBase> ordered = PrefillDaemonServiceBase.OrderPersistentLoginClear(services);
            PrefillDaemonServiceBase.SettlePersistentLoginClear(ordered, clearStarted: false);
        }
        else
        {
            List<ClearPersistentLoginServiceResultDto> failedResults =
                await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(services, CancellationToken.None);
            Assert.False(Assert.Single(failedResults).Success);
        }
        Assert.True(state.IsPersistentLoginClearOwed(PrefillPlatform.Steam));

        gateway.HoldGetVersion = false;
        await daemon.AdoptRunningPersistentSessionAsync(CancellationToken.None).WaitAsync(TestTimeout);
        Assert.False(state.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
        Assert.Equal(1, client.LogoutCount);
    }

    [Fact]
    public async Task AOwedClearWhenClearingMarkFailsAfterSignOut_LeavesContainerAndAllowsStartAsync()
    {
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        ThrowingOwedSetterState state = ThrowingOwedSetterState.New(config);
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        (RecordingContainerGateway gateway, _, _) = SeedOwnedRunningPersistentContainer(state.Service, sessionId);
        string containerId = $"container-{sessionId}";
        state.SetOwedDirectly(PrefillPlatform.Steam, true);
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

        Assert.True(gateway.ContainsContainer(containerId));
        Assert.Equal(1, client.LogoutCount);
        DaemonSession started = await daemon.StartPersistentSessionAsync(
            PrefillPlatform.Steam, ScheduledPrefillConstants.DeriveSystemUserId()).WaitAsync(TestTimeout);
        Assert.NotNull(started);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AOwedClearWithInUseVolume_SwitchesSharedVolumeToScopedAndKeepsScopedMarkAsync(bool sharedVolume)
    {
        string stateRoot = NewTempRoot();
        StateService state = CreateStateService(stateRoot);
        ScheduledPrefillConfigDto config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        state.SetScheduledPrefillConfig(config);
        string installId = state.GetOrCreatePrefillInstallId();
        string scopedVolume = $"lancache-prefill-persistent-steam-{installId}";
        string targetVolume = sharedVolume ? SharedSteamLoginVolume : scopedVolume;
        state.SetPersistentPrefillVolume(PrefillPlatform.Steam, targetVolume);
        state.SetPersistentLoginClearOwed(PrefillPlatform.Steam, true);

        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        gateway.Volumes.Add(targetVolume);
        FakeContainer otherContainer = gateway.AddContainer(new FakeContainer
        {
            Id = "other-install-container",
            Name = SteamPersistentContainerName,
            Running = true,
            Labels =
            {
                ["lancache.prefill.persistent"] = "true",
                ["lancache.prefill.service"] = PrefillPlatform.Steam.ToString(),
                ["lancache.prefill.install"] = "otherinstall"
            },
            Mounts = [new MountPoint { Type = "volume", Name = targetVolume, Destination = "/app/Config" }]
        });
        gateway.OnRemoveVolume = () =>
        {
            if (gateway.Calls.LastOrDefault() == $"RemoveVolume:{targetVolume}")
            {
                throw new DockerApiException(HttpStatusCode.Conflict, "volume is in use");
            }
            return Task.CompletedTask;
        };

        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, config) with { StateService = state },
            gateway);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(gateway.ContainsContainer(otherContainer.Id));
        Assert.Contains(targetVolume, gateway.Volumes);
        if (sharedVolume)
        {
            Assert.Equal(scopedVolume, state.GetPersistentPrefillVolume(PrefillPlatform.Steam));
            Assert.False(state.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
        }
        else
        {
            Assert.Equal(scopedVolume, state.GetPersistentPrefillVolume(PrefillPlatform.Steam));
            Assert.True(state.IsPersistentLoginClearOwed(PrefillPlatform.Steam));
        }
    }

    [Fact]
    public async Task AClearStoredLoginsCutOffBesideAWipeThatEndedFirst_IsFinishedByTheNextStartAsync()
    {
        string stateRoot = NewTempRoot();
        StateService firstState = CreateStateService(stateRoot);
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
        var services = new SingleDaemonServiceProvider(first);
        Task<List<ClearPersistentLoginServiceResultDto>> clearTask =
            PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(services, CancellationToken.None);
        await logoutStarted.Task.WaitAsync(TestTimeout);

        // A wipe runs alongside the cut-off clear and settles first while the clear is still hanging.
        List<PrefillDaemonServiceBase> wipeOrder = PrefillDaemonServiceBase.OrderPersistentLoginClear(services);
        PrefillDaemonServiceBase.SettlePersistentLoginClear(wipeOrder, clearStarted: true);
        Assert.True(CreateStateService(stateRoot).IsPersistentLoginClearOwed(PrefillPlatform.Steam));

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
        StateService secondState = CreateStateService(stateRoot);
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
}
