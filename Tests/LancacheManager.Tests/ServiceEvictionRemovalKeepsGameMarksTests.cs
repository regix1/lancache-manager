using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// Removing the evicted records of a service leaves its named games alone, so it also leaves the prefill "Cached"
/// record of a game whose evicted download history it keeps.
/// </summary>
public sealed class ServiceEvictionRemovalKeepsGameMarksTests
{
    [Fact]
    public async Task RemovingAServicesEvictedRecordsKeepsTheCachedRecordOfItsGameAsync()
    {
        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log"], false));
        Download own = NewEvictedDownload(gameName: null);
        Download game = NewEvictedDownload(gameName: "VALORANT");
        game.RiotAppId = "valorant";
        await CacheScanDetectionPhaseTests.SeedDownloadAsync(run.Database, own, "/riot/own");
        await CacheScanDetectionPhaseTests.SeedDownloadAsync(run.Database, game, "/riot/game");
        await using (var seed = new AppDbContext(run.Database.Options))
        {
            seed.PrefillCachedApps.Add(new PrefillCachedApp
            {
                Platform = PrefillPlatform.Riot,
                AppId = "valorant",
                AppName = "VALORANT",
                CachedAtUtc = DateTime.UtcNow.AddDays(-1)
            });
            await seed.SaveChangesAsync();
        }

        Guid removalId = await run.Scan.StartScopedEvictionRemovalAsync(
            EvictionScope.Service, "riot", null, null, CancellationToken.None);
        OperationInfo ended = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, removalId);
        Assert.Equal(OperationStatus.Completed, ended.Status);

        await using var check = new AppDbContext(run.Database.Options);
        Assert.False(await check.Downloads.AnyAsync(download => download.GameName == null),
            "the service's own evicted record is still there, so this case proves nothing");
        Assert.True(await check.PrefillCachedApps.AnyAsync(app => app.AppId == "valorant"),
            "removing the service's evicted records deleted the cached record of a game it keeps");
    }

    private static Download NewEvictedDownload(string? gameName)
    {
        Download download = CacheScanDetectionPhaseTests.ClearedDownload(
            "10.0.0.5", "alpha", DateTime.UtcNow.AddHours(-2), service: "riot", gameName: gameName, isEvicted: true);
        download.EvictedAtUtc = DateTime.UtcNow;
        return download;
    }
}
