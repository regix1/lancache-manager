using System.Diagnostics.Metrics;
using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// With two cache disks of which one is missing or does not answer, the sizes of the other are not the cache's sizes: the read
/// names the missing datasource, the usage history stores no point and the exported metrics keep their last values.
/// </summary>
public sealed class CacheSizeWithASilentDiskTests
{
    [Fact]
    public async Task ADiskThatDoesNotAnswerIsNamedAndItsPartialSizesAreNeitherStoredNorExportedAsync()
    {
        // The second disk is /dev/shm, a mount of its own beside the temp folder's.
        if (!OperatingSystem.IsLinux()) return;

        string otherDisk = Path.Combine("/dev/shm", "lm-silent-disk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(otherDisk);
        try
        {
            await using CacheFileCountBackgroundTests.CountRunHarness harness =
                await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync(datasourceNames: ["alpha", "beta"]);
            harness.Datasources.GetDatasource("beta")!.CachePath = otherDisk;
            await using ServiceProvider services = new ServiceCollection()
                .AddScoped<AppDbContext>(_ => harness.Contexts.CreateDbContext())
                .BuildServiceProvider();
            using CacheSnapshotService snapshots = NewSnapshots(harness, services);
            await using TestDatabase metricsDatabase = await TestDatabase.CreateAsync();
            using LancacheMetricsService metrics = CacheScanGateHarness.NewMetrics();

            CacheInfo complete = await harness.Service.GetCacheInfoAsync();
            await ScheduledServiceStartupTests.InvokeScopedWorkAsync(snapshots);
            await MetricsPrefillSeparationTests.RefreshAsync(metrics, metricsDatabase, separate: false, harness.Service);
            Assert.Equal(1, await CountSnapshotsAsync(harness));
            Assert.Equal(complete.TotalCacheSize, ExportedCapacity(metrics));

            var wrong = new List<string>();
            foreach (string silent in new[] { "alpha", "beta" })
            {
                Assert.DoesNotContain(silent, JsonSerializer.Serialize(complete), StringComparison.Ordinal);
                TaskCompletionSource<bool> mount = await StalledCacheMountReasonTests.StallAsync(
                    harness.Datasources.GetDatasource(silent)!.CachePath);
                try
                {
                    CacheInfo partial = await harness.Service.GetCacheInfoAsync();
                    Assert.True(partial.TotalCacheSize < complete.TotalCacheSize, "both disks answered, so the test proves nothing");
                    if (!JsonSerializer.Serialize(partial).Contains(silent, StringComparison.Ordinal))
                    {
                        wrong.Add($"{silent} silent: the sizes answer {partial.TotalCacheSize} of {complete.TotalCacheSize} bytes and do not name {silent}");
                    }

                    int before = await CountSnapshotsAsync(harness);
                    await ScheduledServiceStartupTests.InvokeScopedWorkAsync(snapshots);
                    int stored = await CountSnapshotsAsync(harness) - before;
                    if (stored != 0)
                    {
                        wrong.Add($"{silent} silent: the usage history stored {stored} point without that disk");
                    }

                    await MetricsPrefillSeparationTests.RefreshAsync(metrics, metricsDatabase, separate: false, harness.Service);
                    long exported = ExportedCapacity(metrics);
                    if (exported != complete.TotalCacheSize)
                    {
                        wrong.Add($"{silent} silent: the metrics export a capacity of {exported} instead of the last full {complete.TotalCacheSize}");
                    }
                }
                finally
                {
                    mount.TrySetResult(true);
                }

                // Once the disk answers, the next run stores its point again.
                int beforeAnswer = await CountSnapshotsAsync(harness);
                await ScheduledServiceStartupTests.InvokeScopedWorkAsync(snapshots);
                Assert.Equal(beforeAnswer + 1, await CountSnapshotsAsync(harness));
            }

            Assert.True(wrong.Count == 0,
                "the sizes of the disks that answered were taken for the whole cache:\n" + string.Join("\n", wrong));
        }
        finally
        {
            Directory.Delete(otherDisk, recursive: true);
        }
    }

    /// <summary>
    /// A cache folder that does not exist is a disk the sizes leave out, like one that does not answer. Once it is
    /// back, a point is stored as before.
    /// </summary>
    [Fact]
    public async Task AMissingCacheFolderIsNamedAndNoPointIsStoredWithoutItAsync()
    {
        if (!OperatingSystem.IsLinux()) return;

        await AssertMissingDiskIsNamedAndSkippedAsync((_, betaFolder) =>
        {
            Directory.Delete(betaFolder, recursive: true);
        });
    }

    /// <summary>
    /// A cache folder whose mount point does not exist as a directory is a disk the sizes leave out, like one that
    /// does not answer. Once it is back, a point is stored as before.
    /// </summary>
    [NonDirectoryMountFact]
    public async Task AMissingMountPointIsNamedAndNoPointIsStoredWithoutItAsync()
    {
        string? missingMount = FindNonDirectoryMount();
        Assert.NotNull(missingMount);

        await AssertMissingDiskIsNamedAndSkippedAsync((beta, _) =>
        {
            // The path names the parent folder, while by its text it lies under the non-directory mount point.
            beta.CachePath = missingMount + "/..";
            Assert.True(Directory.Exists(beta.CachePath));
        });
    }

    private static async Task AssertMissingDiskIsNamedAndSkippedAsync(Action<ResolvedDatasource, string> makeMissing)
    {
        await using CacheFileCountBackgroundTests.CountRunHarness harness =
            await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync(datasourceNames: ["alpha", "beta"]);
        await using ServiceProvider services = new ServiceCollection()
            .AddScoped<AppDbContext>(_ => harness.Contexts.CreateDbContext())
            .BuildServiceProvider();
        using CacheSnapshotService snapshots = NewSnapshots(harness, services);
        ResolvedDatasource beta = harness.Datasources.GetDatasource("beta")!;
        string betaFolder = beta.CachePath;
        Assert.Empty((await harness.Service.GetCacheInfoAsync()).DatasourcesNotAnswering);
        await ScheduledServiceStartupTests.InvokeScopedWorkAsync(snapshots);
        Assert.Equal(1, await CountSnapshotsAsync(harness));

        makeMissing(beta, betaFolder);

        Assert.Equal(["beta"], (await harness.Service.GetCacheInfoAsync()).DatasourcesNotAnswering);
        await ScheduledServiceStartupTests.InvokeScopedWorkAsync(snapshots);
        Assert.Equal(1, await CountSnapshotsAsync(harness));
        snapshots.SelectRunNotice(new RunNotice(NotificationMode.Manual, RunTrigger.Manual));
        await ScheduledServiceStartupTests.InvokeScopedWorkAsync(snapshots);
        Assert.Equal(1, await CountSnapshotsAsync(harness));
        OperationInfo runNow = Assert.Single(
            harness.Tracker.GetRuns().Runs.Select(row => harness.Tracker.GetOperation(row.OperationId)!),
            operation => operation.Status == OperationStatus.Skipped);
        Assert.Equal("signalr.scheduledRun.cacheSnapshot.diskNotAnswering", runNow.Message);

        beta.CachePath = betaFolder;
        Directory.CreateDirectory(betaFolder);
        await ScheduledServiceStartupTests.InvokeScopedWorkAsync(snapshots);
        Assert.Equal(2, await CountSnapshotsAsync(harness));
    }

    internal static string? FindNonDirectoryMount()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/proc/mounts"))
        {
            return null;
        }

        foreach (string line in File.ReadAllLines("/proc/mounts"))
        {
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) continue;

            string mountPoint = LinuxPathResolver.DecodeMountPath(parts[1]);
            if (mountPoint.Length > 1
                && !mountPoint.EndsWith('/')
                && !Directory.Exists(mountPoint)
                && Directory.Exists(mountPoint + "/.."))
            {
                return mountPoint;
            }
        }

