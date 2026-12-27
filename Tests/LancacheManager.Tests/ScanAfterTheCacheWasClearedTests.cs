using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheScanGateHarness;
using static LancacheManager.Tests.EventWindowLinkTests;
using static LancacheManager.Tests.GameDetectionDuplicateRowTests;
using static LancacheManager.Tests.QuickScanStoredDetectionsTests;
using DetectionPage = LancacheManager.Core.Services.GameCacheDetectionService.DetectionOperationResponse;

namespace LancacheManager.Tests;

/// <summary>
/// The app's own clear leaves an empty cache folder and marks its downloads evicted, so a scan that finds the folder
/// empty found what the app expects and ends well. A folder whose disk is not mounted is empty too, but its downloads
/// are not marked, so that scan still fails, names the folder and changes nothing.
/// </summary>
[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class ScanAfterTheCacheWasClearedTests
{
    [Fact]
    public async Task AFullScanOfAClearedCacheCompletesWithNothingCachedAsync()
    {
        await using TwoFolderScan scan = await TwoFolderScan.CreateAsync();
        await SeedAsync(
            scan.Database,
            Stored(NewRow(100, "Cleared Game", "steam", null, isEvicted: true), 1, "default", "second"),
            // A clear matches a game by the app of its downloads, which a download of an unknown depot does not have.
            Stored(NewUnknownDepotRow(9001, 0), 3, "second"),
            Evicted(Downloaded("default", steamAppId: 100)),
            Evicted(Downloaded("Second", steamAppId: 100)),
            Evicted(Downloaded("second", depotId: 9001)),
            WithoutBytes(Downloaded("default", steamAppId: 100)));

        (OperationRun run, DetectionPage page) = await scan.ScanAsync();

        Assert.True(run.Status == OperationStatus.Completed.ToWireString() && run.Warnings.Count == 0,
            $"The scan of a cache the app cleared ended {run.Status} with {run.Warnings.Count} warnings: {run.Error}");
        Assert.Empty(GamesByFolder(page));
        Assert.Equal(["Cleared Game"], page.Games!.Where(game => game.IsEvicted).Select(game => game.GameName));
    }

    // The disk of both folders is gone. One game was evicted before, and the other is still on the disk.
    [Fact]
    public async Task AFullScanOfFoldersThatAreNotMountedFailsAndKeepsTheListAsync()
    {
        await using TwoFolderScan scan = await TwoFolderScan.CreateAsync();
        await SeedAsync(
            scan.Database,
            Stored(NewRow(100, "Evicted Game", "steam", null, isEvicted: true), 1, "default"),
            Stored(NewRow(200, "Cached Game", "steam", null, isEvicted: false), 2, "second"),
            Evicted(Downloaded("default", steamAppId: 100)),
            Downloaded("Second", steamAppId: 200));

        (OperationRun run, DetectionPage page) = await scan.ScanAsync();

        Assert.Equal(OperationStatus.Failed.ToWireString(), run.Status);
        Assert.Equal(["Cached Game: 2 files, 2000 bytes in second"], GamesByFolder(page));
        Assert.Equal(["Evicted Game"], page.Games!.Where(game => game.IsEvicted).Select(game => game.GameName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEvictionScanAfterAClearCompletesWithoutAWarningAsync(bool everyFolderCleared)
    {
        List<Download> downloads =
        [
            everyFolderCleared ? Evicted(Downloaded("first", steamAppId: 100)) : Downloaded("first", steamAppId: 100),
            Evicted(Downloaded("Second", steamAppId: 200)),
            WithoutBytes(Downloaded("second", steamAppId: 200))
        ];

        OperationRun run = await RunEvictionScanAsync(downloads, everyFolderCleared ? ["first", "second"] : ["second"]);

        Assert.True(run.Status == OperationStatus.Completed.ToWireString() && run.Warnings.Count == 0,
            $"The scan after the app cleared {(everyFolderCleared ? "every folder" : "one of two folders")} ended {run.Status} "
            + $"({run.Error}) with these warnings: {string.Join("; ", run.Warnings.Select(Shown))}");
    }

    [Theory]
    // Nothing is mounted.
    [InlineData(false, new[] { "first", "second" }, "failed")]
    // The first folder was cleared before the disk of the second went away.
    [InlineData(true, new[] { "first", "second" }, null)]
    // Only the second is not mounted, so the scan still checked the first.
    [InlineData(false, new[] { "second" }, "completed")]
    public async Task AnEvictionScanStillNamesAFolderThatIsNotMountedAsync(bool firstCleared, string[] empty, string? ending)
    {
        List<Download> downloads =
        [
            firstCleared ? Evicted(Downloaded("first", steamAppId: 100)) : Downloaded("first", steamAppId: 100),
            // One of its games was evicted before; the other is still on the disk.
            Evicted(Downloaded("second", steamAppId: 200)),
            Downloaded("Second", steamAppId: 300)
        ];

        OperationRun run = await RunEvictionScanAsync(downloads, empty);

        RunWarning warning = Assert.Single(run.Warnings);
        Assert.Equal("common.notifications.warnings.cacheFoldersUnchecked", warning.StageKey);
        Assert.Contains(Path.Combine("second", "cache"), (string)warning.Context["folders"]!, StringComparison.Ordinal);
        if (ending is not null) Assert.Equal(ending, run.Status);
        if (ending == "failed") Assert.Equal("signalr.evictionScan.noFolderChecked", run.Error);
    }

    private static string Shown(RunWarning warning)
        => $"{warning.StageKey} {string.Join(", ", warning.Context.Values)}";

    private static Download Evicted(Download download)
    {
        download.IsEvicted = true;
        return download;
    }

    // A request that moved no bytes left nothing on the disk, and a clear does not mark it.
    private static Download WithoutBytes(Download download)
    {
        download.CacheHitBytes = 0;
        return download;
    }

    // Runs one Eviction Scan over the folders "first" and "second" with the answer the scanner gives when it finds the
    // folders in `empty` without a cache file: it checks nothing there and marks nothing.
    private static async Task<OperationRun> RunEvictionScanAsync(List<Download> downloads, string[] empty)
    {
        using var ctx = new CacheScanDetectionPhaseTests.PhaseContext();
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance);
        var sources = new List<(string Name, string CachePath, string LogPath, bool Enabled, string SchemeOverride)>();
        foreach (string name in new[] { "first", "second" })
        {
            string logs = Path.Combine(ctx.Root, name, "logs");
            Directory.CreateDirectory(logs);
            await File.WriteAllTextAsync(Path.Combine(logs, "access.log"), string.Empty);
            Directory.CreateDirectory(CacheFolder(ctx, name));
            sources.Add((name, CacheFolder(ctx, name), logs, true, "auto"));
        }
        DatasourceService datasources = DatasourceServiceWith([.. sources]);
        Assert.Equal(2, datasources.GetDatasources().Count);
        await using (AppDbContext seed = ctx.CreateContext())
        {
            seed.Downloads.AddRange(downloads);
            await seed.SaveChangesAsync();
        }
        bool[] evictedBefore = [.. downloads.Select(download => download.IsEvicted)];
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_operationTracker", tracker);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_stateService", ctx.State);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_datasourceService", datasources);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_cacheScanGate", Idle());
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_rustProcessHelper",
            new CacheScanDetectionPhaseTests.ScanResultRustProcessHelper(
                async (scanId, cancellationToken) =>
                {
                    await using AppDbContext scanner = ctx.CreateContext();
                    EvictionScanCheckpoint checkpoint = await scanner.EvictionScanCheckpoints
                        .SingleAsync(row => row.OperationId == scanId, cancellationToken);
                    checkpoint.FinalizedAtUtc = DateTime.UtcNow;
                    await scanner.SaveChangesAsync(cancellationToken);
                },
                JsonSerializer.Serialize(new
                {
                    success = true,
                    processed = downloads.Count,
                    evicted = 0,
                    unEvicted = 0,
                    uncheckedFolders = empty.Select(name => CacheFolder(ctx, name)),
                    emptyFolders = empty.Select(name => CacheFolder(ctx, name))
                })));

        Guid scanId = ctx.Scan.RunManualAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual))!.Value;
        OperationInfo detection = await ctx.Tracker.WaitForOperationAsync(OperationType.GameDetection);
        await ctx.CompleteDetectionAsync(detection.Id);
        await ctx.Notifications.WaitForAsync(
            SignalREvents.EvictionScanComplete,
            value => value is EvictionScanComplete { OperationId: var ended } && ended == scanId);

        await using AppDbContext read = ctx.CreateContext();
        Assert.Equal(evictedBefore, await read.Downloads.OrderBy(download => download.Id).Select(download => download.IsEvicted).ToListAsync());
        return Assert.Single(tracker.GetRuns().Runs, row => row.OperationId == scanId);
    }

    private static string CacheFolder(CacheScanDetectionPhaseTests.PhaseContext ctx, string name)
        => Path.Combine(ctx.Root, name, "cache");
}
