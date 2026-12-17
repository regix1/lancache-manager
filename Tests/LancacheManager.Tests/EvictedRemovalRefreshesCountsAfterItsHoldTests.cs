using System.Collections.Concurrent;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// An evicted-records removal holds the log files for its rewrite and its row deletes. A Datasources positions read
/// made during that hold cannot take the logs and answers the row's line total as Unknown, and the page reads again
/// only on ServiceCountsChanged. So the removal must send ServiceCountsChanged once the hold has ended, whether or not
/// it removed log lines, or the row keeps Unknown until a reload.
/// </summary>
public sealed class EvictedRemovalRefreshesCountsAfterItsHoldTests
{
    private enum Removal
    {
        RemoveAllEvicted,
        RemoveOneEvictedItem,
        RemoveModeScan
    }

    /// <summary>How long a send may wait to learn that no step holds the logs.</summary>
    private static readonly TimeSpan StepCheckWindow = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task AnEvictedRemovalTellsTheCountPagesOnceItsLogHoldEndsAsync()
    {
        var wrong = new List<string>();
        int members = 0;
        foreach (Removal removal in Enum.GetValues<Removal>())
        {
            foreach (bool linesPurged in new[] { true, false })
            {
                await using CacheScanDetectionPhaseTests.RepairRun run = await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log"], false));
                if (linesPurged)
                {
                    await CacheScanDetectionPhaseTests.SeedEvictedDownloadAsync(run.Database, "alpha", "/remove");
                }
                else
                {
                    // An evicted download with no log line on record: the removal deletes its row and purges no line.
                    await using var seed = new AppDbContext(run.Database.Options);
                    seed.Downloads.Add(CacheScanDetectionPhaseTests.ClearedDownload(
                        "/no-history", "alpha", DateTime.UtcNow.AddHours(-2), isEvicted: true));
                    await seed.SaveChangesAsync();
                }

                // Each send records whether the logs were free at that moment. The removal waits inside the send, so a
                // step that holds the logs cannot let them go while the check looks.
                var logsFreeAtSend = new ConcurrentQueue<bool>();
                run.Notifications.OnSent = (eventName, _) =>
                {
                    if (eventName == SignalREvents.ServiceCountsChanged)
                    {
                        logsFreeAtSend.Enqueue(
                            run.Repairs.WaitForLogStepAsync(active: false, CancellationToken.None).Wait(StepCheckWindow));
                    }
                };

                await RunAsync(run, removal);
                await run.Repairs.WaitForLogStepAsync(active: false, CancellationToken.None).WaitAsync(Window);
                members++;

                string what = $"{removal} {(linesPurged ? "that purged log lines" : "that purged no log line")}";
                await using var check = new AppDbContext(run.Database.Options);
                if (await check.Downloads.AnyAsync(download => download.IsEvicted))
                {
                    wrong.Add($"the {what} kept the evicted download, so this case proves nothing");
                }
                else if (!logsFreeAtSend.Contains(true))
                {
                    wrong.Add($"the {what} sent ServiceCountsChanged {logsFreeAtSend.Count} time(s), none of them after it"
                        + " let go of the logs, so a Datasources row that read Unknown during the removal keeps Unknown");
                }
            }
        }

        Assert.Equal(6, members);
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>Runs <paramref name="removal"/> the way its button or the scan starts it, to its end.</summary>
    private static async Task RunAsync(CacheScanDetectionPhaseTests.RepairRun run, Removal removal)
    {
        switch (removal)
        {
            case Removal.RemoveAllEvicted:
                await CacheScanDetectionPhaseTests.WaitForTerminalAsync(
                    run.Tracker,
                    await run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None));
                break;
            case Removal.RemoveOneEvictedItem:
                await CacheScanDetectionPhaseTests.WaitForTerminalAsync(
                    run.Tracker,
                    await run.Scan.StartScopedEvictionRemovalAsync(EvictionScope.Service, "steam", null, null, CancellationToken.None));
                break;
            default:
                // The scan's Remove mode runs the removal inline, off the test's own thread like the scan's worker.
                await Task.Run(async () =>
                {
                    await using var context = new AppDbContext(run.Database.Options);
                    await run.Scan.RemoveEvictedRecordsAsync(context, CancellationToken.None);
                }).WaitAsync(Window);
                break;
        }
    }
}