        return null;
    }

    [Theory]
    [InlineData(@"/mnt/lan\040cache", "/mnt/lan cache")]
    [InlineData(@"/mnt/lan\011cache", "/mnt/lan\tcache")]
    [InlineData(@"/mnt/lan\012cache", "/mnt/lan\ncache")]
    [InlineData(@"/mnt/lan\134cache", @"/mnt/lan\cache")]
    [InlineData(@"/mnt/lan\134040cache", @"/mnt/lan\040cache")]
    [InlineData("/mnt/cache", "/mnt/cache")]
    public void AMountPathIsReadAsItIsOnTheDisk(string written, string path)
    {
        Assert.Equal(path, LinuxPathResolver.DecodeMountPath(written));
    }

    [Theory]
    [InlineData("/mnt/lan cache", "/mnt/lan cache", "ro,relatime")]
    [InlineData("/mnt/lan cache/steam", "/mnt/lan cache", "ro,relatime")]
    [InlineData("/mnt/cache/steam", "/mnt/cache", "ro,relatime")]
    [InlineData("/mnt/cache/deep/steam", "/mnt/cache/deep", "rw,relatime")]
    [InlineData("/mnt/cache2", "/", "rw,relatime")]
    public void TheNearestMountIsFoundByWholeFolderNames(string folder, string mountPoint, string options)
    {
        if (!OperatingSystem.IsLinux()) return;

        string[] mounts =
        [
            "overlay / overlay rw,relatime 0 0",
            @"/dev/sdb1 /mnt/lan\040cache ext4 ro,relatime 0 0",
            "/dev/sdc1 /mnt/cache/deep ext4 rw,relatime 0 0",
            "/dev/sdd1 /mnt/cache ext4 ro,relatime 0 0"
        ];

        Assert.Equal((mountPoint, options), LinuxPathResolver.FindMount(folder, mounts));
        Assert.Null(LinuxPathResolver.FindMount(folder, []));
    }

    [Fact]
    public async Task TheSizesStillLoadWhenNoCacheFolderExistsAsync()
    {
        await using CacheFileCountBackgroundTests.CountRunHarness harness =
            await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync(datasourceNames: ["alpha", "beta"]);
        foreach (ResolvedDatasource datasource in harness.Datasources.GetDatasources())
        {
            Directory.Delete(datasource.CachePath, recursive: true);
        }

        Assert.Equal(["alpha", "beta"], (await harness.Service.GetCacheInfoAsync()).DatasourcesNotAnswering);
    }

    [Fact]
    public async Task TheFourCacheSizeMetricsStartWithTheFirstCompleteReadingAsync()
    {
        if (!OperatingSystem.IsLinux()) return;

        string[] gauges =
        [
            "lancache_cache_capacity_bytes",
            "lancache_cache_used_bytes",
            "lancache_cache_free_bytes",
            "lancache_cache_usage_ratio"
        ];
        await using CacheFileCountBackgroundTests.CountRunHarness harness =
            await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync(datasourceNames: ["alpha", "beta"]);
        await using TestDatabase metricsDatabase = await TestDatabase.CreateAsync();
        using LancacheMetricsService metrics = CacheScanGateHarness.NewMetrics();
        string betaFolder = harness.Datasources.GetDatasource("beta")!.CachePath;

        await RefreshWhileSilentAsync();
        Assert.All(gauges, gauge => Assert.Null(ScrapedValue(metrics, gauge)));

        await MetricsPrefillSeparationTests.RefreshAsync(metrics, metricsDatabase, separate: false, harness.Service);
        double?[] complete = gauges.Select(gauge => ScrapedValue(metrics, gauge)).ToArray();
        Assert.All(complete, value => Assert.True(value > 0));

        await RefreshWhileSilentAsync();
        Assert.Equal(complete, gauges.Select(gauge => ScrapedValue(metrics, gauge)));

        // No cache folder is read, so the reading is complete and every size is 0.
        foreach (ResolvedDatasource datasource in harness.Datasources.GetDatasources())
        {
            datasource.Enabled = false;
        }
        using LancacheMetricsService empty = CacheScanGateHarness.NewMetrics();
        await MetricsPrefillSeparationTests.RefreshAsync(empty, metricsDatabase, separate: false, harness.Service);
        Assert.All(gauges, gauge => Assert.Equal(0, ScrapedValue(empty, gauge)));

        async Task RefreshWhileSilentAsync()
        {
            TaskCompletionSource<bool> mount = await StalledCacheMountReasonTests.StallAsync(betaFolder);
            try
            {
                await MetricsPrefillSeparationTests.RefreshAsync(metrics, metricsDatabase, separate: false, harness.Service);
            }
            finally
            {
                mount.TrySetResult(true);
            }
        }
    }

    internal static CacheSnapshotService NewSnapshots(
        CacheFileCountBackgroundTests.CountRunHarness harness,
        ServiceProvider services) => new(
        services,
        services.GetRequiredService<IServiceScopeFactory>(),
        harness.Service,
        (StateService)harness.StateService,
        NullLogger<CacheSnapshotService>.Instance,
        new ConfigurationBuilder().Build(),
        harness.Notifications,
        harness.Tracker);

    private static async Task<int> CountSnapshotsAsync(CacheFileCountBackgroundTests.CountRunHarness harness)
    {
        await using AppDbContext context = harness.Contexts.CreateDbContext();
        return await context.CacheSnapshots.CountAsync();
    }

    internal static long ExportedCapacity(LancacheMetricsService metrics, string gauge = "lancache_cache_capacity_bytes") =>
        (long)(ScrapedValue(metrics, gauge) ?? -1);

    /// <summary>The value a scrape gives for the gauge, or null when the scrape holds no such metric.</summary>
    private static double? ScrapedValue(LancacheMetricsService metrics, string gauge)
    {
        Meter meter = MetricsPrefillSeparationTests.Field<Meter>(metrics, "_meter");
        double? exported = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, meter) && instrument.Name == gauge)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => exported = value);
        listener.SetMeasurementEventCallback<double>((_, value, _, _) => exported = value);
        listener.Start();
        listener.RecordObservableInstruments();
        return exported;
    }
}

/// <summary>
/// Runs only when /proc/mounts lists a mount point that is not a directory and whose parent directory exists.
/// </summary>
internal sealed class NonDirectoryMountFactAttribute : FactAttribute
{
    public NonDirectoryMountFactAttribute()
    {
        if (CacheSizeWithASilentDiskTests.FindNonDirectoryMount() is null)
        {
            Skip = "Needs a non-directory mount point in /proc/mounts whose parent exists.";
        }
    }
}
