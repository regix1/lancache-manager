using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// The count of a service with no logged downloads walks the whole cache, as a full detection does, so it
/// does not start beside a running full detection or eviction scan: the two walks would share the disk.
/// </summary>
public sealed class NoLogCountBesideFullWalkTests
{
    [Theory]
    [InlineData(OperationType.GameDetection)]
    [InlineData(OperationType.EvictionScan)]
    public async Task ANoLogServiceCountAskedDuringAFullCacheWalk_DoesNotStartBesideItAsync(OperationType fullWalk)
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: true);
        harness.StateService.SetGameDetectionLastFullScan(DateTime.UtcNow);
        harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);
        harness.Tracker.RegisterOperation(fullWalk, $"Running {fullWalk}", new CancellationTokenSource());

        // No log row names epic, so its count takes the whole-cache unmapped walk.
        var answer = Assert.IsType<AcceptedResult>(
            await harness.Controller.StartServiceCacheFileCountAsync("epic", CancellationToken.None));

        Assert.True(
            answer.Value is OperationStartResponse { Status: OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning },
            $"The epic count, a whole-cache walk, started beside the running {fullWalk} " +
            $"(answer {answer.Value?.GetType().Name}), so two full walks share the cache disk");
    }
}
