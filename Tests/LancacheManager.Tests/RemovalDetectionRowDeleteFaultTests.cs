using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// The removal runner calls its post-run hook only after the removal's files and log rows are committed. When that
/// hook (the controller's follow-up delete of the game's detection row) meets a database fault, the run still ends
/// Completed with the files it removed. This covers the runner's hook only; the detection-row delete inside each
/// remover's own run is covered by its remover's tests.
/// </summary>
public sealed class RemovalDetectionRowDeleteFaultTests
{
    [Fact]
    public async Task GameRemoval_WhenDetectionRowDeleteFaultsAfterFilesAreGone_EndsCompletedAsync()
    {
        var tracker = CacheSizeScanNotificationFlagTests.NewTracker();
        var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        var metrics = new RemovalMetrics();
        var finishedAsCompleted = new List<bool>();

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            tracker,
            notifications,
            RemovalFinishStateSaveFailureTests.NewRunnerConfig(
                metrics,
                executeAsync: (_, _, _) => Task.FromResult(7),
                finishRepairAsync: (_, completed, _, _, _) =>
                {
                    finishedAsCompleted.Add(completed);
                    return Task.CompletedTask;
                }) with
            {
                OperationType = OperationType.GameRemoval,
                OnSuccessAsync = _ => throw new DbUpdateException("connection reset while deleting the detection row")
            });

        var operation = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(tracker, operationId);

        Assert.True(
            operation.Status == OperationStatus.Completed,
            "a game removal whose 7 files were already deleted ended "
            + $"{operation.Status} ({operation.Message}) because the detection row delete after it faulted");
        Assert.Equal(7, metrics.FilesDeleted);
        Assert.Equal(new[] { true }, finishedAsCompleted);
    }
}
