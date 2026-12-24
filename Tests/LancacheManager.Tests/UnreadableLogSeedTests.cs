using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Tests;

/// <summary>
/// A log whose line count fails during fresh-install seeding is not a 0-line log: the datasource
/// must stay pending so a later pass seeds it instead of importing old history from line 0.
/// </summary>
public sealed class UnreadableLogSeedTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task FailedFirstInstallLineCountKeepsDatasourcePendingAsync()
    {
        using LogsControllerRustFileOperationsTests.ControllerFixture fixture = new(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("line\n", 6)),
            CancellationToken.None);
        fixture.RustHelper.CountHandler = (_, _) =>
            throw new RustProcessException("log_service_manager", 1, "count failed", "count-lines");
        StalledLogMountLiveMonitorTests.MonitorRuns monitor = new(fixture);

        // RunStartupAsync takes no token; WaitAsync bounds the wait.
        await monitor.RunStartupAsync().WaitAsync(WaitLimit, CancellationToken.None);

        Assert.True(
            fixture.State.IsLogSeedPending("alpha"),
            "alpha was settled after count-lines failed, so the next tick imports existing history from line 0");
        Assert.Empty(fixture.State.GetLogSourcePositions("alpha"));
    }
}
