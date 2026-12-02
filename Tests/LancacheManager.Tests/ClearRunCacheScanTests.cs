using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The Cache Size cards show the saved Cache Size scan, read again on a clear's Complete event and when its repair
/// ends. A clear's end decides that scan from what the clear did: a finished Clear all blanks the card, a clear
/// that deleted files or may have deleted some marks it outdated, and one that deleted none keeps it as it was.
/// These cases hold that rule where the clear's end is unusual: its repair failed out and a person retried it
/// after a newer scan was saved, the person force stopped a cleaner that ignored the Cancel, the cleaner could
/// delete no file, and the save of a finished Clear all's outcome failed once. Each clear runs through the shipped
/// Cache controller routes on OperationRepairTests.DispatchHarness (CanceledClearCacheScanTests.ClearRoute), and
/// the card is read the way an app started again reads the saved scan.
/// </summary>
public sealed class ClearRunCacheScanTests
{
    // Where the stuck cleaner's end lands against the person's Force stop.
    private enum CleanerEnd
    {
        AfterTheForceStop,
        BeforeTheForceStop
    }

    [Fact]
    public async Task ARetriedRepairKeepsAScanTakenAfterTheClearEndedAsync()
    {
        var root = CanceledClearCacheScanTests.NewRoot("retried-repair");
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
        var route = await CanceledClearCacheScanTests.ClearRoute.CreateAsync(harness);
        if (await CanceledClearCacheScanTests.SaveCurrentScanAsync(harness) is { } notProving)
        {
            Assert.Fail(notProving);
        }
        route.Cleaner.FilesDeleted = 4;
        route.Cleaner.HeldUntilCanceled = false;
        // The database is down while the repair runs, so each of its attempts fails and the repair fails out.
        var databaseDown = true;
        harness.SaveFault = new ExternalSignInLateCleanupFailurePageTests.LateDatabaseFailure(
            saving: _ => databaseDown,
            reading: _ => databaseDown);

        var operationId = await route.StartAsync(datasource: null);
        Assert.True(operationId is not null, "the Clear all route did not start a clear, so this case proves nothing");
        route.Notifications.ReleaseBlockedSend();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        // The repair runs beside the clear's own end, so it can fail out before the clear completes.
        while (harness.Repairs.Tracker.GetOperation(operationId.Value) is not { RepairError: not null } failedOut
            || !failedOut.Status.IsTerminal())
        {
            var run = harness.Repairs.Tracker.GetOperation(operationId.Value);
            var phase = harness.Owner.GetPendingRepairs().SingleOrDefault(repair => repair.Id == operationId.Value)?.Phase;
            Assert.True(DateTime.UtcNow < deadline,
                $"the clear's repair did not fail out within 20 seconds (run {run?.Status}, repairing {run?.Repairing}, "
                + $"record {phase}, repair scans {harness.Scans}), so this case proves nothing");
            await Task.Delay(10);
        }
        Assert.Equal(OperationStatus.Completed, harness.Repairs.Tracker.GetOperation(operationId.Value)!.Status);

        // A failed-out repair holds back no Cache Size scan, so a scheduled one runs and saves the emptied cache. Its
        // time is the later of the real clock and the repair owner's clock, which the failed attempts moved ahead.
        var todaysUsage = (await CacheScanAfterRemovalTests.ReadCardAfterRestartAsync(savedScan: null)).UsedCacheSize;
        var scannedAt = new[] { DateTime.UtcNow, harness.Now }.Max();
        await File.WriteAllTextAsync(harness.CachedScanFile, StateTestMethods.ScanJson(todaysUsage, scannedAt));
        var scanned = await CacheScanAfterRemovalTests.ReadCardAfterRestartAsync(await File.ReadAllTextAsync(harness.CachedScanFile));
        Assert.True(scanned.HasCacheScan && !scanned.ScanStale,
            $"after the new scan the card showed {CanceledClearCacheScanTests.Shown(scanned)}, so this case proves nothing");

        // The database is back; the person clicks Retry, and the repair now runs to its end.
        databaseDown = false;
        Assert.True(await harness.Owner.RetryRepairAsync(operationId.Value), "Retry did not start the failed-out repair");
        await harness.WaitForCompletedAsync(operationId.Value);

        var saved = File.Exists(harness.CachedScanFile) ? await File.ReadAllTextAsync(harness.CachedScanFile) : null;
        var card = await CacheScanAfterRemovalTests.ReadCardAfterRestartAsync(saved);
        Assert.True(card.HasCacheScan && !card.ScanStale,
            $"a Cache Size scan saved after a finished Clear all, while its repair had failed out, was followed by the "
            + $"person's Retry, and the card then showed {CanceledClearCacheScanTests.Shown(card)}, instead of that newer "
            + "scan as current");
    }

