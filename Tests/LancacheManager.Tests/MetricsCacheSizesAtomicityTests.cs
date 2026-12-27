using System.Diagnostics.Metrics;
using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class MetricsCacheSizesAtomicityTests
{
    private const string CapacityGauge = "lancache_cache_capacity_bytes";
    private const string UsedGauge = "lancache_cache_used_bytes";
    private const string FreeGauge = "lancache_cache_free_bytes";
    private const string RatioGauge = "lancache_cache_usage_ratio";

    [Fact]
    public async Task ScrapingCacheSizeGaugesDuringRefreshNeverMixesTwoSnapshotsAsync()
    {
        if (!OperatingSystem.IsLinux()) return;

        await using CacheFileCountBackgroundTests.CountRunHarness harness =
            await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync(datasourceNames: ["alpha"]);
        ResolvedDatasource alpha = harness.Datasources.GetDatasource("alpha")!;
        await using TestDatabase metricsDatabase = await TestDatabase.CreateAsync();
        using LancacheMetricsService metrics = CacheScanGateHarness.NewMetrics();

        await MetricsPrefillSeparationTests.RefreshAsync(metrics, metricsDatabase, separate: false, harness.Service);
        (long? Capacity, long? Used, long? Free, double? Ratio) initial = ScrapeAll(metrics);
        Assert.True(initial.Capacity > 0 && initial.Used > 0 && initial.Free > 0 && initial.Ratio > 0);

        using var stop = new CancellationTokenSource();
        string? torn = null;
        int scrapes = 0;

        Task reader = Task.Run(() =>
        {
            Meter meter = MetricsPrefillSeparationTests.Field<Meter>(metrics, "_meter");
            long? capacity = null;
            long? used = null;
            long? free = null;
            double? ratio = null;
            using var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, current) =>
            {
                if (ReferenceEquals(instrument.Meter, meter)
                    && instrument.Name is CapacityGauge or UsedGauge or FreeGauge or RatioGauge)
                {
                    current.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            {
                switch (instrument.Name)
                {
                    case CapacityGauge: capacity = value; break;
                    case UsedGauge: used = value; break;
                    case FreeGauge: free = value; break;
                }
            });
            listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
            {
                if (instrument.Name == RatioGauge)
                {
                    ratio = value;
                }
            });
            listener.Start();

            while (!stop.IsCancellationRequested)
            {
                capacity = null;
                used = null;
                free = null;
                ratio = null;
                listener.RecordObservableInstruments();
                scrapes++;

                bool allZero = capacity == 0 && used == 0 && free == 0 && ratio == 0;
                bool allPositive = capacity > 0 && used > 0 && free > 0 && ratio > 0;
                if (!allZero && !allPositive)
                {
                    torn = $"capacity={capacity}, used={used}, free={free}, ratio={ratio}";
                    stop.Cancel();
                    break;
                }
            }
        });

        try
        {
            for (int iteration = 0; iteration < 1500 && !stop.IsCancellationRequested; iteration++)
            {
                alpha.Enabled = (iteration & 1) == 1;
                await MetricsPrefillSeparationTests.RefreshAsync(metrics, metricsDatabase, separate: false, harness.Service);
            }
        }
        finally
        {
            stop.Cancel();
            await reader.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(scrapes > 0, "no scrape ran during the refresh loop");
        Assert.Null(torn);
    }

    private static (long? Capacity, long? Used, long? Free, double? Ratio) ScrapeAll(LancacheMetricsService metrics)
    {
        Meter meter = MetricsPrefillSeparationTests.Field<Meter>(metrics, "_meter");
        long? capacity = null;
        long? used = null;
        long? free = null;
        double? ratio = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, meter)
                && instrument.Name is CapacityGauge or UsedGauge or FreeGauge or RatioGauge)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            switch (instrument.Name)
            {
                case CapacityGauge: capacity = value; break;
                case UsedGauge: used = value; break;
                case FreeGauge: free = value; break;
            }
        });
        listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
        {
            if (instrument.Name == RatioGauge)
            {
                ratio = value;
            }
        });
        listener.Start();
        listener.RecordObservableInstruments();
        return (capacity, used, free, ratio);
    }
}
