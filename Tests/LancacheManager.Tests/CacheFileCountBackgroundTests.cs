using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies background cache file counts, saved sweep reuse across count and removal,
/// hidden-until-backgrounded card visibility, writer invalidation, and conflict parking
/// behind per-entity counts.
/// </summary>
public sealed class CacheFileCountBackgroundTests
{
    [Fact]
    public async Task BackgroundedCount_IsNotCanceledPastUnpolledLimitAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        CacheScanGateHarness.SetField(harness.Service, "_countPollLimit", TimeSpan.FromMilliseconds(200));

        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, _, token) =>
        {
            countEntered.TrySetResult();
            await releaseCount.Task.WaitAsync(token);
            WriteCountOutput(launch, 6);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var watchStops = (ConcurrentDictionary<Guid, CancellationTokenSource>)
            CacheScanGateHarness.GetField(harness.Service, "_countWatchStops")!;
        var backgroundResult = harness.Controller.KeepCacheFileCountInBackground(countId);
        Assert.IsType<NoContentResult>(backgroundResult);

        // Wait for CancelUnpolledCountAsync's finally to remove the stopped watch handle.
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => !watchStops.ContainsKey(countId));
        var stillRunning = harness.Tracker.GetOperation(countId);
        Assert.NotNull(stillRunning);
        Assert.False(stillRunning!.Canceled);
        Assert.Null(stillRunning.CompletedAt);

        releaseCount.TrySetResult();
        var ended = await harness.WaitForEndAsync(countId);
        Assert.Equal(OperationStatus.Completed, ended.Status);
    }

    [Fact]
    public async Task StartCount_ForRunningBackgroundGame_JoinsSameIdWithBackgroundTrueAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, _, token) =>
        {
            countEntered.TrySetResult();
            await releaseCount.Task.WaitAsync(token);
            WriteCountOutput(launch, 5);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var firstStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var firstResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(firstStart).Value);
        var countId = firstResponse.OperationId!.Value;
        Assert.Null(firstResponse.Background);
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));

        var secondStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var secondResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(secondStart).Value);
        Assert.Equal(countId, secondResponse.OperationId);
        Assert.True(secondResponse.Background);
        Assert.Single(harness.Rust.Launches);

        releaseCount.TrySetResult();
        await harness.WaitForEndAsync(countId);
    }

    [Fact]
    public async Task StartCount_ForFinishedBackgroundGame_JoinsAndFirstStatusPollReturnsNumberThenNextStartIsFreshAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var countId = await harness.FinishBackgroundCountAsync(
            () => harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", CancellationToken.None, "valorant"),
            7);

        // Reopen: joins the finished background count without consuming its answer.
        var joinStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var joinResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(joinStart).Value);
        Assert.Equal(countId, joinResponse.OperationId);
        Assert.True(joinResponse.Background);

        // First status poll delivers the counted number and closes the kept card.
        var status = CacheFileCountContractTests.Status(harness.Controller, countId);
        Assert.False(status.IsProcessing);
        Assert.Equal(7, status.CacheFilesFound);
        Assert.DoesNotContain(harness.Tracker.GetRuns().Runs, run => run.OperationId == countId && !run.Closed);

        // Next start after the answer was read starts a brand-new count.
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            WriteCountOutput(launch, 9);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };
        var freshStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var freshResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(freshStart).Value);
        Assert.NotEqual(countId, freshResponse.OperationId);
        Assert.Null(freshResponse.Background);
        await harness.WaitForEndAsync(freshResponse.OperationId!.Value);
    }

    [Fact]
    public async Task StartCount_ForFailedBackgroundGame_JoinsOnceReturnsEndingKeyThenStartsNewCountAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (_, _, token) =>
        {
            countEntered.TrySetResult();
            await releaseCount.Task.WaitAsync(token);
            throw new InvalidOperationException("simulated count failure");
        };

        var firstStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(firstStart).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));

        releaseCount.TrySetResult();
        var ended = await harness.WaitForEndAsync(countId);
        Assert.Equal(OperationStatus.Failed, ended.Status);

        var joinStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var joinResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(joinStart).Value);
        Assert.Equal(countId, joinResponse.OperationId);
        Assert.True(joinResponse.Background);

        var status = CacheFileCountContractTests.Status(harness.Controller, countId);
        Assert.False(status.IsProcessing);
        Assert.Null(status.CacheFilesFound);
        Assert.Equal("errors.cache.countFailed", status.StageKey);

        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            WriteCountOutput(launch, 3);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };
        var nextStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var nextResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(nextStart).Value);
        Assert.NotEqual(countId, nextResponse.OperationId);
        Assert.Null(nextResponse.Background);
        await harness.WaitForEndAsync(nextResponse.OperationId!.Value);
    }

    [Fact]
    public async Task CountStatus_WhileProcessing_ReturnsPublishedStageKeyAndCardUsesFixedKeysAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var tickPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, onProgressEvent, token) =>
        {
            var dashDash = launch.ArgumentList.IndexOf("--");
            var progressPath = launch.ArgumentList[dashDash + 5];
            Directory.CreateDirectory(Path.GetDirectoryName(progressPath)!);
            await File.WriteAllTextAsync(
                progressPath,
                """{"status":"running","stageKey":"signalr.gameRemove.cache.sweeping","percentComplete":45,"context":{"count":12}}""",
                token);
            if (onProgressEvent != null)
            {
                await onProgressEvent(new RustProgressEvent { Event = "progress", StageKey = "signalr.gameRemove.cache.sweeping" });
            }

            tickPublished.TrySetResult();
            await releaseCount.Task.WaitAsync(token);
            WriteCountOutput(launch, 12);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await tickPublished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var status = CacheFileCountContractTests.Status(harness.Controller, countId);
        Assert.True(status.IsProcessing);
        Assert.Equal("signalr.gameRemove.cache.sweeping", status.StageKey);
        Assert.Equal(45, status.PercentComplete);
        Assert.Equal("signalr.cacheFileCount.running", harness.Tracker.GetOperation(countId)!.Message);

        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));
        releaseCount.TrySetResult();
        var ended = await harness.WaitForEndAsync(countId);
        Assert.Equal("signalr.cacheFileCount.ready", ended.Message);
        Assert.Equal(100, ended.PercentComplete);
    }

    [Fact]
    public async Task ShowCard_RaisesHiddenCountVisibilityToCardAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, _, token) =>
        {
            countEntered.TrySetResult();
            await releaseCount.Task.WaitAsync(token);
            WriteCountOutput(launch, 4);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var before = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == countId);
        Assert.Equal(RunVisibility.Hidden, before.Visibility);

        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));
        var after = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == countId);
        Assert.Equal(RunVisibility.Card, after.Visibility);

        releaseCount.TrySetResult();
        await harness.WaitForEndAsync(countId);
    }

    [Fact]
    public async Task QueuedCount_RegistersHiddenWaitingRowWithTargetAndStaysHiddenAfterPromotionAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var removalBlocker = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (Valorant)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant", Service = "riot" });

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var queued = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(started).Value);
        Assert.Equal(OperationStartStatus.Waiting, queued.Status);
        var waitingId = queued.OperationId;

        var waitingRow = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == waitingId);
        Assert.Equal(RunVisibility.Hidden, waitingRow.Visibility);
        Assert.Equal("Valorant", waitingRow.Target);

        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, _, token) =>
        {
            countEntered.TrySetResult();
            await releaseCount.Task.WaitAsync(token);
            WriteCountOutput(launch, 3);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        harness.Tracker.CompleteOperation(removalBlocker, success: true);
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var promoted = harness.Tracker.GetOperation(waitingId, followHandoff: true);
        Assert.NotNull(promoted);
        Assert.NotEqual(waitingId, promoted!.Id);
        var promotedRow = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == promoted.Id);
        Assert.Equal(RunVisibility.Hidden, promotedRow.Visibility);
        Assert.Equal("Valorant", promotedRow.Target);

        releaseCount.TrySetResult();
        await harness.WaitForEndAsync(promoted.Id);
    }

    [Fact]
    public async Task KeepCacheFileCountInBackground_ForWaitingCount_ThrowsConflictWithCountNotRunningAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var removalBlocker = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (Valorant)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant", Service = "riot" });

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var queued = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(started).Value);
        Assert.Equal(OperationStartStatus.Waiting, queued.Status);

        var conflict = Assert.Throws<ConflictException>(() =>
            harness.Controller.KeepCacheFileCountInBackground(queued.OperationId));
        Assert.Equal("errors.cache.countNotRunning", conflict.StageKey);

        harness.Tracker.CancelParkedOperation(queued.OperationId);
        harness.Tracker.CompleteOperation(removalBlocker, success: true);
    }

    [Fact]
    public async Task KeepCacheFileCountInBackground_ForPromotedQueuedCount_AcceptsRaisesCardStopsWatchAndRejoinsAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var removalBlocker = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (Valorant)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant", Service = "riot" });

        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, _, token) =>
        {
            countEntered.TrySetResult();
            await releaseCount.Task.WaitAsync(token);
            WriteCountOutput(launch, 8);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var queued = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(started).Value);
        Assert.Equal(OperationStartStatus.Waiting, queued.Status);
        var waitingId = queued.OperationId;

        // While the count still waits in the queue, the background route answers 409 countNotRunning.
        var waitingConflict = Assert.Throws<ConflictException>(() =>
            harness.Controller.KeepCacheFileCountInBackground(waitingId));
        Assert.Equal("errors.cache.countNotRunning", waitingConflict.StageKey);

        // Once the queue promotes the count, the route accepts the original waiting id.
        harness.Tracker.CompleteOperation(removalBlocker, success: true);
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var promoted = harness.Tracker.GetOperation(waitingId, followHandoff: true);
        Assert.NotNull(promoted);
        Assert.NotEqual(waitingId, promoted!.Id);

        var watchStops = (ConcurrentDictionary<Guid, CancellationTokenSource>)
            CacheScanGateHarness.GetField(harness.Service, "_countWatchStops")!;
        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(waitingId));

        var promotedRow = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == promoted.Id);
        Assert.Equal(RunVisibility.Card, promotedRow.Visibility);
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => !watchStops.ContainsKey(promoted.Id));

        // Reopening joins the backgrounded promoted count under the browser's waiting id.
        var joinedStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var joinedResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(joinedStart).Value);
        Assert.Equal(waitingId, joinedResponse.OperationId);
        Assert.True(joinedResponse.Background);

        releaseCount.TrySetResult();
        await harness.WaitForEndAsync(promoted.Id);

        var status = CacheFileCountContractTests.Status(harness.Controller, waitingId);
        Assert.False(status.IsProcessing);
        Assert.Equal(8, status.CacheFilesFound);
        Assert.DoesNotContain(harness.Tracker.GetRuns().Runs, run => run.OperationId == promoted.Id && !run.Closed);
    }

    [Fact]
    public void KeepsUntilClosed_KeepsOnlyCardVisibleCompletedOrFailedCounts()
    {
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);

        var hiddenCompleted = tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual));
        tracker.CompleteOperation(hiddenCompleted, success: true);

        var hiddenFailed = tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual));
        tracker.CompleteOperation(hiddenFailed, success: false, error: "errors.cache.countFailed");

        var cardCompleted = tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            notice: new RunNotice(NotificationMode.All, RunTrigger.Manual));
        tracker.CompleteOperation(cardCompleted, success: true);

        var cardFailed = tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            notice: new RunNotice(NotificationMode.All, RunTrigger.Manual));
        tracker.CompleteOperation(cardFailed, success: false, error: "errors.cache.countFailed");

        var cardCanceled = tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            notice: new RunNotice(NotificationMode.All, RunTrigger.Manual));
        tracker.CompleteOperation(cardCanceled, success: false, canceled: true);

        Assert.False(UnifiedOperationTracker.KeepsUntilClosed(tracker.GetOperation(hiddenCompleted)!));
        Assert.False(UnifiedOperationTracker.KeepsUntilClosed(tracker.GetOperation(hiddenFailed)!));
        Assert.True(UnifiedOperationTracker.KeepsUntilClosed(tracker.GetOperation(cardCompleted)!));
        Assert.True(UnifiedOperationTracker.KeepsUntilClosed(tracker.GetOperation(cardFailed)!));
        Assert.False(UnifiedOperationTracker.KeepsUntilClosed(tracker.GetOperation(cardCanceled)!));
    }

    [Fact]
    public async Task RemovalLaunch_PassesSweepFileOnlyWhenAllFourConditionsHoldAndNeverForSteamOrEpicAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: true);
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            var sweepIndex = launch.ArgumentList.IndexOf("--sweep-file");
            if (launch.ArgumentList.Contains("--count-only"))
            {
                if (sweepIndex >= 0)
                {
                    File.WriteAllText(launch.ArgumentList[sweepIndex + 1], "{\"files\":[]}");
                }
                WriteCountOutput(launch, 2);
            }
            else
            {
                WriteRemovalOutput(launch, 2);
            }
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        // Named game: armed, child matches, file exists, quiet gate -> passes --sweep-file and deletes in finally.
        await harness.Service.CountNamedGameCacheFilesAsync(
            "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
        var countLaunch = Assert.Single(harness.Rust.Launches);
        var countSweepIndex = countLaunch.ArgumentList.IndexOf("--sweep-file");
        Assert.True(countSweepIndex >= 0, "named count must pass --sweep-file while a tracker child reports");
        var sweepPath = countLaunch.ArgumentList[countSweepIndex + 1];
        Assert.True(File.Exists(sweepPath));

        await harness.Service.RemoveNamedGameFromCacheAsync("riot", "Valorant", "valorant");
        var removalLaunch = harness.Rust.Launches[^1];
        var removalSweepIndex = removalLaunch.ArgumentList.IndexOf("--sweep-file");
        Assert.True(removalSweepIndex >= 0, "named removal must reuse the armed sweep file");
        Assert.Equal(sweepPath, removalLaunch.ArgumentList[removalSweepIndex + 1]);
        Assert.False(File.Exists(sweepPath), "removal must delete the sweep file in finally");

        // Service removal also reuses its armed sweep file.
        harness.Rust.Launches.Clear();
        await harness.Service.CountServiceCacheFilesAsync(
            "riot", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
        var serviceSweepPath = harness.Rust.Launches[0].ArgumentList[harness.Rust.Launches[0].ArgumentList.IndexOf("--sweep-file") + 1];
        Assert.True(File.Exists(serviceSweepPath));
        await harness.Service.RemoveServiceFromCacheAsync("riot");
        var serviceRemovalLaunch = harness.Rust.Launches[^1];
        Assert.Contains("--sweep-file", serviceRemovalLaunch.ArgumentList);
        Assert.False(File.Exists(serviceSweepPath));

        // Missing file on disk: even while armed, removal omits --sweep-file.
        harness.Rust.Launches.Clear();
        await harness.Service.CountNamedGameCacheFilesAsync(
            "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
        var missingPath = harness.Rust.Launches[0].ArgumentList[harness.Rust.Launches[0].ArgumentList.IndexOf("--sweep-file") + 1];
        File.Delete(missingPath);
        await harness.Service.RemoveNamedGameFromCacheAsync("riot", "Valorant", "valorant");
        Assert.DoesNotContain("--sweep-file", harness.Rust.Launches[^1].ArgumentList);

        // Busy download gate at removal launch (with long watch interval so launch check itself gates it): omits --sweep-file.
        harness.Rust.Launches.Clear();
        await harness.Service.CountNamedGameCacheFilesAsync(
            "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
        CacheScanGateHarness.MakeBusy(harness.Snapshot);
        await harness.Service.RemoveNamedGameFromCacheAsync("riot", "Valorant", "valorant");
        Assert.DoesNotContain("--sweep-file", harness.Rust.Launches[^1].ArgumentList);
        CacheScanGateHarness.MakeIdle(harness.Snapshot);

        // Steam and Epic launches never receive --sweep-file.
        harness.Rust.Launches.Clear();
        await harness.Service.CountGameCacheFilesAsync(
            570, Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
        await harness.Service.RemoveGameFromCacheAsync(570);
        await harness.Service.CountEpicGameCacheFilesAsync(
            "Fortnite", "fn-app", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
        await harness.Service.RemoveEpicGameFromCacheAsync("Fortnite", "fn-app");
        Assert.All(harness.Rust.Launches, launch => Assert.DoesNotContain("--sweep-file", launch.ArgumentList));
    }

    [Fact]
    public async Task DownloadAfterCountOrSilentTrackerAtStart_DisarmsAndPassesNoSweepFileAsync()
    {
        // Download seen after count started disarms the entity and deletes its file.
        await using (var harness = await CountRunHarness.CreateAsync(reportingTracker: true))
        {
            harness.Rust.OnLaunch = (launch, _, _) =>
            {
                var sweepIndex = launch.ArgumentList.IndexOf("--sweep-file");
                if (launch.ArgumentList.Contains("--count-only") && sweepIndex >= 0)
                {
                    File.WriteAllText(launch.ArgumentList[sweepIndex + 1], "{\"files\":[]}");
                    WriteCountOutput(launch, 2);
                }
                else
                {
                    WriteRemovalOutput(launch, 2);
                }
                return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
            };

            await harness.Service.CountNamedGameCacheFilesAsync(
                "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
            var sweepPath = harness.Rust.Launches[0].ArgumentList[harness.Rust.Launches[0].ArgumentList.IndexOf("--sweep-file") + 1];
            Assert.True(File.Exists(sweepPath));

            CacheScanGateHarness.MakeBusy(harness.Snapshot);
            await CacheScanDetectionPhaseTests.WaitUntilAsync(() => !File.Exists(sweepPath) && !harness.HasArmedSweep("named:riot:valorant"));
            CacheScanGateHarness.MakeIdle(harness.Snapshot);

            await harness.Service.RemoveNamedGameFromCacheAsync("riot", "Valorant", "valorant");
            Assert.DoesNotContain("--sweep-file", harness.Rust.Launches[^1].ArgumentList);
        }

        // Silent tracker at count start arms nothing and passes no --sweep-file.
        await using (var silentHarness = await CountRunHarness.CreateAsync(reportingTracker: false))
        {
            silentHarness.Rust.OnLaunch = (launch, _, _) =>
            {
                if (launch.ArgumentList.Contains("--count-only"))
                {
                    WriteCountOutput(launch, 2);
                }
                else
                {
                    WriteRemovalOutput(launch, 2);
                }
                return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
            };

            await silentHarness.Service.CountNamedGameCacheFilesAsync(
                "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
            await silentHarness.Service.RemoveNamedGameFromCacheAsync("riot", "Valorant", "valorant");
            Assert.All(silentHarness.Rust.Launches, launch => Assert.DoesNotContain("--sweep-file", launch.ArgumentList));
        }
    }

    [Fact]
    public async Task CanceledRemovalAndFailedOrCanceledCount_DeleteSweepFileAndDisarmAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: true);

        // 1. Canceled removal deletes its sweep file and disarms in finally.
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            var sweepIndex = launch.ArgumentList.IndexOf("--sweep-file");
            if (sweepIndex >= 0)
            {
                File.WriteAllText(launch.ArgumentList[sweepIndex + 1], "{\"files\":[]}");
            }
            WriteCountOutput(launch, 2);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };
        await harness.Service.CountNamedGameCacheFilesAsync(
            "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
        var sweepPath = harness.Rust.Launches[0].ArgumentList[harness.Rust.Launches[0].ArgumentList.IndexOf("--sweep-file") + 1];
        Assert.True(File.Exists(sweepPath));

        using (var cancelRemoval = new CancellationTokenSource())
        {
            harness.Rust.OnLaunch = async (_, _, token) =>
            {
                cancelRemoval.Cancel();
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                return new ProcessExecutionResult { ExitCode = 0 };
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                harness.Service.RemoveNamedGameFromCacheAsync("riot", "Valorant", "valorant", cancelRemoval.Token));
        }
        Assert.False(File.Exists(sweepPath));
        Assert.False(harness.HasArmedSweep("named:riot:valorant"));

        // 2. Failed count disarms and deletes any sweep file it wrote.
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            var sweepIndex = launch.ArgumentList.IndexOf("--sweep-file");
            if (sweepIndex >= 0)
            {
                File.WriteAllText(launch.ArgumentList[sweepIndex + 1], "{\"files\":[]}");
            }
            throw new InvalidOperationException("count failed");
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Service.CountNamedGameCacheFilesAsync(
                "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None));
        Assert.False(File.Exists(sweepPath));
        Assert.False(harness.HasArmedSweep("named:riot:valorant"));

        // 3. Canceled count disarms and deletes any sweep file it wrote.
        using (var cancelCount = new CancellationTokenSource())
        {
            harness.Rust.OnLaunch = async (launch, _, token) =>
            {
                var sweepIndex = launch.ArgumentList.IndexOf("--sweep-file");
                if (sweepIndex >= 0)
                {
                    File.WriteAllText(launch.ArgumentList[sweepIndex + 1], "{\"files\":[]}");
                }
                cancelCount.Cancel();
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                return new ProcessExecutionResult { ExitCode = 0 };
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                harness.Service.CountNamedGameCacheFilesAsync(
                    "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, cancelCount.Token));
        }
        Assert.False(File.Exists(sweepPath));
        Assert.False(harness.HasArmedSweep("named:riot:valorant"));
    }

    [Fact]
    public async Task NewServiceInstanceAfterRestart_DoesNotPassLeftoverSweepFileOnDiskAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: true);
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            var sweepIndex = launch.ArgumentList.IndexOf("--sweep-file");
            if (sweepIndex >= 0)
            {
                File.WriteAllText(launch.ArgumentList[sweepIndex + 1], "{\"files\":[]}");
            }
            WriteCountOutput(launch, 2);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        await harness.Service.CountNamedGameCacheFilesAsync(
            "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
        var sweepPath = harness.Rust.Launches[0].ArgumentList[harness.Rust.Launches[0].ArgumentList.IndexOf("--sweep-file") + 1];
        Assert.True(File.Exists(sweepPath));

        // Fresh CacheManagementService over the same operations directory (simulates a restart).
        var restarted = harness.CreateFreshServiceInstance();
        harness.Rust.Launches.Clear();
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            WriteRemovalOutput(launch, 2);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        await restarted.RemoveNamedGameFromCacheAsync("riot", "Valorant", "valorant");
        var removalLaunch = Assert.Single(harness.Rust.Launches);
        Assert.DoesNotContain("--sweep-file", removalLaunch.ArgumentList);
    }

    [Fact]
    public async Task TwoDatasources_BothDeletesReuseSweepFileBeforeLogStepsRunAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: true, "alpha", "beta");
        var events = new List<string>();
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            var sweepIndex = launch.ArgumentList.IndexOf("--sweep-file");
            if (launch.ArgumentList.Contains("--count-only"))
            {
                if (sweepIndex >= 0)
                {
                    File.WriteAllText(launch.ArgumentList[sweepIndex + 1], "{\"files\":[]}");
                }
                WriteCountOutput(launch, 2);
            }
            else
            {
                var datasource = launch.ArgumentList[launch.ArgumentList.IndexOf("--datasource") + 1];
                events.Add("delete:" + datasource);
                WriteRemovalOutput(launch, 2);
            }
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        await harness.Service.CountNamedGameCacheFilesAsync(
            "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(2, harness.Rust.Launches.Count);
        Assert.All(harness.Rust.Launches, launch => Assert.Contains("--sweep-file", launch.ArgumentList));

        harness.Rust.Launches.Clear();
        await harness.Service.RemoveNamedGameFromCacheAsync(
            "riot",
            "Valorant",
            "valorant",
            onProgress: (_, stageKey, _, _, _) =>
            {
                if (stageKey == string.Empty)
                {
                    // Emitted in Loop 2 after each datasource's log step; simulate the first log step
                    // stopping the tracker child to confirm Loop 1 finished both deletes first.
                    events.Add("post-log-tick");
                    CacheScanGateHarness.SetField(harness.SpeedTracker, "_childStoppedForStep", true);
                    CacheScanGateHarness.SetField(harness.SpeedTracker, "_childStops", 1L);
                }
                return Task.CompletedTask;
            });

        Assert.Equal(2, harness.Rust.Launches.Count);
        Assert.Contains("--sweep-file", harness.Rust.Launches[0].ArgumentList);
        Assert.Contains("--sweep-file", harness.Rust.Launches[1].ArgumentList);
        Assert.Equal(new[] { "delete:alpha", "delete:beta", "post-log-tick", "post-log-tick" }, events);
    }

    [Fact]
    public async Task RemovalLaunch_OmitsSweepFileWhenReportingChildChangesBeforeLaunchAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: true, "alpha", "beta");
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            var sweepIndex = launch.ArgumentList.IndexOf("--sweep-file");
            if (launch.ArgumentList.Contains("--count-only"))
            {
                if (sweepIndex >= 0)
                {
                    File.WriteAllText(launch.ArgumentList[sweepIndex + 1], "{\"files\":[]}");
                }
                WriteCountOutput(launch, 2);
            }
            else
            {
                WriteRemovalOutput(launch, 2);
                if (launch.ArgumentList.Contains("alpha"))
                {
                    CacheScanGateHarness.SetField(harness.SpeedTracker, "_childStoppedForStep", true);
                    CacheScanGateHarness.SetField(harness.SpeedTracker, "_childStops", 1L);
                }
            }
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        await harness.Service.CountNamedGameCacheFilesAsync(
            "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
        harness.Rust.Launches.Clear();

        await harness.Service.RemoveNamedGameFromCacheAsync("riot", "Valorant", "valorant");

        Assert.Equal(2, harness.Rust.Launches.Count);
        Assert.Contains("--sweep-file", harness.Rust.Launches[0].ArgumentList);
        Assert.DoesNotContain("--sweep-file", harness.Rust.Launches[1].ArgumentList);
    }

    [Fact]
    public async Task BackgroundedAnswer_SurvivesMoreThanMaxUnreadForegroundPublishesAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var backgroundId = await harness.FinishBackgroundCountAsync(
            () => harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", CancellationToken.None, "valorant"),
            7);

        var firstForeground = Guid.NewGuid();
        harness.Service.PublishCount(new CacheManagementService.CacheFileCountState(firstForeground, null, 1, 100, null));
        for (var i = 0; i < CacheManagementService.MaxUnreadCounts; i++)
        {
            harness.Service.PublishCount(new CacheManagementService.CacheFileCountState(Guid.NewGuid(), null, 2, 200, null));
        }

        // Foreground cap still evicts the oldest non-background answer.
        Assert.Null(harness.Service.GetCacheFileCount(firstForeground));

        // Backgrounded answer stays joinable and returns its number on reopen.
        var joined = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var response = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(joined).Value);
        Assert.Equal(backgroundId, response.OperationId);
        Assert.True(response.Background);

        var status = CacheFileCountContractTests.Status(harness.Controller, backgroundId);
        Assert.False(status.IsProcessing);
        Assert.Equal(7, status.CacheFilesFound);
    }

    [Fact]
    public async Task RebackgroundingJoinedRunningCount_PreservesAnswerAgainstInFlightPollAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, _, token) =>
        {
            countEntered.TrySetResult();
            await releaseCount.Task.WaitAsync(token);
            WriteCountOutput(launch, 11);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // First background, then reopen while still running (marks joined), then background a second time.
        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));
        var joined = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        Assert.True(Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(joined).Value).Background);
        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));

        releaseCount.TrySetResult();
        await harness.WaitForEndAsync(countId);

        // Simulated in-flight poll from the dialog that just clicked Count in background a second time.
        var inFlightPoll = CacheFileCountContractTests.Status(harness.Controller, countId);
        Assert.Equal(11, inFlightPoll.CacheFilesFound);

        // Reopening must still join and show the answer.
        var reopened = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var reopenedResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(reopened).Value);
        Assert.Equal(countId, reopenedResponse.OperationId);
        Assert.True(reopenedResponse.Background);
        Assert.Equal(11, CacheFileCountContractTests.Status(harness.Controller, countId).CacheFilesFound);
    }

    [Fact]
    public async Task FindBackgroundCount_DoesNotJoinPublishedAnswerWhileSameServiceWriterRunsBeforeCompletionAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var countId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant", Service = "riot" },
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "Valorant");
        harness.Service.PublishCount(new CacheManagementService.CacheFileCountState(
            countId, null, null, null, null, StageKey: "signalr.gameRemove.counting.starting"));
        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));

        // Number is published before CompleteOperation sets CompletedAt.
        harness.Service.PublishCount(new CacheManagementService.CacheFileCountState(
            countId, null, 6, 6144, null));

        var activeWriter = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (League)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:league", EntityName = "League", Service = "riot" });

        Assert.Null(await harness.Service.FindBackgroundCountAsync("named", "riot:valorant"));
        Assert.True(harness.HasBackgroundEntry("named", "riot:valorant"));

        harness.Tracker.CompleteOperation(activeWriter, success: true);
        Assert.Null(await harness.Service.FindBackgroundCountAsync("named", "riot:valorant"));
        Assert.False(harness.HasBackgroundEntry("named", "riot:valorant"));
        harness.Tracker.CompleteOperation(countId, success: true);
    }

    [Fact]
    public async Task IsCountInBackground_TracksKeptAndDroppedCountsAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var isInBackground = typeof(CacheManagementService).GetMethod(
            "IsCountInBackground",
            BindingFlags.Instance | BindingFlags.Public,
            [typeof(Guid)]);
        Assert.NotNull(isInBackground);

        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, _, token) =>
        {
            countEntered.TrySetResult();
            await releaseCount.Task.WaitAsync(token);
            WriteCountOutput(launch, 4);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False((bool)isInBackground!.Invoke(harness.Service, [countId])!);
        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));
        Assert.True((bool)isInBackground.Invoke(harness.Service, [countId])!);

        releaseCount.TrySetResult();
        await harness.WaitForEndAsync(countId);

        // Reopen and read drops the background entry.
        await harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", CancellationToken.None, "valorant");
        CacheFileCountContractTests.Status(harness.Controller, countId);
        Assert.False((bool)isInBackground.Invoke(harness.Service, [countId])!);
    }

    [Fact]
    public async Task CountWatchFiringAtStartOrBetweenDatasources_LeavesNoSweepFileAndSkipsLaterLaunchAsync()
    {
        // 1. Count started while a download is already writing leaves no count_sweep_*.json.
        await using (var busyHarness = await CountRunHarness.CreateAsync(reportingTracker: true))
        {
            CacheScanGateHarness.MakeBusy(busyHarness.Snapshot);
            busyHarness.Rust.OnLaunch = (launch, _, _) =>
            {
                var sweepIndex = launch.ArgumentList.IndexOf("--sweep-file");
                if (sweepIndex >= 0)
                {
                    File.WriteAllText(launch.ArgumentList[sweepIndex + 1], "{\"files\":[]}");
                }
                WriteCountOutput(launch, 2);
                return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
            };

            await busyHarness.Service.CountNamedGameCacheFilesAsync(
                "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
            Assert.Empty(Directory.GetFiles(busyHarness.Paths.GetOperationsDirectory(), "count_sweep_*.json"));
            Assert.False(busyHarness.HasArmedSweep("named:riot:valorant"));
        }

        // 2. Watch fires mid-count while datasource 1 is running: datasource 1 writes its sweep file
        // after the watch disarmed, datasource 2 gets no --sweep-file, and the count's end check
        // deletes the late file so nothing remains when the count returns.
        await using (var midHarness = await CountRunHarness.CreateAsync(reportingTracker: true, "alpha", "beta"))
        {
            midHarness.Rust.OnLaunch = async (launch, _, _) =>
            {
                var sweepIndex = launch.ArgumentList.IndexOf("--sweep-file");
                if (launch.ArgumentList.Contains("alpha") && sweepIndex >= 0)
                {
                    var sweepPath = launch.ArgumentList[sweepIndex + 1];
                    CacheScanGateHarness.MakeBusy(midHarness.Snapshot);
                    await CacheScanDetectionPhaseTests.WaitUntilAsync(() => !midHarness.HasArmedSweep("named:riot:valorant"));
                    // Write the sweep file after the watch's own cleanup ran.
                    await File.WriteAllTextAsync(sweepPath, "{\"files\":[]}");
                }
                WriteCountOutput(launch, 2);
                return new ProcessExecutionResult { ExitCode = 0 };
            };

            await midHarness.Service.CountNamedGameCacheFilesAsync(
                "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);

            Assert.Equal(2, midHarness.Rust.Launches.Count);
            Assert.Contains("--sweep-file", midHarness.Rust.Launches[0].ArgumentList);
            Assert.DoesNotContain("--sweep-file", midHarness.Rust.Launches[1].ArgumentList);
            Assert.Empty(Directory.GetFiles(midHarness.Paths.GetOperationsDirectory(), "count_sweep_*.json"));
        }
    }

    [Fact]
    public async Task Removals_WaitBehindRunningPerGameCountWithCountAsBlockerAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, _, token) =>
        {
            countEntered.TrySetResult();
            await releaseCount.Task.WaitAsync(token);
            WriteCountOutput(launch, 4);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var gameRemoval = await harness.Queue.EnqueueAsync(
            OperationType.GameRemoval,
            ConflictScope.SteamGame(570),
            "Game Removal (Dota 2)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()),
            CancellationToken.None,
            OperationRequestKey.Plain,
            target: "Dota 2");
        var serviceRemoval = await harness.Queue.EnqueueAsync(
            OperationType.ServiceRemoval,
            ConflictScope.Service("steam"),
            "Service Removal (steam)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()),
            CancellationToken.None,
            OperationRequestKey.Plain,
            target: "steam");
        var logRemoval = await harness.Queue.EnqueueAsync(
            OperationType.LogRemoval,
            ConflictScope.Service("steam"),
            "Log Removal (steam)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()),
            CancellationToken.None,
            OperationRequestKey.Plain,
            target: "steam");

        foreach (var waiting in new[] { gameRemoval, serviceRemoval, logRemoval })
        {
            Assert.Equal(OperationStartStatus.Waiting, waiting.Status);
            var row = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == waiting.OperationId);
            Assert.Equal("cacheFileCount", row.BlockedByOperationType);
            Assert.Equal("Valorant", row.BlockedByTarget);
            harness.Tracker.CancelParkedOperation(waiting.OperationId);
        }

        releaseCount.TrySetResult();
        await harness.WaitForEndAsync(countId);
    }

    [Fact]
    public async Task GameAndServiceRemoval_AreNotParkedBehindUnmappedCountAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var unmappedCountId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: unmapped files",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "bulk", EntityKey = string.Empty, EntityName = "unmapped files" });

        var gameId = Guid.NewGuid();
        var gameResult = await harness.Queue.EnqueueAsync(
            OperationType.GameRemoval,
            ConflictScope.SteamGame(570),
            "Game Removal (Dota 2)",
            () => Task.FromResult<Guid?>(gameId),
            CancellationToken.None,
            OperationRequestKey.Plain,
            target: "Dota 2");
        Assert.Equal(OperationStartStatus.Started, gameResult.Status);
        Assert.Equal(gameId, gameResult.OperationId);

        var serviceId = Guid.NewGuid();
        var serviceResult = await harness.Queue.EnqueueAsync(
            OperationType.ServiceRemoval,
            ConflictScope.Service("blizzard"),
            "Service Removal (blizzard)",
            () => Task.FromResult<Guid?>(serviceId),
            CancellationToken.None,
            OperationRequestKey.Plain,
            target: "blizzard");
        Assert.Equal(OperationStartStatus.Started, serviceResult.Status);
        Assert.Equal(serviceId, serviceResult.OperationId);

        harness.Tracker.CompleteOperation(unmappedCountId, success: true);
    }

    [Fact]
    public async Task WriterEnded_DropsMatchingServiceFinishedAnswerClosesCardAndDropsUnreadGroupAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var riotCountId = await harness.FinishBackgroundCountAsync(
            () => harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", CancellationToken.None, "valorant"),
            8);

        // Ending a Blizzard game removal leaves the Riot answer intact.
        var blizzardRemoval = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (Diablo IV)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "blizzard:fenris", EntityName = "Diablo IV", Service = "blizzard" });
        await harness.CompleteAndAwaitHandlersAsync(blizzardRemoval);

        Assert.Equal(riotCountId, await harness.Service.FindBackgroundCountAsync("named", "riot:valorant"));
        Assert.Contains(harness.Tracker.GetRuns().Runs, run => run.OperationId == riotCountId && !run.Closed);

        // Ending a Riot game removal drops the answer, its _unreadCounts group, and closes its kept card.
        var riotRemoval = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (League)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:league", EntityName = "League", Service = "riot" });
        harness.Tracker.CompleteOperation(riotRemoval, success: true);
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => !harness.HasUnreadGroupFor(riotCountId));

        Assert.Null(harness.Service.GetCacheFileCount(riotCountId));
        Assert.DoesNotContain(harness.Tracker.GetRuns().Runs, run => run.OperationId == riotCountId && !run.Closed);

        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            WriteCountOutput(launch, 4);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };
        var nextRiotStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var nextRiotResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(nextRiotStart).Value);
        Assert.NotEqual(riotCountId, nextRiotResponse.OperationId);
        Assert.Null(nextRiotResponse.Background);
        await harness.WaitForEndAsync(nextRiotResponse.OperationId!.Value);

        // A global CacheClearing op with no metadata drops every finished background answer.
        var steamCountId = await harness.FinishBackgroundCountAsync(
            () => harness.Controller.StartGameCacheFileCountAsync(570, CancellationToken.None),
            11);

        var clearAll = harness.Tracker.RegisterOperation(
            OperationType.CacheClearing,
            "Cache Clear",
            new CancellationTokenSource());
        harness.Tracker.CompleteOperation(clearAll, success: true);
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => !harness.HasUnreadGroupFor(steamCountId));

        Assert.Null(await harness.Service.FindBackgroundCountAsync("steam", "570"));
        Assert.DoesNotContain(harness.Tracker.GetRuns().Runs, run => run.OperationId == steamCountId && !run.Closed);
    }

    [Fact]
    public async Task FinishedBackgroundCount_WithNewerServiceLogEntry_IsNotJoinedAndStartsNewCountAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var riotCountId = await harness.FinishBackgroundCountAsync(
            () => harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", CancellationToken.None, "valorant"),
            6);

        // A newer LogEntry of another service keeps the Riot answer valid.
        await using (var db = await harness.Contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Timestamp = DateTime.UtcNow,
                ClientIp = "10.0.0.5",
                Service = "blizzard",
                Method = "GET",
                Url = "/tpr/wow/data/1",
                StatusCode = 200,
                BytesServed = 1024,
                CacheStatus = "MISS",
                Datasource = "alpha"
            });
            await db.SaveChangesAsync();
        }
        Assert.Equal(riotCountId, await harness.Service.FindBackgroundCountAsync("named", "riot:valorant"));

        // A newer LogEntry of Riot invalidates the Riot answer and starts a new count.
        await using (var db = await harness.Contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Timestamp = DateTime.UtcNow,
                ClientIp = "10.0.0.5",
                Service = "riot",
                Method = "GET",
                Url = "/channels/public/bundles/1",
                StatusCode = 200,
                BytesServed = 1024,
                CacheStatus = "MISS",
                Datasource = "alpha"
            });
            await db.SaveChangesAsync();
        }

        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            WriteCountOutput(launch, 10);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };
        var nextStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var nextResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(nextStart).Value);
        Assert.NotEqual(riotCountId, nextResponse.OperationId);
        Assert.Null(nextResponse.Background);
        Assert.DoesNotContain(harness.Tracker.GetRuns().Runs, run => run.OperationId == riotCountId && !run.Closed);
        await harness.WaitForEndAsync(nextResponse.OperationId!.Value);

        // Xbox named count is invalidated by a newer wsus log entry (raw cache-hash service).
        await harness.FinishBackgroundCountAsync(
            () => harness.Controller.StartNamedGameCacheFileCountAsync("xbox", "Halo", CancellationToken.None, "9N1"),
            3);

        await using (var db = await harness.Contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Timestamp = DateTime.UtcNow,
                ClientIp = "10.0.0.5",
                Service = "wsus",
                Method = "GET",
                Url = "/filestreamingservice/files/1",
                StatusCode = 200,
                BytesServed = 1024,
                CacheStatus = "MISS",
                Datasource = "alpha"
            });
            await db.SaveChangesAsync();
        }
        Assert.Null(await harness.Service.FindBackgroundCountAsync("named", "xbox:9n1"));
    }

    [Fact]
    public async Task FinishedBackgroundCount_WhileSameServiceWriterActive_DoesNotJoinAndKeepsEntryAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var riotCountId = await harness.FinishBackgroundCountAsync(
            () => harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", CancellationToken.None, "valorant"),
            6);

        var activeRemoval = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (League)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:league", EntityName = "League", Service = "riot" });

        // Does not join while the same-service writer is active, and keeps the entry and kept card.
        Assert.Null(await harness.Service.FindBackgroundCountAsync("named", "riot:valorant"));
        Assert.True(harness.HasBackgroundEntry("named", "riot:valorant"));
        Assert.Contains(harness.Tracker.GetRuns().Runs, run => run.OperationId == riotCountId && !run.Closed);

        harness.Tracker.CompleteOperation(activeRemoval, success: true);
    }

    [Fact]
    public async Task ServiceAliasOverlap_BlocksServiceGameAndCorruptionRemovalsWithoutDedupingAliasesAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();

        // ConflictScope.Covers folds Xbox aliases (wsus/xboxlive/microsoft), Blizzard aliases, and Riot aliases.
        Assert.True(ConflictScope.Service("wsus").Covers(ConflictScope.NamedGame("xbox", "9n1"), "xbox"));
        Assert.True(ConflictScope.Service("xboxlive").Covers(ConflictScope.NamedGame("xbox", "9n1"), "xbox"));
        Assert.True(ConflictScope.Service("microsoft").Covers(ConflictScope.NamedGame("xbox", "9n1"), "xbox"));
        Assert.True(ConflictScope.Service("battlenet").Covers(ConflictScope.NamedGame("blizzard", "fenris"), "blizzard"));
        Assert.True(ConflictScope.Service("riotgames").Covers(ConflictScope.NamedGame("riot", "valorant"), "riot"));
        Assert.False(ConflictScope.Service("wsus").Covers(ConflictScope.NamedGame("riot", "valorant"), "riot"));

        // Active wsus service removal blocks an Xbox game removal and an xboxlive service removal (as serviceWideActive, not duplicate).
        var wsusRemoval = harness.Tracker.RegisterOperation(
            OperationType.ServiceRemoval,
            "Service Removal (wsus)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "service", EntityKey = "wsus", EntityName = "wsus" });
        var xboxGameConflict = await harness.ConflictChecker.CheckAsync(
            OperationType.GameRemoval, ConflictScope.NamedGame("xbox", "9n1"), CancellationToken.None);
        Assert.NotNull(xboxGameConflict);
        Assert.Equal("errors.conflict.serviceWideActive", xboxGameConflict!.StageKey);

        var xboxLiveServiceConflict = await harness.ConflictChecker.CheckAsync(
            OperationType.ServiceRemoval, ConflictScope.Service("xboxlive"), CancellationToken.None);
        Assert.NotNull(xboxLiveServiceConflict);
        Assert.Equal("errors.conflict.serviceWideActive", xboxLiveServiceConflict!.StageKey);
        harness.Tracker.CompleteOperation(wsusRemoval, success: true);

        // Active Xbox game removal blocks a wsus service removal and a wsus corruption removal.
        var xboxGameRemoval = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (Halo)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "xbox:9n1", EntityName = "Halo", Service = "xbox" });
        var wsusServiceConflict = await harness.ConflictChecker.CheckAsync(
            OperationType.ServiceRemoval, ConflictScope.Service("wsus"), CancellationToken.None);
        Assert.NotNull(wsusServiceConflict);
        Assert.Equal("errors.conflict.overlappingEntity", wsusServiceConflict!.StageKey);

        var wsusCorruptionConflict = await harness.ConflictChecker.CheckAsync(
            OperationType.CorruptionRemoval, ConflictScope.Service("wsus"), CancellationToken.None);
        Assert.NotNull(wsusCorruptionConflict);
        Assert.Equal("errors.conflict.overlappingEntity", wsusCorruptionConflict!.StageKey);
        harness.Tracker.CompleteOperation(xboxGameRemoval, success: true);

        // Active wsus corruption removal blocks an Xbox game removal.
        var wsusCorruption = harness.Tracker.RegisterOperation(
            OperationType.CorruptionRemoval,
            "Corruption Removal (wsus)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "service", EntityKey = "wsus", EntityName = "wsus" });
        var gameBehindCorruption = await harness.ConflictChecker.CheckAsync(
            OperationType.GameRemoval, ConflictScope.NamedGame("xbox", "9n1"), CancellationToken.None);
        Assert.NotNull(gameBehindCorruption);
        Assert.Equal("errors.conflict.serviceWideActive", gameBehindCorruption!.StageKey);
        harness.Tracker.CompleteOperation(wsusCorruption, success: true);
    }

    [Fact]
    public async Task FinishedBackgroundCount_WithNewerAliasedBlizzardOrRiotLogEntry_IsNotJoinedAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();

        await harness.FinishBackgroundCountAsync(
            () => harness.Controller.StartNamedGameCacheFileCountAsync("blizzard", "Diablo IV", CancellationToken.None, "fenris"),
            4);

        await using (var db = await harness.Contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Timestamp = DateTime.UtcNow,
                ClientIp = "10.0.0.5",
                Service = "battlenet",
                Method = "GET",
                Url = "/tpr/fenris/data/1",
                StatusCode = 200,
                BytesServed = 1024,
                CacheStatus = "MISS",
                Datasource = "alpha"
            });
            await db.SaveChangesAsync();
        }
        Assert.Null(await harness.Service.FindBackgroundCountAsync("named", "blizzard:fenris"));

        await harness.FinishBackgroundCountAsync(
            () => harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", CancellationToken.None, "valorant"),
            5);

        await using (var db = await harness.Contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Timestamp = DateTime.UtcNow,
                ClientIp = "10.0.0.5",
                Service = "riotgames",
                Method = "GET",
                Url = "/channels/public/bundles/2",
                StatusCode = 200,
                BytesServed = 1024,
                CacheStatus = "MISS",
                Datasource = "alpha"
            });
            await db.SaveChangesAsync();
        }
        Assert.Null(await harness.Service.FindBackgroundCountAsync("named", "riot:valorant"));
    }

    [Fact]
    public async Task WaitlistPromotion_KeepsLaterCountParkedOnUnrelatedTerminalAndAdmitsManualLogProcessingAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();

        var firstCount = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant", Service = "riot" },
            target: "Valorant");

        var removalStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingRemoval = await harness.Queue.EnqueueAsync(
            OperationType.GameRemoval,
            ConflictScope.SteamGame(570),
            "Game Removal (Dota 2)",
            () =>
            {
                var id = harness.Tracker.RegisterOperation(
                    OperationType.GameRemoval,
                    "Game Removal (Dota 2)",
                    new CancellationTokenSource(),
                    new RemovalMetrics { EntityKind = "steam", EntityKey = "570", EntityName = "Dota 2", Service = "steam" },
                    target: "Dota 2");
                removalStarted.TrySetResult(id);
                return Task.FromResult<Guid?>(id);
            },
            CancellationToken.None,
            OperationRequestKey.Plain,
            target: "Dota 2");
        Assert.Equal(OperationStartStatus.Waiting, waitingRemoval.Status);

        var laterCountStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingCount = await harness.Queue.EnqueueAsync(
            OperationType.CacheFileCount,
            ConflictScope.NamedGame("blizzard", "fenris"),
            "Cache file count: Diablo IV",
            () =>
            {
                var id = harness.Tracker.RegisterOperation(
                    OperationType.CacheFileCount,
                    "Cache file count: Diablo IV",
                    new CancellationTokenSource(),
                    new RemovalMetrics { EntityKind = "named", EntityKey = "blizzard:fenris", EntityName = "Diablo IV", Service = "blizzard" },
                    target: "Diablo IV");
                laterCountStarted.TrySetResult(id);
                return Task.FromResult<Guid?>(id);
            },
            CancellationToken.None,
            OperationRequestKey.Plain,
            target: "Diablo IV");
        Assert.Equal(OperationStartStatus.Waiting, waitingCount.Status);

        // An unrelated operation ending triggers PromoteEligibleAsync; the later count must stay parked behind the waiting removal.
        var unrelated = harness.Tracker.RegisterOperation(
            OperationType.GameImageFetch, "Game Image Fetch", new CancellationTokenSource());
        await harness.CompleteAndAwaitHandlersAsync(unrelated);
        // Synchronize behind PromoteEligibleAsync's gate by running a no-op locked section.
        await harness.Queue.RunLockedAsync(() => Task.FromResult(0), CancellationToken.None);
        Assert.False(laterCountStarted.Task.IsCompleted);
        Assert.Equal(OperationStatus.Waiting, harness.Tracker.GetOperation(waitingCount.OperationId)!.Status);

        // Ending the first count promotes the waiting removal first.
        harness.Tracker.CompleteOperation(firstCount, success: true);
        var promotedRemovalId = await removalStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        harness.Tracker.CompleteOperation(promotedRemovalId, success: true);
        var promotedCountId = await laterCountStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        harness.Tracker.CompleteOperation(promotedCountId, success: true);

        // Manual LogProcessing still starts beside a queued heavy scan (non-count admission is unchanged).
        var activeRemoval = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (Halo)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "xbox:9n1", EntityName = "Halo", Service = "xbox" });
        var waitingScan = await harness.Queue.EnqueueAsync(
            OperationType.GameDetection,
            ConflictScope.Bulk(),
            "Game Detection",
            () => Task.FromResult<Guid?>(Guid.NewGuid()),
            CancellationToken.None,
            new GameDetectionRequestKey(DetectionScanType.Full));
        Assert.Equal(OperationStartStatus.Waiting, waitingScan.Status);

        var logRunId = Guid.NewGuid();
        var logResult = await harness.Queue.EnqueueAsync(
            OperationType.LogProcessing,
            ConflictScope.Bulk(),
            "Log Processing",
            () => Task.FromResult<Guid?>(logRunId),
            CancellationToken.None,
            OperationRequestKey.Plain);
        Assert.Equal(OperationStartStatus.Started, logResult.Status);
        Assert.Equal(logRunId, logResult.OperationId);

        harness.Tracker.CancelParkedOperation(waitingScan.OperationId);
        harness.Tracker.CompleteOperation(activeRemoval, success: true);
    }

    internal static void WriteCountOutput(ProcessStartInfo launch, int filesFound)
    {
        var dashDash = launch.ArgumentList.IndexOf("--");
        var outputPath = launch.ArgumentList[dashDash + 4];
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllText(outputPath, $"{{\"cache_files_found\":{filesFound},\"bytes_found\":{filesFound * 1024}}}");
    }

    internal static void WriteRemovalOutput(ProcessStartInfo launch, int filesDeleted)
    {
        var dashDash = launch.ArgumentList.IndexOf("--");
        var outputPath = launch.ArgumentList[dashDash + 4];
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllText(
            outputPath,
            $"{{\"steam_app_id\":0,\"service_name\":\"test\",\"cache_files_deleted\":{filesDeleted},\"total_bytes_freed\":{filesDeleted * 1024},\"database_entries_deleted\":0,\"purge_urls\":[]}}");
    }

    internal sealed class CountRunHarness : IAsyncDisposable
    {
        private readonly string _root;
        private readonly ProcessManager _processManager;
        private readonly OperationRepairTests.RepairHarness _repairs;
        private readonly TestDatabase _database;
        private readonly IConfiguration _configuration;
        private readonly DatasourceCapabilityService _capability;
        private readonly GameCacheDetectionService _detection;
        private readonly ScheduledRunReporterTests.CapturingNotificationService _notifications;

        private CountRunHarness(
            string root,
            ProcessManager processManager,
            OperationRepairTests.RepairHarness repairs,
            TestDatabase database,
            IConfiguration configuration,
            AuthCredentialFormatTests.TempDirPathResolver paths,
            DatasourceService datasources,
            DatasourceCapabilityService capability,
            GameCacheDetectionService detection,
            ScheduledRunReporterTests.CapturingNotificationService notifications,
            OperationConflictChecker conflictChecker,
            OperationWaitlistService queue,
            DownloadSpeedSnapshot snapshot,
            RustSpeedTrackerService speedTracker,
            CacheScanGate gate,
            RecordingRustProcessHelper rust,
            CacheManagementService service,
            CacheController controller)
        {
            _root = root;
            _processManager = processManager;
            _repairs = repairs;
            _database = database;
            _configuration = configuration;
            _capability = capability;
            _detection = detection;
            _notifications = notifications;
            Paths = paths;
            Datasources = datasources;
            ConflictChecker = conflictChecker;
            Queue = queue;
            Snapshot = snapshot;
            SpeedTracker = speedTracker;
            Gate = gate;
            Rust = rust;
            Service = service;
            Controller = controller;
        }

        public AuthCredentialFormatTests.TempDirPathResolver Paths { get; }
        public DatasourceService Datasources { get; }
        public UnifiedOperationTracker Tracker => _repairs.Tracker;
        public OperationConflictChecker ConflictChecker { get; }
        public OperationWaitlistService Queue { get; }
        public DownloadSpeedSnapshot Snapshot { get; }
        public RustSpeedTrackerService SpeedTracker { get; }
        public CacheScanGate Gate { get; }
        public RecordingRustProcessHelper Rust { get; }
        public CacheManagementService Service { get; }
        public CacheController Controller { get; }
        public TestDbContextFactory Contexts => _database.Factory;

        public static async Task<CountRunHarness> CreateAsync(
            bool reportingTracker = false,
            params string[] datasourceNames)
        {
            var names = datasourceNames.Length == 0 ? ["alpha"] : datasourceNames;
            var root = Path.Combine(Path.GetTempPath(), "lm-count-bg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var paths = new AuthCredentialFormatTests.TempDirPathResolver(root);
            Directory.CreateDirectory(paths.GetOperationsDirectory());

            var settings = new Dictionary<string, string?>();
            for (var index = 0; index < names.Length; index++)
            {
                var name = names[index];
                var cachePath = Path.Combine(root, name, "cache");
                var logPath = Path.Combine(root, name, "logs");
                Directory.CreateDirectory(cachePath);
                Directory.CreateDirectory(logPath);
                File.WriteAllText(Path.Combine(logPath, "access.log"), string.Empty);
                settings[$"LanCache:DataSources:{index}:Name"] = name;
                settings[$"LanCache:DataSources:{index}:CachePath"] = cachePath;
                settings[$"LanCache:DataSources:{index}:LogPath"] = logPath;
                settings[$"LanCache:DataSources:{index}:Enabled"] = "true";
                settings[$"LanCache:DataSources:{index}:SchemeOverride"] = DatasourceSchemeOverrideValues.Monolithic;
            }

            foreach (var binary in new[]
                     {
                         paths.GetRustNamedGameRemoverPath("riot"),
                         paths.GetRustNamedGameRemoverPath("blizzard"),
                         paths.GetRustNamedGameRemoverPath("xbox"),
                         paths.GetRustSteamRemoverPath(),
                         paths.GetRustEpicRemoverPath(),
                         paths.GetRustServiceRemoverPath()
                     }.Distinct(StringComparer.Ordinal))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
                File.WriteAllText(binary, string.Empty);
            }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
            var capability = new DatasourceCapabilityService(datasources);
            var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var repairs = await OperationRepairTests.RepairHarness.CreateAsync(
                Path.Combine(root, "state"), processManager: processManager);
            var notifications = new ScheduledRunReporterTests.CapturingNotificationService();
            var database = await TestDatabase.CreateAsync();
            var conflictChecker = new OperationConflictChecker(
                repairs.Tracker, repairs.Owner, NullLogger<OperationConflictChecker>.Instance);
            var queue = new OperationWaitlistService(
                repairs.Tracker, conflictChecker, NullLogger<OperationWaitlistService>.Instance);

            var snapshot = new DownloadSpeedSnapshot();
            var speedTracker = CacheScanGateHarness.TrackerWith(snapshot, [], datasources: datasources);
            if (reportingTracker)
            {
                CacheScanGateHarness.SetField(speedTracker, "_reportDueUtc", DateTime.MaxValue);
            }
            var gate = CacheScanGateHarness.GateOver(speedTracker);
            var rust = new RecordingRustProcessHelper(processManager, paths, repairs.Tracker);

            var detection = new GameCacheDetectionService(
                NullLogger<GameCacheDetectionService>.Instance,
                paths,
                repairs.Owner,
                database.Factory,
                new GameCacheDetectionDataService(database.Factory, NullLogger<GameCacheDetectionDataService>.Instance),
                evictedDetectionPreservationService: null!,
                unknownGameResolutionService: null!,
                rust,
                notifications,
                datasources,
                capability,
                repairs.Tracker,
                gate,
                repairs.StateService,
                conflictChecker,
                new BattleNetMappingStartupResolveService(
                    new BattleNetMappingService(
                        database.Factory,
                        notifications,
                        repairs.Tracker,
                        NullLogger<BattleNetMappingService>.Instance),
                    NullLogger<BattleNetMappingStartupResolveService>.Instance));

            var service = BuildService(
                configuration, paths, rust, processManager, datasources, repairs.StateService,
                database.Factory, detection, repairs.Tracker, notifications, conflictChecker, capability, gate, repairs.Owner);

            var controller = new CacheController(
                cacheService: service,
                cacheClearingService: null!,
                corruptionDetectionService: null!,
                logger: NullLogger<CacheController>.Instance,
                pathResolver: paths,
                notifications: notifications,
                rustProcessHelper: rust,
                nginxLogRotationService: null!,
                operationTracker: repairs.Tracker,
                datasourceService: datasources,
                dbContextFactory: database.Factory,
                reconciliationService: null!,
                conflictChecker: conflictChecker,
                operationQueue: queue,
                capabilityService: capability,
                cacheScanGate: gate,
                cacheSizeScan: null!,
                operationStateService: repairs.Owner,
                stateService: repairs.StateService,
                services: null!);

            return new CountRunHarness(
                root,
                processManager,
                repairs,
                database,
                configuration,
                paths,
                datasources,
                capability,
                detection,
                notifications,
                conflictChecker,
                queue,
                snapshot,
                speedTracker,
                gate,
                rust,
                service,
                controller);
        }

        public CacheManagementService CreateFreshServiceInstance() =>
            BuildService(
                _configuration, Paths, Rust, _processManager, Datasources, _repairs.StateService,
                _database.Factory, _detection, _repairs.Tracker, _notifications, ConflictChecker, _capability, Gate, _repairs.Owner);

        private static CacheManagementService BuildService(
            IConfiguration configuration,
            IPathResolver paths,
            RustProcessHelper rust,
            ProcessManager processManager,
            DatasourceService datasources,
            IStateService stateService,
            IDbContextFactory<AppDbContext> contexts,
            GameCacheDetectionService detection,
            IUnifiedOperationTracker tracker,
            ISignalRNotificationService notifications,
            IOperationConflictChecker conflictChecker,
            DatasourceCapabilityService capability,
            CacheScanGate gate,
            OperationStateService operationState) =>
            new(
                configuration,
                NullLogger<CacheManagementService>.Instance,
                paths,
                rust,
                new NginxLogRotationService(
                    NullLogger<NginxLogRotationService>.Instance,
                    configuration,
                    processManager,
                    paths,
                    TimeProvider.System),
                datasources,
                stateService,
                contexts,
                detection,
                tracker,
                notifications,
                DispatchProxy.Create<ILancacheEnvFileReader, NullReturningProxy>(),
                conflictChecker,
                capability,
                gate,
                operationState,
                null!);

        public bool HasArmedSweep(string sweepKey)
        {
            var dict = CacheScanGateHarness.GetField(Service, "_armedSweeps")!;
            return (bool)dict.GetType().GetMethod("ContainsKey")!.Invoke(dict, [sweepKey])!;
        }

        public bool HasBackgroundEntry(string scopeKind, string scopeKey)
        {
            var dict = (ConcurrentDictionary<(string Kind, string Key), Guid>)
                CacheScanGateHarness.GetField(Service, "_backgroundCounts")!;
            return dict.ContainsKey((scopeKind, scopeKey));
        }

        public bool HasUnreadGroupFor(Guid operationId)
        {
            var unread = (List<List<Guid>>)CacheScanGateHarness.GetField(Service, "_unreadCounts")!;
            lock (unread)
            {
                return unread.Any(ids => ids.Contains(operationId));
            }
        }

        public async Task<OperationInfo> WaitForEndAsync(Guid operationId)
        {
            var timer = Stopwatch.StartNew();
            while (Tracker.GetOperation(operationId, followHandoff: true) is { CompletedAt: null })
            {
                Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), $"operation {operationId} did not finish");
                await Task.Delay(20);
            }

            return Tracker.GetOperation(operationId, followHandoff: true)!;
        }

        /// <summary>
        /// Starts a count, sends it to the background while its walk is held, then lets it finish
        /// with <paramref name="filesFound"/> files.
        /// </summary>
        public async Task<Guid> FinishBackgroundCountAsync(Func<Task<IActionResult>> startCount, int filesFound)
        {
            var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Rust.OnLaunch = async (launch, _, token) =>
            {
                countEntered.TrySetResult();
                await releaseCount.Task.WaitAsync(token);
                WriteCountOutput(launch, filesFound);
                return new ProcessExecutionResult { ExitCode = 0 };
            };

            var started = await startCount();
            var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
            await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsType<NoContentResult>(Controller.KeepCacheFileCountInBackground(countId));
            releaseCount.TrySetResult();
            await WaitForEndAsync(countId);
            return countId;
        }

        /// <summary>
        /// Completes an operation and returns once every terminal handler has run for it: the
        /// handlers run in subscription order on one worker, so one added after the service's own
        /// runs after the service has handled the ending.
        /// </summary>
        public async Task CompleteAndAwaitHandlersAsync(Guid operationId)
        {
            var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnTerminal(OperationInfo ended)
            {
                if (ended.Id == operationId)
                {
                    handled.TrySetResult();
                }
            }

            Tracker.OperationTerminal += OnTerminal;
            try
            {
                Tracker.CompleteOperation(operationId, success: true);
                await handled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                Tracker.OperationTerminal -= OnTerminal;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _repairs.DisposeAsync();
            _processManager.Dispose();
            await _database.DisposeAsync();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }

    internal sealed class RecordingRustProcessHelper(
        ProcessManager processManager,
        IPathResolver pathResolver,
        IUnifiedOperationTracker operationTracker)
        : RustProcessHelper(
            NullLogger<RustProcessHelper>.Instance,
            processManager,
            pathResolver,
            operationTracker)
    {
        public List<ProcessStartInfo> Launches { get; } = [];

        public Func<ProcessStartInfo, Func<RustProgressEvent, Task>?, CancellationToken, Task<ProcessExecutionResult>>? OnLaunch { get; set; }

        public override Task<ProcessExecutionResult> ExecuteTrackedProcessWithProgressEventsAsync(
            ProcessStartInfo launch,
            Guid? operationId,
            CancellationToken cancellationToken,
            Func<RustProgressEvent, Task>? onProgressEvent,
            string processLabel = "rust")
        {
            Launches.Add(launch);
            if (OnLaunch != null)
            {
                return OnLaunch(launch, onProgressEvent, cancellationToken);
            }

            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        }
    }
}
