using System.Text.Json;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// A Steam download logged after a removal's cache step began keeps its rows, since its files may be on disk again.
/// Its access.log lines have to stay with it, or a read of the log from its first line no longer finds it. The purge
/// names Steam lines by depot and by URL, so neither a depot that download carries, nor a URL it requested, may be
/// purged: not by a game removal, not by a whole-service removal, and not when the URL came from the removal binary's
/// report, which read its keep set before that download was logged.
/// </summary>
public sealed class KeptSteamDownloadLogLinesTests
{
    // The app RemovalLogStepTests.Metrics names.
    private const long SteamAppId = 570;
    private const uint Depot = 1;
    private const string RemovedUrl = "/old/alpha";
    private const string LateUrl = "/late/alpha";
    private const string SharedUrl = "/shared/alpha";

    public enum SameAppDownloadLogged
    {
        BeforeTheRemoval,
        DuringTheCacheStep
    }

    [Theory]
    [InlineData(SameAppDownloadLogged.BeforeTheRemoval)]
    [InlineData(SameAppDownloadLogged.DuringTheCacheStep)]
    public async Task ASteamRemovalNeverPurgesTheLinesOfADownloadItKeepsAsync(SameAppDownloadLogged logged)
    {
        await using var harness = await CreateHarnessAsync(OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.ReportDepotIds.Add(Depot);
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            RemovalLogStepTests.AddRow(seed, "alpha", "steam", SteamAppId, Depot, RemovedUrl);
            if (logged == SameAppDownloadLogged.BeforeTheRemoval)
            {
                RemovalLogStepTests.AddRow(seed, "alpha", "steam", SteamAppId, Depot, LateUrl);
            }
            await seed.SaveChangesAsync();
        }
        // The live import logs another download of the game, on the same depot, while alpha's cache step runs.
        if (logged == SameAppDownloadLogged.DuringTheCacheStep)
        {
            RemovalLogStepTests.LogDuringAlphasCacheStep(rust, Depot, LateUrl);
        }

        var (purgedDepots, purgedUrls) = await PurgeOfAlphaAsync(harness, OperationType.GameRemoval);

        await using var check = rust.Contexts.CreateDbContext();
        var kept = await check.LogEntries
            .Where(logEntry => logEntry.Datasource == "alpha" && logEntry.Download!.SteamAppId == SteamAppId)
            .Select(logEntry => new { logEntry.Url, logEntry.Download!.DepotId })
            .ToListAsync();
        var keptLinesPurged = kept
            .Where(row => purgedUrls.Contains(row.Url) || (row.DepotId is { } depot && purgedDepots.Contains(depot)))
            .Select(row => row.Url)
            .ToList();
        Assert.True(
            keptLinesPurged.Count == 0,
            $"logged {logged}, the removal kept {JsonSerializer.Serialize(keptLinesPurged)} but its purge of alpha names them " +
            $"(depots {JsonSerializer.Serialize(purgedDepots)}, urls {JsonSerializer.Serialize(purgedUrls)})");
        Assert.True(
            purgedUrls.Contains(RemovedUrl) || purgedDepots.Contains(Depot),
            $"logged {logged}, the purge of alpha no longer names the removed download's lines: " +
            $"depots {JsonSerializer.Serialize(purgedDepots)}, urls {JsonSerializer.Serialize(purgedUrls)}");
    }

    /// <summary>
    /// Removing the whole Steam service keeps a download logged during the cache step; a URL that download requested
    /// also belongs to a removed download, and the line of it the kept download wrote has to stay.
    /// </summary>
    [Fact]
    public async Task AWholeServiceRemovalKeepsTheLinesOfAUrlADownloadLoggedDuringTheCacheStepRequestedAsync()
    {
        await using var harness = await CreateHarnessAsync(OperationType.ServiceRemoval);
        var rust = harness.Rust;
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            RemovalLogStepTests.AddRow(seed, "alpha", "steam", SteamAppId, depotId: null, RemovedUrl);
            RemovalLogStepTests.AddRow(seed, "alpha", "steam", SteamAppId, depotId: null, SharedUrl);
            await seed.SaveChangesAsync();
        }
        RemovalLogStepTests.LogDuringAlphasCacheStep(rust, depotId: null, SharedUrl);

