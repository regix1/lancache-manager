using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A database error while a running persistent container is taken back says nothing about the container, so it keeps
/// running with its download and its login, and the next image check or Start takes it back.
/// </summary>
public sealed partial class PrefillContainerOrchestrationTests
{
    [Theory]
    [InlineData(PersistenceMode.KillOnRestart, true)]
    [InlineData(PersistenceMode.KillOnRestart, false)]
    [InlineData(PersistenceMode.KeepAcrossRestart, true)]
    [InlineData(PersistenceMode.KeepAcrossRestart, false)]
    [InlineData(PersistenceMode.FullPersistence, true)]
    [InlineData(PersistenceMode.FullPersistence, false)]
    public async Task StartAsync_ReadoptWriteRefused_KeepsTheContainerAndTheNextImageCheckTakesItBackAsync(
        PersistenceMode mode, bool pullAnswers)
    {
        await using ReadoptRefusal test = await ReadoptRefusal.CreateAsync(this, mode);
        PrefillSession before = (await GetRowAsync(test.Options, test.SessionId))!;
        Guid runId = await SeedOpenRunAsync(test.Sessions, test.SessionId);

        await test.Daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        AssertKept(test);
        Assert.Null(test.Daemon.GetActivePersistentSession());
        Assert.True(Assert.Single(test.Clients).Disposed);
        Assert.Null((await GetRunRowAsync(test.Options, runId)).CompletedAtUtc);
        Assert.True(test.Daemon.RecreateAwaitsFirstImageCheck);

        test.Refusal.Armed = false;
        if (!pullAnswers)
        {
            test.Gateway.ImageExists = false;
            test.Gateway.OnImagePull = () => throw new InvalidOperationException("The registry did not answer.");
        }
        await test.Daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TestTimeout);

        DaemonSession session = Assert.IsType<DaemonSession>(test.Daemon.GetActivePersistentSession());
        Assert.Equal(test.SessionId, session.Id);
        Assert.Equal(before.LastLoginAtUtc, session.LastLoginAt);
        Assert.Equal(before.ExpiresAtUtc, session.ExpiresAt);
        DaemonRun run = Assert.Single(session.Runs.Values);
        Assert.Equal(runId, run.PrefillRunId);
        Assert.True(run.IsActive);
        Assert.Equal(PrefillSessionStatus.Active, (await GetRowAsync(test.Options, test.SessionId))!.Status);
        Assert.False(test.Daemon.RecreateAwaitsFirstImageCheck);
        AssertKept(test);

