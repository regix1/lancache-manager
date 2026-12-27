using System.Runtime.CompilerServices;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheScanGateHarness;

namespace LancacheManager.Tests;

/// <summary>
/// A scan parked behind another job asks the download gate again when it is promoted. When the gate
/// refuses (a client download writing to the cache, or a download tracker that has not reported yet),
/// a cache-reading scan that the schedule holds ends skipped on the waits key, while corruption
/// detection ends skipped on the refusal's own key.
/// </summary>
public sealed class ScanDeclineReasonKeyTests
{
    private const string DownloadInProgressKey = "errors.unmappedRemoval.downloadInProgress";
    private const string TrackerNotReportedKey = "errors.unmappedRemoval.trackerNotReported";
    private const string WaitsForDownloadKey = "management.sections.data.runEvictionScanWaitsForDownload";

    [Theory]
    [InlineData(OperationType.CacheSizeScan, false, WaitsForDownloadKey)]
    [InlineData(OperationType.GameDetection, false, WaitsForDownloadKey)]
    [InlineData(OperationType.CorruptionDetection, false, DownloadInProgressKey)]
    [InlineData(OperationType.CacheSizeScan, true, WaitsForDownloadKey)]
    [InlineData(OperationType.GameDetection, true, WaitsForDownloadKey)]
    [InlineData(OperationType.CorruptionDetection, true, TrackerNotReportedKey)]
    public async Task APromotedScanTheGateRefusesEndsSkippedOnItsKeyAsync(
        OperationType type, bool trackerUnreported, string expectedKey)
    {
        var snapshot = new DownloadSpeedSnapshot();
        var speedTracker = TrackerWith(snapshot, []);
        var gate = GateOver(speedTracker);
        var (name, start) = ScanStart(type, gate);

        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var queue = new OperationWaitlistService(
            tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        using var blockerCts = new CancellationTokenSource();
        var blockerId = tracker.RegisterOperation(OperationType.LogProcessing, "Blocker", blockerCts);

        OperationStartResponse waiting = await queue.EnqueueAsync(type, ConflictScope.Bulk(), name, start,
            OperationConflictTestServices.RequestKeyFor(type));
        Assert.Equal(OperationStartStatus.Queued, waiting.Status);

        // The gate turns the scan away only after the request was parked, so only the re-check at
        // promotion sees it.
        if (trackerUnreported)
        {
            SetField(speedTracker, "_unreportedSinceUtc", DateTime.UtcNow);
        }
        else
        {
            MakeBusy(snapshot);
        }

        tracker.CompleteOperation(blockerId, success: true);
        OperationInfo row = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(tracker, waiting.OperationId);

        Assert.Equal(OperationStatus.Skipped, row.Status);
        Assert.Equal(expectedKey, row.Message);
    }

    private static (string Name, Func<Task<Guid?>> Start) ScanStart(OperationType type, CacheScanGate gate)
    {
        switch (type)
        {
            case OperationType.CacheSizeScan:
            {
                var service = (CacheManagementService)RuntimeHelpers.GetUninitializedObject(typeof(CacheManagementService));
                SetField(service, "_logger", NullLogger<CacheManagementService>.Instance);
                SetField(service, "_cacheScanGate", gate);
                return ("Cache File Scan",
                    () => service.StartCacheSizeScanInBackgroundAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual)));
            }
            case OperationType.GameDetection:
            {
                var service = (GameCacheDetectionService)RuntimeHelpers.GetUninitializedObject(typeof(GameCacheDetectionService));
                SetField(service, "_cacheScanGate", gate);
                return ("Game Detection",
                    () => service.StartDetectionAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual), incremental: true));
            }
            default:
            {
                var service = (CorruptionDetectionService)RuntimeHelpers.GetUninitializedObject(typeof(CorruptionDetectionService));
                SetField(service, "_cacheScanGate", gate);
                return ("Corruption Detection",
                    async () => (Guid?)await service.StartDetectionAsync());
            }
        }
    }
}