    [Fact]
    public async Task AForceStoppedClearShowsTheScanOutdatedOnItsCompleteEventAsync()
    {
        var orders = Enum.GetValues<CleanerEnd>();
        Assert.NotEmpty(orders);
        var wrong = new List<string>();
        foreach (var order in orders)
        {
            var root = CanceledClearCacheScanTests.NewRoot("force-stop-" + order);
            await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
            var route = await CanceledClearCacheScanTests.ClearRoute.CreateAsync(harness);
            if (await CanceledClearCacheScanTests.SaveCurrentScanAsync(harness) is { } notProving)
            {
                wrong.Add($"{order}: {notProving}");
                continue;
            }
            // The cleaner deletes files, then is stuck: it ignores the Cancel until the test lets it end.
            var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            route.Cleaner.FilesDeleted = 4;
            route.Cleaner.HeldUntilCanceled = true;
            route.Cleaner.HeldPastCancel = stuck;
            var forceStop = new OperationCancellationService(
                harness.Repairs.Tracker,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                harness.Owner,
                NullLogger<OperationCancellationService>.Instance);
            var tracker = harness.Repairs.Tracker;

            var operationId = await route.StartAsync(CanceledClearCacheScanTests.ClearedDatasource);
            if (operationId is not { } id)
            {
                wrong.Add($"{order}: the clear route did not start a clear, so this case proves nothing");
                continue;
            }
            route.Notifications.ReleaseBlockedSend();
            await route.Cleaner.Running.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // The person clicks Cancel, and the stuck cleaner goes on.
            await route.CancelAsync(id);

            if (order == CleanerEnd.BeforeTheForceStop)
            {
                stuck.TrySetResult();
                await OperationRepairTests.WaitForAsync(() => tracker.GetOperation(id)?.Status.IsTerminal() == true);
            }
            // The person clicks Force stop. Its Complete event is what both cards read again on.
            await forceStop.ForceKillAsync(id);
            var status = tracker.GetOperation(id)?.Status;
            var saved = File.Exists(harness.CachedScanFile) ? await File.ReadAllTextAsync(harness.CachedScanFile) : null;
            var card = await CacheScanAfterRemovalTests.ReadCardAfterRestartAsync(saved);
            stuck.TrySetResult();
            await route.WaitForEndAsync(id);

            if (status != OperationStatus.Canceled)
                wrong.Add($"{order}: the clear stood {status} after the Force stop instead of canceled, so this case proves nothing");
            else if (!card.HasCacheScan || !card.ScanStale)
                wrong.Add($"{order}: a clear whose cleaner had started was force stopped, and on its Complete event the card "
                    + $"showed {CanceledClearCacheScanTests.Shown(card)}, instead of the scan marked outdated, although the "
                    + "cleaner may have deleted files");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task AClearThatCouldDeleteNoFileStillLeavesTheFigureMarkedAsync()
    {
        var wrong = new List<string>();
        foreach (var datasource in new[] { CanceledClearCacheScanTests.ClearedDatasource, null })
        {
            var name = datasource is null ? "Clear all" : "a clear of one datasource";
            var root = CanceledClearCacheScanTests.NewRoot("no-file-deleted-" + (datasource ?? "all"));
            await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
            var route = await CanceledClearCacheScanTests.ClearRoute.CreateAsync(harness);
            if (await CanceledClearCacheScanTests.SaveCurrentScanAsync(harness) is { } notProving)
            {
                wrong.Add($"{name}: {notProving}");
                continue;
            }
            // The cache mount refuses every delete: the cleaner keeps each file it finds and deletes none.
            route.Cleaner.FilesDeleted = 0;
            route.Cleaner.UndeletedFiles = 1;
            route.Cleaner.HeldUntilCanceled = false;

            var operationId = await route.StartAsync(datasource);
            if (operationId is not { } id)
            {
                wrong.Add($"{name}: the clear route did not start a clear, so this case proves nothing");
                continue;
            }
            route.Notifications.ReleaseBlockedSend();
            var ended = await route.WaitForEndAsync(id);

            var saved = File.Exists(harness.CachedScanFile) ? await File.ReadAllTextAsync(harness.CachedScanFile) : null;
            var card = await CacheScanAfterRemovalTests.ReadCardAfterRestartAsync(saved);
            if (ended != OperationStatus.Failed)
                wrong.Add($"{name}: the clear ended {ended} instead of failed with no file deleted, so this case proves nothing");
            // The clear marked the figure as it started; a count of no deleted file does not take that back.
            else if (!card.HasCacheScan || !card.ScanStale)
                wrong.Add($"{name} whose cleaner could delete no file left the card showing "
                    + $"{CanceledClearCacheScanTests.Shown(card)}, instead of the scan marked outdated");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task AFinishedClearAllWhoseOutcomeSaveFailedEndsWithABlankCardAsync()
    {
        var root = CanceledClearCacheScanTests.NewRoot("outcome-save-failed");
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
        var route = await CanceledClearCacheScanTests.ClearRoute.CreateAsync(harness);
        if (await CanceledClearCacheScanTests.SaveCurrentScanAsync(harness) is { } notProving)
        {
            Assert.Fail(notProving);
        }
        route.Cleaner.FilesDeleted = 4;
        route.Cleaner.HeldUntilCanceled = false;
        // The state folder refuses the write that saves the finished clear's outcome; the save's retry waits until
        // the card has been read on the Complete event.
        using var retryHeld = new ManualResetEventSlim();
        harness.State.FailRepairStarts = 1;
        harness.State.OnRepairWrite = contents =>
        {
            if ((JsonSerializer.Deserialize<List<OperationRepair>>(contents) ?? [])
                .Any(repair => repair.Phase == OperationRepairPhase.Repairing))
            {
                retryHeld.Wait(TimeSpan.FromSeconds(20));
            }
        };

        var operationId = await route.StartAsync(datasource: null);
        Assert.True(operationId is not null, "the Clear all route did not start a clear, so this case proves nothing");
        route.Notifications.ReleaseBlockedSend();
        var tracker = harness.Repairs.Tracker;
        await OperationRepairTests.WaitForAsync(() => tracker.GetOperation(operationId.Value)?.Status.IsTerminal() == true);
        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId.Value)!.Status);
        Assert.Equal(0, harness.State.FailRepairStarts);

        // The Complete event: both cards read the saved scan again.
        var saved = File.Exists(harness.CachedScanFile) ? await File.ReadAllTextAsync(harness.CachedScanFile) : null;
        var onComplete = await CacheScanAfterRemovalTests.ReadCardAfterRestartAsync(saved);
        retryHeld.Set();
        await harness.WaitForCompletedAsync(operationId.Value);
        saved = File.Exists(harness.CachedScanFile) ? await File.ReadAllTextAsync(harness.CachedScanFile) : null;
        var afterRepair = await CacheScanAfterRemovalTests.ReadCardAfterRestartAsync(saved);

        // The clear marked the figure as it started, so until its repair ends the card shows it marked, never as
        // current; once the repair ends the finished Clear all blanks it.
        Assert.True(!(onComplete.HasCacheScan && !onComplete.ScanStale) && !afterRepair.HasCacheScan,
            $"a finished Clear all whose outcome save failed once left the card showing "
            + $"{CanceledClearCacheScanTests.Shown(onComplete)} on its Complete event and "
            + $"{CanceledClearCacheScanTests.Shown(afterRepair)} once its repair ended, instead of never the pre-clear "
            + "figure as current for an emptied cache, and a blank card at the end");
    }
}
