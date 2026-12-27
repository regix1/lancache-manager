using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The waiting card must tell the user WHICH operation it is parked behind, and keep telling
/// the truth when the blocker changes hands (the first blocker finishes but another conflicting
/// operation is still active). The Schedules page must also report a service as running while
/// its work executes as a tracked background operation, because a fire-and-forget start drops
/// the loop's executing flag back to false for the whole run.
/// </summary>
[Collection(nameof(GlobalNotificationDisplayModeCollection))]
public sealed class OperationWaitingBlockerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-blocker-repair-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForceKillAwaitCannotOverwriteAWinningSuccessor(bool reapWaiter)
    {
        if (!OperatingSystem.IsWindows()) return;
        var tracker = CreateTracker();
        var controller = CreateController(tracker);
        var waiter = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource());
        var successor = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource());
        var unrelated = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource());
        var pipeName = Guid.NewGuid().ToString("N");
        using var pipe = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.Out, 1,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            }
        };
        process.StartInfo.ArgumentList.Add("-NoProfile");
        process.StartInfo.ArgumentList.Add("-NonInteractive");
        process.StartInfo.ArgumentList.Add("-Command");
        process.StartInfo.ArgumentList.Add($"$p = [System.IO.Pipes.NamedPipeClientStream]::new('.', '{pipeName}', [System.IO.Pipes.PipeDirection]::In); $p.Connect(); [Console]::WriteLine('ready'); $line = [Console]::ReadLine(); [Console]::WriteLine($line); $null = $p.ReadByte(); $p.Dispose()");
        Assert.True(process.Start());
        try
        {
            await pipe.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("ready", await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            tracker.AssociateProcess(successor, process);
            tracker.RecordHandoff(waiter, successor);
            tracker.CompleteOperation(waiter, true);
            if (reapWaiter) Reap(tracker, waiter);
            // The successor ended before the force stop arrived; the force stop must leave that ending as it is. An ending
            // written while the force stop runs is covered by AnEndingTheJobWritesWhileTheForceStopRunsIsLeftAsItIsAsync.
            tracker.CompleteOperation(successor, false, "Original failure", onCompleting: operation => operation.PercentComplete = 63);
            var terminal = tracker.GetOperation(successor)!;
            var completedAt = terminal.CompletedAt;
            var response = Assert.IsType<OperationForceKillResponse>(Assert.IsType<OkObjectResult>((await controller.ForceKillAsync(waiter)).Result).Value);
            Assert.Equal(waiter, response.OperationId);
            Assert.Equal(OperationStatus.Failed, terminal.Status);
            Assert.Equal("Original failure", terminal.Message);
            Assert.False(terminal.Canceled);
            Assert.Equal(63, terminal.PercentComplete);
            Assert.Equal(completedAt, terminal.CompletedAt);
            Assert.Null(terminal.AssociatedProcess);
            Assert.Equal(OperationStatus.Running, tracker.GetOperation(unrelated)!.Status);
            Assert.False(tracker.GetOperation(unrelated)!.Canceled);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            tracker.CompleteOperation(successor, false, canceled: true);
            tracker.CompleteOperation(unrelated, true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CancellationEndpointsFollowRetainedHandoffs(bool reapWaiter, bool forceKill)
    {
        var tracker = CreateTracker();
        var controller = CreateController(tracker);
        var waiter = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource(), initialStatus: OperationStatus.Queued);
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var successor = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", cts);
        var unrelated = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource());
        tracker.RecordHandoff(waiter, successor);
        tracker.RecordHandoff(waiter, unrelated);
        tracker.RecordHandoff(waiter, waiter);
        tracker.CompleteOperation(waiter, true);
        if (reapWaiter) Reap(tracker, waiter);
        Assert.Equal(successor, tracker.GetOperation(waiter, followHandoff: true)!.Id);
        var status = Assert.IsType<OperationStatusResponse>(Assert.IsType<OkObjectResult>((await controller.GetOperationStatus(waiter)).Result).Value);
        Assert.Equal(waiter, status.Id);
        Assert.False(status.Active);
        Assert.Equal(100, status.PercentComplete);
        Assert.Null(status.Message);
        Assert.Equal(successor, status.NextOperationId);
        Assert.Equal(OperationStatus.Running, status.NextStatus);
        Assert.Equal(OperationStatus.Completed, status.Status);
        if (forceKill)
        {
            var response = Assert.IsType<OperationForceKillResponse>(Assert.IsType<OkObjectResult>((await controller.ForceKillAsync(waiter)).Result).Value);
            Assert.Equal(waiter, response.OperationId);
            Assert.Equal(OperationStatus.Canceled, tracker.GetOperation(successor)!.Status);
        }
        else
        {
            var response = Assert.IsType<OperationCancelResponse>(Assert.IsType<OkObjectResult>((await controller.CancelOperation(waiter)).Result).Value);
            Assert.Equal(waiter, response.OperationId);
            Assert.Equal(OperationStatus.Canceling, response.Status);
            Assert.False(response.AlreadyFinished);
            tracker.CompleteOperation(successor, false, canceled: true);
        }
        Assert.True(token.IsCancellationRequested);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(unrelated)!.Status);
        Assert.False(tracker.GetOperation(unrelated)!.Canceled);
        var terminal = tracker.GetOperation(successor)!;
        var finished = Assert.IsType<OperationCancelResponse>(Assert.IsType<OkObjectResult>((await controller.CancelOperation(waiter)).Result).Value);
        Assert.Equal(waiter, finished.OperationId);
        Assert.Equal(OperationStatus.Canceled, finished.Status);
        Assert.True(finished.AlreadyFinished);
        var completedAt = terminal.CompletedAt;
        await controller.ForceKillAsync(waiter);
        Assert.Equal(completedAt, terminal.CompletedAt);
        Reap(tracker, waiter);
        Reap(tracker, successor);
        Assert.Null(tracker.GetOperation(waiter, followHandoff: true));
        var missing = Assert.IsType<OperationStatusResponse>(Assert.IsType<OkObjectResult>((await controller.GetOperationStatus(waiter)).Result).Value);
        Assert.Null(missing.NextOperationId);
        Assert.IsType<NotFoundObjectResult>((await controller.CancelOperation(waiter)).Result);
        Assert.IsType<NotFoundObjectResult>((await controller.ForceKillAsync(waiter)).Result);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(unrelated)!.Status);
        tracker.CompleteOperation(unrelated, true);
    }

    [Fact]
    public async Task ReapingIntermediateRowsRetainsTheChainUntilTheFinalTargetIsReaped()
    {
        var tracker = CreateTracker();
        var first = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource());
        var second = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource());
        var last = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource());
        tracker.RecordHandoff(first, second);
        tracker.RecordHandoff(second, last);
        tracker.CompleteOperation(first, true);
        tracker.CompleteOperation(second, true);
        Reap(tracker, first);
        Reap(tracker, second);
        Reap(tracker, last);
        Assert.Equal(last, tracker.GetOperation(first, true)!.Id);
        tracker.CompleteOperation(last, false, "Disk read failed");
        var controller = CreateController(tracker);
        var response = Assert.IsType<OperationStatusResponse>(Assert.IsType<OkObjectResult>((await controller.GetOperationStatus(last)).Result).Value);
        Assert.Equal(OperationStatus.Failed, response.Status);
        Assert.Equal("Disk read failed", response.Error);
        Assert.Null(response.Message);
        Assert.False(response.Active);
        // A failed final target is kept until its card is closed; closing it reaps it and the chain.
        Assert.True(tracker.CloseRun(last));
        Assert.Null(tracker.GetOperation(first, true));
        Assert.Empty(Assert.IsAssignableFrom<System.Collections.ICollection>(
            typeof(UnifiedOperationTracker).GetField("_handoffs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tracker)));
    }

    [Theory]
    [InlineData(OperationStatus.Completed)]
    [InlineData(OperationStatus.Canceled)]
    public async Task ADroppedRunStillAnswersHowItEnded(OperationStatus ended)
    {
        var tracker = CreateTracker();
        var controller = CreateController(tracker);
        var id = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource());
        tracker.CompleteOperation(id, success: ended == OperationStatus.Completed, canceled: ended == OperationStatus.Canceled);
        Reap(tracker, id);
        Assert.Null(tracker.GetOperation(id));
        var status = Assert.IsType<OperationStatusResponse>(Assert.IsType<OkObjectResult>((await controller.GetOperationStatus(id)).Result).Value);
        Assert.False(status.Active);
        Assert.Equal(ended, status.Status);
    }

    [Fact]
    public async Task AFailedLogProcessingRunAnswersTheDatasourceItsErrorKeyNames()
    {
        var tracker = CreateTracker();
        var controller = CreateController(tracker);
        var id = tracker.RegisterOperation(OperationType.LogProcessing, "Log Processing", new CancellationTokenSource());
        tracker.CompleteOperation(
            id,
            success: false,
            error: "signalr.logProcessing.failedForDatasourceWithError",
            onCompleting: operation =>
            {
                operation.FailedDatasource = "alpha";
                operation.DatabaseError = "pool timed out";
            });
        var status = Assert.IsType<OperationStatusResponse>(Assert.IsType<OkObjectResult>((await controller.GetOperationStatus(id)).Result).Value);
        Assert.Equal(OperationStatus.Failed, status.Status);
        Assert.Equal("signalr.logProcessing.failedForDatasourceWithError", status.Error);
        var wire = System.Text.Json.JsonSerializer.SerializeToElement(status);
        Assert.True(wire.TryGetProperty("FailedDatasource", out var datasource), "the answer names the datasource");
        Assert.Equal("alpha", datasource.GetString());
        Assert.True(wire.TryGetProperty("DatabaseError", out var databaseError), "the answer names the database error");
        Assert.Equal("pool timed out", databaseError.GetString());
    }

    [Fact]
    public async Task AFailedLogProcessingRunAnswersTheContextItsErrorKeyNamesAsync()
    {
        UnifiedOperationTracker tracker = CreateTracker();
        OperationsController controller = CreateController(tracker);
        using var passCts = new CancellationTokenSource();
        Guid id = tracker.RegisterOperation(OperationType.LogProcessing, "Log Processing", passCts);
        tracker.CompleteOperation(
            id,
            success: false,
            error: "errors.logs.mountNotAnswering",
            onCompleting: operation =>
            {
                operation.FailureReason = new RunWarning(
                    "errors.logs.mountNotAnswering",
                    new Dictionary<string, object?> { ["path"] = "/logs/nas" });
            });
        OperationStatusResponse status = Assert.IsType<OperationStatusResponse>(
            Assert.IsType<OkObjectResult>((await controller.GetOperationStatus(id)).Result).Value);
        System.Text.Json.JsonElement wire = System.Text.Json.JsonSerializer.SerializeToElement(status);
        Assert.True(wire.TryGetProperty("Context", out System.Text.Json.JsonElement context), "the answer carries the failure context");
        Assert.Equal("/logs/nas", context.GetProperty("path").GetString());
    }

    [Fact]
    public void ADroppedRunIsForgottenAtALaterDropFiveMinutesOn()
    {
        var tracker = CreateTracker();
        var a = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource());
        tracker.CompleteOperation(a, true);
        Reap(tracker, a);
        var reaped = Assert.IsType<System.Collections.Concurrent.ConcurrentDictionary<Guid, (OperationStatus Status, SessionAudience? Audience, DateTime ReapedAtUtc)>>(
            typeof(UnifiedOperationTracker).GetField("_reapedStatuses", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tracker));
        reaped[a] = (OperationStatus.Completed, null, DateTime.UtcNow.AddMinutes(-6));
        var b = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource());
        tracker.CompleteOperation(b, true);
        Reap(tracker, b);
        Assert.Null(tracker.GetReapedStatus(a));
        Assert.Equal(OperationStatus.Completed, tracker.GetReapedStatus(b));
    }

    [Fact]
    public void AKeptEndingOlderThanFiveMinutesIsForgottenOnRead()
    {
        var tracker = CreateTracker();
        var id = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource());
        tracker.CompleteOperation(id, success: false, canceled: true);
        Reap(tracker, id);
        Assert.Equal(OperationStatus.Canceled, tracker.GetReapedStatus(id));
        var reaped = Assert.IsType<System.Collections.Concurrent.ConcurrentDictionary<Guid, (OperationStatus Status, SessionAudience? Audience, DateTime ReapedAtUtc)>>(
            typeof(UnifiedOperationTracker).GetField("_reapedStatuses", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tracker));
        reaped[id] = (OperationStatus.Canceled, null, DateTime.UtcNow.AddMinutes(-6));
        Assert.Null(tracker.GetReapedStatus(id));
    }

    [Fact]
    public async Task AWaitingItemAnswersItsSuccessorsCanceledEndingAfterBothDrop()
    {
        var tracker = CreateTracker();
        var controller = CreateController(tracker);
        var waitingRun = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource(), initialStatus: OperationStatus.Queued);
        var successor = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource());
        tracker.RecordHandoff(waitingRun, successor);
        tracker.CompleteOperation(waitingRun, true);
        Reap(tracker, waitingRun);
        tracker.CompleteOperation(successor, success: false, canceled: true);
        Reap(tracker, successor);
        var status = Assert.IsType<OperationStatusResponse>(Assert.IsType<OkObjectResult>((await controller.GetOperationStatus(waitingRun)).Result).Value);
        Assert.Equal(OperationStatus.Canceled, status.Status);
        Assert.Null(status.NextOperationId);
    }

    [Fact]
    public async Task AWaitingItemReapedAfterItsSuccessorKeepsTheSuccessorsCanceledEnding()
    {
        var tracker = CreateTracker();
        var controller = CreateController(tracker);
        var waitingRun = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource(), initialStatus: OperationStatus.Queued);
        var successor = tracker.RegisterOperation(OperationType.EvictionScan, "Scan", new CancellationTokenSource());
        tracker.RecordHandoff(waitingRun, successor);
        tracker.CompleteOperation(waitingRun, true);
        tracker.CompleteOperation(successor, success: false, canceled: true);
        Reap(tracker, successor);
        Reap(tracker, waitingRun);
        var status = Assert.IsType<OperationStatusResponse>(Assert.IsType<OkObjectResult>((await controller.GetOperationStatus(waitingRun)).Result).Value);
        Assert.Equal(OperationStatus.Canceled, status.Status);
        Assert.Null(status.NextOperationId);
    }

    internal static void Reap(UnifiedOperationTracker tracker, Guid id)
    {
        typeof(UnifiedOperationTracker).GetMethod("ReapOperation", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(tracker, [id]);
    }

    internal static OperationsController CreateController(UnifiedOperationTracker tracker) => new(
        tracker,
        new OperationCancellationService(tracker, new ProcessManager(NullLogger<ProcessManager>.Instance),
            OperationConflictTestServices.Owner, NullLogger<OperationCancellationService>.Instance),
        OperationConflictTestServices.Owner)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = new ServiceCollection()
                        .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
                        .BuildServiceProvider()
                }
            }
        };

    [Theory]
    [InlineData(OperationType.GameDetection, true)]
    [InlineData(OperationType.GameDetection, false)]
    [InlineData(OperationType.EvictionRemoval, true)]
    [InlineData(OperationType.EvictionRemoval, false)]
    public async Task EquivalentScanIsAcceptedWhileItsChildRuns(OperationType childType, bool childFirst)
    {
        var tracker = CreateTracker();
        var parent = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var child = tracker.RegisterOperation(childType, "Child", new CancellationTokenSource());
        var ordered = CreateProxy<IUnifiedOperationTracker>((method, args) =>
            method.Name == nameof(IUnifiedOperationTracker.GetActiveOperations)
                ? tracker.GetActiveOperations().OrderBy(op => (op.Id == child) == childFirst ? 0 : 1).ToList()
                : method.Invoke(tracker, args));
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(ordered, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        var starts = 0;
        var accepted = await queue.EnqueueAsync(OperationType.EvictionScan, ConflictScope.Bulk(), "Eviction Scan",
            () => { starts++; return Task.FromResult<Guid?>(Guid.NewGuid()); }, OperationRequestKey.Plain);
        Assert.Equal(OperationStartStatus.AlreadyRunning, accepted.Status);
        Assert.NotEqual(OperationStartStatus.Queued, accepted.Status);
        Assert.Equal(parent, accepted.OperationId);
        Assert.Empty(tracker.GetWaitingOperations());
        Assert.Equal(0, starts);
        // A schedule's request joins its running scan whatever name either carries.
        var renamed = await queue.EnqueueAsync(OperationType.EvictionScan, ConflictScope.Bulk(), "Other Scan",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain);
        Assert.Equal(OperationStartStatus.AlreadyRunning, renamed.Status);
        Assert.Equal(parent, renamed.OperationId);

        // A running removal does not carry the target of the request it serves, so a repeat waits for it.
        var removals = CreateTracker();
        removals.RegisterOperation(OperationType.GameRemoval, "Remove Game", new CancellationTokenSource());
        var removalQueue = new OperationWaitlistService(removals,
            OperationConflictTestServices.Create(removals, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        var removal = await removalQueue.EnqueueAsync(OperationType.GameRemoval, ConflictScope.Bulk(), "Remove Game",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain);
        Assert.Equal(OperationStartStatus.Queued, removal.Status);
        Assert.NotEqual(OperationStartStatus.AlreadyRunning, removal.Status);
    }

    [Fact]
    public async Task TwoIdenticalCountRequestsEachWaitOnTheirOwnAsync()
    {
        var tracker = CreateTracker();
        var checker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(tracker, checker, NullLogger<OperationWaitlistService>.Instance);
        var blocker = tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());

        var first = await queue.EnqueueAsync(OperationType.CacheFileCount, ConflictScope.Bulk(), "Count",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain);
        var second = await queue.EnqueueAsync(OperationType.CacheFileCount, ConflictScope.Bulk(), "Count",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain);

        // Each dialog owns its count, so closing one cannot end the count another dialog reads.
        Assert.NotEqual(first.OperationId, second.OperationId);
        Assert.NotEqual(OperationStartStatus.AlreadyRunning, second.Status);
        tracker.CancelOperation(first.OperationId);
        Assert.Equal(OperationStatus.Queued, tracker.GetOperation(second.OperationId)!.Status);

        tracker.CancelOperation(second.OperationId);
        tracker.CompleteOperation(blocker, success: true);
    }

    [Fact]
    public async Task EquivalentScanAtPromotionReceivesTheWaitingHandoff()
    {
        var tracker = CreateTracker();
        var checker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(tracker, checker, NullLogger<OperationWaitlistService>.Instance);
        var blocker = tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());
        var starts = 0;
        var waitingRun = await queue.EnqueueAsync(OperationType.EvictionScan, ConflictScope.Bulk(), "Eviction Scan",
            () => { starts++; return Task.FromResult<Guid?>(Guid.NewGuid()); }, OperationRequestKey.Plain);
        var renamed = await queue.EnqueueAsync(OperationType.EvictionScan, ConflictScope.Bulk(), "Scan (renamed)",
            () => { starts++; return Task.FromResult<Guid?>(Guid.NewGuid()); }, OperationRequestKey.Plain);
        Assert.Equal(waitingRun.OperationId, renamed.OperationId);
        Assert.Equal(OperationStartStatus.Queued, renamed.Status);
        var gate = Assert.IsType<SemaphoreSlim>(typeof(OperationWaitlistService).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(queue));
        await gate.WaitAsync();
        Guid active;
        try
        {
            tracker.CompleteOperation(blocker, success: true);
            active = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
            var verdict = await checker.CheckAsync(OperationType.EvictionScan, ConflictScope.Bulk(), CancellationToken.None);
            Assert.Equal("errors.conflict.duplicate", verdict!.StageKey);
            Assert.Equal(active, verdict.ActiveOperationId);
        }
        finally { gate.Release(); }
        // The waiting run ends as handed on to the running duplicate, still naming what it waited for.
        var ended = await WaitForOperationAsync(tracker, waitingRun.OperationId, operation => operation.Status == OperationStatus.Completed);
        Assert.NotEqual(waitingRun.OperationId, active);
        Assert.Equal(active, ended.NextOperationId);
        Assert.Equal("Cache File Scan", ended.BlockedByName);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(active)!.Status);
        Assert.Equal(0, starts);
        // The waiting card joined the running scan, so dismissing it leaves that scan running.
        Assert.Equal(OperationCancelResult.AlreadyFinished, tracker.CancelOperation(waitingRun.OperationId));
        Assert.False(tracker.GetOperation(active)!.Canceled);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(active)!.Status);
    }

    [Fact]
    public async Task AQueueJoinCancel_LeavesTheRunningScan()
    {
        var tracker = CreateTracker();
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        var scan = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var card = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        var notice = new RunNotice(NotificationMode.All, RunTrigger.Manual);
        notice.Attach(tracker, card);

        var joined = await queue.EnqueueAsync(OperationType.EvictionScan, ConflictScope.Bulk(), "Eviction Scan",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain, notice: notice);

        Assert.Equal(OperationStartStatus.AlreadyRunning, joined.Status);
        Assert.Equal(scan, joined.OperationId);
        Assert.Equal(OperationCancelResult.AlreadyFinished, tracker.CancelOperation(card));
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(scan)!.Status);
        Assert.False(tracker.GetOperation(scan)!.Canceled);
    }

    [Fact]
    public async Task ARefusedQueueJoin_ParksTheRequest()
    {
        var tracker = CreateTracker();
        var scan = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        // The scan turns Canceling after the queue read it as running and before the join.
        var cancelAtJoin = CreateProxy<IUnifiedOperationTracker>((method, args) =>
        {
            if (method.Name == nameof(IUnifiedOperationTracker.TryCloseInto)) tracker.CancelOperation(scan);
            return method.Invoke(tracker, args);
        });
        var queue = new OperationWaitlistService(cancelAtJoin,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        var card = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        var notice = new RunNotice(NotificationMode.All, RunTrigger.Manual);
        notice.Attach(tracker, card);

        var parked = await queue.EnqueueAsync(OperationType.EvictionScan, ConflictScope.Bulk(), "Eviction Scan",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain, notice: notice);

        Assert.Equal(OperationStartStatus.Queued, parked.Status);
        Assert.NotEqual(OperationStartStatus.AlreadyRunning, parked.Status);
        Assert.NotEqual(card, parked.OperationId);
        Assert.Equal(OperationStatus.Queued, tracker.GetOperation(parked.OperationId)!.Status);
        Assert.Equal(parked.OperationId, tracker.GetOperation(card, followHandoff: true)!.Id);
        Assert.NotEqual(OperationStatus.Skipped, tracker.GetOperation(card)!.Status);
    }

    // A click with no card of its own meets a waiter whose request was canceled but has not left the queue
    // yet: it parks as its own request instead of being handed that waiter's id.
    [Fact]
    public async Task ACardlessRequestRefusedByACanceledWaiter_ParksOnItsOwn()
    {
        var tracker = CreateTracker();
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());
        var waiterNotice = new RunNotice(NotificationMode.All, RunTrigger.Manual);
        var first = await queue.EnqueueAsync(OperationType.EvictionScan, ConflictScope.Bulk(), "Eviction Scan",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain, notice: waiterNotice);
        Assert.Equal(OperationStartStatus.Queued, first.Status);
        waiterNotice.Cancel(null, Guid.Empty);

        var second = await queue.EnqueueAsync(OperationType.EvictionScan, ConflictScope.Bulk(), "Eviction Scan",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain,
            notice: new RunNotice(NotificationMode.All, RunTrigger.Manual));

        Assert.Equal(OperationStartStatus.Queued, second.Status);
        Assert.NotEqual(OperationStartStatus.AlreadyRunning, second.Status);
        Assert.NotEqual(first.OperationId, second.OperationId);
    }

    [Fact]
    public async Task APromotionJoinRefused_ReparksTheWaiter()
    {
        var tracker = CreateTracker();
        Guid active = Guid.Empty;
        var cancelAtJoin = CreateProxy<IUnifiedOperationTracker>((method, args) =>
        {
            if (method.Name == nameof(IUnifiedOperationTracker.TryCloseInto)) tracker.CancelOperation(active);
            return method.Invoke(tracker, args);
        });
        var checker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(cancelAtJoin, checker, NullLogger<OperationWaitlistService>.Instance);
        var blocker = tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());
        var starts = 0;
        var waitingRun = await queue.EnqueueAsync(OperationType.EvictionScan, ConflictScope.Bulk(), "Eviction Scan",
            () => { Interlocked.Increment(ref starts); return Task.FromResult<Guid?>(Guid.NewGuid()); }, OperationRequestKey.Plain);
        var gate = Assert.IsType<SemaphoreSlim>(typeof(OperationWaitlistService).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(queue));
        await gate.WaitAsync();
        try
        {
            tracker.CompleteOperation(blocker, success: true);
            active = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        }
        finally { gate.Release(); }

        await WaitForOperationAsync(tracker, active, operation => operation.Status == OperationStatus.Canceling);
        // The pass that refused the join holds the gate until it is done with the waiter.
        await gate.WaitAsync();
        gate.Release();
        Assert.Equal(OperationStatus.Queued, tracker.GetOperation(waitingRun.OperationId)!.Status);
        Assert.Equal(waitingRun.OperationId, tracker.GetOperation(waitingRun.OperationId, followHandoff: true)!.Id);
        Assert.Equal(0, Volatile.Read(ref starts));

        // Once the canceled scan ends, the waiter starts its own work.
        tracker.CompleteOperation(active, success: false, canceled: true);
        await WaitForOperationAsync(tracker, waitingRun.OperationId, operation => operation.Status == OperationStatus.Completed);
        Assert.Equal(1, Volatile.Read(ref starts));
    }

    [Fact]
    public async Task ACacheClearForAllAndForOneDatasource_StayTwoRequests()
    {
        var tracker = CreateTracker();
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        tracker.RegisterOperation(OperationType.DatabaseReset, "Database Reset", new CancellationTokenSource());

        var all = await queue.EnqueueAsync(OperationType.CacheClearing, ConflictScope.Bulk(), "Cache Clear (All)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain);
        var one = await queue.EnqueueAsync(OperationType.CacheClearing, ConflictScope.Bulk(), "Cache Clear (steam)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain, target: "steam");
        var repeat = await queue.EnqueueAsync(OperationType.CacheClearing, ConflictScope.Bulk(), "Cache Clear (renamed)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain);

        Assert.Equal(OperationStartStatus.Queued, all.Status);
        Assert.Equal(OperationStartStatus.Queued, one.Status);
        Assert.NotEqual(all.OperationId, one.OperationId);
        Assert.Equal(OperationStartStatus.Queued, repeat.Status);
        Assert.Equal(all.OperationId, repeat.OperationId);
    }

    [Fact]
    public async Task ACorruptionRemovalForAllServicesAndForOne_StayTwoRequests()
    {
        var tracker = CreateTracker();
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        tracker.RegisterOperation(OperationType.DatabaseReset, "Database Reset", new CancellationTokenSource());

        var one = await queue.EnqueueAsync(OperationType.CorruptionRemoval, ConflictScope.Service("steam"),
            "Corruption Removal (steam)", () => Task.FromResult<Guid?>(Guid.NewGuid()), new CorruptionRemovalRequestKey(CorruptionDetectionMethod.RepeatedMiss),
            target: "steam");
        var all = await queue.EnqueueAsync(OperationType.CorruptionRemoval, ConflictScope.Service("steam"),
            "Corruption Removal (all services)", () => Task.FromResult<Guid?>(Guid.NewGuid()), new CorruptionRemovalRequestKey(CorruptionDetectionMethod.RepeatedMiss));
        var repeat = await queue.EnqueueAsync(OperationType.CorruptionRemoval, ConflictScope.Service("steam"),
            "renamed", () => Task.FromResult<Guid?>(Guid.NewGuid()), new CorruptionRemovalRequestKey(CorruptionDetectionMethod.RepeatedMiss), target: "steam");

        Assert.Equal(OperationStartStatus.Queued, one.Status);
        Assert.Equal(OperationStartStatus.Queued, all.Status);
        Assert.NotEqual(one.OperationId, all.OperationId);
        Assert.Equal(OperationStartStatus.Queued, repeat.Status);
        Assert.Equal(one.OperationId, repeat.OperationId);
    }

    [Fact]
    public async Task ALogProcessingRequestForAllAndForOneDatasource_StayTwoRequests()
    {
        var tracker = CreateTracker();
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        // Only another log pass parks a log request.
        tracker.RegisterOperation(OperationType.LogProcessing, "Log Pass", new CancellationTokenSource());

        var all = await queue.EnqueueAsync(OperationType.LogProcessing, ConflictScope.Bulk(), "Log Processing",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain);
        var one = await queue.EnqueueAsync(OperationType.LogProcessing, ConflictScope.Bulk(), "Log Processing (cache2)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain, target: "cache2");
        var repeat = await queue.EnqueueAsync(OperationType.LogProcessing, ConflictScope.Bulk(), "Log Processing (renamed)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain);

        Assert.Equal(OperationStartStatus.Queued, all.Status);
        Assert.Equal(OperationStartStatus.Queued, one.Status);
        Assert.NotEqual(all.OperationId, one.OperationId);
        Assert.Equal(OperationStartStatus.Queued, repeat.Status);
        Assert.Equal(all.OperationId, repeat.OperationId);
    }

    // The same service's logs in two datasources are two requests: each waits on its own card, names its own
    // datasource, and runs.
    [Fact]
    public async Task ALogRemovalOfOneServiceInTwoDatasources_StaysTwoRequestsAndBothRun()
    {
        (UnifiedOperationTracker tracker, OperationWaitlistService queue) = OperationWaitlistRequestKeyTests.CreateQueue();
        // A detection is a heavy job, so a log removal waits for it.
        using var detectionCts = new CancellationTokenSource();
        Guid detection = tracker.RegisterOperation(OperationType.GameDetection, "Game Detection", detectionCts);
        var started = new List<string>();

        Task<OperationStartResponse> RemoveSteamLogsAsync(string datasource) => queue.EnqueueAsync(
            OperationType.LogRemoval, ConflictScope.Service("steam"), $"Log Removal (steam @ {datasource})",
            () =>
            {
                lock (started) started.Add(datasource);
                return Task.FromResult<Guid?>(Guid.NewGuid());
            },
            new LogRemovalRequestKey(datasource), target: "steam");

        OperationStartResponse inA = await RemoveSteamLogsAsync("a");
        OperationStartResponse inB = await RemoveSteamLogsAsync("b");

        Assert.Equal(OperationStartStatus.Queued, inA.Status);
        Assert.Equal(OperationStartStatus.Queued, inB.Status);
        Assert.NotEqual(inA.OperationId, inB.OperationId);
        Assert.Equal("a", OperationRunPublishingTests.Run(tracker, inA.OperationId).Datasource);
        Assert.Equal("b", OperationRunPublishingTests.Run(tracker, inB.OperationId).Datasource);

        tracker.CompleteOperation(detection, success: true);
        await WaitForOperationAsync(tracker, inB.OperationId, operation => operation.Status.IsTerminal());
        lock (started) Assert.Equal(["a", "b"], started);
    }

    // A waiting run sends the scope it asked for, never the one it is parked on, and a run held behind anything
    // sends its blocker's kind by the same rule.
    [Fact]
    public async Task WaitingRunsSendTheScopeTheyAskedForAndTheirBlockersKind()
    {
        (UnifiedOperationTracker tracker, OperationWaitlistService queue) = OperationWaitlistRequestKeyTests.CreateQueue();
        using var detectionCts = new CancellationTokenSource();
        Guid detection = tracker.RegisterOperation(OperationType.GameDetection, "Game Detection", detectionCts);

        // A service removal parked behind a bulk job names its service; the bulk blocker has no kind.
        OperationStartResponse serviceRemoval = await queue.EnqueueAsync(OperationType.ServiceRemoval, ConflictScope.Service("steam"),
            "Service Removal (steam)", () => Task.FromResult<Guid?>(Guid.NewGuid()), OperationRequestKey.Plain, target: "steam");
        OperationRun parkedRemoval = OperationRunPublishingTests.Run(tracker, serviceRemoval.OperationId);
        Assert.Equal("service", parkedRemoval.TargetKind);
        Assert.Equal("steam", parkedRemoval.TargetKey);
        Assert.Null(parkedRemoval.BlockedByTargetKind);

        // A corruption removal of that service starts beside the detection, so it parks behind the waiting removal,
        // whose kind is the one it asked for.
        OperationStartResponse corruptionRemoval = await queue.EnqueueAsync(OperationType.CorruptionRemoval,
            ConflictScope.Service("steam"), "Corruption Removal (steam)", () => Task.FromResult<Guid?>(Guid.NewGuid()),
            new CorruptionRemovalRequestKey(CorruptionDetectionMethod.RepeatedMiss), target: "steam");
        OperationRun behindWaiter = OperationRunPublishingTests.Run(tracker, corruptionRemoval.OperationId);
        Assert.Equal(OperationType.ServiceRemoval.ToWireString(), behindWaiter.BlockedByOperationType);
        Assert.Equal("steam", behindWaiter.BlockedByTarget);
        Assert.Equal("service", behindWaiter.BlockedByTargetKind);

        foreach (OperationInfo waiting in tracker.GetWaitingOperations().ToList())
            tracker.CancelOperation(waiting.Id);
        tracker.CompleteOperation(detection, success: true);

        // A job held at the log file lock behind a running service removal names the removal's kind.
        UnifiedOperationTracker lockTracker = CreateTracker();
        OperationStateService logs = OperationRunPublishingTests.CreateLogLockService(lockTracker);
        Guid holder = OperationConflictCheckerTests.RegisterServiceRemoval(lockTracker, "steam");
        LogFileLock held = await logs.LockLogFilesAsync(holder, OperationType.ServiceRemoval, LogFileLockKind.Rewrite,
            CancellationToken.None);
        using var jobCts = new CancellationTokenSource();
        Guid job = lockTracker.RegisterOperation(OperationType.GameRemoval, "Game Removal", jobCts);
        Task<LogFileLock> jobLock = logs.LockLogFilesAsync(job, OperationType.GameRemoval, LogFileLockKind.Rewrite,
            CancellationToken.None);
        await WaitForOperationAsync(lockTracker, job, operation => operation.BlockedByName is not null);
        Assert.Equal("service", OperationRunPublishingTests.Run(lockTracker, job).BlockedByTargetKind);
        await held.DisposeAsync();
        await (await jobLock.WaitAsync(TimeSpan.FromSeconds(5))).DisposeAsync();
        Assert.Null(OperationRunPublishingTests.Run(lockTracker, job).BlockedByTargetKind);

        // A Remove all asks for no one service: it parks on its first busy service and sends no kind, and still
        // none after it parks again on another.
        (UnifiedOperationTracker allTracker, OperationWaitlistService allQueue) = OperationWaitlistRequestKeyTests.CreateQueue();
        OperationConflictChecker checker = OperationConflictTestServices.Create(allTracker, NullLogger<OperationConflictChecker>.Instance);
        Guid steamBlocker = OperationConflictCheckerTests.RegisterServiceRemoval(allTracker, "steam");
        Guid epicBlocker = OperationConflictCheckerTests.RegisterServiceRemoval(allTracker, "epicgames");
        OperationStartResponse removeAll = await allQueue.EnqueueAsync(OperationType.CorruptionRemoval,
            ConflictScope.Service("steam"), "Corruption Removal (all services)",
            async () =>
            {
                ConflictScope epic = ConflictScope.Service("epicgames");
                throw new OperationBlockedException(
                    epic, (await checker.CheckAsync(OperationType.CorruptionRemoval, epic, CancellationToken.None))!);
            },
            new CorruptionRemovalRequestKey(CorruptionDetectionMethod.RepeatedMiss));
        OperationRun onSteam = OperationRunPublishingTests.Run(allTracker, removeAll.OperationId);
        Assert.Equal(OperationStartStatus.Queued, removeAll.Status);
        Assert.Null(onSteam.TargetKind);
        Assert.Null(onSteam.TargetKey);
        Assert.Equal("service", onSteam.BlockedByTargetKind);

        allTracker.CompleteOperation(steamBlocker, success: true);
        await WaitForOperationAsync(allTracker, removeAll.OperationId,
            operation => operation.BlockedByName == "Service removal: epicgames");
        OperationRun onEpic = OperationRunPublishingTests.Run(allTracker, removeAll.OperationId);
        Assert.Equal("queued", onEpic.Status);
        Assert.Null(onEpic.TargetKind);
        Assert.Null(onEpic.TargetKey);

        allTracker.CancelOperation(removeAll.OperationId);
        allTracker.CompleteOperation(epicBlocker, success: true);
    }

    [Fact]
    public async Task CorruptionScansWithDifferentSettings_StayTwoRequests()
    {
        var tracker = CreateTracker();
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        var full = tracker.RegisterOperation(OperationType.CorruptionDetection, "Scan", new CancellationTokenSource(),
            scanMode: StructuralScanMode.Full, scanThreshold: 3, scanLookbackDays: 30);

        var incremental = await queue.EnqueueAsync(OperationType.CorruptionDetection, ConflictScope.Bulk(), "Scan",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), new CorruptionDetectionRequestKey(StructuralScanMode.Incremental, 3, 30));
        var sameAsRunning = await queue.EnqueueAsync(OperationType.CorruptionDetection, ConflictScope.Bulk(), "Other",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), new CorruptionDetectionRequestKey(StructuralScanMode.Full, 3, 30));
        var sameAsWaiting = await queue.EnqueueAsync(OperationType.CorruptionDetection, ConflictScope.Bulk(), "Other",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), new CorruptionDetectionRequestKey(StructuralScanMode.Incremental, 3, 30));

        Assert.Equal(OperationStartStatus.Queued, incremental.Status);
        Assert.Equal(OperationStartStatus.AlreadyRunning, sameAsRunning.Status);
        Assert.Equal(full, sameAsRunning.OperationId);
        Assert.Equal(OperationStartStatus.Queued, sameAsWaiting.Status);
        Assert.Equal(incremental.OperationId, sameAsWaiting.OperationId);

        // A repeated-miss scan has no mode; its miss threshold and lookback tell scans apart.
        var missTracker = CreateTracker();
        var missQueue = new OperationWaitlistService(missTracker,
            OperationConflictTestServices.Create(missTracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        var running = missTracker.RegisterOperation(OperationType.CorruptionDetection, "Scan", new CancellationTokenSource(),
            scanThreshold: 3, scanLookbackDays: 30);

        var higherThreshold = await missQueue.EnqueueAsync(OperationType.CorruptionDetection, ConflictScope.Bulk(), "Scan",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), new CorruptionDetectionRequestKey(null, 5, 30));
        var shorterLookback = await missQueue.EnqueueAsync(OperationType.CorruptionDetection, ConflictScope.Bulk(), "Scan",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), new CorruptionDetectionRequestKey(null, 3, 7));
        var higherThresholdAgain = await missQueue.EnqueueAsync(OperationType.CorruptionDetection, ConflictScope.Bulk(), "Scan",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), new CorruptionDetectionRequestKey(null, 5, 30));
        var sameAsMissRun = await missQueue.EnqueueAsync(OperationType.CorruptionDetection, ConflictScope.Bulk(), "Scan",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), new CorruptionDetectionRequestKey(null, 3, 30));

        Assert.Equal(OperationStartStatus.Queued, higherThreshold.Status);
        Assert.Equal(OperationStartStatus.Queued, shorterLookback.Status);
        Assert.NotEqual(higherThreshold.OperationId, shorterLookback.OperationId);
        Assert.Equal(OperationStartStatus.Queued, higherThresholdAgain.Status);
        Assert.Equal(higherThreshold.OperationId, higherThresholdAgain.OperationId);
        Assert.Equal(running, sameAsMissRun.OperationId);
        Assert.Equal(OperationStartStatus.AlreadyRunning, sameAsMissRun.Status);

        // The waiting row sends both settings, so two waiting lines can tell the scans apart.
        var higherThresholdRow = Assert.Single(missTracker.GetRuns().Runs, run => run.OperationId == higherThreshold.OperationId);
        Assert.Equal((5, 30), (higherThresholdRow.ScanThreshold, higherThresholdRow.ScanLookbackDays));
    }

    // A full detection never joins an incremental one; it waits and runs after. An incremental request
    // is answered by the running scan.
    [Fact]
    public async Task AFullDetection_WaitsBehindAnIncrementalOne()
    {
        var tracker = CreateTracker();
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        var running = tracker.RegisterOperation(OperationType.GameDetection, "Game Detection", new CancellationTokenSource(),
            detectionScanType: DetectionScanType.Incremental);

        var full = await queue.EnqueueAsync(OperationType.GameDetection, ConflictScope.Bulk(), "Game Detection",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), new GameDetectionRequestKey(DetectionScanType.Full));
        var incremental = await queue.EnqueueAsync(OperationType.GameDetection, ConflictScope.Bulk(), "Game Detection",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), new GameDetectionRequestKey(DetectionScanType.Incremental));

        Assert.Equal(OperationStartStatus.Queued, full.Status);
        Assert.NotEqual(OperationStartStatus.AlreadyRunning, full.Status);
        Assert.Equal(OperationStartStatus.AlreadyRunning, incremental.Status);
        Assert.Equal(running, incremental.OperationId);
    }

    // A Run Now that joins a waiting scheduled run makes it the person's run, trigger and actor together.
    [Fact]
    public async Task ARunNowJoiningAWaitingRun_TakesItsTriggerAndActor()
    {
        var tracker = CreateTracker();
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());
        var scheduled = new RunNotice(NotificationMode.All, RunTrigger.Scheduled);
        var waiting = await queue.EnqueueAsync(OperationType.GameDetection, ConflictScope.Bulk(), "Game Detection",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), new GameDetectionRequestKey(DetectionScanType.Full), notice: scheduled);
        var actor = new ScheduleActor(ScheduleActorKind.Account, Guid.NewGuid(), "run-now-user");

        var joined = await queue.EnqueueAsync(OperationType.GameDetection, ConflictScope.Bulk(), "Game Detection",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), new GameDetectionRequestKey(DetectionScanType.Full),
            notice: new RunNotice(NotificationMode.All, RunTrigger.Manual, actor));

        Assert.Equal(waiting.OperationId, joined.OperationId);
        Assert.Equal(RunTrigger.Manual, scheduled.Trigger);
        Assert.Same(actor, scheduled.Actor);
    }

    // A run parked behind a full cache repair says so with a typed flag beside the cache clearing type.
    [Fact]
    public async Task ARunParkedBehindAFullRepair_CarriesTheRepairFlag()
    {
        var tracker = CreateTracker();
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        tracker.RegisterOperation(OperationType.CacheClearing, "Cache Repair", new CancellationTokenSource(),
            new CacheClearingRepair { FullRepair = true });

        var waitingRun = await queue.EnqueueAsync(OperationType.GameDetection, ConflictScope.Bulk(), "Game Detection",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), new GameDetectionRequestKey(DetectionScanType.Full));

        Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);
        var row = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == waitingRun.OperationId);
        Assert.Equal(OperationType.CacheClearing.ToWireString(), row.BlockedByOperationType);
        Assert.True(row.BlockedByFullRepair);
    }

    [Fact]
    public async Task ALogProcessingRequestWaitsBehindARunningPass()
    {
        var tracker = CreateTracker();
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        // The running pass may cover one datasource only, so it does not answer a request for all of them.
        var pass = tracker.RegisterOperation(OperationType.LogProcessing, "Log Processing", new CancellationTokenSource());
        var starts = 0;

        var request = await queue.EnqueueAsync(OperationType.LogProcessing, ConflictScope.Bulk(), "Log Processing",
            () => { Interlocked.Increment(ref starts); return Task.FromResult<Guid?>(Guid.NewGuid()); }, OperationRequestKey.Plain);

        Assert.Equal(OperationStartStatus.Queued, request.Status);
        Assert.NotEqual(OperationStartStatus.AlreadyRunning, request.Status);
        Assert.NotEqual(pass, request.OperationId);
        tracker.CompleteOperation(pass, success: true);
        await WaitForOperationAsync(tracker, request.OperationId, operation => operation.Status == OperationStatus.Completed);
        Assert.Equal(1, Volatile.Read(ref starts));
    }

    [Theory]
    [InlineData(OperationCancelResult.AlreadyFinished, true)]
    [InlineData(OperationCancelResult.Requested, false)]
    public async Task AnXThatLandsAsACardJoins_AnswersAlreadyFinished(OperationCancelResult answer, bool alreadyFinished)
    {
        var tracker = CreateTracker();
        var card = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        // The card has joined a run; its completion has not landed yet, so it still reads Waiting.
        var joining = CreateProxy<IUnifiedOperationTracker>((method, args) =>
            method.Name == nameof(IUnifiedOperationTracker.CancelOperation) ? (object)answer : method.Invoke(tracker, args));
        var controller = new OperationsController(joining,
            new OperationCancellationService(joining, new ProcessManager(NullLogger<ProcessManager>.Instance),
                OperationConflictTestServices.Owner, NullLogger<OperationCancellationService>.Instance),
            OperationConflictTestServices.Owner)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = new ServiceCollection()
                        .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
                        .BuildServiceProvider()
                }
            }
        };

        var response = Assert.IsType<OperationCancelResponse>(
            Assert.IsType<OkObjectResult>((await controller.CancelOperation(card)).Result).Value);

        Assert.Equal(alreadyFinished, response.AlreadyFinished);
        Assert.Equal(OperationStatus.Queued, tracker.GetOperation(card)!.Status);
    }

    [Fact]
    public async Task AForceStopThatLandsAsACardJoins_LeavesTheCard()
    {
        var tracker = CreateTracker();
        var card = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            initialStatus: OperationStatus.Queued);
        // The tracker answers a force stop on a card that has joined without touching it.
        var joining = CreateProxy<IUnifiedOperationTracker>((method, args) =>
            method.Name == nameof(IUnifiedOperationTracker.ForceKillOperation) ? (object)true : method.Invoke(tracker, args));
        var cancellation = new OperationCancellationService(joining, new ProcessManager(NullLogger<ProcessManager>.Instance),
            OperationConflictTestServices.Owner, NullLogger<OperationCancellationService>.Instance);

        Assert.True(await cancellation.ForceKillAsync(card));

        var waiting = tracker.GetOperation(card)!;
        Assert.Equal(OperationStatus.Queued, waiting.Status);
        Assert.False(waiting.Canceled);
        Assert.Equal(0, waiting.CompletedFlag);

        // A force stop the tracker carried out still ends the run as canceled.
        var running = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var direct = new OperationCancellationService(tracker, new ProcessManager(NullLogger<ProcessManager>.Instance),
            OperationConflictTestServices.Owner, NullLogger<OperationCancellationService>.Instance);
        Assert.True(await direct.ForceKillAsync(running));
        Assert.Equal(OperationStatus.Canceled, tracker.GetOperation(running)!.Status);
    }

    // No reader shows the cancel or force stop answer as text, so the answer carries no English sentence; the
    // browser reads alreadyFinished, and a failure carries its stage key.
    [Theory]
    [InlineData(false, OperationCancelResult.Requested, false)]
    [InlineData(false, OperationCancelResult.AlreadyFinished, false)]
    [InlineData(false, OperationCancelResult.Requested, true)]
    [InlineData(true, OperationCancelResult.Requested, false)]
    [InlineData(true, OperationCancelResult.Requested, true)]
    public async Task CancelAndForceStopAnswersCarryNoSentence(bool forceKill, OperationCancelResult answer, bool disposedDuringCancel)
    {
        var tracker = CreateTracker();
        var run = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        var answering = CreateProxy<IUnifiedOperationTracker>((method, args) => method.Name switch
        {
            nameof(IUnifiedOperationTracker.CancelOperation) or nameof(IUnifiedOperationTracker.ForceKillOperation)
                when disposedDuringCancel => throw new ObjectDisposedException("run"),
            nameof(IUnifiedOperationTracker.CancelOperation) when answer != OperationCancelResult.Requested => (object)answer,
            _ => method.Invoke(tracker, args)
        });
        var controller = new OperationsController(answering,
            new OperationCancellationService(answering, new ProcessManager(NullLogger<ProcessManager>.Instance),
                OperationConflictTestServices.Owner, NullLogger<OperationCancellationService>.Instance),
            OperationConflictTestServices.Owner)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = new ServiceCollection()
                        .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
                        .BuildServiceProvider()
                }
            }
        };

        object? body = forceKill
            ? Assert.IsType<OkObjectResult>((await controller.ForceKillAsync(run)).Result).Value
            : Assert.IsType<OkObjectResult>((await controller.CancelOperation(run)).Result).Value;

        using var json = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(body, body!.GetType(), System.Text.Json.JsonSerializerOptions.Web));
        Assert.False(json.RootElement.TryGetProperty("message", out _), json.RootElement.GetRawText());
        Assert.Equal(run, json.RootElement.GetProperty("operationId").GetGuid());
        tracker.CompleteOperation(run, false, canceled: true);
    }

    // A parked run's row reads the notice it was admitted with, and a duplicate request joins the
    // same waiting run.
    [Theory]
    [InlineData(NotificationMode.All, RunTrigger.Manual, RunVisibility.Card)]
    [InlineData(NotificationMode.All, RunTrigger.Scheduled, RunVisibility.Card)]
    [InlineData(NotificationMode.All, RunTrigger.Startup, RunVisibility.Card)]
    [InlineData(NotificationMode.Manual, RunTrigger.Manual, RunVisibility.Card)]
    [InlineData(NotificationMode.Manual, RunTrigger.Scheduled, RunVisibility.Background)]
    [InlineData(NotificationMode.Manual, RunTrigger.Startup, RunVisibility.Background)]
    [InlineData(NotificationMode.Silent, RunTrigger.Manual, RunVisibility.Background)]
    [InlineData(NotificationMode.Silent, RunTrigger.Scheduled, RunVisibility.Background)]
    [InlineData(NotificationMode.Silent, RunTrigger.Startup, RunVisibility.Background)]
    [InlineData(NotificationMode.Hidden, RunTrigger.Manual, RunVisibility.Hidden)]
    [InlineData(NotificationMode.Hidden, RunTrigger.Scheduled, RunVisibility.Hidden)]
    [InlineData(NotificationMode.Hidden, RunTrigger.Startup, RunVisibility.Hidden)]
    public async Task WaitingRun_UsesAdmittedModeAndTrigger(
        NotificationMode mode,
        RunTrigger trigger,
        RunVisibility visibility)
    {
        var tracker = CreateTracker();
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());
        var notice = new RunNotice(mode, trigger);
        var waitingRun = await queue.EnqueueAsync(OperationType.GameDetection, ConflictScope.Bulk(), "Game Detection",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), new GameDetectionRequestKey(DetectionScanType.Full), notice: notice);
        var duplicate = await queue.EnqueueAsync(OperationType.GameDetection, ConflictScope.Bulk(), "Game Detection",
            () => Task.FromResult<Guid?>(Guid.NewGuid()), new GameDetectionRequestKey(DetectionScanType.Full), notice: notice);
        Assert.Equal(waitingRun.OperationId, duplicate.OperationId);
        // The notice already holds that waiting card, so asking again parks no second waiter.
        Assert.Equal(waitingRun.OperationId, Assert.Single(tracker.GetWaitingOperations()).Id);
        Assert.Same(notice, tracker.GetOperation(waitingRun.OperationId)!.Notice);
        var row = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == waitingRun.OperationId);
        Assert.Equal("queued", row.Status);
        Assert.Equal(visibility, row.Visibility);
    }

    [Fact]
    public async Task EnqueueBehindActiveOperation_WaitingRowNamesBlockerAsync()
    {
        var tracker = CreateTracker();
        var conflictChecker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(
            tracker, conflictChecker, NullLogger<OperationWaitlistService>.Instance);

        tracker.RegisterOperation(
            OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource(), target: "steam");

        var waitingRun = await queue.EnqueueAsync(
            OperationType.GameDetection,
            ConflictScope.Bulk(),
            "Game Detection",
            () => Task.FromResult<Guid?>(Guid.NewGuid()),
            new GameDetectionRequestKey(DetectionScanType.Full));

        Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);
        var row = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == waitingRun.OperationId);
        Assert.Equal("queued", row.Status);
        Assert.Equal("Cache File Scan", row.BlockedByName);
        Assert.Equal(OperationType.CacheSizeScan.ToWireString(), row.BlockedByOperationType);
        Assert.Equal("steam", row.BlockedByTarget);
        var json = System.Text.Json.JsonSerializer.Serialize(row,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
        Assert.Contains("\"blockedByOperationType\":", json);
        Assert.Contains("\"blockedByTarget\":", json);
        // A waiter with no notice is a full card.
        Assert.Equal(RunVisibility.Card, row.Visibility);
    }

    [Fact]
    public async Task BlockerHandoff_WaitingRowNamesNewBlockerAsync()
    {
        var tracker = CreateTracker();
        var conflictChecker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(
            tracker, conflictChecker, NullLogger<OperationWaitlistService>.Instance);

        var firstBlockerId = tracker.RegisterOperation(
            OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());

        var startCalls = 0;
        var waitingRun = await queue.EnqueueAsync(
            OperationType.GameDetection,
            ConflictScope.Bulk(),
            "Game Detection",
            () =>
            {
                Interlocked.Increment(ref startCalls);
                return Task.FromResult<Guid?>(Guid.NewGuid());
            },
            new GameDetectionRequestKey(DetectionScanType.Full));
        Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);

        // A second conflicting operation is already active when the first blocker finishes, so
        // the promotion pass must keep the waiter parked and its row must name who blocks it NOW.
        tracker.RegisterOperation(
            OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        tracker.CompleteOperation(firstBlockerId, success: true);

        var waiting = await WaitForOperationAsync(tracker, waitingRun.OperationId, operation => operation.BlockedByName == "Eviction Scan");
        Assert.Equal(OperationStatus.Queued, waiting.Status);
        Assert.Equal("Game Detection", waiting.Name);
        Assert.Equal(0, startCalls);
        var row = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == waitingRun.OperationId);
        Assert.Equal("Eviction Scan", row.BlockedByName);
        Assert.Equal(OperationType.EvictionScan.ToWireString(), row.BlockedByOperationType);
        Assert.Null(row.BlockedByTarget);

        // Clearing the blocker clears its name, type and target together.
        tracker.SetBlockedByName(waitingRun.OperationId, null);
        row = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == waitingRun.OperationId);
        Assert.Null(row.BlockedByName);
        Assert.Null(row.BlockedByOperationType);
        Assert.Null(row.BlockedByTarget);
    }

    [Fact]
    public async Task SilentRun_KeepsItsBackgroundRowAndRecordsTheNewBlockerAsync()
    {
        var tracker = CreateTracker();
        var conflictChecker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(
            tracker, conflictChecker, NullLogger<OperationWaitlistService>.Instance);

        var firstBlockerId = tracker.RegisterOperation(
            OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());

        var startCalls = 0;
        var waitingRun = await queue.EnqueueAsync(
            OperationType.GameDetection,
            ConflictScope.Bulk(),
            "Game Detection",
            () =>
            {
                Interlocked.Increment(ref startCalls);
                return Task.FromResult<Guid?>(Guid.NewGuid());
            },
            new GameDetectionRequestKey(DetectionScanType.Full),
            notice: new RunNotice(NotificationMode.Silent, RunTrigger.Scheduled));

        Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);
        Assert.Equal(RunVisibility.Background, Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == waitingRun.OperationId).Visibility);

        // The blocker changes hands; the silent run's row records the new blocker and stays a
        // background row, because the recovery endpoint and the run list read that name for every
        // waiter.
        tracker.RegisterOperation(
            OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
        tracker.CompleteOperation(firstBlockerId, success: true);

        await WaitForOperationAsync(tracker, waitingRun.OperationId, operation => operation.BlockedByName == "Eviction Scan");
        var row = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == waitingRun.OperationId);
        Assert.Equal("Eviction Scan", row.BlockedByName);
        Assert.Equal(RunVisibility.Background, row.Visibility);
        Assert.Equal(0, startCalls);
    }

    [Fact]
    public async Task WaitingRecovery_ReturnsEveryParkedRunWithItsBlockerAsync()
    {
        var tracker = CreateTracker();
        var conflictChecker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(
            tracker, conflictChecker, NullLogger<OperationWaitlistService>.Instance);

        tracker.RegisterOperation(
            OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());

        var announced = await queue.EnqueueAsync(
            OperationType.GameDetection,
            ConflictScope.Bulk(),
            "Game Detection",
            () => Task.FromResult<Guid?>(Guid.NewGuid()),
            new GameDetectionRequestKey(DetectionScanType.Full));
        var silent = await queue.EnqueueAsync(
            OperationType.EvictionScan,
            ConflictScope.Bulk(),
            "Eviction Scan",
            () => Task.FromResult<Guid?>(Guid.NewGuid()),
            OperationRequestKey.Plain,
            notice: new RunNotice(NotificationMode.Silent, RunTrigger.Scheduled));

        Assert.Equal(OperationStartStatus.Queued, announced.Status);
        Assert.Equal(OperationStartStatus.Queued, silent.Status);

        var controller = new OperationsController(
            tracker,
            new OperationCancellationService(
                tracker,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                OperationConflictTestServices.Owner,
                NullLogger<OperationCancellationService>.Instance),
            OperationConflictTestServices.Owner)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = new ServiceCollection()
                        .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
                        .BuildServiceProvider()
                }
            }
        };

        // Both runs are parked, so the endpoint lists both; how each is drawn comes from its run row.
        var rows = Assert.IsType<List<WaitingOperationResponse>>(
            Assert.IsType<OkObjectResult>((await controller.GetWaitingOperations()).Result).Value);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, item => Assert.Equal("Cache File Scan", item.BlockedByName));
        // The blocker's type comes typed, so a reader names it in its own language.
        Assert.All(rows, item => Assert.Equal(OperationType.CacheSizeScan.ToWireString(), item.BlockedByOperationType));
        var runs = tracker.GetRuns().Runs;
        Assert.Equal(RunVisibility.Card, Assert.Single(runs, run => run.OperationId == announced.OperationId).Visibility);
        Assert.Equal(RunVisibility.Background, Assert.Single(runs, run => run.OperationId == silent.OperationId).Visibility);
    }

    [Fact]
    public async Task StartThrowsAtPromotion_WaitingCardFailsWithTheRealReasonAsync()
    {
        var tracker = CreateTracker();
        var conflictChecker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(
            tracker, conflictChecker, NullLogger<OperationWaitlistService>.Instance);

        var blockerId = tracker.RegisterOperation(
            OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());
        var waitingRun = await queue.EnqueueAsync(
            OperationType.GameDetection,
            ConflictScope.Bulk(),
            "Game Detection",
            () => throw new InvalidOperationException("datasource evidence is ambiguous"),
            new GameDetectionRequestKey(DetectionScanType.Full));
        Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);

        tracker.CompleteOperation(blockerId, success: true);

        // A thrown start is a permanent refusal for this run: the card must fail promptly with
        // the thrown message, never spin through the transient-gate retry loop first.
        var failed = await WaitForOperationAsync(tracker, waitingRun.OperationId, operation => operation.Status.IsTerminal());
        Assert.Equal(OperationStatus.Failed, failed.Status);
        Assert.Null(failed.NextOperationId);
        Assert.Equal("datasource evidence is ambiguous",
            Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == waitingRun.OperationId).Error);
    }

    [Fact]
    public void ScheduledServiceWithBackgroundOperation_ReportsRunning()
    {
        var tracker = CreateTracker();
        var probe = new IdleScheduledService("cacheSizeScan", TimeSpan.FromHours(1));
        var registry = CreateRegistry(probe, tracker);

        var idle = registry.GetAll().Single(s => s.Key == "cacheSizeScan");
        Assert.False(idle.IsRunning);

        // The loop is not executing (fire-and-forget start already returned); only the tracked
        // background operation says the scan is still going.
        var operationId = tracker.RegisterOperation(
            OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());
        var running = registry.GetAll().Single(s => s.Key == "cacheSizeScan");
        Assert.True(running.IsRunning);

        tracker.CompleteOperation(operationId, success: true);
        var finished = registry.GetAll().Single(s => s.Key == "cacheSizeScan");
        Assert.False(finished.IsRunning);
    }

    [Fact]
    public async Task TrackedOperationTerminal_BroadcastsSchedulesAsync()
    {
        var tracker = CreateTracker();
        var schedulesBroadcast = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = CreateProxy<ISignalRNotificationService>((method, args) =>
        {
            if (method.Name == nameof(ISignalRNotificationService.NotifyAllAsync))
            {
                if ((string)args![0]! == SignalREvents.SchedulesUpdated)
                {
                    schedulesBroadcast.TrySetResult();
                }

                return Task.CompletedTask;
            }

            return DefaultReturn(method.ReturnType);
        });
        ServiceScheduleRegistry schedules = CreateRegistry(
            new IdleScheduledService("cacheSizeScan", TimeSpan.FromHours(1)), tracker, notifications);
        ScheduleExecutionTestService.DetachRunEvents(schedules);

        // A background run ends with no work-state tick at all; the terminal event is the only
        // signal that can turn the running dot off, so it must drive a schedules broadcast.
        var operationId = tracker.RegisterOperation(
            OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());
        tracker.CompleteOperation(operationId, success: true);

        await schedulesBroadcast.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task BlockerClearedFiresOnEndRepairAndNotifyAsync()
    {
        var tracker = CreateTracker();
        using var raised = new SemaphoreSlim(0);
        tracker.BlockerCleared += () => raised.Release();

        tracker.EndRepair(Guid.NewGuid(), null);
        Assert.True(await raised.WaitAsync(TimeSpan.FromSeconds(5)));
        tracker.NotifyBlockerCleared();
        Assert.True(await raised.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task RepairEndPromotesParkedWaiterAsync()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(
            _root,
            apply: async (_, cancellationToken) =>
            {
                entered.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await release.Task.WaitAsync(cancellationToken);
            });
        var queue = new OperationWaitlistService(
            harness.Tracker,
            new OperationConflictChecker(harness.Tracker, harness.Owner, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        var repair = OperationConflictTestServices.NewCacheClearRepair(Guid.NewGuid());
        await harness.Owner.PrepareRepairAsync(repair, CancellationToken.None);
        await harness.Owner.StartWorkAsync(repair.Id, "alpha", CancellationToken.None);
        await harness.Owner.FinishRepairAsync(repair.Id, success: false, canceled: false, error: "interrupted");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var terminals = 0;
        harness.Tracker.OperationTerminal += _ => Interlocked.Increment(ref terminals);
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingRun = await queue.EnqueueAsync(OperationType.GameRemoval, ConflictScope.NamedGame("blizzard", "Diablo IV"),
            "Game Removal", () =>
            {
                started.TrySetResult(Volatile.Read(ref terminals));
                return Task.FromResult<Guid?>(Guid.NewGuid());
            }, OperationRequestKey.Plain);
        Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);

        release.TrySetResult();

        // The waiter starts with no operation ending before it: the repair's end alone wakes the queue.
        Assert.Equal(0, await started.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForceKillRecordsTheRepairOutcomeAndEndsTheJobAsync(bool workStarted)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(
            _root,
            // TaskCompletionSource.Task takes no token
            apply: async (_, cancellationToken) => await release.Task.WaitAsync(cancellationToken));
        var cancellation = new OperationCancellationService(harness.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance), harness.Owner,
            NullLogger<OperationCancellationService>.Instance);
        var emitted = new TaskCompletionSource<OperationRepair>(TaskCreationOptions.RunContinuationsAsynchronously);
        var emits = 0;
        var id = harness.Tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear", new CancellationTokenSource(),
            onTerminalEmit: _ =>
            {
                Interlocked.Increment(ref emits);
                emitted.TrySetResult(Assert.Single(harness.StateService.LoadOperationRepairs()));
                return Task.CompletedTask;
            },
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(OperationConflictTestServices.NewCacheClearRepair(id), CancellationToken.None);
        if (workStarted)
        {
            await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        }

        Assert.True(await cancellation.ForceKillAsync(id));
        Assert.True(await cancellation.ForceKillAsync(id));

        // The outcome was stored before the job's terminal was sent.
        var atTerminal = await emitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(workStarted ? OperationRepairPhase.Repairing : OperationRepairPhase.Completed, atTerminal.Phase);
        Assert.Equal(OperationStatus.Canceled, atTerminal.Outcome);
        var operation = harness.Tracker.GetOperation(id)!;
        Assert.Equal(1, operation.CompletedFlag);
        Assert.Equal(OperationStatus.Canceled, operation.Status);
        Assert.Equal(workStarted, operation.Repairing);
        Assert.Equal(1, Volatile.Read(ref emits));
    }

    [Fact]
    public async Task ForceKillEndsTheJobWhenTheOutcomeSaveFailsAsync()
    {
        var state = OperationRepairTests.CreateFailingStateService(_root);
        var applies = 0;
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(
            _root,
            stateService: state,
            apply: (_, _) =>
            {
                Interlocked.Increment(ref applies);
                return Task.CompletedTask;
            },
            waitUntil: (_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken));
        var cancellation = new OperationCancellationService(harness.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance), harness.Owner,
            NullLogger<OperationCancellationService>.Instance);
        var id = harness.Tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear", new CancellationTokenSource(),
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(OperationConflictTestServices.NewCacheClearRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        state.FailNextRepairWrite = true;

        Assert.True(await cancellation.ForceKillAsync(id));

        var operation = harness.Tracker.GetOperation(id)!;
        Assert.Equal(1, operation.CompletedFlag);
        Assert.Equal(OperationStatus.Canceled, operation.Status);
        Assert.True(operation.Repairing);
        Assert.Equal(id, harness.Owner.GetBlockingRepair()?.Id);
        Assert.Equal(0, Volatile.Read(ref applies));
    }

    [Fact]
    public async Task AJobThatSavesAfterAForceStopWhoseSaveFailedKeepsTheCancelAsync()
    {
        var state = OperationRepairTests.CreateFailingStateService(_root);
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(
            _root,
            stateService: state,
            apply: (_, _) => Task.CompletedTask,
            waitUntil: (_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken));
        var cancellation = new OperationCancellationService(harness.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance), harness.Owner,
            NullLogger<OperationCancellationService>.Instance);
        var id = harness.Tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear", new CancellationTokenSource(),
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(OperationConflictTestServices.NewCacheClearRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        state.FailNextRepairWrite = true;

        Assert.True(await cancellation.ForceKillAsync(id));
        // The job's own save as a clean cache clear makes it, after the force stop already ended the run canceled.
        await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null);

        Assert.Equal(OperationStatus.Canceled, state.LoadOperationRepairs().Single(repair => repair.Id == id).Outcome);
    }

    [Fact]
    public async Task ForceKillOfAnEndedOperationChangesNothingAsync()
    {
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(_root);
        var cancellation = new OperationCancellationService(harness.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance), harness.Owner,
            NullLogger<OperationCancellationService>.Instance);
        var id = harness.Tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear", new CancellationTokenSource(),
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(OperationConflictTestServices.NewCacheClearRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        harness.Tracker.CompleteOperation(id, success: true);
        var completedAt = harness.Tracker.GetOperation(id)!.CompletedAt;

        Assert.True(await cancellation.ForceKillAsync(id));

        var operation = harness.Tracker.GetOperation(id)!;
        Assert.Equal(OperationStatus.Completed, operation.Status);
        Assert.Equal(completedAt, operation.CompletedAt);
        Assert.False(operation.Repairing);
        Assert.Equal(OperationRepairPhase.Running, Assert.Single(harness.Owner.GetPendingRepairs()).Phase);
    }

    [Fact]
    public async Task AnEndingTheJobWritesWhileTheForceStopRunsIsLeftAsItIsAsync()
    {
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(_root);
        var cancellation = new OperationCancellationService(harness.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance), harness.Owner,
            NullLogger<OperationCancellationService>.Instance);
        var source = new CancellationTokenSource();
        var id = harness.Tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear", source,
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(OperationConflictTestServices.NewCacheClearRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        DateTime? completedAt = null;
        // The job's own success lands after the force stop's cancel and before its terminal check.
        source.Token.Register(() =>
        {
            harness.Tracker.CompleteOperation(id, success: true);
            completedAt = harness.Tracker.GetOperation(id)!.CompletedAt;
        });

        Assert.True(await cancellation.ForceKillAsync(id));

        var operation = harness.Tracker.GetOperation(id)!;
        Assert.Equal(OperationStatus.Completed, operation.Status);
        Assert.NotNull(completedAt);
        Assert.Equal(completedAt, operation.CompletedAt);
        Assert.Equal(OperationRepairPhase.Running, Assert.Single(harness.Owner.GetPendingRepairs()).Phase);
    }

    [Fact]
    public async Task AForceStopAfterTheJobSavedItsOutcomeEndsWithThatOutcomeAsync()
    {
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(_root);
        var cancellation = new OperationCancellationService(harness.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance), harness.Owner,
            NullLogger<OperationCancellationService>.Instance);
        var ended = new TaskCompletionSource<OperationTerminalInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = harness.Tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear", new CancellationTokenSource(),
            onTerminalEmit: terminal =>
            {
                ended.TrySetResult(terminal);
                return Task.CompletedTask;
            },
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(OperationConflictTestServices.NewCacheClearRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        // One datasource cleared and another failed, as the cache clear's failure catch saves it.
        await harness.Owner.SetRunWarningAsync(id, new RunWarning(
            "common.notifications.warnings.datasourcesNotCleared",
            new Dictionary<string, object?> { ["datasources"] = "beta" }));
        await harness.Owner.FinishRepairAsync(id, success: false, canceled: false, error: "Datasource beta failed",
            update: repair => repair.RunCompleted = true);

        Assert.True(await cancellation.ForceKillAsync(id));

        // The job's owner still completes the run, as the cache clear's failure catch does for a partly cleared clear.
        Assert.Equal(0, harness.Tracker.GetOperation(id)!.CompletedFlag);
        harness.Tracker.CompleteOperation(id, success: true);

        var operation = harness.Tracker.GetOperation(id)!;
        Assert.Equal(OperationStatus.Completed, operation.Status);
        Assert.Contains(operation.Warnings, warning =>
            warning.StageKey == "common.notifications.warnings.datasourcesNotCleared");
        var emitted = await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(emitted.Success);
        Assert.False(emitted.Canceled);
    }

    [Fact]
    public async Task AForceStopAfterALogPassSavedItsOutcomeLeavesTheEndingToTheOwnerAsync()
    {
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(
            _root,
            registrations: services => services.AddSingleton<ISignalRNotificationService>(
                new ScheduledRunReporterTests.CapturingNotificationService()));
        var cancellation = new OperationCancellationService(harness.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance), harness.Owner,
            NullLogger<OperationCancellationService>.Instance);
        var ended = new TaskCompletionSource<OperationTerminalInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = harness.Tracker.RegisterOperation(OperationType.LogProcessing, "Log Processing", new CancellationTokenSource(),
            onTerminalEmit: terminal =>
            {
                ended.TrySetResult(terminal);
                return Task.CompletedTask;
            },
            ownerCompletes: true);
        // The record a log pass prepares: a downloads refresh is all it owes, so its own save drops the record.
        await harness.Owner.PrepareRepairAsync(new OperationRepair
        {
            Id = id,
            Type = OperationType.LogProcessing,
            Name = "Log processing",
            StartedAt = DateTime.UtcNow,
            Sources =
            [
                new OperationRepairSource
                {
                    Datasource = "alpha",
                    LogRoot = "logs/alpha",
                    CacheRoot = "cache/alpha",
                    KeyScheme = "steam",
                    RefreshDownloads = true
                }
            ],
            LogProcessing = new LogProcessingRepair()
        }, CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null);
        Assert.False(harness.Owner.OwnsRepair(id));

        Assert.True(await cancellation.ForceKillAsync(id));

        // The pass's owner still completes the run with its own counts.
        Assert.Equal(0, harness.Tracker.GetOperation(id)!.CompletedFlag);
        harness.Tracker.CompleteOperation(id, success: true);

        Assert.Equal(OperationStatus.Completed, harness.Tracker.GetOperation(id)!.Status);
        var emitted = await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(emitted.Success);
        Assert.False(emitted.Canceled);
    }

    [Fact]
    public async Task AForceStopWhileTheJobsRunGoesOnAfterItsSaveEndsTheRunAtOnceAsync()
    {
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(_root);
        var cancellation = new OperationCancellationService(harness.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance), harness.Owner,
            NullLogger<OperationCancellationService>.Instance);
        var id = harness.Tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(NewScanRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        // The scan's early save, before its remove step and checkpoint tail.
        await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null,
            update: repair => repair.RunContinues = true);

        Assert.True(await cancellation.ForceKillAsync(id).WaitAsync(TimeSpan.FromSeconds(10)));

        var operation = harness.Tracker.GetOperation(id)!;
        Assert.Equal(1, operation.CompletedFlag);
        Assert.Equal(OperationStatus.Canceled, operation.Status);
        var stored = harness.StateService.LoadOperationRepairs().Single(repair => repair.Id == id);
        Assert.Equal(OperationStatus.Completed, stored.Outcome);
        Assert.True(stored.RunCanceled);
        // The force stop ended the run, so the scan's last save finds no run going on.
        Assert.False(stored.RunContinues);

        // The scan's last save after the stop records how the run ended.
        await harness.Owner.FinishRepairAsync(id, success: false, canceled: true, error: null);

        stored = harness.StateService.LoadOperationRepairs().Single(repair => repair.Id == id);
        Assert.False(stored.RunContinues);
        Assert.True(stored.RunCanceled);
    }

    [Fact]
    public async Task XWhileTheJobsRunGoesOnAfterItsSaveIsSavedAtOnceAsync()
    {
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(_root);
        var cancellation = new OperationCancellationService(harness.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance), harness.Owner,
            NullLogger<OperationCancellationService>.Instance);
        var controller = new OperationsController(harness.Tracker, cancellation, harness.Owner)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = new ServiceCollection()
                        .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
                        .BuildServiceProvider()
                }
            }
        };
        var id = harness.Tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(NewScanRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null,
            update: repair => repair.RunContinues = true);

        await controller.CancelOperation(id);

        // X leaves the ending to the scan, but the stop is saved already for a restart before the scan's last save.
        Assert.Equal(0, harness.Tracker.GetOperation(id)!.CompletedFlag);
        var stored = harness.StateService.LoadOperationRepairs().Single(repair => repair.Id == id);
        Assert.True(stored.RunCanceled);
        Assert.True(stored.RunContinues);

        // The scan passed its last token check, so its last save reports a clean run.
        await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null);

        Assert.Equal(OperationStatus.Canceled, harness.Tracker.GetOperation(id)!.Status);
        stored = harness.StateService.LoadOperationRepairs().Single(repair => repair.Id == id);
        Assert.False(stored.RunContinues);
        Assert.True(stored.RunCanceled);
    }

    [Fact]
    public async Task XThenARealFailureInTheScanTailEndsRedAsync()
    {
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(_root);
        var cancellation = new OperationCancellationService(harness.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance), harness.Owner,
            NullLogger<OperationCancellationService>.Instance);
        var controller = new OperationsController(harness.Tracker, cancellation, harness.Owner)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = new ServiceCollection()
                        .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
                        .BuildServiceProvider()
                }
            }
        };
        var id = harness.Tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(NewScanRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null,
            update: repair => repair.RunContinues = true);

        await controller.CancelOperation(id);

        // The remove step unwound on the canceled token, then the checkpoint tail failed for a real reason.
        await harness.Owner.FinishRepairAsync(id, success: false, canceled: false, error: "Database unavailable");
        harness.Tracker.CompleteOperation(id, success: false, error: "Database unavailable", canceled: false);

        Assert.Equal(OperationStatus.Failed, harness.Tracker.GetOperation(id)!.Status);
        var stored = harness.StateService.LoadOperationRepairs().Single(repair => repair.Id == id);
        Assert.False(stored.RunCanceled);
        Assert.False(stored.RunContinues);
        Assert.Equal("Database unavailable", stored.RunError);
    }

    [Fact]
    public async Task AForceStopThenARealFailureInTheScanTailStaysCanceledAsync()
    {
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(_root);
        var cancellation = new OperationCancellationService(harness.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance), harness.Owner,
            NullLogger<OperationCancellationService>.Instance);
        var id = harness.Tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(NewScanRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null,
            update: repair => repair.RunContinues = true);

        Assert.True(await cancellation.ForceKillAsync(id).WaitAsync(TimeSpan.FromSeconds(10)));

        await harness.Owner.FinishRepairAsync(id, success: false, canceled: false, error: "Database unavailable");
        harness.Tracker.CompleteOperation(id, success: false, error: "Database unavailable", canceled: false);

        Assert.Equal(OperationStatus.Canceled, harness.Tracker.GetOperation(id)!.Status);
        var stored = harness.StateService.LoadOperationRepairs().Single(repair => repair.Id == id);
        Assert.True(stored.RunCanceled);
    }

    [Fact]
    public async Task AFailingLastSaveBetweenAForceStopsSaveAndItsEndingStaysCanceledAsync()
    {
        var state = OperationRepairTests.CreateFailingStateService(_root);
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(_root, stateService: state);
        var id = harness.Tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(NewScanRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null,
            update: repair => repair.RunContinues = true);
        Task? lastSave = null;
        state.OnRepairWrite = contents =>
        {
            var repairs = System.Text.Json.JsonSerializer.Deserialize<List<OperationRepair>>(contents) ?? [];
            if (lastSave is null && repairs.Any(repair => repair.Id == id && repair.RunCanceled))
            {
                // The force stop's save holds the admission gate here; the scan's tail failed for a real reason, so
                // its last save waits for the gate.
                lastSave = harness.Owner.FinishRepairAsync(id, success: false, canceled: false, error: "Database unavailable");
            }
        };

        // The force stop's steps, with the scan's last save landing before the force stop completes the run.
        harness.Tracker.ForceKillOperation(id, followHandoff: true);
        Assert.False(await harness.Owner.RecordForceStopAsync(id));
        Assert.NotNull(lastSave);
        await lastSave.WaitAsync(TimeSpan.FromSeconds(10));
        harness.Tracker.CompleteOperation(id, success: false, canceled: true);
        harness.Tracker.CompleteOperation(id, success: false, error: "Database unavailable", canceled: false);

        Assert.Equal(OperationStatus.Canceled, harness.Tracker.GetOperation(id)!.Status);
        var stored = harness.StateService.LoadOperationRepairs().Single(repair => repair.Id == id);
        Assert.True(stored.RunCanceled);
        Assert.False(stored.RunContinues);
        Assert.Null(stored.RunError);
    }

    [Fact]
    public async Task AFailingLastSaveBeforeAForceStopEndsRedLiveAndSavedAsync()
    {
        var state = OperationRepairTests.CreateFailingStateService(_root);
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(_root, stateService: state);
        var cancellation = new OperationCancellationService(harness.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance), harness.Owner,
            NullLogger<OperationCancellationService>.Instance);
        var id = harness.Tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(NewScanRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null,
            update: repair => repair.RunContinues = true);
        Task<bool>? forceStop = null;
        state.OnRepairWrite = contents =>
        {
            var repairs = System.Text.Json.JsonSerializer.Deserialize<List<OperationRepair>>(contents) ?? [];
            if (forceStop is null && repairs.Any(repair => repair.Id == id && repair.RunError == "Database unavailable"))
            {
                // The scan's failing last save holds the admission gate here, so the force stop waits for it.
                forceStop = cancellation.ForceKillAsync(id);
            }
        };

        await harness.Owner.FinishRepairAsync(id, success: false, canceled: false, error: "Database unavailable");
        harness.Tracker.CompleteOperation(id, success: false, error: "Database unavailable", canceled: false);
        Assert.NotNull(forceStop);
        Assert.True(await forceStop.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(OperationStatus.Failed, harness.Tracker.GetOperation(id)!.Status);
        var stored = harness.StateService.LoadOperationRepairs().Single(repair => repair.Id == id);
        Assert.False(stored.RunCanceled);
        Assert.Equal("Database unavailable", stored.RunError);
    }

    [Fact]
    public async Task XWhoseSaveFailedStillEndsTheScanCanceledAsync()
    {
        var state = OperationRepairTests.CreateFailingStateService(_root);
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(_root, stateService: state);
        var id = harness.Tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(NewScanRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null,
            update: repair => repair.RunContinues = true);

        state.FailNextRepairWrite = true;
        harness.Tracker.CancelOperation(id);
        await harness.Owner.RecordCancelAsync(id);

        // The scan passed its last token check, so its last save reports a clean run.
        await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null);

        Assert.Equal(OperationStatus.Canceled, harness.Tracker.GetOperation(id)!.Status);
        var stored = harness.StateService.LoadOperationRepairs().Single(repair => repair.Id == id);
        Assert.True(stored.RunCanceled);
    }

    [Fact]
    public async Task XDuringTheScansEarlySaveIsSavedOnceThatSaveIsDoneAsync()
    {
        var state = OperationRepairTests.CreateFailingStateService(_root);
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(_root, stateService: state);
        var id = harness.Tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(NewScanRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        Task? pending = null;
        state.OnRepairWrite = contents =>
        {
            var repairs = System.Text.Json.JsonSerializer.Deserialize<List<OperationRepair>>(contents) ?? [];
            if (pending is null && repairs.Any(repair => repair.Id == id && repair.RunContinues))
            {
                // The early save holds the admission gate here, so the cancel waits for it.
                harness.Tracker.CancelOperation(id);
                pending = harness.Owner.RecordCancelAsync(id);
            }
        };

        await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null,
            update: repair => repair.RunContinues = true);

        Assert.NotNull(pending);
        await pending.WaitAsync(TimeSpan.FromSeconds(10));
        var stored = harness.StateService.LoadOperationRepairs().Single(repair => repair.Id == id);
        Assert.True(stored.RunCanceled);
    }

    [Fact]
    public async Task XBeforeTheScansEarlySaveIsKeptByThatSaveAsync()
    {
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(_root);
        var id = harness.Tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(NewScanRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);

        // The record shows no run going on yet, so this X finds nothing to save.
        harness.Tracker.CancelOperation(id);
        await harness.Owner.RecordCancelAsync(id);

        await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null,
            update: repair => repair.RunContinues = true);

        var stored = harness.StateService.LoadOperationRepairs().Single(repair => repair.Id == id);
        Assert.True(stored.RunContinues);
        Assert.True(stored.RunCanceled);
        Assert.Equal(OperationStatus.Canceled, harness.Tracker.GetOperation(id)!.Status);
    }

    [Fact]
    public async Task AFailedLastSaveIsWrittenWithTheRecordsNextSaveAsync()
    {
        var state = OperationRepairTests.CreateFailingStateService(_root);
        var repairBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(
            _root,
            stateService: state,
            // TaskCompletionSource.Task takes no token
            apply: async (_, cancellationToken) => await repairBlocked.Task.WaitAsync(cancellationToken));
        try
        {
            var id = harness.Tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource(),
                ownerCompletes: true);
            await harness.Owner.PrepareRepairAsync(NewScanRepair(id), CancellationToken.None);
            await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
            await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null,
                update: repair => repair.RunContinues = true);

            state.FailNextRepairWrite = true;
            await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null);
            await harness.Owner.SetRunWarningAsync(id, new RunWarning(
                "common.notifications.warnings.datasourcesFailed",
                new Dictionary<string, object?> { ["datasources"] = "alpha" }));

            Assert.False(harness.Owner.GetPendingRepairs().Single(repair => repair.Id == id).RunContinues);
            var stored = harness.StateService.LoadOperationRepairs().Single(repair => repair.Id == id);
            Assert.False(stored.RunContinues);
        }
        finally
        {
            repairBlocked.TrySetResult();
        }
    }

    private static OperationRepair NewScanRepair(Guid id) => new()
    {
        Id = id,
        Type = OperationType.EvictionScan,
        Name = "Eviction scan",
        StartedAt = DateTime.UtcNow,
        Sources =
        [
            new OperationRepairSource
            {
                Datasource = "alpha",
                LogRoot = "logs/alpha",
                CacheRoot = "cache/alpha",
                KeyScheme = "steam",
                RefreshDownloads = true
            }
        ],
        EvictionScan = new EvictionScanRepair()
    };

    [Fact]
    public async Task AJobThatEndsAfterAForceStopSavedItsCancelEndsCanceledAsync()
    {
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(_root);
        var id = harness.Tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear", new CancellationTokenSource(),
            ownerCompletes: true);
        await harness.Owner.PrepareRepairAsync(OperationConflictTestServices.NewCacheClearRepair(id), CancellationToken.None);
        await harness.Owner.StartWorkAsync(id, "alpha", CancellationToken.None);
        // The force stop's save, which a thread switch can leave before the job's own final save.
        await harness.Owner.RecordForceStopAsync(id);

        await harness.Owner.FinishRepairAsync(id, success: true, canceled: false, error: null,
            update: repair => repair.RunCompleted = true);
        harness.Tracker.CompleteOperation(id, success: true);

        Assert.Equal(OperationStatus.Canceled, harness.Tracker.GetOperation(id)!.Status);
    }

    [Fact]
    public void ALaterScheduledFailureLeavesAFailedOutRepairCard()
    {
        var tracker = CreateTracker();
        var schedules = CreateRegistry(new IdleScheduledService("cacheSizeScan", TimeSpan.FromHours(1)), tracker);
        // Detached and called directly, so the endings are handled in a known order.
        var handle = (Action<OperationInfo>)Delegate.CreateDelegate(typeof(Action<OperationInfo>), schedules,
            typeof(ServiceScheduleRegistry).GetMethod("OnTrackedOperationTerminal", BindingFlags.Instance | BindingFlags.NonPublic)!);
        tracker.OperationTerminal -= handle;
        OperationInfo Fail(bool owesRepair)
        {
            var id = tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());
            if (owesRepair) tracker.BeginRepair(id);
            tracker.CompleteOperation(id, success: false, error: "Disk read failed");
            var operation = tracker.GetOperation(id)!;
            handle(operation);
            return operation;
        }

        var repairFailed = Fail(owesRepair: true);
        tracker.EndRepair(repairFailed.Id, "Repair failed: disk gone");
        var plain = Fail(owesRepair: false);
        var latest = Fail(owesRepair: false);

        var kept = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == repairFailed.Id);
        Assert.False(kept.Closed);
        Assert.Equal("Repair failed: disk gone", kept.RepairError);
        Assert.Null(tracker.GetOperation(plain.Id));
        Assert.Equal(3, tracker.GetOperation(latest.Id)!.ConsecutiveFailures);
    }

    [Fact]
    public async Task AForceStopWithNoCancelFirstCancelsTheTokenBeforeTheChildExitsAsync()
    {
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var cancellation = new OperationCancellationService(tracker, processManager,
            OperationConflictTestServices.Owner, NullLogger<OperationCancellationService>.Instance);
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var operationId = tracker.RegisterOperation(OperationType.LogProcessing, "Log processing", cts, ownerCompletes: true);

        // A child that ignores the CANCEL line on stdin, like a purge that checks for a cancel only after
        // its whole pass: it dies only to the hard kill.
        var start = OperatingSystem.IsWindows()
            ? new System.Diagnostics.ProcessStartInfo("ping", "-n 60 127.0.0.1")
            : new System.Diagnostics.ProcessStartInfo("sleep", "60");
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var process = new System.Diagnostics.Process { StartInfo = start, EnableRaisingEvents = true };
        var tokenCanceledAtExit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) => tokenCanceledAtExit.TrySetResult(token.IsCancellationRequested);
        Assert.True(process.Start());
        try
        {
            tracker.AssociateProcess(operationId, process);

            Assert.True(await cancellation.ForceKillAsync(operationId));

            Assert.True(await tokenCanceledAtExit.Task.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal(OperationStatus.Canceled, tracker.GetOperation(operationId)!.Status);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    internal static UnifiedOperationTracker CreateTracker()
    {
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        return new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
    }

    // A bounded wait used as a failure detector: the queue promotes and re-checks blockers off the
    // calling thread, after the terminal that triggers it has returned.
    private static async Task<OperationInfo> WaitForOperationAsync(
        UnifiedOperationTracker tracker, Guid operationId, Func<OperationInfo, bool> reached)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (true)
        {
            if (tracker.GetOperation(operationId) is { } operation)
            {
                // The tracker writes an ending under this lock, the status before the id of the next run.
                lock (operation)
                {
                    if (reached(operation)) return operation;
                }
            }
            Assert.True(DateTime.UtcNow < deadline, $"Operation {operationId} never reached the expected state");
            await Task.Delay(10);
        }
    }

    private static ServiceScheduleRegistry CreateRegistry(
        ScheduledBackgroundService service,
        UnifiedOperationTracker tracker,
        ISignalRNotificationService? notifications = null)
    {
        notifications ??= CreateProxy<ISignalRNotificationService>((method, _) => DefaultReturn(method.ReturnType));
        var stateService = (IStateService)System.Reflection.DispatchProxy.Create<IStateService, NullReturningProxy>();
        return new ServiceScheduleRegistry(
            new IHostedService[] { service }, stateService, notifications,
            ScheduleExecutionTestService.Create(), tracker);
    }

    private static T CreateProxy<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = System.Reflection.DispatchProxy.Create<T, ProxyDispatch<T>>();
        ((ProxyDispatch<T>)(object)proxy).Handler = handler;
        return proxy;
    }

    [Fact]
    public async Task EnqueueBehindRunningLogRemoval_NamesBlockerServiceAndDatasourceAsync()
    {
        await using LogRemovalProgressTests.LogStepHarness harness = await LogRemovalProgressTests.LogStepHarness.CreateAsync();
        var child = new LogRemovalQuietStretchTests.QuietAfterReports(harness.Rust, [], TimeSpan.Zero);
        typeof(RustLogRemovalService)
            .GetField("_rustProcessHelper", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(harness.Removal, child);
        OperationWaitlistService queue = new(
            harness.Tracker,
            OperationConflictTestServices.Create(harness.Tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);

        Task<bool> running = harness.RunRemovalAsync();
        OperationStartResponse? waiting = null;
        try
        {
            await child.QuietStretchEntered.WaitAsync(TimeSpan.FromSeconds(30));
            waiting = await queue.EnqueueAsync(
                OperationType.LogRemoval,
                ConflictScope.Service("steam"),
                "Log Removal (steam @ lan2)",
                () => Task.FromResult<Guid?>(Guid.NewGuid()),
                new LogRemovalRequestKey("lan2"),
                target: "steam");

            Assert.Equal(OperationStartStatus.Queued, waiting.Status);
            OperationRun row = OperationRunPublishingTests.Run(harness.Tracker, waiting.OperationId);
            Assert.Equal("steam", row.BlockedByTarget);
            Assert.Equal("default", row.BlockedByDatasource);
        }
        finally
        {
            if (waiting is { Status: OperationStartStatus.Queued })
            {
                harness.Tracker.CancelOperation(waiting.OperationId);
            }
            child.Release();
            await running.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task EnqueueBehindRestoredLogRemoval_NamesBlockerServiceAndDatasourceAsync()
    {
        await using LogRemovalProgressTests.LogStepHarness harness = await LogRemovalProgressTests.LogStepHarness.CreateAsync();
        Guid repairId = Guid.NewGuid();
        OperationRepair repair = new()
        {
            Id = repairId,
            Type = OperationType.LogRemoval,
            Name = "Log Removal",
            StartedAt = DateTime.UtcNow,
            LogRemoval = new LogRemovalRepair { Service = "steam", Datasource = "default" }
        };
        await harness.Removal.RestoreRepairAsync(repair, CancellationToken.None);

        OperationWaitlistService queue = new(
            harness.Tracker,
            OperationConflictTestServices.Create(harness.Tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        OperationStartResponse? waiting = null;
        try
        {
            waiting = await queue.EnqueueAsync(
                OperationType.LogRemoval,
                ConflictScope.Service("steam"),
                "Log Removal (steam @ lan2)",
                () => Task.FromResult<Guid?>(Guid.NewGuid()),
                new LogRemovalRequestKey("lan2"),
                target: "steam");

            Assert.Equal(OperationStartStatus.Queued, waiting.Status);
            OperationRun row = OperationRunPublishingTests.Run(harness.Tracker, waiting.OperationId);
            Assert.Equal("steam", row.BlockedByTarget);
            Assert.Equal("default", row.BlockedByDatasource);
        }
        finally
        {
            if (waiting is { Status: OperationStartStatus.Queued })
            {
                harness.Tracker.CancelOperation(waiting.OperationId);
            }
            harness.Tracker.CompleteOperation(repairId, success: true);
        }
    }

    [Fact]
    public void BlockedByDatasource_TracksChangeClearAndQueueStart()
    {
        UnifiedOperationTracker tracker = CreateTracker();
        static OperationInfo BlockerIn(string datasource) => new()
        {
            Id = Guid.NewGuid(),
            Type = OperationType.LogRemoval,
            Name = "Log Removal",
            Target = "steam",
            Datasource = datasource
        };

        using var waitingCts = new CancellationTokenSource();
        Guid waitingId = tracker.RegisterOperation(
            OperationType.LogRemoval,
            "Log Removal (steam @ lan2)",
            waitingCts,
            initialStatus: OperationStatus.Queued,
            blockedBy: BlockerIn("default"),
            target: "steam",
            datasource: "lan2");

        OperationRun first = OperationRunPublishingTests.Run(tracker, waitingId);
        Assert.Equal("default", first.BlockedByDatasource);

        tracker.SetBlockedByName(waitingId, BlockerIn("lan2"));
        OperationRun changed = OperationRunPublishingTests.Run(tracker, waitingId);
        Assert.Equal("lan2", changed.BlockedByDatasource);
        Assert.True(changed.Revision > first.Revision);

        tracker.SetBlockedByName(waitingId, null);
        OperationRun cleared = OperationRunPublishingTests.Run(tracker, waitingId);
        Assert.Null(cleared.BlockedByDatasource);

        using var startingCts = new CancellationTokenSource();
        Guid startingId = tracker.RegisterOperation(
            OperationType.LogRemoval,
            "Log Removal (steam @ lan2)",
            startingCts,
            initialStatus: OperationStatus.Queued,
            blockedBy: BlockerIn("default"),
            target: "steam",
            datasource: "lan2");

        Assert.True(tracker.BeginWaitingOperation(startingId, null, null, null));
        OperationRun started = OperationRunPublishingTests.Run(tracker, startingId);
        Assert.Null(started.BlockedByDatasource);
    }

    private static object? DefaultReturn(Type returnType)
    {
        if (returnType == typeof(void))
        {
            return null;
        }

        if (returnType == typeof(Task))
        {
            return Task.CompletedTask;
        }

        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var resultType = returnType.GetGenericArguments()[0];
            var fromResult = typeof(Task)
                .GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(resultType);
            return fromResult.Invoke(null, [DefaultValue(resultType)]);
        }

        return DefaultValue(returnType);
    }

    private static object? DefaultValue(Type type)
        => !type.IsValueType || Nullable.GetUnderlyingType(type) != null
            ? null
            : Activator.CreateInstance(type);

    private class ProxyDispatch<T> : System.Reflection.DispatchProxy where T : class
    {
        public Func<MethodInfo, object?[]?, object?>? Handler { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler!(targetMethod!, args);
    }
}
