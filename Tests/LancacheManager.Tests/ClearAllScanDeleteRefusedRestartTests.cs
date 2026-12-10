using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A finished Clear all empties the cache, so it deletes the saved Cache Size scan. When the state folder refuses that
/// delete and the app then restarts before the next scan, the restarted app must not load the file left behind and
/// show the pre-clear totals again, whether or not the card was read before the restart.
/// </summary>
public sealed class ClearAllScanDeleteRefusedRestartTests
{
    private enum Order
    {
        RestartRightAfterTheClear,
        ReadThenRestart
    }

    [Fact]
    public async Task AClearAllWhoseScanDeleteWasRefusedShowsNoPreClearFigureAfterARestartAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var scanPath = typeof(CacheManagementService)
            .GetField("_cachedScanFilePath", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var wrong = new List<string>();
        foreach (var order in Enum.GetValues<Order>())
        {
            await using var harness = await RemovalRepairHarness.CreateProducerAsync(
                CanceledClearCacheScanTests.NewRoot("scan-delete-refused"), OperationType.ServiceRemoval);
            var scanFile = (string)scanPath.GetValue(harness.Manager)!;
            Directory.CreateDirectory(Path.GetDirectoryName(scanFile)!);
            await File.WriteAllTextAsync(scanFile, string.Empty);
            // The service reaches the scan file through this process's own descriptor entry for it. Reads and writes
            // go to the file; Linux refuses every unlink of a /proc/self/fd entry, so the delete fails each time.
            await using var held = new FileStream(scanFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            scanPath.SetValue(harness.Manager, $"/proc/self/fd/{held.SafeFileHandle.DangerousGetHandle()}");
            if (await StateTestMethods.SaveScanAtTodaysUsageAsync(harness.Manager) is { } notProving)
            {
                Assert.Fail(notProving);
            }

            // A Clear all marks the saved scan outdated when it starts and deletes it when it finishes.
            await harness.Manager.MarkCachedScanOutdatedAsync();
            await Task.Run(harness.Manager.InvalidateCachedScan);
            if (order == Order.ReadThenRestart)
            {
                await harness.Manager.GetCacheInfoAsync();
            }
            Assert.True(File.Exists(scanFile) && new FileInfo(scanFile).Length > 0,
                $"{order}: the scan file was deleted, so this case proves nothing");

            // The restarted app reads the same scan file and keeps nothing from before in memory.
            await using var restarted = await RemovalRepairHarness.CreateProducerAsync(
                CanceledClearCacheScanTests.NewRoot("scan-delete-refused-restart"), OperationType.ServiceRemoval);
            scanPath.SetValue(restarted.Manager, scanFile);
            var card = await restarted.Manager.GetCacheInfoAsync();
            if (card.HasCacheScan)
            {
                wrong.Add($"{order}: after the restart the card showed the pre-clear figure of {card.TotalFiles} files "
                    + $"(outdated {card.ScanStale}) for a cache the clear had emptied");
            }
        }

        Assert.True(
            wrong.Count == 0,
            "a finished Clear all whose delete of the saved Cache Size scan was refused brought the pre-clear totals back "
            + "after a restart:\n" + string.Join("\n", wrong));
    }
}
