using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// How a prefill run's end reaches the run history and the container card once its session left the live list, and
/// how the runs a restart restores keep their addresses and rows.
/// </summary>
public sealed partial class PrefillContainerOrchestrationTests
{
    /// <summary>
    /// A person stops the first prefill run of a session early. The Stop takes the session off the live list before it
    /// ends the run, also when the container removal fails, and the run history still learns of the end.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFirstRunStoppedEarlyUpdatesTheRunHistory(bool removalFails)
    {
        var (daemon, session, run, gateway, _, recorder) = await StoppableSessionWithARunAsync();
        using var owned = daemon;

        await StopEarlyAsync(daemon, session, run, gateway, removalFails);

        Assert.Contains(recorder.Invocations, invocation =>
            invocation.Method == nameof(ISignalRNotificationService.NotifySessionAsync)
            && (string?)invocation.Args[0] == SignalREvents.PrefillHistoryUpdated
            && (string?)invocation.Args[1]?.GetType().GetProperty("sessionId")?.GetValue(invocation.Args[1]) == session.Id);
    }

    /// <summary>
    /// The same early Stop tells the account holders the run ended, so the persistent container card stops showing it
    /// as downloading.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFirstRunStoppedEarlyEndsTheContainerCardsDownload(bool removalFails)
    {
        var (daemon, session, run, gateway, _, recorder) = await StoppableSessionWithARunAsync();
        using var owned = daemon;

        await StopEarlyAsync(daemon, session, run, gateway, removalFails);

        Assert.Contains(recorder.Invocations, invocation =>
            invocation.Method == nameof(ISignalRNotificationService.NotifySessionAsync)
            && (string?)invocation.Args[0] == SignalREvents.PrefillStateChanged
            && (Guid?)invocation.Args[1]?.GetType().GetProperty("operationId")?.GetValue(invocation.Args[1]) == run.PrefillRunId
            && (string?)invocation.Args[1]?.GetType().GetProperty("state")?.GetValue(invocation.Args[1]) == "canceled");
    }

    /// <summary>
    /// After a restart the restore reads a running run's row, the log ingest then stores the address it measured for
    /// that run and finds no listed run to give it to, and only then does the restore list the run. The run still gets
    /// the measured address, as it does when the ingest stores it after the restore.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARestoredRunKeepsTheAddressTheIngestMeasuredDuringTheRestore(bool storedAfterTheRead)
    {
        const string measuredAddress = "172.17.0.1";
        await using var fixture = await RunFixture.CreateAsync(relational: true);
        var run = await fixture.StartAsync("10");
        Assert.Empty(run.PrefillAddresses);
        var measured = new MeasuredAddresses([run.PrefillRunId],
            new Dictionary<Guid, string> { [run.PrefillRunId] = measuredAddress });
        var runReads = 0;
        var readPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new CleanupCommandGate
        {
            // The first runs read of the restore is the open runs select, the one that returns the running run.
            ReaderFinished = async (command, cancellationToken) =>
            {
                if (storedAfterTheRead && command.CommandText.Contains("\"PrefillRuns\"")
                    && Interlocked.Increment(ref runReads) == 1)
                {
                    readPaused.SetResult();
                    // TaskCompletionSource.Task takes no token
                    await resumeRead.Task.WaitAsync(cancellationToken);
                }
            }
        };
        // A manager restart: a new service takes over the same daemon, whose run is still downloading.
        var restarted = PrefillCacheChangeTests.NewDaemon(
            new DbContextOptionsBuilder<AppDbContext>(fixture.Options).AddInterceptors(gate).Options);
        await using var daemons = new ServiceCollection().AddSingleton<SteamDaemonService>(restarted.Daemon)
            .BuildServiceProvider();
        // The log ingest's two steps, in the order RustLogProcessorService runs them.
        async Task IngestAsync()
        {
            await fixture.History.CommitMeasuredAddressesAsync(measured, CancellationToken.None);
            PrefillDaemonServiceBase.ApplyMeasuredAddresses(daemons, measured.Addresses);
        }
        var session = new DaemonSession
        {
            Id = fixture.Session.Id,
            UserId = fixture.Session.UserId,
            Status = DaemonSessionStatus.Active,
            AuthState = DaemonAuthState.Authenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            Client = fixture.Session.Client
        };
        restarted.Daemon.InjectSession(session);
        var status = await session.Client.GetStatusAsync(CancellationToken.None);

        var restore = restarted.Daemon.RecoverRunsAsync(session, status!, CancellationToken.None);
        if (storedAfterTheRead)
        {
            await readPaused.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await IngestAsync();
            resumeRead.SetResult();
        }
        await restore;
        if (!storedAfterTheRead) await IngestAsync();
        await session.CancellationTokenSource.CancelAsync();

        var restored = Assert.IsType<DaemonRun>(restarted.Daemon.GetRun(session.Id, run.PrefillRunId));
        Assert.Equal([measuredAddress], restored.PrefillAddresses);
    }

