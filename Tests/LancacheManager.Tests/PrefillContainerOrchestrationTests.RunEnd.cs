using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// How a run's end, a cancel and a recovery pass reach the session state and the pages that show the run.
/// </summary>
public sealed partial class PrefillContainerOrchestrationTests
{
    /// <summary>
    /// A cancel whose request is aborted while the daemon has not answered is the caller leaving, not a lost
    /// connection: the cancel still reaches the daemon and the session stays ready for the next Start.
    /// </summary>
    [Fact]
    public async Task ACancelWhoseCallerLeavesKeepsTheSessionReady()
    {
        await using var fixture = await RunFixture.CreateAsync();
        var client = (CallerAbortRunClient)(object)DispatchProxy.Create<IDaemonClient, CallerAbortRunClient>();
        client.InstanceId = fixture.Client.InstanceId;
        fixture.Session.Client = (IDaemonClient)(object)client;
        var run = await fixture.StartAsync("10");
        using var caller = new CancellationTokenSource();
        client.AbortCancelFor = caller;

        var thrown = await Record.ExceptionAsync(
            () => fixture.Daemon.CancelPrefillRunAsync(fixture.Session.Id, run.PrefillRunId, true, cancellationToken: caller.Token));

        Assert.True(caller.IsCancellationRequested, "the caller never left during the send, so this case proves nothing");
        // The cancel reached the daemon on this send; only the caller's own wait for the run's next state ended.
        Assert.True(thrown is null or OperationCanceledException, $"the cancel failed with {thrown}");
        Assert.Equal([run.PrefillRunId], client.Canceled);

        Assert.False(fixture.Session.Recovering);
        Assert.False(run.Recovering);
        var second = await fixture.StartAsync("20");
        Assert.Equal(0, second.TerminalCompletedFlag);
        await fixture.RefreshAsync();
        Assert.Equal([run.PrefillRunId], client.Canceled);
        await fixture.RefreshAsync();
        Assert.Equal("canceled", run.Snapshot.State);
    }

    /// <summary>
    /// A fourth tab on a session does not cut the first tab off: every connected tab still gets the run's end.
    /// </summary>
    [Fact]
    public async Task AFourthTabKeepsTheFirstTabGettingRunEvents()
    {
        await using var fixture = await RunFixture.CreateAsync();
        foreach (var tab in new[] { "tab-1", "tab-2", "tab-3", "tab-4" })
            fixture.Daemon.AddSubscriber(fixture.Session.Id, tab);
        var run = await fixture.StartAsync("10");

        fixture.Client.Set(run, "completed", 100, "completed");
        await fixture.RefreshAsync();

        Assert.Equal(2, run.TerminalCompletedFlag);
        Assert.Contains(fixture.Recorder.Invocations, invocation =>
            invocation.Method == nameof(ISignalRNotificationService.SendToPrefillClientRawAsync)
            && (string?)invocation.Args[0] == "tab-1"
            && (string?)invocation.Args[1] == SignalREvents.PrefillStateChanged);
    }

    /// <summary>
    /// A Stop whose container removal fails still ends the session's runs, and the owner's open page learns it.
    /// </summary>
    [Fact]
    public async Task AStopWhoseRemovalFailsSendsTheRunEndToTheOpenPage()
    {
        var (daemon, session, run, gateway, _, recorder) = await StoppableSessionWithARunAsync();
        using var owned = daemon;
        daemon.AddSubscriber(session.Id, "page");
        gateway.FailNextRemoveContainer(new IOException("simulated remove failure"));

        await Assert.ThrowsAsync<ServiceUnavailableException>(() => daemon.StopPersistentSessionAsync(session.Id, "admin"));

        Assert.Equal("canceled", run.Snapshot.State);
        Assert.Contains(recorder.Invocations, invocation =>
            invocation.Method == nameof(ISignalRNotificationService.SendToPrefillClientRawAsync)
            && (string?)invocation.Args[0] == "page"
            && (string?)invocation.Args[1] == SignalREvents.PrefillProgress
            && (invocation.Args[2]?.GetType().GetProperty("progress")?.GetValue(invocation.Args[2]) as PrefillProgress)?.State
                == "canceled");
    }

    /// <summary>
    /// A ban stores its own reason on the run it cancels and on that run's history row.
    /// </summary>
    [Fact]
    public async Task ABanStoresItsOwnReasonOnTheRunItEnds()
    {
        var (daemon, session, run, _, database, _) = await StoppableSessionWithARunAsync();
        using var owned = daemon;

        await daemon.TerminateSessionAsync(session.Id, "Banned by admin", true,
            reasonKey: PrefillDaemonServiceBase.BannedReasonKey);

        Assert.Equal(PrefillDaemonServiceBase.BannedReasonKey, run.Snapshot.Reason);
        await using var context = await database.CreateDbContextAsync();
        var row = await context.PrefillHistoryEntries.SingleAsync(entry => entry.RunId == run.PrefillRunId);
        Assert.Equal(PrefillDaemonServiceBase.BannedReasonKey, row.Reason);
    }

