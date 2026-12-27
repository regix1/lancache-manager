using System.Net;
using Docker.DotNet;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Docker is not ready while the app starts and answers later. An always-on start (and a personal start with a fixed
/// host TCP port) removes the containers an earlier run left behind and takes a running always-on container back before
/// it creates anything; other personal starts run that work alongside the create. Every run leaves alone every container
/// and row that belongs to this process.
/// </summary>
public sealed partial class PrefillContainerOrchestrationTests
{
    private const string DockerUnreachable = "unreachable";
    private const string ListsRefused = "lists refused";
    private const string ListsSilent = "lists silent";
    private const string FirstListRefused = "first list refused";

    // Above every wait a passing case has (a create takes about a second), so a lock-up fails here instead of hanging.
    private static TimeSpan LateDockerLimit => TimeSpan.FromSeconds(20);

    private static DockerApiException Refused() => new(HttpStatusCode.InternalServerError, "daemon error");

    // What an earlier run left: a Prefill page container with its Active row, and an always-on row with or without its
    // running container.
    private sealed record EarlierRun(
        DbContextOptions<AppDbContext> Options,
        IDbContextFactory<AppDbContext> Database,
        PrefillSessionService Sessions,
        RecordingContainerGateway Gateway,
        TestSteamDaemon Daemon,
        FakeContainer PageContainer,
        string PageSessionId,
        string AlwaysOnSessionId)
    {
        public Task<PrefillSession?> PageRowAsync() => GetRowAsync(Options, PageSessionId);
    }

    private async Task<EarlierRun> LeaveEarlierRunAsync(
        PersistenceMode mode, bool alwaysOnRunning, Func<IDaemonClient>? client = null, bool fixedTcpPort = false)
    {
        (DbContextOptions<AppDbContext> options, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string pageId = Guid.NewGuid().ToString("N")[..16];
        await sessions.CreateSessionAsync(pageId, Guid.NewGuid(), $"container-{pageId}", $"steam-daemon-{pageId}",
            DateTime.UtcNow.AddHours(1), DateTime.UtcNow, PrefillPlatform.Steam.ToString());
        string alwaysOnId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));

        // Docker Desktop, so the connect lists nothing for old bridge-mode runs and every list counted here is a clean-up,
        // a re-adoption or a start.
        var gateway = new RecordingContainerGateway(available: false) { IsDockerDesktop = true };
        FakeContainer page = gateway.AddContainer(new FakeContainer
        {
            Id = $"container-{pageId}",
            Name = $"steam-daemon-{pageId}",
            Running = true,
            Labels = { ["lancache.prefill.install"] = TestInstallId }
        });
        if (alwaysOnRunning)
        {
            gateway.AddContainer(RunningPersistentContainer(alwaysOnId));
        }
        DaemonDeps deps = MakeDeps(database, sessions, Config(mode, steamEnabled: true));
        if (fixedTcpPort)
        {
            deps = deps with
            {
                NetworkOptions = new StaticOptionsMonitor<PrefillNetworkOptions>(new PrefillNetworkOptions
                {
                    NetworkMode = "bridge",
                    UseTcp = true
                }),
                Configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Prefill:NetworkMode"] = "bridge",
                        ["Prefill:HostTcpPort"] = "45678"
                    })
                    .Build()
            };
        }
        var daemon = new TestSteamDaemon(deps, gateway, client ?? (() => new ScriptedLoginDaemonClient()));
        return new EarlierRun(options, database, sessions, gateway, daemon, page, pageId, alwaysOnId);
    }

    private static void BreakDocker(RecordingContainerGateway gateway, string failure)
    {
        gateway.HoldGetVersion = failure == DockerUnreachable;
        gateway.ListRefusal = failure == ListsRefused ? Refused() : null;
        gateway.HoldListContainers = failure == ListsSilent;
        if (failure == FirstListRefused)
        {
            gateway.FailNextListContainers(Refused());
        }
    }

    private static void RepairDocker(RecordingContainerGateway gateway)
    {
        gateway.HoldGetVersion = false;
        gateway.ListRefusal = null;
        gateway.HoldListContainers = false;
    }

    private static Task<DaemonSession> OpenOwnSessionAsync(TestSteamDaemon daemon, CancellationToken cancellationToken = default)
        => daemon.CreateSessionAsync(Guid.NewGuid(), sessionType: SessionType.User, cancellationToken: cancellationToken);

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        DateTime deadline = DateTime.UtcNow + TestTimeout;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition did not hold in time.");
            await Task.Delay(20);
        }
    }

    private static async Task AssertPageContainerCleanedAsync(EarlierRun run)
    {
        Assert.False(run.Gateway.ContainsContainer(run.PageContainer.Id));
        Assert.True(Assert.Single(run.Gateway.Removals, removal => removal.Id == run.PageContainer.Id).Parameters.RemoveVolumes);
        Assert.Equal(PrefillSessionStatus.Cleaned, (await run.PageRowAsync())!.Status);
    }

    // Every persistence mode with every way Docker can fail the start, for a Prefill page session and an always-on Start.
    public static TheoryData<PersistenceMode, string, bool> LateDockerFirstUses()
    {
        var uses = new TheoryData<PersistenceMode, string, bool>();
        foreach (PersistenceMode mode in Enum.GetValues<PersistenceMode>())
        {
            foreach (string failure in new[] { DockerUnreachable, ListsRefused, ListsSilent, FirstListRefused })
            {
                uses.Add(mode, failure, false);
                uses.Add(mode, failure, true);
            }
        }
        return uses;
    }

    [Theory]
    [MemberData(nameof(LateDockerFirstUses))]
    public async Task FirstUseAfterALateDocker_CleansUpAndTakesTheAlwaysOnContainerBackFirstAsync(
        PersistenceMode mode, string failure, bool alwaysOnStart)
    {
        EarlierRun run = await LeaveEarlierRunAsync(mode, alwaysOnRunning: true);
        using TestSteamDaemon daemon = run.Daemon;
        BreakDocker(run.Gateway, failure);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        Assert.True(run.Gateway.ContainsContainer(run.PageContainer.Id));
        RepairDocker(run.Gateway);

        DaemonSession used = await (alwaysOnStart ? StartAlwaysOnAsync(daemon) : OpenOwnSessionAsync(daemon)).WaitAsync(LateDockerLimit);
        if (!alwaysOnStart)
        {
            await WaitForAsync(async () =>
                !run.Gateway.ContainsContainer(run.PageContainer.Id)
                && (await run.PageRowAsync())?.Status == PrefillSessionStatus.Cleaned
                && daemon.GetActivePersistentSession() is { } active
                && (await GetRowAsync(run.Options, active.Id))?.Status == PrefillSessionStatus.Active);
        }

        await AssertPageContainerCleanedAsync(run);
        DaemonSession alwaysOn = Assert.IsType<DaemonSession>(daemon.GetActivePersistentSession());
        Assert.Equal(run.AlwaysOnSessionId, alwaysOn.Id);
        Assert.True(run.Gateway.ContainsContainer(alwaysOn.ContainerId));
        Assert.Equal(PrefillSessionStatus.Active, (await GetRowAsync(run.Options, alwaysOn.Id))!.Status);
        Assert.Equal(alwaysOnStart ? 0 : 1, run.Gateway.CountOf("Create:"));
        if (alwaysOnStart)
        {
            Assert.Same(alwaysOn, used);
        }
    }

    // An always-on container that is gone comes back as it does at a start with Docker ready: only under full persistence.
    [Theory]
    [InlineData(PersistenceMode.KillOnRestart)]
    [InlineData(PersistenceMode.KeepAcrossRestart)]
    [InlineData(PersistenceMode.FullPersistence)]
    public async Task FirstUseAfterALateDocker_RecreatesAGoneAlwaysOnContainerOnlyUnderFullPersistenceAsync(PersistenceMode mode)
    {
        EarlierRun run = await LeaveEarlierRunAsync(mode, alwaysOnRunning: false);
        using TestSteamDaemon daemon = run.Daemon;
        BreakDocker(run.Gateway, DockerUnreachable);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        RepairDocker(run.Gateway);

        await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        await WaitForAsync(async () =>
            run.Gateway.CountOf("List") >= 2
            && !run.Gateway.ContainsContainer(run.PageContainer.Id)
            && (await run.PageRowAsync())?.Status == PrefillSessionStatus.Cleaned
            && (await GetRowAsync(run.Options, run.AlwaysOnSessionId))?.Status == PrefillSessionStatus.Orphaned
            && (mode != PersistenceMode.FullPersistence || daemon.GetActivePersistentSession() is not null));

        await AssertPageContainerCleanedAsync(run);
        Assert.Equal(mode == PersistenceMode.FullPersistence, daemon.GetActivePersistentSession() is not null);
        Assert.Equal(mode == PersistenceMode.FullPersistence ? 2 : 1, run.Gateway.CountOf("Create:"));
        Assert.Equal(PrefillSessionStatus.Orphaned, (await GetRowAsync(run.Options, run.AlwaysOnSessionId))!.Status);
    }

    // Under full persistence the owed work makes the always-on container again, and the Start that ran it takes that
    // container instead of making a second one, whether the old container is gone or only stopped. When only the
    // clean-up's list was refused, the app's start already made it.
    [Theory]
    [InlineData(DockerUnreachable, false)]
    [InlineData(DockerUnreachable, true)]
    [InlineData(ListsRefused, false)]
    [InlineData(ListsRefused, true)]
    [InlineData(FirstListRefused, false)]
    [InlineData(FirstListRefused, true)]
    public async Task FirstUseAfterALateDocker_AStartTakesTheContainerTheCleanUpMadeAsync(string failure, bool stoppedContainerLeft)
    {
        EarlierRun run = await LeaveEarlierRunAsync(PersistenceMode.FullPersistence, alwaysOnRunning: false);
        using TestSteamDaemon daemon = run.Daemon;
        if (stoppedContainerLeft)
        {
            run.Gateway.AddContainer(StoppedPersistentContainer(run.AlwaysOnSessionId));
        }
        BreakDocker(run.Gateway, failure);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        Assert.Equal(failure == FirstListRefused ? 1 : 0, run.Gateway.CountOf("Create:"));
        RepairDocker(run.Gateway);

        DaemonSession started = await StartAlwaysOnAsync(daemon).WaitAsync(LateDockerLimit);

        Assert.Equal(1, run.Gateway.CountOf("Create:"));
        Assert.Same(daemon.GetActivePersistentSession(), started);
        Assert.Same(started, Assert.Single(SessionsOf(daemon)).Value);
        Assert.True(run.Gateway.ContainsContainer(started.ContainerId));
        Assert.DoesNotContain(run.Gateway.Removals, removal => removal.Id == started.ContainerId);
        Assert.Equal(0, run.Gateway.CountOf($"Kill:{started.ContainerId}"));
        Assert.Equal(PrefillSessionStatus.Active, (await GetRowAsync(run.Options, started.Id))!.Status);
        await AssertPageContainerCleanedAsync(run);
    }

    // The container the owed work made cannot be reached, so it is removed and the same Start makes its own.
    [Fact]
    public async Task FirstUseAfterALateDocker_AStartMakesItsOwnContainerWhenTheCleanUpsFailedAsync()
    {
        var clients = new Queue<IDaemonClient>(
        [
            new FakeReconnectDaemonClient { ConnectHandler = _ => throw new IOException("Connection closed during handshake") },
            new ScriptedLoginDaemonClient()
        ]);
        EarlierRun run = await LeaveEarlierRunAsync(PersistenceMode.FullPersistence, alwaysOnRunning: false, clients.Dequeue);
        using TestSteamDaemon daemon = run.Daemon;
        BreakDocker(run.Gateway, DockerUnreachable);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        RepairDocker(run.Gateway);

        DaemonSession started = await StartAlwaysOnAsync(daemon).WaitAsync(LateDockerLimit);

        Assert.Equal(2, run.Gateway.CountOf("Create:"));
        Assert.Same(started, Assert.Single(SessionsOf(daemon)).Value);
        // Only the Start's container is left; the page container and the one that failed are gone.
        Assert.Equal(2, run.Gateway.Removals.Count);
        Assert.True(run.Gateway.ContainsContainer(started.ContainerId));
        Assert.DoesNotContain(run.Gateway.Removals, removal => removal.Id == started.ContainerId);
        await AssertPageContainerCleanedAsync(run);
    }

    // Two callers at the same moment share one clean-up, and the one that cancels ends at once while it still runs.
    [Fact]
    public async Task TwoCallersAfterALateDocker_ShareOneCleanUpAndACancelEndsOnlyItsOwnWaitAsync()
    {
        EarlierRun run = await LeaveEarlierRunAsync(PersistenceMode.KeepAcrossRestart, alwaysOnRunning: true, fixedTcpPort: true);
        using TestSteamDaemon daemon = run.Daemon;
        BreakDocker(run.Gateway, DockerUnreachable);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        RepairDocker(run.Gateway);
        (Task listing, TaskCompletionSource release) = HoldLists(run.Gateway);
        using var cancel = new CancellationTokenSource();

        Task<DaemonSession> canceled = OpenOwnSessionAsync(daemon, cancel.Token);
        await listing.WaitAsync(LateDockerLimit);
        Task<DaemonSession> other = OpenOwnSessionAsync(daemon);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(LateDockerLimit));
        Assert.False(other.IsCompleted);
        Assert.Equal(1, run.Gateway.CountOf("List"));

        release.SetResult();
        DaemonSession opened = await other.WaitAsync(LateDockerLimit);

        await AssertPageContainerCleanedAsync(run);
        Assert.Equal(1, run.Gateway.CountOf($"Remove:{run.PageContainer.Id}"));
        // One list for the clean-up and one for the re-adoption.
        Assert.Equal(2, run.Gateway.CountOf("List"));
        Assert.Equal(1, run.Gateway.CountOf("Create:"));
        Assert.Same(opened, daemon.GetSession(opened.Id));
    }

    // A create that arrives while the start still cleans up waits for that clean-up instead of running a second one.
    [Fact]
    public async Task ACreateDuringTheStart_SharesTheStartsCleanUpAsync()
    {
        EarlierRun run = await LeaveEarlierRunAsync(PersistenceMode.KeepAcrossRestart, alwaysOnRunning: true, fixedTcpPort: true);
        using TestSteamDaemon daemon = run.Daemon;
        (Task listing, TaskCompletionSource release) = HoldLists(run.Gateway);

        Task start = daemon.StartAsync(CancellationToken.None);
        await listing.WaitAsync(LateDockerLimit);
        Task<DaemonSession> create = OpenOwnSessionAsync(daemon);
        Assert.Equal(0, run.Gateway.CountOf("Create:"));
        release.SetResult();
        await start.WaitAsync(LateDockerLimit);
        DaemonSession opened = await create.WaitAsync(LateDockerLimit);

        await AssertPageContainerCleanedAsync(run);
        Assert.Equal(2, run.Gateway.CountOf("List"));
        Assert.True(run.Gateway.ContainsContainer(opened.ContainerId));
    }

    // Docker connects but cannot list at the first use either. The page session opened then is this process's own, so
    // the clean-up of the next use leaves it alone.
    [Theory]
    [InlineData(PersistenceMode.KillOnRestart, ListsRefused)]
    [InlineData(PersistenceMode.KeepAcrossRestart, ListsRefused)]
    [InlineData(PersistenceMode.FullPersistence, ListsRefused)]
    [InlineData(PersistenceMode.KillOnRestart, ListsSilent)]
    [InlineData(PersistenceMode.KeepAcrossRestart, ListsSilent)]
    [InlineData(PersistenceMode.FullPersistence, ListsSilent)]
    public async Task ALaterCleanUp_LeavesALiveSessionAloneAsync(PersistenceMode mode, string failure)
    {
        EarlierRun run = await LeaveEarlierRunAsync(mode, alwaysOnRunning: true);
        using TestSteamDaemon daemon = run.Daemon;
        BreakDocker(run.Gateway, failure);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        DaemonSession live = await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        await WaitUntilAsync(() => run.Gateway.CountOf("List") >= 1);
        Assert.True(run.Gateway.ContainsContainer(run.PageContainer.Id));
        RepairDocker(run.Gateway);

        await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        await WaitForAsync(async () =>
            !run.Gateway.ContainsContainer(run.PageContainer.Id)
            && (await run.PageRowAsync())?.Status == PrefillSessionStatus.Cleaned);

        await AssertPageContainerCleanedAsync(run);
        Assert.Same(live, daemon.GetSession(live.Id));
        Assert.True(run.Gateway.ContainsContainer(live.ContainerId));
        Assert.DoesNotContain(run.Gateway.Removals, removal => removal.Id == live.ContainerId);
        Assert.Equal(PrefillSessionStatus.Active, (await GetRowAsync(run.Options, live.Id))!.Status);
    }

    // The clean-up of one caller runs while another caller's create has its container but no session yet.
    [Theory]
    [InlineData(SessionType.Guest, true)]
    [InlineData(SessionType.Guest, false)]
    [InlineData(SessionType.User, true)]
    [InlineData(SessionType.User, false)]
    [InlineData(null, true)]
    [InlineData(null, false)]
    public async Task ALaterCleanUp_LeavesACreateUnderWayAloneAsync(SessionType? pageSession, bool beforeTheContainerStarts)
    {
        EarlierRun run = await LeaveEarlierRunAsync(PersistenceMode.KeepAcrossRestart, alwaysOnRunning: false, fixedTcpPort: true);
        using TestSteamDaemon daemon = run.Daemon;
        RecordingContainerGateway gateway = run.Gateway;
        BreakDocker(gateway, DockerUnreachable);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        RepairDocker(gateway);
        Guid owner = pageSession is null ? ScheduledPrefillConstants.DeriveSystemUserId() : await SeedGuestAsync(run.Database);
        gateway.HoldCreateContainer = beforeTheContainerStarts;
        gateway.HoldStartContainer = !beforeTheContainerStarts;
        // Refuses only the clean-up's list, so the clean-up stays owed while this create goes on.
        BreakDocker(gateway, FirstListRefused);
        Task<DaemonSession> held = pageSession is { } type
            ? daemon.CreateSessionAsync(owner, sessionType: type)
            : daemon.CreateSessionAsync(owner, isPersistent: true);
        Task reached = beforeTheContainerStarts ? gateway.CreateContainerEntered.Task : gateway.StartContainerEntered.Task;
        await reached.WaitAsync(LateDockerLimit);
        string heldName = Assert.Single(gateway.CreatedParameters).Name;
        FakeContainer container = Assert.IsType<FakeContainer>(gateway.FindByName(heldName));

        Task<DaemonSession> other = OpenOwnSessionAsync(daemon);
        await WaitUntilAsync(() => !gateway.ContainsContainer(run.PageContainer.Id));

        Assert.True(gateway.ContainsContainer(container.Id));
        gateway.ReleaseCreateContainer.TrySetResult();
        gateway.ReleaseStartContainer.TrySetResult();
        DaemonSession created = await held.WaitAsync(LateDockerLimit);
        await other.WaitAsync(LateDockerLimit);
        await AssertPageContainerCleanedAsync(run);
        Assert.Equal(container.Id, created.ContainerId);
        Assert.True(gateway.ContainsContainer(container.Id));
        Assert.DoesNotContain(gateway.Removals, removal => removal.Id == container.Id);
        Assert.Same(created, daemon.GetSession(created.Id));
        Assert.Equal(PrefillSessionStatus.Active, (await GetRowAsync(run.Options, created.Id))!.Status);
    }

    // A guest's failed create removes its own container after the create ended, so a clean-up meanwhile leaves it to that.
    [Fact]
    public async Task ALaterCleanUp_LeavesAGuestsFailedCreateToItsOwnCleanUpAsync()
    {
        EarlierRun run = await LeaveEarlierRunAsync(PersistenceMode.KeepAcrossRestart, alwaysOnRunning: false, fixedTcpPort: true);
        using TestSteamDaemon daemon = run.Daemon;
        RecordingContainerGateway gateway = run.Gateway;
        BreakDocker(gateway, DockerUnreachable);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        RepairDocker(gateway);
        Guid guest = await SeedGuestAsync(run.Database);
        gateway.FailNextStartContainer(Refused());
        gateway.HoldKillContainer = true;
        BreakDocker(gateway, FirstListRefused);
        Task<DaemonSession> failed = daemon.CreateSessionAsync(guest, sessionType: SessionType.Guest);
        await gateway.KillContainerEntered.Task.WaitAsync(LateDockerLimit);
        FakeContainer container = Assert.IsType<FakeContainer>(gateway.FindByName(Assert.Single(gateway.CreatedParameters).Name));

        await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);

        await AssertPageContainerCleanedAsync(run);
        Assert.True(gateway.ContainsContainer(container.Id));
        gateway.ReleaseKillContainer.SetResult();
        await Assert.ThrowsAsync<DockerApiException>(() => failed.WaitAsync(LateDockerLimit));
        Assert.Equal(1, gateway.CountOf($"Remove:{container.Id}"));
        Assert.False(gateway.ContainsContainer(container.Id));
    }

    // An image update that waits on its new container owns that container and both rows, and no clean-up or re-adoption
    // of a later try takes them.
    [Theory]
    [InlineData(PersistenceMode.KillOnRestart, true)]
    [InlineData(PersistenceMode.KeepAcrossRestart, true)]
    [InlineData(PersistenceMode.FullPersistence, true)]
    [InlineData(PersistenceMode.KillOnRestart, false)]
    [InlineData(PersistenceMode.KeepAcrossRestart, false)]
    [InlineData(PersistenceMode.FullPersistence, false)]
    public async Task ALaterCleanUp_LeavesAPendingImageUpdateAloneAsync(PersistenceMode mode, bool newContainerRunning)
    {
        var unreachable = new FakeReconnectDaemonClient
        {
            ConnectHandler = _ => Task.FromException(new IOException("simulated connect failure"))
        };
        (TestSteamDaemon started, RecordingContainerGateway gateway, DaemonSession old, DbContextOptions<AppDbContext> options, _, _) =
            await NewPendingImageChangeAsync(
                mode, new Queue<IDaemonClient>([unreachable, new ScriptedLoginDaemonClient(), new ScriptedLoginDaemonClient()]));
        using TestSteamDaemon daemon = started;
        await Assert.ThrowsAsync<DaemonCommandException>(() => daemon.ReconcilePersistentImageAsync(CancellationToken.None));
        string attemptId = Assert.Single(gateway.CreatedParameters).Labels[SessionIdLabel];
        FakeContainer waiting = Assert.IsType<FakeContainer>(gateway.FindByName(ScopedSteamContainerName));
        waiting.Running = newContainerRunning;
        PrefillSessionStatus attemptStatus = (await GetRowAsync(options, attemptId))!.Status;
        // The start's lists are refused, so its work is still owed when the next session opens.
        BreakDocker(gateway, ListsRefused);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        RepairDocker(gateway);
        int listsBefore = gateway.CountOf("List");

        await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        await WaitUntilAsync(() => gateway.CountOf("List") >= listsBefore + 1);

        Assert.True(gateway.ContainsContainer(waiting.Id));
        Assert.Null(daemon.GetActivePersistentSession());
        Assert.Equal(attemptStatus, (await GetRowAsync(options, attemptId))!.Status);
        Assert.Equal(PrefillSessionStatus.Orphaned, (await GetRowAsync(options, old.Id))!.Status);
        Assert.Same(old, daemon.GetFailedTeardownSession(old.Id));

        DaemonSession updated = Assert.IsType<DaemonSession>(
            await daemon.AdoptRunningPersistentSessionAsync(CancellationToken.None).WaitAsync(LateDockerLimit));

        Assert.Equal(attemptId, updated.Id);
        Assert.Equal(PrefillSessionStatus.Canceled, (await GetRowAsync(options, old.Id))!.Status);
    }

    // A Stop Docker could not finish keeps its container for the next Stop, and a later try leaves it to that one.
    [Fact]
    public async Task ALaterCleanUp_LeavesAFailedStopToTheNextStopAsync()
    {
        EarlierRun run = await LeaveEarlierRunAsync(PersistenceMode.FullPersistence, alwaysOnRunning: false);
        using TestSteamDaemon daemon = run.Daemon;
        BreakDocker(run.Gateway, ListsRefused);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        DaemonSession session = await RegisterAlwaysOnAsync(daemon, run.Gateway, run.Sessions, new FakeReconnectDaemonClient());
        run.Gateway.HoldRemoveContainer = true;
        await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => daemon.StopPersistentSessionAsync(session.Id, "admin").WaitAsync(LateDockerLimit));
        run.Gateway.HoldRemoveContainer = false;
        RepairDocker(run.Gateway);
        int removals = run.Gateway.CountOf($"Remove:{session.ContainerId}");

        await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        await WaitForAsync(async () =>
            !run.Gateway.ContainsContainer(run.PageContainer.Id)
            && (await run.PageRowAsync())?.Status == PrefillSessionStatus.Cleaned);

        await AssertPageContainerCleanedAsync(run);
        Assert.Equal(removals, run.Gateway.CountOf($"Remove:{session.ContainerId}"));
        Assert.True(run.Gateway.ContainsContainer(session.ContainerId));
        Assert.Same(session, daemon.GetFailedTeardownSession(session.Id));

        await daemon.StopPersistentSessionAsync(session.Id, "admin").WaitAsync(LateDockerLimit);

        Assert.False(run.Gateway.ContainsContainer(session.ContainerId));
        Assert.Equal(PrefillSessionStatus.Canceled, (await GetRowAsync(run.Options, session.Id))!.Status);
    }

    // With Docker ready at the start nothing of the start's work runs a second time.
    [Fact]
    public async Task DockerReadyAtTheStart_LaterUsesRepeatNothingAsync()
    {
        EarlierRun run = await LeaveEarlierRunAsync(PersistenceMode.KeepAcrossRestart, alwaysOnRunning: true);
        using TestSteamDaemon daemon = run.Daemon;
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        await AssertPageContainerCleanedAsync(run);
        Assert.Equal(2, run.Gateway.CountOf("List"));

        DaemonSession opened = await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        DaemonSession? alwaysOn = await daemon.AdoptRunningPersistentSessionAsync(CancellationToken.None).WaitAsync(LateDockerLimit);

        Assert.Equal(run.AlwaysOnSessionId, alwaysOn?.Id);
        Assert.Equal(2, run.Gateway.CountOf("List"));
        Assert.Equal(1, run.Gateway.CountOf("Remove:"));
        Assert.True(run.Gateway.ContainsContainer(opened.ContainerId));
    }

    // A run whose container is gone and whose end the database refused at the start is ended by the next use.
    [Fact]
    public async Task ARunTheStartCouldNotClose_IsClosedByTheNextUseAsync()
    {
        var refusal = new FirstRunEndRefused();
        (DbContextOptions<AppDbContext> options, IDbContextFactory<AppDbContext> database) = NewDatabase(refusal);
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string goneId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        Guid runId = await SeedOpenRunAsync(sessions, goneId);
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true)), new RecordingContainerGateway());
        refusal.Armed = true;
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        Assert.Equal(runId, refusal.RefusedRunId);
        Assert.Null((await GetRunRowAsync(options, runId)).CompletedAtUtc);

        await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        await WaitForAsync(async () => (await GetRunRowAsync(options, runId)).CompletedAtUtc is not null);

        PrefillRun closed = await GetRunRowAsync(options, runId);
        Assert.NotNull(closed.CompletedAtUtc);
        Assert.Equal("instance-changed", closed.Reason);
    }

    // A Stop while the work of the start is still owed only connects: it holds the lock that work needs.
    [Theory]
    [InlineData(ListsRefused)]
    [InlineData(ListsSilent)]
    public async Task AStopWhileTheCleanUpIsOwed_EndsWithoutItAndTheNextStartRunsItAsync(string failure)
    {
        EarlierRun run = await LeaveEarlierRunAsync(PersistenceMode.KeepAcrossRestart, alwaysOnRunning: false);
        using TestSteamDaemon daemon = run.Daemon;
        BreakDocker(run.Gateway, failure);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        DaemonSession session = await RegisterAlwaysOnAsync(daemon, run.Gateway, run.Sessions, new FakeReconnectDaemonClient());
        RepairDocker(run.Gateway);

        await daemon.StopPersistentSessionAsync(session.Id, "admin").WaitAsync(LateDockerLimit);

        Assert.False(run.Gateway.ContainsContainer(session.ContainerId));
        Assert.True(run.Gateway.ContainsContainer(run.PageContainer.Id));

        await StartAlwaysOnAsync(daemon).WaitAsync(LateDockerLimit);

        await AssertPageContainerCleanedAsync(run);
    }

    [Theory]
    [InlineData(ListsRefused)]
    [InlineData(ListsSilent)]
    public async Task TheAppsStopWhileTheCleanUpIsOwed_EndsWithoutItAsync(string failure)
    {
        EarlierRun run = await LeaveEarlierRunAsync(PersistenceMode.KillOnRestart, alwaysOnRunning: false);
        using TestSteamDaemon daemon = run.Daemon;
        BreakDocker(run.Gateway, failure);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        DaemonSession own = await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        DaemonSession alwaysOn = await RegisterAlwaysOnAsync(daemon, run.Gateway, run.Sessions, new FakeReconnectDaemonClient());
        RepairDocker(run.Gateway);

        await daemon.StopAsync(CancellationToken.None).WaitAsync(LateDockerLimit);

        Assert.False(run.Gateway.ContainsContainer(own.ContainerId));
        Assert.False(run.Gateway.ContainsContainer(alwaysOn.ContainerId));
        Assert.True(run.Gateway.ContainsContainer(run.PageContainer.Id));
    }

    // The app stops while a use runs the owed work: the re-adoption holds the start lock on a container Docker does not
    // inspect, so the stop ends that work before it waits for the lock.
    [Fact]
    public async Task TheAppsStopDuringTheOwedWork_EndsThatWorkFirstAsync()
    {
        EarlierRun run = await LeaveEarlierRunAsync(PersistenceMode.KeepAcrossRestart, alwaysOnRunning: true, fixedTcpPort: true);
        using TestSteamDaemon daemon = run.Daemon;
        BreakDocker(run.Gateway, DockerUnreachable);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        RepairDocker(run.Gateway);
        run.Gateway.HoldInspectUntilCanceled = $"container-{run.AlwaysOnSessionId}";
        Task<DaemonSession> create = OpenOwnSessionAsync(daemon);
        await run.Gateway.InspectContainerEntered.Task.WaitAsync(LateDockerLimit);

        await daemon.StopAsync(CancellationToken.None).WaitAsync(LateDockerLimit);

        ServiceUnavailableException refused = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => create.WaitAsync(LateDockerLimit));
        Assert.Equal("errors.prefill.shuttingDown", refused.StageKey);
        Assert.True(run.Gateway.ContainsContainer($"container-{run.AlwaysOnSessionId}"));
    }

    // Clear stored logins while the work is owed only connects and adopts, so it starts no container from the login it
    // clears. Its hard removal of a running container holds the start lock.
    [Theory]
    [InlineData(PersistenceMode.KillOnRestart, ListsRefused, true)]
    [InlineData(PersistenceMode.KeepAcrossRestart, ListsRefused, true)]
    [InlineData(PersistenceMode.FullPersistence, ListsRefused, true)]
    [InlineData(PersistenceMode.KillOnRestart, ListsSilent, true)]
    [InlineData(PersistenceMode.KeepAcrossRestart, ListsSilent, true)]
    [InlineData(PersistenceMode.FullPersistence, ListsSilent, true)]
    [InlineData(PersistenceMode.KillOnRestart, ListsRefused, false)]
    [InlineData(PersistenceMode.KeepAcrossRestart, ListsRefused, false)]
    [InlineData(PersistenceMode.FullPersistence, ListsRefused, false)]
    [InlineData(PersistenceMode.KillOnRestart, ListsSilent, false)]
    [InlineData(PersistenceMode.KeepAcrossRestart, ListsSilent, false)]
    [InlineData(PersistenceMode.FullPersistence, ListsSilent, false)]
    public async Task ClearLoginsWhileTheCleanUpIsOwed_EndsWithoutItAndTheNextStartRunsItAsync(
        PersistenceMode mode, string failure, bool sessionLive)
    {
        EarlierRun run = await LeaveEarlierRunAsync(mode, alwaysOnRunning: false);
        using TestSteamDaemon daemon = run.Daemon;
        BreakDocker(run.Gateway, failure);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        await OpenOwnSessionAsync(daemon).WaitAsync(LateDockerLimit);
        if (sessionLive)
        {
            await RegisterAlwaysOnAsync(daemon, run.Gateway, run.Sessions, new FakeReconnectDaemonClient { LogoutHandler = _ => Task.FromResult(false) });
        }
        RepairDocker(run.Gateway);
        int creates = run.Gateway.CountOf("Create:");

        List<ClearPersistentLoginServiceResultDto> results = await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(
            new SingleDaemonServiceProvider(daemon), CancellationToken.None).WaitAsync(LateDockerLimit);

        ClearPersistentLoginServiceResultDto steam = Assert.Single(results);
        Assert.True(steam.Success);
        Assert.Equal(sessionLive ? "hard-removed" : "Removed", steam.Detail);
        Assert.Equal(creates, run.Gateway.CountOf("Create:"));
        Assert.True(run.Gateway.ContainsContainer(run.PageContainer.Id));

        await StartAlwaysOnAsync(daemon).WaitAsync(LateDockerLimit);

        await AssertPageContainerCleanedAsync(run);
        Assert.NotNull(daemon.GetActivePersistentSession());
        Assert.Equal(creates + 1, run.Gateway.CountOf("Create:"));
    }

    private static (Task Listing, TaskCompletionSource Release) HoldLists(RecordingContainerGateway gateway)
    {
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.OnList = () =>
        {
            listing.TrySetResult();
            return release.Task;
        };
        return (listing.Task, release);
    }
}
