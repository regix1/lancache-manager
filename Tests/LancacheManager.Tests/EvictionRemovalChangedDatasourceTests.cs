using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// After an interrupted eviction removal, a datasource whose log folder changed before the restart
/// must not have lines purged from the new folder while another unfinished datasource is repaired.
/// </summary>
public sealed class EvictionRemovalChangedDatasourceTests
{
    [Fact]
    public async Task InterruptedRemovalDoesNotPurgeNewLogFolderOfChangedDatasourceAsync()
    {
        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(
                ("alpha", ["access.log"], false),
                ("beta", ["access.log"], false));
        await CacheScanDetectionPhaseTests.SeedEvictedDownloadAsync(run.Database, "alpha", "/alpha-evicted");
        await CacheScanDetectionPhaseTests.SeedEvictedDownloadAsync(run.Database, "beta", "/beta-evicted");

        IReadOnlyList<ResolvedDatasource> datasources = run.Datasources.GetDatasources();
        ResolvedDatasource alpha = datasources.Single(source => source.Name == "alpha");
        ResolvedDatasource beta = datasources.Single(source => source.Name == "beta");

        string oldAlphaLogs = Path.Combine(run.Root, "logs", "alpha-old");
        Directory.CreateDirectory(oldAlphaLogs);
        await File.WriteAllTextAsync(Path.Combine(oldAlphaLogs, "access.log"), "GET /alpha-old HTTP/1.1\n");

        var repair = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.EvictionRemoval,
            Name = "Eviction Removal",
            StartedAt = DateTime.UtcNow.AddMinutes(-1),
            Sources =
            [
                new OperationRepairSource
                {
                    Datasource = alpha.Name,
                    LogRoot = oldAlphaLogs,
                    CacheRoot = alpha.CachePath,
                    KeyScheme = LogSourceLayout.LayoutMonolithic,
                    ResetLogPositions = true,
                    RefreshDownloads = true,
                    RefreshDetection = true,
                    InvalidateCorruption = true
                },
                new OperationRepairSource
                {
                    Datasource = beta.Name,
                    LogRoot = beta.LogPath,
                    CacheRoot = beta.CachePath,
                    KeyScheme = LogSourceLayout.LayoutMonolithic,
                    ResetLogPositions = true,
                    RefreshDownloads = true,
                    RefreshDetection = true,
                    InvalidateCorruption = true
                }
            ],
            EvictionRemoval = new EvictionRemovalRepair
            {
                Selection = new EvictionRemovalMetadata(),
                StageKey = "signalr.evictionRemove.starting.bulk"
            }
        };

        await run.Repairs.PrepareRepairAsync(repair, CancellationToken.None);
        await run.Repairs.StartWorkAsync(repair.Id, alpha.Name, CancellationToken.None);
        await run.Repairs.StartWorkAsync(repair.Id, beta.Name, CancellationToken.None);
        await run.Repairs.StartWorkAsync(repair.Id, datasource: null, CancellationToken.None);
        await run.Repairs.MarkLogRewriteStartedAsync(repair.Id, alpha.Name);
        await run.Repairs.MarkLogRewriteStartedAsync(repair.Id, beta.Name);

        await run.Repairs.FinishRepairAsync(repair.Id, success: false, canceled: true, error: null);
        await run.WaitForCompletedRepairAsync(repair.Id);

        Assert.DoesNotContain(run.Rust.Runs, purge => purge.Logs == alpha.LogPath);
        Assert.DoesNotContain(run.Rust.Runs, purge => purge.Logs == oldAlphaLogs);
        Assert.Contains(run.Rust.Runs, purge => purge.Logs == beta.LogPath);

        await using var verify = new AppDbContext(run.Database.Options);
        Assert.False(await verify.Downloads.AnyAsync(download => download.IsEvicted));
    }
}
