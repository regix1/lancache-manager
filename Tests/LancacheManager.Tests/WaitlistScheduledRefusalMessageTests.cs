using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class WaitlistScheduledRefusalMessageTests
{
    private const string DownloadRefusalKey = "errors.unmappedRemoval.downloadInProgress";
    private const string WaitsForDownloadKey = "management.sections.data.runEvictionScanWaitsForDownload";

    [Theory]
    [InlineData(OperationType.CacheSizeScan, true)]
    [InlineData(OperationType.CacheSizeScan, false)]
    [InlineData(OperationType.GameDetection, true)]
    [InlineData(OperationType.GameDetection, false)]
    public async Task ScheduledScanRefusedAtPromotionRecordsTheWaitsMessageAsync(OperationType type, bool reportRefusal)
    {
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var queue = new OperationWaitlistService(
            tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        var skipped = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        tracker.OperationTerminal += operation =>
        {
            if (operation.Status == OperationStatus.Skipped)
            {
                skipped.TrySetResult(operation);
            }
        };

        Task<Guid?> RefuseAsync() => throw new DownloadInProgressException(
            "A client download is writing to the cache right now. Try again once it finishes.",
            DownloadRefusalKey);

        using var blockerCts = new CancellationTokenSource();
        Guid blockerId = tracker.RegisterOperation(
            OperationType.LogProcessing, "Blocker", blockerCts);
        OperationStartResponse waiting = await queue.EnqueueAsync(
            type,
            ConflictScope.Bulk(),
            "Scan",
            RefuseAsync,
            OperationConflictTestServices.RequestKeyFor(type),
            reportRefusal: reportRefusal);
        Assert.Equal(OperationStartStatus.Queued, waiting.Status);

        tracker.CompleteOperation(blockerId, success: true);

        OperationInfo row = await skipped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(row.SkippedForDownload);
        Assert.Equal(WaitsForDownloadKey, row.Message);
    }

    [Fact]
    public async Task NonScheduledWaiterRefusedAtPromotionKeepsItsRefusalKeyAsync()
    {
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var queue = new OperationWaitlistService(
            tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        var skipped = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        tracker.OperationTerminal += operation =>
        {
            if (operation.Status == OperationStatus.Skipped)
            {
                skipped.TrySetResult(operation);
            }
        };

        Task<Guid?> RefuseAsync() => throw new DownloadInProgressException(
            "A client download is writing to the cache right now. Try again once it finishes.",
            DownloadRefusalKey);

        using var blockerCts = new CancellationTokenSource();
        Guid blockerId = tracker.RegisterOperation(
            OperationType.LogProcessing, "Blocker", blockerCts);
        OperationStartResponse waiting = await queue.EnqueueAsync(
            OperationType.CorruptionDetection,
            ConflictScope.Bulk(),
            "Corruption Detection",
            RefuseAsync,
            OperationConflictTestServices.RequestKeyFor(OperationType.CorruptionDetection),
            reportRefusal: false);
        Assert.Equal(OperationStartStatus.Queued, waiting.Status);

        tracker.CompleteOperation(blockerId, success: true);

        OperationInfo row = await skipped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(row.SkippedForDownload);
        Assert.Equal(DownloadRefusalKey, row.Message);
    }
}
