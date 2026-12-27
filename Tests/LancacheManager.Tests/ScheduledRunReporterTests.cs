using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Covers the ScheduledRunReporter invariants the pipeline-less scheduled services depend on:
/// monotonic percent, a single terminal even under a racing completion, run-stable notification
/// flags stamped into every payload, an awaited run-started ordering, and the success-100 /
/// failure-highest terminal percent.
/// </summary>
public class ScheduledRunReporterTests
{
    [Fact]
    public async Task FailedCheckpointCanCompleteThroughTheFailurePath()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        var cleanups = 0;
        await using var reporter = CreateReporter(notifications, tracker, onTerminalCleanup: () => cleanups++);
        await reporter.StartAsync("probe.starting");
        await Assert.ThrowsAsync<IOException>(() => reporter.CompleteAsync(true, commit: () => throw new IOException("Checkpoint unavailable")));
        Assert.Null(tracker.GetOperation(reporter.OperationId)!.CompletedAt);
        Assert.Empty(notifications.PayloadsFor<ScheduledRunCompleteEvent>(CompleteEventName));
        await reporter.CompleteAsync(false, "Checkpoint unavailable").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(notifications.PayloadsFor<ScheduledRunCompleteEvent>(CompleteEventName));
        Assert.Equal(1, cleanups);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalTerminalRejectsCheckpointWhilePreservingItsContext(bool canceled)
    {
        var notifications = new CapturingNotificationService(blockedEventName: ProgressEventName);
        var tracker = CreateTracker();
        await using var reporter = CreateReporter(notifications, tracker);
        await reporter.StartAsync("probe.starting");
        var progress = reporter.ReportAsync(35, "probe.running", new() { ["count"] = 3 });
        await notifications.WhenBlockedSendBeginsAsync().WaitAsync(TimeSpan.FromSeconds(10));
        tracker.CompleteOperation(reporter.OperationId, false, "External terminal", canceled: canceled);
        var committed = false;
        var completing = reporter.CompleteAsync(true, context: new() { ["count"] = 99 }, commit: () => committed = true);
        notifications.ReleaseBlockedSend();
        await progress;
        if (canceled) await Assert.ThrowsAsync<OperationCanceledException>(() => completing);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => completing);
        Assert.False(committed);
        var terminal = Assert.Single(notifications.PayloadsFor<ScheduledRunCompleteEvent>(CompleteEventName));
        Assert.Equal(3, terminal.Context!["count"]);
        Assert.Equal(canceled, terminal.Canceled);
    }

    [Fact]
    public async Task SuccessfulCheckpointStaysSuccessfulWhileTerminalTransportIsBlocked()
    {
        var notifications = new CapturingNotificationService(blockedEventName: CompleteEventName);
        var tracker = CreateTracker();
        var committed = false;
        var active = true;
        await using var reporter = CreateReporter(notifications, tracker, onTerminalCleanup: () => active = false);
        await reporter.StartAsync("probe.starting");
        var completing = reporter.CompleteAsync(true, commit: () => committed = true);
        await notifications.WhenBlockedSendBeginsAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(committed);
        Assert.True(active);
        Assert.Equal(OperationCancelResult.AlreadyFinished, tracker.CancelOperation(reporter.OperationId));
        notifications.ReleaseBlockedSend();
        await completing;
        Assert.False(active);
        var terminal = Assert.Single(notifications.PayloadsFor<ScheduledRunCompleteEvent>(CompleteEventName));
        Assert.True(terminal.Success);
        Assert.False(terminal.Canceled);
    }

    [Fact]
    public async Task CanceledParentPreventsCheckpointAndAllowsCancellationCompletion()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        using var parent = new CancellationTokenSource();
        await using ScheduledRunReporter reporter = CreateReporter(notifications, tracker, cancellationToken: parent.Token);
        await reporter.StartAsync("probe.starting");
        parent.Cancel();
        var committed = false;
        await Assert.ThrowsAsync<OperationCanceledException>(() => reporter.CompleteAsync(true, commit: () => committed = true));
        Assert.False(committed);
        await reporter.CompleteAsync(false, canceled: true);
        Assert.True(Assert.Single(notifications.PayloadsFor<ScheduledRunCompleteEvent>(CompleteEventName)).Canceled);
    }

    private const string StartedEventName = "ProbeRunStarted";
    private const string ProgressEventName = "ProbeRunProgress";
    private const string CompleteEventName = "ProbeRunComplete";

    private static readonly ScheduledRunEventNames Events = new(
        StartedEventName, ProgressEventName, CompleteEventName);

    private static UnifiedOperationTracker CreateTracker()
    {
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        return new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
    }

    private static ScheduledRunReporter CreateReporter(
        CapturingNotificationService notifications,
        UnifiedOperationTracker tracker,
        Action? onTerminalCleanup = null,
        RunNotice? notice = null,
        CancellationToken cancellationToken = default)
        => new(
            notifications,
            tracker,
            "gameDetection",
            OperationType.GameDetection,
            Events,
            "probe.complete",
            notice ?? new RunNotice(NotificationMode.All, RunTrigger.Manual),
            cancellationToken,
            onTerminalCleanup: onTerminalCleanup);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoticeCancellationReachesTheStartedReporter(bool cancelBeforeStart)
    {
        var tracker = CreateTracker();
        var notifications = new CapturingNotificationService();
        var notice = new RunNotice(NotificationMode.Silent, RunTrigger.Manual);
        using var pendingCts = new CancellationTokenSource();
        var pendingId = tracker.RegisterOperation(OperationType.GameDetection, "pending", pendingCts,
            initialStatus: OperationStatus.Queued, notice: notice);
        notice.Attach(tracker, pendingId);
        using var registration = pendingCts.Token.Register(() => notice.Cancel(tracker, pendingId));
        if (cancelBeforeStart) tracker.CancelOperation(pendingId);
        await using var reporter = CreateReporter(notifications, tracker, notice: notice);
        var token = reporter.Token;
        await reporter.StartAsync("probe.starting");
        if (!cancelBeforeStart) tracker.CancelOperation(pendingId);
        Assert.True(token.IsCancellationRequested);
        Assert.True(notice.Canceled);
        Assert.Equal(reporter.OperationId, notice.OperationId);
        Assert.NotEqual(Guid.Empty, reporter.OperationId);
        Assert.Single(notifications.PayloadsFor<ScheduledRunStartedEvent>(StartedEventName));
        await reporter.CompleteAsync(success: false, canceled: true);
        await reporter.CompleteAsync(success: false, canceled: true);
        Assert.Single(notifications.PayloadsFor<ScheduledRunCompleteEvent>(CompleteEventName));
    }

    [Fact]
    public async Task FinishedNoticeDoesNotCancelAnIndependentReporter()
    {
        var tracker = CreateTracker();
        var notifications = new CapturingNotificationService();
        var notice = new RunNotice(NotificationMode.Silent, RunTrigger.Manual);
        await using var first = CreateReporter(notifications, tracker, notice: notice);
        await first.StartAsync("probe.starting");
        var oldId = first.OperationId;
        await first.CompleteAsync(success: true);
        await using var next = CreateReporter(notifications, tracker,
            notice: new RunNotice(NotificationMode.Silent, RunTrigger.Manual));
        var token = next.Token;
        await next.StartAsync("probe.starting");
        Assert.Equal(OperationCancelResult.AlreadyFinished, tracker.CancelOperation(oldId));
        Assert.False(token.IsCancellationRequested);
        await next.CompleteAsync(success: true);
    }

    [Fact]
    public async Task HiddenReporterFailureRetainsNoticeAndError()
    {
        var tracker = CreateTracker();
        var notifications = new CapturingNotificationService();
        var notice = new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled);
        await using var reporter = CreateReporter(notifications, tracker, notice: notice);
        await reporter.StartAsync("probe.starting");
        Assert.Same(notice, tracker.GetOperation(reporter.OperationId)!.Notice);
        await reporter.CompleteAsync(success: false, error: "Connection closed");
        var terminal = Assert.Single(notifications.PayloadsFor<ScheduledRunCompleteEvent>(CompleteEventName));
        Assert.Equal("signalr.generic.failed", terminal.Error);
        Assert.Equal("Connection closed", tracker.GetOperation(reporter.OperationId)!.ErrorDetail);
        Assert.Equal(OperationStatus.Failed, terminal.Status);
        // The failure keeps the notice it was admitted with, so its kept row stays hidden.
        Assert.Equal(RunVisibility.Hidden, Assert.Single(tracker.GetRuns().Runs).Visibility);
    }

    [Fact]
    public async Task ReportAsync_ClampsPercentMonotonic_WhenALowerValueFollowsAHigherOneAsync()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        await using var reporter = CreateReporter(notifications, tracker);

        await reporter.StartAsync("probe.starting");
        await reporter.ReportAsync(50, "probe.running");
        await reporter.ReportAsync(30, "probe.running");
        await reporter.CompleteAsync(success: true);

        var progress = notifications.PayloadsFor<ScheduledRunProgressEvent>(ProgressEventName);
        Assert.Equal(2, progress.Count);
        Assert.Equal(50, progress[0].PercentComplete);
        Assert.Equal(50, progress[1].PercentComplete);
    }

    [Fact]
    public async Task StartAsync_IsAwaitedBeforeTheFirstProgressSendAsync()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        await using var reporter = CreateReporter(notifications, tracker);

        await reporter.StartAsync("probe.starting");
        await reporter.ReportAsync(10, "probe.running");
        await reporter.CompleteAsync(success: true);

        Assert.Equal(StartedEventName, notifications.Events[0].EventName);
        Assert.Equal(ProgressEventName, notifications.Events[1].EventName);
    }

    [Fact]
    // Visibility lives on the run row, so a silent run still sends every lifecycle event.
    public async Task SilentRun_SendsEveryLifecycleEventAndListsABackgroundRowAsync()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        await using var reporter = CreateReporter(notifications, tracker,
            notice: new RunNotice(NotificationMode.Silent, RunTrigger.Manual));

        await reporter.StartAsync("probe.starting");
        await reporter.ReportAsync(40, "probe.running");
        Assert.Equal(RunVisibility.Background, Assert.Single(tracker.GetRuns().Runs).Visibility);
        await reporter.CompleteAsync(success: true);

        var complete = await notifications.WhenEventAsync(CompleteEventName).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(notifications.PayloadsFor<ScheduledRunStartedEvent>(StartedEventName));
        Assert.Single(notifications.PayloadsFor<ScheduledRunProgressEvent>(ProgressEventName));
        Assert.True(Assert.IsType<ScheduledRunCompleteEvent>(complete.Payload).Success);
    }

    [Fact]
    public async Task CompleteAsync_SuccessTerminalCarries100Async()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        await using var reporter = CreateReporter(notifications, tracker);

        await reporter.StartAsync("probe.starting");
        await reporter.ReportAsync(40, "probe.running");
        await reporter.CompleteAsync(success: true);

        var complete = await notifications.WhenEventAsync(CompleteEventName).WaitAsync(TimeSpan.FromSeconds(5));
        var payload = Assert.IsType<ScheduledRunCompleteEvent>(complete.Payload);

        Assert.True(payload.Success);
        Assert.Equal(100, payload.PercentComplete);
        Assert.Null(payload.Error);
    }

    [Fact]
    public async Task CompleteAsync_FailureTerminalCarriesHighestSentPercentAsync()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        await using var reporter = CreateReporter(notifications, tracker);

        await reporter.StartAsync("probe.starting");
        await reporter.ReportAsync(60, "probe.running");
        await reporter.CompleteAsync(success: false, error: "boom");

        var complete = await notifications.WhenEventAsync(CompleteEventName).WaitAsync(TimeSpan.FromSeconds(5));
        var payload = Assert.IsType<ScheduledRunCompleteEvent>(complete.Payload);

        Assert.False(payload.Success);
        Assert.Equal(60, payload.PercentComplete);
        Assert.Equal("signalr.generic.failed", payload.Error);
    }

    [Fact]
    public async Task CompleteAsync_TextFailureWithItsOwnKeyEndsOnTheKeyWithItsValuesAsync()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        await using var reporter = CreateReporter(notifications, tracker);

        await reporter.StartAsync("probe.starting");
        await reporter.CompleteAsync(
            success: false,
            error: "boom",
            stageKey: "signalr.epicMapping.failed",
            context: new Dictionary<string, object?> { ["errorDetail"] = "boom" });

        var run = tracker.GetOperation(reporter.OperationId)!;
        Assert.Equal("signalr.epicMapping.failed", run.Message);
        Assert.Equal("boom", run.ErrorDetail);
        Assert.Equal("signalr.epicMapping.failed", run.FailureReason?.StageKey);
        Assert.Equal("boom", run.FailureReason?.Context["errorDetail"]);

        var complete = await notifications.WhenEventAsync(CompleteEventName).WaitAsync(TimeSpan.FromSeconds(5));
        var ended = Assert.IsType<ScheduledRunCompleteEvent>(complete.Payload);
        // The outcome key names the failure, and the browser words it with the event's context.
        Assert.Equal("signalr.epicMapping.failed", ended.StageKey);
        Assert.Null(ended.Error);
    }

    [Fact]
    public async Task CompleteAsync_TextFailureWithNoKeyEndsOnTheGenericFailedKeyAsync()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        await using var reporter = CreateReporter(notifications, tracker);

        await reporter.StartAsync("probe.starting");
        await reporter.CompleteAsync(success: false, error: "boom");

        var run = tracker.GetOperation(reporter.OperationId)!;
        Assert.Equal("signalr.generic.failed", run.Message);
        Assert.Equal("boom", run.ErrorDetail);
    }

    [Fact]
    public async Task CompleteAsync_CancellationCarriesCanceledStatusAndHighestSentPercentAsync()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        await using var reporter = CreateReporter(notifications, tracker);

        await reporter.StartAsync("probe.starting");
        await reporter.ReportAsync(35, "probe.running");
        await reporter.CompleteAsync(
            success: false,
            error: "Stopped before finishing",
            canceled: true,
            stageKey: "probe.canceled");

        var complete = await notifications.WhenEventAsync(CompleteEventName).WaitAsync(TimeSpan.FromSeconds(5));
        var payload = Assert.IsType<ScheduledRunCompleteEvent>(complete.Payload);

        Assert.False(payload.Success);
        Assert.True(payload.Canceled);
        Assert.Equal(OperationStatus.Canceled, payload.Status);
        Assert.Equal(35, payload.PercentComplete);
        Assert.Equal("probe.canceled", payload.StageKey);
    }

    [Fact]
    public async Task CompleteAsync_FailureWithNoErrorAndNoOwnStageKeyStillNamesAFailureAsync()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        await using var reporter = CreateReporter(notifications, tracker);

        await reporter.StartAsync("probe.starting");
        await reporter.CompleteAsync(success: false);

        var complete = await notifications.WhenEventAsync(CompleteEventName).WaitAsync(TimeSpan.FromSeconds(5));
        var payload = Assert.IsType<ScheduledRunCompleteEvent>(complete.Payload);

        // The key here is the run's all-outcomes complete key, whose text reads as a finished run, and
        // the frontend renders a failed card from the error ahead of the key. Leaving the error empty
        // would put "complete" on a card that failed.
        Assert.Equal("probe.complete", payload.StageKey);
        Assert.False(string.IsNullOrEmpty(payload.Error));
    }

    [Fact]
    public async Task CompleteAsync_ParentTokenCancellationStillEmitsCanceledTerminalAsync()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        using var stoppingCts = new CancellationTokenSource();
        await using var reporter = CreateReporter(
            notifications,
            tracker,
            cancellationToken: stoppingCts.Token);

        await reporter.StartAsync("probe.starting");
        await reporter.ReportAsync(45, "probe.running");
        stoppingCts.Cancel();
        await reporter.CompleteAsync(
            success: false,
            error: "Stopped before finishing",
            canceled: true);

        var payload = notifications.PayloadsFor<ScheduledRunCompleteEvent>(CompleteEventName).Single();
        Assert.True(payload.Canceled);
        Assert.Equal(OperationStatus.Canceled, payload.Status);
        Assert.Equal(45, payload.PercentComplete);
    }

    // The run list reads the notice registered with the operation, so a silent run is still a
    // background row after a page refresh.
    [Theory]
    [InlineData(NotificationMode.All, RunTrigger.Scheduled, RunVisibility.Card)]
    [InlineData(NotificationMode.Manual, RunTrigger.Scheduled, RunVisibility.Background)]
    [InlineData(NotificationMode.Manual, RunTrigger.Manual, RunVisibility.Card)]
    [InlineData(NotificationMode.Silent, RunTrigger.Manual, RunVisibility.Background)]
    [InlineData(NotificationMode.Hidden, RunTrigger.Manual, RunVisibility.Hidden)]
    public async Task StartAsync_RegistersItsNoticeWithTheOperationAsync(NotificationMode mode, RunTrigger trigger, RunVisibility visibility)
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        var notice = new RunNotice(mode, trigger);
        await using var reporter = CreateReporter(notifications, tracker, notice: notice);

        await reporter.StartAsync("probe.starting");

        var operation = tracker.GetActiveOperations(OperationType.GameDetection).Single();
        Assert.Same(notice, operation.Notice);
        var metadata = Assert.IsType<Dictionary<string, object?>>(operation.Metadata);
        Assert.Equal(new[] { "context", "integrationLogin" }, metadata.Keys.Order());
        Assert.Equal(visibility, Assert.Single(tracker.GetRuns().Runs).Visibility);

        await reporter.CompleteAsync(success: true);
    }

    [Fact]
    public async Task HiddenNoticePersistsAcrossEveryLifecycleEventAsync()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        var notice = new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled);
        await using var reporter = CreateReporter(notifications, tracker, notice: notice);

        await reporter.StartAsync("probe.starting");
        await reporter.ReportAsync(25, "probe.running");

        var operation = tracker.GetActiveOperations(OperationType.GameDetection).Single();
        Assert.Same(notice, operation.Notice);
        Assert.Equal(RunVisibility.Hidden, Assert.Single(tracker.GetRuns().Runs).Visibility);
        Assert.Single(notifications.PayloadsFor<ScheduledRunStartedEvent>(StartedEventName));
        Assert.Single(notifications.PayloadsFor<ScheduledRunProgressEvent>(ProgressEventName));

        await reporter.CompleteAsync(success: true);
        Assert.Single(notifications.PayloadsFor<ScheduledRunCompleteEvent>(CompleteEventName));
        Assert.Equal(RunVisibility.Hidden, Assert.Single(tracker.GetRuns().Runs).Visibility);
    }

    [Fact]
    public async Task ReportAsync_MirrorsLatestContextIntoOperationMetadataAsync()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        await using var reporter = CreateReporter(notifications, tracker);

        await reporter.StartAsync("probe.starting", new Dictionary<string, object?> { ["processed"] = 0, ["total"] = 8 });
        await reporter.ReportAsync(50, "probe.running", new Dictionary<string, object?> { ["processed"] = 4, ["total"] = 8 });

        // The run-status recovery endpoint reads the latest interpolation context from the tracked
        // operation's metadata under this exact key so a mid-run refresh rehydrates the card with its
        // {{processed}}/{{total}} values rather than a bare stage key.
        var operation = tracker.GetActiveOperations(OperationType.GameDetection).Single();
        var metadata = Assert.IsType<Dictionary<string, object?>>(operation.Metadata);
        var context = Assert.IsType<Dictionary<string, object?>>(metadata["context"]);
        Assert.Equal(4, context["processed"]);
        Assert.Equal(8, context["total"]);

        await reporter.CompleteAsync(success: true);
    }

    [Fact]
    public async Task CompleteAsync_EmitsExactlyOneTerminal_WhenARacingCompletionFollowsAsync()
    {
        var notifications = new CapturingNotificationService();
        var tracker = CreateTracker();
        await using var reporter = CreateReporter(notifications, tracker);

        await reporter.StartAsync("probe.starting");
        await reporter.ReportAsync(70, "probe.running");

        var operationId = tracker.GetActiveOperations(OperationType.GameDetection).Single().Id;

        // The reporter completes, then a racing force-kill (e.g. universal cancel) completes the same op.
        await reporter.CompleteAsync(success: true);
        tracker.CompleteOperation(operationId, success: false, error: "duplicate complete should be a no-op");

        await notifications.WhenEventAsync(CompleteEventName).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(notifications.PayloadsFor<ScheduledRunCompleteEvent>(CompleteEventName));
    }

    [Fact]
    public async Task ExternalCompletion_WaitsForInFlightStartedSendAsync()
    {
        var notifications = new CapturingNotificationService(blockedEventName: StartedEventName);
        var tracker = CreateTracker();
        await using var reporter = CreateReporter(notifications, tracker);

        var startTask = reporter.StartAsync("probe.starting");
        await notifications.WhenBlockedSendBeginsAsync().WaitAsync(TimeSpan.FromSeconds(5));

        tracker.CompleteOperation(
            reporter.OperationId,
            success: false,
            error: "force-killed while start was in flight");

        Assert.Empty(notifications.PayloadsFor<ScheduledRunCompleteEvent>(CompleteEventName));

        notifications.ReleaseBlockedSend();
        await startTask;
        await notifications.WhenEventAsync(CompleteEventName).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(
            [StartedEventName, CompleteEventName],
            notifications.Events.Select(captured => captured.EventName).ToArray());
    }

    [Fact]
    public async Task ExternalTerminalKeepsAcceptedContextWhenWorkerFinishesLater()
    {
        var notifications = new CapturingNotificationService(blockedEventName: ProgressEventName);
        var tracker = CreateTracker();
        await using var reporter = CreateReporter(notifications, tracker);
        await reporter.StartAsync("probe.starting");
        var progress = reporter.ReportAsync(35, "probe.running",
            new Dictionary<string, object?> { ["count"] = 3 });
        await notifications.WhenBlockedSendBeginsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        tracker.CompleteOperation(reporter.OperationId, false, error: "external failure");
        var completion = reporter.CompleteAsync(true, stageKey: "probe.late",
            context: new Dictionary<string, object?> { ["count"] = 99 });
        notifications.ReleaseBlockedSend();
        await Task.WhenAll(progress, completion).WaitAsync(TimeSpan.FromSeconds(5));
        await reporter.ReportAsync(99, "probe.late");
        var terminal = Assert.Single(notifications.PayloadsFor<ScheduledRunCompleteEvent>(CompleteEventName));
        Assert.Equal("external failure", terminal.Error);
        Assert.Equal("probe.complete", terminal.StageKey);
        Assert.Equal(3, terminal.Context!["count"]);
        Assert.Single(notifications.PayloadsFor<ScheduledRunProgressEvent>(ProgressEventName));
        var bag = Assert.IsType<Dictionary<string, object?>>(tracker.GetOperation(reporter.OperationId)!.Metadata);
        Assert.Equal(3, Assert.IsType<Dictionary<string, object?>>(bag["context"])["count"]);
    }

    [Fact]
    public async Task TerminalTransport_HoldsProducerOwnershipUntilCompleteIsPublishedAsync()
    {
        var notifications = new CapturingNotificationService(blockedEventName: CompleteEventName);
        var tracker = CreateTracker();
        var producerActive = 1;
        await using var first = CreateReporter(
            notifications,
            tracker,
            onTerminalCleanup: () => Interlocked.Exchange(ref producerActive, 0));

        await first.StartAsync("probe.starting");
        var firstOperationId = first.OperationId;
        var completion = first.CompleteAsync(success: true);
        await notifications.WhenBlockedSendBeginsAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(completion.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref producerActive));
        Assert.Equal(1, Interlocked.CompareExchange(ref producerActive, 1, 0));

        notifications.ReleaseBlockedSend();
        await completion;

        Assert.Equal(0, Volatile.Read(ref producerActive));
        Assert.Equal(0, Interlocked.CompareExchange(ref producerActive, 1, 0));

        await using var second = CreateReporter(
            notifications,
            tracker,
            onTerminalCleanup: () => Interlocked.Exchange(ref producerActive, 0));
        await second.StartAsync("probe.starting");
        var secondOperationId = second.OperationId;
        await second.CompleteAsync(success: true);

        var lifecycle = notifications.Events
            .Where(captured => captured.Payload is ScheduledRunStartedEvent or ScheduledRunCompleteEvent)
            .Select(captured => (
                captured.EventName,
                OperationId: captured.Payload switch
                {
                    ScheduledRunStartedEvent started => started.OperationId,
                    ScheduledRunCompleteEvent complete => complete.OperationId,
                    _ => Guid.Empty
                }))
            .ToArray();

        Assert.Equal(
            [
                (StartedEventName, firstOperationId),
                (CompleteEventName, firstOperationId),
                (StartedEventName, secondOperationId),
                (CompleteEventName, secondOperationId)
            ],
            lifecycle);
    }

    internal sealed record CapturedEvent(string EventName, object? Payload);

    internal sealed class CapturingNotificationService : ISignalRNotificationService
    {
        private readonly object _lock = new();
        private readonly List<CapturedEvent> _events = new();
        private readonly Dictionary<string, TaskCompletionSource<CapturedEvent>> _waiters = new();
        private readonly string? _blockedEventName;
        private readonly TaskCompletionSource _blockedSendBegan =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _blockedSendRelease =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CapturingNotificationService(string? blockedEventName = null)
        {
            _blockedEventName = blockedEventName;
        }

        public List<CapturedEvent> Events
        {
            get { lock (_lock) { return _events.ToList(); } }
        }

        public List<TPayload> PayloadsFor<TPayload>(string eventName)
        {
            lock (_lock)
            {
                return _events
                    .Where(e => e.EventName == eventName && e.Payload is TPayload)
                    .Select(e => (TPayload)e.Payload!)
                    .ToList();
            }
        }

        public Task<CapturedEvent> WhenEventAsync(string eventName)
        {
            lock (_lock)
            {
                var existing = _events.FirstOrDefault(e => e.EventName == eventName);
                if (existing != null)
                {
                    return Task.FromResult(existing);
                }

                if (!_waiters.TryGetValue(eventName, out var tcs))
                {
                    tcs = new TaskCompletionSource<CapturedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters[eventName] = tcs;
                }

                return tcs.Task;
            }
        }

        private void Capture(string eventName, object? payload)
        {
            var captured = new CapturedEvent(eventName, payload);
            lock (_lock)
            {
                _events.Add(captured);
                if (_waiters.Remove(eventName, out var tcs))
                {
                    tcs.TrySetResult(captured);
                }
            }
        }

        public async Task NotifyAllAsync(string eventName, object? data = null)
        {
            if (string.Equals(eventName, _blockedEventName, StringComparison.Ordinal))
            {
                _blockedSendBegan.TrySetResult();
                await _blockedSendRelease.Task;
            }

            Capture(eventName, data);
        }

        public Task WhenBlockedSendBeginsAsync() => _blockedSendBegan.Task;

        public void ReleaseBlockedSend() => _blockedSendRelease.TrySetResult();

        public void NotifyAllFireAndForget(string eventName, object? data = null) => Capture(eventName, data);

        public Task NotifyOperationFailedAsync(string eventName, IOperationComplete failedEvent)
        {
            Capture(eventName, failedEvent);
            return Task.CompletedTask;
        }

        public Task SendToPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task SendToEpicPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task SendToBattleNetPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task SendToRiotPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task SendToXboxPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task NotifyAdminAsync(string eventName, object? data = null) => Task.CompletedTask;
        public Task NotifyAdminAsync(string eventName, object? body, bool mainAdminOnly) => Task.CompletedTask;
        public Task NotifySessionAsync(string eventName, object? body, SessionAudience audience) => NotifyAllAsync(eventName, body);
        public Task NotifyGuestAsync(string eventName, object? data = null) => Task.CompletedTask;
        public Task NotifyGroupAsync(string groupName, string eventName, object? data = null) => Task.CompletedTask;
    }
}
