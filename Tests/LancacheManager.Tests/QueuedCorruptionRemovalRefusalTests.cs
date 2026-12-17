using LancacheManager.Configuration;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// A one-service corruption removal that waits behind another job checks the cache-key scheme again when it
/// starts, because the log folder that scheme is read from can change while it waits. When that check refuses (the
/// log folder stopped answering, or its files no longer show one key scheme), nothing was removed, so the waiting
/// card ends Failed with the refusal's own reason. It must not end as a skipped success that names no reason.
/// </summary>
public sealed class QueuedCorruptionRemovalRefusalTests
{
    // The queue puts back a start that reports nothing for up to 300 tries 100 ms apart before it skips the card.
    private static readonly TimeSpan EndWindow = TimeSpan.FromSeconds(120);

    public enum LogFolderChange
    {
        StoppedAnswering,
        MixedKeySchemes
    }

    [Theory]
    [InlineData(LogFolderChange.StoppedAnswering, "errors.logs.mountNotAnswering")]
    [InlineData(LogFolderChange.MixedKeySchemes, "errors.corruption.keySchemeUnavailable")]
    public async Task AQueuedRemovalWhoseLogFolderRefusesAtItsStartEndsFailedWithThatReasonAsync(
        LogFolderChange change,
        string expectedKey)
    {
        // Auto reads the key scheme from the log files, so a per-service log beside access.log makes it mixed.
        await using var fixture = new CorruptionRemovalContractTests.RemovalRun(
            CorruptionDetectionMethod.Structural,
            schemeOverride: DatasourceSchemeOverrideValues.Auto);
        Guid blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        TaskCompletionSource<bool>? mount = null;
        try
        {
            OperationStartResponse parked = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", fixture.ScanId)).Value);
            Assert.Equal(OperationStartStatus.Queued, parked.Status);

            string logPath = fixture.Datasources[0].LogPath;
            if (change == LogFolderChange.StoppedAnswering)
            {
                mount = await StalledCacheMountReasonTests.StallAsync(logPath);
            }
            else
            {
                await File.WriteAllTextAsync(Path.Combine(logPath, "steam-access.log"), "[steam] fixture\n");
            }

            fixture.Tracker.CompleteOperation(blocker, success: true);
            OperationInfo? ended = await StalledCacheMountReasonTests.EndedAsync(fixture.Tracker, parked.OperationId, EndWindow);

            Assert.NotNull(ended);
            Assert.True(
                ended.Status == OperationStatus.Failed && ended.Message == expectedKey,
                $"the waiting removal's log folder changed ({change}) before it started, and its card ended"
                + $" {ended.Status} with \"{ended.Message}\" instead of Failed with \"{expectedKey}\"");
        }
        finally
        {
            mount?.TrySetResult(true);
        }
    }
}
