using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// The startup recovery of evicted games holds the detection-row lock from its read of the evicted Downloads to its
/// save of the rows it found missing. An evicted-data removal that deletes those Downloads inside that window must
/// delete the game's detection row only after that save, or the saved row outlives the history it was built from.
/// </summary>
[Collection(nameof(DetectionRowLockCollection))]
public sealed class EvictionRemovalBesideEvictedRecoveryTests
{
    private const long SteamAppId = 570;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEvictedGameRemovedWhileRecoveryIsSavingDoesNotComeBackAsync(bool bulk)
    {
        await using var run = await NamedGameKeyTests.EvictionRun.CreateAsync();
        await using (var seed = run.Database.Factory.CreateDbContext())
        {
            var download = new Download
            {
                Service = "steam",
                GameName = "Dota 2",
                SteamAppId = SteamAppId,
                CacheMissBytes = 100,
                IsEvicted = true,
                Datasource = "alpha",
                ClientIp = "10.0.0.5",
                StartTimeUtc = DateTime.UtcNow.AddMinutes(-1),
                EndTimeUtc = DateTime.UtcNow
            };
            seed.LogEntries.Add(new LogEntryRecord
            {
                Download = download,
                Timestamp = DateTime.UtcNow,
                ClientIp = download.ClientIp,
                Service = download.Service,
                Method = "GET",
                Url = "/depot/570/chunk",
                StatusCode = 200,
                Datasource = download.Datasource
            });
            await seed.SaveChangesAsync();
        }

        // Recovery has read the evicted history and found no detection row; its save is still to come.
        await GameCacheDetectionDataService.DetectionRowWriteLock.WaitAsync();
        Task<OperationRepair> removal;
        try
        {
            var removalId = bulk
                ? await run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None)
                : await run.Scan.StartScopedEvictionRemovalAsync(
                    EvictionScope.Steam, SteamAppId.ToString(), null, null, CancellationToken.None);
            removal = run.WaitForCompletedRepairAsync(removalId);
            // A removal that does not wait for the lock ends here; one that waits is still at its delete.
            await Task.WhenAny(removal, Task.Delay(TimeSpan.FromSeconds(2)));

            await run.SaveRecoveredRowAsync(SteamAppId);
        }
        finally
        {
            GameCacheDetectionDataService.DetectionRowWriteLock.Release();
        }

        Assert.Equal(OperationStatus.Completed, (await removal).Outcome);
        await using var check = run.Database.Factory.CreateDbContext();
        Assert.False(await check.Downloads.AnyAsync(download => download.SteamAppId == SteamAppId));
        Assert.False(await check.CachedGameDetections.AnyAsync(row => row.SteamAppId == SteamAppId),
            "an evicted game removed while the startup recovery was saving came back as an evicted game");
    }
}
