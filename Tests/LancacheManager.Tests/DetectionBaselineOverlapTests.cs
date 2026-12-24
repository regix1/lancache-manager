using System.Text.Json;
using LancacheManager.Core.Services;

namespace LancacheManager.Tests;

/// <summary>
/// A baseline load that began before a detection capture finishes must not overwrite the newer
/// usage that the capture wrote to memory and disk.
/// </summary>
public sealed class DetectionBaselineOverlapTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task LoadStartedBeforeCaptureDoesNotOverwriteCapturedBaselineAsync()
    {
        await using CacheFileCountBackgroundTests.CountRunHarness harness =
            await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();

        string stateDirectory = harness.Paths.GetStateDirectory();
        Directory.CreateDirectory(stateDirectory);
        string baselinePath = Path.Combine(stateDirectory, "detection_usage_baseline.json");
        DateTime oldCapturedAtUtc = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string padding = new(' ', 64 * 1024);
        string oldJson =
            $$"""{"usedCacheSizeAtDetection":100,"usedCacheSizeByMountAtDetection":{},"capturedAtUtc":"{{oldCapturedAtUtc:O}}"}"""
            + padding;
        await File.WriteAllTextAsync(baselinePath, oldJson);

        PrefillContainerOrchestrationTests.HeldContinuations holding = new();
        Task<bool> loadTask;
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(holding);
        try
        {
            loadTask = harness.Service.IsDetectionSummaryStaleAsync(liveUsedCacheSize: 100L);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        // Confirm the file read posted its continuation to our context before proceeding.
        await holding.Posted.Task.WaitAsync(Bound);

        Task captureTask = Task.Run(() => harness.Service.CaptureDetectionUsageBaselineAsync());
        await Task.WhenAny(captureTask, Task.Delay(250));

        holding.Release();
        await Task.WhenAll(loadTask, captureTask).WaitAsync(Bound);

        CacheManagementService.DetectionUsageBaseline? storedField =
            (CacheManagementService.DetectionUsageBaseline?)CacheScanGateHarness.GetField(
                harness.Service,
                "_detectionUsageBaseline");
        string storedJson = await File.ReadAllTextAsync(baselinePath);
        CacheManagementService.DetectionUsageBaseline? storedFile = JsonSerializer.Deserialize<CacheManagementService.DetectionUsageBaseline>(
            storedJson,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        Assert.NotNull(storedField);
        Assert.NotNull(storedFile);
        Assert.NotEqual(100L, storedFile.UsedCacheSizeAtDetection);
        Assert.Equal(storedFile.UsedCacheSizeAtDetection, storedField.UsedCacheSizeAtDetection);
        Assert.Equal(storedFile.CapturedAtUtc, storedField.CapturedAtUtc);
        Assert.True(storedField.CapturedAtUtc > oldCapturedAtUtc);
    }

    [Fact]
    public async Task ABaselineWriteThatCannotFinish_LeavesTheSavedBaselineAsync()
    {
        await using CacheFileCountBackgroundTests.CountRunHarness harness =
            await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();

        string stateDirectory = harness.Paths.GetStateDirectory();
        Directory.CreateDirectory(stateDirectory);
        string baselinePath = Path.Combine(stateDirectory, "detection_usage_baseline.json");
        string saved = """{"usedCacheSizeAtDetection":100,"usedCacheSizeByMountAtDetection":{},"capturedAtUtc":"2026-01-01T00:00:00.0000000Z"}""";
        await File.WriteAllTextAsync(baselinePath, saved);
        // The new baseline is written beside the saved one first; a folder of that name refuses the write.
        Directory.CreateDirectory(baselinePath + ".tmp");

        await harness.Service.CaptureDetectionUsageBaselineAsync();
        Assert.Equal(saved, await File.ReadAllTextAsync(baselinePath));

        Directory.Delete(baselinePath + ".tmp");
        await harness.Service.CaptureDetectionUsageBaselineAsync();
        Assert.NotEqual(saved, await File.ReadAllTextAsync(baselinePath));
        Assert.False(File.Exists(baselinePath + ".tmp"));
    }
}
