using System.Net;
using System.Reflection;
using System.Text.Json;
using Docker.DotNet;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.DaemonClientConnectionLifecycleTests;

namespace LancacheManager.Tests;

/// <summary>
/// A prefill container that ended, could not be recorded, could not be created or signs in slowly leaves the person a
/// way on: the next Start gives a working container, and a slow saved sign-in ends signed in.
/// </summary>
public sealed partial class PrefillContainerOrchestrationTests
{
    // The container's exit, the lost connection and the minute sweep can come in any order: the drop can reach the app
    // while Docker still lists the container as running.
    [Theory]
    [InlineData("exit", "drop", "sweep")]
    [InlineData("exit", "sweep", "drop")]
    [InlineData("drop", "exit", "sweep")]
    [InlineData("drop", "sweep", "exit")]
    [InlineData("sweep", "exit", "drop")]
    [InlineData("sweep", "drop", "exit")]
    public async Task AnAlwaysOnContainerThatStoppedByItselfIsNotListedAsRunningAsync(params string[] steps)
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        IDaemonClient client = DispatchProxy.Create<IDaemonClient, RunClient>();
        var socket = (RunClient)(object)client;
        DaemonDeps deps = MakeDeps(database, sessionService, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true));
        using var daemon = new TestSteamDaemon(deps, gateway, () => client);
        DaemonSession session = InjectedPersistentSession(daemon, client);
        session.AuthState = DaemonAuthState.Authenticated;
        session.Capabilities = RunClient.Capabilities(socket.InstanceId);
        session.ContainerId = "container-a";
        var container = new FakeContainer { Id = session.ContainerId, Name = SteamPersistentContainerName, Running = true };
        gateway.AddContainer(container);
        await sessionService.CreateSessionAsync(
            session.Id, session.UserId, session.ContainerId, SteamPersistentContainerName, session.ExpiresAt, DateTime.UtcNow);
        DateTime sweepAt = DateTime.UtcNow;
        Task SweepAsync() => daemon.ProcessSessionExpiryAsync(sweepAt = sweepAt.AddMinutes(1)).WaitAsync(TestTimeout);
        var controller = new PersistentPrefillController(
            new SingleDaemonServiceProvider(daemon), deps.StateService, deps.CacheService,
            NullLogger<PersistentPrefillController>.Instance);
        async Task<List<PersistentPrefillSessionDto>> ListAsync()
        {
            ActionResult<List<PersistentPrefillSessionDto>> answer =
                await controller.ListAsync(CancellationToken.None).WaitAsync(TestTimeout);
            return Assert.IsType<List<PersistentPrefillSessionDto>>(Assert.IsType<OkObjectResult>(answer.Result).Value);
        }
        Assert.True(Assert.Single(await ListAsync()).IsRunning, "the container was not running before it stopped");

        foreach (string step in steps)
        {
            switch (step)
            {
                case "exit":
                    container.Running = false;
                    socket.Offline = true;
                    break;
                case "drop":
                    socket.Offline = true;
                    await DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "OnDisconnectedAsync", session, client);
                    break;
                default:
                    await SweepAsync();
                    break;
            }
        }
        for (int minute = 0; minute < 5; minute++)
            await SweepAsync();

        Assert.False((await ListAsync()).Any(listed => listed.IsRunning),
            "the always-on container stopped by itself minutes ago and the list still reads it as running, so its card "
            + "offers only Stop and each scheduled prefill is skipped as busy");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStartAfterOneTheDatabaseDidNotRecordOpensASessionThatDownloadsAsync(bool persistent)
    {
        await using TestDatabase store = await TestDatabase.CreateAsync();
        var database = new SwitchableDbContextFactory();
        database.Recover(store.Factory);
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        bool databaseStops = true;
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true)), gateway,
            () =>
            {
                // The container runs and the app is about to connect to it when the database stops answering.
                if (databaseStops) database.Fail();
                return DispatchProxy.Create<IDaemonClient, RunClient>();
            });
        Guid owner = persistent ? ScheduledPrefillConstants.DeriveSystemUserId() : Guid.NewGuid();
        Task<DaemonSession> StartAsync()
            => daemon.CreateSessionAsync(owner, isPersistent: persistent).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.NotNull(await Record.ExceptionAsync(StartAsync));
        Assert.Equal(1, gateway.CountOf("Create:"));
        databaseStops = false;
        database.Recover(store.Factory);

        DaemonSession session = await StartAsync();
        session.AuthState = DaemonAuthState.Authenticated;
        Exception? refusal = await Record.ExceptionAsync(
            () => daemon.PrefillAsync(session.Id, appIds: ["10"]).WaitAsync(TestTimeout));

        Assert.True(refusal is null,
            $"the Start after the failed one opened a session whose download fails with {refusal?.GetBaseException().Message}");
        Assert.Equal(1, gateway.ContainerCount);
    }

    // Docker answers a create with an error, does not answer it, or loses the connection. A create without an answer may
    // still finish, so its guest waits two minutes; three have passed here.
    [Theory]
    [InlineData("refused")]
    [InlineData("no answer")]
    [InlineData("connection lost")]
    public async Task AGuestWhoseContainerWasNeverMadeCanStartAgainAsync(string failure)
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        Guid guest = await SeedGuestAsync(database);
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.FullPersistence, steamEnabled: true), cacheStatusClock: clock),
            gateway);
        gateway.FailNextCreateContainer(failure switch
        {
            "refused" => new DockerApiException(HttpStatusCode.InternalServerError, "no space left on device"),
            "no answer" => RecordingContainerGateway.NoAnswer(),
            _ => new HttpRequestException("The connection to Docker was closed.")
        });
        Task<DaemonSession> StartAsync()
            => daemon.CreateSessionAsync(guest, sessionType: SessionType.Guest).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.NotNull(await Record.ExceptionAsync(StartAsync));
        Assert.Equal(1, gateway.CountOf("Create:"));
        Assert.Equal(0, gateway.ContainerCount);
        if (failure != "refused") clock.Advance(TimeSpan.FromMinutes(3));

        Exception? refusal = await Record.ExceptionAsync(StartAsync);

        Assert.True(refusal is null,
            $"Docker works again and made no container for the failed Start, but the guest's next Start is refused: {refusal?.Message}");
        Assert.Equal(1, gateway.ContainerCount);
    }

    // A Steam daemon answers a sent login only after the whole sign-in, and its own limits for the connection, the log-on
    // and the license list add up to more than 30 seconds. The reply limit runs on the system timer, so the slow case
    // takes its 31 seconds.
    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    public async Task ASavedSteamLogInThatTakesLongerThanThirtySecondsEndsSignedInAsync(int secondsToSignIn)
    {
        using var saved = new IntegrationFixture();
        saved.Seed();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var signInEnds = new ManualResetEventSlim();
        bool signedIn = false;
        using var socket = new ScriptedDaemon(type =>
        {
            switch (type)
            {
                case "get-auto-login-challenge":
                    return new Reply(true, Result: DaemonCodedSignInRefusalTests.SavedLoginChallenge());
                case "provide-auto-login":
                    received.TrySetResult();
                    signedIn = signInEnds.Wait(TimeSpan.FromSeconds(60));
                    return new Reply(signedIn);
                case "status":
                    return new Reply(true,
                        Result: JsonSerializer.SerializeToElement(new { isLoggedIn = signedIn, isInitialized = signedIn }));
                default:
                    return new Reply(true);
            }
        });
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        DaemonDeps deps = MakeDeps(database, sessionService, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true));
        using var daemon = new SteamDaemonService(
            NullLogger<SteamDaemonService>.Instance, deps.Notifications, deps.Configuration, deps.PathResolver,
            deps.StateService, deps.SessionService, deps.CacheService, deps.NetworkOptions, deps.Locator,
            new SingleContainerGatewayFactory(new RecordingContainerGateway()), authStorage: saved.Storage);
        UseOperationTracker(daemon);
        var session = new DaemonSession
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            UserId = ScheduledPrefillConstants.DeriveSystemUserId(),
            Status = DaemonSessionStatus.Active,
            IsPersistent = true,
            AuthState = DaemonAuthState.NotAuthenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(30),
            Client = socket.Client
        };
        SessionsOf(daemon)[session.Id] = session;
        await sessionService.CreateSessionAsync(
            session.Id, session.UserId, "container-a", SteamPersistentContainerName, session.ExpiresAt, DateTime.UtcNow);
        IntegrationLease lease = await daemon.AcquireIntegrationLoginAsync(saved.Owner);

        Task login = daemon.ReusePersistentIntegrationLoginAsync(
            session.Id, saved.Owner.AccountId, () => { }, Guid.NewGuid(), lease, Guid.NewGuid());
        await received.Task.WaitAsync(TestTimeout);
        // Task.WhenAny takes no token; it ends early when the app gives up on the sign-in.
        await Task.WhenAny(login, Task.Delay(TimeSpan.FromSeconds(secondsToSignIn)));
        signInEnds.Set();
        await Record.ExceptionAsync(() => login.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(session.AuthState == DaemonAuthState.Authenticated,
            $"Steam finished the saved sign-in after {secondsToSignIn} s, but the container reads {session.AuthState} with "
            + $"the reason {session.LastLoginFailureKey}");
        Assert.Null(session.LastLoginFailureKey);
    }
}
