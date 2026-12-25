using System.Net;
using System.Reflection;
using System.Text.Json;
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
using static LancacheManager.Tests.DaemonClientConnectionLifecycleTests;

namespace LancacheManager.Tests;

/// <summary>
/// What surrounds a container that stopped, could not be recorded, could not be created or signs in slowly: a short
/// stop and a silent Docker change nothing, a container started again in Docker is used again, and a failed Start
/// leaves nothing behind.
/// </summary>
public sealed partial class PrefillContainerOrchestrationTests
{
    [Fact]
    public async Task AnAlwaysOnContainerThatStoppedForAMomentKeepsRunningAsync()
    {
        using StoppableContainer steam = await StartStoppableContainerAsync();

        // Each stop is read once before the container runs again, so the two reads are not in a row.
        for (int stop = 0; stop < 2; stop++)
        {
            steam.SetRunning(false);
            await steam.ReadAsync();
            Assert.Equal(DaemonSessionStatus.Active, steam.Session.Status);
            steam.SetRunning(true);
            await steam.ReadAsync();
        }

        Assert.Equal(DaemonSessionStatus.Active, steam.Session.Status);
        Assert.False(steam.Session.Recovering);
    }

    [Fact]
    public async Task ADockerThatDoesNotAnswerLeavesTheAlwaysOnContainerRunningAsync()
    {
        using StoppableContainer steam = await StartStoppableContainerAsync();
        steam.SetRunning(false);
        steam.Gateway.HoldInspectContainer = true;

        for (int read = 0; read < 4; read++) await steam.ReadAsync();

        Assert.Equal(DaemonSessionStatus.Active, steam.Session.Status);
    }

    [Fact]
    public async Task AStoppedContainerStartedAgainInDockerDownloadsAgainAsync()
    {
        using StoppableContainer steam = await StartStoppableContainerAsync();
        steam.SetRunning(false);
        await steam.ReadAsync();
        await steam.ReadAsync();
        Assert.Equal(DaemonSessionStatus.Failed, steam.Session.Status);
        Assert.False(await steam.ListedAsActiveAsync(), "the stopped container is still reported as running");

        steam.SetRunning(true);
        // Only the minute sweep reads a failed session.
        await steam.Daemon.ProcessSessionExpiryAsync(DateTime.UtcNow.AddMinutes(1)).WaitAsync(TestTimeout);

        Assert.Equal(DaemonSessionStatus.Active, steam.Session.Status);
        Assert.True(await steam.ListedAsActiveAsync(), "the container that runs again is not reported as running");
        await steam.Daemon.PrefillAsync(steam.Session.Id, appIds: ["10"]).WaitAsync(TestTimeout);
    }

    // The automatic sign-in after a lost Steam connection ends when it meets the failed session.
    [Fact]
    public async Task ASignedOutContainerStartedAgainInDockerTriesItsSavedLoginAgainAsync()
    {
        using StoppableContainer steam = await StartStoppableContainerAsync();
        steam.Session.AuthState = DaemonAuthState.NotAuthenticated;
        steam.SetRunning(false);
        await steam.ReadAsync();
        await steam.ReadAsync();
        steam.Session.SignInAgainAfterDrop = Task.CompletedTask;

        steam.SetRunning(true);
        steam.Socket.Status = SteamStatus(steam.Socket.InstanceId, signedIn: false);
        await steam.ReadAsync();

        Assert.Equal(DaemonSessionStatus.Active, steam.Session.Status);
        Assert.False(steam.Session.SignInAgainAfterDrop?.IsCompleted, "no new sign-in waits for the container that is back");
        steam.Session.SignInAgainCancel!.Cancel();
    }

    [Fact]
    public async Task ASignInOpenWhileItsContainerStopsEndsFailedAsync()
    {
        using StoppableContainer steam = await StartStoppableContainerAsync();
        UseOperationTracker(steam.Daemon);
        steam.Session.AuthState = DaemonAuthState.LoggingIn;
        steam.Session.LoginOperationId = Guid.NewGuid();
        steam.SetRunning(false);

        await steam.ReadAsync();
        Assert.NotNull(steam.Session.LoginOperationId);
        await steam.ReadAsync();

        Assert.Null(steam.Session.LoginOperationId);
        Assert.Equal(OperationStatus.Failed, steam.Session.LastLoginEnding?.Status);
        Assert.NotNull(steam.Session.LastLoginFailure);
    }

