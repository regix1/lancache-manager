using System.Reflection;
using Docker.DotNet;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateSession_WithHeldNetworkChecks_ReturnsBeforeChecksFinishAndSendsOneUpdateAsync(bool isPersistent)
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway
        {
            HoldExec = true,
            ExecFailure = RecordingContainerGateway.NoAnswer(),
            ExecSuccessesBeforeFailure = 100
        };
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, EventRecordingNotificationsProxy>();
        var recorder = (EventRecordingNotificationsProxy)(object)notifications;
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true), notifications: notifications),
            gateway);

        Guid userId = isPersistent ? ScheduledPrefillConstants.DeriveSystemUserId() : Guid.NewGuid();
        DaemonSession session = await daemon.CreateSessionAsync(
            userId,
            sessionType: isPersistent ? SessionType.Admin : SessionType.User,
            isPersistent: isPersistent).WaitAsync(LateDockerLimit);
        await gateway.ExecEntered.Task.WaitAsync(LateDockerLimit);

        Assert.Null(session.NetworkDiagnostics);
        Assert.Contains(SignalREvents.DaemonSessionCreated, recorder.EventNames);
        Assert.Empty(SessionDiagnosticUpdates(recorder, session.Id));

        gateway.HoldExec = false;
        gateway.ReleaseExec.SetResult();

        await WaitUntilAsync(() =>
            session.NetworkDiagnostics is not null && SessionDiagnosticUpdates(recorder, session.Id).Count == 1);

        DaemonSessionDto updated = Assert.Single(SessionDiagnosticUpdates(recorder, session.Id));
        Assert.NotNull(updated.NetworkDiagnostics);
        Assert.Equal(true, updated.NetworkDiagnostics.InternetConnectivity);
        Assert.Equal(2, updated.NetworkDiagnostics.DnsResults.Count);
        Assert.True(updated.NetworkDiagnostics.DnsFinished);
    }

    [Fact]
    public async Task CreateSession_SessionEndsDuringNetworkChecks_SendsNoUpdateAndLogsNoWarningAsync()
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway
        {
            HoldExec = true,
            ExecFailure = RecordingContainerGateway.NoAnswer(),
            ExecSuccessesBeforeFailure = 100
        };
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, EventRecordingNotificationsProxy>();
        var recorder = (EventRecordingNotificationsProxy)(object)notifications;
        var log = new CapturingLogger<SteamDaemonService>();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true), notifications: notifications),
            gateway,
            logger: log);

        DaemonSession session = await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        await gateway.ExecEntered.Task.WaitAsync(LateDockerLimit);

        int logEntriesBeforeEnd = log.Entries.Count;
        await daemon.TerminateSessionAsync(session.Id, "ended during checks").WaitAsync(LateDockerLimit);
        int updatesAfterEnd = SessionUpdates(recorder, session.Id).Count;

        gateway.HoldExec = false;
        gateway.ReleaseExec.SetResult();
        await Task.Delay(150);

        Assert.Null(session.NetworkDiagnostics);
        Assert.Equal(updatesAfterEnd, SessionUpdates(recorder, session.Id).Count);
        Assert.DoesNotContain(log.Entries.Skip(logEntriesBeforeEnd), entry =>
            entry.Level >= LogLevel.Warning
            && (entry.Message.Contains("TestContainerConnectivityAsync", StringComparison.Ordinal)
                || entry.Message.Contains("connectivity", StringComparison.OrdinalIgnoreCase)
                || entry.Message.Contains("network", StringComparison.OrdinalIgnoreCase)
                || entry.Message.Contains("DNS", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task CreateSession_TwoCreatesWithDifferentCacheAddresses_NetworkChecksKeepOwnAddressAndSourceAsync()
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway
        {
            HoldExec = true,
            ExecFailure = RecordingContainerGateway.NoAnswer(),
            ExecSuccessesBeforeFailure = 100
        };
        var locator = new SwitchableLocator(new LancacheServerLocation
        {
            CacheIps = ["10.0.0.10"],
            Source = "config"
        });
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, EventRecordingNotificationsProxy>();
        var recorder = (EventRecordingNotificationsProxy)(object)notifications;
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true), notifications: notifications)
                with { Locator = locator },
            gateway);

        DaemonSession first = await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        await gateway.ExecEntered.Task.WaitAsync(LateDockerLimit);

        locator.Current = new LancacheServerLocation
        {
            CacheIps = ["10.0.0.20"],
            Source = "detected"
        };
        gateway.HoldExec = false;
        DaemonSession second = await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        await WaitUntilAsync(() =>
            second.NetworkDiagnostics is not null && SessionDiagnosticUpdates(recorder, second.Id).Count == 1);

        gateway.ReleaseExec.SetResult();
        await WaitUntilAsync(() =>
            first.NetworkDiagnostics is not null && SessionDiagnosticUpdates(recorder, first.Id).Count == 1);

        Assert.Equal("10.0.0.10", first.NetworkDiagnostics!.LancacheIpInjected);
        Assert.Equal("config", first.NetworkDiagnostics.LancacheIpSource);
        Assert.Equal("10.0.0.20", second.NetworkDiagnostics!.LancacheIpInjected);
        Assert.Equal("detected", second.NetworkDiagnostics.LancacheIpSource);
        Assert.Equal("10.0.0.10", Assert.Single(SessionDiagnosticUpdates(recorder, first.Id)).NetworkDiagnostics!.LancacheIpInjected);
        Assert.Equal("10.0.0.20", Assert.Single(SessionDiagnosticUpdates(recorder, second.Id)).NetworkDiagnostics!.LancacheIpInjected);
    }

    [Fact]
    public async Task CreateSession_FailedNetworkCheckCommands_StillStoresResultAsync()
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, EventRecordingNotificationsProxy>();
        var recorder = (EventRecordingNotificationsProxy)(object)notifications;
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true), notifications: notifications),
            gateway);

        DaemonSession session = await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        await WaitUntilAsync(() =>
            session.NetworkDiagnostics is not null && SessionDiagnosticUpdates(recorder, session.Id).Count == 1);

        Assert.Equal(false, session.NetworkDiagnostics!.InternetConnectivity);
        Assert.False(string.IsNullOrWhiteSpace(session.NetworkDiagnostics.InternetConnectivityError));
    }

    [Fact]
    public async Task PersonalStart_WithHeldAlwaysOnCreateAndOwedWork_OpensAndKeepsItsContainerAsync()
    {
        EarlierRun run = await LeaveEarlierRunAsync(PersistenceMode.KeepAcrossRestart, alwaysOnRunning: false);
        using TestSteamDaemon daemon = run.Daemon;
        RecordingContainerGateway gateway = run.Gateway;
        BreakDocker(gateway, DockerUnreachable);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        RepairDocker(gateway);
        BreakDocker(gateway, FirstListRefused);

        gateway.HoldStartContainer = true;
        Task<DaemonSession> alwaysOn = daemon.CreateSessionAsync(
            ScheduledPrefillConstants.DeriveSystemUserId(),
            isPersistent: true);
        await gateway.StartContainerEntered.Task.WaitAsync(LateDockerLimit);
        gateway.HoldStartContainer = false;

        DaemonSession personal = await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        Assert.False(alwaysOn.IsCompleted);
        Assert.True(gateway.ContainsContainer(personal.ContainerId));

        gateway.ReleaseStartContainer.SetResult();
        await alwaysOn.WaitAsync(LateDockerLimit);
        await WaitUntilAsync(() => !gateway.ContainsContainer(run.PageContainer.Id));

        await AssertPageContainerCleanedAsync(run);
        Assert.True(gateway.ContainsContainer(personal.ContainerId));
        Assert.DoesNotContain(gateway.Removals, removal => removal.Id == personal.ContainerId);
    }

    [Theory]
    [InlineData(45678, true)]
    [InlineData(null, false)]
    public async Task PersonalStart_TcpOwedWork_WaitsOnlyWithFixedHostPortAsync(int? hostTcpPort, bool waitsForOwedWork)
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string pageId = Guid.NewGuid().ToString("N")[..16];
        await sessions.CreateSessionAsync(pageId, Guid.NewGuid(), $"container-{pageId}", $"steam-daemon-{pageId}",
            DateTime.UtcNow.AddHours(1), DateTime.UtcNow, PrefillPlatform.Steam.ToString());
        var gateway = new RecordingContainerGateway(available: false) { IsDockerDesktop = true };
        FakeContainer page = gateway.AddContainer(new FakeContainer
        {
            Id = $"container-{pageId}",
            Name = $"steam-daemon-{pageId}",
            Running = true,
            Labels = { ["lancache.prefill.install"] = TestInstallId }
        });
        var configValues = new Dictionary<string, string?>
        {
            ["Prefill:NetworkMode"] = "bridge"
        };
        if (hostTcpPort is { } port)
        {
            configValues["Prefill:HostTcpPort"] = port.ToString();
        }
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(configValues).Build();
        DaemonDeps deps = MakeDeps(database, sessions, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true)) with
        {
            NetworkOptions = new StaticOptionsMonitor<PrefillNetworkOptions>(new PrefillNetworkOptions
            {
                NetworkMode = "bridge",
                UseTcp = true
            }),
            Configuration = configuration
        };
        using var daemon = new TestSteamDaemon(deps, gateway);

        BreakDocker(gateway, DockerUnreachable);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        RepairDocker(gateway);
        (Task listing, TaskCompletionSource release) = HoldLists(gateway);

        Task<DaemonSession> personal = OpenOwnSessionAsync(daemon);
        await listing.WaitAsync(LateDockerLimit);

        if (waitsForOwedWork)
        {
            Assert.False(personal.IsCompleted);
            Assert.Equal(0, gateway.CountOf("Create:"));
            release.SetResult();
            DaemonSession opened = await personal.WaitAsync(LateDockerLimit);
            Assert.False(gateway.ContainsContainer(page.Id));
            Assert.True(gateway.ContainsContainer(opened.ContainerId));
        }
        else
        {
            DaemonSession opened = await personal.WaitAsync(LateDockerLimit);
            Assert.True(gateway.ContainsContainer(page.Id));
            release.SetResult();
            await WaitUntilAsync(() => !gateway.ContainsContainer(page.Id));
            Assert.True(gateway.ContainsContainer(opened.ContainerId));
            Assert.DoesNotContain(gateway.Removals, removal => removal.Id == opened.ContainerId);
        }
    }

    [Fact]
    public async Task AlwaysOnImagePullWithoutCachedImage_ThrowsStillDownloadingAt90SecondsAsync()
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway
        {
            ImageExists = false,
            HoldImagePull = true
        };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, true), cacheStatusClock: clock),
            gateway);
        Guid systemId = ScheduledPrefillConstants.DeriveSystemUserId();

        Task<DaemonSession> start = daemon.CreateSessionAsync(systemId, isPersistent: true);
        await gateway.ImagePullEntered.Task.WaitAsync(LateDockerLimit);
        await clock.WaitForActiveTimersAsync(1);

        clock.Advance(TimeSpan.FromSeconds(90));
        ServiceUnavailableException failure = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => start.WaitAsync(LateDockerLimit));

        Assert.Equal("errors.prefill.imageStillDownloading", failure.StageKey);
        Assert.NotNull(failure.Context);
        Assert.Equal("ghcr.io/regix1/steam-prefill-daemon:latest", failure.Context["image"]);

        gateway.ImageExists = true;
        gateway.ReleaseImagePull.SetResult();
        DaemonSession started = await daemon.CreateSessionAsync(systemId, isPersistent: true).WaitAsync(LateDockerLimit);
        Assert.Equal(gateway.ResolvedImageId, started.ImageId);
        Assert.Single(gateway.ImagePulls);
    }

    [Fact]
    public async Task PersonalImagePullWithoutCachedImage_ThrowsStillDownloadingAt10MinutesAsync()
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway
        {
            ImageExists = false,
            HoldImagePull = true
        };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, false), cacheStatusClock: clock),
            gateway);

        Task<DaemonSession> start = OpenOwnSessionAsync(daemon);
        await gateway.ImagePullEntered.Task.WaitAsync(LateDockerLimit);
        await clock.WaitForActiveTimersAsync(1);

        clock.Advance(TimeSpan.FromSeconds(90));
        await clock.WaitForActiveTimersAsync(1);
        Assert.False(start.IsCompleted);

        clock.Advance(TimeSpan.FromMinutes(8) + TimeSpan.FromSeconds(30));
        ServiceUnavailableException failure = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => start.WaitAsync(LateDockerLimit));

        Assert.Equal("errors.prefill.imageStillDownloading", failure.StageKey);
        Assert.NotNull(failure.Context);
        Assert.Equal("ghcr.io/regix1/steam-prefill-daemon:latest", failure.Context["image"]);

        gateway.ImageExists = true;
        gateway.ReleaseImagePull.SetResult();
        DaemonSession started = await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        Assert.Equal(gateway.ResolvedImageId, started.ImageId);
        Assert.Single(gateway.ImagePulls);
    }

    [Fact]
    public async Task AlwaysOnImageFallback_WaitingForStartLockWhenCheckFinishes_UsesNewImageAsync()
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway
        {
            ImageExists = true,
            ResolvedImageId = "sha256:image-old",
            HoldImagePull = true
        };
        var log = new CapturingLogger<SteamDaemonService>();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, true), cacheStatusClock: clock),
            gateway,
            logger: log);
        Guid systemId = ScheduledPrefillConstants.DeriveSystemUserId();

        Task backgroundCheck = daemon.ReconcilePersistentImageAsync(CancellationToken.None);
        await gateway.ImagePullEntered.Task.WaitAsync(LateDockerLimit);

        gateway.HoldCreateContainer = true;
        gateway.FailCreatedContainer(Refused());
        Task<DaemonSession> firstStart = daemon.CreateSessionAsync(systemId, isPersistent: true);
        await clock.WaitForActiveTimersAsync(1);
        clock.Advance(TimeSpan.FromSeconds(90));
        await gateway.CreateContainerEntered.Task.WaitAsync(LateDockerLimit);

        Task<DaemonSession> secondStart = daemon.CreateSessionAsync(systemId, isPersistent: true);
        await clock.WaitForActiveTimersAsync(1);
        clock.Advance(TimeSpan.FromSeconds(90));
        await WaitUntilAsync(() => log.Entries.Count(entry =>
            entry.Message.Contains("using cached version", StringComparison.Ordinal)) >= 2);

        gateway.ResolvedImageId = "sha256:image-new";
        gateway.ReleaseImagePull.SetResult();
        await backgroundCheck.WaitAsync(LateDockerLimit);

        gateway.HoldCreateContainer = false;
        gateway.ReleaseCreateContainer.SetResult();
        await Assert.ThrowsAsync<DockerApiException>(() => firstStart.WaitAsync(LateDockerLimit));
        DaemonSession started = await secondStart.WaitAsync(LateDockerLimit);

        Assert.Equal("sha256:image-new", started.ImageId);
        Assert.Equal(2, gateway.CreatedParameters.Count);
        Assert.Equal("sha256:image-old", gateway.CreatedParameters[0].Image);
        Assert.Equal("sha256:image-new", gateway.CreatedParameters[1].Image);
    }

    [Fact]
    public async Task PersonalCreate_StartStepReportsStartingContainerDuringContainerCreateAsync()
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway { HoldCreateContainer = true };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true)),
            gateway);
        Guid userId = Guid.NewGuid();
        SessionStart start = daemon.BeginStart(userId);
        try
        {
            Task<DaemonSession> create = daemon.CreateSessionAsync(userId, sessionType: SessionType.User);
            await gateway.CreateContainerEntered.Task.WaitAsync(LateDockerLimit);

            (SessionStartStep? step, long? _) = daemon.GetStart(userId);
            Assert.Equal(SessionStartStep.StartingContainer, step);

            gateway.ReleaseCreateContainer.SetResult();
            await create.WaitAsync(LateDockerLimit);
        }
        finally
        {
            daemon.EndStart(start);
        }
    }

    private static List<DaemonSessionDto> SessionUpdates(EventRecordingNotificationsProxy recorder, string sessionId) =>
        recorder.Arguments
            .Where(args => args is [string eventName, DaemonSessionDto update, ..]
                && eventName == SignalREvents.DaemonSessionUpdated
                && update.Id == sessionId)
            .Select(args => (DaemonSessionDto)args[1]!)
            .ToList();

    private static List<DaemonSessionDto> SessionDiagnosticUpdates(EventRecordingNotificationsProxy recorder, string sessionId) =>
        SessionUpdates(recorder, sessionId)
            .Where(update => update.NetworkDiagnostics is not null)
            .ToList();

    private sealed class SwitchableLocator(LancacheServerLocation initial) : ILancacheServerLocator
    {
        public LancacheServerLocation Current { get; set; } = initial;

        public Task<LancacheServerLocation> LocateAsync(CancellationToken cancellationToken) => Task.FromResult(Current);
        public Task<LancacheServerLocation> LocateAsync(bool includeHostSideCandidates, CancellationToken cancellationToken) => Task.FromResult(Current);
        public Task<string?> DetectDnsServerIpAsync(string mode, IReadOnlyList<string>? knownCacheIps, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<string?> DetectDnsContainerBridgeIpAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> DetectLanResolverIpsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> DetectHostDockerInternalIpsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<HeartbeatResult> ProbeHeartbeatAsync(string ip, CancellationToken cancellationToken)
            => Task.FromResult(new HeartbeatResult { Reachable = false, CacheIp = ip, Error = "test locator" });
    }
}
