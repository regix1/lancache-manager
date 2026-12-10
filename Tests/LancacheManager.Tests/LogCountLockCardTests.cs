using LancacheManager.Core.Interfaces;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// The background service log count does not hold back a removal behind a lock no card names: a removal
/// asked while that count runs either waits on a card naming its blocker or goes on to its work.
/// </summary>
public sealed class LogCountLockCardTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ARemovalAskedWhileTheServiceLogCountRuns_IsNotLeftRunningAtZeroAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: true);
        harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Fast);
        var paths = (CountRunHarness.CountPathResolver)(object)harness.Paths;
        using var countRunning = new ManualResetEventSlim();
        using var countRelease = new ManualResetEventSlim();
        // The log count asks for the log_manager path once it is under way; it waits there until released.
        paths.OnResolve = method =>
        {
            if (method != nameof(IPathResolver.GetRustLogManagerPath))
                return;
            paths.OnResolve = null;
            countRunning.Set();
            countRelease.Wait(Bound);
        };
        var logCounts = Task.Run(() => harness.Service.GetServiceLogCountsAsync());
        Assert.True(countRunning.Wait(Bound), "The service log count never started, so this test proves nothing");
        var launchesBefore = harness.Rust.Launches.Count;

        var request = harness.Controller.ClearServiceCacheAsync("riot", CancellationToken.None, CacheRemovalScope.CacheFiles);
        var answered = await Task.WhenAny(request, Task.Delay(Bound)) == request;
        var waitsOnACard = answered && await request is AcceptedResult { Value: OperationStartResponse { Status: OperationStartStatus.Queued } };
        var reachedItsWork = waitsOnACard || SpinWait.SpinUntil(() => harness.Rust.Launches.Count > launchesBefore, Bound);

        countRelease.Set();
        await Record.ExceptionAsync(() => logCounts);
        await Record.ExceptionAsync(() => request);

        Assert.True(reachedItsWork,
            "A service removal asked while the background service log count held the cache lock neither waited on a " +
            "card naming its blocker nor reached its remover: its card shows it running at 0% with nothing named");
    }
}
