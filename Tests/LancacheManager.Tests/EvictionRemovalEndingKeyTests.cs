using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The card of a removal or a detection prints the key its Complete event carries. A run a person stopped ends on
/// the canceled key and a run that did its work ends on the complete key, live and after a restart.
/// </summary>
public sealed class EvictionRemovalEndingKeyTests
{
    private const string CanceledKey = "signalr.evictionRemove.canceled";
    private const string CompleteKey = "signalr.evictionRemove.complete";

    [Fact]
    public async Task EveryEvictionRemovalEndsOnTheKeyOfItsOutcomeAsync()
    {
        (string Name, Func<CacheScanDetectionPhaseTests.RepairRun, Guid, Task>? Stop)[] endings =
        [
            ("the removal ran to its end", null),
            ("canceled, then the job ended", (run, id) =>
            {
                run.Tracker.CancelOperation(id);
                return Task.CompletedTask;
            }),
            ("force-stopped, then the job ended", async (run, id) =>
            {
                var cancellation = new OperationCancellationService(
                    run.Tracker,
                    new ProcessManager(NullLogger<ProcessManager>.Instance),
                    run.Repairs,
                    NullLogger<OperationCancellationService>.Instance);
                Assert.True(await cancellation.ForceKillAsync(id));
            }),
            ("the stop was saved and the job ended before the stop ended the card",
                (run, id) => run.Repairs.RecordForceStopAsync(id))
        ];

        var wrong = new List<string>();
        foreach (bool scoped in new[] { false, true })
        {
            foreach ((string name, Func<CacheScanDetectionPhaseTests.RepairRun, Guid, Task>? stop) in endings)
            {
                string label = $"{(scoped ? "scoped" : "bulk")} removal, {name}";
                await using CacheScanDetectionPhaseTests.RepairRun run =
                    await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log"], false));
                await CacheScanDetectionPhaseTests.SeedEvictedDownloadAsync(run.Database, "alpha", "/remove");
                var purging = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                run.Rust.OnRun = async (index, operationId) =>
                {
                    // Only the removal's own purge is held; the purge of its repair goes through.
                    if (index == 1)
                    {
                        purging.TrySetResult(operationId);
                        await release.Task;
                    }
                };

                Task<Guid> start = scoped
                    ? run.Scan.StartScopedEvictionRemovalAsync(EvictionScope.Service, "steam", null, null, CancellationToken.None)
                    : run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None);
                Guid removalId;
                try
                {
                    removalId = await purging.Task.WaitAsync(ForceStoppedOwnerHost.Timeout);
                    if (stop is not null)
                    {
                        await stop(run, removalId);
                    }
                }
                finally
                {
                    release.TrySetResult();
                }
                await start.WaitAsync(ForceStoppedOwnerHost.Timeout);

                OperationStatus expected = stop is null ? OperationStatus.Completed : OperationStatus.Canceled;
                Assert.Equal(expected, (await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, removalId)).Status);
                await AddWrongKeyAsync(run, removalId, label, expected, wrong);

                // A restart restores the saved record and ends its run from it.
                OperationRepair saved = await run.WaitForCompletedRepairAsync(removalId);
                Assert.Equal(expected, saved.Outcome);
                saved.Id = Guid.NewGuid();
                await run.Scan.RestoreRepairAsync(saved, CancellationToken.None);
                CacheClearRestoredWordingTests.CompleteRunFromRecord.Invoke(run.Repairs, [saved]);
                await AddWrongKeyAsync(run, saved.Id, label + ", card drawn after a restart", expected, wrong);
            }
        }

        Assert.True(wrong.Count == 0,
            "an eviction removal's card ended on the text of another ending:\n" + string.Join("\n", wrong));
    }

    [Fact]
    public async Task ADetectionStoppedAfterItSavedItsSuccessTextEndsOnTheCanceledKeyAsync()
    {
        await using CacheFileCountBackgroundTests.CountRunHarness harness =
            await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();
        var saved = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.GameDetection,
            Name = "Game Detection",
            StartedAt = DateTime.UtcNow,
            Outcome = OperationStatus.Canceled,
            GameDetection = new GameDetectionMetrics
            {
                StartTime = DateTime.UtcNow,
                ScanType = DetectionScanType.Full,
                CompletionStageKey = "signalr.gameDetect.complete"
            }
        };

        await harness.Detection.RestoreRepairAsync(saved, CancellationToken.None);
        harness.Tracker.CompleteOperation(saved.Id, success: false, canceled: true);

        ScheduledRunReporterTests.CapturedEvent sent = await harness.Notifications
            .WhenEventAsync(SignalREvents.GameDetectionComplete)
            .WaitAsync(ForceStoppedOwnerHost.Timeout);
        var ended = Assert.IsType<SignalRNotifications.GameDetectionComplete>(sent.Payload);
        Assert.True(ended.Canceled);
        Assert.True(ended.StageKey == "signalr.gameDetect.canceled",
            $"a canceled game detection's card ended on {ended.StageKey} instead of signalr.gameDetect.canceled");
    }

    private static async Task AddWrongKeyAsync(
        CacheScanDetectionPhaseTests.RepairRun run,
        Guid operationId,
        string label,
        OperationStatus outcome,
        List<string> wrong)
    {
        var ended = Assert.IsType<EvictionRemovalComplete>(await run.Notifications.WaitForAsync(
            SignalREvents.EvictionRemovalComplete,
            value => value is EvictionRemovalComplete complete && complete.OperationId == operationId));
        Assert.Equal(outcome == OperationStatus.Canceled, ended.Canceled);
        string expected = outcome == OperationStatus.Canceled ? CanceledKey : CompleteKey;
        if (ended.StageKey != expected)
        {
            wrong.Add($"{label}: {ended.StageKey} instead of {expected}");
        }
    }
}
