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
        using var daemon = new TestSteamDaemon(MakeDeps(database, sessions, Config(mode, steamEnabled: true)), gateway,
            () => new FakeReconnectDaemonClient
            {
                ConnectHandler = _ => throw new FileNotFoundException("The daemon socket is missing.", "daemon.sock")
            });

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(gateway.ContainsContainer(container.Id));
        Assert.Null(daemon.GetActivePersistentSession());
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
