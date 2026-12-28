using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The tracker keeps one list of runs and sends every change to a run as one row, in order, so the
/// browser draws exactly one card per run and removes it when the run ends.
/// </summary>
public sealed class OperationRunPublishingTests
{
    // A structural scan keeps its threshold and lookback for identity but is drawn without them.
    [Theory]
    [InlineData(null, 5, 30)]
    [InlineData(StructuralScanMode.Full, null, null)]
    public void OnlyARepeatedMissScanSendsItsThresholdAndLookback(StructuralScanMode? mode, int? threshold, int? lookback)
    {
        var tracker = CreateTracker();
        var id = tracker.RegisterOperation(OperationType.CorruptionDetection, "Corruption Scan", new CancellationTokenSource(),
            scanMode: mode, scanThreshold: 5, scanLookbackDays: 30);

        var run = Assert.Single(tracker.GetRuns().Runs, row => row.OperationId == id);

        Assert.Equal((threshold, lookback), (run.ScanThreshold, run.ScanLookbackDays));
    }

    [Fact]
    public void AHeldRunBegunByItsOwnerIsNeverFinishedAsParked()
    {
        var tracker = CreateTracker();
        var notice = new RunNotice(NotificationMode.All, RunTrigger.Scheduled);
        var id = tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued, notice: notice);
        notice.PendingId = id;

        Assert.True(tracker.BeginWaitingOperation(id, new Dictionary<string, object?>(), null, null));
        tracker.CancelOperation(id);