    /// <summary>
    /// A manager restart re-adopts a running persistent container. Its run is restored from its row before the session
    /// is registered, and the log ingest stores the run's measured address in between, when it finds no registered
    /// session to give it to. The run still gets the measured address.
    /// </summary>
    [Fact]
    public async Task AReadoptedContainersRunKeepsTheAddressTheIngestMeasuredBeforeRegistration()
    {
        const string measuredAddress = "172.17.0.1";
        await using var database = await TestDatabase.CreateAsync();
        var history = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        var sessionId = await SeedActivePersistentRowAsync(history, DateTime.UtcNow.AddDays(30));
        var runId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await history.CreateRunAsync(new DaemonRun
        {
            PrefillRunId = runId,
            SessionId = sessionId,
            DaemonInstanceId = "instance",
            Options = new DaemonRunOptions(),
            Snapshot = new DaemonRunSnapshot
            {
                OperationId = runId.ToString(),
                DaemonInstanceId = "instance",
                StartedAt = now,
                UpdatedAt = now,
                State = "downloading"
            }
        }, "manual", CancellationToken.None);
        var runsRead = false;
        var sessionReads = 0;
        var readPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new CleanupCommandGate
        {
            // The first session read after the runs read is the re-adoption's own, before the session is registered.
            ReaderFinished = async (command, cancellationToken) =>
            {
                if (command.CommandText.Contains("\"PrefillRuns\"")) runsRead = true;
                else if (runsRead && command.CommandText.Contains("\"PrefillSessions\"")
                    && Interlocked.Increment(ref sessionReads) == 1)
                {
                    readPaused.SetResult();
                    // TaskCompletionSource.Task takes no token
                    await resumeRead.Task.WaitAsync(cancellationToken);
                }
            }
        };
        var gated = new TestDbContextFactory(
            new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(gate).Options);
        var gateway = new RecordingContainerGateway();
        gateway.AddContainer(RunningPersistentContainer(sessionId));
        using var daemon = new TestSteamDaemon(MakeDeps(gated,
            new PrefillSessionService(gated, NullLogger<PrefillSessionService>.Instance),
            Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true)), gateway);
        await using var daemons = new ServiceCollection().AddSingleton<SteamDaemonService>(daemon).BuildServiceProvider();
        var measured = new MeasuredAddresses([runId], new Dictionary<Guid, string> { [runId] = measuredAddress });

        var start = daemon.StartAsync(CancellationToken.None);
        await readPaused.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(SessionsOf(daemon));
        await history.CommitMeasuredAddressesAsync(measured, CancellationToken.None);
        PrefillDaemonServiceBase.ApplyMeasuredAddresses(daemons, measured.Addresses);
        resumeRead.SetResult();
        await start;

        var session = Assert.Single(SessionsOf(daemon).Values);
        var run = Assert.IsType<DaemonRun>(daemon.GetRun(session.Id, runId));
        Assert.Equal([measuredAddress], run.PrefillAddresses);
    }

    /// <summary>
    /// A run the daemon still runs but whose row is gone is adopted, and its new row is saved before the run joins the
    /// session's runs. A save the database refuses leaves the run unlisted, so the next pass adopts it again and saves
    /// its row; a run listed before its save would count as known there and never get a row.
    /// </summary>
    [Fact]
    public async Task AnAdoptionWhoseRowSaveFailsIsAdoptedAgainByTheNextPass()
    {
        await using var fixture = await RunFixture.CreateAsync(relational: true);
        var runId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        fixture.Client.Pages[runId] = new DaemonOperationPage(
            new DaemonRunSnapshot
            {
                OperationId = runId.ToString(),
                DaemonInstanceId = fixture.Client.InstanceId,
                Sequence = 1,
                StartedAt = now,
                UpdatedAt = now,
                State = "downloading",
                SelectionResolved = true,
                TotalApps = 1
            },
            new DaemonRunOptions { AppIds = ["10"] }, true, 1, [new DaemonRunItem { AppId = "10", Sequence = 1 }], null);
        await using (var context = new AppDbContext(fixture.Options))
            await context.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"PrefillRuns\" ADD CONSTRAINT \"RefuseRecoveredRuns\" CHECK (\"Source\" <> 'recovered')");

        await fixture.RefreshAsync();

        Assert.Null(fixture.Daemon.GetRun(fixture.Session.Id, runId));
        await using (var context = new AppDbContext(fixture.Options))
            await context.Database.ExecuteSqlRawAsync("ALTER TABLE \"PrefillRuns\" DROP CONSTRAINT \"RefuseRecoveredRuns\"");

        await fixture.RefreshAsync();

        Assert.NotNull(fixture.Daemon.GetRun(fixture.Session.Id, runId));
        await using var saved = new AppDbContext(fixture.Options);
        Assert.Equal("recovered", (await saved.PrefillRuns.SingleAsync(row => row.Id == runId)).Source);
    }

    private static async Task StopEarlyAsync(TestSteamDaemon daemon, DaemonSession session, DaemonRun run,
        RecordingContainerGateway gateway, bool removalFails)
    {
        if (removalFails) gateway.FailNextRemoveContainer(new IOException("simulated remove failure"));
        var stop = daemon.StopPersistentSessionAsync(session.Id, "admin");
        if (removalFails) await Assert.ThrowsAsync<ServiceUnavailableException>(() => stop);
        else await stop;

        Assert.False(daemon.IsSessionLive(session));
        Assert.Equal("canceled", run.Snapshot.State);
    }
}
