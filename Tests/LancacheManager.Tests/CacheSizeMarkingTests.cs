using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A cache clear or removal marks the Cache Size figure outdated, and changes the cache generation the Steam prefill
/// daemon compares its records against, when it starts, and every open Dashboard and Management page reads the mark
/// on the CacheSizeOutdated event sent after it. Its end changes the generation again and leaves the figure marked,
/// whatever its count says, unless a finished Clear all blanks it or a scan was saved after the run ended. Jobs that
/// delete no cache file change neither. A repair that fails out tells the download views to read again, as one that
/// finished does. Each case runs on OperationRepairTests.DispatchHarness.
/// </summary>
public sealed class CacheSizeMarkingTests
{
    private const string CacheSizeOutdated = "CacheSizeOutdated";

    public static TheoryData<OperationType> RemovalKinds => new()
    {
        OperationType.CacheClearing,
        OperationType.GameRemoval,
        OperationType.ServiceRemoval,
        OperationType.CorruptionRemoval,
        OperationType.EvictionRemoval
    };

    [Theory]
    [MemberData(nameof(RemovalKinds))]
    public async Task ARemovalStartMarksTheFigureAndChangesTheGenerationBeforeItsEventAsync(OperationType type)
    {
        var root = CanceledClearCacheScanTests.NewRoot("start-mark-" + type);
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
        var sent = MarkReadingNotifications.ReadBy(Management(harness), harness.CachedScanFile);
        if (await CanceledClearCacheScanTests.SaveCurrentScanAsync(harness) is { } notProving)
        {
            Assert.Fail(notProving);
        }
        var generation = harness.State.GetCacheGeneration();

        await harness.Owner.PrepareRepairAsync(NewRepair(harness, root, type), CancellationToken.None);

        Assert.True(ReadMarked(harness.CachedScanFile), $"a {type} start left the Cache Size figure unmarked");
        Assert.NotEqual(generation, harness.State.GetCacheGeneration());
        var outdated = Assert.Single(sent.Events, item => item.Event == CacheSizeOutdated);
        Assert.True(outdated.MarkedWhenSent, $"a {type} start sent {CacheSizeOutdated} before the figure was marked");
    }

    [Fact]
    public async Task ARemovalWhoseStartMarkFailsAfterItsRepairWasSavedStillStartsAsync()
    {
        var root = CanceledClearCacheScanTests.NewRoot("start-mark-fails");
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
        var sent = MarkReadingNotifications.ReadBy(Management(harness), harness.CachedScanFile);
        sent.FailOutdated = true;
        var generation = harness.State.GetCacheGeneration();
        var removal = NewRepair(harness, root, OperationType.GameRemoval);

        // The repair is saved before the mark, so a failure here would leave a saved repair whose run never started.
        var thrown = await Record.ExceptionAsync(() => harness.Owner.PrepareRepairAsync(removal, CancellationToken.None));

        Assert.Null(thrown);
        Assert.NotEqual(generation, harness.State.GetCacheGeneration());
        Assert.True(ReadMarked(harness.CachedScanFile));
    }

    [Fact]
    public async Task AJobThatDeletesNoCacheFileChangesNeitherAtItsStartAsync()
    {
        var root = CanceledClearCacheScanTests.NewRoot("start-no-mark");
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
        var sent = MarkReadingNotifications.ReadBy(Management(harness), harness.CachedScanFile);
        if (await CanceledClearCacheScanTests.SaveCurrentScanAsync(harness) is { } notProving)
        {
            Assert.Fail(notProving);
        }
        var generation = harness.State.GetCacheGeneration();

        await harness.Owner.PrepareRepairAsync(OperationRepairTests.NewLogProcessingRepair(), CancellationToken.None);

        Assert.False(ReadMarked(harness.CachedScanFile));
        Assert.Equal(generation, harness.State.GetCacheGeneration());
        Assert.DoesNotContain(sent.Events, item => item.Event == CacheSizeOutdated);
    }

    [Fact]
    public async Task ARemovalEndLeavesTheFigureMarkedWhateverItsCountSaysAndChangesTheGenerationAsync()
    {
        var root = CanceledClearCacheScanTests.NewRoot("end-mark");
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
        if (await CanceledClearCacheScanTests.SaveCurrentScanAsync(harness) is { } notProving)
        {
            Assert.Fail(notProving);
        }
        var generation = harness.State.GetCacheGeneration();
        var repair = harness.NewRemoval(OperationType.GameRemoval);
        repair.Outcome = OperationStatus.Completed;
        repair.RunEndedAt = DateTime.UtcNow;
        repair.Removal!.FilesDeleted = 0;

        await Management(harness).UpdateCachedScanAfterRepairAsync(repair);

        Assert.True(ReadMarked(harness.CachedScanFile),
            "a removal whose count said no file was deleted left the Cache Size figure unmarked at its end");
        Assert.NotEqual(generation, harness.State.GetCacheGeneration());
    }

