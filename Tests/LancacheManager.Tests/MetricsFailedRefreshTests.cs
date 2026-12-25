using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// A metrics refresh that failed is tried again on the loop's next turn, so the scrape after that turn reads the
/// current figures. Without the second try the first scrape after a start reads zeros.
/// </summary>
[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class MetricsFailedRefreshTests
{
    [Fact]
    public async Task TheTurnAfterAFailedRefreshFillsTheNextScrapeAsync()
    {
        string[][] orders =
        [
            ["failed turn", "turn"],
            ["failed turn", "failed turn", "turn"],
            ["scrape", "failed turn", "turn"],
            ["failed turn", "scrape", "turn"],
            ["turn", "scrape", "download", "failed turn", "turn"],
            ["turn", "scrape", "download", "failed turn", "scrape", "turn"]
        ];

        await using TestDatabase database = await TestDatabase.CreateAsync();
        long downloads = 0;

        await DownloadAsync(database);
        downloads++;
        var wrong = new List<string>();
        foreach (string[] order in orders)
        {
            long ticks = 0;
            using var metrics = new LancacheMetricsService(
                CacheScanGateHarness.MetricsServices(),
                NullLogger<LancacheMetricsService>.Instance,
                new ConfigurationBuilder().Build(),
                () => ++ticks,
                () => new DownloadSpeedSnapshot());

            foreach (string step in order)
            {
                switch (step)
                {
                    case "turn":
                        await TurnAsync(metrics, database);
                        break;
                    case "failed turn":
                        await FailedTurnAsync(metrics, database);
                        break;
                    case "scrape":
                        Scrape(metrics);
                        break;
                    case "download":
                        await DownloadAsync(database);
                        downloads++;
                        break;
                    default:
                        throw new NotSupportedException(step);
                }
            }

            long scraped = Scrape(metrics);
            if (scraped != downloads)
            {
                wrong.Add($"{string.Join(", ", order)}: the scrape reads {scraped} downloads of {downloads}");
            }
        }

        Assert.True(wrong.Count == 0,
            "a failed refresh was not tried again before the next scrape:\n" + string.Join("\n", wrong));
    }

    /// <summary>Only a scrape reads the figures, so a turn with no scrape since the last refresh does not run the queries again.</summary>
    [Fact]
    public async Task ATurnWithNoScrapeSinceTheLastRefreshKeepsItsFiguresAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        using LancacheMetricsService metrics = CacheScanGateHarness.NewMetrics();

        await DownloadAsync(database);
        await TurnAsync(metrics, database);
        await DownloadAsync(database);
        await TurnAsync(metrics, database);

        Assert.Equal(1, Scrape(metrics));
    }

    private static Task DownloadAsync(TestDatabase database)
    {
        DateTime start = DateTime.UtcNow.AddHours(-1);
        return PrefillTrafficSeparationTests.SeedAsync(database, new Download
        {
            Service = "steam",
            ClientIp = "10.0.0.1",
            StartTimeUtc = start,
            EndTimeUtc = start.AddMinutes(5),
            CacheHitBytes = 1000
        });
    }

    private static Task TurnAsync(LancacheMetricsService metrics, TestDatabase database) =>
        MetricsPrefillSeparationTests.RefreshAsync(metrics, database, separate: false, step: "ExecuteWorkAsync");

    /// <summary>A turn whose download query the database refuses, because the table is away.</summary>
    private static async Task FailedTurnAsync(LancacheMetricsService metrics, TestDatabase database)
    {
        await using AppDbContext context = database.Factory.CreateDbContext();
        await context.Database.ExecuteSqlRawAsync("""ALTER TABLE "Downloads" RENAME TO "DownloadsAway" """);
        Exception? failure = await Record.ExceptionAsync(() => TurnAsync(metrics, database));
        await context.Database.ExecuteSqlRawAsync("""ALTER TABLE "DownloadsAway" RENAME TO "Downloads" """);

        // A turn that skips its refresh ends without an error.
        if (failure is not null) Assert.IsType<PostgresException>(failure);
    }

    private static long Scrape(LancacheMetricsService metrics)
    {
        long downloads = CacheSizeWithASilentDiskTests.ExportedCapacity(metrics, "lancache_downloads_total");
        metrics.RecordScrape();
        return downloads;
    }
}
