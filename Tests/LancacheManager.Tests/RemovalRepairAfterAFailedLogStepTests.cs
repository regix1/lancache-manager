using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// The repair of a game or service removal finishes the log step of every datasource it can. One datasource whose log
/// the app may not rewrite leaves the repair unfinished, but the other datasources' logs and download history are
/// cleaned in the same pass, and the next pass only redoes the one that failed.
/// </summary>
public sealed class RemovalRepairAfterAFailedLogStepTests
{
    private const long SteamAppId = 570;

    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.ServiceRemoval)]
    public async Task AFailedLogStepOnTheFirstDatasourceLeavesTheSecondCleanAsync(OperationType type)
    {
        await using RemovalRepairHarness harness = await RemovalRepairHarness.CreateProducerAsync(
            CanceledClearCacheScanTests.NewRoot("repair-failed-log-step"), type);
        RemovalRepairHarness.RemovalRustProcessHelper rust = harness.Rust;
        rust.BetaSucceeds = true;
        // Both log steps of the run fail, then the first one of the repair.
        rust.FailingPurges = 3;
        rust.ReportUrls.Add("/report/url");
        await using (AppDbContext seed = rust.Contexts.CreateDbContext())
        {
            RemovalLogStepTests.AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            RemovalLogStepTests.AddRow(seed, "beta", "steam", SteamAppId, depotId: 2, "/depot/2/beta");
            await seed.SaveChangesAsync();
        }
        RemovalOperationConfig<(int Files, long Bytes)> config = harness.CreateConfig(
            type, RemovalLogStepTests.Metrics(type), async (operationId, cancellationToken, report) =>
            {
                if (type == OperationType.GameRemoval)
                {
                    CacheManagementService.GameCacheRemovalReport game = await harness.Manager.RemoveGameFromCacheAsync(
                        SteamAppId, RemovalLogStepTests.Progress(report), operationId, cancellationToken);
                    return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
                }

                CacheManagementService.ServiceCacheRemovalReport service = await harness.Manager.RemoveServiceFromCacheAsync(
                    "steam", RemovalLogStepTests.Progress(report), operationId, removalMode: null, cancellationToken);
                return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
            });

        Guid removalId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker, harness.NotificationService, config);
        await harness.WaitForTerminalAsync(removalId);
        // A repair that failed waits a minute before its next pass, so the state after the first pass stands still.
        await OperationRepairTests.WaitForAsync(() => harness.ReadRepair(removalId).RetryAtUtc is not null);

        Assert.True(
            PurgedDatasources(rust).SequenceEqual(["alpha", "beta", "alpha", "beta"]),
            "the repair stopped at the first datasource's log, so the second one's log keeps the removed lines: the log "
            + "steps ran on " + string.Join(", ", PurgedDatasources(rust)));
        OperationRepair repair = harness.ReadRepair(removalId);
        Assert.False(repair.Sources.Single(source => source.Datasource == "alpha").LogPositionsKept);
        Assert.True(repair.Sources.Single(source => source.Datasource == "beta").LogPositionsKept);
        Assert.Equal(["alpha"], await StoredDownloadsAsync(rust));

        await harness.Manager.ResumeRepairAsync(repair, CancellationToken.None);

        Assert.Equal(["alpha", "beta", "alpha", "beta", "alpha"], PurgedDatasources(rust));
        Assert.True(harness.ReadRepair(removalId).Sources.Single(source => source.Datasource == "alpha").LogPositionsKept);
        Assert.Empty(await StoredDownloadsAsync(rust));
    }

    private static List<string> PurgedDatasources(RemovalRepairHarness.RemovalRustProcessHelper rust) =>
        [.. rust.Launches.Where(launch => launch.Purge)
            .Select(launch => Path.GetFileName(launch.Logs!).Replace("-logs", string.Empty, StringComparison.Ordinal))];

    /// <summary>The datasources whose download history of the removed game or service is still stored.</summary>
    private static async Task<List<string>> StoredDownloadsAsync(RemovalRepairHarness.RemovalRustProcessHelper rust)
    {
        await using AppDbContext context = rust.Contexts.CreateDbContext();
        return await context.Downloads.Select(download => download.Datasource).ToListAsync();
    }
}
