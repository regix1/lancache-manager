using LancacheManager.Configuration;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using static LancacheManager.Tests.CacheScanDetectionPhaseTests;

namespace LancacheManager.Tests;

/// <summary>
/// An eviction removal refuses to purge logs or delete rows when the import pass reports unread logs,
/// and distinguishes a missing saved series from unread logs while letting an empty folder with no saved series proceed.
/// </summary>
public sealed class EvictionRemovalUnreadLogRefusalTests
{
    [Fact]
    public async Task AnEvictionRemovalRefusesWhenLogsRemainUnreadAsync()
    {
        await using RepairRun run = await RepairRun.CreateAsync(("alpha", ["access.log"], false));
        run.OnImport = _ => Task.FromResult(false);
        await SeedDownloadAsync(
            run.Database,
            ClearedDownload("evicted", "alpha", DateTime.UtcNow.AddHours(-2), steamAppId: 123, service: "steam", bytes: 1024, isEvicted: true),
            "/remove");

        Guid removalId = await run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None);
        OperationInfo ended = await WaitForTerminalAsync(run.Tracker, removalId);
        await run.WaitForCompletedRepairAsync(removalId);

        Assert.Equal(OperationStatus.Failed, ended.Status);
        Assert.Equal("errors.unmappedRemoval.logsBehind", ended.Message);
        Assert.Empty(run.Rust.Runs);
        await using AppDbContext verify = new(run.Database.Options);
        Assert.Equal(1, await verify.Downloads.CountAsync());
    }

    [Fact]
    public async Task AnEvictionRemovalRefusesWhenASavedSeriesIsMissingAsync()
    {
        await using RepairRun run = await RepairRun.CreateAsync(("alpha", ["access.log"], false));
        run.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["steam-access.log"] = 5 });
        run.OnImport = _ => Task.FromResult(false);
        await SeedDownloadAsync(
            run.Database,
            ClearedDownload("evicted", "alpha", DateTime.UtcNow.AddHours(-2), steamAppId: 123, service: "steam", bytes: 1024, isEvicted: true),
            "/remove");

        Guid removalId = await run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None);
        OperationInfo ended = await WaitForTerminalAsync(run.Tracker, removalId);
        await run.WaitForCompletedRepairAsync(removalId);

        Assert.Equal(OperationStatus.Failed, ended.Status);
        Assert.Equal("errors.unmappedRemoval.logsMissing", ended.Message);
        Assert.Empty(run.Rust.Runs);
        await using AppDbContext verify = new(run.Database.Options);
        Assert.Equal(1, await verify.Downloads.CountAsync());
    }

    [Fact]
    public async Task AnEvictionRemovalProceedsForAnEmptyLogFolderWithNoSavedSeriesAsync()
    {
        await using RepairRun run = await RepairRun.CreateAsync(("alpha", [], false));
        run.Datasources.GetDatasource("alpha")!.SchemeOverride = DatasourceSchemeOverride.Monolithic;
        run.OnImport = _ => Task.FromResult(false);
        await SeedDownloadAsync(
            run.Database,
            ClearedDownload("evicted", "alpha", DateTime.UtcNow.AddHours(-2), steamAppId: 123, service: "steam", bytes: 1024, isEvicted: true),
            "/remove");

        Guid removalId = await run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None);
        OperationInfo ended = await WaitForTerminalAsync(run.Tracker, removalId);
        Assert.Equal(OperationStatus.Completed, ended.Status);
        await run.WaitForCompletedRepairAsync(removalId);
        Assert.Empty(run.Rust.Runs);
        await using AppDbContext verify = new(run.Database.Options);
        Assert.Equal(0, await verify.Downloads.CountAsync());
    }
}
