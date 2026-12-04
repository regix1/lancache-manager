using System.Diagnostics;
using System.Runtime.Versioning;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// Unit tests for synchronous completion notification on <see cref="UnifiedOperationTracker"/>
/// and the cache-file count background/stop controller routes.
/// </summary>
public sealed class CacheFileCountRouteTests
{
    [Fact]
    public void OperationCompleting_RunsSynchronouslyWhileOperationIsStillActive()
    {
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var writerId = tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (Valorant)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant", Service = "riot" });

        var invoked = false;
        var activeDuringHandler = false;
        tracker.OperationCompleting += completing =>
        {
            if (completing.Id == writerId)
            {
                invoked = true;
                activeDuringHandler = tracker.GetActiveOperations().Any(op => op.Id == writerId);
            }
        };

        tracker.CompleteOperation(writerId, success: true);

        Assert.True(invoked);
        Assert.True(activeDuringHandler);
        Assert.DoesNotContain(tracker.GetActiveOperations(), op => op.Id == writerId);
    }

    [Fact]
    public void OperationCompleting_ThrowingHandlerIsContainedAndCompletionFinishes()
    {
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var writerId = tracker.RegisterOperation(
            OperationType.ServiceRemoval,
            "Service Removal (riot)",
            new CancellationTokenSource());

        tracker.OperationCompleting += _ => throw new InvalidOperationException("Simulated handler fault");

        tracker.CompleteOperation(writerId, success: true);

        var completed = tracker.GetOperation(writerId);
        Assert.NotNull(completed);
        Assert.Equal(OperationStatus.Completed, completed!.Status);
        Assert.DoesNotContain(tracker.GetActiveOperations(), op => op.Id == writerId);
    }

    [Fact]
    public void ShowCard_ForCompletedHiddenCount_ReturnsFalseWithoutPublishing()
    {
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var countId = tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant" },
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "Valorant");