    /// <summary>
    /// The session update a run's end sends no longer counts that run, so the admin row stops showing it as
    /// prefilling when the daemon reports the end.
    /// </summary>
    [Fact]
    public async Task TheLastSessionUpdateAfterARunEndsCountsNoRun()
    {
        await using var fixture = await RunFixture.CreateAsync();
        fixture.Daemon.AddSubscriber(fixture.Session.Id, "page");
        var run = await fixture.StartAsync("10");
        fixture.Client.Set(run, "completed", 100, "completed");

        await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "OnProgressChangeAsync", fixture.Session,
            new SocketPrefillProgress
            {
                OperationId = run.PrefillRunId.ToString(),
                DaemonInstanceId = run.DaemonInstanceId,
                Sequence = run.Snapshot.Sequence + 1
            });

        Assert.Equal(2, run.TerminalCompletedFlag);
        var adminUpdate = fixture.Recorder.Invocations.Last(invocation =>
            invocation.Method == nameof(ISignalRNotificationService.NotifySessionAsync)
            && (string?)invocation.Args[0] == SignalREvents.DaemonSessionUpdated);
        Assert.Equal(0, Assert.IsType<DaemonSessionDto>(adminUpdate.Args[1]).ActiveRunCount);
        var pageUpdate = fixture.Recorder.Invocations.Last(invocation =>
            invocation.Method == nameof(ISignalRNotificationService.SendToPrefillClientRawAsync)
            && (string?)invocation.Args[0] == "page"
            && (string?)invocation.Args[1] == SignalREvents.DaemonSessionUpdated);
        Assert.Equal(0, Assert.IsType<DaemonSessionDto>(pageUpdate.Args[2]).ActiveRunCount);
    }

    /// <summary>
    /// A run whose operation page the daemon answers with a bad identity does not stop the recovery pass: the
    /// session's other runs are reconciled and the session is no longer recovering.
    /// </summary>
    [Fact]
    public async Task ARunWhosePageFailsLeavesTheOtherRunsReconciled()
    {
        await using var fixture = await RunFixture.CreateAsync();
        var failing = await fixture.StartAsync("10");
        var finishing = await fixture.StartAsync("20");
        fixture.Client.Set(finishing, "completed", 100, "completed");
        fixture.Client.ReadPage = (runId, _) => runId == failing.PrefillRunId
            ? throw new JsonException("Operation page has a different run identity.")
            : fixture.Client.Pages[runId];

        await fixture.RefreshAsync();

        Assert.Equal(2, finishing.TerminalCompletedFlag);
        Assert.Equal(0, failing.TerminalCompletedFlag);
        Assert.False(fixture.Session.Recovering);
    }

    /// <summary>
    /// A run whose operation page the daemon does not answer in time leaves the session recovering, so no Start
    /// is sent to a daemon that has stopped answering.
    /// </summary>
    [Fact]
    public async Task ARunWhosePageTimesOutKeepsTheSessionRecovering()
    {
        await using var fixture = await RunFixture.CreateAsync();
        var waiting = await fixture.StartAsync("10");
        fixture.Client.ReadPage = (runId, _) => runId == waiting.PrefillRunId
            ? throw new TaskCanceledException("The daemon did not answer in time.")
            : fixture.Client.Pages[runId];

        await fixture.RefreshAsync();

        Assert.True(fixture.Session.Recovering);
    }

    /// <summary>
    /// A stall whose session starts recovering while the stall is being recorded sends no cancel, so the sweep
    /// does not count it as a failed stall; the recovery pass sends the recorded cancel.
    /// </summary>
    [Fact]
    public async Task AStallWhoseSessionStartsRecoveringCountsNoFailure()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prefill_stall_{Guid.NewGuid():N}").Options;
        var database = new BlockingDbContexts(options);
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.FullPersistence, steamEnabled: true)),
            new RecordingContainerGateway());
        var client = (RunClient)(object)DispatchProxy.Create<IDaemonClient, RunClient>();
        var session = InjectedPersistentSession(daemon, (IDaemonClient)(object)client);
        session.AuthState = DaemonAuthState.Authenticated;
        session.Capabilities = RunClient.Capabilities(client.InstanceId);
        var runId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var run = new DaemonRun
        {
            PrefillRunId = runId,
            SessionId = session.Id,
            DaemonInstanceId = client.InstanceId,
            Options = new DaemonRunOptions { AppIds = ["10"] },
            Snapshot = new DaemonRunSnapshot
            {
                OperationId = runId.ToString(),
                DaemonInstanceId = client.InstanceId,
                StartedAt = now.AddMinutes(-20),
                UpdatedAt = now.AddMinutes(-10),
                State = "downloading"
            }
        };
        run.LastProgressTicksUtc = DateTime.UtcNow.AddMinutes(-10).Ticks;
        session.Runs[runId] = run;

        var stall = daemon.FailStalledSessionAsync(session, runId, DateTime.UtcNow, TimeSpan.FromMinutes(1));
        await database.FirstCreateStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        session.Recovering = true;
        database.ReleaseFirstCreate.TrySetResult(true);

        Assert.False(await stall.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(client.Canceled);
        Assert.True(run.CancelRequested);
        Assert.Equal("stalled", run.CancelReason);
    }

    /// <summary>
    /// A Start the daemon refuses because it is not signed in stores the sign-in reason on the run, so the run's
    /// row says why it ended.
    /// </summary>
    [Fact]
    public async Task AStartRefusedForSignInStoresTheSignInReason()
    {
        await using var fixture = await RunFixture.CreateAsync();
        var client = (SignedOutRunClient)(object)DispatchProxy.Create<IDaemonClient, SignedOutRunClient>();
        client.InstanceId = fixture.Client.InstanceId;
        fixture.Session.Client = (IDaemonClient)(object)client;

        await Assert.ThrowsAsync<DaemonCommandException>(
            () => fixture.Daemon.PrefillAsync(fixture.Session.Id, appIds: ["10"]));

        var run = Assert.Single(fixture.Session.Runs.Values);
        Assert.Equal("failed", run.Snapshot.State);
        Assert.Equal("auth-lost", run.Snapshot.Reason);
    }

    /// <summary>
    /// A Start the daemon refuses with neither a code nor the sign-in flag stores the typed refusal code, which
    /// the browser shows as "request failed" instead of a blank reason.
    /// </summary>
    [Fact]
    public async Task AStartRefusedWithoutACodeStoresTheRequestFailedReason()
    {
        await using var fixture = await RunFixture.CreateAsync();
        var client = (CodelessRefusalRunClient)(object)DispatchProxy.Create<IDaemonClient, CodelessRefusalRunClient>();
        client.InstanceId = fixture.Client.InstanceId;
        fixture.Session.Client = (IDaemonClient)(object)client;

        await Assert.ThrowsAsync<DaemonCommandException>(
            () => fixture.Daemon.PrefillAsync(fixture.Session.Id, appIds: ["10"]));

        var run = Assert.Single(fixture.Session.Runs.Values);
        Assert.Equal("failed", run.Snapshot.State);
        Assert.Equal("prefill-failed", run.Snapshot.Reason);
    }

    /// <summary>
    /// A sign-out during a scheduled run that never reports its end waits for the schedule's own stall timeout,
    /// not the shorter one set for manual runs.
    /// </summary>
    [Fact]
    public async Task ALogoutDuringAScheduledRunWaitsForTheSchedulesStallTimeout()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        PrefillRunTests.UseStallTimeout(fixture.Daemon, 2);
        var defaults = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        var config = new ScheduledPrefillConfigDto
        {
            Version = defaults.Version,
            MaxServiceRuntime = defaults.MaxServiceRuntime,
            StallTimeout = TimeSpan.FromSeconds(6),
            Steam = defaults.Steam,
            Epic = defaults.Epic,
            Xbox = defaults.Xbox,
            BattleNet = defaults.BattleNet,
            Riot = defaults.Riot,
            PersistenceMode = defaults.PersistenceMode
        };
        PrefillRunTests.SetField(fixture.Daemon, "_stateService", OrchestrationStateService.New(config, 90));
        var client = (RunClient)(object)DispatchProxy.Create<IDaemonClient, RunClient>();
        client.InstanceId = fixture.Client.InstanceId;
        client.CompleteCancellation = false;
        fixture.Session.Client = (IDaemonClient)(object)client;
        await fixture.StartAsync("10", Guid.NewGuid());
        var clock = Stopwatch.StartNew();

        var logout = fixture.Daemon.LogoutPersistentSessionAsync(fixture.Session.Id);
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.False(logout.IsCompleted);

        Assert.False((await logout.WaitAsync(TimeSpan.FromSeconds(10))).LoggedOut);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(8));
    }

    /// <summary>
    /// Clear stored logins on a session whose run never reports its end removes the container and its login once
    /// the stall timeout passes, instead of refusing.
    /// </summary>
    [Fact]
    public async Task ClearLogins_WhileARunNeverEnds_RemovesTheContainerAndItsLogin()
    {
        var database = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prefill_orchestration_{Guid.NewGuid():N}")
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.FullPersistence, steamEnabled: true)), gateway);
        PrefillRunTests.UseStallTimeout(daemon, 2);
        var client = (RunClient)(object)DispatchProxy.Create<IDaemonClient, RunClient>();
        client.CompleteCancellation = false;
        var session = InjectedPersistentSession(daemon, (IDaemonClient)(object)client);
        session.AuthState = DaemonAuthState.Authenticated;
        session.Capabilities = RunClient.Capabilities(client.InstanceId);
        session.ContainerId = "container-a";
        gateway.AddContainer(new FakeContainer { Id = session.ContainerId, Name = SteamPersistentContainerName, Running = true });
        await sessionService.CreateSessionAsync(
            session.Id, session.UserId, session.ContainerId, SteamPersistentContainerName, session.ExpiresAt, DateTime.UtcNow);
        await daemon.PrefillAsync(session.Id, appIds: ["10"], notificationMode: "silent");

        var results = await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(
            new SingleDaemonServiceProvider(daemon), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));

        var steam = Assert.Single(results, result => result.Service == PrefillPlatform.Steam);
        Assert.True(steam.Success);
        Assert.Contains(gateway.Calls, call => call == $"Remove:{session.ContainerId}");
        Assert.Equal(1, gateway.CountOf("RemoveVolume:"));
        Assert.Null(daemon.GetActivePersistentSession());
    }

    private async Task<(TestSteamDaemon Daemon, DaemonSession Session, DaemonRun Run, RecordingContainerGateway Gateway,
        TestDbContextFactory Database, RecordingNotificationProxy Recorder)> StoppableSessionWithARunAsync()
    {
        // Ending a run saves it inside a transaction, which the in-memory store only warns about.
        var database = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prefill_orchestration_{Guid.NewGuid():N}")
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.FullPersistence, steamEnabled: true),
                notifications: notifications),
            gateway);
        var session = InjectedPersistentSession(daemon, new FakeReconnectDaemonClient());
        session.ContainerId = "container-a";
        gateway.AddContainer(new FakeContainer { Id = session.ContainerId, Name = SteamPersistentContainerName, Running = true });
        await sessionService.CreateSessionAsync(
            session.Id, session.UserId, session.ContainerId, SteamPersistentContainerName, session.ExpiresAt, DateTime.UtcNow);
        var runId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var run = new DaemonRun
        {
            PrefillRunId = runId,
            SessionId = session.Id,
            DaemonInstanceId = "instance",
            Options = new DaemonRunOptions(),
            Snapshot = new DaemonRunSnapshot
            {
                OperationId = runId.ToString(),
                DaemonInstanceId = "instance",
                StartedAt = now,
                UpdatedAt = now,
                State = "running"
            }
        };
        await sessionService.CreateRunAsync(run, "manual", CancellationToken.None);
        session.Runs[runId] = run;
        await sessionService.SaveRunAsync(run, run.Snapshot with { Sequence = 1, UpdatedAt = now },
            [new DaemonRunItem { AppId = "10", Sequence = 1, State = "downloading" }], false, CancellationToken.None);
        return (daemon, session, run, gateway, database, (RecordingNotificationProxy)(object)notifications);
    }
}

