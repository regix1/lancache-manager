using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The dashboard Cache Size card shows the saved Cache Size scan. A removal or cache clear marks that
/// figure outdated as it starts, and it stays marked whatever the run's count of deleted files says;
/// only a Clear all that finished blanks the card. A removal or clear canceled before it started keeps
/// the figure as it was. For the clears every order of the user's Cancel against the cleaner's steps is
/// run: before the clear started, after the cleaner starts and before it deletes a file, after it deleted
/// some, and never. The same holds for a service or game removal and its remover, as its run ends and
/// before any repair it owes runs: one canceled while it waits to start keeps the figure as it was, one
/// canceled after its remover started and before any report is marked outdated, and a game removal
/// whose removers deleted files is marked outdated. The corrupted-chunk removals of one service and of
/// every service, canceled on their Started event, have already saved their repair record and are marked;
/// so is an unmapped-file removal that ends over its limit having deleted no file. A mark whose file write failed is written again
/// by the next clear's mark, so an app started again still shows the scan outdated. The clears run
/// through the shipped Cache controller routes on OperationRepairTests.DispatchHarness, which runs
/// each clear's repair; its no-scheme datasource is the one the cleaner works on, so the repair's own
/// scan step is the shipped one, and the card is read the way an app started again reads the saved
/// scan. The other removals run on the fixtures their own tests use (RemovalRepairHarness,
/// RemovalRun in CorruptionRemovalContractTests.cs, Run in UnmappedFileRemovalTests.cs), and their
/// card is read the way the dashboard reads it.
/// </summary>
public sealed class CanceledClearCacheScanTests
{
    private enum CancelPoint
    {
        BeforeTheCleanerStarts,
        AfterTheCleanerStartsBeforeAnyDelete,
        AfterSomeFilesAreDeleted,
        Never
    }

    // Where the user's Cancel lands in a service or game removal, or that it never comes.
    private enum RemoverCancel
    {
        BeforeTheRemoverStarts,
        AfterTheRemoverStartsBeforeAnyReport,
        Never
    }

    // Each other removal that marks the scan when it starts, ended having deleted no file.
    private enum RemovalWithoutDeletes
    {
        CorruptedChunksOfOneServiceCanceledAtStart,
        CorruptedChunksOfEveryServiceCanceledAtStart,
        UnmappedFilesOverTheirLimit
    }

    // The datasource whose logs give no key scheme; the other one, alpha, holds no cache folder.
    internal const string ClearedDatasource = "unmapped";

