using LancacheManager.Core.Services;
using LancacheManager.Models;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// Keeping a just-finished count in the background takes two steps (the read answer is put back, then
/// the keep is recorded). A same-service removal that starts and ends at any point around those steps
/// leaves no pre-removal answer for the reopened Count dialog to join.
/// </summary>
public sealed class KeptCountAcrossRemovalTests
{
    [Theory]
    [InlineData("before the answer is put back")]
    [InlineData("between putting the answer back and recording the keep")]
    [InlineData("after the keep is recorded")]
    public async Task AFinishedCountKeptAroundAWholeSameServiceRemoval_IsNotJoinedAfterwardAsync(string removalRuns)
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var countId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant", Service = "riot" },
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "Valorant");
        harness.Service.PublishCount(new CacheManagementService.CacheFileCountState(
            countId, null, 4, 4096, null, ExpiresAt: DateTime.UtcNow.AddHours(1)));
        harness.Tracker.CompleteOperation(countId, success: true);
        // The dialog reads its answer, which moves it to the recently-read list.
        Assert.Equal(4, CacheFileCountContractTests.Status(harness.Controller, countId).CacheFilesFound);

        // The two steps the keep route (CacheController.KeepCacheFileCountInBackground) takes for a finished count.
        if (removalRuns == "before the answer is put back")
            RunWholeRemoval(harness);
        var restored = harness.Service.RestoreRecentlyReadCount(countId, countId);
        if (removalRuns == "between putting the answer back and recording the keep")
            RunWholeRemoval(harness);
        if (restored)
            harness.Service.TryKeepCountInBackground(countId, countId, "named", "riot:valorant", allowRestoredFinished: true);
        if (removalRuns == "after the keep is recorded")
            RunWholeRemoval(harness);

        Assert.True(
            await harness.Service.FindBackgroundCountAsync("named", "riot:valorant") is null,
            $"A same-service removal that ran {removalRuns} left the count taken before it joinable, so the reopened " +
            "Count dialog shows the pre-removal file count");
    }

    private static void RunWholeRemoval(CountRunHarness harness)
    {
        var removal = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (League)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:league", EntityName = "League", Service = "riot" });
        harness.Tracker.CompleteOperation(removal, success: true);
    }
}
