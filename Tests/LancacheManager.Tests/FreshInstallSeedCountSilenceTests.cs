using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;

namespace LancacheManager.Tests;

/// <summary>
/// At an install's first start the live monitor counts the lines already in each datasource's logs while it holds the
/// logs. A count child that blocks on a stalled log mount prints nothing and uses no CPU time; it must be stopped the
/// way the Logs page's own count is, so the start ends, the datasource stays pending for the next run, and the logs are
/// free for the next log step instead of held for as long as the mount stays stalled.
/// </summary>
public sealed class FreshInstallSeedCountSilenceTests
{
    /// <summary>Room for the start around one count.</summary>
    private static readonly TimeSpan StartWindow = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task ASilentFirstStartCountReleasesTheLogsAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 3)));
        var mountAnswers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Stands in for the count child on a stalled mount: started under the log count's silence limit, it is stopped
        // with the silence reason, as RustProcessHelper stops a child that prints nothing and uses no CPU time; started
        // with no limit, it waits as long as the mount does.
        fixture.RustHelper.CountHandler = async (_, cancellationToken) =>
        {
            if (RustProcessHelper.ChildSilenceLimit.Value == RustProcessHelper.LogCountSilenceLimit)
            {
                throw new ServiceUnavailableException("log_manager wrote no progress and used no CPU time, so it was stopped")
                {
                    StageKey = RustProcessHelper.SilenceStopStageKey
                };
            }

            // TaskCompletionSource.Task takes no token
            await mountAnswers.Task.WaitAsync(cancellationToken);
            return new LogLineCountResult(3, 1, new Dictionary<string, long> { ["access.log"] = 3 });
        };
        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);

        Task start = Task.Run(monitor.RunStartupAsync);
        try
        {
            await Task.WhenAny(start, Task.Delay(StartWindow));
            Task logsFree = fixture.RepairOwner.WaitForLogStepAsync(active: false, CancellationToken.None);
            bool freed = await Task.WhenAny(logsFree, Task.Delay(TimeSpan.FromSeconds(1))) == logsFree;
            bool pending = fixture.State.IsLogSeedPending("alpha");

            Assert.True(
                start.IsCompleted && freed && pending,
                $"with the first start's line count blocked on a stalled log mount, {StartWindow.TotalSeconds:0} s later the"
                + $" start had ended: {start.IsCompleted}, the logs were free for the next log step: {freed}, and alpha"
                + $" still waited for its first count: {pending}. So a log removal or a Process pass waits for as long as"
                + " the mount stays stalled");
        }
        finally
        {
            mountAnswers.TrySetResult();
            await Record.ExceptionAsync(() => start.WaitAsync(StartWindow));
        }
    }
}
