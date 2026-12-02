using System.Text.Json;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A log purge rewrites one datasource's logs, so a removed or evicted download's URL keeps its lines there only when
/// a download kept in that same datasource requested it. A holder in another datasource has its own lines in its own
/// log; counting it leaves the removed game's lines in this log with no row left to claim them, and reading this log
/// again from its first line brings the removed game back.
/// </summary>
public sealed class SharedUrlPurgePerDatasourceTests
{
    private const string Service = "xbox";
    private const string GameName = "Removed Product";
    private const string GameKey = "9NREMOVED";
    private const string OtherGameName = "Kept Product";
    private const string OtherGameKey = "9NKEPT";
    private const string OwnUrl = "/own/alpha";
    private const string SharedUrl = "/shared/index";

    public enum HolderInTheOtherDatasource
    {
        // The live run: another product's download in beta requested the URL; the named remover's report leaves the
        // URL out, as its keep query counts that download.
        AnotherGameOnTheLiveRun,

        // A redone log step after beta's cache step failed: the removed game's own rows in beta are still there, and
        // a redo sends no report.
        TheSameGameOnARedoneLogStep
    }

    [LinuxTheory]
    [InlineData(HolderInTheOtherDatasource.AnotherGameOnTheLiveRun)]
    [InlineData(HolderInTheOtherDatasource.TheSameGameOnARedoneLogStep)]
    public async Task AGameRemovalPurgesItsUrlFromADatasourceWhereNoKeptDownloadHoldsItAsync(HolderInTheOtherDatasource holder)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(
            Path.Combine(Path.GetTempPath(), "lm-shared-url-per-datasource-" + Guid.NewGuid().ToString("N")),
            OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.NamedGame = (Service, GameName, GameKey);
        var redo = holder == HolderInTheOtherDatasource.TheSameGameOnARedoneLogStep;
        rust.BetaSucceeds = !redo;
        rust.ReportUrls.Add(OwnUrl);
        if (redo)
        {
            // The live purge of alpha fails after it started, so the repair redoes alpha's log step; beta's cache step
            // fails, so beta keeps the game's rows.
            rust.ReportUrls.Add(SharedUrl);
            rust.FailingPurges = 1;
        }
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            NamedGameRemovalArgumentTests.AddRow(seed, "alpha", GameName, GameKey, OwnUrl);
            NamedGameRemovalArgumentTests.AddRow(seed, "alpha", GameName, GameKey, SharedUrl);
            if (redo)
            {
                NamedGameRemovalArgumentTests.AddRow(seed, "beta", GameName, GameKey, SharedUrl);
            }
            else
            {
                NamedGameRemovalArgumentTests.AddRow(seed, "beta", OtherGameName, OtherGameKey, SharedUrl);
            }
            await seed.SaveChangesAsync();
        }

        var metrics = new RemovalMetrics { EntityKey = GameName, EntityName = GameName, EntityKind = "named", Service = Service };
        var config = harness.CreateConfig(OperationType.GameRemoval, metrics, async (operationId, cancellationToken, report) =>
        {
            var removal = await harness.Manager.RemoveNamedGameFromCacheAsync(
                Service,
                GameName,
                GameKey,
                cancellationToken,
                (percent, stage, context, files, bytes) => report(new RemovalProgressUpdate(percent, stage, context, files, bytes)),
                operationId);
            return (removal.CacheFilesDeleted, checked((long)removal.TotalBytesFreed));
        });
        if (redo)
        {
            harness.ReleaseRust();
        }
        var operationId = await TrackedRemovalOperationRunner.StartAsync(harness.Tracker, harness.NotificationService, config);
        await harness.WaitForTerminalAsync(operationId);
        await harness.WaitForCompletedRepairAsync(operationId);

        // The last purge of alpha's logs is the live one, or the repair's redo.
        var alphaPurge = rust.Launches
            .Where(launch => launch.Purge && launch.Logs!.EndsWith("alpha-logs", StringComparison.Ordinal))
            .Select(launch => launch.PurgeInput!.Value)
            .LastOrDefault();
        Assert.True(alphaPurge.ValueKind == JsonValueKind.Object, "alpha's log step never purged");
        var purged = alphaPurge.GetProperty("urls").EnumerateArray().Select(url => url.GetString()).ToList();
        Assert.True(
            purged.Contains(SharedUrl),
            $"with {holder}, alpha's purge kept {SharedUrl}, which no download kept in alpha holds: {JsonSerializer.Serialize(purged)}");
    }

    public enum EvictionRemoval
    {
        EveryEvictedDownload,
        OneService
    }

    [Theory]
    [InlineData(EvictionRemoval.EveryEvictedDownload)]
    [InlineData(EvictionRemoval.OneService)]
    public async Task AnEvictionPurgeRemovesAUrlFromEachDatasourceUnlessADownloadKeptThereHoldsItAsync(EvictionRemoval removal)
    {
        await using var run = await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(
            ("alpha", ["access.log"], false),
            ("beta", ["access.log"], false));
        // Evicted in alpha; beta's still-cached download of the same service requested the same URL.
        await CacheScanDetectionPhaseTests.SeedEvictedDownloadAsync(run.Database, "alpha", SharedUrl);
        await using (var seed = new AppDbContext(run.Database.Options))
        {
            var cached = CacheScanDetectionPhaseTests.ClearedDownload("cached", "beta", DateTime.UtcNow.AddHours(-1));
            seed.Downloads.Add(cached);
            await seed.SaveChangesAsync();
            seed.LogEntries.Add(new LogEntryRecord
            {
                Timestamp = DateTime.UtcNow,
                ClientIp = cached.ClientIp,
                Service = cached.Service,
                Method = "GET",
                Url = SharedUrl,
                StatusCode = 200,
                Datasource = "beta",
                DownloadId = cached.Id
            });
            await seed.SaveChangesAsync();
        }

        var removalId = removal == EvictionRemoval.EveryEvictedDownload
            ? await run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None)
            : await run.Scan.StartScopedEvictionRemovalAsync(EvictionScope.Service, "steam", null, null, CancellationToken.None);
        await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, removalId);
        await run.WaitForCompletedRepairAsync(removalId);

        List<string?> PurgedFrom(string datasource) => run.Rust.Runs
            .Where(purge => Path.GetFileName(Path.TrimEndingDirectorySeparator(purge.Logs)) == datasource)
            .SelectMany(purge => JsonDocument.Parse(purge.Input).RootElement.GetProperty("urls").EnumerateArray()
                .Select(url => url.GetString()))
            .ToList();
        var alpha = PurgedFrom("alpha");
        var beta = PurgedFrom("beta");
        Assert.True(
            alpha.Contains(SharedUrl) && !beta.Contains(SharedUrl),
            $"{removal}: alpha's purge must remove {SharedUrl}, held only by beta's download, and beta's must keep it; " +
            $"alpha purged {JsonSerializer.Serialize(alpha)}, beta purged {JsonSerializer.Serialize(beta)}");
    }
}
