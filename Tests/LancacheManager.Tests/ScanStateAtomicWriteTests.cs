using System.Diagnostics;
using System.Text.Json;

namespace LancacheManager.Tests;

/// <summary>
/// Persisted scan and detection-baseline files must be replaced via a sibling temp file and rename
/// rather than truncated in place, so a stop or disk failure during the write keeps the previous
/// file contents readable.
/// </summary>
public sealed class ScanStateAtomicWriteTests
{
    [Fact]
    public async Task ScanAndBaselineWritesReplaceTheFileWithoutOverwritingItsPreviousInodeAsync()
    {
        await using CacheFileCountBackgroundTests.CountRunHarness harness =
            await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();

        string stateDirectory = harness.Paths.GetStateDirectory();
        Directory.CreateDirectory(stateDirectory);

        string scanPath = Path.Combine(stateDirectory, "cached_cache_scan.json");
        string scanLink = Path.Combine(stateDirectory, "cached_cache_scan.before.link");
        const string OldScanJson =
            """{"scanResult":{"totalBytes":1234,"totalFiles":5,"formattedSize":"1 KB"},"usedCacheSizeAtScan":1234,"usedCacheSizeByMountAtScan":{},"scannedAtUtc":"2026-01-01T00:00:00.0000000Z","filesRemovedSinceScan":false}""";
        await File.WriteAllTextAsync(scanPath, OldScanJson);
        CreateHardLink(scanPath, scanLink);

        string baselinePath = Path.Combine(stateDirectory, "detection_usage_baseline.json");
        string baselineLink = Path.Combine(stateDirectory, "detection_usage_baseline.before.link");
        DateTime oldCapturedAtUtc = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string oldBaselineJson =
            $$"""{"usedCacheSizeAtDetection":100,"usedCacheSizeByMountAtDetection":{},"capturedAtUtc":"{{oldCapturedAtUtc:O}}"}""";
        await File.WriteAllTextAsync(baselinePath, oldBaselineJson);
        CreateHardLink(baselinePath, baselineLink);

        await harness.Service.MarkCachedScanOutdatedAsync();
        await harness.Service.CaptureDetectionUsageBaselineAsync();

        string updatedScanJson = await File.ReadAllTextAsync(scanPath);
        using JsonDocument updatedScan = JsonDocument.Parse(updatedScanJson);
        Assert.True(updatedScan.RootElement.GetProperty("filesRemovedSinceScan").GetBoolean());

        string updatedBaselineJson = await File.ReadAllTextAsync(baselinePath);
        using JsonDocument updatedBaseline = JsonDocument.Parse(updatedBaselineJson);
        DateTime updatedCapturedAt = updatedBaseline.RootElement.GetProperty("capturedAtUtc").GetDateTime();
        Assert.True(updatedCapturedAt > oldCapturedAtUtc);

        var failures = new List<string>();
        string scanLinkAfter = await File.ReadAllTextAsync(scanLink);
        if (!string.Equals(scanLinkAfter, OldScanJson, StringComparison.Ordinal))
        {
            failures.Add("cached_cache_scan.json was overwritten in place instead of replaced by rename");
        }

        string baselineLinkAfter = await File.ReadAllTextAsync(baselineLink);
        if (!string.Equals(baselineLinkAfter, oldBaselineJson, StringComparison.Ordinal))
        {
            failures.Add("detection_usage_baseline.json was overwritten in place instead of replaced by rename");
        }

        Assert.True(failures.Count == 0, string.Join("; ", failures));
    }

    internal static void CreateHardLink(string existingFile, string linkPath)
    {
        ProcessStartInfo launch = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe")
            {
                ArgumentList = { "/c", "mklink", "/H", linkPath, existingFile },
                UseShellExecute = false,
                RedirectStandardError = true
            }
            : new ProcessStartInfo("ln")
            {
                ArgumentList = { existingFile, linkPath },
                UseShellExecute = false,
                RedirectStandardError = true
            };

        using Process process = Process.Start(launch)
            ?? throw new InvalidOperationException("Could not start hard-link command.");
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"failed to create hard link '{linkPath}': {stderr}");
        Assert.True(File.Exists(linkPath), $"hard link '{linkPath}' was not created");
    }
}
