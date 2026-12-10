using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A finished Clear all empties the cache, so it deletes the saved Cache Size scan and the card shows no figure
/// until the next scan. When the state folder refuses that delete, the file left behind must not bring the
/// pre-clear figure back as current on the next read.
/// </summary>
public sealed class ClearAllScanDeleteRefusedTests
{
    [Fact]
    public async Task AClearAllWhoseScanFileDeleteIsRefusedDoesNotShowThePreClearFigureAsCurrentAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "lm-clear-all-scan-delete-refused-" + Guid.NewGuid().ToString("N"));
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.ServiceRemoval);
        var scanPath = typeof(CacheManagementService)
            .GetField("_cachedScanFilePath", BindingFlags.Instance | BindingFlags.NonPublic)!;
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

        // A finished Clear all deletes the saved scan.
        await Task.Run(harness.Manager.InvalidateCachedScan);
        var card = await harness.Manager.GetCacheInfoAsync();

        Assert.True(File.Exists(scanFile) && new FileInfo(scanFile).Length > 0,
            "the scan file was deleted, so this case proves nothing");
        Assert.True(!(card.HasCacheScan && !card.ScanStale),
            "a finished Clear all whose delete of the saved Cache Size scan was refused left the card showing the "
            + $"pre-clear figure of {card.TotalFiles} files as current (scan {card.HasCacheScan}, outdated "
            + $"{card.ScanStale}) on the next read, for a cache the clear had emptied");
    }
}
