using System.Diagnostics;
using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A run whose daemon cannot be reached reconnects until six 10 s checks in a row fail. Only those checks count
/// toward the six: other reads, a stop the daemon refuses, a daemon call that never answers and a database outage
/// must not end a run sooner or end a run its daemon is still downloading.
/// </summary>
[Collection(nameof(AutoShareCollection))]
public sealed class ReconnectingRunCheckTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(0, 0, false)]
    [InlineData(2, 2, true)]
    [InlineData(2, 2, false)]
    [InlineData(4, 4, true)]
    [InlineData(4, 4, false)]
    [InlineData(0, 4, true)]
    [InlineData(4, 0, true)]
    [InlineData(1, 3, true)]
    [InlineData(3, 1, true)]
    public async Task AReconnectingRunEndsAtTheSixthCheckWhenOtherReadsFailBetweenChecksAsync(
        int dropAfterChecks, int endAfterChecks, bool dropFirst)
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        await using var fixture = await RunFixture.CreateAsync(persistent: true, cacheStatusClock: clock);
        PrefillRunTests.UseStallTimeout(fixture.Daemon, 3600);
        var a = await fixture.StartAsync("10");
        var b = await fixture.StartAsync("20");
        var reads = 0;
        var failAtOnce = 1;
        // A read the test sends fails at once, as a read after a dropped socket does; a check's read never answers
        // and is cut when the next check is due.
        fixture.Client.StatusRead = () =>
        {
            Interlocked.Increment(ref reads);
            return Volatile.Read(ref failAtOnce) == 1
                ? Task.FromResult<DaemonStatus?>(null)
                : new TaskCompletionSource<DaemonStatus?>().Task;
        };
        var timers = clock.ActiveTimerCount;
        // The page's read marks both runs reconnecting and starts their check.
        await fixture.Daemon.GetSessionStatusAsync(fixture.Session.Id);
        await clock.WaitForActiveTimersAsync(timers + 1);
        Volatile.Write(ref failAtOnce, 0);
        var expectedReads = 1;

        async Task FailOtherReadsAsync(int failedChecks)
        {
            var steps = dropFirst ? new[] { "drop", "end" } : new[] { "end", "drop" };
            foreach (var step in steps)
            {
                if (step == "drop" && failedChecks != dropAfterChecks) continue;
                if (step == "end" && failedChecks != endAfterChecks) continue;
                Volatile.Write(ref failAtOnce, 1);
                if (step == "drop")
                    // The read a dropped socket sends.
                    await fixture.Daemon.RefreshRunsAsync(fixture.Session.Id);
                else
                    // The person ends run A by hand, which sends a read afterwards.
                    Assert.True(await fixture.Daemon.EndReconnectingRunAsync(fixture.Session.Id, a.PrefillRunId));
                Volatile.Write(ref failAtOnce, 0);
                expectedReads++;
            }
        }

        for (var check = 1; check <= 6; check++)
        {
            // Check `check` starts its read; the checks before it have failed.
            clock.Advance(TimeSpan.FromSeconds(10));
            expectedReads++;
            Assert.True(SpinWait.SpinUntil(() => b.Completion.Task.IsCompleted
                || (Volatile.Read(ref reads) == expectedReads && clock.ActiveTimerCount == timers + 1), Bound),
                $"The check after {check - 1} failed checks did not start its read.");
            Assert.False(b.Completion.Task.IsCompleted,
                $"Run B ended after {check - 1} failed 10 s checks; a reconnecting run ends at the sixth.");
            await FailOtherReadsAsync(check - 1);
        }
        Assert.Equal("canceled", (await a.Completion.Task.WaitAsync(Bound)).Snapshot.State);
        // The sixth check's read is cut.
        clock.Advance(TimeSpan.FromSeconds(10));

        var ended = await b.Completion.Task.WaitAsync(Bound);
        Assert.Equal("failed", ended.Snapshot.State);
        Assert.Equal("stalled", ended.Snapshot.Reason);
    }

    [Fact]
    public async Task ARefusedStopForARunEndedHereLeavesTheOtherRunDownloadingAsync()
    {
        await using var fixture = await RunFixture.CreateAsync();
        var client = (ScriptedRunClient)(object)DispatchProxy.Create<IDaemonClient, ScriptedRunClient>();
        client.InstanceId = fixture.Client.InstanceId;
        fixture.Session.Client = (IDaemonClient)(object)client;
        var a = await fixture.StartAsync("10");
        var b = await fixture.StartAsync("20");
        // The flags a dropped socket leaves, on the session and on run A only.
        fixture.Session.Recovering = true;
        a.Recovering = true;
        // The daemon still runs A and refuses the stop for it, as when it pruned the operation between its status
        // and the stop.
        client.CompleteCancellation = false;
        client.AfterCancel = _ => Task.FromException(new DaemonCommandException("operation-not-found"));

        // The person ends A here. The read that End sends is held off so the test runs that pass itself.
        await fixture.Session.RecoveryWork.WaitAsync();
        try
        {
            Assert.True(await fixture.Daemon.EndReconnectingRunAsync(fixture.Session.Id, a.PrefillRunId).WaitAsync(Bound));
        }
        finally { fixture.Session.RecoveryWork.Release(); }
        Assert.Equal("canceled", (await a.Completion.Task.WaitAsync(Bound)).Snapshot.State);

        // The daemon answers: it lists A as running, so A is told to stop, and B as downloading.
        await fixture.Daemon.RefreshRunsAsync(fixture.Session.Id).WaitAsync(Bound);

        Assert.Contains(a.PrefillRunId, client.Canceled);
        var page = DaemonSessionDto.FromSession(fixture.Session);
        Assert.False(page.Runs.Single(run => run.RunId == b.PrefillRunId).Recovering,
            "Run B, which its daemon is downloading, is shown reconnecting after the daemon refused the stop for run A.");
        Assert.False(page.Recovering,
            "The session is shown reconnecting after the daemon refused the stop for run A, so new Starts are refused.");
        Assert.True((await fixture.StartAsync("30")).IsActive);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReconnectingRunEndsAtTheSixthCheckWhenADaemonCallAfterTheStatusNeverAnswersAsync(
        bool unknownOperation)
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        await using var fixture = await RunFixture.CreateAsync(persistent: true, cacheStatusClock: clock);
        PrefillRunTests.UseStallTimeout(fixture.Daemon, 3600);
        var client = (ScriptedRunClient)(object)DispatchProxy.Create<IDaemonClient, ScriptedRunClient>();
        client.InstanceId = fixture.Client.InstanceId;
        fixture.Session.Client = (IDaemonClient)(object)client;
        var run = await fixture.StartAsync("10");
        client.StatusRead = () => Task.FromResult<DaemonStatus?>(null);
        var timers = clock.ActiveTimerCount;
        await fixture.Daemon.GetSessionStatusAsync(fixture.Session.Id);
        await clock.WaitForActiveTimersAsync(timers + 1);
        Assert.True(run.Recovering);

        // From here the daemon answers every status read, and the operation read that follows waits on a
        // reconnect to a container that stopped: it ends only when the token it was given ends. With
        // `unknownOperation` the daemon also lists a run this app does not know, whose read is the one that waits.
        var unknown = new DaemonRunSnapshot
        {
            OperationId = Guid.NewGuid().ToString(),
            DaemonInstanceId = client.InstanceId,
            Sequence = 1,
            StartedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            State = "downloading",
            SelectionResolved = true,
            TotalApps = 1
        };
        client.StatusRead = () =>
        {
            var status = client.Advertised();
            status.ReadStamp = Stopwatch.GetTimestamp();
            var operations = client.Pages.Values.Select(page => page.Operation).ToList();
            if (unknownOperation) operations.Add(unknown);
            status.ActiveOperations = operations;
            return Task.FromResult<DaemonStatus?>(status);
        };
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.PageHold = hold;

        var steps = 0;
        try
        {
            // The first step starts the first check; each later one is due 10 s after the check before it started.
            while (steps < 7 && !run.Completion.Task.IsCompleted)
            {
                // A check holds a timer while it waits on the daemon; a check with none armed waits on a call no
                // timer ends.
                if (!SpinWait.SpinUntil(() => clock.ActiveTimerCount > timers || run.Completion.Task.IsCompleted, Bound))
                    break;
                clock.Advance(TimeSpan.FromSeconds(10));
                steps++;
            }

            Assert.True(SpinWait.SpinUntil(() => run.Completion.Task.IsCompleted, Bound),
                $"The run was still reconnecting {steps * 10} s after its check started: a daemon call after the "
                + "answered status held the check past its 10 s, so it never reached its sixth failed check.");
        }
        finally
        {
            // A read the test still holds ends as the daemon client's own reply bound ends one, canceled. The pass
            // that the run's end starts reads the unknown operation with no token of its own and would otherwise
            // keep the session's recovery lease past the test.
            hold.TrySetCanceled();
        }
        var ended = await run.Completion.Task;
        Assert.Equal("failed", ended.Snapshot.State);
        Assert.Equal("stalled", ended.Snapshot.Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReconnectCheckEndsWithinItsTenSecondsWhenTheDaemonNeverAnswersAStopAsync(bool endedHere)
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        await using var fixture = await RunFixture.CreateAsync(persistent: true, cacheStatusClock: clock);
        PrefillRunTests.UseStallTimeout(fixture.Daemon, 3600);
        var client = (ScriptedRunClient)(object)DispatchProxy.Create<IDaemonClient, ScriptedRunClient>();
        client.InstanceId = fixture.Client.InstanceId;
        fixture.Session.Client = (IDaemonClient)(object)client;
        var a = await fixture.StartAsync("10");
        await fixture.StartAsync("20");
        // With `endedHere`, run A is ended here while its daemon cannot be reached and the daemon still runs it, so
        // the check's pass tells the daemon to stop it; otherwise A carries a cancel the daemon never had, which the
        // pass sends after reading A.
        if (!endedHere) a.CancelRequested = true;
        client.StatusRead = () => Task.FromResult<DaemonStatus?>(null);
        var timers = clock.ActiveTimerCount;
        await fixture.Daemon.GetSessionStatusAsync(fixture.Session.Id);
        await clock.WaitForActiveTimersAsync(timers + 1);
        if (endedHere)
            Assert.True(await fixture.Daemon.EndReconnectingRunAsync(fixture.Session.Id, a.PrefillRunId));

        // From here the daemon answers every status read and never answers a stop: the stop waits on a reconnect to
        // a container that stopped, and ends only when the token it was given ends.
        client.StatusRead = null;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.CancelHold = hold;
        bool ended;
        try
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            await client.StopReached.Task.WaitAsync(Bound);
            // The check's pass holds the session's recovery lease while it waits on the stop.
            var passEnded = fixture.Session.RecoveryWork.WaitAsync(Bound);
            Assert.False(passEnded.IsCompleted);

            clock.Advance(TimeSpan.FromSeconds(10));

            ended = await passEnded;
            if (ended) fixture.Session.RecoveryWork.Release();
        }
        finally
        {
            // A stop the test still holds ends as the daemon client's own reply bound ends one, canceled, so no pass
            // keeps the session's recovery lease past the test.
            hold.TrySetCanceled();
        }
        Assert.True(ended,
            "The check still waited on a stop the daemon never answered 10 s after the check started; a check ends "
            + "within its 10 s.");
    }

    [Theory]
    [InlineData("sweepFirst")]
    [InlineData("checkFirst")]
    [InlineData("insideCheck")]
    public async Task ADatabaseOutageDuringChecksTheDaemonAnswersEndsNoRunAsync(string databaseReturns)
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        await using var fixture = await RunFixture.CreateAsync(persistent: true, cacheStatusClock: clock);
        PrefillRunTests.UseStallTimeout(fixture.Daemon, 3600);
        var run = await fixture.StartAsync("10");
        var database = new SwitchableDbContextFactory();
        database.Recover(new TestDbContextFactory(fixture.Options));
        PrefillRunTests.SetField(fixture.Daemon, "_sessionService",
            new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance));
        // A read with no answer marks the run reconnecting and starts its 10 s check.
        fixture.Client.StatusRead = () => Task.FromResult<DaemonStatus?>(null);
        var timers = clock.ActiveTimerCount;
        await fixture.Daemon.GetSessionStatusAsync(fixture.Session.Id);
        await clock.WaitForActiveTimersAsync(timers + 1);
        // From here the daemon answers every read and keeps downloading the run, and the database is down.
        fixture.Client.StatusRead = null;
        database.Fail();

        void RunOneCheck()
        {
            var before = database.CreateCount;
            clock.Advance(TimeSpan.FromSeconds(10));
            // The check has read the database and armed the next check, or no check runs any more.
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref fixture.Session.RecoveryChecksRunning) == 0
                || (database.CreateCount > before && clock.ActiveTimerCount == timers + 1), Bound),
                "A check did not finish.");
        }

        var checksWhileDown = databaseReturns == "insideCheck" ? 5 : 7;
        for (var check = 1; check <= checksWhileDown; check++)
            RunOneCheck();
        Assert.False(run.Completion.Task.IsCompleted);

        switch (databaseReturns)
        {
            case "sweepFirst":
                database.Recover(new TestDbContextFactory(fixture.Options));
                await fixture.Daemon.ProcessSessionExpiryAsync(clock.GetUtcNow().UtcDateTime);
                Assert.False(run.Completion.Task.IsCompleted,
                    "The minute sweep ended a run whose daemon answered every check, once the database came back.");
                RunOneCheck();
                break;
            case "checkFirst":
                database.Recover(new TestDbContextFactory(fixture.Options));
                RunOneCheck();
                await fixture.Daemon.ProcessSessionExpiryAsync(clock.GetUtcNow().UtcDateTime);
                break;
            default:
                // The test holds the run, so the sixth check waits between its failed database read and any end of
                // the run, and the database comes back there.
                await run.PrefillWork.WaitAsync();
                try
                {
                    RunOneCheck();
                    database.Recover(new TestDbContextFactory(fixture.Options));
                }
                finally { run.PrefillWork.Release(); }
                RunOneCheck();
                break;
        }

        Assert.True(SpinWait.SpinUntil(() => !run.Recovering || run.Completion.Task.IsCompleted, Bound),
            "The run was still reconnecting after a check that the daemon and the database both answered.");
        Assert.False(run.Completion.Task.IsCompleted,
            "A run its daemon kept downloading was ended after a database outage during its checks.");
        Assert.True(run.IsActive);
        Assert.DoesNotContain(run.PrefillRunId, fixture.Client.Canceled);
    }
}
