using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The disk-summary refresh zeroes the size of every detection row it reads as evicted, and a full scan that
/// finds the game's files again un-evicts the row and stores the measured size. When the two meet on one
/// row, the row must end with the scan's size in every order: the scan is the newer measurement.
/// </summary>
[Collection(nameof(DetectionRowLockCollection))]
public sealed class DiskSummaryRefreshBesideScanSaveTests
{
    private enum Order
    {
        ScanSaveBetweenRefreshReadAndWrite,
        ScanSaveBeforeRefresh,
        ScanSaveAfterRefresh
    }

    private const long SteamAppId = 440;
    private const ulong EvictedSize = 4096;
    private const ulong ScannedSize = 8192;

    [Fact]
    public async Task AScanThatFindsAnEvictedGameAgainKeepsItsSizeInEveryOrderWithTheRefreshAsync()
    {
        var wrong = new List<string>();
        foreach (var order in Enum.GetValues<Order>())
        {
            await using var database = await TestDatabase.CreateAsync();
            await using (var seed = new AppDbContext(database.Options))
            {
                // Eviction has flipped the row; the refresh that follows it has not run yet.
                seed.CachedGameDetections.Add(new CachedGameDetection
                {
                    SteamAppId = SteamAppId,
                    GameName = "Team Fortress 2",
                    Service = "steam",
                    CacheFilesFound = 3,
                    TotalSizeBytes = EvictedSize,
                    IsEvicted = true
                });
                await seed.SaveChangesAsync();
            }

            var holdNextGameRead = 0;
            var readHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new CleanupCommandGate
            {
                ReaderFinished = async (command, _) =>
                {
                    if (command.CommandText.Contains("FROM \"CachedGameDetections\"", StringComparison.Ordinal)
                        && Interlocked.Exchange(ref holdNextGameRead, 0) == 1)
                    {
                        readHeld.TrySetResult();
                        await releaseRead.Task;
                    }
                }
            };
            var contexts = new UnmappedSaveConcurrentEmptyRefreshTests.SummaryContexts(
                new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(gate).Options);
            var service = new GameCacheDetectionDataService(contexts, NullLogger<GameCacheDetectionDataService>.Instance);
            var scan = new List<GameCacheInfo>
            {
                new()
                {
                    SteamAppId = SteamAppId,
                    GameName = "Team Fortress 2",
                    Service = "steam",
                    CacheFilesFound = 3,
                    TotalSizeBytes = ScannedSize,
                    Datasources = new List<string> { "default" }
                }
            };

            switch (order)
            {
                case Order.ScanSaveBetweenRefreshReadAndWrite:
                    Volatile.Write(ref holdNextGameRead, 1);
                    var refresh = service.RefreshDiskSummaryAsync();
                    await readHeld.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    contexts.CreatedCount = 0;
                    var save = service.SaveGamesAsync(scan, incremental: false);
                    if (contexts.CreatedCount > 0)
                    {
                        // The scan save runs while the refresh holds the rows it read.
                        await save.WaitAsync(TimeSpan.FromSeconds(30));
                        releaseRead.TrySetResult();
                        await refresh.WaitAsync(TimeSpan.FromSeconds(30));
                    }
                    else
                    {
                        // The scan save waits for the refresh to finish.
                        releaseRead.TrySetResult();
                        await refresh.WaitAsync(TimeSpan.FromSeconds(30));
                        await save.WaitAsync(TimeSpan.FromSeconds(30));
                    }
                    break;
                case Order.ScanSaveBeforeRefresh:
                    await service.SaveGamesAsync(scan, incremental: false);
                    await service.RefreshDiskSummaryAsync();
                    break;
                case Order.ScanSaveAfterRefresh:
                    await service.RefreshDiskSummaryAsync();
                    await service.SaveGamesAsync(scan, incremental: false);
                    break;
            }

            await using var verify = new AppDbContext(database.Options);
            var row = await verify.CachedGameDetections.AsNoTracking().SingleAsync(game => game.SteamAppId == SteamAppId);
            if (row.IsEvicted || row.TotalSizeBytes != ScannedSize)
                wrong.Add($"{order}: the row reads IsEvicted={row.IsEvicted}, TotalSizeBytes={row.TotalSizeBytes}");
        }

        Assert.True(
            wrong.Count == 0,
            $"a full scan stored {ScannedSize} bytes and un-evicted the game, but the row did not keep that size (a game on disk with a stored size of 0 drops out of the games-on-disk totals until the next full scan):\n"
            + string.Join("\n", wrong));
    }
}