    [Fact]
    public async Task AStartReplacesTheContainerThatStoppedByItselfAsync()
    {
        using StoppableContainer steam = await StartStoppableContainerAsync();
        steam.SetRunning(false);
        await steam.ReadAsync();
        await steam.ReadAsync();
        steam.SetOnline();

        DaemonSession started = await steam.Daemon
            .CreateSessionAsync(steam.Session.UserId, isPersistent: true).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.NotEqual(steam.Session.Id, started.Id);
        Assert.Equal(DaemonSessionStatus.Active, started.Status);
        Assert.Equal(1, steam.Gateway.ContainerCount);
        Assert.Equal(started.Id, Assert.Single(SessionsOf(steam.Daemon)).Key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStartTheDatabaseDidNotRecordLeavesNothingBehindAsync(bool persistent)
    {
        (_, IDbContextFactory<AppDbContext> working) = NewDatabase();
        var database = new SwitchableDbContextFactory();
        database.Recover(working);
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        var signIn = new SignInBeforeFailedWrite();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true)), gateway,
            () =>
            {
                database.Recover(signIn);
                return DispatchProxy.Create<IDaemonClient, RunClient>();
            });
        UseOperationTracker(daemon);
        signIn.Sessions = () => SessionsOf(daemon).Values;
        Guid owner = persistent ? ScheduledPrefillConstants.DeriveSystemUserId() : Guid.NewGuid();

        Assert.NotNull(await Record.ExceptionAsync(
            () => daemon.CreateSessionAsync(owner, isPersistent: persistent).WaitAsync(TimeSpan.FromSeconds(30))));

