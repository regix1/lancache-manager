using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// A removal whose delete transaction has committed has removed its downloads, log entries and prefill rows, so a
/// Cancel that lands after that commit is too late: the removal is reported done, and an eviction removal also
/// demotes the current corruption scan, whose evidence it just changed. A Cancel that lands before the commit
/// rolls the delete back and the removal ends canceled. The rule is checked on every removal that deletes rows in
/// a transaction and then runs a tail: the bulk and the scoped eviction removal (the Cancel sent when the removal
/// reports its first step after its commit, or its delete step inside the transaction), and the game and service
/// removals the controllers start through the runner, whose work returns its report only after its last
/// datasource's commit.
/// </summary>
public sealed class RemovalCanceledAfterItsCommitTests
{
    [Fact]
    public async Task ARemovalCanceledAfterItsDeleteCommittedIsReportedDoneAsync()
    {
        var wrong = new List<string>();
        var members = 0;

        foreach (var bulk in new[] { true, false })
        {
            var removal = bulk ? "the bulk eviction removal" : "the eviction removal of service steam";
            foreach (var afterCommit in new[] { true, false })
            {
                await using var run = await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log"], false));
                await CacheScanDetectionPhaseTests.SeedEvictedDownloadAsync(run.Database, "alpha", "/remove");
                await CorruptionScanInvalidationTests.SeedScanAsync(run.Database.Options, candidateCount: 1);
                // The first step each removal reports after its commit, or the delete inside its transaction.
                var cancelAt = !afterCommit
                    ? "signalr.evictionRemove.removingDownloads"
                    : bulk
                        ? "signalr.evictionRemove.refreshingDetection"
                        : "signalr.evictionRemove.updatingStatus";
                // The repair of a canceled removal finishes the log step that had begun, and deletes the rows after all.
                // It purges the log a second time first, and that purge waits until the rows are read here.
                var rowsRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                run.Rust.OnRun = (purge, _) => purge == 1 ? Task.CompletedTask : rowsRead.Task.WaitAsync(TimeSpan.FromMinutes(1));
                run.Notifications.OnSent = (_, value) =>
                {
                    if (value is EvictionRemovalProgress progress && progress.StageKey == cancelAt)
                    {
                        run.Tracker.CancelOperation(progress.OperationId);
                    }
                };

                var removalId = bulk
                    ? await run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None)
                    : await run.Scan.StartScopedEvictionRemovalAsync(
                        EvictionScope.Service, "steam", null, null, CancellationToken.None);
                OperationStatus ended = (await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, removalId)).Status;

                await using var check = new AppDbContext(run.Database.Options);
                bool deleted = !await check.Downloads.AnyAsync(download => download.IsEvicted);
                int currentScans = await check.CachedCorruptionScans.CountAsync(scan => scan.IsCurrent);
                rowsRead.TrySetResult();
                if (afterCommit)
                {
                    Assert.True(deleted, $"{removal}: the delete did not commit before the Cancel, so this case proves nothing");
                    if (ended != OperationStatus.Completed || currentScans != 0)
                    {
                        wrong.Add($"{removal}, canceled after its commit: its evicted downloads are gone, yet it ended "
                            + $"{ended} with {currentScans} corruption scan(s) still current");
                    }
                }
                else if (ended != OperationStatus.Canceled || deleted || currentScans != 1)
                {
                    wrong.Add($"{removal}, canceled before its commit: it ended {ended}, its evicted downloads "
                        + $"{(deleted ? "are gone" : "are kept")}, {currentScans} corruption scan(s) current");
                }
                members++;
            }
        }

        foreach (var kind in new[]
            {
                ForceStoppedRemovalRequestWaitsTests.Removals.GameRemoval,
                ForceStoppedRemovalRequestWaitsTests.Removals.ServiceRemoval
            })
        {
            await using var host = await ForceStoppedOwnerHost.CreateAsync();
            var removals = new ForceStoppedRemovalRequestWaitsTests.Removals(host);
            var work = new ForceStoppedRemovalRequestWaitsTests.HeldWork();
            var removalId = await removals.StartAsync(kind, work);
            await work.Entered.Task.WaitAsync(ForceStoppedOwnerHost.Timeout);

            host.Tracker.CancelOperation(removalId);
            // The work's last datasource commits and the work hands back its report, as the real removal does.
            work.Release.TrySetResult();

            var ended = (await CacheScanDetectionPhaseTests.WaitForTerminalAsync(host.Tracker, removalId)).Status;
            if (ended != OperationStatus.Completed)
            {
                wrong.Add($"{kind.Label}, canceled after its work committed and returned its report: it ended {ended}");
            }
            members++;
        }

        Assert.True(members > 0, "no removal was run, so the rule checked nothing");
        Assert.True(wrong.Count == 0,
            "a removal whose delete had committed was reported canceled, so the page shows it canceled although its "
            + "rows are gone, and later removals rely on corruption scans it made stale:\n"
            + string.Join("\n", wrong));
    }
}
