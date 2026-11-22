using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// An eviction removal deletes database rows and log lines of downloads whose cache files are
/// already gone; it deletes no cache file. The scheduled eviction scan starts one on its own in
/// remove mode, so it must leave the saved Cache Size scan the dashboard card shows.
/// </summary>
public sealed class EvictionRemovalCacheScanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-eviction-removal-scan-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task AnEvictionRemovalKeepsTheSavedCacheScanAsync()
    {
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(_root);
        var alpha = harness.Datasources.GetDatasource("alpha")!;
        // The repair a bulk eviction removal records, as the eviction scan's remove mode starts it.
        var removal = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.EvictionRemoval,
            Name = "Eviction removal",
            StartedAt = harness.Now,
            Sources =
            [
                new OperationRepairSource
                {
                    Datasource = alpha.Name,
                    LogRoot = alpha.LogPath,
                    CacheRoot = alpha.CachePath,
                    KeyScheme = harness.Capabilities.GetKeySchemeWireValue(alpha),
                    ResetLogPositions = true,
                    RefreshDownloads = true,
                    RefreshDetection = true,
                    InvalidateCorruption = true
                }
            ],
            EvictionRemoval = new EvictionRemovalRepair
            {
                Selection = new EvictionRemovalMetadata(),
                StageKey = "signalr.evictionRemove.starting.bulk"
            }
        };
        Assert.True(File.Exists(harness.CachedScanFile), "the saved cache scan is missing before the removal, so this case proves nothing");

        await harness.Owner.PrepareRepairAsync(removal, CancellationToken.None);
        // The removal's row and log deletes start.
        await harness.Owner.StartWorkAsync(removal.Id, datasource: null, CancellationToken.None);
        await harness.Owner.FinishRepairAsync(removal.Id, success: true, canceled: false, error: null);
        var completed = await harness.WaitForCompletedAsync(removal.Id);

        Assert.Equal(OperationStatus.Completed, completed.Outcome);
        Assert.True(
            File.Exists(harness.CachedScanFile),
            "an eviction removal, which deletes no cache file, deleted the saved Cache Size scan, so the dashboard "
            + "Cache Size card lost its figure and its outdated marker until the next scan");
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