        await test.Daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Same(session, test.Daemon.GetActivePersistentSession());
        Assert.Equal(2, test.Clients.Count);
        AssertKept(test);
    }

    // Another refused write and a Docker that does not answer both leave the container for the check after them.
    [Fact]
    public async Task ReconcilePersistentImage_TakeBackFailsAgain_KeepsTheContainerForTheNextCheckAsync()
    {
        await using ReadoptRefusal test = await ReadoptRefusal.CreateAsync(this, PersistenceMode.KeepAcrossRestart);
        await test.Daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        await test.Daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Null(test.Daemon.GetActivePersistentSession());
        Assert.True(test.Daemon.RecreateAwaitsFirstImageCheck);

        test.Refusal.Armed = false;
        test.Gateway.HoldInspectContainer = true;
        await Assert.ThrowsAnyAsync<TimeoutException>(
            () => test.Daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TestTimeout));
        Assert.Null(test.Daemon.GetActivePersistentSession());
        Assert.True(test.Daemon.RecreateAwaitsFirstImageCheck);

        test.Gateway.HoldInspectContainer = false;
        await test.Daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Equal(test.SessionId, test.Daemon.GetActivePersistentSession()?.Id);
        AssertKept(test);
    }

    // A container list that fails for a non-database reason leaves the owed re-adopt armed for the next check.
    [Fact]
    public async Task ReconcilePersistentImage_ListFailsAfterRefusedReadopt_KeepsTheContainerForTheNextCheckAsync()
    {
        await using ReadoptRefusal test = await ReadoptRefusal.CreateAsync(this, PersistenceMode.KeepAcrossRestart);
        await test.Daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        test.Refusal.Armed = false;
        test.Gateway.ListRefusal = new IOException("Docker cannot list containers right now.");
        await test.Daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Null(test.Daemon.GetActivePersistentSession());
        Assert.True(test.Daemon.RecreateAwaitsFirstImageCheck);

        test.Gateway.ListRefusal = null;
        await test.Daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Equal(test.SessionId, test.Daemon.GetActivePersistentSession()?.Id);
        Assert.False(test.Daemon.RecreateAwaitsFirstImageCheck);
        AssertKept(test);
    }

    [Theory]
    [InlineData(PersistenceMode.KillOnRestart)]
    [InlineData(PersistenceMode.KeepAcrossRestart)]
    [InlineData(PersistenceMode.FullPersistence)]
    public async Task StartRoute_BeforeTheCheckAfterARefusedReadopt_AdoptsTheContainerOnceAsync(PersistenceMode mode)
    {
        await using ReadoptRefusal test = await ReadoptRefusal.CreateAsync(this, mode);
        await SeedOpenRunAsync(test.Sessions, test.SessionId);
        await test.Daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        test.Refusal.Armed = false;

        (int status, _) = await StartRouteAsync(test.Daemon, test.Deps);

        Assert.Equal(StatusCodes.Status200OK, status);
        DaemonSession session = Assert.IsType<DaemonSession>(test.Daemon.GetActivePersistentSession());
        Assert.Equal(test.SessionId, session.Id);
        int listed = test.Gateway.CountOf("List");

        await test.Daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Same(session, test.Daemon.GetActivePersistentSession());
        Assert.Equal(listed, test.Gateway.CountOf("List"));
        Assert.Equal(2, test.Clients.Count);
        AssertKept(test);
    }

    // No startup ran here, so the Start runs the adopt directly, which meets the refused write, unlists the session
    // and keeps the container; a second Start then adopts that container and reads its signed-in state.
    [Theory]
    [InlineData(PersistenceMode.KillOnRestart)]
    [InlineData(PersistenceMode.KeepAcrossRestart)]
    [InlineData(PersistenceMode.FullPersistence)]
    public async Task StartPersistentSession_AdoptWriteRefused_FailsAndRemovesNothingAsync(PersistenceMode mode)
    {
        await using ReadoptRefusal test = await ReadoptRefusal.CreateAsync(this, mode);
        test.LiveStatus = IdleStatus(Guid.NewGuid().ToString());
        await test.Sessions.MarkOrphansAsync(PrefillPlatform.Steam, new HashSet<string>());

        await Assert.ThrowsAsync<DbUpdateException>(() => test.Daemon.StartPersistentSessionAsync(
            PrefillPlatform.Steam, ScheduledPrefillConstants.DeriveSystemUserId()).WaitAsync(TestTimeout));

        AssertKept(test);
        Assert.Null(test.Daemon.GetActivePersistentSession());
        Assert.True(Assert.Single(test.Clients).Disposed);

        test.Refusal.Armed = false;
        DaemonSession adopted = await test.Daemon.StartPersistentSessionAsync(
            PrefillPlatform.Steam, ScheduledPrefillConstants.DeriveSystemUserId()).WaitAsync(TestTimeout);

        Assert.Equal(test.SessionId, adopted.Id);
        Assert.Equal(DaemonAuthState.Authenticated, adopted.AuthState);
        Assert.Equal(PrefillSessionStatus.Active, (await GetRowAsync(test.Options, test.SessionId))!.Status);
        Assert.Equal(2, test.Clients.Count);
        AssertKept(test);
    }

    // The reads of the take-back fail too when the database is down for the whole startup. Once it answers, a stopped
    // session's container is still removed and any other is taken back.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartAsync_DatabaseDown_DecidesAboutTheContainerOnceItAnswersAsync(bool sessionStopped)
    {
        (DbContextOptions<AppDbContext> options, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var contexts = new SwitchableDbContextFactory();
        contexts.Recover(database);
        var sessions = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        if (sessionStopped)
        {
            await sessions.TerminateSessionAsync(sessionId, "admin stop");
        }
        var gateway = new RecordingContainerGateway();
        FakeContainer container = gateway.AddContainer(RunningPersistentContainer(sessionId));
        using var daemon = new TestSteamDaemon(
            MakeDeps(contexts, sessions, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true)), gateway);
        contexts.Recover(new TestDbContextFactory(AccountsControllerCancelTests.Unreachable));

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Equal(0, gateway.DestructiveCallCount);
        Assert.Null(daemon.GetActivePersistentSession());

        contexts.Recover(database);
        await daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(!sessionStopped, gateway.ContainsContainer(container.Id));
        Assert.Equal(sessionStopped ? null : sessionId, daemon.GetActivePersistentSession()?.Id);
        Assert.Equal(sessionStopped ? PrefillSessionStatus.Canceled : PrefillSessionStatus.Active,
            (await GetRowAsync(options, sessionId))!.Status);
        Assert.False(daemon.RecreateAwaitsFirstImageCheck);
    }

    // The database goes down between the connect and the read of the stored sign-in marks, before the session is listed.
    [Fact]
    public async Task StartAsync_DatabaseGoesDownAfterTheConnect_ClosesTheClientAndKeepsTheContainerAsync()
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var contexts = new SwitchableDbContextFactory();
        contexts.Recover(database);
        var sessions = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        var gateway = new RecordingContainerGateway();
        FakeContainer container = gateway.AddContainer(RunningPersistentContainer(sessionId));
        var client = new FakeReconnectDaemonClient
        {
            ConnectHandler = _ =>
            {
                contexts.Recover(new TestDbContextFactory(AccountsControllerCancelTests.Unreachable));
                return Task.CompletedTask;
            }
        };
        using var daemon = new TestSteamDaemon(
            MakeDeps(contexts, sessions, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true)), gateway, () => client);

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(client.Connected);
        Assert.True(client.Disposed);
        Assert.Equal(0, client.LogoutCount);
        Assert.True(gateway.ContainsContainer(container.Id));
        Assert.Equal(0, gateway.DestructiveCallCount);
        Assert.True(daemon.RecreateAwaitsFirstImageCheck);
    }

    [Theory]
    [InlineData(PersistenceMode.KillOnRestart)]
    [InlineData(PersistenceMode.KeepAcrossRestart)]
    [InlineData(PersistenceMode.FullPersistence)]
    public async Task StartAsync_ReadoptFindsNoSessionFolder_RemovesTheContainerAsync(PersistenceMode mode)
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        var gateway = new RecordingContainerGateway();
        FakeContainer container = gateway.AddContainer(RunningPersistentContainer(sessionId));
        int clientCalls = 0;
        using var daemon = new TestSteamDaemon(MakeDeps(database, sessions, Config(mode, steamEnabled: true)), gateway,
            () => Interlocked.Increment(ref clientCalls) == 1
                ? new FakeReconnectDaemonClient
                {
                    ConnectHandler = _ => throw new FileNotFoundException("The daemon socket is missing.", "daemon.sock")
                }
                : new FakeReconnectDaemonClient());

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(gateway.ContainsContainer(container.Id));
        if (mode == PersistenceMode.FullPersistence)
        {
            Assert.Equal(1, gateway.CountOf("Create:"));
            DaemonSession active = Assert.IsType<DaemonSession>(daemon.GetActivePersistentSession());
            Assert.NotEqual(container.Id, active.ContainerId);
            (string id, ContainerStopParameters stopParams) = Assert.Single(gateway.Stops);
            Assert.Equal(container.Id, id);
            Assert.Equal(7u, stopParams.WaitBeforeKillSeconds);
        }
        else
        {
            Assert.Equal(0, gateway.CountOf("Create:"));
            Assert.Null(daemon.GetActivePersistentSession());
            Assert.DoesNotContain(gateway.Stops, stop => stop.Parameters.WaitBeforeKillSeconds == 7u);
        }
    }

    [Theory]
    [InlineData("missing-label", PersistenceMode.KillOnRestart)]
    [InlineData("missing-label", PersistenceMode.KeepAcrossRestart)]
    [InlineData("missing-label", PersistenceMode.FullPersistence)]
    [InlineData("missing-secret", PersistenceMode.KillOnRestart)]
    [InlineData("missing-secret", PersistenceMode.KeepAcrossRestart)]
    [InlineData("missing-secret", PersistenceMode.FullPersistence)]
    [InlineData("connect-throws", PersistenceMode.KillOnRestart)]
    [InlineData("connect-throws", PersistenceMode.KeepAcrossRestart)]
    [InlineData("connect-throws", PersistenceMode.FullPersistence)]
    public async Task StartAsync_ReadoptFault_BuiltAgainAndKeptLoginStopByModeAsync(string fault, PersistenceMode mode)
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        var gateway = new RecordingContainerGateway();
        FakeContainer container = gateway.AddContainer(RunningPersistentContainer(sessionId));
        int clientCalls = 0;
        Func<IDaemonClient>? createClient = null;
        switch (fault)
        {
            case "missing-label":
                container.Labels.Remove("lancache.prefill.sessionId");
                break;
            case "missing-secret":
                container.Env.Remove("PREFILL_SOCKET_SECRET=deadbeefsecret");
                break;
            case "connect-throws":
                createClient = () => Interlocked.Increment(ref clientCalls) == 1
                    ? throw new InvalidOperationException("simulated connect failure")
                    : new FakeReconnectDaemonClient();
                break;
        }
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(mode, steamEnabled: true)), gateway, createClient);

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(gateway.ContainsContainer(container.Id));
        if (mode == PersistenceMode.FullPersistence)
        {
            Assert.Equal(1, gateway.CountOf("Create:"));
            DaemonSession active = Assert.IsType<DaemonSession>(daemon.GetActivePersistentSession());
            Assert.NotEqual(container.Id, active.ContainerId);
            (string id, ContainerStopParameters stopParams) = Assert.Single(gateway.Stops);
            Assert.Equal(container.Id, id);
            Assert.Equal(7u, stopParams.WaitBeforeKillSeconds);
            Assert.True(gateway.Calls.IndexOf($"Stop:{container.Id}") < gateway.Calls.IndexOf($"Remove:{container.Id}"));
        }
        else
        {
            Assert.Equal(0, gateway.CountOf("Create:"));
            Assert.Null(daemon.GetActivePersistentSession());
            Assert.DoesNotContain(gateway.Stops, stop => stop.Parameters.WaitBeforeKillSeconds == 7u);
        }
    }

    [Theory]
    [InlineData("canceled-row")]
    [InlineData("no-row")]
    [InlineData("remove-failed")]
    [InlineData("remove-in-progress")]
    [InlineData("inspect-timeout")]
    [InlineData("db-fault")]
    public async Task StartAsync_ReadoptFaultNotBuiltAgainWhenBlockedAsync(string reason)
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var contexts = new SwitchableDbContextFactory();
        contexts.Recover(database);
        var sessions = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        string sessionId = reason == "no-row"
            ? "missing-row-id"
            : await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        FakeContainer container = gateway.AddContainer(RunningPersistentContainer(sessionId));
        Func<IDaemonClient>? createClient = null;
        switch (reason)
        {
            case "canceled-row":
                await sessions.TerminateSessionAsync(sessionId, "admin stop");
                container.Labels.Remove("lancache.prefill.sessionId");
                break;
            case "no-row":
                container.Labels.Remove("lancache.prefill.sessionId");
                break;
            case "remove-failed":
                container.Env.Remove("PREFILL_SOCKET_SECRET=deadbeefsecret");
                gateway.FailNextRemoveContainer(new DockerApiException(HttpStatusCode.InternalServerError, "refused"));
                break;
            case "remove-in-progress":
                container.Env.Remove("PREFILL_SOCKET_SECRET=deadbeefsecret");
                gateway.FailNextRemoveContainer(new DockerApiException(HttpStatusCode.Conflict, "removal in progress"));
                break;
            case "inspect-timeout":
                gateway.HoldInspectContainer = true;
                break;
            case "db-fault":
                createClient = () => new FakeReconnectDaemonClient
                {
                    ConnectHandler = _ =>
                    {
                        contexts.Recover(new TestDbContextFactory(AccountsControllerCancelTests.Unreachable));
                        return Task.CompletedTask;
                    }
                };
                break;
        }
        using var daemon = new TestSteamDaemon(
            MakeDeps(contexts, sessions, Config(PersistenceMode.FullPersistence, steamEnabled: true)), gateway, createClient);

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(0, gateway.CountOf("Create:"));
        Assert.Null(daemon.GetActivePersistentSession());
        if (reason is "remove-failed" or "remove-in-progress")
        {
            Assert.True(gateway.ContainsContainer(container.Id));
            Assert.Single(gateway.Stops);
        }
        else if (reason is "inspect-timeout" or "db-fault")
        {
            Assert.True(gateway.ContainsContainer(container.Id));
            Assert.Equal(0, gateway.DestructiveCallCount);
        }
    }

    [Fact]
    public async Task StartAsync_ReadoptRebuildFails_BuiltAgainOnceAndStaysOwedAsync()
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        var gateway = new RecordingContainerGateway();
        FakeContainer container = gateway.AddContainer(RunningPersistentContainer(sessionId));
        container.Env.Remove("PREFILL_SOCKET_SECRET=deadbeefsecret");
        gateway.FailNextCreateContainer(new IOException("simulated create failure"));
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, steamEnabled: true)), gateway);

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(gateway.ContainsContainer(container.Id));
        Assert.Equal(1, gateway.CountOf("Create:"));
        Assert.Null(daemon.GetActivePersistentSession());
        Assert.True(daemon.RecreateAwaitsFirstImageCheck);
    }

    private static void AssertKept(ReadoptRefusal test)
    {
        Assert.True(test.Gateway.ContainsContainer(test.Container.Id));
        Assert.Equal(0, test.Gateway.DestructiveCallCount);
        Assert.Equal(0, test.Gateway.CountOf("Create:"));
        Assert.All(test.Clients, client => Assert.Equal(0, client.LogoutCount));
    }

    /// <summary>
    /// A stored persistent Steam session with its running container, and a database that refuses the write that makes
    /// the stored row active again while <see cref="Refusal"/> is armed.
    /// </summary>
    private sealed class ReadoptRefusal : IAsyncDisposable
    {
        public required DbContextOptions<AppDbContext> Options { get; init; }
        public required PrefillSessionService Sessions { get; init; }
        public required FailingRowSave Refusal { get; init; }
        public required RecordingContainerGateway Gateway { get; init; }
        public required FakeContainer Container { get; init; }
        public required string SessionId { get; init; }
        public required DaemonDeps Deps { get; init; }
        public required TestSteamDaemon Daemon { get; init; }
        public required List<FakeReconnectDaemonClient> Clients { get; init; }
        public DaemonStatus? LiveStatus { get; set; }

        public static async Task<ReadoptRefusal> CreateAsync(PrefillContainerOrchestrationTests tests, PersistenceMode mode)
        {
            var refusal = new FailingRowSave(entry => entry.State == EntityState.Modified
                && entry.Entity.Status == PrefillSessionStatus.Active);
            (DbContextOptions<AppDbContext> options, IDbContextFactory<AppDbContext> database) = NewDatabase(refusal);
            var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
            string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
            var gateway = new RecordingContainerGateway();
            FakeContainer container = gateway.AddContainer(RunningPersistentContainer(sessionId));
            DaemonDeps deps = tests.MakeDeps(database, sessions, Config(mode, steamEnabled: true));
            var clients = new List<FakeReconnectDaemonClient>();
            ReadoptRefusal? result = null;
            var daemon = new TestSteamDaemon(deps, gateway, () =>
            {
                var client = new FakeReconnectDaemonClient
                {
                    StatusHandler = _ => Task.FromResult(result?.LiveStatus)
                };
                clients.Add(client);
                return client;
            });
            refusal.Armed = true;
            result = new ReadoptRefusal
            {
                Options = options,
                Sessions = sessions,
                Refusal = refusal,
                Gateway = gateway,
                Container = container,
                SessionId = sessionId,
                Deps = deps,
                Daemon = daemon,
                Clients = clients
            };
            return result;
        }

        public ValueTask DisposeAsync()
        {
            Daemon.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
