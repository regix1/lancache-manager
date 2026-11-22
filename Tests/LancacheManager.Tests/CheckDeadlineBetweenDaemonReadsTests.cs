using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A reconnecting run's 10 s check gives its time to the daemon. When the check's time runs out while a daemon read
/// waits, or after the daemon answered one read and before the next read starts, the daemon did not answer the
/// check in time: the check fails, and six failed checks end the run. Only time that ran out inside a database step
/// counts nothing. Every place the check's deadline can land is run: while the run's first page read waits, between
/// its two page reads, and inside a database read. In each case the deadline lands there in every check, until the
/// run ends or seven checks have run; a check after those finds the daemon answering at once. A check whose daemon
/// answers its status but a bad page for the run counts one failed check, so the sixth such check ends the run.
/// </summary>
[Collection(nameof(AutoShareCollection))]
public sealed class CheckDeadlineBetweenDaemonReadsTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    public enum DeadlineStep
    {
        WhileAPageReadWaits,
        BetweenTwoPageReads,
        InADatabaseRead
    }

    [Theory]
    [InlineData(DeadlineStep.WhileAPageReadWaits)]
    [InlineData(DeadlineStep.BetweenTwoPageReads)]
    [InlineData(DeadlineStep.InADatabaseRead)]
    public async Task ACheckWhoseTimeRanOutBetweenTwoDaemonReadsCountsAsFailedAsync(DeadlineStep step)
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        await using var fixture = await RunFixture.CreateAsync(persistent: true, cacheStatusClock: clock);
        PrefillRunTests.UseStallTimeout(fixture.Daemon, 3600);
        var client = (DeadlineClient)(object)DispatchProxy.Create<IDaemonClient, DeadlineClient>();
        client.InstanceId = fixture.Client.InstanceId;
        fixture.Session.Client = (IDaemonClient)(object)client;
        var run = await fixture.StartAsync("10");
        // The run's operation comes in two pages, so the check reads the daemon twice for it.
        var firstPage = client.Pages[run.PrefillRunId] with { TotalItems = 2, NextOffset = 1 };
        var secondPage = firstPage with { Items = [new DaemonRunItem { AppId = "20", Sequence = 1 }], NextOffset = null };
        client.ReadPage = (_, offset) => offset == 0 ? firstPage : secondPage;

        // A read with no answer marks the run reconnecting and starts its 10 s checks.
        client.StatusRead = () => Task.FromResult<DaemonStatus?>(null);
        var timers = clock.ActiveTimerCount;
        await fixture.Daemon.GetSessionStatusAsync(fixture.Session.Id);
        await clock.WaitForActiveTimersAsync(timers + 1);
        Assert.True(run.Recovering);

        // From here the daemon answers every status read and lists the run as downloading, and the check's 10 s
        // run out at the chosen step of each of the next seven checks.
        client.StatusRead = null;
        var mover = new DeadlineMover(clock, step, checks: 7);
        client.Mover = mover;
        if (step == DeadlineStep.InADatabaseRead)
        {
            PrefillRunTests.SetField(fixture.Daemon, "_sessionService",
                new PrefillSessionService(new ClockMovingContexts(fixture.Options, mover), NullLogger<PrefillSessionService>.Instance));
        }

        // The first check is due.
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True(SpinWait.SpinUntil(() => run.Completion.Task.IsCompleted || !run.Recovering, Bound * 3),
            $"The run was still reconnecting after {mover.Moves} checks ran out of time {Where(step)}.");

        if (step == DeadlineStep.InADatabaseRead)
        {
            Assert.False(run.Completion.Task.IsCompleted,
                $"A run whose daemon answered every read was ended after {mover.Moves} checks ran out of time {Where(step)}; "
                + "time spent in the database counts no failed check.");
            return;
        }

        Assert.True(run.Completion.Task.IsCompleted,
            $"After {mover.Moves} checks ran out of time {Where(step)} the run was shown downloading again instead of "
            + "ended at the sixth failed check: each of those checks counted nothing, as if its time had gone to the "
            + "database.");
        var ended = await run.Completion.Task;
        Assert.Equal("failed", ended.Snapshot.State);
        Assert.Equal("stalled", ended.Snapshot.Reason);
    }

    [Fact]
    public async Task ACheckWhoseDaemonAnswersABadPageForTheRunCountsOneFailedCheckAsync()
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        await using var fixture = await RunFixture.CreateAsync(persistent: true, cacheStatusClock: clock);
        PrefillRunTests.UseStallTimeout(fixture.Daemon, 3600);
        var run = await fixture.StartAsync("10");

        // A read with no answer marks the run reconnecting and starts its 10 s checks.
        fixture.Client.StatusRead = () => Task.FromResult<DaemonStatus?>(null);
        var timers = clock.ActiveTimerCount;
        await fixture.Daemon.GetSessionStatusAsync(fixture.Session.Id);
        await clock.WaitForActiveTimersAsync(timers + 1);
        Assert.True(run.Recovering);
        // Each count is read against the count after that first read, which may itself have been a check.
        var counted = Volatile.Read(ref run.FailedRecoveryChecks);
        Assert.InRange(counted, 0, 1);

        // From here the daemon answers every status read and lists the run, and answers every read of the run's
        // operation with a page that names another run.
        fixture.Client.StatusRead = null;
        fixture.Client.ReadPage = (_, _) => throw new JsonException("Operation page has a different run identity.");

        for (var check = 1; counted + check < 6; check++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            var expected = counted + check;
            Assert.True(SpinWait.SpinUntil(() => run.Completion.Task.IsCompleted
                || (Volatile.Read(ref run.FailedRecoveryChecks) >= expected && clock.ActiveTimerCount == timers + 1), Bound),
                $"Check {check}, whose daemon answered the status and a bad page for the run, did not finish.");
            Assert.False(run.Completion.Task.IsCompleted,
                $"The run ended after check {check}, with {expected} failed checks; a reconnecting run ends at the sixth.");
            Assert.True(Volatile.Read(ref run.FailedRecoveryChecks) == expected,
                $"After check {check} the run had {Volatile.Read(ref run.FailedRecoveryChecks)} failed checks instead of "
                + $"{expected}: a check whose daemon answered a bad page for the run counts one failed check.");
        }

        // The sixth failed check ends the run.
        clock.Advance(TimeSpan.FromSeconds(10));
        var ended = await run.Completion.Task.WaitAsync(Bound);
        Assert.Equal("failed", ended.Snapshot.State);
        Assert.Equal("stalled", ended.Snapshot.Reason);
    }

    private static string Where(DeadlineStep step) => step switch
    {
        DeadlineStep.WhileAPageReadWaits => "while the run's first page read waited",
        DeadlineStep.BetweenTwoPageReads => "after the daemon answered the run's first page read and before its second read started",
        _ => "inside a database read"
    };

    /// <summary>
    /// Moves the check's clock past its 10 s at one chosen step, once per call at that step, for as many checks as
    /// it is given.
    /// </summary>
    internal sealed class DeadlineMover(CacheStatusClock clock, DeadlineStep step, int checks)
    {
        private int _moves;

        public int Moves => Math.Min(Volatile.Read(ref _moves), checks);

        public bool TryMove(DeadlineStep at)
        {
            if (at != step || Interlocked.Increment(ref _moves) > checks)
                return false;
            clock.Advance(TimeSpan.FromSeconds(10));
            return true;
        }
    }

    /// <summary>
    /// The daemon client whose first page read of a run is where the mover may let the check's time run out: before
    /// the read answers, so the read is cut as a waiting read is, or right after it answered.
    /// </summary>
    internal class DeadlineClient : RunClient
    {
        public DeadlineMover? Mover { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IDaemonClient.GetOperationAsync) && (int)args![2]! == 0 && Mover is { } mover)
            {
                if (mover.TryMove(DeadlineStep.WhileAPageReadWaits))
                {
                    var token = (CancellationToken)args[4]!;
                    return token.IsCancellationRequested
                        ? Task.FromCanceled<DaemonOperationPage>(token)
                        : base.Invoke(targetMethod, args);
                }
                var answer = base.Invoke(targetMethod, args);
                mover.TryMove(DeadlineStep.BetweenTwoPageReads);
                return answer;
            }
            return base.Invoke(targetMethod, args);
        }
    }

    /// <summary>The run history database, where opening a context is where the mover may let the check's time run out.</summary>
    private sealed class ClockMovingContexts(DbContextOptions<AppDbContext> options, DeadlineMover mover) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext()
        {
            mover.TryMove(DeadlineStep.InADatabaseRead);
            return new AppDbContext(options);
        }

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            mover.TryMove(DeadlineStep.InADatabaseRead);
            return Task.FromResult(new AppDbContext(options));
        }
    }
}