        Assert.NotNull(signIn.Session);
        Assert.Empty(SessionsOf(daemon));
        Assert.Equal(0, gateway.ContainerCount);
        Assert.Null(signIn.Session.LoginOperationId);
        Assert.Equal("common.notifications.warnings.signInSessionEnded", signIn.Session.LastLoginEnding?.StageKey);
    }

    // A proxy in front of Docker can answer an error while Docker goes on creating the container.
    [Fact]
    public async Task AnErrorAnswerForAContainerDockerMadeLeavesNoContainerBehindAsync()
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        Guid guest = await SeedGuestAsync(database);
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.FullPersistence, steamEnabled: true)), gateway);
        gateway.FailCreatedContainer(new DockerApiException(HttpStatusCode.GatewayTimeout, "upstream timed out"));
        Task<DaemonSession> StartAsync()
            => daemon.CreateSessionAsync(guest, sessionType: SessionType.Guest).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.NotNull(await Record.ExceptionAsync(StartAsync));
        Assert.Equal(1, gateway.CountOf("Create:"));
        Assert.Equal(0, gateway.ContainerCount);

        await StartAsync();
        Assert.Equal(1, gateway.ContainerCount);
    }

    // A Steam daemon with a saved login asks no question, and its own limits for the connection, the log-on and the
    // license list add up to 105 seconds. The wait runs on the system timer, so each case takes its 41 seconds.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoredSteamLoginThatSignsInAfterFortyOneSecondsEndsSignedInAsync(bool startedByAPerson)
    {
        bool signedIn = false;
        bool canceled = false;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var socket = new ScriptedDaemon(type =>
        {
            if (type == "login") received.TrySetResult();
            if (type == "cancel-login") canceled = true;
            return type == "status"
                ? new Reply(true, Result: JsonSerializer.SerializeToElement(new { isLoggedIn = signedIn, isInitialized = signedIn }))
                : new Reply(true);
        });
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.FullPersistence, steamEnabled: true)),
            new RecordingContainerGateway());
        UseOperationTracker(daemon);
        DaemonSession session = InjectedPersistentSession(daemon, socket.Client);
        await sessionService.CreateSessionAsync(
            session.Id, session.UserId, "container-a", SteamPersistentContainerName, session.ExpiresAt, DateTime.UtcNow);
        DaemonTestMethods.ApplyStatusPushes(daemon, session);

        Task login = startedByAPerson
            ? daemon.StartPersistentLoginAsync(
                session.Id, TimeSpan.FromSeconds(30), () => { }, Guid.NewGuid(), Guid.NewGuid())
            : daemon.SignInWithSavedLoginAsync(session);
        await received.Task.WaitAsync(TestTimeout);
        await Task.Delay(TimeSpan.FromSeconds(41));
        if (!canceled)
        {
            signedIn = true;
            ((DaemonClientBase)socket.Client).ProcessMessage(
                """{"type":"auth-state","data":{"state":"logged-in","message":"Authenticated and ready for commands"}}""");
        }
        await Record.ExceptionAsync(() => login.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.False(canceled, "the app canceled the sign-in while Steam was still working on it");
        Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);
        Assert.Null(session.LastLoginFailureKey);
    }

    private async Task<StoppableContainer> StartStoppableContainerAsync()
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        IDaemonClient client = DispatchProxy.Create<IDaemonClient, RunClient>();
        var socket = (RunClient)(object)client;
        DaemonDeps deps = MakeDeps(database, sessionService, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true));
        var daemon = new TestSteamDaemon(deps, gateway, () => client);
        var activity = new ActivityRegistry(
            FakeInterface<ISignalRNotificationService>(), NullLogger<ActivityRegistry>.Instance);
        typeof(PrefillDaemonServiceBase)
            .GetField("_activityRegistry", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(daemon, activity);
        DaemonSession session = InjectedPersistentSession(daemon, client);
        session.AuthState = DaemonAuthState.Authenticated;
        session.Capabilities = RunClient.Capabilities(socket.InstanceId);
        session.ContainerId = "container-a";
        FakeContainer container = gateway.AddContainer(
            new FakeContainer { Id = session.ContainerId, Name = SteamPersistentContainerName, Running = true });
        await sessionService.CreateSessionAsync(
            session.Id, session.UserId, session.ContainerId, SteamPersistentContainerName, session.ExpiresAt, DateTime.UtcNow);
        await daemon.ReportPlatformActivityAsync();
        return new StoppableContainer(daemon, session, gateway, container, socket, activity, deps);
    }

    /// <summary>An idle always-on Steam container that a test stops and starts as Docker would.</summary>
    private sealed record StoppableContainer(
        TestSteamDaemon Daemon, DaemonSession Session, RecordingContainerGateway Gateway, FakeContainer Container,
        RunClient Socket, ActivityRegistry Activity, DaemonDeps Deps) : IDisposable
    {
        public void SetRunning(bool running)
        {
            Container.Running = running;
            Socket.Offline = !running;
        }

        /// <summary>Lets the next container's daemon answer while this one stays stopped.</summary>
        public void SetOnline() => Socket.Offline = false;

        public Task ReadAsync() => Daemon.RefreshRunsAsync(Session.Id).WaitAsync(TestTimeout);

        public async Task<bool> ListedAsActiveAsync()
            => (await Activity.GetSnapshotAsync()).Activities.Any(
                item => item is { Domain: ActivityDomains.PersistentContainer, Aspect: ActivityAspects.Running });

        public void Dispose() => Daemon.Dispose();
    }

    /// <summary>
    /// A database that refuses every write. A person presses Log in on the listed session just before its row is written.
    /// </summary>
    private sealed class SignInBeforeFailedWrite : IDbContextFactory<AppDbContext>
    {
        public Func<IEnumerable<DaemonSession>> Sessions { get; set; } = () => [];
        public DaemonSession? Session { get; private set; }

        public AppDbContext CreateDbContext()
        {
            if (Session is null && Sessions().FirstOrDefault() is { } listed)
            {
                Session = listed;
                listed.LoginOperationId = Guid.NewGuid();
            }
            throw new InvalidOperationException("context creation failed");
        }
    }
}
