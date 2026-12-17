using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A removal, clear, or force stop whose repair outcome is already saved must still reach its
/// terminal state when state.json cannot be written during the post-run cache-scan update, while
/// still marking the cached scan outdated. Repair-task retries keep letting the state write
/// failure propagate so the cache generation is bumped once state.json becomes writable again.
/// </summary>
public sealed class RemovalFinishStateSaveFailureTests
{
    [Fact]
    public async Task RemovalRun_WhenStateWriteFailsAtFinish_CompletesAndMarksCachedScanOutdatedAsync()
    {
        var root = CanceledClearCacheScanTests.NewRoot("finish-state-fail");
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
        if (await CanceledClearCacheScanTests.SaveCurrentScanAsync(harness) is { } notProving)
        {
            Assert.Fail(notProving);
        }

        var management = CacheSizeMarkingTests.Management(harness);
        var metrics = new RemovalMetrics { EntityKey = "steam", EntityName = "steam", EntityKind = "service", Service = "steam" };

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Repairs.Tracker,
            harness.Notifications,
            new RemovalOperationConfig<int>(
                OperationType: OperationType.ServiceRemoval,
                OperationLabel: "Service removal: steam",
                Target: "steam",
                Metrics: metrics,
                StartedEventName: "ServiceRemovalStarted",
                BuildStarted: id => id,
                ProgressEventName: "ServiceRemovalProgress",
                InitialStageKey: "signalr.serviceRemove.starting",
                BuildInitialProgress: id => id,
                BuildProgress: (id, _) => id,
                CompleteEventName: "ServiceRemovalComplete",
                FinalizingStageKey: "signalr.serviceRemove.finalizing",
                BuildFinalizingProgress: (id, _) => id,
                BuildSuccess: (id, _) => id,
                BuildCanceled: id => id,
                BuildErrorProgress: (id, _) => id,
                BuildErrorComplete: (id, _) => new SignalRNotifications.ServiceRemovalComplete(
                    false, "steam", id, "signalr.serviceRemove.error.fatal"),
                ExecuteAsync: async (id, cancellationToken, _) =>
                {
                    await harness.Owner.StartWorkAsync(id, "alpha", cancellationToken);
                    harness.State.FailStateWrites = true;
                    return 4;
                },
                BuildRepair: id =>
                {
                    var repair = OperationRepairTests.CleanRemoval(harness, OperationType.ServiceRemoval);
                    repair.Id = id;
                    return repair;
                },
                PrepareRepairAsync: harness.Owner.PrepareRepairAsync,
                FinishRepairAsync: management.FinishRemovalRepairAsync));

        var operation = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(harness.Repairs.Tracker, operationId);

