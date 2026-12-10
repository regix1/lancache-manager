using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// The startup recovery of evicted games holds the detection-row lock from its read of the evicted Downloads to its
/// save of an Evicted Items row for each game it found without one. Removing that game's evicted data while only its
/// zero-byte Downloads remain clears the game's evicted mark; done inside that window, it must clear the mark after
/// the save, or the removed game comes back in Evicted Items.
/// </summary>
[Collection(nameof(DetectionRowLockCollection))]
public sealed class UnevictBesideEvictedRecoveryTests
{
    private const long SteamAppId = 570;

    private enum RecoveryOrder
    {
        RecoverySavesBeforeTheRemoval,
        RecoverySavesWhileTheRemovalRuns
    }

    [Fact]
    public async Task AnEvictedGameRemovedBesideTheRecoverySaveStaysOutOfEvictedItemsAsync()
    {
        var wrong = new List<string>();

        foreach (var order in Enum.GetValues<RecoveryOrder>())
        {
            await using var run = await NamedGameKeyTests.EvictionRun.CreateAsync();
            await using (var seed = run.Database.Factory.CreateDbContext())
            {
                var evicted = new Download
                {
                    Service = "steam",
                    GameName = "Dota 2",
                    SteamAppId = SteamAppId,
                    CacheMissBytes = 100,
                    IsEvicted = true,
                    Datasource = "alpha",
                    ClientIp = "10.0.0.5",
                    StartTimeUtc = DateTime.UtcNow.AddMinutes(-2),
                    EndTimeUtc = DateTime.UtcNow.AddMinutes(-1)
                };
                seed.LogEntries.Add(new LogEntryRecord
                {
                    Download = evicted,
                    Timestamp = DateTime.UtcNow,
                    ClientIp = evicted.ClientIp,
                    Service = evicted.Service,
                    Method = "GET",
                    Url = "/depot/570/chunk",
                    StatusCode = 200,
                    Datasource = evicted.Datasource
                });
                // A metadata-only session: never flagged evicted, so it stays after the removal.
                seed.Downloads.Add(new Download
                {
                    Service = "steam",
                    GameName = "Dota 2",
                    SteamAppId = SteamAppId,
                    IsEvicted = false,
                    Datasource = "alpha",
                    ClientIp = "10.0.0.5",
                    StartTimeUtc = DateTime.UtcNow.AddMinutes(-1),
                    EndTimeUtc = DateTime.UtcNow
                });
                await seed.SaveChangesAsync();
            }

            OperationRepair repair;
            if (order == RecoveryOrder.RecoverySavesBeforeTheRemoval)
            {
                await run.SaveRecoveredRowAsync(SteamAppId);
                repair = await run.WaitForCompletedRepairAsync(await StartRemovalAsync(run));
            }
            else
            {
                // Recovery has read the evicted history and found no detection row; its save is still to come.
                await GameCacheDetectionDataService.DetectionRowWriteLock.WaitAsync();
                Task<OperationRepair> removal;
                try
                {
                    removal = run.WaitForCompletedRepairAsync(await StartRemovalAsync(run));
                    // A removal that does not wait for the lock ends here; one that waits is still at its update.
                    await Task.WhenAny(removal, Task.Delay(TimeSpan.FromSeconds(2)));
                    await run.SaveRecoveredRowAsync(SteamAppId);
                }
                finally
                {
                    GameCacheDetectionDataService.DetectionRowWriteLock.Release();
                }
                repair = await removal;
            }

            await using var check = run.Database.Factory.CreateDbContext();
            var listed = await check.CachedGameDetections
                .AnyAsync(row => row.SteamAppId == SteamAppId && row.IsEvicted);
            if (repair.Outcome != OperationStatus.Completed || listed)
            {
                wrong.Add($"{order}: outcome={repair.Outcome}, listedInEvictedItems={listed}");
            }
        }

        Assert.True(
            wrong.Count == 0,
            "an evicted game removed while the startup recovery was saving came back in Evicted Items:\n"
            + string.Join("\n", wrong));
    }

    private static Task<Guid> StartRemovalAsync(NamedGameKeyTests.EvictionRun run) =>
        run.Scan.StartScopedEvictionRemovalAsync(
            EvictionScope.Steam, SteamAppId.ToString(), null, null, CancellationToken.None);
}
