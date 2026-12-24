using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The Log Removal card asks the service-count routes when it opens. Each route must answer inside the
/// browser's wait while something else holds the log files: a running log step, a log step waiting
/// behind another holder, or a background count of the same logs.
/// </summary>
public sealed class LogRemovalCountWaitTests
{
    /// <summary>How long the browser waits for an API answer before it gives up.</summary>
    private static readonly TimeSpan BrowserWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SignalWait = TimeSpan.FromSeconds(5);

    public enum LogsHolder
    {
        RunningStep,
        QueuedStep,
        BackgroundCount
    }

    [Theory]
    [InlineData(LogsHolder.RunningStep)]
    [InlineData(LogsHolder.QueuedStep)]
    [InlineData(LogsHolder.BackgroundCount)]
    public async Task ServiceCountRoutes_AnswerWhileTheLogsAreHeldAsync(LogsHolder holder)
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();
        var backgroundStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBackground = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
        {
            if (holder == LogsHolder.BackgroundCount && Interlocked.Increment(ref starts) == 1)
            {
                backgroundStarted.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await releaseBackground.Task.WaitAsync(cancellationToken);
            }

            await File.WriteAllTextAsync(launch.ArgumentList[2], "{\"service_counts\":{\"steam\":3}}", cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        LogFileLock? heldLock = null;
        Task<LogFileLock>? waitingStep = null;
        Task<Dictionary<string, long>>? background = null;
        switch (holder)
        {
            case LogsHolder.RunningStep:
                heldLock = await fixture.RepairOwner.LockLogFilesAsync(
                    operationId: null,
                    OperationType.GameRemoval,
                    LogFileLockKind.Rewrite,
                    CancellationToken.None);
                break;
            case LogsHolder.QueuedStep:
                // A log pass holds the files and a removal's rewrite waits behind it, so the step is queued.
                heldLock = await fixture.RepairOwner.LockLogFilesAsync(
                    operationId: null,
                    OperationType.LogProcessing,
                    LogFileLockKind.Ingest,
                    CancellationToken.None);
                waitingStep = fixture.RepairOwner.LockLogFilesAsync(
                    operationId: null,
                    OperationType.GameRemoval,
                    LogFileLockKind.Rewrite,
                    CancellationToken.None);
                Assert.False(waitingStep.IsCompleted);
                break;
            case LogsHolder.BackgroundCount:
                background = Task.Run(
                    () => fixture.CacheManagement.GetServiceLogCountsAsync(forceRefresh: false, CancellationToken.None));
                await backgroundStarted.Task.WaitAsync(BrowserWait);
                break;
        }

        Task<ActionResult<List<DatasourceServiceCountsResponse>>> byDatasource = Task.Run(
            () => fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None));
        Task<ActionResult<Dictionary<string, ulong>>> aggregate = Task.Run(
            () => fixture.Controller.GetServiceCountsAsync(CancellationToken.None));
        try
        {
            Task browserGivesUp = Task.Delay(BrowserWait);
            bool byDatasourceAnswered = await Task.WhenAny(byDatasource, browserGivesUp) == byDatasource;
            bool aggregateAnswered = await Task.WhenAny(aggregate, browserGivesUp) == aggregate;

            Assert.True(
                byDatasourceAnswered,
                $"GET /api/logs/service-counts/by-datasource was still waiting {BrowserWait.TotalSeconds:0} s after the Log Removal card asked while a {holder} held the log files, so the card stays on its spinner with every row hidden");
            Assert.True(
                aggregateAnswered,
                $"GET /api/logs/service-counts was still waiting {BrowserWait.TotalSeconds:0} s after it was asked while a {holder} held the log files");

            List<DatasourceServiceCountsResponse> rows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await byDatasource).Result).Value);
            Assert.Equal("alpha", Assert.Single(rows).Datasource);
            Exception? aggregateError = await Record.ExceptionAsync(() => aggregate);
            Assert.True(
                aggregateError is null or ServiceUnavailableException,
                $"GET /api/logs/service-counts ended with {aggregateError?.GetType().Name} instead of counts or a 503");
        }
        finally
        {
            releaseBackground.TrySetResult();
            if (heldLock is not null)
            {
                await heldLock.DisposeAsync();
            }
            if (waitingStep is not null)
            {
                await (await waitingStep.WaitAsync(BrowserWait)).DisposeAsync();
            }

            await Record.ExceptionAsync(() => Task.WhenAll(
                byDatasource,
                aggregate,
                background ?? Task.CompletedTask).WaitAsync(BrowserWait));
        }
    }

    [Fact]
    public async Task SlowZeroLinePositionCount_SendsAtMostOneEventAndDoesNotRepeatAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), string.Empty, CancellationToken.None);
        var countStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.RustHelper.CountHandler = async (_, cancellationToken) =>
        {
            countStarted.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            return new LogLineCountResult(0, 0, new Dictionary<string, long>());
        };

        try
        {
            IActionResult reply = await fixture.Controller
                .GetLogPositionsAsync(CancellationToken.None)
                .WaitAsync(BrowserWait);
            List<DatasourceLogPositionResponse> rows = Assert.IsType<List<DatasourceLogPositionResponse>>(
                Assert.IsType<OkObjectResult>(reply).Value);
            DatasourceLogPositionResponse row = Assert.Single(rows);
            Assert.True(row.TotalLinesUnknown);
            Assert.True(countStarted.Task.IsCompleted);
            Assert.True(fixture.Notifications.Sent(SignalREvents.ServiceCountsChanged).Count <= 1);
            Assert.Single(fixture.RustHelper.CountRequests);
        }
        finally
        {
            releaseCount.TrySetResult();
        }
    }

    [Fact]
    public async Task PositionReadWithStalledSiblingMount_ReturnsZeroForHealthyDatasourceOnSecondReadAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: true);
        await File.WriteAllTextAsync(Path.Combine(fixture.BetaLogPath, "access.log"), string.Empty, CancellationToken.None);
        fixture.RustHelper.CountHandler = (logsPath, _) => Task.FromResult(
            logsPath == fixture.BetaLogPath
                ? new LogLineCountResult(0, 0, new Dictionary<string, long>())
                : new LogLineCountResult(5, 1, new Dictionary<string, long> { ["access.log"] = 5 }));

        var mount = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var priorRequest = new CancellationTokenSource();
        Task<int> stalledAsk = LogMount.AwaitAsync(() =>
        {
            blocked.TrySetResult();
            return mount.Task;
        }, fixture.AlphaLogPath, priorRequest.Token);
        try
        {
            await blocked.Task.WaitAsync(SignalWait);
            await priorRequest.CancelAsync();
            await Record.ExceptionAsync(() => stalledAsk.WaitAsync(SignalWait));

            IActionResult firstReply = await fixture.Controller
                .GetLogPositionsAsync(CancellationToken.None)
                .WaitAsync(BrowserWait);
            List<DatasourceLogPositionResponse> firstRows = Assert.IsType<List<DatasourceLogPositionResponse>>(
                Assert.IsType<OkObjectResult>(firstReply).Value);
            Assert.True(firstRows.Single(row => row.Datasource == "alpha").TotalLinesUnknown);

            IActionResult secondReply = await fixture.Controller
                .GetLogPositionsAsync(CancellationToken.None)
                .WaitAsync(BrowserWait);
            List<DatasourceLogPositionResponse> secondRows = Assert.IsType<List<DatasourceLogPositionResponse>>(
                Assert.IsType<OkObjectResult>(secondReply).Value);
            DatasourceLogPositionResponse alphaSecond = secondRows.Single(row => row.Datasource == "alpha");
            DatasourceLogPositionResponse betaSecond = secondRows.Single(row => row.Datasource == "beta");
            Assert.True(alphaSecond.TotalLinesUnknown);
            Assert.False(betaSecond.TotalLinesUnknown);
            Assert.Equal(0, betaSecond.TotalLines);
            Assert.Empty(fixture.Notifications.Sent(SignalREvents.ServiceCountsChanged));
        }
        finally
        {
            mount.TrySetResult(1);
        }
    }

    [Fact]
    public async Task ResetToBeginning_KeepsStoredTotalSoSlowCountDoesNotHideItAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetLogPosition("alpha", 17);
        fixture.State.SetLogTotalLines("alpha", 41);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.RustHelper.CountHandler = async (_, cancellationToken) =>
        {
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            return new LogLineCountResult(41, 1, new Dictionary<string, long> { ["access.log"] = 41 });
        };

        try
        {
            IActionResult resetReply = await fixture.Controller
                .ResetDatasourceLogPositionAsync("alpha", new UpdateLogPositionRequest { Position = 0 })
                .WaitAsync(SignalWait);
            Assert.IsType<OkObjectResult>(resetReply);

            IActionResult positionsReply = await fixture.Controller
                .GetLogPositionsAsync(CancellationToken.None)
                .WaitAsync(SignalWait);
            List<DatasourceLogPositionResponse> rows = Assert.IsType<List<DatasourceLogPositionResponse>>(
                Assert.IsType<OkObjectResult>(positionsReply).Value);
            DatasourceLogPositionResponse row = Assert.Single(rows);
            Assert.Equal(0, row.Position);
            Assert.Equal(41, row.TotalLines);
            Assert.False(row.TotalLinesUnknown);
            Assert.Empty(fixture.RustHelper.CountRequests);
        }
        finally
        {
            releaseCount.TrySetResult();
        }
    }

    [Fact]
    public async Task ResetToEndWaitingBehindCount_LetsLivePassesRunThenEndsAtLastLineAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetLogPosition("alpha", 7);
        fixture.State.SetLogTotalLines("alpha", 7);
        long lines = 7;
        var countStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.RustHelper.CountHandler = async (_, cancellationToken) =>
        {
            countStarted.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            long snapshot = Volatile.Read(ref lines);
            return new LogLineCountResult(
                snapshot,
                1,
                new Dictionary<string, long> { ["access.log"] = snapshot });
        };

        LogFileLock? readLock = await fixture.RepairOwner.LockLogFilesAsync(
            operationId: null,
            OperationType.LogProcessing,
            LogFileLockKind.Read,
            CancellationToken.None);
        Task<IActionResult>? resetTask = null;
        try
        {
            resetTask = fixture.Controller.ResetDatasourceLogPositionAsync(
                "alpha",
                new UpdateLogPositionRequest { Position = 1 });
            await CacheScanDetectionPhaseTests.WaitUntilAsync(
                () => (int)CacheScanGateHarness.GetField(fixture.RepairOwner, "_logStepWaiters")! > 0);

            // While the reset waits behind Read, no hidden run exists and live passes go on.
            Assert.False(fixture.Processor.IsProcessing);
            Assert.Empty(fixture.Tracker.GetActiveOperations());

            using var liveCts = new CancellationTokenSource();
            Guid liveId = fixture.Tracker.RegisterOperation(
                OperationType.LogProcessing,
                "Live log pass",
                liveCts,
                liveIngest: true);
            try
            {
                await using LogFileLock liveLock = await fixture.RepairOwner.LockLogFilesAsync(
                    liveId,
                    OperationType.LogProcessing,
                    LogFileLockKind.Ingest,
                    CancellationToken.None).WaitAsync(SignalWait);
                Volatile.Write(ref lines, 12);
            }
            finally
            {
                fixture.Tracker.CompleteOperation(liveId, success: true);
            }

            await readLock.DisposeAsync();
            readLock = null;

            await countStarted.Task.WaitAsync(SignalWait);
            // Once the reset holds Rows and counts, the hidden LogProcessing run blocks Process and Reposition.
            Assert.Contains(
                fixture.Tracker.GetActiveOperations(),
                op => op.Type == OperationType.LogProcessing && op.Notice?.Mode == NotificationMode.Hidden);
            OperationConflictResponse? conflict = await fixture.Checker.CheckAsync(
                OperationType.LogProcessing,
                ConflictScope.Bulk(),
                CancellationToken.None);
            Assert.NotNull(conflict);
            Assert.Equal(nameof(OperationType.LogProcessing), conflict!.ActiveOperationType);

            releaseCount.TrySetResult();
            IActionResult resetReply = await resetTask.WaitAsync(SignalWait);
            Assert.IsType<OkObjectResult>(resetReply);
            Assert.Equal(12, fixture.State.GetLogPosition("alpha"));
            Assert.Equal(12, fixture.State.GetLogTotalLines("alpha"));
            Assert.False(fixture.Processor.IsProcessing);
            Assert.Empty(fixture.Tracker.GetActiveOperations());
        }
        finally
        {
            releaseCount.TrySetResult();
            if (readLock is not null)
            {
                await readLock.DisposeAsync();
            }
            if (resetTask is not null)
            {
                await Record.ExceptionAsync(() => resetTask.WaitAsync(SignalWait));
            }
        }
    }

    [Fact]
    public async Task RewriteWaitingBehindCount_RunsAfterCountFreesFilesAndNextReadCountsAgainAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
        {
            int start = Interlocked.Increment(ref starts);
            if (start == 1)
            {
                firstStarted.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await releaseFirst.Task.WaitAsync(cancellationToken);
                await File.WriteAllTextAsync(launch.ArgumentList[2], "{\"service_counts\":{\"steam\":10}}", cancellationToken);
            }
            else
            {
                await File.WriteAllTextAsync(launch.ArgumentList[2], "{\"service_counts\":{\"steam\":4}}", cancellationToken);
            }

            return new ProcessExecutionResult { ExitCode = 0 };
        };

        Task<ActionResult<List<DatasourceServiceCountsResponse>>> firstRead =
            fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
        Task<LogFileLock>? rewriteTask = null;
        LogFileLock? rewriteLock = null;
        try
        {
            await firstStarted.Task.WaitAsync(SignalWait);
            rewriteTask = fixture.RepairOwner.LockLogFilesAsync(
                operationId: null,
                OperationType.GameRemoval,
                LogFileLockKind.Rewrite,
                CancellationToken.None);
            await CacheScanDetectionPhaseTests.WaitUntilAsync(
                () => (int)CacheScanGateHarness.GetField(fixture.RepairOwner, "_logStepWaiters")! > 0);

            Task stepBecameActive = fixture.RepairOwner.WaitForLogStepAsync(active: true, CancellationToken.None);
            Assert.False(stepBecameActive.IsCompleted);
            Assert.False(rewriteTask.IsCompleted);

            releaseFirst.TrySetResult();
            rewriteLock = await rewriteTask.WaitAsync(SignalWait);
            List<DatasourceServiceCountsResponse> firstRows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await firstRead.WaitAsync(SignalWait)).Result).Value);
            Assert.Equal(10UL, Assert.Single(firstRows).ServiceCounts["steam"]);

            await rewriteLock.DisposeAsync();
            rewriteLock = null;

            ActionResult<List<DatasourceServiceCountsResponse>> secondReply = await fixture.Controller
                .GetServiceCountsByDatasourceAsync(CancellationToken.None)
                .WaitAsync(SignalWait);
            List<DatasourceServiceCountsResponse> secondRows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>(secondReply.Result).Value);
            Assert.Equal(4UL, Assert.Single(secondRows).ServiceCounts["steam"]);
            Assert.Equal(2, starts);
        }
        finally
        {
            releaseFirst.TrySetResult();
            if (rewriteLock is not null)
            {
                await rewriteLock.DisposeAsync();
            }
            if (rewriteTask is not null)
            {
                await Record.ExceptionAsync(async () =>
                {
                    await using LogFileLock acquired = await rewriteTask.WaitAsync(SignalWait);
                });
            }
            await Record.ExceptionAsync(() => firstRead.WaitAsync(SignalWait));
        }
    }

    [Fact]
    public async Task ClosingPageAndRereadingBeforeOldChildEnds_SharesOneNewCountAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();
        var child1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var child1Canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChild1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
        {
            int start = Interlocked.Increment(ref starts);
            if (start == 1)
            {
                child1Started.TrySetResult();
                using CancellationTokenRegistration reg = cancellationToken.Register(() => child1Canceled.TrySetResult());
                // TaskCompletionSource.Task takes no token; ignore cancellation so the old child stays alive until released.
                await WaitWithoutCallerTokenAsync(releaseChild1);
                await File.WriteAllTextAsync(launch.ArgumentList[2], "{\"service_counts\":{\"steam\":1}}", cancellationToken);
            }
            else
            {
                await File.WriteAllTextAsync(launch.ArgumentList[2], "{\"service_counts\":{\"steam\":9}}", cancellationToken);
            }

            return new ProcessExecutionResult { ExitCode = 0 };
        };

        using var page1Cts = new CancellationTokenSource();
        Task<ActionResult<List<DatasourceServiceCountsResponse>>> page1 =
            fixture.Controller.GetServiceCountsByDatasourceAsync(page1Cts.Token);
        Task<ActionResult<List<DatasourceServiceCountsResponse>>>? page2 = null;
        Task<ActionResult<List<DatasourceServiceCountsResponse>>>? page3 = null;
        try
        {
            await child1Started.Task.WaitAsync(SignalWait);
            await page1Cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => page1.WaitAsync(SignalWait));
            await child1Canceled.Task.WaitAsync(SignalWait);

            page2 = fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
            page3 = fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
            releaseChild1.TrySetResult();

            List<DatasourceServiceCountsResponse> rows2 = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await page2.WaitAsync(SignalWait)).Result).Value);
            List<DatasourceServiceCountsResponse> rows3 = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await page3.WaitAsync(SignalWait)).Result).Value);
            Assert.Equal(9UL, Assert.Single(rows2).ServiceCounts["steam"]);
            Assert.Equal(9UL, Assert.Single(rows3).ServiceCounts["steam"]);
            Assert.Equal(2, starts);
        }
        finally
        {
            releaseChild1.TrySetResult();
            await Record.ExceptionAsync(() => Task.WhenAll(
                page1,
                page2 ?? Task.CompletedTask,
                page3 ?? Task.CompletedTask).WaitAsync(SignalWait));
        }
    }

    [Fact]
    public async Task HeldLogs_TwoQueuedReadersShareOneCountAndOneEventAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool childTokenCanceled = false;
        int starts = 0;
        fixture.Notifications.OnInvoked = (method, args) =>
        {
            if (method.Name == nameof(ISignalRNotificationService.NotifyAllAsync)
                && (string?)args[0] == SignalREvents.ServiceCountsChanged)
            {
                eventSent.TrySetResult();
            }
        };
        fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
        {
            Interlocked.Increment(ref starts);
            using CancellationTokenRegistration reg = cancellationToken.Register(() => childTokenCanceled = true);
            childStarted.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseChild.Task.WaitAsync(cancellationToken);
            await File.WriteAllTextAsync(launch.ArgumentList[2], "{\"service_counts\":{\"steam\":5}}", cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        LogFileLock? heldStep = await fixture.RepairOwner.LockLogFilesAsync(
            operationId: null,
            OperationType.GameRemoval,
            LogFileLockKind.Rewrite,
            CancellationToken.None);
        Task<ActionResult<List<DatasourceServiceCountsResponse>>>? followUp1 = null;
        Task<ActionResult<Dictionary<string, ulong>>>? followUp2 = null;
        Task<ActionResult<List<DatasourceServiceCountsResponse>>>? closingPage = null;
        try
        {
            Task<ActionResult<List<DatasourceServiceCountsResponse>>> queuedByDatasource =
                fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
            Task<ActionResult<Dictionary<string, ulong>>> queuedAggregate =
                fixture.Controller.GetServiceCountsAsync(CancellationToken.None);

            List<DatasourceServiceCountsResponse> queuedRows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await queuedByDatasource.WaitAsync(BrowserWait)).Result).Value);
            Assert.True(Assert.Single(queuedRows).CountQueued);
            ServiceUnavailableException aggregateQueued = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => queuedAggregate.WaitAsync(BrowserWait));
            Assert.Equal("errors.logs.countQueued", aggregateQueued.StageKey);
            Assert.Empty(fixture.Notifications.Sent(SignalREvents.ServiceCountsChanged));

            await heldStep.DisposeAsync();
            heldStep = null;

            await eventSent.Task.WaitAsync(SignalWait);
            await childStarted.Task.WaitAsync(SignalWait);

            // Closing the only active follow-up page does not cancel the count because readers were told Queued.
            using var closingCts = new CancellationTokenSource();
            closingPage = fixture.Controller.GetServiceCountsByDatasourceAsync(closingCts.Token);
            await closingCts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => closingPage.WaitAsync(SignalWait));
            Assert.False(childTokenCanceled);

            followUp1 = fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
            followUp2 = fixture.Controller.GetServiceCountsAsync(CancellationToken.None);

            releaseChild.TrySetResult();

            List<DatasourceServiceCountsResponse> rows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await followUp1.WaitAsync(SignalWait)).Result).Value);
            Dictionary<string, ulong> aggregate = Assert.IsType<Dictionary<string, ulong>>(
                Assert.IsType<OkObjectResult>((await followUp2.WaitAsync(SignalWait)).Result).Value);
            Assert.Equal(5UL, Assert.Single(rows).ServiceCounts["steam"]);
            Assert.Equal(5UL, aggregate["steam"]);
            Assert.Equal(1, starts);
            Assert.Single(fixture.Notifications.Sent(SignalREvents.ServiceCountsChanged));
        }
        finally
        {
            releaseChild.TrySetResult();
            if (heldStep is not null)
            {
                await heldStep.DisposeAsync();
            }
            await Record.ExceptionAsync(() => Task.WhenAll(
                closingPage ?? Task.CompletedTask,
                followUp1 ?? Task.CompletedTask,
                followUp2 ?? Task.CompletedTask).WaitAsync(SignalWait));
        }
    }

    [Fact]
    public async Task HeldLogs_SlowFailingCountWithQueuedReadersSendsOneEventAndRetryRecountsAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        fixture.Notifications.OnInvoked = (method, args) =>
        {
            if (method.Name == nameof(ISignalRNotificationService.NotifyAllAsync)
                && (string?)args[0] == SignalREvents.ServiceCountsChanged)
            {
                eventSent.TrySetResult();
            }
        };
        fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
        {
            int start = Interlocked.Increment(ref starts);
            if (start == 1)
            {
                firstStarted.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await releaseFirst.Task.WaitAsync(cancellationToken);
                return new ProcessExecutionResult { ExitCode = 1, Error = "count failed" };
            }

            await File.WriteAllTextAsync(launch.ArgumentList[2], "{\"service_counts\":{\"steam\":8}}", cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        LogFileLock? heldStep = await fixture.RepairOwner.LockLogFilesAsync(
            operationId: null,
            OperationType.GameRemoval,
            LogFileLockKind.Rewrite,
            CancellationToken.None);
        Task<ActionResult<List<DatasourceServiceCountsResponse>>>? followUp1 = null;
        Task<ActionResult<List<DatasourceServiceCountsResponse>>>? followUp2 = null;
        try
        {
            Task<ActionResult<List<DatasourceServiceCountsResponse>>> queued1 =
                fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
            Task<ActionResult<List<DatasourceServiceCountsResponse>>> queued2 =
                fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
            Assert.True(Assert.Single(Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await queued1.WaitAsync(BrowserWait)).Result).Value)).CountQueued);
            Assert.True(Assert.Single(Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await queued2.WaitAsync(BrowserWait)).Result).Value)).CountQueued);

            await heldStep.DisposeAsync();
            heldStep = null;

            await eventSent.Task.WaitAsync(SignalWait);
            await firstStarted.Task.WaitAsync(SignalWait);

            followUp1 = fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
            followUp2 = fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
            releaseFirst.TrySetResult();

            Assert.True(Assert.Single(Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await followUp1.WaitAsync(SignalWait)).Result).Value)).CountFailed);
            Assert.True(Assert.Single(Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await followUp2.WaitAsync(SignalWait)).Result).Value)).CountFailed);
            Assert.Equal(1, starts);
            Assert.Single(fixture.Notifications.Sent(SignalREvents.ServiceCountsChanged));

            ActionResult<List<DatasourceServiceCountsResponse>> retryReply = await fixture.Controller
                .GetServiceCountsByDatasourceAsync(CancellationToken.None)
                .WaitAsync(SignalWait);
            List<DatasourceServiceCountsResponse> retryRows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>(retryReply.Result).Value);
            Assert.Equal(8UL, Assert.Single(retryRows).ServiceCounts["steam"]);
            Assert.Equal(2, starts);
        }
        finally
        {
            releaseFirst.TrySetResult();
            if (heldStep is not null)
            {
                await heldStep.DisposeAsync();
            }
            await Record.ExceptionAsync(() => Task.WhenAll(
                followUp1 ?? Task.CompletedTask,
                followUp2 ?? Task.CompletedTask).WaitAsync(SignalWait));
        }
    }

    [Fact]
    public async Task InvalidateDuringRunningCount_SharesAnswerAndStartsNoSecondCountAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
        {
            Interlocked.Increment(ref starts);
            childStarted.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseChild.Task.WaitAsync(cancellationToken);
            await File.WriteAllTextAsync(launch.ArgumentList[2], "{\"service_counts\":{\"steam\":7}}", cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        Task<ActionResult<List<DatasourceServiceCountsResponse>>> firstRead =
            fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
        Task<ActionResult<List<DatasourceServiceCountsResponse>>>? secondRead = null;
        try
        {
            await childStarted.Task.WaitAsync(SignalWait);
            await fixture.CacheManagement.InvalidateServiceCountsAsync().WaitAsync(SignalWait);
            secondRead = fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
            releaseChild.TrySetResult();

            List<DatasourceServiceCountsResponse> firstRows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await firstRead.WaitAsync(SignalWait)).Result).Value);
            List<DatasourceServiceCountsResponse> secondRows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await secondRead.WaitAsync(SignalWait)).Result).Value);
            Assert.Equal(7UL, Assert.Single(firstRows).ServiceCounts["steam"]);
            Assert.Equal(7UL, Assert.Single(secondRows).ServiceCounts["steam"]);
            Assert.Equal(1, starts);
        }
        finally
        {
            releaseChild.TrySetResult();
            await Record.ExceptionAsync(() => Task.WhenAll(
                firstRead,
                secondRead ?? Task.CompletedTask).WaitAsync(SignalWait));
        }
    }

    [Fact]
    public async Task AppStopDuringCountWait_EndsWaitFreesLockAndSendsNothingAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();
        var lifetime = new OperationRepairTests.HostLifetime();
        CacheScanGateHarness.SetField(fixture.RepairOwner, "_applicationLifetime", lifetime);

        LogFileLock? heldStep = await fixture.RepairOwner.LockLogFilesAsync(
            operationId: null,
            OperationType.GameRemoval,
            LogFileLockKind.Rewrite,
            CancellationToken.None);
        try
        {
            Task<ActionResult<List<DatasourceServiceCountsResponse>>> waitingRead =
                fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
            lifetime.StopApplication();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingRead.WaitAsync(SignalWait));
            Assert.Empty(fixture.Notifications.Sent(SignalREvents.ServiceCountsChanged));

            await heldStep.DisposeAsync();
            heldStep = null;

            // The stopped wait freed _logCountLock and Read, so another lock holder can acquire Read immediately.
            SemaphoreSlim countLock = (SemaphoreSlim)typeof(CacheManagementService)
                .GetField("_logCountLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(fixture.CacheManagement)!;
            Assert.Equal(1, countLock.CurrentCount);
            await using LogFileLock readLock = await fixture.RepairOwner.LockLogFilesAsync(
                operationId: null,
                OperationType.LogProcessing,
                LogFileLockKind.Read,
                CancellationToken.None).WaitAsync(SignalWait);
        }
        finally
        {
            if (heldStep is not null)
            {
                await heldStep.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task APassStartedWhileAResetWaitsBehindACountReadsTheNewPositionAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetLogPosition("alpha", 7);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(12, 1, new Dictionary<string, long> { ["access.log"] = 12 }));

        LogFileLock count = await fixture.RepairOwner.LockLogFilesAsync(
            operationId: null,
            OperationType.LogProcessing,
            LogFileLockKind.Read,
            CancellationToken.None);
        Task<IActionResult> reset = fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha",
            new UpdateLogPositionRequest { Position = 1 });
        await CacheScanDetectionPhaseTests.WaitUntilAsync(
            () => (int)CacheScanGateHarness.GetField(fixture.RepairOwner, "_logStepWaiters")! > 0);

        using var passCts = new CancellationTokenSource();
        Guid passId = fixture.Tracker.RegisterOperation(
            OperationType.LogProcessing,
            "Log Processing",
            passCts);
        Task<LogFileLock> pass = fixture.RepairOwner.LockLogFilesAsync(
            passId,
            OperationType.LogProcessing,
            LogFileLockKind.Ingest,
            CancellationToken.None);
        Assert.False(pass.IsCompleted, "the pass started from the position the person had just asked to skip");

        await count.DisposeAsync();
        await using LogFileLock passLock = await pass.WaitAsync(SignalWait);
        Assert.Equal(12, fixture.State.GetLogPosition("alpha"));
        Assert.IsType<OkObjectResult>(await reset.WaitAsync(SignalWait));
        fixture.Tracker.CompleteOperation(passId, success: true);
    }

    private static Task WaitWithoutCallerTokenAsync(TaskCompletionSource signal) =>
        signal.Task.WaitAsync(SignalWait);
}
