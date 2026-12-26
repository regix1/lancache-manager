using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The startup recovery of evicted games holds the detection-row lock from its read of the evicted Downloads to its
/// save of the rows it found missing. A reset that clears the Downloads and the detection rows inside that window
/// must clear them only after that save, or the saved row outlives the history it was built from.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class DatabaseResetBesideEvictedRecoveryTests
{
    private const long SteamAppId = 570;

    [Fact]
    public async Task AResetWhileRecoveryIsSavingLeavesNoDetectionRowAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.Add(new Download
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
            });
            await seed.SaveChangesAsync();
        }

        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        // The reset takes the log lock before it deletes Downloads.
        await using var app = new ServiceCollection()
            .AddSingleton(new OperationStateService(
                NullLogger<OperationStateService>.Instance,
                new ConfigurationBuilder().Build(),
                stateService: null!,
                scopes: null!,
                applicationLifetime: null!,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                tracker))
            .AddSingleton(new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance))
            .BuildServiceProvider();
        string root = Path.Combine(Path.GetTempPath(), "lm-reset-recovery-" + Guid.NewGuid().ToString("N"));
        var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)paths).Root = root;
        await using var serviceContext = await database.Factory.CreateDbContextAsync();
        var service = new DatabaseService(
            serviceContext,
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>(),
            NullLogger<DatabaseService>.Instance,
            paths,
            dbContextFactory: database.Factory,
            steamKit2Service: null!,
            xboxCatalogMappingService: null!,
            epicMappingService: null!,
            serviceProvider: app,
            cacheManagementService: null!,
            stateRepository: StateTestMethods.CreateStateService(root),
            datasourceService: null!,
            operationTracker: tracker);
        var operationId = tracker.RegisterOperation(OperationType.DatabaseReset, "Database reset", new CancellationTokenSource());
        var reset = typeof(DatabaseService).GetMethod("DoResetAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Recovery has read the evicted history and found no detection row; its save is still to come.
        await GameCacheDetectionDataService.DetectionRowWriteLock.WaitAsync();
        Task resetting;
        try
        {
            resetting = (Task)reset.Invoke(
                service,
                [operationId, new List<string> { "Downloads", "CachedGameDetections" }, false, CancellationToken.None])!;
            // A reset that does not wait for the lock ends here; one that waits is still before its delete.
            await Task.WhenAny(resetting, Task.Delay(TimeSpan.FromSeconds(2)));

            await using var save = database.Factory.CreateDbContext();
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

        await resetting.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        await using var check = database.Factory.CreateDbContext();
        Assert.False(await check.Downloads.AnyAsync());
        Assert.False(await check.CachedGameDetections.AnyAsync(row => row.SteamAppId == SteamAppId),
            "a game whose history a reset cleared while the startup recovery was saving came back as an evicted game");
    }
}
