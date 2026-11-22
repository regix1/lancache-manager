using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A cache clear's operation ends when its files are deleted, and the repair that runs after it deletes every prefill
/// "Cached" record. A Steam prefill run started in between would have its records deleted by that repair, or record
/// games whose files the clear deleted, so a Start is refused until the repair ends. The prefill daemon is
/// RunFixture's (PrefillRunTests.cs), reading a tracker that holds the ended clear.
/// </summary>
public sealed class CacheClearRepairBesidePrefillStartTests
{
    [Fact]
    public async Task APrefillStartWaitsOutAClearsRepairAsync()
    {
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        await using var prefill = await RunFixture.CreateAsync();
        PrefillRunTests.SetField(prefill.Daemon, "_operationTracker", tracker);

        // The clear saved its outcome, which starts its repair, and then ended its operation.
        var clearId = tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clearing", new CancellationTokenSource());
        tracker.BeginRepair(clearId);
        tracker.CompleteOperation(clearId, success: true);

        try
        {
            await prefill.StartAsync("10");
        }
        catch (ConflictException)
        {
            // The app answers this refusal as a 409; the daemon is called directly here, so it arrives thrown.
        }
        Assert.True(prefill.Client.StartCount == 0,
            "a Steam prefill start asked for while a cache clear's repair ran was sent to the daemon, so the repair "
            + "deletes the Cached records of games that run downloads");

        tracker.EndRepair(clearId, null);
        await prefill.StartAsync("10");
        Assert.Equal(1, prefill.Client.StartCount);
    }
}
