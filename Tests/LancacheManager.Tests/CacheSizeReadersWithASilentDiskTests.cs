using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// While one of two cache disks does not answer, a Run Now of the usage snapshot says why it recorded nothing, and
/// the used space of the other disk is neither saved as a detection baseline nor compared with one.
/// </summary>
public sealed class CacheSizeReadersWithASilentDiskTests
{
    [Fact]
    public async Task ARunNowOfTheSnapshotEndsSkippedOnTheMissingDiskAsync()
    {
        await using CacheFileCountBackgroundTests.CountRunHarness harness =
            await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync(datasourceNames: ["alpha", "beta"]);
        await using ServiceProvider services = new ServiceCollection()
            .AddScoped<AppDbContext>(_ => harness.Contexts.CreateDbContext())
            .BuildServiceProvider();
        using var snapshots = new CacheSnapshotService(
            services,
            services.GetRequiredService<IServiceScopeFactory>(),
            harness.Service,
            (StateService)harness.StateService,
            NullLogger<CacheSnapshotService>.Instance,
            new ConfigurationBuilder().Build(),
            harness.Notifications,
            harness.Tracker);
        snapshots.SelectRunNotice(new RunNotice(NotificationMode.Manual, RunTrigger.Manual));

        TaskCompletionSource<bool> mount = await StalledCacheMountReasonTests.StallAsync(
            harness.Datasources.GetDatasource("beta")!.CachePath);
        try
        {
            await ScheduledServiceStartupTests.InvokeScopedWorkAsync(snapshots);
        }
        finally
        {
            mount.TrySetResult(true);
        }

        OperationInfo ended = harness.Tracker.GetOperation(Assert.Single(harness.Tracker.GetRuns().Runs).OperationId)!;
        Assert.Equal(OperationStatus.Skipped, ended.Status);
        Assert.Equal("signalr.scheduledRun.cacheSnapshot.diskNotAnswering", ended.Message);
        await using AppDbContext context = harness.Contexts.CreateDbContext();
        Assert.Equal(0, await context.CacheSnapshots.CountAsync());
    }

    [Fact]
    public async Task TheUsedSpaceOfTheOtherDiskIsNoDetectionBaselineAsync()
    {
        // The second disk is /dev/shm, a mount of its own beside the temp folder's.
        if (!OperatingSystem.IsLinux()) return;

        const string sharedMemory = "/dev/shm";
        string otherDisk = Path.Combine(sharedMemory, "lm-silent-disk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(otherDisk);
        try
        {
            await using CacheFileCountBackgroundTests.CountRunHarness harness =
                await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync(datasourceNames: ["alpha", "beta"]);
            harness.Datasources.GetDatasource("beta")!.CachePath = otherDisk;
            string baselinePath = Path.Combine(harness.Paths.GetStateDirectory(), "detection_usage_baseline.json");
            Directory.CreateDirectory(harness.Paths.GetStateDirectory());

            // The baseline reads the disk by its mount, the sizes read it by the cache folder.
            TaskCompletionSource<bool> mount = await StalledCacheMountReasonTests.StallAsync(sharedMemory);
            TaskCompletionSource<bool> folder = await StalledCacheMountReasonTests.StallAsync(otherDisk);
            try
            {
                await harness.Service.CaptureDetectionUsageBaselineAsync();
                Assert.False(File.Exists(baselinePath), "the used space without one disk was saved as the baseline");

                long usedOnOther = (await harness.Service.GetCacheInfoAsync()).UsedCacheSize;
                Assert.True(usedOnOther > 0);
                await File.WriteAllTextAsync(
                    baselinePath,
                    "{\"usedCacheSizeAtDetection\":" + usedOnOther
                        + ",\"usedCacheSizeByMountAtDetection\":{},\"capturedAtUtc\":\"2026-01-01T00:00:00Z\"}");

                Assert.True(
                    await harness.Service.IsDetectionSummaryStaleAsync(),
                    "the used space without one disk was taken for the whole cache");
            }
            finally
            {
                folder.TrySetResult(true);
                mount.TrySetResult(true);
            }
        }
        finally
        {
            Directory.Delete(otherDisk, recursive: true);
        }
    }
}
