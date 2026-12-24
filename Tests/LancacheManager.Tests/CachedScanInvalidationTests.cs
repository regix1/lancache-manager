using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A finished Clear all deletes the persisted cache-size scan. A dashboard read that was
/// already loading the scan file when that happened must not put the old scan back.
/// </summary>
public sealed class CachedScanInvalidationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-cached-scan-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task AnInvalidationDuringALoad_IsNotUndoneByThatLoadAsync()
    {
        var paths = new AuthCredentialFormatTests.TempDirPathResolver(_root);
        var service = CacheFileCountContractTests.NewServiceForCountState(pathResolver: paths);
        var scanFile = Path.Combine(paths.GetStateDirectory(), "cached_cache_scan.json");
        Directory.CreateDirectory(Path.GetDirectoryName(scanFile)!);
        await File.WriteAllTextAsync(scanFile, LargeScanJson());

        // The file is large enough that the read is still running when the invalidation arrives.
        var load = service.GetStaleCachedSizeResultAsync();
        Assert.False(load.IsCompleted, "the load finished before the invalidation could overlap it");
        await Task.Run(service.InvalidateCachedScan);
        await load;

        Assert.Null(await service.GetStaleCachedSizeResultAsync());
        Assert.False(File.Exists(scanFile));
    }

    [Fact]
    public async Task ASavedScanHoldingLegacyRootEntries_StillLoadsItsScanResultAsync()
    {
        var paths = new AuthCredentialFormatTests.TempDirPathResolver(_root);
        CacheManagementService service = CacheFileCountContractTests.NewServiceForCountState(pathResolver: paths);
        string scanFile = Path.Combine(paths.GetStateDirectory(), "cached_cache_scan.json");
        Directory.CreateDirectory(Path.GetDirectoryName(scanFile)!);
        await File.WriteAllTextAsync(scanFile, LargeScanJson(entryCount: 3));

        CacheSizeResponse? loaded = await service.GetStaleCachedSizeResultAsync();

        Assert.NotNull(loaded);
        Assert.Equal(1234, loaded.TotalBytes);
        Assert.Equal(5, loaded.TotalFiles);
        Assert.Equal("1 KB", loaded.FormattedSize);
        Assert.True(loaded.IsCached);
    }

    [Fact]
    public async Task AScanWriteThatCannotFinish_LeavesTheSavedScanAsync()
    {
        var paths = new AuthCredentialFormatTests.TempDirPathResolver(_root);
        CacheManagementService service = CacheFileCountContractTests.NewServiceForCountState(pathResolver: paths);
        string scanFile = Path.Combine(paths.GetStateDirectory(), "cached_cache_scan.json");
        Directory.CreateDirectory(Path.GetDirectoryName(scanFile)!);
        string saved = LargeScanJson(entryCount: 3);
        await File.WriteAllTextAsync(scanFile, saved);
        // The new scan is written beside the saved one first; a folder of that name refuses the write.
        Directory.CreateDirectory(scanFile + ".tmp");

        await service.MarkCachedScanOutdatedAsync();
        Assert.Equal(saved, await File.ReadAllTextAsync(scanFile));

        Directory.Delete(scanFile + ".tmp");
        await service.MarkCachedScanOutdatedAsync();
        Assert.NotEqual(saved, await File.ReadAllTextAsync(scanFile));
        Assert.False(File.Exists(scanFile + ".tmp"));
    }

    private static string LargeScanJson(int entryCount = 60_000)
    {
        var roots = new Dictionary<string, CacheSizeResponse>();
        for (int index = 0; index < entryCount; index++)
        {
            roots[$"/cache/root-{index:D6}"] = new CacheSizeResponse
            {
                TotalBytes = index,
                TotalFiles = index,
                FormattedSize = "1 B",
                Timestamp = DateTime.UtcNow
            };
        }

        // Write the older on-disk shape with the removed "rootResults" key to keep the file large
        // for the overlap test and verify persisted scans still load cleanly.
        var scan = new Dictionary<string, object>
        {
            ["scanResult"] = new CacheSizeResponse { TotalBytes = 1234, TotalFiles = 5, FormattedSize = "1 KB" },
            ["usedCacheSizeAtScan"] = 1234L,
            ["rootResults"] = roots,
            ["scannedAtUtc"] = DateTime.UtcNow
        };
        return JsonSerializer.Serialize(scan, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A file still held by the process must not fail the test.
        }
    }
}
