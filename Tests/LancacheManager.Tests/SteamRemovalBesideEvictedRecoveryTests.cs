using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The startup recovery of evicted games holds the detection-row lock from its read of the Downloads history to its
/// save of the rows it found missing. A Steam game removal that deletes the game's history inside that window must
/// delete the game's detection row only after that save, or the saved row outlives the removal.
/// </summary>
[Collection(nameof(DetectionRowLockCollection))]
public sealed class SteamRemovalBesideEvictedRecoveryTests
{
    private const long SteamAppId = 570;

    [Fact]
    public async Task ASteamGameRemovedWhileRecoveryIsSavingDoesNotComeBackAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-steam-removal-recovery-" + Guid.NewGuid().ToString("N"));
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        harness.ReleaseRust();
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            var now = DateTime.UtcNow;
            foreach (var datasource in new[] { "alpha", "beta" })
            {
                var download = new Download
                {
                    Service = "steam",
                    ClientIp = "10.0.0.5",
                    Datasource = datasource,
                    SteamAppId = SteamAppId,
                    DepotId = 2,
                    StartTimeUtc = now.AddMinutes(-1),
                    EndTimeUtc = now,
                    CacheHitBytes = 1024,
                    IsEvicted = true
                };
                seed.LogEntries.Add(new LogEntryRecord
                {
                    Download = download,
                    Service = "steam",
                    Datasource = datasource,
                    ClientIp = "10.0.0.5",
                    Url = "/depot/2/" + datasource,
                    Timestamp = now,
                    CreatedAt = now
                });
            }
            await seed.SaveChangesAsync();
        }
        var controller = new GamesController(
            gameCacheDetectionService: null!,
            gameDetectionService: null!,
            cacheManagementService: harness.Manager,
            notifications: harness.NotificationService,
            logger: NullLogger<GamesController>.Instance,
            pathResolver: null!,
            operationTracker: harness.Tracker,
            operationQueue: null!,
            capabilityService: null!,
            cacheScanGate: CacheScanGateHarness.Idle(),
            services: null!);
        Func<Guid, CancellationToken, Func<double, string, Dictionary<string, object?>?, int, long, Task>,
            Task<CacheManagementService.GameCacheRemovalReport>> removeFunc =
            (operationId, cancellationToken, onProgress) => harness.Manager.RemoveGameFromCacheAsync(
                SteamAppId,
                cancellationToken,
                onProgress,
                operationId);
        Func<CancellationToken, Task> preflightAsync = _ => Task.CompletedTask;
        // The removal's own detection-row delete is the one under test, so the controller's later delete does nothing.
        Func<long, Task> onSuccess = _ => Task.CompletedTask;

        // Recovery has read the history and found no detection row; its save is still to come.
        await GameCacheDetectionDataService.DetectionRowWriteLock.WaitAsync();
        Guid operationId;
        try
        {
            operationId = await (Task<Guid>)typeof(GamesController)
                .GetMethod("StartRemovalAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(
                    controller,
                    [SteamAppId.ToString(), "Dota 2", "Game Removal: Dota 2", SteamAppId, "steam", null, null, null, removeFunc, preflightAsync, onSuccess])!;
            for (var attempt = 0; attempt < 400; attempt++)
            {
                await using var history = rust.Contexts.CreateDbContext();
                if (!await history.Downloads.AnyAsync(download => download.SteamAppId == SteamAppId))
                {
                    break;
                }
                await Task.Delay(25);
            }
            // A removal that does not wait for the lock ends here; one that waits is still at its delete.
            for (var attempt = 0; attempt < 80 && harness.Tracker.GetOperation(operationId)?.Status.IsTerminal() != true; attempt++)
            {
                await Task.Delay(25);
            }

            await using var save = rust.Contexts.CreateDbContext();
            var savedAt = DateTime.UtcNow;
            save.CachedGameDetections.Add(new CachedGameDetection
            {
                SteamAppId = SteamAppId,
                GameName = "Dota 2",
                Service = "steam",
                IsEvicted = true,
                LastDetectedUtc = savedAt,
                CreatedAtUtc = savedAt
            });
            await save.SaveChangesAsync();
        }
        finally
        {
            GameCacheDetectionDataService.DetectionRowWriteLock.Release();
        }

        var terminal = await harness.WaitForTerminalAsync(operationId);

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        await using var check = rust.Contexts.CreateDbContext();
        Assert.False(await check.CachedGameDetections.AnyAsync(row => row.SteamAppId == SteamAppId),
            "a Steam game removed while the startup recovery was saving came back as an evicted game");
    }
}
