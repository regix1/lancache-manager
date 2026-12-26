using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// While the app may not read one log file, an evicted-data removal still deletes the evicted entries and ends as
/// completed, with the warning that names the datasource and the log whose lines stay.
/// </summary>
public sealed class EvictedRemovalWithARefusedLogTests
{
    /// <summary>A write-only kernel setting: it is listed as a file, and the kernel refuses to open it for reading to root too.</summary>
    internal const string WriteOnlySetting = "/proc/sys/vm/compact_memory";

    [Fact]
    public async Task AnEvictedRemovalFinishesWithAWarningWhileOneLogIsRefusedAsync()
    {
        // The refused log links to a Linux kernel path.
        if (!OperatingSystem.IsLinux()) return;

        (string Name, Func<CacheReconciliationService, Task<Guid>> StartAsync)[] removals =
        [
            ("remove all evicted", scan => scan.StartBulkEvictionRemovalAsync(CancellationToken.None)),
            ("remove one evicted service", scan => scan.StartScopedEvictionRemovalAsync(
                EvictionScope.Service, "steam", null, null, CancellationToken.None))
        ];

        var wrong = new List<string>();
        foreach ((string name, Func<CacheReconciliationService, Task<Guid>> startAsync) in removals)
        {
            foreach (string refusedLog in new[] { "access.log", "access.log.1" })
            {
                await using CacheScanDetectionPhaseTests.RepairRun run =
                    await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log", "access.log.1"], false));
                await CacheScanDetectionPhaseTests.SeedEvictedDownloadAsync(run.Database, "alpha", "/remove");
                string refused = Path.Combine(Assert.Single(run.Datasources.GetDatasources()).LogPath, refusedLog);
                File.Delete(refused);
                File.CreateSymbolicLink(refused, WriteOnlySetting);
                Assert.True(File.Exists(refused));
                Assert.Throws<UnauthorizedAccessException>(() => NginxWriterProbe.ReadIdentity(refused));
                // cache_purge_log_entries counts the log it may not open.
                run.Rust.PermissionErrors = 1;

                Guid removalId = await startAsync(run.Scan);
                OperationInfo ended = await WaitForRemovalAsync(run.Tracker, removalId);

                await using var check = new AppDbContext(run.Database.Options);
                int kept = await check.Downloads.CountAsync(download => download.IsEvicted);
                OperationRun row = Assert.Single(run.Tracker.GetRuns().Runs, item => item.OperationId == removalId);
                bool warned = row.Warnings.Any(warning =>
                    warning.StageKey == "common.notifications.warnings.logLinesKept"
                    && Equals(warning.Context["datasources"], $"alpha ({refusedLog})"));
                if (ended.Status != OperationStatus.Completed || kept != 0 || !warned)
                {
                    wrong.Add($"{name}, {refusedLog} refused: ended as {ended.Status} with {kept} evicted downloads kept,"
                        + $" warned about the kept log lines = {warned}: {ended.Message}");
                }
            }
        }

        Assert.True(wrong.Count == 0,
            "one log file the app may not read stopped the removal of evicted data:\n" + string.Join("\n", wrong));
    }

    /// <summary>
    /// The removal's ending, waited for up to a minute: its import pass, purge and row deletes are dozens of small
    /// steps, which together can take over 10 s while other tests use the processors.
    /// </summary>
    internal static async Task<OperationInfo> WaitForRemovalAsync(UnifiedOperationTracker tracker, Guid removalId)
    {
        DateTime deadline = DateTime.UtcNow.AddMinutes(1);
        while (tracker.GetOperation(removalId)?.Status.IsTerminal() == false && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        return await CacheScanDetectionPhaseTests.WaitForTerminalAsync(tracker, removalId);
    }
}