        Assert.Equal(OperationStatus.Completed, operation.Status);
        Assert.True(CacheSizeMarkingTests.ReadMarked(harness.CachedScanFile),
            "the cached cache scan stayed unmarked after the state write failed at run finish");
    }

    [Fact]
    public async Task ForceStop_WhenStateWriteFailsAtUpdate_ReturnsFalseWithoutThrowingAndMarksScanOutdatedAsync()
    {
        var root = CanceledClearCacheScanTests.NewRoot("force-stop-state-fail");
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
        if (await CanceledClearCacheScanTests.SaveCurrentScanAsync(harness) is { } notProving)
        {
            Assert.Fail(notProving);
        }

        var repair = OperationRepairTests.CleanRemoval(harness, OperationType.GameRemoval);
        var operationId = repair.Id;
        await harness.Owner.PrepareRepairAsync(repair, CancellationToken.None);
        await harness.Owner.StartWorkAsync(operationId, "alpha", CancellationToken.None);

        harness.State.FailStateWrites = true;
        var thrown = await Record.ExceptionAsync(() => harness.Owner.RecordForceStopAsync(operationId));

        Assert.Null(thrown);
        Assert.True(CacheSizeMarkingTests.ReadMarked(harness.CachedScanFile),
            "the cached cache scan stayed unmarked after force stop met a state write failure");
    }

    [Fact]
    public async Task RepairApply_WhenStateWriteFails_StillThrowsFromUpdateCachedScanAfterRepairAsync()
    {
        var root = CanceledClearCacheScanTests.NewRoot("repair-apply-state-fail");
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
        var repair = harness.NewRemoval(OperationType.GameRemoval);
        repair.Outcome = OperationStatus.Completed;
        repair.RunEndedAt = DateTime.UtcNow;

        harness.State.FailStateWrites = true;

        await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => CacheSizeMarkingTests.Management(harness).UpdateCachedScanAfterRepairAsync(repair));
    }

    [Fact]
    public async Task TrackedRemovalRunner_WhenFinishRepairThrowsNonCancelException_CompletesRunInAllBranchesAsync()
    {
        // Happy path after work succeeded: must still reach Completed with final metrics.
        var happyTracker = CacheSizeScanNotificationFlagTests.NewTracker();
        var happyNotifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        var happyMetrics = new RemovalMetrics();
        var happyId = await TrackedRemovalOperationRunner.StartAsync(
            happyTracker,
            happyNotifications,
            NewRunnerConfig(
                happyMetrics,
                executeAsync: (_, _, _) => Task.FromResult(7),
                finishRepairAsync: (_, _, _, _, _) => throw new InvalidOperationException("Unexpected finish error")));
        var happyOperation = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(happyTracker, happyId);
        Assert.Equal(OperationStatus.Completed, happyOperation.Status);
        Assert.Equal(7, happyMetrics.FilesDeleted);

        // Canceled path: finish failure must not prevent Canceled completion.
        var cancelTracker = CacheSizeScanNotificationFlagTests.NewTracker();
        var cancelNotifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        var cancelId = await TrackedRemovalOperationRunner.StartAsync(
            cancelTracker,
            cancelNotifications,
            NewRunnerConfig(
                new RemovalMetrics(),
                executeAsync: (_, _, _) => throw new OperationCanceledException(),
                finishRepairAsync: (_, _, _, _, _) => throw new InvalidOperationException("Unexpected cancel finish error")));
        var cancelOperation = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(cancelTracker, cancelId);
        Assert.Equal(OperationStatus.Canceled, cancelOperation.Status);

        // Failure path: finish failure must not prevent Failed completion with the original reason.
        var failTracker = CacheSizeScanNotificationFlagTests.NewTracker();
        var failNotifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        var failId = await TrackedRemovalOperationRunner.StartAsync(
            failTracker,
            failNotifications,
            NewRunnerConfig(
                new RemovalMetrics(),
                executeAsync: (_, _, _) => throw new IOException("Cache disk offline"),
                finishRepairAsync: (_, _, _, _, _) => throw new InvalidOperationException("Unexpected failure finish error")));
        var failOperation = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(failTracker, failId);
        Assert.Equal(OperationStatus.Failed, failOperation.Status);
        Assert.Equal("signalr.generic.failedWithDetail", failOperation.Message);
    }

    internal static RemovalOperationConfig<int> NewRunnerConfig(
        RemovalMetrics metrics,
        Func<Guid, CancellationToken, Func<RemovalProgressUpdate, Task>, Task<int>> executeAsync,
        Func<Guid, bool, bool, string?, RunWarning?, Task> finishRepairAsync) =>
        new(
            OperationType: OperationType.ServiceRemoval,
            OperationLabel: "Service removal: steam",
            Target: "steam",
            Metrics: metrics,
            StartedEventName: "ServiceRemovalStarted",
            BuildStarted: id => id,
            ProgressEventName: "ServiceRemovalProgress",
            InitialStageKey: "signalr.serviceRemove.starting",
            BuildInitialProgress: id => id,
            BuildProgress: (id, _) => id,
            CompleteEventName: "ServiceRemovalComplete",
            FinalizingStageKey: "signalr.serviceRemove.finalizing",
            BuildFinalizingProgress: (id, _) => id,
            BuildSuccess: (id, _) => id,
            BuildCanceled: id => id,
            BuildErrorProgress: (id, _) => id,
            BuildErrorComplete: (id, _) => new SignalRNotifications.ServiceRemovalComplete(
                false, "steam", id, "signalr.serviceRemove.error.fatal"),
            ExecuteAsync: executeAsync,
            BuildRepair: id => new OperationRepair
            {
                Id = id,
                Type = OperationType.ServiceRemoval,
                Name = "Service removal: steam",
                StartedAt = DateTime.UtcNow
            },
            PrepareRepairAsync: (_, _) => Task.CompletedTask,
            FinishRepairAsync: finishRepairAsync,
            ApplyFinalMetrics: (m, count) => m.FilesDeleted = count);
}
