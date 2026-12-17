using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// A game or service removal whose cache step deleted the files on every datasource has nothing left to list,
/// even when a datasource's log step failed afterwards. Once the repair has finished that log step and the
/// downloads are gone, the game or service is no longer listed with its old size.
/// </summary>
public sealed class RemovalFailedLogStepListingTests
{
    private const long SteamAppId = 570;

    [Theory]
    [InlineData(OperationType.GameRemoval, 1)]
    [InlineData(OperationType.GameRemoval, 2)]
    [InlineData(OperationType.ServiceRemoval, 1)]
    [InlineData(OperationType.ServiceRemoval, 2)]
    public async Task ARemovalWhoseLogStepFailedAfterEveryCacheStep_IsNotListedOnceTheRepairFinishesAsync(
        OperationType type,
        int failedLogSteps)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(
            CanceledClearCacheScanTests.NewRoot("failed-log-step-listing"), type);
        var rust = harness.Rust;
        // Both cache steps delete their files; the first log steps fail after they rewrote a log.
        rust.BetaSucceeds = true;
        rust.FailingPurges = failedLogSteps;
        rust.PurgeLinesRemoved = 5;
        rust.ReportUrls.Add("/report/url");
        if (type == OperationType.GameRemoval)
        {
            rust.ReportDepotIds.Add(2);
        }
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            RemovalLogStepTests.AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            RemovalLogStepTests.AddRow(seed, "beta", "steam", SteamAppId, depotId: 2, "/depot/2/beta");
            if (type == OperationType.GameRemoval)
            {
                seed.CachedGameDetections.Add(new CachedGameDetection { SteamAppId = SteamAppId, GameName = "Dota 2" });
            }
            else
            {
                seed.CachedServiceDetections.Add(new CachedServiceDetection { ServiceName = "steam" });
            }
            await seed.SaveChangesAsync();
        }
        var config = harness.CreateConfig(type, RemovalLogStepTests.Metrics(type), async (operationId, cancellationToken, report) =>
        {
            if (type == OperationType.GameRemoval)
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    RemovalLogStepTests.Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            }

            var service = await harness.Manager.RemoveServiceFromCacheAsync(
                "steam",
                RemovalLogStepTests.Progress(report),
                operationId,
                removalMode: null,
                cancellationToken);
            return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
        });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        await harness.WaitForCompletedRepairAsync(operationId);

        await using var check = rust.Contexts.CreateDbContext();
        var downloadsLeft = await check.Downloads.CountAsync(download => download.Service == "steam");
        Assert.True(downloadsLeft == 0,
            $"the repair left {downloadsLeft} download(s) of the target, so its log step did not finish and this case proves nothing");
        var listed = type == OperationType.GameRemoval
            ? await check.CachedGameDetections.AnyAsync(detection => detection.SteamAppId == SteamAppId)
            : await check.CachedServiceDetections.AnyAsync(detection => detection.ServiceName == "steam");
        Assert.False(listed,
            $"{failedLogSteps} log step(s) failed after both cache steps deleted the files; the run ended {terminal.Status} " +
            "and the repair finished the log step, yet the detection row stayed, so the removed entry is still listed with its old size");
    }
}
