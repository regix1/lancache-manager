using System.Reflection;
using System.Text.Json;
using LancacheManager.Configuration;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;

namespace LancacheManager.Tests;

public sealed class HungMountReceiptAndLogStepTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "lm-hung-mount-" + Guid.NewGuid().ToString("N"));

    public HungMountReceiptAndLogStepTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task EvictionLogStepEndsWithMountReasonBeforeRewritingAnyLogAsync()
    {
        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(
                ("alpha", ["access.log"], false),
                ("beta", ["access.log"], false));
        await CacheScanDetectionPhaseTests.SeedEvictedDownloadAsync(run.Database, "alpha", "/alpha-evicted");
        await CacheScanDetectionPhaseTests.SeedEvictedDownloadAsync(run.Database, "beta", "/beta-evicted");
        IReadOnlyList<ResolvedDatasource> datasources = run.Datasources.GetDatasources();
        string alphaLog = Path.Combine(datasources.Single(source => source.Name == "alpha").LogPath, "access.log");
        string betaLogs = datasources.Single(source => source.Name == "beta").LogPath;
        string alphaLogBefore = await File.ReadAllTextAsync(alphaLog);
        OperationRepairSource[] redoSources =
        [
            new() { Datasource = "alpha" },
            new() { Datasource = "beta" }
        ];
        TaskCompletionSource<bool> stall = await StalledCacheMountReasonTests.StallAsync(betaLogs);
        try
        {
            using var opCts = new CancellationTokenSource();
            Guid operationId = run.Tracker.RegisterOperation(
                OperationType.EvictionRemoval,
                "Evicted Data Removal",
                opCts);
            await using var context = new AppDbContext(run.Database.Options);
            MethodInfo step = typeof(CacheReconciliationService).GetMethod(
                "RunEvictionLogStepAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            Exception? thrown = await Record.ExceptionAsync(() => (Task)step.Invoke(
                run.Scan,
                [context, operationId, new EvictionRemovalMetadata(), redoSources, opCts.Token])!);

            ServiceUnavailableException refused = Assert.IsType<ServiceUnavailableException>(thrown);
            Assert.Equal("errors.logs.mountNotAnswering", refused.StageKey);
            Assert.Equal(betaLogs, refused.Context?["path"]);
            Assert.Empty(run.Rust.Runs);
            Assert.Equal(alphaLogBefore, await File.ReadAllTextAsync(alphaLog));
            await using var verify = new AppDbContext(run.Database.Options);
            Assert.Equal(2, await verify.Downloads.CountAsync());
            Assert.Equal(2, await verify.LogEntries.CountAsync());
        }
        finally
        {
            stall.TrySetResult(true);
            await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(run.Root);
        }
    }

    [Fact]
    public async Task SingleDatasourceImportEndsWithMountReasonWhenLogFolderStallsAsync()
    {
        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log"], false));
        string alphaLogs = run.Datasources.GetDatasources().Single(source => source.Name == "alpha").LogPath;
        RustLogProcessorService processor = run.LogProcessor;
        TaskCompletionSource<bool> stall = await StalledCacheMountReasonTests.StallAsync(alphaLogs);
        try
        {
            bool started = await processor.StartProcessingAsync(alphaLogs, datasourceName: "alpha");

            Assert.False(started);
            object? sentEvent = await run.Notifications.WaitForAsync(
                SignalREvents.LogProcessingComplete,
                _ => true);
            LogProcessingComplete completed = Assert.IsType<LogProcessingComplete>(sentEvent);
            Assert.Equal(OperationStatus.Failed, completed.Status);
            Assert.Equal("errors.logs.mountNotAnswering", completed.Message);
            Assert.NotNull(completed.Context);
            Assert.Equal(alphaLogs, completed.Context["path"]);
            Assert.Equal(1, run.Notifications.Count(SignalREvents.LogProcessingComplete));

            OperationInfo operation = run.Tracker.GetOperation(completed.OperationId!.Value)!;
            Assert.Equal(OperationStatus.Failed, operation.Status);
            Assert.Equal("errors.logs.mountNotAnswering", operation.Message);
            Assert.NotNull(operation.FailureReason);
            Assert.Equal("errors.logs.mountNotAnswering", operation.FailureReason.StageKey);
            Assert.Equal(alphaLogs, operation.FailureReason.Context["path"]);
        }
        finally
        {
            stall.TrySetResult(true);
            await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(run.Root);
        }
    }

    [Fact]
    public async Task BatchImportEndsWithFirstDatasourceMountReasonAndSavesItInRepairAsync()
    {
        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(
                ("alpha", ["access.log"], false),
                ("beta", ["access.log"], false));
        IReadOnlyList<ResolvedDatasource> datasources = run.Datasources.GetDatasources();
        string alphaLogs = datasources.Single(source => source.Name == "alpha").LogPath;
        string betaLogs = datasources.Single(source => source.Name == "beta").LogPath;
        var writeLock = new object();
        var repairWrites = new List<string>();
        OperationRepairTests.FailingStateService state = (OperationRepairTests.FailingStateService)run.State;
        state.OnRepairWrite = contents =>
        {
            lock (writeLock)
            {
                repairWrites.Add(contents);
            }
        };
        RustLogProcessorService processor = run.LogProcessor;
        TaskCompletionSource<bool> alphaStall = await StalledCacheMountReasonTests.StallAsync(alphaLogs);
        TaskCompletionSource<bool> betaStall = await StalledCacheMountReasonTests.StallAsync(betaLogs);
        try
        {
            Guid? batchId = await processor.StartAllInBackgroundAsync();

            Assert.NotNull(batchId);
            OperationInfo? operation = await StalledCacheMountReasonTests.EndedAsync(
                run.Tracker,
                batchId.Value,
                TimeSpan.FromSeconds(10));
            Assert.NotNull(operation);
            Assert.Equal(OperationStatus.Failed, operation.Status);
            Assert.Equal("alpha", operation.FailedDatasource);
            Assert.Equal("errors.logs.mountNotAnswering", operation.Message);
            Assert.NotNull(operation.FailureReason);
            Assert.Equal("errors.logs.mountNotAnswering", operation.FailureReason.StageKey);
            Assert.Equal(alphaLogs, operation.FailureReason.Context["path"]);

            object? sentEvent = await run.Notifications.WaitForAsync(
                SignalREvents.LogProcessingComplete,
                candidate => candidate is LogProcessingComplete complete && complete.OperationId == batchId.Value);
            LogProcessingComplete completed = Assert.IsType<LogProcessingComplete>(sentEvent);
            Assert.Equal(OperationStatus.Failed, completed.Status);
            Assert.Equal("errors.logs.mountNotAnswering", completed.Message);
            Assert.Equal("alpha", completed.Datasource);
            Assert.NotNull(completed.Context);
            Assert.Equal(alphaLogs, completed.Context["path"]);

            string[] snapshots;
            lock (writeLock)
            {
                snapshots = repairWrites.ToArray();
            }
            OperationRepair? outcome = snapshots
                .Select(json => JsonSerializer.Deserialize<List<OperationRepair>>(json) ?? [])
                .SelectMany(list => list)
                .LastOrDefault(repair => repair.Id == batchId.Value && repair.Outcome == OperationStatus.Failed);
            Assert.NotNull(outcome);
            Assert.Equal("errors.logs.mountNotAnswering", outcome.Error);
            Assert.NotNull(outcome.FailureReason);
            Assert.Equal("errors.logs.mountNotAnswering", outcome.FailureReason.StageKey);
            Assert.Equal(
                alphaLogs,
                Assert.IsType<JsonElement>(outcome.FailureReason.Context["path"]).GetString());
        }
        finally
        {
            alphaStall.TrySetResult(true);
            betaStall.TrySetResult(true);
            await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(run.Root);
        }
    }

    [Fact]
    public async Task CompletedClearReceiptIsKeptWhileCacheFolderStallsAndDeletedOnceItAnswersAsync()
    {
        string cacheRoot = Path.Combine(_root, "cache", "alpha");
        OperationRepair repair = OperationRepairTests.NewCacheClearingRepair(cacheRoot);
        string receiptPath = repair.Sources.Single().ReceiptPath!;
        TaskCompletionSource<bool>? stall = null;
        try
        {
            await using OperationRepairTests.RepairHarness harness =
                await OperationRepairTests.RepairHarness.CreateAsync(_root);
            await harness.Owner.PrepareRepairAsync(repair, CancellationToken.None);
            await harness.Owner.StartWorkAsync(repair.Id, "alpha", CancellationToken.None);
            OperationRepairTests.WriteRootReceipt(receiptPath, repair.Id, cacheRoot);
            stall = await StalledCacheMountReasonTests.StallAsync(cacheRoot);

            await harness.Owner.FinishRepairAsync(repair.Id, true, false, null)
                .WaitAsync(TimeSpan.FromSeconds(5));
            await OperationRepairTests.WaitForAsync(() => harness.Owner.GetPendingRepairs().Count == 0);

            Assert.True(File.Exists(receiptPath));
            Assert.Equal(
                OperationRepairPhase.Completed,
                Assert.Single(harness.StateService.LoadOperationRepairs()).Phase);

            stall.TrySetResult(true);
            await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(_root);

            MethodInfo runMaintenance = harness.Owner.GetType().GetMethod(
                "RunMaintenanceAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)runMaintenance.Invoke(harness.Owner, [CancellationToken.None])!;
            Assert.False(File.Exists(receiptPath));
        }
        finally
        {
            stall?.TrySetResult(true);
            await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(_root);
        }
    }

    [Fact]
    public async Task EvictClearedSourcesEndsWithMountReasonWhenReceiptFolderStallsAsync()
    {
        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log"], false));
        string cacheRoot = run.Datasources.GetDatasources().Single(source => source.Name == "alpha").CachePath;
        OperationRepair repair = await CompletedClearOfAlphaAsync(run, clearKeptNothing: false);
        OperationRepairTests.WriteRootReceipt(repair.Sources.Single().ReceiptPath!, repair.Id, cacheRoot);
        TaskCompletionSource<bool> stall = await StalledCacheMountReasonTests.StallAsync(cacheRoot);
        try
        {
            Exception? first = await Record.ExceptionAsync(() =>
                run.Scan.EvictClearedSourcesAsync(repair, skipsCacheScan: false, CancellationToken.None));

            ServiceUnavailableException refused = Assert.IsType<ServiceUnavailableException>(first);
            Assert.Equal("errors.cache.mountNotAnswering", refused.StageKey);
            Assert.Equal(cacheRoot, refused.Context?["path"]);
            await using var verify = new AppDbContext(run.Database.Options);
            Assert.False((await verify.Downloads.SingleAsync()).IsEvicted);
            Assert.Equal(1, await verify.PrefillCachedDepots.CountAsync());
        }
        finally
        {
            stall.TrySetResult(true);
            await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(run.Root);
        }

        await run.Scan.EvictClearedSourcesAsync(repair, skipsCacheScan: false, CancellationToken.None);
    }

    /// <summary>
    /// No receipt can be found while the cache folder refuses the app or is missing, and its files can still be
    /// there. Once the folder is back, a clear that kept nothing marks its downloads. After one that kept files the
    /// empty folder can be an unmounted disk, so nothing is marked.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AClearMarksNoDownloadBeforeItsCacheFolderIsBackAsync(bool folderRefused, bool clearKeptNothing)
    {
        // The refused folder is a link to a Linux kernel path.
        if (!OperatingSystem.IsLinux()) return;

        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log"], false));
        string cacheRoot = run.Datasources.GetDatasources().Single(source => source.Name == "alpha").CachePath;
        OperationRepair repair = await CompletedClearOfAlphaAsync(run, clearKeptNothing);
        Directory.Delete(cacheRoot, recursive: true);
        if (folderRefused)
        {
            RefusedFileLink.Create(cacheRoot);
        }

        Exception? first = await Record.ExceptionAsync(() =>
            run.Scan.EvictClearedSourcesAsync(repair, skipsCacheScan: false, CancellationToken.None));
        bool markedWithoutTheFolder = await AlphaDownloadIsEvictedAsync(run);
        File.Delete(cacheRoot);
        Directory.CreateDirectory(cacheRoot);
        await run.Scan.EvictClearedSourcesAsync(repair, skipsCacheScan: false, CancellationToken.None);

        Assert.False(markedWithoutTheFolder, "the download was marked evicted while the cache folder could not be read");
        Assert.IsType(folderRefused ? typeof(UnauthorizedAccessException) : typeof(DirectoryNotFoundException), first);
        Assert.Equal(clearKeptNothing, await AlphaDownloadIsEvictedAsync(run));
    }

    [Fact]
    public async Task AClearsRepairStaysOpenWhileItsCacheFolderIsMissingAsync()
    {
        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log"], false));
        string cacheRoot = run.Datasources.GetDatasources().Single(source => source.Name == "alpha").CachePath;
        OperationRepair cleared = await CompletedClearOfAlphaAsync(run, clearKeptNothing: false);
        // As the clear prepares it, with the key scheme the log's layout gives; the start authorizes the source.
        cleared.Outcome = null;
        cleared.Sources.Single().KeyScheme = DatasourceSchemeOverrideValues.Monolithic;
        cleared.Sources.Single().NativeLaunchAuthorized = false;
        await run.Repairs.PrepareRepairAsync(cleared, CancellationToken.None);
        await run.Repairs.StartWorkAsync(cleared.Id, "alpha", CancellationToken.None);
        Directory.Delete(cacheRoot, recursive: true);

        await run.Repairs.FinishRepairAsync(cleared.Id, true, false, null).WaitAsync(TimeSpan.FromSeconds(20));

        // The first attempt either closes the repair or plans the next one.
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() =>
            run.Repairs.GetPendingRepairs() is [] or [{ RetryAtUtc: not null }]);
        Assert.Equal(cleared.Id, Assert.Single(run.Repairs.GetPendingRepairs()).Id);
        Assert.False(await AlphaDownloadIsEvictedAsync(run));
    }

    private static async Task<bool> AlphaDownloadIsEvictedAsync(CacheScanDetectionPhaseTests.RepairRun run)
    {
        await using var context = new AppDbContext(run.Database.Options);
        return (await context.Downloads.SingleAsync()).IsEvicted;
    }

    /// <summary>The repair of a completed clear of alpha, which left no receipt, with a download and a prefill record from before it.</summary>
    private static async Task<OperationRepair> CompletedClearOfAlphaAsync(
        CacheScanDetectionPhaseTests.RepairRun run,
        bool clearKeptNothing)
    {
        string cacheRoot = run.Datasources.GetDatasources().Single(source => source.Name == "alpha").CachePath;
        Guid repairId = Guid.NewGuid();
        DateTime repairStartedAt = DateTime.UtcNow;
        await using (var seed = new AppDbContext(run.Database.Options))
        {
            seed.Downloads.Add(CacheScanDetectionPhaseTests.ClearedDownload(
                "/cleared-alpha",
                "alpha",
                repairStartedAt.AddHours(-1),
                isEvicted: false));
            seed.PrefillCachedDepots.Add(new PrefillCachedDepot
            {
                AppId = 730,
                DepotId = 731,
                ManifestId = 12345,
                AppName = "Counter-Strike 2",
                CachedAtUtc = repairStartedAt.AddHours(-1),
                TotalBytes = 1024
            });
            await seed.SaveChangesAsync();
        }
        return new OperationRepair
        {
            Id = repairId,
            Type = OperationType.CacheClearing,
            Name = "Cache Clearing",
            StartedAt = repairStartedAt,
            Outcome = OperationStatus.Completed,
            CacheClearing = new CacheClearingRepair { EntityKey = "all" },
            Sources =
            [
                new OperationRepairSource
                {
                    Datasource = "alpha",
                    CacheRoot = cacheRoot,
                    KeyScheme = "steam",
                    ReceiptPath = Path.Combine(cacheRoot, $".lancache-repair-{repairId:N}.json"),
                    NativeLaunchAuthorized = true,
                    NativeCompletionAccepted = clearKeptNothing,
                    ReconcileCache = true,
                    RefreshDetection = true,
                    InvalidateCorruption = true
                }
            ]
        };
    }
}