        var (_, purgedUrls) = await PurgeOfAlphaAsync(harness, OperationType.ServiceRemoval);

        Assert.True(
            !purgedUrls.Contains(SharedUrl) && purgedUrls.Contains(RemovedUrl),
            $"the steam removal kept the download that requested {SharedUrl} during its cache step, so its purge of alpha "
            + $"must name {RemovedUrl} and not {SharedUrl}; it names {JsonSerializer.Serialize(purgedUrls)}");
    }

    /// <summary>
    /// The removal binary lists the URLs whose lines go, from a keep set it read before the cache step; a download
    /// logged during that step requested one of them, and the removal keeps that download, so its line has to stay.
    /// </summary>
    [Fact]
    public async Task AReportedUrlADownloadLoggedDuringTheCacheStepRequestedKeepsItsLineAsync()
    {
        await using var harness = await CreateHarnessAsync(OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.ReportDepotIds.Add(Depot);
        rust.ReportUrls.Add(LateUrl);
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            RemovalLogStepTests.AddRow(seed, "alpha", "steam", SteamAppId, Depot, RemovedUrl);
            await seed.SaveChangesAsync();
        }
        // No depot: its line is named only by the URL.
        RemovalLogStepTests.LogDuringAlphasCacheStep(rust, depotId: null, LateUrl);

        var (purgedDepots, purgedUrls) = await PurgeOfAlphaAsync(harness, OperationType.GameRemoval);

        Assert.True(
            !purgedUrls.Contains(LateUrl) && purgedDepots.Contains(Depot),
            $"the removal kept the download that requested {LateUrl} during its cache step, so its purge of alpha must "
            + $"name depot {Depot} and not {LateUrl}; it names depots {JsonSerializer.Serialize(purgedDepots)}, "
            + $"urls {JsonSerializer.Serialize(purgedUrls)}");
    }

    private static Task<RemovalRepairHarness> CreateHarnessAsync(OperationType type) =>
        RemovalRepairHarness.CreateProducerAsync(
            Path.Combine(Path.GetTempPath(), "lm-kept-steam-download-" + Guid.NewGuid().ToString("N")),
            type);

    /// <summary>Runs the removal to its end and returns what its last purge of alpha's logs names.</summary>
    private static async Task<(List<long> Depots, List<string?> Urls)> PurgeOfAlphaAsync(
        RemovalRepairHarness harness,
        OperationType type)
    {
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        var config = harness.CreateConfig(
            type,
            RemovalLogStepTests.Metrics(type),
            async (operationId, cancellationToken, report) =>
            {
                if (type == OperationType.ServiceRemoval)
                {
                    var service = await harness.Manager.RemoveServiceFromCacheAsync(
                        "steam",
                        RemovalLogStepTests.Progress(report),
                        operationId,
                        removalMode: null,
                        cancellationToken);
                    return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
                }
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    RemovalLogStepTests.Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(harness.Tracker, harness.NotificationService, config);
        await harness.WaitForTerminalAsync(operationId);
        await harness.WaitForCompletedRepairAsync(operationId);

        var alphaPurge = rust.Launches
            .Where(launch => launch.Purge && launch.Logs!.EndsWith("alpha-logs", StringComparison.Ordinal))
            .Select(launch => launch.PurgeInput!.Value)
            .Last();
        // A whole-service purge sends no depots.
        List<long> depots = alphaPurge.TryGetProperty("depot_ids", out var depotIds) && depotIds.ValueKind == JsonValueKind.Array
            ? [.. depotIds.EnumerateArray().Select(depot => depot.GetInt64())]
            : [];
        var urls = alphaPurge.GetProperty("urls").EnumerateArray().Select(url => url.GetString()).ToList();
        return (depots, urls);
    }
}
