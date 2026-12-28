using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    [Fact]
    public async Task PersistentContainerImageServicePullsNeverStartedPlatformWithoutContainerWorkAsync()
    {
        var (_, database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, true)),
            gateway);
        using var services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(daemon)
            .BuildServiceProvider();
        var service = new PersistentContainerImageService(
            NullLogger<PersistentContainerImageService>.Instance,
            new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>());

        await service.RunOnceAsync(CancellationToken.None);
        await service.RunOnceAsync(CancellationToken.None);

        Assert.Single(gateway.ImagePulls);
        Assert.Equal(0, gateway.DestructiveCallCount);
        Assert.Equal(0, gateway.CountOf("Create:"));
    }

    [Fact]
    public async Task PersistentContainerImageServicePullsAllFiveServicesWithoutPersistentContainersAsync()
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        DaemonDeps deps = MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, false));
        var gateways = new Dictionary<PrefillPlatform, RecordingContainerGateway>();
        var daemons = new Dictionary<PrefillPlatform, PrefillDaemonServiceBase>();
        try
        {
            foreach (PrefillPlatform platform in Enum.GetValues<PrefillPlatform>())
            {
                var gateway = new RecordingContainerGateway();
                gateways[platform] = gateway;
                daemons[platform] = BuildDaemon(platform, deps, gateway);
            }

            using var services = new ServiceCollection()
                .AddSingleton((SteamDaemonService)daemons[PrefillPlatform.Steam])
                .AddSingleton((EpicPrefillDaemonService)daemons[PrefillPlatform.Epic])
                .AddSingleton((XboxPrefillDaemonService)daemons[PrefillPlatform.Xbox])
                .AddSingleton((BattleNetDaemonService)daemons[PrefillPlatform.BattleNet])
                .AddSingleton((RiotDaemonService)daemons[PrefillPlatform.Riot])
                .BuildServiceProvider();
            var service = new PersistentContainerImageService(
                NullLogger<PersistentContainerImageService>.Instance,
                new ConfigurationBuilder().Build(),
                services.GetRequiredService<IServiceScopeFactory>());

            await service.RunOnceAsync(CancellationToken.None);

            foreach (PrefillPlatform platform in Enum.GetValues<PrefillPlatform>())
            {
                Assert.Single(gateways[platform].ImagePulls);
                Assert.Equal(0, gateways[platform].CountOf("Create:"));
                Assert.Equal(0, gateways[platform].DestructiveCallCount);

                Guid guestId = await SeedGuestAsync(database);
                await daemons[platform].CreateSessionAsync(guestId, sessionType: SessionType.Guest);
                Assert.Single(gateways[platform].ImagePulls);
            }
        }
        finally
        {
            foreach (PrefillDaemonServiceBase daemon in daemons.Values)
            {
                daemon.Dispose();
            }
        }
    }

    [Fact]
    public async Task ImagePublishedAfterStartIsPulledAfterIntervalWithoutPersistentContainerAsync()
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, false), cacheStatusClock: clock),
            gateway);
        using var services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(daemon)
            .BuildServiceProvider();
        var service = new PersistentContainerImageService(
            NullLogger<PersistentContainerImageService>.Instance,
            new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>());

        await service.RunOnceAsync(CancellationToken.None);
        Assert.Single(gateway.ImagePulls);

        clock.Advance(TimeSpan.FromMinutes(4));
        await service.RunOnceAsync(CancellationToken.None);
        Assert.Single(gateway.ImagePulls);

        clock.Advance(TimeSpan.FromMinutes(1));
        await service.RunOnceAsync(CancellationToken.None);
        Assert.Equal(2, gateway.ImagePulls.Count);
        Assert.Equal(0, gateway.CountOf("Create:"));
    }

    [Fact]
    public async Task FailedImagePullWithoutPersistentContainerWaitsIntervalBeforeRetryAsync()
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway { ImageExists = false };
        for (int attempt = 0; attempt < 6; attempt++)
        {
            gateway.ImagePullFailures.Enqueue(new IOException("registry unreachable"));
        }
        var log = new global::LancacheManager.Tests.CapturingLogger<SteamDaemonService>();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, false), cacheStatusClock: clock),
            gateway,
            logger: log);
        using var services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(daemon)
            .BuildServiceProvider();
        var service = new PersistentContainerImageService(
            NullLogger<PersistentContainerImageService>.Instance,
            new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>());

        await service.RunOnceAsync(CancellationToken.None);
        Assert.Equal(3, gateway.ImagePulls.Count);
        int warningsAfterFirstPass = log.Entries.Count(entry => entry.Level == LogLevel.Warning);
        Assert.Equal(1, warningsAfterFirstPass);

        for (int minute = 0; minute < 4; minute++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await service.RunOnceAsync(CancellationToken.None);
        }
        Assert.Equal(3, gateway.ImagePulls.Count);
        Assert.Equal(warningsAfterFirstPass, log.Entries.Count(entry => entry.Level == LogLevel.Warning));

        clock.Advance(TimeSpan.FromMinutes(1));
        await service.RunOnceAsync(CancellationToken.None);
        Assert.Equal(6, gateway.ImagePulls.Count);
    }

    [Fact]
    public async Task StartDuringAnotherServicesImagePullChecksItsOwnAndSameServiceJoinsAsync()
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        DaemonDeps deps = MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, false));
        var steamGateway = new RecordingContainerGateway { ImageExists = false, HoldImagePull = true };
        steamGateway.OnImagePull = () => steamGateway.ImageExists = true;
        var epicGateway = new RecordingContainerGateway { ImageExists = false };
        epicGateway.OnImagePull = () => epicGateway.ImageExists = true;
        using var steam = new TestSteamDaemon(deps, steamGateway);
        using PrefillDaemonServiceBase epic = BuildDaemon(PrefillPlatform.Epic, deps, epicGateway);
        using var services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(steam)
            .AddSingleton((EpicPrefillDaemonService)epic)
            .BuildServiceProvider();
        var service = new PersistentContainerImageService(
            NullLogger<PersistentContainerImageService>.Instance,
            new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>());

        Task pass = service.RunOnceAsync(CancellationToken.None);
        await steamGateway.ImagePullEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await PullAsync(epic, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(epicGateway.ImagePulls);

        Task joinedSteamStart = PullAsync(steam, CancellationToken.None);
        Assert.False(joinedSteamStart.IsCompleted);
        Assert.Single(steamGateway.ImagePulls);

        steamGateway.ReleaseImagePull.SetResult();
        await Task.WhenAll(pass, joinedSteamStart).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(steamGateway.ImagePulls);
    }

    [Fact]
    public async Task PersistentContainerImageServicePullsRemotelyAtMostOnceWithinFiveMinutesAsync()
    {
        var (_, database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway { ResolvedImageId = "sha256:image-b" };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, true)),
            gateway);
        var session = InjectedPersistentSession(daemon, new FakeReconnectDaemonClient());
        session.ImageId = "sha256:image-b";
        using var services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(daemon)
            .BuildServiceProvider();
        var service = new PersistentContainerImageService(
            NullLogger<PersistentContainerImageService>.Instance,
            new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>());

        await service.RunOnceAsync(CancellationToken.None);
        await service.RunOnceAsync(CancellationToken.None);

        Assert.Single(gateway.ImagePulls);
        Assert.Equal(3, gateway.CountOf("InspectImage:"));
    }

    [Fact]
    public async Task ConfiguredImageChangePullsImmediatelyAsync()
    {
        var (_, database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway { ResolvedImageId = "sha256:image-b" };
        var dependencies = MakeDeps(
            database,
            sessions,
            Config(PersistenceMode.FullPersistence, true),
            image: "example/prefill:first");
        using var daemon = new TestSteamDaemon(dependencies, gateway);
        var session = InjectedPersistentSession(daemon, new FakeReconnectDaemonClient());
        session.ImageId = "sha256:image-b";
        using var services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(daemon)
            .BuildServiceProvider();
        var service = new PersistentContainerImageService(
            NullLogger<PersistentContainerImageService>.Instance,
            new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>());

        await service.RunOnceAsync(CancellationToken.None);
        dependencies.Configuration["Prefill:SteamDockerImage"] = "example/prefill:second";
        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal(2, gateway.ImagePulls.Count);
        Assert.Equal("example/prefill:first", gateway.ImagePulls[0].FromImage);
        Assert.Equal("example/prefill:second", gateway.ImagePulls[1].FromImage);
    }

    [Fact]
    public async Task EqualImageIdUpdatesReferenceBeforeThatReferenceMovesAsync()
    {
        var (_, database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var status = IdleStatus(Guid.NewGuid().ToString());
        var client = new FakeReconnectDaemonClient
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(status)
        };
        var gateway = new RecordingContainerGateway { ResolvedImageId = "sha256:image-a" };
        var dependencies = MakeDeps(
            database,
            sessions,
            Config(PersistenceMode.FullPersistence, true),
            image: "example/prefill:first");
        using var daemon = new TestSteamDaemon(dependencies, gateway);
        var session = InjectedPersistentSession(daemon, client);
        session.ContainerId = "container-a";
        session.ContainerName = SteamPersistentContainerName;
        session.ConfiguredImage = "example/prefill:first";
        session.ImageId = "sha256:image-a";
        session.EnvHasRequestCeiling = true;
        session.Capabilities = status;
        session.AuthState = DaemonAuthState.Authenticated;
        session.LoginSettled = true;
        gateway.AddContainer(new FakeContainer
        {
            Id = session.ContainerId,
            Name = session.ContainerName,
            Running = true,
            ImageId = session.ImageId,
            Env = { "PREFILL_MAX_REQUESTS=128" }
        });

        dependencies.Configuration["Prefill:SteamDockerImage"] = "example/prefill:second";
        await daemon.ReconcilePersistentImageAsync(CancellationToken.None);

        Assert.Equal("example/prefill:second", session.ConfiguredImage);
        Assert.Equal(0, gateway.DestructiveCallCount);

        gateway.ResolvedImageId = "sha256:image-b";
        await daemon.ReconcilePersistentImageAsync(CancellationToken.None);

        var successor = Assert.Single(SessionsOf(daemon).Values, current => current.IsPersistent);
        Assert.NotEqual(session.Id, successor.Id);
        Assert.Equal("example/prefill:second", successor.ConfiguredImage);
        Assert.Equal("sha256:image-b", successor.ImageId);
        Assert.Single(gateway.Removals, removal => removal.Id == "container-a");
    }

    [Fact]
    public async Task StartupReplacementFailureRetriesOnScheduledPassWithoutRestartAsync()
    {
        var (_, database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var oldSessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(17));
        var oldStatus = IdleStatus(Guid.NewGuid().ToString());
        var newStatus = IdleStatus(Guid.NewGuid().ToString());
        var clients = new Queue<IDaemonClient>(
        [
            new FakeReconnectDaemonClient { StatusHandler = _ => Task.FromResult<DaemonStatus?>(oldStatus) },
            new FakeReconnectDaemonClient { StatusHandler = _ => Task.FromResult<DaemonStatus?>(newStatus) }
        ]);
        var gateway = new RecordingContainerGateway { ResolvedImageId = "sha256:image-b" };
        gateway.FailNextCreateContainer(new InvalidOperationException("simulated startup create failure"));
        var oldContainer = RunningPersistentContainer(oldSessionId);
        oldContainer.ImageId = "sha256:image-a";
        gateway.AddContainer(oldContainer);
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, true)),
            gateway,
            () => clients.Dequeue());

        await daemon.StartAsync(CancellationToken.None);

        Assert.True(gateway.IsAvailable);
        Assert.True(daemon.HasPersistentImageWork);
        using var services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(daemon)
            .BuildServiceProvider();
        var service = new PersistentContainerImageService(
            NullLogger<PersistentContainerImageService>.Instance,
            new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>());

        await service.RunOnceAsync(CancellationToken.None);
        Assert.True(daemon.HasPersistentImageWork);
        await service.RunOnceAsync(CancellationToken.None);

        Assert.True(gateway.IsAvailable);
        var successor = Assert.Single(SessionsOf(daemon).Values, current => current.IsPersistent);
        Assert.Equal("sha256:image-b", successor.ImageId);
        Assert.Equal(2, gateway.CountOf($"Create:{ScopedSteamContainerName}"));
        Assert.Single(gateway.Removals, removal => removal.Id == oldContainer.Id);
    }

    [Fact]
    public async Task PlatformResolutionFailureDoesNotStopAnotherImageCheckAsync()
    {
        var (_, database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway { ResolvedImageId = "sha256:image-b" };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, true)),
            gateway);
        var session = InjectedPersistentSession(daemon, new FakeReconnectDaemonClient());
        session.ImageId = "sha256:image-b";
        using var services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(daemon)
            .AddSingleton<EpicPrefillDaemonService>(_ => throw new InvalidOperationException("simulated platform resolution failure"))
            .BuildServiceProvider();
        var service = new PersistentContainerImageService(
            NullLogger<PersistentContainerImageService>.Instance,
            new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>());

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Single(gateway.ImagePulls);
        Assert.Equal(2, gateway.CountOf("InspectImage:"));
    }

    [Theory]
    [InlineData(PersistenceMode.KillOnRestart)]
    [InlineData(PersistenceMode.KeepAcrossRestart)]
    [InlineData(PersistenceMode.FullPersistence)]
    public async Task StartAsync_FinishesWhileImagePullHangsAndAdoptsRunningContainerAsync(PersistenceMode mode)
    {
        (DbContextOptions<AppDbContext> options, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string runningSessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(17));
        string endedSessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(17));
        await sessions.MarkOrphanedAsync(endedSessionId);
        Guid endedRunId = await SeedOpenRunAsync(options, endedSessionId);
        var gateway = new RecordingContainerGateway { HoldImagePull = true };
        gateway.AddContainer(RunningPersistentContainer(runningSessionId));
        var client = new ScriptedLoginDaemonClient(alreadyLoggedIn: true);
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(mode, true)),
            gateway,
            () => client);

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, gateway.CountOf("DistributionDigest:"));
        Assert.Equal(0, gateway.CountOf("CreateImage"));
        Assert.Equal(runningSessionId, daemon.GetActivePersistentSession()?.Id);
        Assert.Equal("failed", (await GetRunRowAsync(options, endedRunId)).State);
        Assert.Equal(0, client.LogoutCount);

        gateway.HoldImagePull = false;
        using ServiceProvider services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(daemon)
            .BuildServiceProvider();
        var service = new PersistentContainerImageService(
            NullLogger<PersistentContainerImageService>.Instance,
            new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>());

        await service.RunOnceAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, gateway.CountOf("CreateImage"));
        Assert.Equal(runningSessionId, daemon.GetActivePersistentSession()?.Id);
        Assert.Equal(0, client.LogoutCount);
    }

    [Fact]
    public async Task StartAsync_FullPersistenceWithMissingImageClosesRunsAndRecreatesAfterDownloadAsync()
    {
        (DbContextOptions<AppDbContext> options, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string deadSessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(17));
        Guid openRunId = await SeedOpenRunAsync(options, deadSessionId);
        var gateway = new RecordingContainerGateway { ImageExists = false, HoldImagePull = true };
        FakeContainer dead = gateway.AddContainer(StoppedPersistentContainer(deadSessionId));
        gateway.FailNextRemoveContainer(new IOException("simulated cleanup remove failure"));
        var client = new ScriptedLoginDaemonClient();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, true)),
            gateway,
            () => client);

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, gateway.CountOf("DistributionDigest:"));
        Assert.Equal(0, gateway.CountOf("CreateImage"));
        Assert.Equal(1, gateway.CountOf("Remove:"));
        Assert.True(gateway.ContainsContainer(dead.Id));
        Assert.Null(daemon.GetActivePersistentSession());
        Assert.Equal("failed", (await GetRunRowAsync(options, openRunId)).State);

        gateway.HoldImagePull = false;
        gateway.OnImagePull = () => gateway.ImageExists = true;
        using ServiceProvider services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(daemon)
            .BuildServiceProvider();
        var service = new PersistentContainerImageService(
            NullLogger<PersistentContainerImageService>.Instance,
            new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>());

        await service.RunOnceAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        if (daemon.LastHeadlessSelfAuthAttempt is { } attempt)
        {
            await attempt.WaitAsync(TimeSpan.FromSeconds(10));
        }

        DaemonSession? recreated = daemon.GetActivePersistentSession();
        Assert.NotNull(recreated);
        Assert.NotEqual(deadSessionId, recreated.Id);
        Assert.Equal(1, gateway.CountOf($"Create:{ScopedSteamContainerName}"));
        Assert.Equal(0, gateway.CountOf("RemoveVolume:"));
        Assert.Equal(0, client.LogoutCount);
        Assert.Equal(1, client.StartLoginCallCount);
        Assert.Equal(DaemonAuthState.Authenticated, recreated.AuthState);
    }

    [Fact]
    public async Task BackgroundDownloadThenCreateFailureKeepsEverythingAndNextPassCreatesAsync()
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        await SeedPriorPersistentRowAsync(sessions, PrefillSessionStatus.Orphaned, DateTime.UtcNow.AddDays(17));
        var gateway = new RecordingContainerGateway { ImageExists = false };
        for (int attempt = 0; attempt < 3; attempt++)
        {
            gateway.ImagePullFailures.Enqueue(new IOException("registry unavailable"));
        }
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, true)),
            gateway,
            () => new ScriptedLoginDaemonClient(alreadyLoggedIn: true));
        using ServiceProvider services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(daemon)
            .BuildServiceProvider();
        var service = new PersistentContainerImageService(
            NullLogger<PersistentContainerImageService>.Instance,
            new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>());

        await daemon.StartAsync(CancellationToken.None);
        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal(3, gateway.ImagePulls.Count);
        Assert.Equal(0, gateway.DestructiveCallCount);
        Assert.Equal(0, gateway.CountOf("RemoveVolume:"));
        Assert.Null(daemon.GetActivePersistentSession());
        Assert.True(daemon.HasPersistentImageWork);

        gateway.OnImagePull = () => gateway.ImageExists = true;
        gateway.FailNextCreateContainer(new IOException("simulated create failure"));
        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal(4, gateway.ImagePulls.Count);
        Assert.Equal(1, gateway.CountOf($"Create:{ScopedSteamContainerName}"));
        Assert.Equal(0, gateway.DestructiveCallCount);
        Assert.Equal(0, gateway.CountOf("RemoveVolume:"));
        Assert.Null(daemon.GetActivePersistentSession());
        Assert.True(daemon.HasPersistentImageWork);

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal(2, gateway.CountOf($"Create:{ScopedSteamContainerName}"));
        Assert.Equal(0, gateway.DestructiveCallCount);
        Assert.Equal(0, gateway.CountOf("RemoveVolume:"));
        Assert.NotNull(daemon.GetActivePersistentSession());
    }

    [Fact]
    public async Task StartupCreateFailureWithLocalImageRetriesOnNextImagePassAsync()
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        await SeedPriorPersistentRowAsync(sessions, PrefillSessionStatus.Orphaned, DateTime.UtcNow.AddDays(17));
        var gateway = new RecordingContainerGateway { ImageExists = true };
        gateway.FailNextCreateContainer(new IOException("simulated startup create failure"));
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, true)),
            gateway,
            () => new ScriptedLoginDaemonClient(alreadyLoggedIn: true));
        using ServiceProvider services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(daemon)
            .BuildServiceProvider();
        var service = new PersistentContainerImageService(
            NullLogger<PersistentContainerImageService>.Instance,
            new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>());

        await daemon.StartAsync(CancellationToken.None);

        Assert.Equal(1, gateway.CountOf($"Create:{ScopedSteamContainerName}"));
        Assert.Equal(0, gateway.DestructiveCallCount);
        Assert.Equal(0, gateway.CountOf("RemoveVolume:"));
        Assert.Null(daemon.GetActivePersistentSession());
        Assert.True(daemon.HasPersistentImageWork);

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal(2, gateway.CountOf($"Create:{ScopedSteamContainerName}"));
        Assert.Equal(0, gateway.DestructiveCallCount);
        Assert.Equal(0, gateway.CountOf("RemoveVolume:"));
        Assert.NotNull(daemon.GetActivePersistentSession());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppingImageServiceEndsDownloadOrCreateAsync(bool duringCreate)
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        await SeedPriorPersistentRowAsync(sessions, PrefillSessionStatus.Orphaned, DateTime.UtcNow.AddDays(17));
        var gateway = new RecordingContainerGateway { ImageExists = false };
        if (duringCreate)
        {
            gateway.OnImagePull = () => gateway.ImageExists = true;
            gateway.HoldCreateUntilCanceled = true;
        }
        else
        {
            gateway.HoldImagePull = true;
        }
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, true)),
            gateway,
            () => new ScriptedLoginDaemonClient(alreadyLoggedIn: true));
        using ServiceProvider services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(daemon)
            .BuildServiceProvider();
        var service = new PersistentContainerImageService(
            NullLogger<PersistentContainerImageService>.Instance,
            new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>());
        Assert.True(service.DefaultRunOnStartup);

        await daemon.StartAsync(CancellationToken.None);
        using var stop = new CancellationTokenSource();
        Task run = service.RunOnceAsync(stop.Token);
        await (duringCreate ? gateway.CreateContainerEntered.Task : gateway.ImagePullEntered.Task)
            .WaitAsync(TimeSpan.FromSeconds(5));

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(daemon.HasPersistentImageWork);
        Assert.Null(daemon.GetActivePersistentSession());
        Assert.Equal(0, gateway.CountOf("RemoveVolume:"));
    }

    private static async Task<Guid> SeedOpenRunAsync(DbContextOptions<AppDbContext> options, string sessionId)
    {
        Guid runId = Guid.NewGuid();
        string instanceId = Guid.NewGuid().ToString();
        await using (AppDbContext context = new AppDbContext(options))
        {
            context.PrefillRuns.Add(new PrefillRun
            {
                Id = runId,
                SessionId = sessionId,
                DaemonInstanceId = instanceId,
                OptionsJson = "{}",
                State = "running",
                StartedAtUtc = DateTime.UtcNow.AddMinutes(-10),
                SnapshotJson = JsonSerializer.Serialize(new DaemonRunSnapshot
                {
                    OperationId = runId.ToString(),
                    DaemonInstanceId = instanceId,
                    State = "running"
                })
            });
            await context.SaveChangesAsync();
        }

        return runId;
    }
}