    [Fact]
    public async Task ARemovalEndKeepsAScanSavedAfterTheRunEndedAsync()
    {
        var root = CanceledClearCacheScanTests.NewRoot("end-newer-scan");
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
        var repair = harness.NewRemoval(OperationType.GameRemoval);
        repair.Outcome = OperationStatus.Completed;
        repair.RunEndedAt = DateTime.UtcNow.AddMinutes(-1);
        repair.Removal!.FilesDeleted = 4;
        // The scan registered after the run ended, so it counted what the run left.
        if (await CanceledClearCacheScanTests.SaveCurrentScanAsync(harness) is { } notProving)
        {
            Assert.Fail(notProving);
        }
        await File.WriteAllTextAsync(harness.CachedScanFile, StateTestMethods.ScanJson(
            (await CacheScanAfterRemovalTests.ReadCardAfterRestartAsync(savedScan: null)).UsedCacheSize, DateTime.UtcNow));

        await Management(harness).UpdateCachedScanAfterRepairAsync(repair);

        Assert.False(ReadMarked(harness.CachedScanFile));
    }

    [Fact]
    public async Task AFinishedClearAllBlanksTheFigureAtItsEndAsync()
    {
        var root = CanceledClearCacheScanTests.NewRoot("end-clear-all");
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
        if (await CanceledClearCacheScanTests.SaveCurrentScanAsync(harness) is { } notProving)
        {
            Assert.Fail(notProving);
        }
        var repair = OperationRepairTests.NewCacheClearingRepair(Path.Combine(root, "clear"));
        repair.Outcome = OperationStatus.Completed;
        repair.RunEndedAt = DateTime.UtcNow;

        await Management(harness).UpdateCachedScanAfterRepairAsync(repair);

        var card = await CacheScanAfterRemovalTests.ReadCardAfterRestartAsync(
            File.Exists(harness.CachedScanFile) ? await File.ReadAllTextAsync(harness.CachedScanFile) : null);
        Assert.False(card.HasCacheScan, $"a finished Clear all left the card showing {CanceledClearCacheScanTests.Shown(card)}");
    }

    [Fact]
    public async Task ARepairThatFailsOutTellsTheDownloadViewsToReadAgainAsync()
    {
        var root = CanceledClearCacheScanTests.NewRoot("failed-out-refresh");
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, start: false);
        var path = OperationRepairTests.RepairFilePath(Path.Combine(root, "state"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "not-json");
        harness.FailScans = 3;

        await harness.Owner.StartAsync(CancellationToken.None);
        var fullRepair = Assert.Single(harness.Owner.GetPendingRepairs());
        await OperationRepairTests.WaitForAsync(() => harness.Repairs.Tracker.GetRuns().Runs
            .SingleOrDefault(run => run.OperationId == fullRepair.Id)?.RepairError is not null);
        // The refresh goes out beside the card's failure, so it may land a moment after it.
        for (var attempt = 0; attempt < 100 && harness.DownloadsRefreshes == 0; attempt++)
            await Task.Delay(20);

        Assert.True(harness.DownloadsRefreshes > 0,
            "a repair that failed out after changing what the download views show never told them to read again");
    }