        tracker.CompleteOperation(countId, success: true);
        var before = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == countId);
        Assert.Equal(RunVisibility.Hidden, before.Visibility);

        var shown = tracker.ShowCard(countId);

        Assert.False(shown);
        var after = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == countId);
        Assert.Equal(RunVisibility.Hidden, after.Visibility);
        Assert.Equal(before.Revision, after.Revision);
    }

    [Fact]
    public async Task KeepCacheFileCountInBackground_ForCompletedCount_ThrowsConflictWithoutRecordingBackgroundEntryAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            WriteCountOutput(launch, 3);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await harness.WaitForEndAsync(countId);

        var conflict = Assert.Throws<ConflictException>(() =>
            harness.Controller.KeepCacheFileCountInBackground(countId));
        Assert.Equal("errors.cache.countNotRunning", conflict.StageKey);
        Assert.False(harness.HasBackgroundEntry("named", "riot:valorant"));
        var row = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == countId);
        Assert.Equal(RunVisibility.Hidden, row.Visibility);
    }

    [Fact]
    public async Task StopCacheFileCount_LeavesBackgroundedCountRunningCancelsUnbackgroundedCountAndIgnoresOtherOperationsAsync()
    {
        // Non-count operations must never be canceled by the count-stop route.
        await using (var nonCountHarness = await CountRunHarness.CreateAsync())
        {
            var removalId = nonCountHarness.Tracker.RegisterOperation(
                OperationType.GameRemoval,
                "Game Removal (Valorant)",
                new CancellationTokenSource());
            try
            {
                Assert.IsType<NoContentResult>(nonCountHarness.Controller.StopCacheFileCount(removalId));
                var removal = nonCountHarness.Tracker.GetOperation(removalId);
                Assert.NotNull(removal);
                Assert.Equal(OperationStatus.Running, removal!.Status);
                Assert.False(removal.Canceled);
            }
            finally
            {
                nonCountHarness.Tracker.CompleteOperation(removalId, success: true);
            }
        }

        foreach (var backgrounded in new[] { true, false })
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

            var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
                "riot", "Valorant", CancellationToken.None, "valorant");
            var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
            await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                if (backgrounded)
                {
                    Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));
                }

                Assert.IsType<NoContentResult>(harness.Controller.StopCacheFileCount(countId));
                if (backgrounded)
                {
                    var live = harness.Tracker.GetOperation(countId);
                    Assert.NotNull(live);
                    Assert.Null(live!.CompletedAt);
                    Assert.False(live.Canceled);
                }

                releaseCount.TrySetResult();
                var ended = await harness.WaitForEndAsync(countId);
                Assert.Equal(backgrounded ? OperationStatus.Completed : OperationStatus.Canceled, ended.Status);
            }
            finally
            {
                releaseCount.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task CompleteOperation_CalledTwice_FiresOperationCompletingOnceAndPreservesNewerBackgroundCountAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var writerId = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (League)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:league", EntityName = "League", Service = "riot" });

        var completingCalls = 0;
        void OnCompleting(OperationInfo op)
        {
            if (op.Id == writerId)
            {
                Interlocked.Increment(ref completingCalls);
            }
        }

        harness.Tracker.OperationCompleting += OnCompleting;
        try
        {
            harness.Tracker.CompleteOperation(writerId, success: true);
            Assert.Equal(1, Volatile.Read(ref completingCalls));

            var countId = await harness.FinishBackgroundCountAsync(
                () => harness.Controller.StartNamedGameCacheFileCountAsync("riot", "Valorant", CancellationToken.None, "valorant"),
                5);
            Assert.True(harness.HasBackgroundEntry("named", "riot:valorant"));

            // A duplicate completion call (such as after ForceKillAsync) must neither re-fire
            // OperationCompleting nor evict the newer background count published afterward.
            harness.Tracker.CompleteOperation(writerId, success: false, error: "Force killed");

            Assert.Equal(1, Volatile.Read(ref completingCalls));
            Assert.True(harness.HasBackgroundEntry("named", "riot:valorant"));
            Assert.Equal(countId, await harness.Service.FindBackgroundCountAsync("named", "riot:valorant"));
            Assert.Equal(5, CacheFileCountContractTests.Status(harness.Controller, countId).CacheFilesFound);
        }
        finally
        {
            harness.Tracker.OperationCompleting -= OnCompleting;
        }
    }

    [Fact]
    public void ShowCard_ForCancelingOrCanceledHiddenCount_ReturnsFalseWithoutPublishing()
    {
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var countId = tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant" },
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "Valorant");

        Assert.Equal(OperationCancelResult.Requested, tracker.CancelOperation(countId));
        var cancelingRow = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == countId);
        Assert.Equal(RunVisibility.Hidden, cancelingRow.Visibility);

        Assert.False(tracker.ShowCard(countId));
        var afterCanceling = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == countId);
        Assert.Equal(RunVisibility.Hidden, afterCanceling.Visibility);
        Assert.Equal(cancelingRow.Revision, afterCanceling.Revision);

        tracker.CompleteOperation(countId, success: false, canceled: true);
        var canceledRow = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == countId);
        Assert.False(tracker.ShowCard(countId));
        var afterCanceled = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == countId);
        Assert.Equal(RunVisibility.Hidden, afterCanceled.Visibility);
        Assert.Equal(canceledRow.Revision, afterCanceled.Revision);
    }

    [Fact]
    public async Task StopCacheFileCount_BeforeKeepInBackgroundWhileUnwinding_RefusesBackgroundingWithNoCardAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUnwind = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (_, _, token) =>
        {
            countEntered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                cancelObserved.TrySetResult();
                await releaseUnwind.Task;
                throw;
            }

            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        try
        {
            Assert.IsType<NoContentResult>(harness.Controller.StopCacheFileCount(countId));
            await cancelObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var conflict = Assert.Throws<ConflictException>(() =>
                harness.Controller.KeepCacheFileCountInBackground(countId));
            Assert.Equal("errors.cache.countNotRunning", conflict.StageKey);
            Assert.False(harness.HasBackgroundEntry("named", "riot:valorant"));
            var row = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == countId);
            Assert.Equal(RunVisibility.Hidden, row.Visibility);

            releaseUnwind.TrySetResult();
            var ended = await harness.WaitForEndAsync(countId);
            Assert.Equal(OperationStatus.Canceled, ended.Status);
            Assert.Null(await harness.Service.FindBackgroundCountAsync("named", "riot:valorant"));
        }
        finally
        {
            releaseUnwind.TrySetResult();
        }
    }

    [Fact]
    public async Task StopCacheFileCount_DuringWaitlistPromotion_CancelsPromotedCountAsync()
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
        var promotedId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var waitingId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant" },
            initialStatus: OperationStatus.Waiting,
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "Valorant");
        var waitingOperation = harness.Tracker.GetOperation(waitingId)!;

        try
        {
            var stopThread = new Thread(() =>
            {
                harness.Controller.StopCacheFileCount(waitingId);
            })
            {
                IsBackground = true
            };

            lock (waitingOperation)
            {
                stopThread.Start();
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!stopThread.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin))
                {
                    Assert.True(DateTime.UtcNow < deadline, "StopCacheFileCount did not reach lock(waitingOperation)");
                    Thread.Yield();
                }

                harness.Tracker.RecordHandoff(waitingId, promotedId);
                harness.Tracker.CompleteOperation(waitingId, success: true);
            }

            Assert.True(stopThread.Join(TimeSpan.FromSeconds(5)), "StopCacheFileCount did not finish");
            var ended = await harness.WaitForEndAsync(promotedId);
            Assert.Equal(OperationStatus.Canceled, ended.Status);
        }
        finally
        {
            releaseCount.TrySetResult();
        }
    }

    [Fact]
    public async Task StopCacheFileCount_WhenHandoffCompletesAfterInitialLookup_CancelsPromotedCountAsync()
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
        var promotedId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var promotedOperation = harness.Tracker.GetOperation(promotedId)!;

        var waitingId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant" },
            initialStatus: OperationStatus.Waiting,
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "Valorant");

        var trackerWithRace = new PromoteOnFirstLookupTracker(harness.Tracker, waitingId, promotedId);
        CacheScanGateHarness.SetField(harness.Service, "_operationTracker", trackerWithRace);

        try
        {
            Assert.IsType<NoContentResult>(harness.Controller.StopCacheFileCount(waitingId));
            Assert.True(
                promotedOperation.Canceled,
                "Expected promoted count to be canceled when handoff completes between initial lookup and terminal check.");

            var conflict = Assert.Throws<ConflictException>(() =>
                harness.Controller.KeepCacheFileCountInBackground(promotedId));
            Assert.Equal("errors.cache.countNotRunning", conflict.StageKey);

            var ended = await harness.WaitForEndAsync(promotedId);
            Assert.Equal(OperationStatus.Canceled, ended.Status);
        }
        finally
        {
            CacheScanGateHarness.SetField(harness.Service, "_operationTracker", harness.Tracker);
            releaseCount.TrySetResult();
        }
    }

    [Fact]
    public async Task StopCacheFileCount_IgnoresBackgroundedCountWhetherAddressedByWaitingOrPromotedIdAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, _, token) =>
        {
            countEntered.TrySetResult();
            await releaseCount.Task.WaitAsync(token);
            WriteCountOutput(launch, 6);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var blockerId = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (Valorant)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant", Service = "riot" });

        try
        {
            var queued = await harness.Controller.StartNamedGameCacheFileCountAsync(
                "riot", "Valorant", CancellationToken.None, "valorant");
            var waitingId = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(queued).Value).OperationId;

            harness.Tracker.CompleteOperation(blockerId, success: true);
            await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var handoffWait = Stopwatch.StartNew();
            OperationInfo? promoted = null;
            while (handoffWait.Elapsed < TimeSpan.FromSeconds(5))
            {
                var candidate = harness.Tracker.GetOperation(waitingId, followHandoff: true);
                if (candidate != null && candidate.Id != waitingId)
                {
                    promoted = candidate;
                    break;
                }

                await Task.Delay(10);
            }

            Assert.NotNull(promoted);
            Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(waitingId));

            Assert.IsType<NoContentResult>(harness.Controller.StopCacheFileCount(waitingId));
            Assert.IsType<NoContentResult>(harness.Controller.StopCacheFileCount(promoted!.Id));

            Assert.Null(promoted.CompletedAt);
            Assert.False(promoted.Canceled);
            Assert.NotEqual(OperationStatus.Canceling, promoted.Status);

            releaseCount.TrySetResult();
            var ended = await harness.WaitForEndAsync(promoted.Id);
            Assert.Equal(OperationStatus.Completed, ended.Status);
        }
        finally
        {
            releaseCount.TrySetResult();
            harness.Tracker.CompleteOperation(blockerId, success: true);
        }
    }

    [LinuxFact]
    [SupportedOSPlatform("linux")]
    public async Task StopCacheFileCount_TerminatesRunningChildProcessAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var processManager = (ProcessManager)CacheScanGateHarness.GetField(harness, "_processManager")!;
        var rustHelper = new RustProcessHelper(
            NullLogger<RustProcessHelper>.Instance,
            processManager,
            harness.Paths,
            harness.Tracker);
        CacheScanGateHarness.SetField(harness.Service, "_rustProcessHelper", rustHelper);

        var pidFile = Path.Combine(harness.Paths.GetOperationsDirectory(), "count_child.pid");
        var scriptPath = harness.Paths.GetRustNamedGameRemoverPath("riot");
        File.WriteAllText(scriptPath, $"#!/bin/sh\necho $$ > '{pidFile}'\nexec sleep 600\n");
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;

        int? childPid = null;
        try
        {
            var pidWait = Stopwatch.StartNew();
            while (pidWait.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (File.Exists(pidFile)
                    && int.TryParse((await File.ReadAllTextAsync(pidFile)).Trim(), out var parsedPid))
                {
                    childPid = parsedPid;
                    break;
                }

                await Task.Delay(25);
            }

            Assert.True(childPid.HasValue, "Count child script did not start and write its PID file");
            Assert.True(Directory.Exists($"/proc/{childPid.Value}"), "Count child process was not running");

            Assert.IsType<NoContentResult>(harness.Controller.StopCacheFileCount(countId));

            var exitWait = Stopwatch.StartNew();
            var exited = false;
            while (exitWait.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (!Directory.Exists($"/proc/{childPid.Value}"))
                {
                    exited = true;
                    break;
                }

                try
                {
                    var stat = await File.ReadAllTextAsync($"/proc/{childPid.Value}/stat");
                    var stateIndex = stat.LastIndexOf(')');
                    if (stateIndex >= 0 && stateIndex + 2 < stat.Length && stat[stateIndex + 2] == 'Z')
                    {
                        exited = true;
                        break;
                    }
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    exited = true;
                    break;
                }

                await Task.Delay(25);
            }

            Assert.True(exited, $"Child process {childPid.Value} did not exit within 5 seconds after StopCacheFileCount");
            var ended = await harness.WaitForEndAsync(countId);
            Assert.Equal(OperationStatus.Canceled, ended.Status);
        }
        finally
        {
            if (childPid is { } pid && Directory.Exists($"/proc/{pid}"))
            {
                try
                {
                    using var leftover = Process.GetProcessById(pid);
                    leftover.Kill(entireProcessTree: true);
                    await leftover.WaitForExitAsync();
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                }
            }
        }
    }

    private sealed class PromoteOnFirstLookupTracker(
        IUnifiedOperationTracker inner,
        Guid waitingId,
        Guid promotedId) : IUnifiedOperationTracker
    {
        private int _triggered;

        public event Action? BlockerCleared
        {
            add => inner.BlockerCleared += value;
            remove => inner.BlockerCleared -= value;
        }

        public event Action<OperationInfo>? OperationCompleting
        {
            add => inner.OperationCompleting += value;
            remove => inner.OperationCompleting -= value;
        }

        public event Action<OperationInfo>? OperationTerminal
        {
            add => inner.OperationTerminal += value;
            remove => inner.OperationTerminal -= value;
        }

        public event Action<OperationInfo>? EndingKept
        {
            add => inner.EndingKept += value;
            remove => inner.EndingKept -= value;
        }

        public Guid RegisterOperation(
            OperationType type,
            string name,
            CancellationTokenSource cts,
            object? state = null,
            Action? onTerminalCleanup = null,
            Func<OperationTerminalInfo, Task>? onTerminalEmit = null,
            OperationStatus initialStatus = OperationStatus.Running,
            Guid? parentOperationId = null,
            DateTime? startedAt = null,
            string? blockedByName = null,
            RunNotice? notice = null,
            bool liveIngest = false,
            Guid? ownerSessionId = null,
            bool ownerCompletes = false,
            string? target = null,
            OperationType? blockedByType = null,
            string? blockedByTarget = null,
            StructuralScanMode? scanMode = null,
            int? scanThreshold = null,
            int? scanLookbackDays = null,
            bool blockedByFullRepair = false,
            DetectionScanType? detectionScanType = null,
            bool waitingForDownload = false) =>
            inner.RegisterOperation(
                type, name, cts, state, onTerminalCleanup, onTerminalEmit, initialStatus,
                parentOperationId, startedAt, blockedByName, notice, liveIngest, ownerSessionId,
                ownerCompletes, target, blockedByType, blockedByTarget, scanMode, scanThreshold,
                scanLookbackDays, blockedByFullRepair, detectionScanType, waitingForDownload);

        public bool TryRestoreOperation(
            Guid operationId,
            OperationType type,
            string name,
            CancellationTokenSource cts,
            object? state = null,
            Action? onTerminalCleanup = null,
            Func<OperationTerminalInfo, Task>? onTerminalEmit = null,
            Guid? parentOperationId = null,
            DateTime? startedAt = null,
            RunNotice? notice = null,
            bool ownerCompletes = false,
            bool liveIngest = false,
            DetectionScanType? detectionScanType = null) =>
            inner.TryRestoreOperation(
                operationId, type, name, cts, state, onTerminalCleanup, onTerminalEmit,
                parentOperationId, startedAt, notice, ownerCompletes, liveIngest, detectionScanType);

        public OperationCancelResult CancelOperation(Guid operationId, bool followHandoff = true) =>
            inner.CancelOperation(operationId, followHandoff);

        public void RecordHandoff(Guid fromOperationId, Guid toOperationId) =>
            inner.RecordHandoff(fromOperationId, toOperationId);

        public void ExpectNextStep(Guid operationId) => inner.ExpectNextStep(operationId);

        public bool HandOffStep(Guid fromOperationId, Guid? toOperationId) =>
            inner.HandOffStep(fromOperationId, toOperationId);

        public bool TryCloseInto(Guid waitingIdParam, Guid runId) =>
            inner.TryCloseInto(waitingIdParam, runId);

        public bool BeginWaitingOperation(
            Guid operationId,
            object? state,
            Action? onTerminalCleanup,
            Func<OperationTerminalInfo, Task>? onTerminalEmit,
            bool ownerCompletes = false) =>
            inner.BeginWaitingOperation(operationId, state, onTerminalCleanup, onTerminalEmit, ownerCompletes);

        public bool CancelParkedOperation(Guid operationId) => inner.CancelParkedOperation(operationId);

        public void AssociateProcess(Guid operationId, Process process) => inner.AssociateProcess(operationId, process);

        public void DisassociateProcess(Guid operationId, Process process) => inner.DisassociateProcess(operationId, process);

        public bool ForceKillOperation(Guid operationId, bool followHandoff = true) =>
            inner.ForceKillOperation(operationId, followHandoff);

        public OperationInfo? GetOperation(Guid operationId, bool followHandoff = false)
        {
            var result = inner.GetOperation(operationId, followHandoff);
            if (followHandoff
                && operationId == waitingId
                && Interlocked.CompareExchange(ref _triggered, 1, 0) == 0)
            {
                inner.RecordHandoff(waitingId, promotedId);
                inner.CompleteOperation(waitingId, success: true);
            }

            return result;
        }

        public OperationStatus? GetReapedStatus(Guid operationId) => inner.GetReapedStatus(operationId);

        public IEnumerable<OperationInfo> GetActiveOperations(OperationType? filterType = null) =>
            inner.GetActiveOperations(filterType);

        public IEnumerable<OperationInfo> GetWaitingOperations() => inner.GetWaitingOperations();

        public OperationRunsSnapshot GetRuns() => inner.GetRuns();

        public void SetBlockedByName(
            Guid operationId,
            string? name,
            OperationType? type = null,
            string? target = null,
            bool fullRepair = false) =>
            inner.SetBlockedByName(operationId, name, type, target, fullRepair);

        public void RefreshRun(Guid operationId) => inner.RefreshRun(operationId);

        public bool ShowCard(Guid operationId) => inner.ShowCard(operationId);

        public void UpdateKeptEnding(Guid operationId, int consecutiveFailures, bool latestRunSucceeded) =>
            inner.UpdateKeptEnding(operationId, consecutiveFailures, latestRunSucceeded);

        public bool CloseRun(Guid operationId) => inner.CloseRun(operationId);

        public void BeginRepair(Guid operationId) => inner.BeginRepair(operationId);

        public void MarkWorkCommitted(Guid operationId) => inner.MarkWorkCommitted(operationId);

        public void EndRepair(Guid operationId, string? error) => inner.EndRepair(operationId, error);

        public void SetWarning(Guid operationId, RunWarning warning) => inner.SetWarning(operationId, warning);

        public void NotifyBlockerCleared() => inner.NotifyBlockerCleared();

        public IDisposable BeginPromotion(Guid waitingOperationId, OperationType type) =>
            inner.BeginPromotion(waitingOperationId, type);

        public void CompleteOperation(
            Guid operationId,
            bool success,
            string? error = null,
            bool canceled = false,
            bool skipped = false,
            Action<OperationInfo>? onCompleting = null,
            Action? commit = null) =>
            inner.CompleteOperation(operationId, success, error, canceled, skipped, onCompleting, commit);

        public void UpdateProgress(
            Guid operationId,
            double percent,
            string message,
            Action<OperationInfo>? onProgress = null) =>
            inner.UpdateProgress(operationId, percent, message, onProgress);

        public void UpdateMetadata(Guid operationId, Action<object> updater) =>
            inner.UpdateMetadata(operationId, updater);
    }
}
