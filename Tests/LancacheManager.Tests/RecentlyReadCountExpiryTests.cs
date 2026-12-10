using LancacheManager.Core.Services;
using LancacheManager.Models;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// A finished count answer the dialog has read stays restorable only for the short recently-read
/// lifetime, even while the hour stored with the count has not ended.
/// </summary>
public sealed class RecentlyReadCountExpiryTests
{
    [Fact]
    public async Task RestoreRecentlyReadCount_RefusesAnAnswerReadLongerAgoThanTheRecentlyReadLifetimeAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        CacheScanGateHarness.SetField(harness.Service, "_recentlyReadAnswerLifetime", TimeSpan.FromMilliseconds(100));

        var countId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant" },
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "Valorant");
        harness.Service.PublishCount(new CacheManagementService.CacheFileCountState(
            countId, null, 4, 4096, null, ExpiresAt: DateTime.UtcNow.AddHours(1)));
        harness.Tracker.CompleteOperation(countId, success: true);

        // The status read moves the answer to the recently-read list.
        Assert.Equal(4, CacheFileCountContractTests.Status(harness.Controller, countId).CacheFilesFound);
        await Task.Delay(TimeSpan.FromMilliseconds(400));

        Assert.False(harness.Service.RestoreRecentlyReadCount(countId, countId));
    }
}
