using System.Reflection;
using LancacheManager.Core.Interfaces;
using static LancacheManager.Tests.StalledLogMountBackgroundReadsTests;

namespace LancacheManager.Tests;

/// <summary>
/// While the log mount is stalled, the directory permission monitor's run gives up on the mount after its limit and
/// is retried. A read the mount never answers keeps its thread blocked, so each retry that starts its own read of
/// the same folder leaves one more thread blocked for as long as the stall lasts. A later run must wait on the read
/// already blocked instead of blocking another thread.
/// </summary>
public sealed class StalledLogMountMonitorThreadsTests
{
    private static readonly TimeSpan RunBound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task RepeatedPermissionRunsOnAStalledLogMountBlockOnlyOneThreadAsync()
    {
        using var scene = new MountScene("beta");
        var monitor = new MonitorRuns(scene, DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>());
        scene.StallLogsWriteCheck("beta", 1, andEveryLater: true);

        const int runs = 2;
        var unended = 0;
        for (var run = 1; run <= runs; run++)
        {
            var attempt = Task.Run(monitor.RunAsync);
            await Record.ExceptionAsync(() => attempt.WaitAsync(RunBound));
            if (!attempt.IsCompleted)
            {
                unended++;
            }
        }

        Assert.True(
            unended == 0,
            $"{unended} of {runs} permission runs on the stalled mount did not end within {RunBound.TotalSeconds:0} s");
        Assert.True(
            scene.WaitingReads <= 1,
            $"after {runs} permission runs on the stalled log mount, {scene.WaitingReads} reads of the same logs folder "
            + "each still hold a blocked thread, so the monitor leaves one more blocked thread on every retry while the "
            + "stall lasts");
    }
}
