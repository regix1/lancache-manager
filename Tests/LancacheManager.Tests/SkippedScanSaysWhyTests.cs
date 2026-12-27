using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Services.Scheduling;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using LoopProbe = LancacheManager.Tests.ScheduleRunQueueTests.LoopProbe;

namespace LancacheManager.Tests;

/// <summary>
/// A scheduled run that was due and was skipped had work to do. Its row and its line in Schedule History name the
/// reason, in words both languages have, and never read "Nothing to do".
/// </summary>
[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class SkippedScanSaysWhyTests
{
    /// <summary>
    /// Every schedule whose run waits for a download, with the download ending after the hours, inside them, and after
    /// them with a person's Run Now beside the waiting run. Only the first of the three skips the run.
    /// </summary>
    [Fact]
    public async Task AWaitingScanSkippedAfterItsHoursSaysSoAsync()
    {
        var wrong = new List<string>();
        int waited = 0;
        foreach (string key in ScheduleOperationTypes.ByServiceKey.Keys)
        {
            foreach ((bool open, bool runNow) in new[] { (false, false), (true, false), (false, true) })
            {
                var snapshot = new DownloadSpeedSnapshot();
                using var loop = new LoopProbe(key);
                UnifiedOperationTracker tracker = ResolverUnmatchedScanTests.NewTracker();
                Func<string, RunTrigger, Task<string?>>? previousGate = ScheduledServiceBase.ScheduleRunGate;
                Func<string, CancellationToken, Task>? previousWait = ScheduledServiceBase.WaitForDownloadAnswer;
                try
                {
                    var schedules = new ServiceScheduleRegistry(
                        [loop],
                        CacheScanGateHarness.VisibleClientsStateService(),
                        DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                        ScheduleExecutionTestService.Create(),
                        tracker,
                        activityRegistry: null,
                        cacheScanGate: CacheScanGateHarness.With(snapshot));
                    loop.UpdateCustomSchedule(ScheduleRunsInsideItsHoursTests.Hours(open));
                    await loop.StartAsync(CancellationToken.None);
                    await OperationRepairTests.WaitForAsync(() => loop.NextRunUtc is not null);

                    CacheScanGateHarness.MakeBusy(snapshot);
                    if (await ScheduledServiceBase.ScheduleRunGate!(key, RunTrigger.Scheduled) is null)
                    {
                        // This schedule never waits for a download.
                        continue;
                    }
                    waited++;
                    Guid card = Assert.Single(tracker.GetWaitingOperations()).Id;
                    if (runNow) await schedules.TriggerRunAsync(key);
                    CacheScanGateHarness.MakeIdle(snapshot);
                    CacheScanGateHarness.RaiseDownloadsEnded();

                    if (open || runNow)
                    {
                        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => loop.WorkRuns > 0);
                        continue;
                    }
                    OperationInfo ended = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(tracker, card);
                    Assert.Equal(0, loop.WorkRuns);
                    Assert.Equal(OperationStatus.Skipped, ended.Status);
                    wrong.AddRange(FalseReasons($"{key}, skipped because its hours were over", ended, key));
                }
                finally
                {
                    await loop.StopAsync(CancellationToken.None);
                    ScheduledServiceBase.ScheduleRunGate = previousGate;
                    ScheduledServiceBase.WaitForDownloadAnswer = previousWait;
                }
            }
        }

        Assert.True(waited > 0, "no schedule waited for a download, so this check reads nothing");
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// The scans the queue starts at once and refuses for a download. The schedules of both scans ask for that row.
    /// </summary>
    [Theory]
    [InlineData(OperationType.CacheSizeScan, "cacheSizeScan")]
    [InlineData(OperationType.GameDetection, "gameDetection")]
    public async Task AScanTheQueueRefusedForADownloadSaysSoAsync(OperationType type, string key)
    {
        UnifiedOperationTracker tracker = ResolverUnmatchedScanTests.NewTracker();
        var queue = new OperationWaitlistService(
            tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        CacheScanGate gate = CacheScanGateHarness.Downloading();

        await Assert.ThrowsAsync<DownloadInProgressException>(() => queue.EnqueueAsync(
            type,
            ConflictScope.Bulk(),
            "Scan",
            () => throw gate.CheckDownloadRefusal()!,
            OperationConflictTestServices.RequestKeyFor(type),
            reportRefusal: true,
            notice: new RunNotice(NotificationMode.All, RunTrigger.Scheduled)));

        OperationInfo ended = OnlyRun(tracker);
        Assert.Equal(OperationStatus.Skipped, ended.Status);
        List<string> wrong = FalseReasons($"{key}, refused for a download", ended, key);
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Theory]
    [InlineData(RunTrigger.Scheduled)]
    [InlineData(RunTrigger.Manual)]
    public async Task AnEvictionScanRefusedForADownloadSaysSoAsync(RunTrigger trigger)
    {
        using var scene = new CacheScanDetectionPhaseTests.PhaseContext();
        UnifiedOperationTracker tracker = ResolverUnmatchedScanTests.NewTracker();
        CacheScanDetectionPhaseTests.PhaseContext.SetField(scene.Scan, "_operationTracker", tracker);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(scene.Scan, "_cacheScanGate", CacheScanGateHarness.Downloading());

        Guid scan = Assert.IsType<Guid>(typeof(CacheReconciliationService)
            .GetMethod("StartScanInBackground", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(scene.Scan, ["Eviction Scan", new RunNotice(NotificationMode.All, trigger), null]));

        OperationInfo ended = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(tracker, scan);
        Assert.Equal(OperationStatus.Skipped, ended.Status);
        List<string> wrong = FalseReasons("cacheReconciliation, refused for a download", ended, "cacheReconciliation");
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// A mapping run that collected nothing: Steam asks for a full scan, no Epic account is signed in, or no Riot game
    /// was known. The live card has the reason; the row after a reload and Schedule History have it too.
    /// </summary>
    [Fact]
    public async Task ASkippedMappingRunSaysWhyAsync()
    {
        var notice = new RunNotice(NotificationMode.All, RunTrigger.Scheduled);
        var wrong = new List<string>();

        await using (var steam = await SteamKit2HybridFullScanFallbackTests.Harness.CreateAsync(
            new SteamKit2HybridFullScanFallbackTests.ParkingWaitlist()))
        {
            await steam.Service.RunScheduledTickAsync(CancellationToken.None);
            var tracker = (UnifiedOperationTracker)typeof(SteamKit2Service)
                .GetField("_operationTracker", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(steam.Service)!;
            Check(tracker, MappingOperations.Steam, "signalr.depotMapping.scan.skippedFullRequired");
        }

        UnifiedOperationTracker epicTracker = ResolverUnmatchedScanTests.NewTracker();
        using (EpicMappingService epic = ResolverUnmatchedScanTests.NewEpicService(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"epic_{Guid.NewGuid():N}").Options,
            NullLogger<EpicMappingService>.Instance,
            epicTracker))
        {
            await (Task)typeof(EpicMappingService)
                .GetMethod("RunWithoutSignInAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(epic, [CancellationToken.None, notice, null])!;
        }
        Check(epicTracker, MappingOperations.Epic, "signalr.epicMapping.skippedNotSignedIn");

        UnifiedOperationTracker riotTracker = ResolverUnmatchedScanTests.NewTracker();
        await using (var riot = new RiotMappingRunReporter(
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            riotTracker,
            NullLogger.Instance,
            notice,
            () => { },
            CancellationToken.None))
        {
            await riot.ReportAsync(processed: 3, mapped: 0, percent: 50);
            await riot.CompleteAsync(success: true, canceled: false, error: null, completedCleanly: true);
        }
        Check(riotTracker, MappingOperations.Riot, "signalr.riotMapping.skippedNothingResolved");

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));

        void Check(UnifiedOperationTracker tracker, MappingOperationDefinition mapping, string reason)
        {
            OperationInfo ended = OnlyRun(tracker);
            Assert.Equal(OperationStatus.Skipped, ended.Status);
            wrong.AddRange(FalseReasons($"{mapping.ServiceKey}, skipped for {reason}", ended, mapping.ServiceKey, reason));
        }
    }

    private static OperationInfo OnlyRun(UnifiedOperationTracker tracker)
        => tracker.GetOperation(Assert.Single(tracker.GetRuns().Runs).OperationId)!;

    /// <summary>What is wrong with the reason on the row and on the line in Schedule History.</summary>
    /// <param name="expected">The one reason that is right, for a run that has only one.</param>
    private static List<string> FalseReasons(string run, OperationInfo ended, string key, string? expected = null)
    {
        ScheduleExecution history = ScheduleExecutionTestService.Create().Capture(ended, key);
        var wrong = new List<string>();
        foreach ((string place, string? reason) in new[] { ("its row", ended.Message), ("Schedule History", history.Detail) })
        {
            if (reason == ScheduledRunReporter.NothingToDoStageKey)
                wrong.Add($"{run}: {place} says \"{LocaleKeys.TextAt(LocaleKeys.Locales.Value[0], reason)}\"");
            else if (reason is null || !LocaleKeys.TranslatedInBothLocales(reason) || reason != (expected ?? reason))
                wrong.Add($"{run}: {place} has the reason '{reason}', which is another one or is missing in en.json or zh.json");
        }
        return wrong;
    }
}