    [Fact]
    public async Task AnUnmappedRemovalMarksAndChangesTheGenerationBeforeItsPassAndAgainAtItsEndAsync()
    {
        await using var run = await UnmappedFileRemovalTests.Run.CreateAsync();
        var scanFile = SaveScan(run.Service);
        var state = run.Repairs.StateService;
        var before = state.GetCacheGeneration();
        string? atPass = null;
        var markedAtPass = false;
        var sentAtPass = false;
        run.Rust.OnRun = async (process, _, _, _) =>
        {
            atPass = state.GetCacheGeneration();
            markedAtPass = ReadMarked(scanFile);
            sentAtPass = run.Notifications.Events.Any(item => item.EventName == CacheSizeOutdated);
            await UnmappedFileRemovalTests.Run.WriteReportAsync(process, UnmappedFileRemovalTests.Run.RemoveReport());
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var ended = await run.RemoveAsync();

        Assert.Equal(OperationStatus.Completed, ended.Status);
        Assert.NotEqual(before, atPass);
        Assert.True(markedAtPass, "the unmapped removal's pass ran before the Cache Size figure was marked");
        Assert.True(sentAtPass, $"the unmapped removal's pass ran before {CacheSizeOutdated} was sent");
        Assert.NotEqual(atPass, state.GetCacheGeneration());
    }

    [Fact]
    public async Task AnUnmappedRemovalRefusedForNoFullScanChangesNeitherAsync()
    {
        await using var run = await UnmappedFileRemovalTests.Run.CreateAsync(fullScan: false);
        var scanFile = SaveScan(run.Service);
        var before = run.Repairs.StateService.GetCacheGeneration();

        var ended = await run.RemoveAsync();

        Assert.Equal("errors.unmappedRemoval.noFullScan", ended.Message);
        Assert.Equal(before, run.Repairs.StateService.GetCacheGeneration());
        Assert.False(ReadMarked(scanFile));
        Assert.DoesNotContain(run.Notifications.Events, item => item.EventName == CacheSizeOutdated);
    }

    [Fact]
    public async Task AnUnmappedRemovalThatDeletedNoFileStillLeavesTheFigureMarkedAsync()
    {
        await using var run = await UnmappedFileRemovalTests.Run.CreateAsync();
        var scanFile = SaveScan(run.Service);
        run.Rust.Report = UnmappedFileRemovalTests.Run.RemoveReport(removedFiles: 0);

        var ended = await run.RemoveAsync();

        Assert.Equal(OperationStatus.Completed, ended.Status);
        Assert.True(ReadMarked(scanFile), "an unmapped removal that deleted no file left the Cache Size figure unmarked");
    }

    // A current Cache Size scan where the service reads and writes it; returns its path.
    private static string SaveScan(CacheManagementService management)
    {
        var scanFile = (string)typeof(CacheManagementService)
            .GetField("_cachedScanFilePath", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(management)!;
        Directory.CreateDirectory(Path.GetDirectoryName(scanFile)!);
        File.WriteAllText(scanFile, StateTestMethods.ScanJson(0));
        return scanFile;
    }

    private static OperationRepair NewRepair(OperationRepairTests.DispatchHarness harness, string root, OperationType type)
        => type switch
        {
            OperationType.CacheClearing => OperationRepairTests.NewCacheClearingRepair(Path.Combine(root, "clear")),
            OperationType.EvictionRemoval => new OperationRepair
            {
                Id = Guid.NewGuid(),
                Type = OperationType.EvictionRemoval,
                Name = "Eviction removal",
                StartedAt = DateTime.UtcNow,
                EvictionRemoval = new EvictionRemovalRepair
                {
                    Selection = new EvictionRemovalMetadata(),
                    StageKey = "eviction.finalizing"
                }
            },
            _ => OperationRepairTests.CleanRemoval(harness, type)
        };

    internal static CacheManagementService Management(OperationRepairTests.DispatchHarness harness)
        => (CacheManagementService)typeof(OperationRepairTests.DispatchHarness)
            .GetField("_management", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(harness)!;

    internal static bool ReadMarked(string scanFile)
        => File.Exists(scanFile)
           && JsonSerializer.Deserialize<CacheManagementService.CachedCacheScan>(
               File.ReadAllText(scanFile), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?.FilesRemovedSinceScan == true;

    /// <summary>
    /// Records each event the Cache Size owner sends to every connection, with whether the saved scan was marked at
    /// that moment.
    /// </summary>
    internal class MarkReadingNotifications : NullReturningProxy
    {
        private string _scanFile = string.Empty;
        private readonly List<(string Event, bool MarkedWhenSent)> _events = [];

        /// <summary>The Cache Size outdated send fails, as a state save or a send can.</summary>
        public bool FailOutdated { get; set; }

        public List<(string Event, bool MarkedWhenSent)> Events
        {
            get { lock (_events) return [.. _events]; }
        }

        public static MarkReadingNotifications ReadBy(CacheManagementService management, string scanFile)
        {
            var proxy = DispatchProxy.Create<ISignalRNotificationService, MarkReadingNotifications>();
            var recorder = (MarkReadingNotifications)(object)proxy;
            recorder._scanFile = scanFile;
            typeof(CacheManagementService)
                .GetField("_notifications", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(management, proxy);
            return recorder;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ISignalRNotificationService.NotifyAllAsync) && args?[0] is string name)
            {
                lock (_events)
                    _events.Add((name, ReadMarked(_scanFile)));
                if (FailOutdated && name == CacheSizeOutdated)
                    return Task.FromException(new IOException("Injected send failure."));
            }
            return base.Invoke(targetMethod, args);
        }
    }
}