/// <summary>
/// A daemon client whose next cancel is aborted by its caller before the daemon answers, as when the browser
/// request that sent the cancel is closed.
/// </summary>
internal class CallerAbortRunClient : RunClient
{
    public CancellationTokenSource? AbortCancelFor { get; set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == nameof(IDaemonClient.CancelPrefillAsync) && AbortCancelFor is { } caller)
        {
            AbortCancelFor = null;
            caller.Cancel();
            // The send ends with the caller only when it was handed the caller's token.
            if (args?[2] is CancellationToken sent && sent.IsCancellationRequested)
                return Task.FromCanceled<DaemonRunSnapshot>(sent);
        }
        return base.Invoke(targetMethod, args);
    }
}

/// <summary>
/// A daemon client that refuses every Start the way a daemon answers a command before its login: no error code,
/// only the sign-in flag.
/// </summary>
internal class SignedOutRunClient : RunClient
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        => targetMethod?.Name == nameof(IDaemonClient.PrefillAsync)
            ? Task.FromResult(new PrefillResult { Success = false, RequiresLogin = true })
            : base.Invoke(targetMethod, args);
}

/// <summary>
/// A daemon client that refuses every Start with only an error text, as the Epic daemon's Start refusal does.
/// </summary>
internal class CodelessRefusalRunClient : RunClient
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        => targetMethod?.Name == nameof(IDaemonClient.PrefillAsync)
            ? Task.FromResult(new PrefillResult { Success = false, ErrorMessage = "Start refused" })
            : base.Invoke(targetMethod, args);
}
