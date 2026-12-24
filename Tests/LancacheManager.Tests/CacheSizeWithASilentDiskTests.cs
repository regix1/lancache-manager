using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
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
/// With two cache disks of which one does not answer, the sizes of the other are not the cache's sizes: the read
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
            IConfiguration configuration = new ConfigurationBuilder().Build();
            using var snapshots = new CacheSnapshotService(
                services,
                services.GetRequiredService<IServiceScopeFactory>(),
                harness.Service,
                (StateService)harness.StateService,
                NullLogger<CacheSnapshotService>.Instance,
                configuration,
                harness.Notifications,
                harness.Tracker);
            await using TestDatabase metricsDatabase = await TestDatabase.CreateAsync();
            using var metrics = new LancacheMetricsService(
                CacheScanGateHarness.MetricsServices(),
                NullLogger<LancacheMetricsService>.Instance,
                configuration,
                Stopwatch.GetTimestamp,
                () => new DownloadSpeedSnapshot { StreamId = "silent-disk-tests" });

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

    private static async Task<int> CountSnapshotsAsync(CacheFileCountBackgroundTests.CountRunHarness harness)
    {
        await using AppDbContext context = harness.Contexts.CreateDbContext();
        return await context.CacheSnapshots.CountAsync();
    }

    internal static long ExportedCapacity(LancacheMetricsService metrics, string gauge = "lancache_cache_capacity_bytes")
    {
        Meter meter = MetricsPrefillSeparationTests.Field<Meter>(metrics, "_meter");
        long exported = -1;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, meter) && instrument.Name == gauge)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => exported = value);
        listener.Start();
        listener.RecordObservableInstruments();
        return exported;
    }
}
