using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The dashboard Cache Size card shows the saved Cache Size scan. A removal keeps that scan, and marks
/// it outdated until the next scan only when it deleted some cache files or cannot tell (the startup
/// full repair); a removal or clear that deleted nothing, also when the full cache scan finishes it,
/// keeps the figure unmarked. The mark is saved with the scan, so an app started again still shows it.
/// Only a finished Clear All Cache, which empties the cache, deletes the scan. A started app's card is read through a fresh
/// cache service over the saved scan file, the way the dashboard reads it after a restart.
/// </summary>
public sealed class CacheScanAfterRemovalTests
{
    private enum ClearRepair
    {
        DatasourceClear,
        FullRepair,
        ClearAll
    }

    [Fact]
    public async Task AScanMarkedOutdatedByARemovalStillReadsOutdatedAfterARestartAsync()
    {
        var root = NewRoot("restart");
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.ServiceRemoval);
        harness.Rust.BetaSucceeds = true;
        Assert.Null(await StateTestMethods.SaveScanAtTodaysUsageAsync(harness.Manager));

        var answer = await harness.CreateCacheController()
            .ClearServiceCacheAsync("steam", CancellationToken.None, CacheRemovalScope.CacheFiles);
        var operationId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(answer).Value).OperationId!.Value;
        // This harness has no detection or cache scan service, so the run's repair is not waited for;
        // the repairs' own cases are below.
        var terminal = await harness.WaitForTerminalAsync(operationId);
        Assert.Equal(OperationStatus.Completed, terminal.Status);

        var scanFile = ScanFilePath(root);
        Assert.True(File.Exists(scanFile),
            "a Steam service removal that deleted some cache files deleted the saved Cache Size scan, so an app "
            + "started again shows a blank card instead of the last scan marked outdated");
        var restarted = await ReadCardAfterRestartAsync(await File.ReadAllTextAsync(scanFile));
        Assert.True(restarted.HasCacheScan && restarted.ScanStale,
            $"after a restart the card showed scan {restarted.HasCacheScan}, outdated {restarted.ScanStale}, so the "
            + "outdated mark a removal set did not survive the restart");
    }

    [Fact]
    public async Task TheFullScanFinishingARemovalThatDeletedNothingLeavesTheScanUnmarkedAsync()
    {
        var root = NewRoot("reconcile");
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.ServiceRemoval);
        Assert.Null(await StateTestMethods.SaveScanAtTodaysUsageAsync(harness.Manager));
        var scanId = Guid.NewGuid();
        await using (var seed = harness.Rust.Contexts.CreateDbContext())
        {
            seed.EvictionScanCheckpoints.Add(new EvictionScanCheckpoint
            {
                OperationId = scanId,
                StartedAtUtc = DateTime.UtcNow.AddMinutes(-2)
            });
            await seed.SaveChangesAsync();
        }
        var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)paths).Root = Path.Combine(root, "reconcile");
        Directory.CreateDirectory(Path.Combine(root, "reconcile"));
        var datasources = new DatasourceService(
            new ConfigurationBuilder().Build(), paths, NullLogger<DatasourceService>.Instance);
        using var detection = NewDetection(harness, paths, datasources);
        await using var services = new ServiceCollection()
            .AddScoped(_ => harness.Rust.Contexts.CreateDbContext())
            .AddSingleton(new CorruptionDetectionService(
                NullLogger<CorruptionDetectionService>.Instance,
                new ConfigurationBuilder().Build(),
                paths,
                rustProcessHelper: null!,
                harness.NotificationService,
                datasources,
                harness.Rust.Contexts,
                operationStateService: null!,
                operationTracker: null!,
                capabilityService: null!,
                CacheScanGateHarness.Idle(),
                nginxLogRotationService: null!,
                stateService: null!,
                conflictChecker: null!))
            .AddSingleton(harness.Manager)
            .BuildServiceProvider();
        // The cache scan service with only what its finishing step reads.
        var reconciliation = (CacheReconciliationService)RuntimeHelpers.GetUninitializedObject(typeof(CacheReconciliationService));
        foreach (var (field, value) in new (string, object)[]
                 {
                     ("_serviceProvider", services),
                     ("_logger", NullLogger<CacheReconciliationService>.Instance),
                     ("_notifications", harness.NotificationService),
                     ("_gameCacheDetectionService", detection)
                 })
        {
            typeof(CacheReconciliationService)
                .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(reconciliation, value);
        }
        var removal = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.ServiceRemoval,
            Name = "Service removal",
            StartedAt = DateTime.UtcNow.AddMinutes(-3),
            Target = new CacheRepairTarget { Service = "steam" }
        };

        // The step that ends the full cache scan an unclean removal's repair runs.
        await (Task)typeof(CacheReconciliationService)
            .GetMethod("FinalizeEvictionScanAttemptAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(reconciliation, [removal, scanId, false, CancellationToken.None, true])!;

        // The removal's record holds no deleted file, so the card keeps the figure unmarked.
        var after = await harness.Manager.GetCacheInfoAsync();
        Assert.True(after.HasCacheScan && !after.ScanStale,
            $"after the full scan that finished a service removal that deleted no file the card showed scan "
            + $"{after.HasCacheScan}, outdated {after.ScanStale}, instead of the last scan's figure unmarked");
    }

    [Fact]
    public async Task AClearRepairKeepsTheScanAndOnlyAFinishedClearAllRepairDeletesItAsync()
    {
        var wrong = new List<string>();
        var roots = new List<string>();
        try
        {
            await CheckEveryClearRepairAsync(wrong, roots);
        }
        finally
        {
            foreach (var root in roots.Where(Directory.Exists))
            {
                Directory.Delete(root, recursive: true);
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private static async Task CheckEveryClearRepairAsync(List<string> wrong, List<string> roots)
    {
        var todaysUsage = (await ReadCardAfterRestartAsync(savedScan: null)).UsedCacheSize;
        foreach (var kind in Enum.GetValues<ClearRepair>())
        {
            var root = NewRoot("repair-" + kind);
            roots.Add(root);
            await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(
                root,
                unmappedDatasource: kind == ClearRepair.FullRepair,
                start: kind != ClearRepair.FullRepair);
            await File.WriteAllTextAsync(harness.CachedScanFile, StateTestMethods.ScanJson(todaysUsage));
            var before = await ReadCardAfterRestartAsync(await File.ReadAllTextAsync(harness.CachedScanFile));
            if (!before.HasCacheScan || before.ScanStale)
            {
                wrong.Add($"{kind}: before the repair the card showed scan {before.HasCacheScan}, outdated "
                    + $"{before.ScanStale}, so this case proves nothing");
                continue;
            }

            if (kind == ClearRepair.FullRepair)
            {
                // An unreadable repair file gives every datasource a full cache repair at startup.
                var repairFile = OperationRepairTests.RepairFilePath(Path.Combine(root, "state"));
                Directory.CreateDirectory(Path.GetDirectoryName(repairFile)!);
                await File.WriteAllTextAsync(repairFile, "not-json");
                await harness.Owner.StartAsync(CancellationToken.None);
                foreach (var repair in harness.Owner.GetPendingRepairs())
                {
                    await harness.WaitForCompletedAsync(repair.Id);
                }
            }
            else
            {
                var clear = NewClearRepair(harness, kind == ClearRepair.ClearAll ? null : "alpha");
                await harness.RunAsync(clear, OperationStatus.Completed, operationId => harness.Owner.SaveRepairAsync(
                    operationId,
                    repair => repair.Sources.Single().NativeCompletionAccepted = true,
                    CancellationToken.None));
                await harness.WaitForCompletedAsync(clear.Id);
            }

            var saved = File.Exists(harness.CachedScanFile) ? await File.ReadAllTextAsync(harness.CachedScanFile) : null;
            if (kind == ClearRepair.ClearAll)
            {
                if (saved is not null && (await ReadCardAfterRestartAsync(saved)).HasCacheScan)
                    wrong.Add($"{kind}: after a Clear All Cache repair the card still showed the old scan instead of going blank");
                continue;
            }

            if (saved is null)
            {
                wrong.Add($"{kind}: the repair deleted the saved Cache Size scan, so the card went blank instead of "
                    + "showing the last scan marked outdated");
                continue;
            }

            var after = await ReadCardAfterRestartAsync(saved);
            if (kind == ClearRepair.DatasourceClear)
            {
                // The cleared datasource's cache folder holds no file, so the clear deleted nothing.
                if (!after.HasCacheScan || after.ScanStale)
                    wrong.Add($"{kind}: after a clear repair that deleted no file the card showed scan {after.HasCacheScan}, "
                        + $"outdated {after.ScanStale}, instead of the last scan's figure unmarked");
            }
            else if (!after.HasCacheScan || !after.ScanStale)
                wrong.Add($"{kind}: after the repair the card showed scan {after.HasCacheScan}, outdated {after.ScanStale}, "
                    + "instead of the last scan's figure marked outdated");
        }
    }

    // A completed in-session cache clear of one datasource, or of every datasource when none is named.
    private static OperationRepair NewClearRepair(OperationRepairTests.DispatchHarness harness, string? datasourceName)
    {
        var alpha = harness.Datasources.GetDatasource("alpha")!;
        return new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.CacheClearing,
            Name = "Cache clear",
            StartedAt = harness.Now,
            Sources =
            [
                new OperationRepairSource
                {
                    Datasource = alpha.Name,
                    LogRoot = alpha.LogPath,
                    CacheRoot = alpha.CachePath,
                    KeyScheme = harness.Capabilities.GetKeySchemeWireValue(alpha),
                    RefreshDownloads = true,
                    ReconcileCache = true,
                    RefreshDetection = true,
                    InvalidateCorruption = true
                }
            ],
            CacheClearing = new CacheClearingRepair
            {
                EntityKey = datasourceName ?? "all",
                DatasourceName = datasourceName
            }
        };
    }

    private static GameCacheDetectionService NewDetection(
        RemovalRepairHarness harness, IPathResolver paths, DatasourceService datasources)
    {
        var contexts = harness.Rust.Contexts;
        return new GameCacheDetectionService(
            NullLogger<GameCacheDetectionService>.Instance,
            paths,
            operationStateService: null!,
            contexts,
            new GameCacheDetectionDataService(contexts, NullLogger<GameCacheDetectionDataService>.Instance),
            evictedDetectionPreservationService: null!,
            unknownGameResolutionService: null!,
            rustProcessHelper: null!,
            harness.NotificationService,
            datasources,
            capabilityService: null!,
            operationTracker: null!,
            CacheScanGateHarness.Idle(),
            new StateService(NullLogger<StateService>.Instance, paths, null!, null!),
            conflictChecker: null!,
            battleNetStartupPass: new BattleNetMappingStartupResolveService(
                new BattleNetMappingService(
                    contexts,
                    harness.NotificationService,
                    operationTracker: null!,
                    NullLogger<BattleNetMappingService>.Instance),
                NullLogger<BattleNetMappingStartupResolveService>.Instance));
    }

    // What the card shows in an app started over the given saved scan file, or over none.
    internal static async Task<CacheInfo> ReadCardAfterRestartAsync(string? savedScan)
    {
        var root = NewRoot("reader");
        await using var reader = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.ServiceRemoval);
        if (savedScan is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ScanFilePath(root))!);
            await File.WriteAllTextAsync(ScanFilePath(root), savedScan);
        }
        return await reader.Manager.GetCacheInfoAsync();
    }

    // The harness's paths put each state folder under its root by the method's name.
    private static string ScanFilePath(string root) =>
        Path.Combine(root, nameof(IPathResolver.GetStateDirectory), "cached_cache_scan.json");

    private static string NewRoot(string name) =>
        Path.Combine(Path.GetTempPath(), "lm-scan-after-removal-" + name + "-" + Guid.NewGuid().ToString("N"));
}