        // Its worker owns the terminal now, so the cancel must leave it unwinding rather than end it.
        Assert.False(tracker.CancelParkedOperation(id));
        Assert.Equal(OperationStatus.Canceling, tracker.GetOperation(id)!.Status);
        Assert.Contains(tracker.GetActiveOperations(), op => op.Id == id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARunThatLeavesTheQueueNamesNoBlocker(bool namedAtRegistration)
    {
        var tracker = CreateTracker();
        var id = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued,
            blockedBy: namedAtRegistration ? Blocker(OperationType.ScheduledPrefill, "Scheduled Prefill") : null);
        if (!namedAtRegistration)
        {
            tracker.SetBlockedByName(id, Blocker(OperationType.GameRemoval, "Game Removal"));
        }

        Assert.True(tracker.BeginWaitingOperation(id, new Dictionary<string, object?>(), null, null));

        Assert.Null(tracker.GetOperation(id)!.BlockedByName);
        Assert.Null(Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == id).BlockedByName);
    }

    [Fact]
    public void TheRunListHoldsEveryTrackedRunExceptThePrefillContainer()
    {
        var tracker = CreateTracker();
        var running = tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());
        var waiting = tracker.RegisterOperation(OperationType.GameDetection, "Game Detection", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued, blockedBy: Blocker(OperationType.CacheSizeScan, "Cache File Scan"));
        var finished = tracker.RegisterOperation(OperationType.LogProcessing, "Log Processing", new CancellationTokenSource());
        tracker.CompleteOperation(finished, success: true);
        var container = tracker.RegisterOperation(OperationType.ScheduledPrefill, "Scheduled Prefill", new CancellationTokenSource(),
            new ScheduledPrefillOperationMetadata());

        var snapshot = tracker.GetRuns();

        Assert.Equal(3, snapshot.Runs.Count);
        Assert.DoesNotContain(snapshot.Runs, run => run.OperationId == container);
        Assert.Equal("running", Assert.Single(snapshot.Runs, run => run.OperationId == running).Status);
        var parked = Assert.Single(snapshot.Runs, run => run.OperationId == waiting);
        Assert.Equal("queued", parked.Status);
        Assert.Equal("Cache File Scan", parked.BlockedByName);
        var ended = Assert.Single(snapshot.Runs, run => run.OperationId == finished);
        Assert.Equal("completed", ended.Status);
        Assert.False(ended.Retained);
        // Four rows were stamped; the container consumed none.
        Assert.Equal(4, snapshot.Revision);
    }

    [Fact]
    public void EveryStateChangeSendsOneRowAndProgressSendsNone()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var waiting = tracker.RegisterOperation(OperationType.GameDetection, "Game Detection", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        tracker.SetBlockedByName(waiting, Blocker(OperationType.CacheSizeScan, "Cache File Scan"));
        tracker.SetBlockedByName(waiting, Blocker(OperationType.CacheSizeScan, "Cache File Scan"));
        tracker.RefreshRun(waiting);
        tracker.BeginWaitingOperation(waiting, new Dictionary<string, object?>(), null, null);
        tracker.UpdateProgress(waiting, 50, "Halfway");
        tracker.UpdateMetadata(waiting, _ => { });
        tracker.RegisterOperation(OperationType.ScheduledPrefill, "Scheduled Prefill", new CancellationTokenSource(),
            new ScheduledPrefillOperationMetadata());
        var restored = Guid.NewGuid();
        Assert.True(tracker.TryRestoreOperation(restored, OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource()));
        tracker.RecordHandoff(waiting, restored);
        tracker.CancelOperation(restored);
        tracker.ForceKillOperation(restored);
        tracker.CompleteOperation(restored, success: false, canceled: true);
        tracker.CompleteOperation(waiting, success: false, error: "Disk read failed");
        tracker.UpdateKeptEnding(waiting, 2, latestRunSucceeded: false);
        Assert.True(tracker.CloseRun(waiting));

        var rows = SentRows(recorder);

        Assert.Equal(Enumerable.Range(1, 11).Select(revision => (long)revision), rows.Select(row => row.Revision));
        Assert.Equal(
            new[] { "queued", "queued", "queued", "running", "running", "canceling", "canceling", "canceled", "failed", "failed", "failed" },
            rows.Select(row => row.Status));
        Assert.Equal("Cache File Scan", rows[1].BlockedByName);
        Assert.True(rows[^1].Closed);
    }

    [Fact]
    public async Task AnUnmappedRemovalSendsItsStageKeyAtEveryStepAndEndsOnTheLastOne()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var id = tracker.RegisterOperation(
            OperationType.UnmappedFileRemoval, "Unmapped File Removal", new CancellationTokenSource());
        tracker.UpdateProgress(id, 40, "signalr.unmappedRemove.running");
        tracker.UpdateProgress(id, 100, "signalr.unmappedRemove.complete");
        tracker.CompleteOperation(id, success: true);

        var rows = await WaitForRowsAsync(recorder, 4);

        Assert.Equal(
            new[]
            {
                "signalr.unmappedRemove.running", "signalr.unmappedRemove.running",
                "signalr.unmappedRemove.complete", "signalr.unmappedRemove.complete"
            },
            rows.Select(row => row.Message));
        Assert.Equal(new[] { 0.0, 40.0, 100.0, 100.0 }, rows.Select(row => row.PercentComplete));
        Assert.Equal("completed", rows[^1].Status);
    }

    [Fact]
    public async Task RowsFromTwoThreadsLeaveInRevisionOrder()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var id = tracker.RegisterOperation(OperationType.GameDetection, "Game Detection", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        using var start = new Barrier(2);
        var names = Task.Run(() =>
        {
            start.SignalAndWait();
            for (var i = 0; i < 200; i++) tracker.SetBlockedByName(id, Blocker(OperationType.GameRemoval, $"Blocker {i}"));
        });
        var refreshes = Task.Run(() =>
        {
            start.SignalAndWait();
            for (var i = 0; i < 200; i++) tracker.RefreshRun(id);
        });
        await Task.WhenAll(names, refreshes);
        tracker.CompleteOperation(id, success: true);

        var rows = await WaitForRowsAsync(recorder, 402);

        Assert.Equal(Enumerable.Range(1, 402).Select(revision => (long)revision), rows.Select(row => row.Revision));
        Assert.Equal(tracker.GetOperation(id)!.Status.ToWireString(), rows[^1].Status);
    }

    [Fact]
    public async Task RecordingAHandoffTakesNoOperationLockAndSendsNoRow()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var waitingId = tracker.RegisterOperation(OperationType.GameDetection, "Game Detection", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        var nextId = tracker.RegisterOperation(OperationType.GameDetection, "Game Detection", new CancellationTokenSource());
        var waiting = tracker.GetOperation(waitingId)!;
        var next = tracker.GetOperation(nextId)!;
        var sent = SentRows(recorder).Count;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var holder = Task.Factory.StartNew(() =>
        {
            lock (waiting)
            lock (next)
            {
                held.SetResult();
                release.Wait();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await held.Task;

        try
        {
            // A version that locked either operation would block for as long as the holder keeps it.
            await Task.Run(() => tracker.RecordHandoff(waitingId, nextId)).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.Set();
            await holder;
        }

        Assert.Same(next, tracker.GetOperation(waitingId, followHandoff: true));
        Assert.Equal(sent, SentRows(recorder).Count);
    }

    [Fact]
    public async Task AFailureStaysListedAfterTheReapDelayAndASuccessDoesNot()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var failed = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var succeeded = tracker.RegisterOperation(OperationType.LogProcessing, "Log Processing", new CancellationTokenSource());
        tracker.CompleteOperation(failed, success: false, error: "Disk read failed");
        tracker.CompleteOperation(succeeded, success: true);

        var failedRow = SentRows(recorder).Last(row => row.OperationId == failed);
        Assert.True(failedRow.Retained);
        Assert.Equal("Disk read failed", failedRow.Error);
        Assert.False(SentRows(recorder).Last(row => row.OperationId == succeeded).Retained);

        // The tracker reaps an ordinary ending ten seconds after it completes.
        await Task.Delay(TimeSpan.FromSeconds(11));

        var runs = tracker.GetRuns().Runs;
        var kept = Assert.Single(runs, run => run.OperationId == failed);
        Assert.True(kept.Retained);
        Assert.False(kept.Closed);
        Assert.DoesNotContain(runs, run => run.OperationId == succeeded);
    }

    // Only red and amber endings stay until closed; a canceled card leaves on its own like a
    // success.
    [Fact]
    public void SkippedCardsAreKeptAndCanceledRunsAreNot()
    {
        var tracker = CreateTracker();
        var card = Ended(tracker, OperationType.EvictionScan, new RunNotice(NotificationMode.All, RunTrigger.Scheduled), canceled: true);
        var background = Ended(tracker, OperationType.EvictionScan, new RunNotice(NotificationMode.Silent, RunTrigger.Scheduled), canceled: true);
        var skippedCard = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        tracker.CompleteOperation(skippedCard, success: true, skipped: true);

        Assert.False(Run(tracker, card).Retained);
        Assert.False(Run(tracker, background).Retained);
        Assert.True(Run(tracker, skippedCard).Retained);
    }

    [Fact]
    public void PhasesAndTypesWithoutACardAreNotKept()
    {
        var tracker = CreateTracker();
        var parent = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var phase = tracker.RegisterOperation(OperationType.GameDetection, "Game Detection", new CancellationTokenSource(),
            parentOperationId: parent);
        tracker.CompleteOperation(phase, success: false, error: "Detection failed");
        var statusCheck = Ended(tracker, OperationType.StatusCheck, null, canceled: false);

        Assert.False(Run(tracker, phase).Retained);
        Assert.False(Run(tracker, statusCheck).Retained);
        Assert.False(UnifiedOperationTracker.KeepsUntilClosed(tracker.GetOperation(phase)!));
    }

    [Fact]
    public void ARestoredPlatformPrefillRunOwnsItsCardUnderItsContainer()
    {
        var tracker = CreateTracker();
        var container = tracker.RegisterOperation(OperationType.ScheduledPrefill, "Scheduled Prefill", new CancellationTokenSource(),
            new ScheduledPrefillOperationMetadata());
        var scheduleId = Guid.NewGuid();
        var platform = Guid.NewGuid();
        Assert.True(tracker.TryRestoreOperation(platform, OperationType.ScheduledPrefill, "Scheduled Prefill - Steam - Nightly",
            new CancellationTokenSource(), new ScheduledPrefillServiceRunState(PrefillPlatform.Steam, scheduleId, "Nightly", new RunNotice(NotificationMode.All, RunTrigger.Manual)),
            parentOperationId: container));
        tracker.CompleteOperation(platform, success: false, error: "Login expired");

        var row = Run(tracker, platform);
        Assert.True(row.Retained);
        Assert.Equal(scheduleId, row.ScheduleId);
        Assert.Equal(PrefillPlatform.Steam, row.ServiceId);
    }

    [Fact]
    public void ASuccessWithAWarningIsKeptAndCarriesTheRawText()
    {
        var tracker = CreateTracker();
        var scan = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            new Dictionary<string, object?>());
        var plain = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            new Dictionary<string, object?>());
        var context = new Dictionary<string, object?> { ["detectionError"] = "signalr.gameDetect.error.fatal" };
        tracker.UpdateProgress(scan, 90, "signalr.evictionScan.detectingGames", operation =>
        {
            if (operation.Metadata is Dictionary<string, object?> values) values["context"] = context;
        });
        tracker.SetWarning(scan, new RunWarning(
            "signalr.gameDetect.error.fatal",
            new Dictionary<string, object?> { ["errorDetail"] = "signalr.gameDetect.error.fatal" }));

        Assert.Equal("signalr.gameDetect.error.fatal", Assert.Single(Run(tracker, scan).Warnings).Context["errorDetail"]);
        Assert.Empty(Run(tracker, plain).Warnings);
        Assert.Same(context, UnifiedOperationTracker.ReadContext(tracker.GetOperation(scan)!.Metadata));

        tracker.CompleteOperation(scan, success: true);
        tracker.CompleteOperation(plain, success: true);

        var ended = Run(tracker, scan);
        Assert.Equal("completed", ended.Status);
        Assert.Equal("signalr.gameDetect.error.fatal", Assert.Single(ended.Warnings).Context["errorDetail"]);
        Assert.True(ended.Retained);
        Assert.False(Run(tracker, plain).Retained);
    }

    [Fact]
    public void AScanWhoseDetectionEndedOnItsOwnKeyWarnsWithThatKey()
    {
        var tracker = CreateTracker();
        var scan = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            new Dictionary<string, object?>());
        var context = new Dictionary<string, object?> { ["detectionStageKey"] = "signalr.gameDetect.error.timedOut" };
        tracker.UpdateProgress(scan, 90, "signalr.evictionScan.detectingGames", operation =>
        {
            if (operation.Metadata is Dictionary<string, object?> values) values["context"] = context;
        });
        tracker.SetWarning(scan, new RunWarning("signalr.gameDetect.error.timedOut", new Dictionary<string, object?>()));
        tracker.CompleteOperation(scan, success: true);

        var warning = Assert.Single(Run(tracker, scan).Warnings);
        Assert.Equal("signalr.gameDetect.error.timedOut", warning.StageKey);
        Assert.Empty(warning.Context);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASetWarningKeepsAnEndedRunAndReplacesOneWithTheSameKey(bool canceled)
    {
        var tracker = CreateTracker();
        var id = tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear", new CancellationTokenSource());
        tracker.SetWarning(id, new RunWarning(
            "common.notifications.warnings.cacheFilesKept",
            new Dictionary<string, object?> { ["fileCount"] = 1, ["path"] = "/cache/aa/bb/first" }));
        tracker.SetWarning(id, new RunWarning(
            "common.notifications.warnings.cacheFilesKept",
            new Dictionary<string, object?> { ["fileCount"] = 2, ["path"] = "/cache/aa/bb/first" }));

        tracker.CompleteOperation(id, success: !canceled, canceled: canceled);

        var ended = Run(tracker, id);
        Assert.Equal(canceled ? "canceled" : "completed", ended.Status);
        var warning = Assert.Single(ended.Warnings);
        Assert.Equal("common.notifications.warnings.cacheFilesKept", warning.StageKey);
        Assert.Equal(2, warning.Context["fileCount"]);
        Assert.True(ended.Retained);
    }

    [Fact]
    public Task XPressedThenARealFailureEndsFailedAsync()
    {
        var tracker = CreateTracker();
        var id = tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear", new CancellationTokenSource());

        tracker.CancelOperation(id);
        tracker.CompleteOperation(id, success: false, error: "Disk full");

        var ended = Run(tracker, id);
        Assert.Equal("failed", ended.Status);
        Assert.Equal("Disk full", ended.Error);
        return Task.CompletedTask;
    }

    [Fact]
    public void AWarningAddedAfterTheRunEndedIsNotReaped()
    {
        var tracker = CreateTracker();
        var id = tracker.RegisterOperation(OperationType.GameRemoval, "Game Removal", new CancellationTokenSource());
        tracker.CompleteOperation(id, success: true);
        Assert.False(Run(tracker, id).Retained);

        // A repair that ran after the run ended found a datasource it had to leave out.
        tracker.SetWarning(id, new RunWarning(
            "common.notifications.warnings.datasourcesNotRepaired",
            new Dictionary<string, object?> { ["datasources"] = "alpha" }));
        typeof(UnifiedOperationTracker)
            .GetMethod("ReapOperation", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(tracker, [id]);

        Assert.NotNull(tracker.GetOperation(id));
        Assert.True(Run(tracker, id).Retained);
        Assert.True(tracker.CloseRun(id));
        Assert.Null(tracker.GetOperation(id));
    }

    [Fact]
    public void TheSilentEvictionCleanupShowsNothingUnlessItFails()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var failed = tracker.RegisterOperation(OperationType.EvictionRemoval, "Remove Evicted", new CancellationTokenSource(),
            new EvictionRemovalMetadata(), notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled));
        tracker.UpdateProgress(failed, 40, "Removing");
        tracker.CompleteOperation(failed, success: false, error: "Disk read failed");
        var succeeded = tracker.RegisterOperation(OperationType.EvictionRemoval, "Remove Evicted", new CancellationTokenSource(),
            new EvictionRemovalMetadata(), notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled));
        tracker.CompleteOperation(succeeded, success: true);
        var manual = tracker.RegisterOperation(OperationType.EvictionRemoval, "Remove Evicted", new CancellationTokenSource(),
            new EvictionRemovalMetadata());

        var rows = SentRows(recorder);
        Assert.All(rows.Where(row => row.OperationId != manual), row => Assert.Equal(RunVisibility.Hidden, row.Visibility));
        Assert.True(rows.Last(row => row.OperationId == failed).Retained);
        Assert.False(rows.Last(row => row.OperationId == succeeded).Retained);
        Assert.Equal(RunVisibility.Card, Run(tracker, manual).Visibility);
    }

    [Fact]
    public void ASucceededLiveIngestPassSendsAndListsNoRow()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        Guid Pass(bool liveIngest) => tracker.RegisterOperation(
            OperationType.LogProcessing,
            "Log Processing",
            new CancellationTokenSource(),
            notice: liveIngest ? new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled) : null,
            liveIngest: liveIngest);

        var interactive = Pass(liveIngest: false);
        tracker.UpdateProgress(interactive, 50, "signalr.logProcessing.progress");
        tracker.CompleteOperation(interactive, success: true);
        Assert.Equal(2, SentRows(recorder).Count(row => row.OperationId == interactive));

        var succeeded = Pass(liveIngest: true);
        tracker.UpdateProgress(succeeded, 50, "signalr.logProcessing.progress");
        tracker.CompleteOperation(succeeded, success: true);
        Assert.DoesNotContain(SentRows(recorder), row => row.OperationId == succeeded);
        Assert.DoesNotContain(tracker.GetRuns().Runs, row => row.OperationId == succeeded);

        var failed = Pass(liveIngest: true);
        tracker.UpdateProgress(failed, 50, "signalr.logProcessing.progress");
        tracker.CompleteOperation(failed, success: false, error: "Log processing failed with exit code 1");
        Assert.True(Assert.Single(SentRows(recorder), row => row.OperationId == failed).Retained);
    }

    [Fact]
    public void ARestoredLiveIngestPassUsesTheExistingLiveRowRules()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var operationId = Guid.NewGuid();

        Assert.True(tracker.TryRestoreOperation(
            operationId,
            OperationType.LogProcessing,
            "Log Processing",
            new CancellationTokenSource(),
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled),
            ownerCompletes: true,
            liveIngest: true));

        var operation = Assert.IsType<OperationInfo>(tracker.GetOperation(operationId));
        Assert.True(operation.LiveIngest);
        Assert.Empty(SentRows(recorder));

        tracker.CompleteOperation(operationId, false, error: "restored failure");
        var row = Assert.Single(SentRows(recorder));
        Assert.True(row.LiveIngest);
        Assert.True(row.Retained);
        Assert.Equal(RunVisibility.Hidden, row.Visibility);
    }

    [Fact]
    public void LiveLogIngestRowsAreHiddenAndOnlyItsNewestFailureIsKept()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        // A live ingest pass swaps in its terminal numbers as it completes, the way the log
        // processor does; the swap must not change how the ended pass is drawn.
        Guid Pass() => tracker.RegisterOperation(OperationType.LogProcessing, "Log Processing", new CancellationTokenSource(),
            new Dictionary<string, object?>(), notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled), liveIngest: true);
        void End(Guid id, bool success) => tracker.CompleteOperation(id, success, success ? null : "Log processing failed with exit code 1",
            onCompleting: operation => operation.Metadata = new object());

        var succeeded = Pass();
        tracker.UpdateProgress(succeeded, 50, "signalr.logProcessing.progress");
        End(succeeded, success: true);
        var first = Pass();
        End(first, success: false);
        // Hidden log processing that is not live ingest keeps its own failure card.
        var hidden = tracker.RegisterOperation(OperationType.LogProcessing, "Log Processing", new CancellationTokenSource(),
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual));
        End(hidden, success: false);
        var second = Pass();
        End(second, success: false);
        var interactive = tracker.RegisterOperation(OperationType.LogProcessing, "Log Processing", new CancellationTokenSource());

        var live = SentRows(recorder).Where(row => row.OperationId == succeeded || row.OperationId == first || row.OperationId == second).ToList();
        Assert.All(live, row =>
        {
            Assert.Equal(RunVisibility.Hidden, row.Visibility);
            Assert.True(row.LiveIngest);
        });
        Assert.Contains(live, row => row.OperationId == first && row.Closed);
        Assert.Null(tracker.GetOperation(first));
        Assert.Equal(second, Assert.Single(tracker.GetRuns().Runs, run => run.Retained && run.LiveIngest).OperationId);
        var notLive = Run(tracker, hidden);
        Assert.True(notLive.Retained);
        Assert.False(notLive.LiveIngest);
        Assert.Equal(RunVisibility.Card, Run(tracker, interactive).Visibility);
    }

    // The prefill sign-in has a card of its own, drawn only by the browser that started it.
    [Fact]
    public void APrefillSignInRowNamesItsPlatformAndOwnerAndItsFailureIsKept()
    {
        var tracker = CreateTracker();
        var owner = Guid.NewGuid();
        var id = tracker.RegisterOperation(OperationType.PrefillLogin, "Steam sign-in", new CancellationTokenSource(),
            PrefillPlatform.Steam, notice: new RunNotice(NotificationMode.All, RunTrigger.Manual), ownerSessionId: owner);

        var row = Run(tracker, id);
        Assert.Equal(PrefillPlatform.Steam, row.ServiceId);
        Assert.Equal(owner, row.OwnerSessionId);
        Assert.Equal(RunVisibility.Card, row.Visibility);

        tracker.CompleteOperation(id, success: false, error: "Login expired");
        Assert.True(Run(tracker, id).Retained);
    }

    [Fact]
    public void ClosingAKeptEndingSendsOneClosedRowAndRemovesIt()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var failed = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var live = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        tracker.CompleteOperation(failed, success: false, error: "Disk read failed");
        var before = SentRows(recorder).Count;

        Assert.True(tracker.CloseRun(failed));

        var closed = Assert.Single(SentRows(recorder).Skip(before));
        Assert.Equal(failed, closed.OperationId);
        Assert.True(closed.Closed);
        Assert.True(closed.Retained);
        Assert.DoesNotContain(tracker.GetRuns().Runs, run => run.OperationId == failed);
        Assert.Null(tracker.GetOperation(failed));
        Assert.False(tracker.CloseRun(failed));
        Assert.False(tracker.CloseRun(live));
        Assert.Equal(before + 1, SentRows(recorder).Count);
    }

    [Fact]
    public async Task TheCloseEndpointAnswersNoContentThenNotFound()
    {
        var tracker = CreateTracker();
        var controller = new OperationsController(
            tracker,
            new OperationCancellationService(tracker, new ProcessManager(NullLogger<ProcessManager>.Instance),
                OperationConflictTestServices.Owner, NullLogger<OperationCancellationService>.Instance),
            OperationConflictTestServices.Owner);
        var failed =tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        tracker.CompleteOperation(failed, success: false, error: "Disk read failed");

        Assert.IsType<NoContentResult>(await controller.CloseRun(failed));
        Assert.IsType<NotFoundObjectResult>(await controller.CloseRun(failed));
    }

    [Fact]
    public async Task RepairingOperationIsNotReapedUntilRepairEndsAsync()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var cleared = tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear", new CancellationTokenSource());
        // A kept failure closed while its repair runs has no reaper left from completion, so only
        // the one EndRepair schedules can remove it.
        var closed = tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear", new CancellationTokenSource());
        tracker.BeginRepair(cleared);
        tracker.BeginRepair(closed);
        tracker.CompleteOperation(cleared, success: true);
        tracker.CompleteOperation(closed, success: false, error: "Disk read failed");

        var repairing = await WaitForRowAsync(recorder, row => row.OperationId == cleared && row.Status == "completed");
        Assert.True(repairing.Repairing);
        Assert.True(tracker.CloseRun(closed));
        OperationWaitingBlockerTests.Reap(tracker, cleared);
        Assert.True(Run(tracker, cleared).Repairing);
        Assert.True(Run(tracker, closed).Repairing);

        tracker.EndRepair(cleared, null);
        tracker.EndRepair(closed, null);
        var ended = await WaitForRowAsync(recorder, row => row.OperationId == cleared && !row.Repairing);
        Assert.Null(ended.RepairError);
        Assert.False(ended.Retained);
        Assert.NotNull(tracker.GetOperation(cleared));
        Assert.NotNull(tracker.GetOperation(closed));

        // A bounded wait for the reapers, which fire about ten seconds after the repairs end.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while ((tracker.GetOperation(cleared) is not null || tracker.GetOperation(closed) is not null)
            && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }
        Assert.Null(tracker.GetOperation(cleared));
        Assert.Null(tracker.GetOperation(closed));
    }

    [Fact]
    public async Task RepairFailedRunIsKeptUntilClosedAsync()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var id = tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear", new CancellationTokenSource());
        tracker.BeginRepair(id);
        tracker.CompleteOperation(id, success: true);

        tracker.EndRepair(id, "Repair failed: disk gone");
        var failed = await WaitForRowAsync(recorder, row => row.OperationId == id && row.RepairError is not null);
        Assert.False(failed.Repairing);
        Assert.True(failed.Retained);
        OperationWaitingBlockerTests.Reap(tracker, id);
        Assert.Equal("Repair failed: disk gone", Run(tracker, id).RepairError);

        tracker.BeginRepair(id);
        var retried = await WaitForRowAsync(recorder, row => row.OperationId == id && row.Revision > failed.Revision);
        Assert.True(retried.Repairing);
        Assert.Null(retried.RepairError);
        tracker.EndRepair(id, "Repair failed: disk gone");
        await WaitForRowAsync(recorder, row => row.OperationId == id && row.Revision > retried.Revision);
        OperationWaitingBlockerTests.Reap(tracker, id);
        Assert.True(Run(tracker, id).Retained);

        Assert.True(tracker.CloseRun(id));
        await WaitForRowAsync(recorder, row => row.OperationId == id && row.Closed);
        Assert.Null(tracker.GetOperation(id));
    }

    [Fact]
    public async Task RepairFailedPhaseChildIsKeptAndClosableAsync()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var parent = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var phase = tracker.RegisterOperation(OperationType.GameDetection, "Game Detection", new CancellationTokenSource(),
            parentOperationId: parent, notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual));
        tracker.BeginRepair(phase);
        tracker.CompleteOperation(phase, success: true);
        Assert.False(tracker.CloseRun(phase));

        tracker.EndRepair(phase, "Repair failed: disk gone");
        var row = await WaitForRowAsync(recorder, sent => sent.OperationId == phase && sent.RepairError is not null);
        Assert.True(row.Retained);
        OperationWaitingBlockerTests.Reap(tracker, phase);
        Assert.NotNull(tracker.GetOperation(phase));

        Assert.True(tracker.CloseRun(phase));
        await WaitForRowAsync(recorder, sent => sent.OperationId == phase && sent.Closed);
        Assert.Null(tracker.GetOperation(phase));
    }

    [Fact]
    public void RunRowsCarryTheRepairFieldsOnRestAndSignalR()
    {
        var tracker = CreateTracker();
        var plain = tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear", new CancellationTokenSource());
        var full = tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear", new CancellationTokenSource(),
            new CacheClearingRepair { FullRepair = true });
        tracker.BeginRepair(full);
        // Program.cs: REST drops nulls, SignalR only sets camelCase.
        var rest = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        var signalR = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        var plainSignalR = JsonSerializer.Serialize(Run(tracker, plain), signalR);
        Assert.Contains("\"repairing\":false", plainSignalR);
        Assert.Contains("\"repairError\":null", plainSignalR);
        Assert.Contains("\"fullRepair\":false", plainSignalR);
        var plainRest = JsonSerializer.Serialize(Run(tracker, plain), rest);
        Assert.Contains("\"repairing\":false", plainRest);
        Assert.DoesNotContain("repairError", plainRest);
        var fullRest = JsonSerializer.Serialize(Run(tracker, full), rest);
        Assert.Contains("\"repairing\":true", fullRest);
        Assert.Contains("\"fullRepair\":true", fullRest);

        tracker.CompleteOperation(full, success: true);
        tracker.EndRepair(full, "disk gone");
        Assert.Contains("\"repairError\":\"disk gone\"", JsonSerializer.Serialize(Run(tracker, full), rest));
        Assert.Contains("\"repairError\":\"disk gone\"", JsonSerializer.Serialize(Run(tracker, full), signalR));
    }

    [Fact]
    public void KeptEndingsCarryTheirScheduleAndTakeTheFailureStreak()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var scheduleId = Guid.NewGuid();
        var prefill = tracker.RegisterOperation(OperationType.ScheduledPrefill, "Scheduled Prefill - Epic - Nightly", new CancellationTokenSource(),
            new ScheduledPrefillServiceRunState(PrefillPlatform.Epic, scheduleId, "Nightly", new RunNotice(NotificationMode.All, RunTrigger.Manual)));
        var scan = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var live = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        Assert.All(SentRows(recorder).Where(row => row.OperationId == prefill), row =>
        {
            Assert.Equal(scheduleId, row.ScheduleId);
            Assert.Equal(PrefillPlatform.Epic, row.ServiceId);
        });
        tracker.CompleteOperation(prefill, success: false, error: "Login expired");
        tracker.CompleteOperation(scan, success: false, error: "Disk read failed");

        var first = SentRows(recorder).Last(row => row.OperationId == prefill);
        Assert.Equal(0, first.ConsecutiveFailures);
        var kept = Run(tracker, prefill);
        Assert.True(kept.Retained);
        Assert.False(kept.Closed);
        Assert.Equal("scheduledPrefill", kept.OperationType);
        Assert.Equal(scheduleId, kept.ScheduleId);
        Assert.Null(Run(tracker, scan).ScheduleId);
        Assert.Null(Run(tracker, scan).ServiceId);

        var before = SentRows(recorder).Count;
        tracker.UpdateKeptEnding(prefill, 3, latestRunSucceeded: true);
        var updated = Assert.Single(SentRows(recorder).Skip(before));
        Assert.Equal(3, updated.ConsecutiveFailures);
        Assert.True(updated.LatestRunSucceeded);

        tracker.UpdateKeptEnding(live, 3, latestRunSucceeded: true);
        tracker.CloseRun(scan);
        var afterClose = SentRows(recorder).Count;
        tracker.UpdateKeptEnding(scan, 3, latestRunSucceeded: true);
        Assert.Equal(afterClose, SentRows(recorder).Count);
        Assert.Equal(before + 2, afterClose);
    }

    [Fact]
    public void TheFirstTerminalRowStampsTheCompletionOrderAndLaterRowsKeepIt()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var id = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        tracker.UpdateKeptEnding(id, 1, latestRunSucceeded: false);
        tracker.CompleteOperation(id, success: false, error: "Disk read failed");
        tracker.UpdateKeptEnding(id, 2, latestRunSucceeded: false);
        tracker.CloseRun(id);

        var rows = SentRows(recorder);
        Assert.Null(rows[0].CompletedRevision);
        var terminal = rows[1];
        Assert.Equal("failed", terminal.Status);
        Assert.Equal(terminal.Revision, terminal.CompletedRevision);
        Assert.All(rows.Skip(2), row => Assert.Equal(terminal.Revision, row.CompletedRevision));
        Assert.Equal(4, rows.Count);
    }

    [Fact]
    public async Task ASnapshotNeverListsARunWithoutARevision()
    {
        var tracker = CreateTracker();
        using var done = new CancellationTokenSource();
        var registrations = Task.Run(() =>
        {
            for (var i = 0; i < 500; i++)
            {
                tracker.RegisterOperation(OperationType.LogProcessing, "Log Processing", new CancellationTokenSource());
            }
            done.Cancel();
        });

        while (!done.IsCancellationRequested)
        {
            Assert.All(tracker.GetRuns().Runs, run => Assert.True(run.Revision >= 1));
        }
        await registrations;
        Assert.All(tracker.GetRuns().Runs, run => Assert.True(run.Revision >= 1));
    }

    [Theory]
    [InlineData(NotificationMode.Manual)]
    [InlineData(NotificationMode.Silent)]
    public void AWaitingCardHandedToABackgroundRunRaisesItBeforeTheWaitingRowEnds(NotificationMode successorMode)
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var waitingNotice = new RunNotice(successorMode == NotificationMode.Manual ? NotificationMode.Manual : NotificationMode.All, RunTrigger.Manual);
        var successorNotice = new RunNotice(successorMode, RunTrigger.Scheduled);
        var waiting = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued, notice: waitingNotice);
        var successor = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(), notice: successorNotice);
        Assert.Equal(RunVisibility.Background, Run(tracker, successor).Visibility);
        var before = SentRows(recorder).Count;

        tracker.RecordHandoff(waiting, successor);
        tracker.CompleteOperation(waiting, success: true);

        var sent = SentRows(recorder).Skip(before).ToList();
        Assert.Equal(2, sent.Count);
        Assert.Equal(successor, sent[0].OperationId);
        Assert.Equal(RunVisibility.Card, sent[0].Visibility);
        Assert.Equal(waiting, sent[1].OperationId);
        Assert.Equal(successor, sent[1].NextOperationId);
        Assert.Equal(RunVisibility.Card, Run(tracker, successor).Visibility);
        Assert.Equal(RunTrigger.Scheduled, successorNotice.Trigger);

        tracker.CompleteOperation(successor, success: true, skipped: true);
        Assert.True(Run(tracker, successor).Retained);
    }

    [Fact]
    public void AnEndedSuccessorIsNotRaisedByALaterHandoff()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var waiting = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued, notice: new RunNotice(NotificationMode.All, RunTrigger.Manual));
        var successor = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            notice: new RunNotice(NotificationMode.Silent, RunTrigger.Scheduled));
        tracker.CompleteOperation(successor, success: false, canceled: true);
        var before = SentRows(recorder).Count;

        tracker.RecordHandoff(waiting, successor);
        tracker.CompleteOperation(waiting, success: true);

        var sent = SentRows(recorder).Skip(before).ToList();
        Assert.Equal(waiting, Assert.Single(sent).OperationId);
        var ended = Run(tracker, successor);
        Assert.Equal(RunVisibility.Background, ended.Visibility);
        Assert.False(ended.Retained);
    }

    [Fact]
    public void AnEndedRunKeepsWhatItLookedLikeWhenItEnded()
    {
        var tracker = CreateTracker();
        var notice = new RunNotice(NotificationMode.Manual, RunTrigger.Scheduled);
        var waiting = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued, notice: notice);
        tracker.CompleteOperation(waiting, success: false, canceled: true);

        // The duplicate-request path raises a waiting notice's trigger without the operation lock.
        notice.Trigger = RunTrigger.Manual;

        var row = Run(tracker, waiting);
        Assert.Equal(RunVisibility.Background, row.Visibility);
        Assert.False(row.Retained);
        Assert.False(UnifiedOperationTracker.KeepsUntilClosed(tracker.GetOperation(waiting)!));

        var handedOn = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        var next = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        tracker.RecordHandoff(handedOn, next);
        tracker.CompleteOperation(handedOn, success: true);
        tracker.CompleteOperation(next, success: false, error: "Disk read failed");
        Assert.True(tracker.CloseRun(next));

        // Reaping the successor removed the handoff link; the waiting row still names it.
        Assert.Same(tracker.GetOperation(handedOn), tracker.GetOperation(handedOn, followHandoff: true));
        Assert.Equal(next, Run(tracker, handedOn).NextOperationId);
    }

    [Fact]
    public async Task APromotedRunNamesTheWaitingRunOnItsFirstRow()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var queue = CreateQueue(tracker);
        var blocker = tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());
        var started = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingRun = await queue.EnqueueAsync(OperationType.GameDetection, ConflictScope.Bulk(), "Game Detection", async () =>
        {
            await Task.Yield();
            var id = tracker.RegisterOperation(OperationType.GameDetection, "Game Detection", new CancellationTokenSource());
            started.TrySetResult(id);
            return id;
        }, new GameDetectionRequestKey(DetectionScanType.Full));
        Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);

        tracker.CompleteOperation(blocker, success: true);
        var promoted = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(waitingRun.OperationId, SentRows(recorder).First(row => row.OperationId == promoted).PreviousOperationId);
    }

    [Fact]
    public void AHeldScheduleRunNamesTheWaitingRunOnItsFirstRow()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var notice = new RunNotice(NotificationMode.All, RunTrigger.Scheduled);
        var waiting = tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued, notice: notice);
        notice.Attach(tracker, waiting);

        var run = tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource(),
            notice: notice);

        Assert.Equal(waiting, SentRows(recorder).First(row => row.OperationId == run).PreviousOperationId);
    }

    [Fact]
    public async Task PromotionOntoARunningDuplicateNamesItOnTheWaitingRowsEnding()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var queue = CreateQueue(tracker);
        var gate = Assert.IsType<SemaphoreSlim>(typeof(OperationWaitlistService)
            .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(queue));
        var blocker = tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());
        var waitingRun = await queue.EnqueueAsync(OperationType.EvictionScan, ConflictScope.Bulk(), "Eviction Scan",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain);
        Guid duplicate;
        int duplicateRow;
        await gate.WaitAsync();
        try
        {
            tracker.CompleteOperation(blocker, success: true);
            duplicate = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
            duplicateRow = SentRows(recorder).Count;
        }
        finally { gate.Release(); }

        var ending = await WaitForRowAsync(recorder, row => row.OperationId == waitingRun.OperationId && row.Status == "completed");

        Assert.Equal(duplicate, ending.NextOperationId);
        var between = SentRows(recorder).Skip(duplicateRow).TakeWhile(row => row.Revision < ending.Revision);
        Assert.All(between, row => Assert.Equal(duplicate, row.OperationId));
    }

    [Fact]
    public void AttachingAHeldRunToRunningWorkNamesItOnTheWaitingRowsEnding()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var notice = new RunNotice(NotificationMode.All, RunTrigger.Scheduled);
        var waiting = tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued, notice: notice);
        notice.Attach(tracker, waiting);
        var running =tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());
        var before = SentRows(recorder).Count;

        notice.Attach(tracker, running);

        var ending = Assert.Single(SentRows(recorder).Skip(before));
        Assert.Equal(waiting, ending.OperationId);
        Assert.Equal("completed", ending.Status);
        Assert.Equal(running, ending.NextOperationId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancelDuringPromotionLeavesTheEndingToThePromotion(bool startsDuplicate)
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var queue = CreateQueue(tracker);
        var blocker = tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingRun = await queue.EnqueueAsync(OperationType.GameDetection, ConflictScope.Bulk(), "Game Detection", async () =>
        {
            entered.TrySetResult();
            return await release.Task;
        }, new GameDetectionRequestKey(DetectionScanType.Full));
        tracker.CompleteOperation(blocker, success: true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(OperationCancelResult.Requested, tracker.CancelOperation(waitingRun.OperationId));
        // The cancel callback runs on the thread pool; before the fix it ended the waiting run here.
        await Task.Delay(300);
        Assert.False(tracker.GetOperation(waitingRun.OperationId)!.Status.IsTerminal());

        var duplicate = tracker.RegisterOperation(OperationType.GameDetection, "Game Detection", new CancellationTokenSource());
        release.SetResult(startsDuplicate ? duplicate : null);
        await queue.EnqueueAsync(OperationType.LogProcessing, ConflictScope.Bulk(), "Promotion barrier",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain);

        var ending = SentRows(recorder).Last(row => row.OperationId == waitingRun.OperationId);
        if (startsDuplicate)
        {
            Assert.Equal("completed", ending.Status);
            Assert.Equal(duplicate, ending.NextOperationId);
            Assert.Equal(OperationStatus.Canceling, tracker.GetOperation(duplicate)!.Status);
        }
        else
        {
            Assert.Equal("canceled", ending.Status);
            Assert.Null(ending.NextOperationId);
            Assert.Equal(OperationStatus.Running, tracker.GetOperation(duplicate)!.Status);
        }
    }

    // A row and its revision describe one state only when the row is stamped under its operation's
    // lock, so every send in the tracker sits inside a lock on the operation it sends.
    [Fact]
    public void EveryPublishInTheTrackerRunsUnderALockOnTheSameOperation()
    {
        var path = Path.Combine(EndpointAuthorizationHost.FindRepositoryRoot(),
            "Api", "LancacheManager", "Core", "Services", "Operations", "UnifiedOperationTracker.cs");

        Assert.Empty(PublishesOutsideTheirLock(File.ReadAllText(path)));
    }

    // Walks outward from each call through every enclosing brace block; the nearest one may be an
    // if inside the lock.
    private static List<string> PublishesOutsideTheirLock(string source)
    {
        var unlocked = new List<string>();
        foreach (Match call in Regex.Matches(source, @"(?<![\w.])Publish\((\w+)\);"))
        {
            var target = call.Groups[1].Value;
            var locked = false;
            var depth = 0;
            for (var i = call.Index - 1; i >= 0 && !locked; i--)
            {
                if (source[i] == '}')
                {
                    depth++;
                }
                else if (source[i] == '{' && depth-- == 0)
                {
                    depth = 0;
                    var header = Regex.Match(source[..i], @"lock\s*\(\s*(\w+)\s*\)\s*$", RegexOptions.RightToLeft);
                    locked = header.Success && header.Groups[1].Value == target;
                }
            }

            if (!locked) unlocked.Add($"line {source[..call.Index].Count(c => c == '\n') + 1}: {call.Value}");
        }

        return unlocked;
    }

    [Fact]
    public void RunRow_CarriesItsScheduleKey()
    {
        var tracker = CreateTracker();
        var eviction = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var removal = tracker.RegisterOperation(OperationType.GameRemoval, "Remove Game", new CancellationTokenSource());
        var incremental = tracker.RegisterOperation(OperationType.CorruptionDetection, "Corruption Scan",
            new CancellationTokenSource(), scanMode: StructuralScanMode.Incremental);
        var repeatedMiss = tracker.RegisterOperation(OperationType.CorruptionDetection, "Corruption Scan",
            new CancellationTokenSource());
        // A game detection sends its scan type in the same wire field, with the same strings.
        var fullDetection = tracker.RegisterOperation(OperationType.GameDetection, "Game Detection",
            new CancellationTokenSource(), detectionScanType: DetectionScanType.Full);
        // The SignalR options keep nulls, so a null field is on the wire as null rather than left out.
        var signalR = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        Assert.Contains("\"scheduleKey\":\"cacheReconciliation\"", JsonSerializer.Serialize(Run(tracker, eviction), signalR));
        Assert.Contains("\"scheduleKey\":null", JsonSerializer.Serialize(Run(tracker, removal), signalR));
        Assert.Contains("\"scanMode\":\"incremental\"", JsonSerializer.Serialize(Run(tracker, incremental), signalR));
        Assert.Contains("\"scanMode\":null", JsonSerializer.Serialize(Run(tracker, repeatedMiss), signalR));
        Assert.Contains("\"scanMode\":\"full\"", JsonSerializer.Serialize(Run(tracker, fullDetection), signalR));
        Assert.Equal("Eviction Scan", Run(tracker, eviction).Name);
    }

    [Fact]
    public void AJoinedCardsCancel_AnswersAlreadyFinished()
    {
        var tracker = CreateTracker();
        var kept = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var card = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);

        Assert.True(tracker.TryCloseInto(card, kept));

        Assert.Equal(OperationCancelResult.AlreadyFinished, tracker.CancelOperation(card));
        Assert.True(tracker.ForceKillOperation(card));
        Assert.Equal(card, tracker.GetOperation(card, followHandoff: true)!.Id);
        var joined = tracker.GetOperation(card)!;
        Assert.Equal(OperationStatus.Completed, joined.Status);
        Assert.Equal(kept, joined.NextOperationId);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(kept)!.Status);
        Assert.False(tracker.GetOperation(kept)!.Canceled);

        // A handoff, unlike a join, carries the cancel on to the run it names.
        var handedKept = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var handedCard = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        tracker.RecordHandoff(handedCard, handedKept);
        tracker.CompleteOperation(handedCard, success: true);
        tracker.CancelOperation(handedCard);
        Assert.True(tracker.GetOperation(handedKept)!.Canceled);
    }

    [Fact]
    public void ACancelBeforeTheJoin_RefusesIt()
    {
        var tracker = CreateTracker();
        var kept = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var card = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);

        Assert.Equal(OperationCancelResult.Requested, tracker.CancelOperation(card));

        Assert.False(tracker.TryCloseInto(card, kept));
        Assert.Equal(card, tracker.GetOperation(card, followHandoff: true)!.Id);
        Assert.NotEqual(OperationStatus.Completed, tracker.GetOperation(card)!.Status);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(kept)!.Status);
    }

    [Fact]
    public void AJoinOntoARunBeingCanceled_IsRefused()
    {
        var tracker = CreateTracker();
        var kept = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var card = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        tracker.CancelOperation(kept);

        Assert.False(tracker.TryCloseInto(card, kept));
        Assert.Equal(card, tracker.GetOperation(card, followHandoff: true)!.Id);
        Assert.Equal(OperationStatus.Queued, tracker.GetOperation(card)!.Status);
    }

    [Fact]
    public void AJoinedCard_KeepsItsOwnReapedEnding()
    {
        var tracker = CreateTracker();
        var kept = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var card = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        Assert.True(tracker.TryCloseInto(card, kept));
        OperationWaitingBlockerTests.Reap(tracker, card);

        tracker.CompleteOperation(kept, success: false, error: "Disk read failed");
        tracker.CloseRun(kept);
        OperationWaitingBlockerTests.Reap(tracker, kept);

        Assert.Null(tracker.GetOperation(kept));
        Assert.Equal(OperationStatus.Completed, tracker.GetReapedStatus(card));
    }

    // The run the card joined fails and is reaped first; the card still answers its own ending.
    [Fact]
    public void AJoinedCard_KeepsItsOwnEndingWhenTheRunIsReapedFirst()
    {
        var tracker = CreateTracker();
        var kept = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var card = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        Assert.True(tracker.TryCloseInto(card, kept));

        tracker.CompleteOperation(kept, success: false, error: "Disk read failed");
        tracker.CloseRun(kept);
        OperationWaitingBlockerTests.Reap(tracker, kept);
        OperationWaitingBlockerTests.Reap(tracker, card);

        Assert.Null(tracker.GetOperation(card));
        Assert.Equal(OperationStatus.Completed, tracker.GetReapedStatus(card));
    }

    [Fact]
    public void AFollowUpHandedToAJoinedCard_AnswersThatCardsEndingOnceReaped()
    {
        var tracker = CreateTracker();
        var kept = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var card = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        var followUp = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        tracker.RecordHandoff(followUp, card);
        Assert.True(tracker.TryCloseInto(card, kept));
        tracker.CompleteOperation(followUp, success: true);

        OperationWaitingBlockerTests.Reap(tracker, card);
        Assert.Equal(OperationStatus.Completed, tracker.GetReapedStatus(followUp));

        tracker.CompleteOperation(kept, success: false, error: "Disk read failed");
        tracker.CloseRun(kept);
        OperationWaitingBlockerTests.Reap(tracker, kept);
        Assert.Null(tracker.GetOperation(kept));
        Assert.Equal(OperationStatus.Completed, tracker.GetReapedStatus(followUp));
    }

    // The ending a follow-up answers does not depend on whether the joined run or the joined card is reaped first.
    [Fact]
    public void AFollowUpHandedToAJoinedCard_AnswersThatCardsEndingWhenTheJoinedRunIsReapedFirst()
    {
        var tracker = CreateTracker();
        var kept = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var card = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        var followUp = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        tracker.RecordHandoff(followUp, card);
        Assert.True(tracker.TryCloseInto(card, kept));
        tracker.CompleteOperation(followUp, success: true);

        tracker.CompleteOperation(kept, success: false, error: "Disk read failed");
        tracker.CloseRun(kept);
        OperationWaitingBlockerTests.Reap(tracker, kept);
        OperationWaitingBlockerTests.Reap(tracker, card);

        Assert.Equal(OperationStatus.Completed, tracker.GetReapedStatus(followUp));
    }

    [Fact]
    public void AdoptingADroppedCard_ItsCancelLeavesTheKeptCard()
    {
        var tracker = CreateTracker();
        var keptCard = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        var droppedCard = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        var kept = new RunNotice(NotificationMode.All, RunTrigger.Scheduled);
        kept.Attach(tracker, keptCard);
        var dropped = new RunNotice(NotificationMode.All, RunTrigger.Manual);
        dropped.Attach(tracker, droppedCard);

        Assert.True(kept.Adopt(tracker, dropped));

        Assert.Equal(keptCard, tracker.GetOperation(droppedCard)!.NextOperationId);
        Assert.Equal(OperationCancelResult.AlreadyFinished, tracker.CancelOperation(droppedCard));
        Assert.Equal(OperationStatus.Queued, tracker.GetOperation(keptCard)!.Status);
        Assert.False(kept.Canceled);

        // Handing the dropped card on with Attach lets its cancel reach the kept card.
        var attachedKept = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        var attachedDropped = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        var attached = new RunNotice(NotificationMode.All, RunTrigger.Manual);
        attached.Attach(tracker, attachedDropped);
        attached.Attach(tracker, attachedKept);
        tracker.CancelOperation(attachedDropped);
        Assert.True(tracker.GetOperation(attachedKept)!.Canceled);
    }

    [Fact]
    public void AdoptingIntoAnEndingCard_LeavesTheRequestWaiting()
    {
        var tracker = CreateTracker();
        var keptCard = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var droppedCard = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        var kept = new RunNotice(NotificationMode.All, RunTrigger.Scheduled);
        kept.Attach(tracker, keptCard);
        tracker.CancelOperation(keptCard);
        var dropped = new RunNotice(NotificationMode.All, RunTrigger.RunAll);
        dropped.Attach(tracker, droppedCard);

        Assert.False(kept.Adopt(tracker, dropped));

        Assert.Equal(OperationStatus.Queued, tracker.GetOperation(droppedCard)!.Status);
        Assert.Equal(droppedCard, tracker.GetOperation(droppedCard, followHandoff: true)!.Id);
        Assert.Equal(RunTrigger.Scheduled, kept.Trigger);
    }

    [Fact]
    public void AdoptingADismissedRequest_KeepsTheKeptTrigger()
    {
        var tracker = CreateTracker();
        var dropped = new RunNotice(NotificationMode.All, RunTrigger.Manual);
        dropped.Cancel(tracker, Guid.NewGuid());
        var kept = new RunNotice(NotificationMode.All, RunTrigger.RunAll);

        kept.Adopt(tracker, dropped);

        Assert.Equal(RunTrigger.RunAll, kept.Trigger);
    }

    [Fact]
    public async Task UnnamedLogLockWait_SetsWaitingForLogLockWhileStatusStaysRunningAndClearsOnReleaseAsync()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var logs = CreateLogLockService(tracker);

        await using var held = await logs.LockLogFilesAsync(
            null,
            OperationType.LogProcessing,
            LogFileLockKind.Ingest,
            CancellationToken.None);

        var removalId = tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal: Diablo IV",
            new CancellationTokenSource());

        var waitTask = logs.LockLogFilesAsync(
            removalId,
            OperationType.GameRemoval,
            LogFileLockKind.Rewrite,
            CancellationToken.None);

        var waitingRow = await WaitForRowAsync(recorder, row => row.OperationId == removalId && row.WaitingForLogLock);
        Assert.True(waitingRow.WaitingForLogLock);
        Assert.Equal("running", waitingRow.Status);
        Assert.Null(waitingRow.BlockedByName);
        Assert.Contains(tracker.GetActiveOperations(), op => op.Id == removalId);

        await held.DisposeAsync();
        await using var acquired = await waitTask.WaitAsync(TimeSpan.FromSeconds(5));

        var clearedRow = await WaitForRowAsync(
            recorder,
            row => row.OperationId == removalId && row.Revision > waitingRow.Revision && !row.WaitingForLogLock);
        Assert.False(clearedRow.WaitingForLogLock);
        Assert.False(Run(tracker, removalId).WaitingForLogLock);
    }

    [Fact]
    public async Task CanceledUnnamedLogLockWait_ClearsWaitingForLogLockAsync()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var logs = CreateLogLockService(tracker);

        await using var held = await logs.LockLogFilesAsync(
            null,
            OperationType.LogProcessing,
            LogFileLockKind.Ingest,
            CancellationToken.None);

        var removalId = tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal: Diablo IV",
            new CancellationTokenSource());
        using var waitCts = new CancellationTokenSource();

        var waitTask = logs.LockLogFilesAsync(
            removalId,
            OperationType.GameRemoval,
            LogFileLockKind.Rewrite,
            waitCts.Token);

        var waitingRow = await WaitForRowAsync(recorder, row => row.OperationId == removalId && row.WaitingForLogLock);
        waitCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => waitTask.WaitAsync(TimeSpan.FromSeconds(5)));

        var clearedRow = await WaitForRowAsync(
            recorder,
            row => row.OperationId == removalId && row.Revision > waitingRow.Revision && !row.WaitingForLogLock);
        Assert.False(clearedRow.WaitingForLogLock);
        Assert.False(Run(tracker, removalId).WaitingForLogLock);
    }

    [Fact]
    public void SetBlockedByName_WithoutFlagArgument_LeavesWaitingForLogLockOff()
    {
        var tracker = CreateTracker();
        var id = tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal: Diablo IV",
            new CancellationTokenSource());

        tracker.SetBlockedByName(id, Blocker(OperationType.GameRemoval, "Game Removal"));
        Assert.False(Run(tracker, id).WaitingForLogLock);

        tracker.SetBlockedByName(id, null, waitingForLogLock: true);
        Assert.True(Run(tracker, id).WaitingForLogLock);

        tracker.SetBlockedByName(id, Blocker(OperationType.GameRemoval, "Game Removal"));
        Assert.False(Run(tracker, id).WaitingForLogLock);
    }

    [Fact]
    public void RunRow_CarriesRemovalCountsOnlyWhenTerminalAndTargetScopeOnlyWhenScoped()
    {
        var tracker = CreateTracker();
        var removalId = tracker.RegisterOperation(
            OperationType.ServiceRemoval,
            "Service removal: steam",
            new CancellationTokenSource(),
            new RemovalMetrics
            {
                EntityKind = "service",
                EntityKey = "steam",
                EntityName = "steam",
                FilesDeleted = 42,
                BytesFreed = 1024 * 1024
            });

        var liveRemoval = Run(tracker, removalId);
        Assert.Equal("service", liveRemoval.TargetKind);
        Assert.Equal("steam", liveRemoval.TargetKey);
        Assert.Null(liveRemoval.FilesDeleted);
        Assert.Null(liveRemoval.BytesFreed);

        tracker.CompleteOperation(removalId, success: true);
        var terminalRemoval = Run(tracker, removalId);
        Assert.Equal(42, terminalRemoval.FilesDeleted);
        Assert.Equal(1024 * 1024, terminalRemoval.BytesFreed);

        var countId = tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache File Count (Dota 2)",
            new CancellationTokenSource(),
            new RemovalMetrics
            {
                EntityKind = "steam",
                EntityKey = "570",
                EntityName = "Dota 2"
            });
        var countRow = Run(tracker, countId);
        Assert.Equal("steam", countRow.TargetKind);
        Assert.Equal("570", countRow.TargetKey);

        var bulkId = tracker.RegisterOperation(
            OperationType.GameDetection,
            "Game Detection",
            new CancellationTokenSource());
        tracker.CompleteOperation(bulkId, success: true);
        var bulkRow = Run(tracker, bulkId);
        Assert.Null(bulkRow.TargetKind);
        Assert.Null(bulkRow.TargetKey);
        Assert.Null(bulkRow.FilesDeleted);
        Assert.Null(bulkRow.BytesFreed);

        var waitingCountId = tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache File Count (Dota 2)",
            new CancellationTokenSource(),
            new Dictionary<string, object?> { ["waiting"] = true },
            initialStatus: OperationStatus.Queued);
        var waitingCountRow = Run(tracker, waitingCountId);
        Assert.Null(waitingCountRow.TargetKind);
        Assert.Null(waitingCountRow.TargetKey);
        Assert.Null(waitingCountRow.FilesDeleted);
        Assert.Null(waitingCountRow.BytesFreed);
    }

    [Fact]
    public void SetResultExpiry_PublishesResultExpiresAtOnRunRow()
    {
        var (tracker, recorder) = CreateRecordingTracker();
        var id = tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache File Count (Dota 2)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "steam", EntityKey = "570", EntityName = "Dota 2" });
        Assert.Null(Run(tracker, id).ResultExpiresAt);

        var expiresAt = new DateTime(2026, 12, 8, 12, 30, 0, DateTimeKind.Utc);
        tracker.SetResultExpiry(id, expiresAt);

        Assert.Equal(expiresAt, Run(tracker, id).ResultExpiresAt);
        Assert.Equal(expiresAt, SentRows(recorder).Last(row => row.OperationId == id).ResultExpiresAt);

        tracker.SetResultExpiry(Guid.NewGuid(), expiresAt);
    }

    [Fact]
    public async Task FailedOutRepair_PublishesRefusalReasonAndClearsOnRetryAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "lm-repair-reason-" + Guid.NewGuid().ToString("N"));
        string logPath = Path.Combine(root, "logs");
        Directory.CreateDirectory(logPath);
        TaskCompletionSource<bool>? mount = null;
        try
        {
            DateTime now = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
            mount = await StalledCacheMountReasonTests.StallAsync(logPath);
            await using OperationRepairTests.RepairHarness harness = await OperationRepairTests.RepairHarness.CreateAsync(
                Path.Combine(root, "repair"),
                now: () => now,
                waitUntil: (retryAt, _) =>
                {
                    now = retryAt > now ? retryAt : now;
                    return Task.CompletedTask;
                },
                apply: (_, cancellationToken) => LogMount.AskAsync(() => true, logPath, cancellationToken),
                registrations: services => services.AddSingleton<ISignalRNotificationService>(
                    new ScheduledRunReporterTests.CapturingNotificationService()));
            var controller = new OperationsController(
                harness.Tracker,
                new OperationCancellationService(
                    harness.Tracker,
                    new ProcessManager(NullLogger<ProcessManager>.Instance),
                    harness.Owner,
                    NullLogger<OperationCancellationService>.Instance),
                harness.Owner);

            OperationRepair repair = OperationRepairTests.NewRemovalRepair(
                OperationType.ServiceRemoval,
                new CacheRepairTarget { Service = "steam" });
            using var cts = new CancellationTokenSource();
            repair.Id = harness.Tracker.RegisterOperation(
                OperationType.ServiceRemoval,
                repair.Name,
                cts,
                ownerCompletes: true);
            await harness.Owner.PrepareRepairAsync(repair, CancellationToken.None);
            await harness.Owner.StartWorkAsync(repair.Id, "alpha", CancellationToken.None);
            await harness.Owner.FinishRepairAsync(repair.Id, false, true, null);
            harness.Tracker.CompleteOperation(repair.Id, success: false, canceled: true);
            await OperationRepairTests.WaitForAsync(() => harness.Tracker.GetOperation(repair.Id)?.RepairError is not null);

            OperationRun failedRow = Run(harness.Tracker, repair.Id);
            Assert.Equal("errors.logs.mountNotAnswering", failedRow.RepairError);
            Assert.NotNull(failedRow.RepairFailureReason);
            Assert.Equal("errors.logs.mountNotAnswering", failedRow.RepairFailureReason.StageKey);
            Assert.Equal(logPath, Assert.IsType<string>(failedRow.RepairFailureReason.Context["path"]));

            mount.TrySetResult(true);
            await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(logPath);

            Assert.IsType<NoContentResult>(await controller.RetryRepairAsync(repair.Id));
            OperationRun retriedRow = Run(harness.Tracker, repair.Id);
            Assert.Null(retriedRow.RepairError);
            Assert.Null(retriedRow.RepairFailureReason);
            await OperationRepairTests.WaitForAsync(() => harness.StateService.LoadOperationRepairs().Single().Phase
                == OperationRepairPhase.Completed);
            await OperationRepairTests.WaitForAsync(() => !harness.Tracker.GetOperation(repair.Id)?.Repairing ?? true);

            // An unkeyed exception ends with the generic repair failure key and no reason.
            await using OperationRepairTests.RepairHarness ioHarness = await OperationRepairTests.RepairHarness.CreateAsync(
                Path.Combine(root, "io-repair"),
                now: () => now,
                waitUntil: (retryAt, _) =>
                {
                    now = retryAt > now ? retryAt : now;
                    return Task.CompletedTask;
                },
                apply: (_, _) => Task.FromException(new IOException("Injected repair failure.")),
                registrations: services => services.AddSingleton<ISignalRNotificationService>(
                    new ScheduledRunReporterTests.CapturingNotificationService()));
            OperationRepair ioRepair = OperationRepairTests.NewRemovalRepair(
                OperationType.ServiceRemoval,
                new CacheRepairTarget { Service = "steam" });
            using var ioCts = new CancellationTokenSource();
            ioRepair.Id = ioHarness.Tracker.RegisterOperation(
                OperationType.ServiceRemoval,
                ioRepair.Name,
                ioCts,
                ownerCompletes: true);
            await ioHarness.Owner.PrepareRepairAsync(ioRepair, CancellationToken.None);
            await ioHarness.Owner.StartWorkAsync(ioRepair.Id, "alpha", CancellationToken.None);
            await ioHarness.Owner.FinishRepairAsync(ioRepair.Id, false, true, null);
            ioHarness.Tracker.CompleteOperation(ioRepair.Id, success: false, canceled: true);
            await OperationRepairTests.WaitForAsync(() => ioHarness.Tracker.GetOperation(ioRepair.Id)?.RepairError is not null);

            OperationRun ioRow = Run(ioHarness.Tracker, ioRepair.Id);
            Assert.Equal("errors.operations.repairFailed", ioRow.RepairError);
            Assert.Null(ioRow.RepairFailureReason);
        }
        finally
        {
            mount?.TrySetResult(true);
            await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(logPath);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    internal static OperationStateService CreateLogLockService(IUnifiedOperationTracker tracker) => new(
        NullLogger<OperationStateService>.Instance,
        new ConfigurationBuilder().Build(),
        stateService: null!,
        scopes: null!,
        applicationLifetime: null!,
        new ProcessManager(NullLogger<ProcessManager>.Instance),
        tracker);

    private static Guid Ended(UnifiedOperationTracker tracker, OperationType type, RunNotice? notice, bool canceled)
    {
        var id = tracker.RegisterOperation(type, type.ToString(), new CancellationTokenSource(), notice: notice);
        tracker.CompleteOperation(id, success: false, error: canceled ? null : "Failed", canceled: canceled);
        return id;
    }

    internal static OperationRun Run(UnifiedOperationTracker tracker, Guid id) =>
        Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == id);

    // An operation a run is held behind, named but never registered.
    internal static OperationInfo Blocker(OperationType type, string name) => new() { Id = Guid.NewGuid(), Type = type, Name = name };

    private static List<OperationRun> SentRows(RecordingNotificationProxy recorder)
    {
        while (true)
        {
            try
            {
                return recorder.Invocations.ToArray()
                    .Where(call => call.Method == nameof(ISignalRNotificationService.NotifyAdminAsync)
                        && (string)call.Args[0]! == SignalREvents.OperationUpdated)
                    .Select(call => (OperationRun)call.Args[1]!)
                    .ToList();
            }
            catch (ArgumentException)
            {
                // A drain on another thread appended while the unsynchronized list was copied.
            }
        }
    }

    // Bounded waits used as failure detectors: rows sent from another thread's drain arrive
    // shortly after the call that sent them returns.
    private static async Task<List<OperationRun>> WaitForRowsAsync(RecordingNotificationProxy recorder, int count)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (recorder.Invocations.Count < count && DateTime.UtcNow < deadline) await Task.Delay(10);
        return SentRows(recorder);
    }

    private static async Task<OperationRun> WaitForRowAsync(RecordingNotificationProxy recorder, Func<OperationRun, bool> match)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!SentRows(recorder).Any(match) && DateTime.UtcNow < deadline) await Task.Delay(10);
        return SentRows(recorder).First(match);
    }

    private static OperationWaitlistService CreateQueue(UnifiedOperationTracker tracker) => new(
        tracker,
        OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
        NullLogger<OperationWaitlistService>.Instance);

    private static UnifiedOperationTracker CreateTracker() =>
        new(new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance);

    private static (UnifiedOperationTracker Tracker, RecordingNotificationProxy Recorder) CreateRecordingTracker()
    {
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var tracker = new UnifiedOperationTracker(new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance, notifications);
        return (tracker, (RecordingNotificationProxy)(object)notifications);
    }
}
