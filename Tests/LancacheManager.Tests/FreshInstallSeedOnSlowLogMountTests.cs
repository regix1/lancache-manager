using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;

namespace LancacheManager.Tests;

/// <summary>
/// At an install's first start the live monitor sets each datasource's log positions to the end of the logs already on
/// disk, so the live import reads only lines written after the install. A log mount that answers more slowly than the
/// mount's answer limit at that start must not lose that: once the mount answers, the history already on disk is still
/// skipped instead of imported from line 1.
/// </summary>
public sealed class FreshInstallSeedOnSlowLogMountTests
{
    /// <summary>One mount answer limit for the start's slow read, with room for the start around it.</summary>
    private static readonly TimeSpan AnswerWindow = LogMount.AnswerLimit + TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AFirstStartOnASlowLogMountStillSkipsTheLogHistoryAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 3)));
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(3, 1, new Dictionary<string, long> { ["access.log"] = 3 }));
        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);

        // The listing of alpha's logs is held on the mount, so the start's read of the mount answers late.
        using var mountAnswers = new ManualResetEventSlim();
        Thread slowListing = StalledLogMountRouteTests.HoldRefreshLock(
            fixture.Datasources.GetDatasource("alpha")!,
            mountAnswers);
        Task start = Task.Run(monitor.RunStartupAsync);
        try
        {
            await Task.WhenAny(start, Task.Delay(AnswerWindow));
        }
        finally
        {
            mountAnswers.Set();
            slowListing.Join();
        }

        await Record.ExceptionAsync(() => start.WaitAsync(AnswerWindow));
        Exception? lastTick = await TickOnceTheMountAnswersAsync(monitor);

        IReadOnlyDictionary<string, long> positions = fixture.State.GetLogSourcePositions("alpha");
        Assert.True(
            positions.GetValueOrDefault("access.log") == 3,
            "after a fresh install's first start on a log mount that answered after its "
            + $"{LogMount.AnswerLimit.TotalSeconds:0} s limit (start {start.Status}), and a run of the monitor's schedule once"
            + $" the mount answered ({lastTick?.GetType().Name ?? "ended"}), alpha's saved log positions are"
            + $" [{string.Join(", ", positions.Select(position => $"{position.Key}={position.Value}"))}] instead of the end"
            + " of its log (access.log=3), so the live import reads the whole log history from line 1");
    }

    /// <summary>
    /// Runs the monitor's schedule the way its one-second ticks do: a run that still finds the start's late read on the
    /// mount ends with the mount's reason, and the next run reads again. Returns how the last run ended.
    /// </summary>
    private static async Task<Exception?> TickOnceTheMountAnswersAsync(StalledLogMountLiveMonitorTests.MonitorRuns monitor)
    {
        DateTime deadline = DateTime.UtcNow + AnswerWindow;
        while (true)
        {
            Exception? ended = await Record.ExceptionAsync(() => monitor.RunAsync().WaitAsync(AnswerWindow));
            if (ended is not ServiceUnavailableException || DateTime.UtcNow >= deadline)
            {
                return ended;
            }

            await Task.Delay(100);
        }
    }
}
