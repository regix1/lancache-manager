using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// When EpicMappingService resolves Epic downloads during RunPostPassesAsync and the background FetchMissingEpicImagesAsync
/// pass encounters a transient database fault, the pending resolved-rows flag must survive so the next pass populates
/// GameImageUrl even when MaxDownloadId and the EpicGameMappings catalog watermark have not changed.
/// </summary>
public sealed class EpicImageScanPendingAfterDatabaseFaultTests
{
    [Fact]
    public async Task EpicImagesFillOnTheNextPassAfterATransientDatabaseFaultAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-epic-image-fault-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase("epic-image-fault-" + Guid.NewGuid().ToString("N"))
                .Options;
            var mappingContexts = new TestDbContextFactory(dbOptions);
            var catalogSeen = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);

            await using (var seed = new AppDbContext(dbOptions))
            {
                seed.EpicGameMappings.Add(new EpicGameMapping
                {
                    AppId = "Fortnite",
                    Name = "Fortnite",
                    ImageUrl = "https://cdn1.epicgames.com/offer/fn/portrait.png",
                    DiscoveredAtUtc = catalogSeen,
                    LastSeenAtUtc = catalogSeen
                });
                seed.Downloads.Add(new Download
                {
                    Id = 1,
                    Service = "epicgames",
                    ClientIp = "10.0.0.5",
                    Datasource = "default",
                    StartTimeUtc = catalogSeen,
                    EndTimeUtc = catalogSeen.AddMinutes(1),
                    IsActive = false,
                    LastUrl = "/Builds/Fortnite/CloudDir/chunk0.chunk",
                    EpicAppId = null,
                    GameName = null,
                    GameImageUrl = null
                });
                await seed.SaveChangesAsync();
            }

            var failScopedContext = 0;
            var passFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var logger = new PostPassLogger(() => passFinished.TrySetResult());

            var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            var state = StateTestMethods.CreateStateService(Path.Combine(root, "state"));
            var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
            var tracker = new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            var datasources = new DatasourceService(
                new ConfigurationBuilder().Build(),
                paths,
                NullLogger<DatasourceService>.Instance);

            var services = new ServiceCollection();
            services.AddScoped<AppDbContext>(_ =>
            {
                if (Interlocked.CompareExchange(ref failScopedContext, 0, 1) == 1)
                {
                    throw new InvalidOperationException("Transient database outage during Epic image lookup");
                }
                return new AppDbContext(dbOptions);
            });
            services.AddSingleton(sp => new EpicMappingService(
                NullLogger<EpicMappingService>.Instance,
                epicApiClient: null!,
                (EpicAuthStorageService)RuntimeHelpers.GetUninitializedObject(typeof(EpicAuthStorageService)),
                notifications,
                mappingContexts,
                tracker,
                sp.GetRequiredService<IServiceScopeFactory>(),
                state));

            await using var container = services.BuildServiceProvider();
            var processor = new RustLogProcessorService(
                logger,
                paths,
                notifications,
                state,
                container,
                new RustProcessHelper(
                    NullLogger<RustProcessHelper>.Instance,
                    new ProcessManager(NullLogger<ProcessManager>.Instance),
                    paths,
                    tracker),
                datasources,
                tracker,
                TimeProvider.System);

            var runPostPasses = typeof(RustLogProcessorService)
                .GetMethod("RunPostPassesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            SemaphoreSlim postPassLock = Assert.IsType<SemaphoreSlim>(typeof(RustLogProcessorService)
                .GetField("_postPassLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(processor));

            async Task RunOnePostPassAsync()
            {
                passFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await ((Task)runPostPasses.Invoke(processor, [0L, false])!).WaitAsync(TimeSpan.FromSeconds(10));
                await passFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
                // The banner log is written while the pass still holds this lock, and a pass that finds it held
                // skips its work, so the next pass starts only after this one gave it back.
                Assert.True(
                    await postPassLock.WaitAsync(TimeSpan.FromSeconds(10)),
                    "The image pass did not give its lock back");
                postPassLock.Release();
            }

            // Pass 1: Download 1 is still unresolved (no CDN pattern yet), so FetchMissingEpicImagesAsync records
            // _lastEpicImageScan for (MaxDownloadId = 1, Catalog = 1, CatalogSeenUtc = catalogSeen).
            await RunOnePostPassAsync();

            // Add the CDN pattern so Pass 2 resolves Download 1 to "Fortnite" without changing MaxDownloadId or EpicGameMappings.
            await using (var addPattern = new AppDbContext(dbOptions))
            {
                addPattern.EpicCdnPatterns.Add(new EpicCdnPattern
                {
                    AppId = "Fortnite",
                    Name = "Fortnite",
                    CdnHost = "epicgames-download1.akamaized.net",
                    ChunkBaseUrl = "/Builds/Fortnite/CloudDir/",
                    DiscoveredAtUtc = catalogSeen,
                    LastSeenAtUtc = catalogSeen
                });
                await addPattern.SaveChangesAsync();
            }

            // Pass 2: EpicMappingService resolves Download 1, then FetchMissingEpicImagesAsync hits a transient DB fault.
            Interlocked.Exchange(ref failScopedContext, 1);
            await RunOnePostPassAsync();

            await using (var afterFault = new AppDbContext(dbOptions))
            {
                var resolved = await afterFault.Downloads.SingleAsync(d => d.Id == 1);
                Assert.Equal("Fortnite", resolved.EpicAppId);
                Assert.Null(resolved.GameImageUrl);
            }

            // Pass 3: database is healthy again; no new downloads or mappings arrived, yet Download 1 still needs its image.
            await RunOnePostPassAsync();

            await using var verify = new AppDbContext(dbOptions);
            var updated = await verify.Downloads.SingleAsync(d => d.Id == 1);
            Assert.False(
                string.IsNullOrEmpty(updated.GameImageUrl),
                "Download 1 resolved in Pass 2 was left with a null GameImageUrl in Pass 3 after Pass 2's transient database fault");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AGameWithAPictureGetsItBehindAHundredDownloadsWithoutOneAsync()
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase("epic-image-order-" + Guid.NewGuid().ToString("N"))
            .Options;
        var seen = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        EpicGameMapping Mapping(string appId, string? imageUrl) => new()
        {
            AppId = appId,
            Name = appId,
            ImageUrl = imageUrl,
            DiscoveredAtUtc = seen,
            LastSeenAtUtc = seen
        };
        Download DownloadOf(long id, string appId) => new()
        {
            Id = id,
            Service = "epicgames",
            ClientIp = "10.0.0.5",
            Datasource = "default",
            StartTimeUtc = seen,
            EndTimeUtc = seen.AddMinutes(1),
            EpicAppId = appId,
            GameName = appId
        };
        await using (var seed = new AppDbContext(options))
        {
            // The catalog names one game with no picture yet, and does not hold the other one at all.
            seed.EpicGameMappings.Add(Mapping("NoPicture", imageUrl: null));
            seed.EpicGameMappings.Add(Mapping("Fortnite", "https://cdn1.epicgames.com/offer/fn/portrait.png"));
            for (int id = 1; id <= 100; id++)
            {
                seed.Downloads.Add(DownloadOf(id, id % 2 == 0 ? "NoPicture" : "NotInTheCatalog"));
            }
            seed.Downloads.Add(DownloadOf(101, "Fortnite"));
            await seed.SaveChangesAsync();
        }
        await using ServiceProvider services = new ServiceCollection()
            .AddScoped(_ => new AppDbContext(options))
            .BuildServiceProvider();
        var processor = (RustLogProcessorService)RuntimeHelpers.GetUninitializedObject(typeof(RustLogProcessorService));
        CacheScanGateHarness.SetField(processor, "_serviceProvider", services);
        CacheScanGateHarness.SetField(processor, "_logger", NullLogger<RustLogProcessorService>.Instance);

        await (Task)typeof(RustLogProcessorService)
            .GetMethod("FetchMissingEpicImagesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(processor, [false])!;

        await using var verify = new AppDbContext(options);
        Download pictured = Assert.Single(await verify.Downloads.Where(d => d.GameImageUrl != null).ToListAsync());
        Assert.Equal(101, pictured.Id);
    }

    private sealed class PostPassLogger(Action onBannerStepEnded) : ILogger<RustLogProcessorService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.Contains("Banner fetch trigger", StringComparison.Ordinal))
            {
                onBannerStepEnded();
            }
        }
    }
}