    [Fact]
    public async Task ARemovalThatStartedLeavesTheScanOutdatedWhateverItsCountSaysAsync()
    {
        var wrong = new List<string>();
        foreach (var point in Enum.GetValues<CancelPoint>())
        {
            var (problem, card) = await ClearAsync(point, ClearedDatasource);
            // The clear marks the figure as its repair record is saved, before its cleaner runs; the Cancel before the
            // cleaner lands on the clear's Started event, before that record, so only that clear keeps the figure.
            var marked = point != CancelPoint.BeforeTheCleanerStarts;
            if (problem is not null)
                wrong.Add($"{point}: {problem}");
            else if (!card!.HasCacheScan || card.ScanStale != marked)
                wrong.Add($"{point}: a clear of one datasource {Ended(point)} left the card showing {Shown(card)}, instead of "
                    + $"{(marked ? "the last scan marked outdated" : "the last scan as current, since its figure is still exact")}");
        }

        var removals = Enum.GetValues<RemovalWithoutDeletes>();
        Assert.NotEmpty(removals);
        foreach (var removal in removals)
        {
            var (problem, card) = removal switch
            {
                RemovalWithoutDeletes.CorruptedChunksOfOneServiceCanceledAtStart => await CancelCorruptedChunkRemovalAsync(everyService: false),
                RemovalWithoutDeletes.CorruptedChunksOfEveryServiceCanceledAtStart => await CancelCorruptedChunkRemovalAsync(everyService: true),
                _ => await RemoveUnmappedFilesOverTheLimitAsync()
            };
            // The corrupted-chunk removals are canceled on their Started event, which comes after their repair record
            // is saved (CacheController's corruption run prepares the repair first); the unmapped removal started and
            // found more files than confirmed. Each start mark stays.
            if (problem is not null)
                wrong.Add($"{removal}: {problem}");
            else if (!card!.HasCacheScan || !card.ScanStale)
                wrong.Add($"{removal}: a removal that deleted no file left the card showing {Shown(card)}, instead of "
                    + "the last scan marked outdated, since it started");
        }

        // A service or game removal is marked from its start, and stays marked as its run ends, before any repair it owes
        // runs. A removal canceled while it waits for the cache lock, before its remover starts, never started and
        // keeps the figure as it was.
        foreach (var (kind, point) in new[]
                 {
                     (OperationType.ServiceRemoval, RemoverCancel.BeforeTheRemoverStarts),
                     (OperationType.ServiceRemoval, RemoverCancel.AfterTheRemoverStartsBeforeAnyReport),
                     (OperationType.GameRemoval, RemoverCancel.BeforeTheRemoverStarts),
                     (OperationType.GameRemoval, RemoverCancel.AfterTheRemoverStartsBeforeAnyReport),
                     (OperationType.GameRemoval, RemoverCancel.Never)
                 })
        {
            var (problem, card) = await RemoveWithRemoverAsync(kind, point);
            var marked = point != RemoverCancel.BeforeTheRemoverStarts;
            var name = $"{kind}{point}";
            var ending = point switch
            {
                RemoverCancel.BeforeTheRemoverStarts => "canceled before its remover started",
                RemoverCancel.AfterTheRemoverStartsBeforeAnyReport => "canceled after its remover started, before any report",
                _ => "whose removers deleted files"
            };
            if (problem is not null)
                wrong.Add($"{name}: {problem}");
            else if (!card!.HasCacheScan || card.ScanStale != marked)
                wrong.Add($"{name}: as the run of a {(kind == OperationType.GameRemoval ? "game" : "service")} removal {ending} "
                    + $"ended, the card showed {Shown(card)}, instead of "
                    + $"{(marked ? "the last scan marked outdated" : "the last scan as current, since its figure is still exact")}");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task ACanceledClearAllThatStartedIsMarkedAndOnlyAFinishedOneBlanksTheCardAsync()
    {
        var wrong = new List<string>();
        foreach (var point in Enum.GetValues<CancelPoint>())
        {
            var (problem, card) = await ClearAsync(point, datasource: null);
            var expected = point switch
            {
                CancelPoint.Never => "a blank card",
                // Canceled on its Started event, before its repair record and the mark that comes with it.
                CancelPoint.BeforeTheCleanerStarts => "the scan as current",
                // Marked as it started; a canceled one keeps the mark.
                _ => "the scan marked outdated"
            };
            if (problem is not null)
                wrong.Add($"{point}: {problem}");
            else if (Shown(card!) != expected)
                wrong.Add($"{point}: a Clear all {Ended(point)} left the card showing {Shown(card!)}, instead of {expected}");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task AMarkWhoseFileWriteFailedIsSavedByTheNextClearAsync()
    {
        var root = NewRoot("failed-write");
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
        var route = await ClearRoute.CreateAsync(harness);
        if (await SaveCurrentScanAsync(harness) is { } notProving)
        {
            Assert.Fail(notProving);
        }
        // The dashboard reads the card, which loads the saved scan.
        await route.Management.ApplyScanStaleAsync(new CacheInfo());
        route.Cleaner.FilesDeleted = 4;
        route.Cleaner.HeldUntilCanceled = false;

        // The state folder refuses the scan file's write while the first clear runs; a failed write
        // leaves the old file as it was.
        var scanFile = harness.CachedScanFile;
        var oldScan = await File.ReadAllTextAsync(scanFile);
        File.Delete(scanFile);
        Directory.CreateDirectory(scanFile);
        var first = await route.ClearToTheEndAsync(ClearedDatasource);
        Directory.Delete(scanFile);
        await File.WriteAllTextAsync(scanFile, oldScan);
        Assert.True(first is null, first);

        // The folder takes writes again; a second clear deletes more files.
        await File.WriteAllTextAsync(Path.Combine(root, "unmapped-cache", "aa", "fedcba9876543210fedcba9876543210"), "x");
        var second = await route.ClearToTheEndAsync(ClearedDatasource);
        Assert.True(second is null, second);

        var restarted = await CacheScanAfterRemovalTests.ReadCardAfterRestartAsync(await File.ReadAllTextAsync(scanFile));
        Assert.True(restarted.HasCacheScan && restarted.ScanStale,
            $"two clears deleted cache files, the first while the scan file could not be written, and after a restart "
            + $"the card showed {Shown(restarted)}, so the outdated mark was never saved once the folder took writes again");
    }

    // Runs one clear (one datasource, or all when none is named), with the user's Cancel at the given point.
    private static async Task<(string? Problem, CacheInfo? Card)> ClearAsync(CancelPoint point, string? datasource)
    {
        var root = NewRoot(point + "-" + (datasource ?? "all"));
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
        var route = await ClearRoute.CreateAsync(harness);
        if (await SaveCurrentScanAsync(harness) is { } notProving)
        {
            return (notProving, null);
        }
        route.Cleaner.FilesDeleted = point is CancelPoint.AfterSomeFilesAreDeleted or CancelPoint.Never ? 4 : 0;
        route.Cleaner.HeldUntilCanceled = point != CancelPoint.Never;

        var operationId = await route.StartAsync(datasource);
        if (operationId is null)
        {
            return ("the clear route did not start a clear, so this case proves nothing", null);
        }
        await route.Notifications.WhenBlockedSendBeginsAsync().WaitAsync(TimeSpan.FromSeconds(10));
        if (point == CancelPoint.BeforeTheCleanerStarts)
        {
            await route.CancelAsync(operationId.Value);
        }
        route.Notifications.ReleaseBlockedSend();
        if (point is CancelPoint.AfterTheCleanerStartsBeforeAnyDelete or CancelPoint.AfterSomeFilesAreDeleted)
        {
            await route.Cleaner.Running.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await route.CancelAsync(operationId.Value);
        }

        var ended = await route.WaitForEndAsync(operationId.Value);
        var expectedEnd = point == CancelPoint.Never ? OperationStatus.Completed : OperationStatus.Canceled;
        if (ended != expectedEnd)
        {
            return ($"the clear ended {ended} instead of {expectedEnd}, so this case proves nothing", null);
        }

        var saved = File.Exists(harness.CachedScanFile) ? await File.ReadAllTextAsync(harness.CachedScanFile) : null;
        return (null, await CacheScanAfterRemovalTests.ReadCardAfterRestartAsync(saved));
    }

    // Saves a scan at the used space a started app reads now; returns why a case proves nothing when
    // the card does not then show it as current.
    internal static async Task<string?> SaveCurrentScanAsync(OperationRepairTests.DispatchHarness harness)
    {
        var todaysUsage = (await CacheScanAfterRemovalTests.ReadCardAfterRestartAsync(savedScan: null)).UsedCacheSize;
        await File.WriteAllTextAsync(harness.CachedScanFile, StateTestMethods.ScanJson(todaysUsage));
        var before = await CacheScanAfterRemovalTests.ReadCardAfterRestartAsync(await File.ReadAllTextAsync(harness.CachedScanFile));
        return before.HasCacheScan && !before.ScanStale
            ? null
            : $"before the clear the card showed {Shown(before)}, so this case proves nothing";
    }

    // A Steam service removal through the shipped Cache route, or a Steam game removal through the shipped Games route,
    // with the user's Cancel at the given point. Before the remover starts: the test holds the cache lock the removal
    // waits on before it starts any remover, and cancels while it waits. After the remover starts: the cancel comes as
    // the first datasource's remover starts, before it reports a file. Never: both removers delete files and end. The
    // card is read as the run ends; this harness owes its repair services it does not have, so no repair reaches the scan.
    private static async Task<(string? Problem, CacheInfo? Card)> RemoveWithRemoverAsync(OperationType kind, RemoverCancel point)
    {
        var root = NewRoot(kind + "-" + point);
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, kind);
        harness.Rust.BetaSucceeds = true;
        harness.ReleaseRust();
        await using var prefill = kind == OperationType.GameRemoval ? await RunFixture.CreateAsync() : null;
        if (prefill is not null)
        {
            RemovalBesideSteamPrefillRunTests.WireDaemon(prefill, harness);
        }
        if (await StateTestMethods.SaveScanAtTodaysUsageAsync(harness.Manager) is { } notProving)
        {
            return (notProving, null);
        }
        if (point == RemoverCancel.AfterTheRemoverStartsBeforeAnyReport)
        {
            harness.Rust.OnRemoverRun = run =>
            {
                if (run == 1)
                {
                    foreach (var removal in harness.Tracker.GetActiveOperations(kind))
                        harness.Tracker.CancelOperation(removal.Id);
                }
                return Task.CompletedTask;
            };
        }

        var cacheLock = (SemaphoreSlim)typeof(CacheManagementService)
            .GetField("_cacheLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(harness.Manager)!;
        var held = point == RemoverCancel.BeforeTheRemoverStarts;
        if (held)
        {
            await cacheLock.WaitAsync();
        }
        Guid? started;
        try
        {
            IActionResult answer;
            if (kind == OperationType.ServiceRemoval)
            {
                await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(harness.Rust.Contexts);
                answer = await harness.CreateCacheController()
                    .ClearServiceCacheAsync("steam", CancellationToken.None, CacheRemovalScope.CacheFiles)
                    .WaitAsync(TimeSpan.FromSeconds(30));
            }
            else
            {
                var queue = RemovalBesideSteamPrefillRunTests.ShippedQueue(harness);
                answer = await harness.CreateGamesController(queue.Queue, queue.Checker, prefill!.Daemon)
                    .RemoveGameFromCacheAsync(570, CancellationToken.None, CacheRemovalScope.CacheFiles)
                    .WaitAsync(TimeSpan.FromSeconds(30));
            }
            started = answer switch
            {
                AcceptedResult { Value: CacheOperationResponse { OperationId: { } serviceRemoval } } => serviceRemoval,
                AcceptedResult { Value: GameRemovalStartResponse { OperationId: var gameRemoval } } => gameRemoval,
                _ => null
            };
            if (started is null)
            {
                return ($"the route answered {answer.GetType().Name}, so this case proves nothing", null);
            }
            if (held)
            {
                harness.Tracker.CancelOperation(started.Value);
            }
        }
        finally
        {
            if (held)
            {
                cacheLock.Release();
            }
        }

        var ended = await harness.WaitForTerminalAsync(started.Value);
        var expected = point == RemoverCancel.Never ? OperationStatus.Completed : OperationStatus.Canceled;
        if (ended.Status != expected)
        {
            return ($"the removal ended {ended.Status} instead of {expected}, so this case proves nothing", null);
        }
        if (held && harness.Rust.Runs != 0)
        {
            return ($"a remover started {harness.Rust.Runs} times although the cancel came before any could, so this case proves nothing", null);
        }
        return (null, await harness.Manager.GetCacheInfoAsync());
    }

    // The stored scan's corrupted chunks of Steam, or of every service, removed through the shipped routes; the
    // user cancels the run as it starts, before it deletes a file.
    private static async Task<(string? Problem, CacheInfo? Card)> CancelCorruptedChunkRemovalAsync(bool everyService)
    {
        await using var run = new CorruptionRemovalContractTests.RemovalRun(CorruptionDetectionMethod.RepeatedMiss);
        var controller = run.Controller;
        var tracker = run.Tracker;
        var messages = run.Messages;
        var scanId = run.ScanId;
        var cache = (CacheManagementService)typeof(CacheController)
            .GetField("_cacheService", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(controller)!;
        if (await StateTestMethods.SaveScanAtTodaysUsageAsync(cache) is { } notProving)
        {
            return (notProving, null);
        }

        messages.Resume.TrySetResult();
        messages.OnStarted = id =>
        {
            tracker.CancelOperation(id);
            tracker.CompleteOperation(id, success: false, canceled: true);
        };
        _ = everyService
            ? await controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, scanId)
            : await controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, scanId);
        var complete = await messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (!complete.Canceled)
        {
            return ("the removal did not end canceled, so this case proves nothing", null);
        }
        var card = await cache.GetCacheInfoAsync();
        // The route runs the removal in the background, which goes on past the Complete event: it saves each
        // step's outcome, and that step's repair then writes into the fixture folder. The fixture deletes the
        // folder when it is disposed, so every step's repair has to finish first.
        foreach (var operationId in messages.Started)
        {
            await run.WaitForCompletedRepairAsync(operationId);
        }
        return (null, card);
    }

    // An unmapped-file removal whose pass finds more files than the user confirmed: it ends over its limit having
    // deleted none.
    private static async Task<(string? Problem, CacheInfo? Card)> RemoveUnmappedFilesOverTheLimitAsync()
    {
        await using var run = await UnmappedFileRemovalTests.Run.CreateAsync();
        var cache = run.Service;
        Directory.CreateDirectory(run.Datasource.CachePath);
        if (await StateTestMethods.SaveScanAtTodaysUsageAsync(cache) is { } notProving)
        {
            return (notProving, null);
        }

        var overLimit = UnmappedFileRemovalTests.Run.RemoveReport(overLimit: true, removedFiles: 0);
        run.Rust.OnRun = async (process, _, _, _) =>
        {
            await UnmappedFileRemovalTests.Run.WriteReportAsync(process, overLimit);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var ended = await run.RemoveAsync();
        return ended.Status == OperationStatus.Failed
            ? (null, await cache.GetCacheInfoAsync())
            : ($"the removal ended {ended.Status} instead of failed over its limit, so this case proves nothing", null);
    }

    internal static string Shown(CacheInfo card) =>
        !card.HasCacheScan ? "a blank card" : card.ScanStale ? "the scan marked outdated" : "the scan as current";

    private static string Ended(CancelPoint point) => point switch
    {
        CancelPoint.BeforeTheCleanerStarts => "canceled before the cleaner started",
        CancelPoint.AfterTheCleanerStartsBeforeAnyDelete => "canceled before it deleted any file",
        CancelPoint.AfterSomeFilesAreDeleted => "canceled after it deleted some files",
        _ => "that finished"
    };

    internal static string NewRoot(string name) =>
        Path.Combine(Path.GetTempPath(), "lm-canceled-clear-scan-" + name + "-" + Guid.NewGuid().ToString("N"));

    // The shipped clear routes over the harness's datasources, tracker and repair owner, with a cleaner
    // the test holds and a held "clear started" message, so the Cancel can land before the cleaner starts.
    internal sealed class ClearRoute
    {
        private readonly CacheController _controller;
        private readonly OperationRepairTests.DispatchHarness _harness;
        private readonly OperationConflictChecker _checker;

        private ClearRoute(
            OperationRepairTests.DispatchHarness harness,
            CacheController controller,
            OperationConflictChecker checker,
            CacheManagementService management,
            CacheClearRestoredWordingTests.FakeCleaner cleaner,
            ScheduledRunReporterTests.CapturingNotificationService notifications)
        {
            _harness = harness;
            _controller = controller;
            _checker = checker;
            Management = management;
            Cleaner = cleaner;
            Notifications = notifications;
        }

        public CacheManagementService Management { get; }
        public CacheClearRestoredWordingTests.FakeCleaner Cleaner { get; }
        public ScheduledRunReporterTests.CapturingNotificationService Notifications { get; }

        public static async Task<ClearRoute> CreateAsync(OperationRepairTests.DispatchHarness harness)
        {
            var hexFolder = Path.Combine(harness.Root, "unmapped-cache", "aa");
            Directory.CreateDirectory(hexFolder);
            await File.WriteAllTextAsync(Path.Combine(hexFolder, "0123456789abcdef0123456789abcdef"), "x");
            // The service refuses to launch a cleaner whose binary is missing.
            await File.WriteAllTextAsync(harness.Paths.GetRustCacheCleanerPath(), string.Empty);

            var management = (CacheManagementService)typeof(OperationRepairTests.DispatchHarness)
                .GetField("_management", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(harness)!;
            var tracker = harness.Repairs.Tracker;
            var checker = new OperationConflictChecker(tracker, harness.Owner, NullLogger<OperationConflictChecker>.Instance);
            var notifications = new ScheduledRunReporterTests.CapturingNotificationService(SignalREvents.CacheClearingStarted);
            var cleaner = new CacheClearRestoredWordingTests.FakeCleaner(harness.Paths);
            var clearing = new CacheClearingService(
                NullLogger<CacheClearingService>.Instance,
                notifications,
                harness.Configuration,
                harness.Paths,
                harness.State,
                cleaner,
                harness.Datasources,
                tracker,
                harness.Capabilities,
                harness.Owner,
                checker);
            var controller = new CacheController(
                cacheService: management,
                cacheClearingService: clearing,
                corruptionDetectionService: null!,
                logger: NullLogger<CacheController>.Instance,
                pathResolver: harness.Paths,
                notifications: notifications,
                rustProcessHelper: null!,
                nginxLogRotationService: null!,
                operationTracker: tracker,
                datasourceService: harness.Datasources,
                dbContextFactory: null!,
                reconciliationService: null!,
                conflictChecker: checker,
                operationQueue: new OperationWaitlistService(tracker, checker, NullLogger<OperationWaitlistService>.Instance),
                capabilityService: harness.Capabilities,
                cacheScanGate: CacheScanGateHarness.Idle(),
                cacheSizeScan: null!,
                operationStateService: harness.Owner,
                stateService: harness.State,
                services: new ServiceCollection().BuildServiceProvider())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            return new ClearRoute(harness, controller, checker, management, cleaner, notifications);
        }

        // Clicks Clear for one datasource, or Clear all when none is named; returns the started clear.
        public async Task<Guid?> StartAsync(string? datasource)
        {
            var answer = datasource is null
                ? await _controller.ClearAllCacheAsync(CancellationToken.None)
                : await _controller.ClearDatasourceCacheAsync(datasource, CancellationToken.None);
            return answer is AcceptedResult { Value: CacheOperationResponse { OperationId: { } operationId } }
                ? operationId
                : null;
        }

        // Runs one clear of the datasource that nothing cancels; returns why it proves nothing, or null.
        public async Task<string?> ClearToTheEndAsync(string datasource)
        {
            var operationId = await StartAsync(datasource);
            if (operationId is null)
            {
                return "the clear route did not start a clear, so this case proves nothing";
            }
            Notifications.ReleaseBlockedSend();
            var ended = await WaitForEndAsync(operationId.Value);
            return ended == OperationStatus.Completed
                ? null
                : $"the clear ended {ended} instead of completed, so this case proves nothing";
        }

        // What the Cancel button sends: the tracker's cancel, then the record of it.
        public async Task CancelAsync(Guid operationId)
        {
            if (_harness.Repairs.Tracker.CancelOperation(operationId) == OperationCancelResult.Requested)
            {
                await _harness.Owner.RecordCancelAsync(operationId);
            }
        }

        // Waits for the clear to end, its repair to finish and its hold on the cache to drop.
        public async Task<OperationStatus> WaitForEndAsync(Guid operationId)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            OperationStatus? status;
            while ((status = _harness.Repairs.Tracker.GetOperation(operationId)?.Status) is not { } ended || !ended.IsTerminal())
            {
                Assert.True(DateTime.UtcNow < deadline, $"the clear did not end within 20 seconds (status {status})");
                await Task.Delay(10);
            }
            if (_harness.State.LoadOperationRepairs().Any(repair => repair.Id == operationId))
            {
                await _harness.WaitForCompletedAsync(operationId);
            }
            while (await _checker.CheckAsync(OperationType.CacheClearing, ConflictScope.Bulk(), CancellationToken.None) is not null)
            {
                Assert.True(DateTime.UtcNow < deadline, "the clear still held the cache 20 seconds after it began");
                await Task.Delay(10);
            }
            return status.Value;
        }
    }
}
