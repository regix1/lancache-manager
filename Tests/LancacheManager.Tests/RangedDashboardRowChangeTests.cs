using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// Reset evictions, an orphaned-downloads removal and the Battle.net, Epic and Xbox naming passes change download
/// rows of any age, so a 24h or 7d dashboard shows the change too. The page refetches its ranged view after the
/// reset and the removal, so the next ranged request after any of these changes must be built from the changed
/// rows and never be handed the batch cached before the change.
/// </summary>
public sealed class RangedDashboardRowChangeTests
{
    [Fact]
    public async Task ResetEvictionsLeavesNoRangedDashboardBatchCachedBeforeItAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = new AppDbContext(database.Options))
        {
            var evicted = ResolverUnmatchedScanTests.NewDownload("steam", "/depot/1/chunk/a", active: false);
            evicted.IsEvicted = true;
            seed.Downloads.Add(evicted);
            await seed.SaveChangesAsync();
        }

        var problem = await StaleRangedBatchProblemAsync(database, async services =>
        {
            var controller = ActivatorUtilities.CreateInstance<StatsController>(services);
            var reply = await controller.ResetEvictionsAsync();
            var reset = Assert.IsType<EvictionResetResponse>(Assert.IsType<OkObjectResult>(reply.Result).Value);
            return reset.Reset == 1;
        });

        Assert.True(problem is null, $"after Reset evictions, {problem}");
    }

    [Fact]
    public async Task RemovingOrphanedDownloadsLeavesNoRangedDashboardBatchCachedBeforeItAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var orphan = ResolverUnmatchedScanTests.NewDownload("steam", "/depot/1/chunk/a", active: false);
        // Rows that ended inside the settle window are not offered as orphans.
        orphan.StartTimeUtc = DateTime.UtcNow.AddHours(-2);
        orphan.EndTimeUtc = DateTime.UtcNow.AddHours(-1);
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.Downloads.Add(orphan);
            await seed.SaveChangesAsync();
        }

        var problem = await StaleRangedBatchProblemAsync(database, async services =>
        {
            var controller = ActivatorUtilities.CreateInstance<StatsController>(services);
            var reply = await controller.RemoveOrphanedDownloadsAsync(
                new RemoveOrphanedDownloadsRequest { DownloadIds = [orphan.Id] });
            var removed = Assert.IsType<OrphanedDownloadsRemovedResponse>(
                Assert.IsType<OkObjectResult>(reply.Result).Value);
            return removed.Removed == 1;
        });

        Assert.True(problem is null, $"after an orphaned-downloads removal, {problem}");
    }

    // The three passes that write a game name onto unnamed downloads of any age.
    [Fact]
    public async Task EveryNamingPassLeavesNoRangedDashboardBatchCachedBeforeItsRenameAsync()
    {
        const string xboxProductId = "9NBLGGH537DL";
        var passes = new (string Name, Action<AppDbContext> Seed, Func<IServiceProvider, Task<int>> Run)[]
        {
            ("the Battle.net naming pass",
                seed => seed.Downloads.Add(
                    ResolverUnmatchedScanTests.NewDownload("blizzard", "/tpr/wow/data/aa/bb/hash", active: false)),
                services => ActivatorUtilities.CreateInstance<BattleNetMappingService>(services).ResolveDownloadsAsync(
                    new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled),
                    CancellationToken.None)),
            ("the Epic naming pass",
                seed =>
                {
                    seed.EpicCdnPatterns.Add(ResolverUnmatchedScanTests.NewEpicPattern("/Builds/match/", "Matched Game"));
                    seed.Downloads.Add(ResolverUnmatchedScanTests.NewDownload(
                        "epicgames",
                        ResolverUnmatchedScanTests.EpicUrl("match"),
                        active: false));
                },
                services => ActivatorUtilities.CreateInstance<EpicMappingService>(services)
                    .ResolveDownloadsAsync(CancellationToken.None)),
            ("the Xbox re-tag",
                seed =>
                {
                    seed.XboxGameMappings.Add(new XboxGameMapping
                    {
                        ProductId = xboxProductId,
                        Title = "Halo Infinite",
                        ImageUrl = "https://images.example.test/halo.jpg",
                        LastSeenAtUtc = DateTime.UtcNow
                    });
                    var download = ResolverUnmatchedScanTests.NewDownload(
                        "xbox",
                        "https://assets.example.test/no-pattern",
                        active: false);
                    download.XboxAppId = xboxProductId;
                    seed.Downloads.Add(download);
                },
                services => ActivatorUtilities.CreateInstance<XboxMappingService>(services)
                    .ResolveDownloadsAsync(CancellationToken.None))
        };
        Assert.NotEmpty(passes);

        var wrong = new List<string>();
        foreach (var (name, seedRows, run) in passes)
        {
            await using var database = await TestDatabase.CreateAsync();
            await using (var seed = new AppDbContext(database.Options))
            {
                seedRows(seed);
                await seed.SaveChangesAsync();
            }

            if (await StaleRangedBatchProblemAsync(database, async services => await run(services) == 1) is { } problem)
            {
                wrong.Add($"after {name}, {problem}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    // Caches a 24h dashboard batch, runs the change through senders built from one container that holds the real
    // notifier and the dashboard's batch service, then asks for the same 24h window again. Returns what was wrong,
    // or null. The senders are built by the container, so a sender that takes the batch service itself still builds.
    private static async Task<string?> StaleRangedBatchProblemAsync(
        TestDatabase database,
        Func<IServiceProvider, Task<bool>> change)
    {
        var contexts = new BlockingDbContexts(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"ranged-row-change-{Guid.NewGuid():N}")
            .Options);
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 500 * 1024 * 1024 });
        var batches = DashboardBatchCacheContractTests.BatchServiceWith(contexts, cache);
        var hub = CacheDashboardRefreshTests.HubSending(() => Task.CompletedTask);
        using var http = new HttpClient();
        CacheReconciliationService reconciliation = CacheScanGateTests.WithDetectionRows(
            (CacheReconciliationService)RuntimeHelpers.GetUninitializedObject(typeof(CacheReconciliationService)),
            database);

        var registrations = new ServiceCollection();
        registrations.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        registrations.AddSingleton<IDashboardBatchService>(batches);
        registrations.AddSingleton(batches);
        registrations.AddSingleton<ISignalRNotificationService>(container => new SignalRNotificationService(
            hub, null!, null!, null!, null!, null!,
            NullLogger<SignalRNotificationService>.Instance,
            container));
        registrations.AddSingleton<IDbContextFactory<AppDbContext>>(database.Factory);
        registrations.AddTransient(_ => new AppDbContext(database.Options));
        registrations.AddSingleton<IUnifiedOperationTracker>(ResolverUnmatchedScanTests.NewTracker());
        registrations.AddSingleton(OperationConflictTestServices.Owner);
        registrations.AddSingleton(reconciliation);
        registrations.AddSingleton(Options.Create(new ApiOptions()));
        registrations.AddSingleton(DispatchProxy.Create<IStateService, NullReturningProxy>());
        registrations.AddSingleton(DispatchProxy.Create<IClientGroupsService, NullReturningProxy>());
        registrations.AddSingleton<IOperationWaitlist>(container => new OperationWaitlistService(
            container.GetRequiredService<IUnifiedOperationTracker>(),
            OperationConflictTestServices.Create(
                container.GetRequiredService<IUnifiedOperationTracker>(),
                NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance));
        registrations.AddSingleton(DispatchProxy.Create<IClientHostnameService, NullReturningProxy>());
        registrations.AddSingleton(DispatchProxy.Create<IEventsService, NullReturningProxy>());
        registrations.AddSingleton((DatasourceCapabilityService)RuntimeHelpers.GetUninitializedObject(
            typeof(DatasourceCapabilityService)));
        registrations.AddSingleton((RustSpeedTrackerService)RuntimeHelpers.GetUninitializedObject(
            typeof(RustSpeedTrackerService)));
        registrations.AddSingleton((EpicAuthStorageService)RuntimeHelpers.GetUninitializedObject(
            typeof(EpicAuthStorageService)));
        registrations.AddSingleton(new EpicApiDirectClient(http, NullLogger<EpicApiDirectClient>.Instance));
        registrations.AddSingleton(new XboxApiDirectClient(http, NullLogger<XboxApiDirectClient>.Instance));
        await using var services = registrations.BuildServiceProvider();
        // The orphaned-downloads removal takes the log lock from the repair owner it finds in its container and
        // broadcasts ServiceCountsChanged after the lock releases.
        CacheScanGateHarness.SetField(reconciliation, "_serviceProvider", services);
        CacheScanGateHarness.SetField(reconciliation, "_notifications", services.GetRequiredService<ISignalRNotificationService>());
        CacheScanGateHarness.SetField(reconciliation, "_logger", services.GetRequiredService<ILogger<CacheReconciliationService>>());

        if (await CacheDashboardRefreshTests.CacheRangedBatchAsync(contexts, cache, batches) is { } notProving)
        {
            return notProving;
        }

        if (!await change(services))
        {
            return "it changed no download row, so this case proves nothing";
        }

        return await CacheDashboardRefreshTests.RangedRefetchProblemAsync(
            contexts,
            batches,
            "the next 24h dashboard request was handed the batch cached before the change, "
                + "so it kept showing the downloads as they were before it");
    }
}
