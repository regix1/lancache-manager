using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    /// <summary>
    /// A persistent session stopped while its run downloads keeps that run going until its container is gone, so a
    /// game removal or cache clear asked for in that window waits on its card, as it does beside a stopping
    /// temporary session, instead of starting beside the download.
    /// </summary>
    [Fact]
    public async Task ARemovalAskedForWhileAPersistentSessionWithARunIsStoppingWaits()
    {
        var (daemon, session, run, gateway, _, _) = await StoppableSessionWithARunAsync();
        using var owned = daemon;
        var wrong = new List<string>();

        if (Record.Exception(() => daemon.BlockWhileRunning(ConflictScope.Bulk())) is not OperationBlockedException)
        {
            wrong.Add("before the Stop: a removal was admitted beside the running prefill");
        }

        gateway.HoldKillContainer = true;
        var stop = daemon.StopPersistentSessionAsync(session.Id, "admin");
        await gateway.KillContainerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The container is not gone yet and the run has not been ended: the daemon is still downloading.
        var runStillGoing = run.IsActive;
        var answer = Record.Exception(() => daemon.BlockWhileRunning(ConflictScope.Bulk()));
        gateway.ReleaseKillContainer.TrySetResult();
        await Record.ExceptionAsync(async () => await stop.WaitAsync(TimeSpan.FromSeconds(30)));

        if (!runStillGoing)
        {
            wrong.Add("during the Stop's container teardown: the run had already ended before its container was gone");
        }
        if (answer is not OperationBlockedException)
        {
            wrong.Add("during the Stop's container teardown: a removal was admitted while the stopping session's run "
                + $"was still active ({answer?.GetType().Name ?? "admitted"})");
        }

        Assert.True(wrong.Count == 0, "removal gate beside a stopping persistent session: " + string.Join("; ", wrong));
    }
}
