using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The cached detection read forwards the request token, so a browser that goes away stops it instead of
/// leaving it reading for nobody. A game removal changes the cache, so it goes on when the browser goes away.
/// </summary>
public sealed class GamesControllerCancelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-games-cancel-{Guid.NewGuid():N}");

    // The detection lock is held by another reader, so the removal request waits on it. The browser that sent
    // the request goes away while it waits; once the lock frees, the removal still reaches the queue.
    [Fact]
    public async Task ARemovalWhoseBrowserLeftStillReachesTheQueueAsync()
    {
        string cachePath = Path.Combine(_root, "cache");
        string logPath = Path.Combine(_root, "logs");
        Directory.CreateDirectory(cachePath);
        Directory.CreateDirectory(logPath);
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = cachePath,
                ["LanCache:DataSources:0:LogPath"] = logPath,
                ["LanCache:DataSources:0:Enabled"] = "true",
                ["LanCache:DataSources:0:SchemeOverride"] = DatasourceSchemeOverrideValues.Monolithic
            })
            .Build();
        IPathResolver pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = _root;
        var detection = (GameCacheDetectionService)RuntimeHelpers.GetUninitializedObject(
            typeof(GameCacheDetectionService));
        SemaphoreSlim detectionLock = new(1, 1);
        typeof(GameCacheDetectionService)
            .GetField("_detectionCacheLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(detection, detectionLock);
        typeof(GameCacheDetectionService)
            .GetField("_cachedDetectionResponse", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(detection, new GameCacheDetectionService.DetectionOperationResponse { Games = [] });
        var waitlist = new CacheFileCountRouteTests.RecordingWaitlist();
        var controller = new GamesController(
            gameCacheDetectionService: detection,
            gameDetectionService: null!,
            cacheManagementService: null!,
            notifications: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            logger: NullLogger<GamesController>.Instance,
            pathResolver: pathResolver,
            operationTracker: DispatchProxy.Create<IUnifiedOperationTracker, NullReturningProxy>(),
            operationQueue: waitlist,
            capabilityService: new DatasourceCapabilityService(
                new DatasourceService(configuration, pathResolver, NullLogger<DatasourceService>.Instance)),
            cacheScanGate: CacheScanGateHarness.Idle(),
            services: new ServiceCollection().BuildServiceProvider())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        FieldInfo asyncWaiters = typeof(SemaphoreSlim).GetField("m_asyncHead", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("SemaphoreSlim no longer keeps its async waiters in m_asyncHead.");

        using CancellationTokenSource request = new();
        Task removal;
        await detectionLock.WaitAsync();
        try
        {
            removal = ClientGroupWriteAfterDisconnectTests.AskAsync(
                controller,
                nameof(GamesController.RemoveGameFromCacheAsync),
                new Dictionary<string, object?> { ["appId"] = 570L, ["scope"] = CacheRemovalScope.CacheFiles },
                request.Token);
            Assert.True(
                SpinWait.SpinUntil(() => asyncWaiters.GetValue(detectionLock) is not null || removal.IsCompleted, TimeSpan.FromSeconds(10)),
                "the removal request never reached the detection lock");
            Assert.False(removal.IsCompleted, "the removal request ended before it reached the detection lock");

            await request.CancelAsync();
        }
        finally
        {
            detectionLock.Release();
        }

        Exception? stopped = await Record.ExceptionAsync(() => removal.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(stopped is null, $"the removal stopped when its browser went away: {stopped?.GetType().Name}");
        Assert.Single(waitlist.Calls);
    }

    // The cached detection read checks whether its summary went stale against the baseline saved on disk.
    // A browser that has gone away stops at that file read instead of finishing it for nobody.
    [Fact]
    public async Task ACanceledStalenessCheckStopsAtTheBaselineFileAsync()
    {
        IPathResolver pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = _root;
        string stateDirectory = pathResolver.GetStateDirectory();
        Directory.CreateDirectory(stateDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(stateDirectory, "detection_usage_baseline.json"), """{"usedCacheSizeAtDetection":100}""");
        var cacheService = (CacheManagementService)RuntimeHelpers.GetUninitializedObject(typeof(CacheManagementService));
        CacheScanGateHarness.SetField(cacheService, "_logger", NullLogger<CacheManagementService>.Instance);
        CacheScanGateHarness.SetField(cacheService, "_pathResolver", pathResolver);
        CacheScanGateHarness.SetField(cacheService, "_detectionBaselineLock", new SemaphoreSlim(1, 1));
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CacheControllerCancelTests.CallBindingTokenAsync(
            cacheService,
            nameof(CacheManagementService.IsDetectionSummaryStaleAsync),
            new Dictionary<string, object?> { ["liveUsedCacheSize"] = 100L },
            canceled.Token));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
