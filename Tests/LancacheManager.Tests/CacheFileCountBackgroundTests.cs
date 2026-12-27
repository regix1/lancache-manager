using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies background cache file counts, per-datasource key-index reuse across count and removal,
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
        harness.Rust.OnLaunch = async (launch, _, cancellationToken) =>
        {
            countEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            WriteCountOutput(launch, 6);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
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
        harness.Rust.OnLaunch = async (launch, _, cancellationToken) =>
        {
            countEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            WriteCountOutput(launch, 5);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var firstStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
        var firstResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(firstStart).Value);
        var countId = firstResponse.OperationId!.Value;
        Assert.Null(firstResponse.Background);
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));

        var secondStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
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
            () => harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", "valorant"),
            7);

        // Reopen: joins the finished background count without consuming its answer.
        var joinStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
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
            "riot", "Valorant", "valorant");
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
        harness.Rust.OnLaunch = async (_, _, cancellationToken) =>
        {
            countEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            throw new InvalidOperationException("simulated count failure");
        };

        var firstStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(firstStart).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));

        releaseCount.TrySetResult();
        var ended = await harness.WaitForEndAsync(countId);
        Assert.Equal(OperationStatus.Failed, ended.Status);

        var joinStart = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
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
            "riot", "Valorant", "valorant");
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
        harness.Rust.OnLaunch = async (launch, onProgressEvent, cancellationToken) =>
        {
            var dashDash = launch.ArgumentList.IndexOf("--");
            var progressPath = launch.ArgumentList[dashDash + 5];
            Directory.CreateDirectory(Path.GetDirectoryName(progressPath)!);
            await File.WriteAllTextAsync(
                progressPath,
                """{"status":"running","stageKey":"signalr.gameRemove.cache.sweeping","percentComplete":45,"context":{"count":12}}""",
                cancellationToken);
            if (onProgressEvent != null)
            {
                await onProgressEvent(new RustProgressEvent { Event = "progress", StageKey = "signalr.gameRemove.cache.sweeping" });
            }

            tickPublished.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            WriteCountOutput(launch, 12);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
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
        harness.Rust.OnLaunch = async (launch, _, cancellationToken) =>
        {
            countEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            WriteCountOutput(launch, 4);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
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
            "riot", "Valorant", "valorant");
        var queued = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(started).Value);
        Assert.Equal(OperationStartStatus.Queued, queued.Status);
        var waitingId = queued.OperationId;

        var waitingRow = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == waitingId);
        Assert.Equal(RunVisibility.Hidden, waitingRow.Visibility);
        Assert.Equal("Valorant", waitingRow.Target);

        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, _, cancellationToken) =>
        {
            countEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            WriteCountOutput(launch, 3);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        harness.Tracker.CompleteOperation(removalBlocker, success: true);
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The queue links the waiting card to the count it started, and then ends the card.
        await CacheScanDetectionPhaseTests.WaitForTerminalAsync(harness.Tracker, waitingId);

        OperationInfo? promoted = harness.Tracker.GetOperation(waitingId, followHandoff: true);
        Assert.NotNull(promoted);
        Assert.NotEqual(waitingId, promoted!.Id);
        OperationRun promotedRow = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == promoted.Id);
        Assert.Equal(RunVisibility.Hidden, promotedRow.Visibility);
        Assert.Equal("Valorant", promotedRow.Target);

        releaseCount.TrySetResult();
        await harness.WaitForEndAsync(promoted.Id);
    }

    [Fact]
    public async Task KeepCacheFileCountInBackground_AfterCountFinishedAndStatusReadWithin30Seconds_Returns204AndReopenJoinsUntilExpiryAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            WriteCountOutput(launch, 5);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await harness.WaitForEndAsync(countId);

        // First status read consumes the unread entry and moves it to the 30-second recently-read list.
        var firstRead = CacheFileCountContractTests.Status(harness.Controller, countId);
        Assert.False(firstRead.IsProcessing);
        Assert.Equal(5, firstRead.CacheFilesFound);
        Assert.NotNull(firstRead.ExpiresAt);

        // Clicking Count in background within 30 seconds answers 204 without raising a card for an ended run.
        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));
        Assert.True(harness.HasBackgroundEntry("named", "riot:valorant"));
        var row = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == countId);
        Assert.Equal(RunVisibility.Hidden, row.Visibility);

        // Reopening within the stored hour joins the kept answer without launching a second count.
        var launchesBeforeReopen = harness.Rust.Launches.Count;
        var reopened = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
        var joinedResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(reopened).Value);
        Assert.Equal(countId, joinedResponse.OperationId);
        Assert.True(joinedResponse.Background);
        Assert.Equal(launchesBeforeReopen, harness.Rust.Launches.Count);

        var joinedStatus = CacheFileCountContractTests.Status(harness.Controller, countId);
        Assert.False(joinedStatus.IsProcessing);
        Assert.Equal(5, joinedStatus.CacheFilesFound);
        Assert.Equal(firstRead.ExpiresAt, joinedStatus.ExpiresAt);
    }

    [Fact]
    public async Task RestoreRecentlyReadCount_RestoresWithin30SecondWindowAndExpiresAfterSeededExpiryAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();

        // Within the 30-second window, RestoreRecentlyReadCount restores the answer.
        var freshId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant" },
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "Valorant");
        harness.Service.PublishCount(new CacheManagementService.CacheFileCountState(
            freshId, null, 4, 4096, null));
        harness.Tracker.CompleteOperation(freshId, success: true);

        Assert.Equal(4, CacheFileCountContractTests.Status(harness.Controller, freshId).CacheFilesFound);
        Assert.True(harness.Service.RestoreRecentlyReadCount(freshId, freshId));
        Assert.Equal(4, harness.Service.GetCacheFileCount(freshId)?.CacheFilesFound);

        // With a seeded past expiry, the answer is not retained and cannot be restored or backgrounded.
        var expiredId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant" },
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "Valorant");
        harness.Service.PublishCount(new CacheManagementService.CacheFileCountState(
            expiredId, null, 9, 9216, null, ExpiresAt: DateTime.UtcNow.AddSeconds(-5)));
        harness.Tracker.CompleteOperation(expiredId, success: true);

        Assert.Equal(9, CacheFileCountContractTests.Status(harness.Controller, expiredId).CacheFilesFound);
        Assert.False(harness.Service.RestoreRecentlyReadCount(expiredId, expiredId));
        var conflict = Assert.Throws<ConflictException>(() =>
            harness.Controller.KeepCacheFileCountInBackground(expiredId));
        Assert.Equal("errors.cache.countNotRunning", conflict.StageKey);
    }

    [Fact]
    public async Task RecordParkedCountTarget_AfterWaitingRowAlreadyCompleted_LeavesMapEmptyAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var waitingId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued,
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "Valorant");
        harness.Tracker.CompleteOperation(waitingId, success: true);

        harness.Service.RecordParkedCountTarget(waitingId, ConflictScope.NamedGame("riot", "valorant"));

        var parkedTargets = (ConcurrentDictionary<Guid, ConflictScope>)
            CacheScanGateHarness.GetField(harness.Service, "_parkedCountTargets")!;
        Assert.Empty(parkedTargets);
    }

    [Fact]
    public async Task KeepCacheFileCountInBackground_WhileQueued_PromotesWithoutUnpolledCancelAndRejoinsAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        CacheScanGateHarness.SetField(harness.Service, "_countPollLimit", TimeSpan.FromMilliseconds(160));

        var removalBlocker = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (Valorant)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant", Service = "riot" });

        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, _, cancellationToken) =>
        {
            countEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            WriteCountOutput(launch, 6);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
        var queued = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(started).Value);
        Assert.Equal(OperationStartStatus.Queued, queued.Status);
        var waitingId = queued.OperationId;

        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(waitingId));
        var waitingRow = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == waitingId);
        Assert.Equal(RunVisibility.Card, waitingRow.Visibility);

        var parkedTargets = (ConcurrentDictionary<Guid, ConflictScope>)
            CacheScanGateHarness.GetField(harness.Service, "_parkedCountTargets")!;

        try
        {
            harness.Tracker.CompleteOperation(removalBlocker, success: true);
            await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // The queue links the waiting card to the count it started, and then ends the card.
            await CacheScanDetectionPhaseTests.WaitForTerminalAsync(harness.Tracker, waitingId);

            Assert.False(parkedTargets.ContainsKey(waitingId));
            var promoted = harness.Tracker.GetOperation(waitingId, followHandoff: true);
            Assert.NotNull(promoted);
            Assert.NotEqual(waitingId, promoted!.Id);
            Assert.True(harness.Service.IsCountInBackground(promoted.Id));

            var promotedRow = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == promoted.Id);
            Assert.Equal(RunVisibility.Card, promotedRow.Visibility);

            // Wait past the unpolled poll limit without polling status; the promoted count must keep running.
            await Task.Delay(TimeSpan.FromMilliseconds(400));
            var stillRunning = harness.Tracker.GetOperation(promoted.Id);
            Assert.NotNull(stillRunning);
            Assert.Null(stillRunning!.CompletedAt);
            Assert.False(stillRunning.Canceled);
            Assert.NotEqual(OperationStatus.Canceling, stillRunning.Status);

            releaseCount.TrySetResult();
            var ended = await harness.WaitForEndAsync(promoted.Id);
            Assert.Equal(OperationStatus.Completed, ended.Status);

            var rejoined = await harness.Controller.StartNamedGameCacheFileCountAsync(
                "riot", "Valorant", "valorant");
            var rejoinedResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(rejoined).Value);
            Assert.Equal(waitingId, rejoinedResponse.OperationId);
            Assert.True(rejoinedResponse.Background);
            Assert.Equal(6, CacheFileCountContractTests.Status(harness.Controller, waitingId).CacheFilesFound);
        }
        finally
        {
            releaseCount.TrySetResult();
            harness.Tracker.CompleteOperation(removalBlocker, success: true);
        }
    }

    [Fact]
    public async Task GetCacheFileCountStatus_ReturnsStoredExpiresAtAndRemovalPathForEveryCountKindAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var detectorBinary = harness.Paths.GetRustGameDetectorPath();
        Directory.CreateDirectory(Path.GetDirectoryName(detectorBinary)!);
        await File.WriteAllTextAsync(detectorBinary, string.Empty);

        // 1. Logged service count: ExpiresAt is null while running, matches stored value once finished, RemovalPath is Logged ("logged").
        await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(harness.Contexts, "riot", "/channels/riot.bundle");
        var loggedEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, _, cancellationToken) =>
        {
            loggedEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseLogged.Task.WaitAsync(cancellationToken);
            WriteCountOutput(launch, 4);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var loggedStart = await harness.Controller.StartServiceCacheFileCountAsync("riot");
        var loggedId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(loggedStart).Value).OperationId!.Value;
        await loggedEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var runningStatus = CacheFileCountContractTests.Status(harness.Controller, loggedId);
        Assert.True(runningStatus.IsProcessing);
        Assert.Null(runningStatus.ExpiresAt);
        Assert.Null(runningStatus.RemovalPath);

        releaseLogged.TrySetResult();
        await harness.WaitForEndAsync(loggedId);
        var storedLogged = ((ConcurrentDictionary<Guid, CacheManagementService.CacheFileCountState>)
            CacheScanGateHarness.GetField(harness.Service, "_cacheFileCounts")!)[loggedId];
        var loggedStatus = CacheFileCountContractTests.Status(harness.Controller, loggedId);
        Assert.False(loggedStatus.IsProcessing);
        Assert.Equal(storedLogged.ExpiresAt, loggedStatus.ExpiresAt);
        Assert.NotNull(loggedStatus.ExpiresAt);
        Assert.Equal(ServiceRemovalPath.Logged, loggedStatus.RemovalPath);
        Assert.Contains("\"removalPath\":\"logged\"", JsonSerializer.Serialize(loggedStatus, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        // 2. No-log service count in Thorough: RemovalPath is NoLog ("noLog") and ExpiresAt matches stored value.
        harness.Rust.OnLaunch = async (launch, _, _) =>
        {
            var reportPath = UnmappedFileRemovalTests.Run.QuotedArgument(launch, 1);
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            await File.WriteAllTextAsync(
                reportPath,
                """{"indexed_cache_files":2,"scanned_files":2,"scanned_bytes":2048,"unmapped_eligible":[{"service":"epic","file_count":2,"total_bytes":2048,"sample_urls":[]}]}""",
                CancellationToken.None);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var noLogStart = await harness.Controller.StartServiceCacheFileCountAsync("epic");
        var noLogId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(noLogStart).Value).OperationId!.Value;
        await harness.WaitForEndAsync(noLogId);
        var storedNoLog = ((ConcurrentDictionary<Guid, CacheManagementService.CacheFileCountState>)
            CacheScanGateHarness.GetField(harness.Service, "_cacheFileCounts")!)[noLogId];
        var noLogStatus = CacheFileCountContractTests.Status(harness.Controller, noLogId);
        Assert.Equal(storedNoLog.ExpiresAt, noLogStatus.ExpiresAt);
        Assert.NotNull(noLogStatus.ExpiresAt);
        Assert.Equal(ServiceRemovalPath.NoLog, noLogStatus.RemovalPath);
        Assert.Contains("\"removalPath\":\"noLog\"", JsonSerializer.Serialize(noLogStatus, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        // 3. Game count: ExpiresAt matches stored value and RemovalPath is null.
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            WriteCountOutput(launch, 3);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        var gameStart = await harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", "valorant");
        var gameId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(gameStart).Value).OperationId!.Value;
        await harness.WaitForEndAsync(gameId);
        var storedGame = ((ConcurrentDictionary<Guid, CacheManagementService.CacheFileCountState>)
            CacheScanGateHarness.GetField(harness.Service, "_cacheFileCounts")!)[gameId];
        var gameStatus = CacheFileCountContractTests.Status(harness.Controller, gameId);
        Assert.Equal(storedGame.ExpiresAt, gameStatus.ExpiresAt);
        Assert.Null(gameStatus.RemovalPath);

        // 4. Unscoped unmapped count: ExpiresAt matches stored value and RemovalPath is null.
        harness.Rust.OnLaunch = async (launch, _, _) =>
        {
            var reportPath = UnmappedFileRemovalTests.Run.QuotedArgument(launch, 1);
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            await File.WriteAllTextAsync(
                reportPath,
                """{"indexed_cache_files":5,"scanned_files":5,"scanned_bytes":5120,"unmapped_eligible":[{"service":"steam","file_count":3,"total_bytes":3072,"sample_urls":[]}]}""",
                CancellationToken.None);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var unmappedStart = await harness.Controller.StartUnmappedCacheFileCountAsync();
        var unmappedId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(unmappedStart).Value).OperationId!.Value;
        await harness.WaitForEndAsync(unmappedId);
        var storedUnmapped = ((ConcurrentDictionary<Guid, CacheManagementService.CacheFileCountState>)
            CacheScanGateHarness.GetField(harness.Service, "_cacheFileCounts")!)[unmappedId];
        var unmappedStatus = CacheFileCountContractTests.Status(harness.Controller, unmappedId);
        Assert.Equal(storedUnmapped.ExpiresAt, unmappedStatus.ExpiresAt);
        Assert.Null(unmappedStatus.RemovalPath);
    }

    [Fact]
    public async Task QueuedCacheFileCount_BackgroundedBeforePromotion_RaisesCardAndClearsParkedTargetOnCancelAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var removalBlocker = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (Valorant)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant", Service = "riot" });

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
        var queued = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(started).Value);
        Assert.Equal(OperationStartStatus.Queued, queued.Status);

        var parkedTargets = (ConcurrentDictionary<Guid, ConflictScope>)
            CacheScanGateHarness.GetField(harness.Service, "_parkedCountTargets")!;
        Assert.True(parkedTargets.ContainsKey(queued.OperationId));

        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(queued.OperationId));
        var waitingRow = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == queued.OperationId);
        Assert.Equal(RunVisibility.Card, waitingRow.Visibility);
        Assert.True(harness.HasBackgroundEntry("named", "riot:valorant"));

        harness.Tracker.CancelParkedOperation(queued.OperationId);
        Assert.False(parkedTargets.ContainsKey(queued.OperationId));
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
        harness.Rust.OnLaunch = async (launch, _, cancellationToken) =>
        {
            countEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            WriteCountOutput(launch, 8);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
        var queued = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(started).Value);
        Assert.Equal(OperationStartStatus.Queued, queued.Status);
        var waitingId = queued.OperationId;

        // Once the queue promotes the count, the route accepts the original waiting id.
        harness.Tracker.CompleteOperation(removalBlocker, success: true);
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The queue links the waiting card to the count it started, and then ends the card.
        await CacheScanDetectionPhaseTests.WaitForTerminalAsync(harness.Tracker, waitingId);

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
            "riot", "Valorant", "valorant");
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
    public async Task TwoDatasources_BothDeletesReuseSweepFileBeforeLogStepsRunAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: true, "alpha", "beta");
        var events = new List<string>();
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            if (launch.ArgumentList.Contains("--count-only"))
            {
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
        Assert.All(harness.Rust.Launches, launch =>
        {
            Assert.Contains("--key-index", launch.ArgumentList);
            Assert.DoesNotContain("--sweep-file", launch.ArgumentList);
        });

        harness.Rust.Launches.Clear();
        await RemovalRepairHarness.RemoveNamedGameTrackedAsync(
            harness.Service,
            harness.Tracker,
            harness.Notifications,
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
        Assert.Contains("--key-index", harness.Rust.Launches[0].ArgumentList);
        Assert.Contains("--key-index", harness.Rust.Launches[1].ArgumentList);
        Assert.All(harness.Rust.Launches, launch => Assert.DoesNotContain("--sweep-file", launch.ArgumentList));
        Assert.Equal(new[] { "delete:alpha", "delete:beta", "post-log-tick", "post-log-tick" }, events);
    }

    [Fact]
    public async Task BackgroundedAnswer_SurvivesMoreThanMaxUnreadForegroundPublishesAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var backgroundId = await harness.FinishBackgroundCountAsync(
            () => harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", "valorant"),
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
            "riot", "Valorant", "valorant");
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
        harness.Rust.OnLaunch = async (launch, _, cancellationToken) =>
        {
            countEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            WriteCountOutput(launch, 11);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // First background, then reopen while still running (marks joined), then background a second time.
        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));
        var joined = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
        Assert.True(Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(joined).Value).Background);
        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));

        releaseCount.TrySetResult();
        await harness.WaitForEndAsync(countId);

        // Simulated in-flight poll from the dialog that just clicked Count in background a second time.
        var inFlightPoll = CacheFileCountContractTests.Status(harness.Controller, countId);
        Assert.Equal(11, inFlightPoll.CacheFilesFound);

        // Reopening must still join and show the answer.
        var reopened = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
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
        harness.Rust.OnLaunch = async (launch, _, cancellationToken) =>
        {
            countEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            WriteCountOutput(launch, 4);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False((bool)isInBackground!.Invoke(harness.Service, [countId])!);
        Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));
        Assert.True((bool)isInBackground.Invoke(harness.Service, [countId])!);

        releaseCount.TrySetResult();
        await harness.WaitForEndAsync(countId);

        // Reopen and read drops the background entry.
        await harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", "valorant");
        CacheFileCountContractTests.Status(harness.Controller, countId);
        Assert.False((bool)isInBackground.Invoke(harness.Service, [countId])!);
    }

    [Fact]
    public async Task Removals_WaitBehindRunningPerGameCountWithCountAsBlockerAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, _, cancellationToken) =>
        {
            countEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            WriteCountOutput(launch, 4);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var gameRemoval = await harness.Queue.EnqueueAsync(
            OperationType.GameRemoval,
            ConflictScope.SteamGame(570),
            "Game Removal (Dota 2)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()),
            OperationRequestKey.Plain,
            target: "Dota 2");
        var serviceRemoval = await harness.Queue.EnqueueAsync(
            OperationType.ServiceRemoval,
            ConflictScope.Service("steam"),
            "Service Removal (steam)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()),
            OperationRequestKey.Plain,
            target: "steam");
        var logRemoval = await harness.Queue.EnqueueAsync(
            OperationType.LogRemoval,
            ConflictScope.Service("steam"),
            "Log Removal (steam)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()),
            new LogRemovalRequestKey("default"),
            target: "steam");

        foreach (var waiting in new[] { gameRemoval, serviceRemoval, logRemoval })
        {
            Assert.Equal(OperationStartStatus.Queued, waiting.Status);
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
            () => harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", "valorant"),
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
            "riot", "Valorant", "valorant");
        var nextRiotResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(nextRiotStart).Value);
        Assert.NotEqual(riotCountId, nextRiotResponse.OperationId);
        Assert.Null(nextRiotResponse.Background);
        await harness.WaitForEndAsync(nextRiotResponse.OperationId!.Value);

        // A global CacheClearing op with no metadata drops every finished background answer.
        var steamCountId = await harness.FinishBackgroundCountAsync(
            () => harness.Controller.StartGameCacheFileCountAsync(570),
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
            () => harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", "valorant"),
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
            "riot", "Valorant", "valorant");
        var nextResponse = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(nextStart).Value);
        Assert.NotEqual(riotCountId, nextResponse.OperationId);
        Assert.Null(nextResponse.Background);
        Assert.DoesNotContain(harness.Tracker.GetRuns().Runs, run => run.OperationId == riotCountId && !run.Closed);
        await harness.WaitForEndAsync(nextResponse.OperationId!.Value);

        // Xbox named count is invalidated by a newer wsus log entry (raw cache-hash service).
        await harness.FinishBackgroundCountAsync(
            () => harness.Controller.StartNamedGameCacheFileCountAsync("xbox", "Halo", "9N1"),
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
            () => harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", "valorant"),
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
            () => harness.Controller.StartNamedGameCacheFileCountAsync("blizzard", "Diablo IV", "fenris"),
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
            () => harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", "valorant"),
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
            OperationRequestKey.Plain,
            target: "Dota 2");
        Assert.Equal(OperationStartStatus.Queued, waitingRemoval.Status);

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
            OperationRequestKey.Plain,
            target: "Diablo IV");
        Assert.Equal(OperationStartStatus.Queued, waitingCount.Status);

        // An unrelated operation ending triggers PromoteEligibleAsync; the later count must stay parked behind the waiting removal.
        var unrelated = harness.Tracker.RegisterOperation(
            OperationType.GameImageFetch, "Game Image Fetch", new CancellationTokenSource());
        await harness.CompleteAndAwaitHandlersAsync(unrelated);
        // Synchronize behind PromoteEligibleAsync's gate by running a no-op locked section.
        await harness.Queue.RunLockedAsync(() => Task.FromResult(0), CancellationToken.None);
        Assert.False(laterCountStarted.Task.IsCompleted);
        Assert.Equal(OperationStatus.Queued, harness.Tracker.GetOperation(waitingCount.OperationId)!.Status);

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
            new GameDetectionRequestKey(DetectionScanType.Full));
        Assert.Equal(OperationStartStatus.Queued, waitingScan.Status);

        var logRunId = Guid.NewGuid();
        var logResult = await harness.Queue.EnqueueAsync(
            OperationType.LogProcessing,
            ConflictScope.Bulk(),
            "Log Processing",
            () => Task.FromResult<Guid?>(logRunId),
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
            IPathResolver paths,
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
            CacheManagementService service)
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
            Controller = CreateController();
        }

        public IPathResolver Paths { get; }
        public DatasourceService Datasources { get; }
        public UnifiedOperationTracker Tracker => _repairs.Tracker;
        public GameCacheDetectionService Detection => _detection;
        public DatasourceCapabilityService Capability => _capability;
        public IStateService StateService => _repairs.StateService;
        public ScheduledRunReporterTests.CapturingNotificationService Notifications => _notifications;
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
            // Redirect Rust binary lookups under this harness's temp directory so parallel test
            // classes creating placeholder binaries never overwrite another test's live script in
            // AppContext.BaseDirectory/rust-processor.
            var paths = DispatchProxy.Create<IPathResolver, CountPathResolver>();
            var countPaths = (CountPathResolver)(object)paths;
            countPaths.Inner = new AuthCredentialFormatTests.TempDirPathResolver(root);
            countPaths.RustBinariesDirectory = Path.Combine(root, "rust-processor");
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
                service);
        }

        private static readonly IServiceProvider EmptyServices = new ServiceCollection().BuildServiceProvider();

        public CacheController CreateController(IServiceProvider? services = null, IOperationWaitlist? queue = null) =>
            new(
                cacheService: Service,
                cacheClearingService: null!,
                corruptionDetectionService: null!,
                logger: NullLogger<CacheController>.Instance,
                pathResolver: Paths,
                notifications: _notifications,
                rustProcessHelper: Rust,
                nginxLogRotationService: null!,
                operationTracker: _repairs.Tracker,
                datasourceService: Datasources,
                dbContextFactory: _database.Factory,
                reconciliationService: null!,
                conflictChecker: ConflictChecker,
                operationQueue: queue ?? Queue,
                capabilityService: _capability,
                cacheScanGate: Gate,
                cacheSizeScan: null!,
                operationStateService: _repairs.Owner,
                stateService: _repairs.StateService,
                services: services ?? EmptyServices);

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
                new UnmappedFileRemovalTests.ScriptedImporter());

        public void ConfigureCountAndRemovalStandIn()
        {
            Rust.OnLaunch = (launch, _, _) =>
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
        }

        public bool HasBackgroundEntry(string scopeKind, string scopeKey)
        {
            var dict = (ConcurrentDictionary<(string Kind, string Key), Guid>)
                CacheScanGateHarness.GetField(Service, "_backgroundCounts")!;
            return dict.ContainsKey((scopeKind, scopeKey));
        }

        public bool HasUnreadGroupFor(Guid operationId)
        {
            var unread = (List<(List<Guid> AnswerIds, string? Service)>)CacheScanGateHarness.GetField(Service, "_unreadCounts")!;
            lock (unread)
            {
                return unread.Any(entry => entry.AnswerIds.Contains(operationId));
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
            Rust.OnLaunch = async (launch, _, cancellationToken) =>
            {
                countEntered.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await releaseCount.Task.WaitAsync(cancellationToken);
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

        internal class CountPathResolver : DispatchProxy
        {
            public IPathResolver Inner { get; set; } = null!;
            public string RustBinariesDirectory { get; set; } = string.Empty;

            /// <summary>Runs before each path is answered, with the name of the method that asked for it.</summary>
            public Action<string>? OnResolve { get; set; }

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                ArgumentNullException.ThrowIfNull(targetMethod);
                OnResolve?.Invoke(targetMethod.Name);
                object? result;
                try
                {
                    result = targetMethod.Invoke(Inner, args);
                }
                catch (TargetInvocationException ex) when (ex.InnerException is not null)
                {
                    ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                    throw;
                }

                if (targetMethod.Name.StartsWith("GetRust", StringComparison.Ordinal)
                    && result is string binaryPath
                    && !string.IsNullOrEmpty(binaryPath))
                {
                    return Path.Combine(RustBinariesDirectory, Path.GetFileName(binaryPath));
                }

                return result;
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
            Func<RustProgressEvent, Task>? onProgressEvent,
            string processLabel = "rust",
            CancellationToken cancellationToken = default)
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
