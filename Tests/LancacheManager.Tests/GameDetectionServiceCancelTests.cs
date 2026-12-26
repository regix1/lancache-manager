using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The detection schedule's startup warm stops when the host stops. The test cancels only while the run
/// waits inside the call that takes the token, because every earlier await in the member already stops
/// on it. A startup run waits for the eviction scan only when that scan runs at the start.
/// </summary>
public sealed class GameDetectionServiceCancelTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task GameDetectionStartup_StopsTheDetectionCacheWarmWhenTheHostStopsAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using (AppDbContext seed = database.Factory.CreateDbContext())
        {
            DateTime now = DateTime.UtcNow;
            seed.Downloads.Add(new Download
            {
                Service = "steam",
                ClientIp = "10.0.0.1",
                StartTimeUtc = now.AddMinutes(-2),
                EndTimeUtc = now.AddMinutes(-1),
                SteamAppId = 730,
                GameName = "Counter-Strike 2"
            });
            seed.CachedGameDetections.Add(new CachedGameDetection
            {
                SteamAppId = 730,
                GameName = "Counter-Strike 2",
                Service = "steam",
                CacheFilesFound = 1,
                TotalSizeBytes = 1024,
                DepotIdsJson = "[]",
                SampleUrlsJson = "[]",
                DatasourcesJson = "[]",
                LastDetectedUtc = now,
                CreatedAtUtc = now
            });
            await seed.SaveChangesAsync();
        }

        // The warm waits on this lock, which the test takes right before the warm asks for it.
        SemaphoreSlim detectionCacheLock = new(1, 1);
        GameCacheDetectionService detection = (GameCacheDetectionService)RuntimeHelpers.GetUninitializedObject(
            typeof(GameCacheDetectionService));
        CacheScanGateHarness.SetField(detection, "_logger", NullLogger<GameCacheDetectionService>.Instance);
        CacheScanGateHarness.SetField(detection, "_dbContextFactory", database.Factory);
        CacheScanGateHarness.SetField(detection, "_detectionDataService",
            new GameCacheDetectionDataService(database.Factory, NullLogger<GameCacheDetectionDataService>.Instance));
        CacheScanGateHarness.SetField(detection, "_unknownGameResolutionService",
            new UnknownGameResolutionService(database.Factory, NullLogger<UnknownGameResolutionService>.Instance));
        CacheScanGateHarness.SetField(detection, "_evictedDetectionPreservationService", new EvictedDetectionPreservationService());
        CacheScanGateHarness.SetField(detection, "_detectionCacheLock", detectionCacheLock);

        TaskCompletionSource<bool> firstScan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        firstScan.SetResult(true);
        CacheReconciliationService reconciliation = (CacheReconciliationService)RuntimeHelpers.GetUninitializedObject(
            typeof(CacheReconciliationService));
        CacheScanGateHarness.SetField(reconciliation, "_firstStartupScanComplete", firstScan);

        string detectorPath = Path.GetTempFileName();
        IPathResolver paths = CacheScanGateHarness.CreateProxy<IPathResolver>((method, _) =>
            method.Name == nameof(IPathResolver.GetRustGameDetectorPath)
                ? detectorPath
                : throw new InvalidOperationException($"Unexpected path call {method.Name}."));
        using ServiceProvider services = new ServiceCollection()
            .AddScoped(_ => new AppDbContext(database.Options))
            .BuildServiceProvider();

        // Logged on the startup run's own thread right before the warm, so the lock is taken before the
        // warm waits on it and after the reconciliation that also takes it has released it.
        TaskCompletionSource warmWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CapturingLogger<GameDetectionService> logger = new()
        {
            OnLogged = entry =>
            {
                if (entry.Message.Contains("already cached", StringComparison.Ordinal) && detectionCacheLock.Wait(0))
                {
                    warmWaiting.TrySetResult();
                }
            }
        };
        using GameDetectionService loop = new(
            detection,
            DispatchProxy.Create<IStateService, NullReturningProxy>(),
            paths,
            services.GetRequiredService<IServiceScopeFactory>(),
            reconciliation,
            CacheScanGateHarness.CreateProxy<IOperationWaitlist>((method, _) =>
                throw new InvalidOperationException($"Unexpected queue call {method.Name}.")),
            logger,
            new ConfigurationBuilder().Build());
        loop.SelectRunNotice(new RunNotice(NotificationMode.All, RunTrigger.Startup));

        using CancellationTokenSource host = new();
        Task startup = (Task)typeof(GameDetectionService)
            .GetMethod("OnStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(loop, [host.Token])!;
        try
        {
            await warmWaiting.Task.WaitAsync(Timeout);
            host.Cancel();

            await startup.WaitAsync(Timeout);
            Assert.Equal(0, detectionCacheLock.CurrentCount);
            Assert.DoesNotContain(logger.Entries, entry => entry.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
        }
        finally
        {
            if (detectionCacheLock.CurrentCount == 0)
            {
                detectionCacheLock.Release();
            }
            await startup.WaitAsync(Timeout);
            File.Delete(detectorPath);
        }
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task GameDetectionStartup_WaitsOnlyForAnEvictionScanThatRunsAtTheStartAsync(
        bool evictionRunsAtStart, bool evictionSwitchedOn, bool waits)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        TaskCompletionSource<bool> firstScan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CacheReconciliationService reconciliation = (CacheReconciliationService)RuntimeHelpers.GetUninitializedObject(
            typeof(CacheReconciliationService));
        CacheScanGateHarness.SetField(reconciliation, "_firstStartupScanComplete", firstScan);
        CacheScanGateHarness.SetField(reconciliation, "_runOnStartupOverride", evictionRunsAtStart);
        typeof(ScheduledBackgroundService)
            .GetProperty(nameof(ScheduledBackgroundService.DisabledInConfiguration))!
            .SetValue(reconciliation, !evictionSwitchedOn);

        string detectorPath = Path.GetTempFileName();
        IPathResolver paths = CacheScanGateHarness.CreateProxy<IPathResolver>((_, _) => detectorPath);
        using ServiceProvider services = new ServiceCollection()
            .AddScoped(_ => new AppDbContext(database.Options))
            .BuildServiceProvider();
        TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CapturingLogger<GameDetectionService> logger = new()
        {
            OnLogged = entry =>
            {
                if (entry.Message.Contains("first startup scan to complete", StringComparison.Ordinal))
                {
                    waiting.TrySetResult();
                }
            }
        };
        using GameDetectionService loop = new(
            detectionService: null!,
            DispatchProxy.Create<IStateService, NullReturningProxy>(),
            paths,
            services.GetRequiredService<IServiceScopeFactory>(),
            reconciliation,
            operationQueue: null!,
            logger,
            new ConfigurationBuilder().Build());
        loop.SelectRunNotice(new RunNotice(NotificationMode.All, RunTrigger.Startup));

        // The database is empty, so the run ends right after the wait.
        Task startup = (Task)typeof(GameDetectionService)
            .GetMethod("OnStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(loop, [CancellationToken.None])!;
        try
        {
            if (waits)
            {
                await waiting.Task.WaitAsync(Timeout);
                Assert.False(startup.IsCompleted);
                firstScan.SetResult(true);
            }

            await startup.WaitAsync(Timeout);
            Assert.Equal(waits, waiting.Task.IsCompleted);
            Assert.Contains(logger.Entries, entry => entry.Message.Contains("No downloads in database", StringComparison.Ordinal));
        }
        finally
        {
            firstScan.TrySetResult(true);
            await startup.WaitAsync(Timeout);
            File.Delete(detectorPath);
        }
    }
}
