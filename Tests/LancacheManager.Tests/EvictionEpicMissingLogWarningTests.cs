using LancacheManager.Configuration;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using static LancacheManager.Tests.CacheScanDetectionPhaseTests;

namespace LancacheManager.Tests;

/// <summary>
/// Removing an evicted Epic game whose download service is stored as "epic" still warns when its datasource log folder is missing.
/// </summary>
public sealed class EvictionEpicMissingLogWarningTests
{
    [Fact]
    public async Task AnEpicEvictionWithServiceEpicWarnsAboutItsMissingLogFolderAsync()
    {
        await using RepairRun run = await RepairRun.CreateAsync(("alpha", ["access.log"], false), ("beta", ["access.log"], false));
        run.OnImport = _ => Task.FromResult(true);
        ResolvedDatasource beta = run.Datasources.GetDatasource("beta")!;
        beta.SchemeOverride = DatasourceSchemeOverride.Monolithic;
        Directory.Delete(beta.LogPath, recursive: true);

        Download epicDownload = ClearedDownload(
            "evicted",
            "beta",
            DateTime.UtcNow.AddHours(-2),
            service: "epic",
            gameName: "Target Game",
            bytes: 1024,
            isEvicted: true);
        epicDownload.EpicAppId = "fn";
        await SeedDownloadAsync(run.Database, epicDownload, "/epic/chunk");

        Guid removalId = await run.Scan.StartScopedEvictionRemovalAsync(
            EvictionScope.Epic,
            "fn",
            null,
            null,
            CancellationToken.None);
        OperationInfo ended = await WaitForTerminalAsync(run.Tracker, removalId);
        Assert.Equal(OperationStatus.Completed, ended.Status);
        await run.WaitForCompletedRepairAsync(removalId);
        await using AppDbContext verify = new(run.Database.Options);
        Assert.Equal(0, await verify.Downloads.CountAsync());
        RunWarning warning = Assert.Single(ended.Warnings);
        Assert.Equal("common.notifications.warnings.logFoldersMissing", warning.StageKey);
        Assert.Equal("beta", warning.Context["datasources"]);
    }
}
