using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class ScheduledRunReporterCancelTests
{
    private const string StartedEventName = "ProbeRunStarted";
    private const string ProgressEventName = "ProbeRunProgress";
    private const string CompleteEventName = "ProbeRunComplete";

    private static readonly ScheduledRunEventNames Events = new(
        StartedEventName,
        ProgressEventName,
        CompleteEventName);

    [Fact]
    public async Task StartAsync_RegistersTheRunAndEndsItCanceled_WhenParentTokenIsCanceledAsync()
    {
        var notifications = new ScheduledRunReporterTests.CapturingNotificationService();
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        using var parentCts = new CancellationTokenSource();
        parentCts.Cancel();

        Guid operationId;
        await using (var reporter = new ScheduledRunReporter(
            notifications,
            tracker,
            "gameDetection",
            OperationType.GameDetection,
            Events,
            "probe.complete",
            new RunNotice(NotificationMode.All, RunTrigger.Manual),
            parentCts.Token))
        {
            await reporter.StartAsync("probe.starting");

            Assert.True(reporter.IsStarted);
            operationId = reporter.OperationId;
            Assert.NotEqual(Guid.Empty, operationId);
            Assert.Single(notifications.PayloadsFor<ScheduledRunStartedEvent>(StartedEventName));
        }

        ScheduledRunCompleteEvent ended = Assert.Single(notifications.PayloadsFor<ScheduledRunCompleteEvent>(CompleteEventName));
        Assert.Equal(operationId, ended.OperationId);
        Assert.True(ended.Canceled);
        Assert.Equal(OperationStatus.Canceled, ended.Status);
    }

    [Fact]
    public async Task RequestCancellation_ReturnsFalseWithoutThrowing_WhenUnstartedReporterIsDisposedAsync()
    {
        var notifications = new ScheduledRunReporterTests.CapturingNotificationService();
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var reporter = new ScheduledRunReporter(
            notifications,
            tracker,
            "gameDetection",
            OperationType.GameDetection,
            Events,
            "probe.complete",
            new RunNotice(NotificationMode.All, RunTrigger.Manual),
            CancellationToken.None);

        await reporter.DisposeAsync();

        bool canceled = reporter.RequestCancellation();

        Assert.False(canceled);
    }

    [Fact]
    public async Task RequestCancellation_ReturnsTrueAndCancelsToken_WhenUnstartedReporterIsAliveAsync()
    {
        var notifications = new ScheduledRunReporterTests.CapturingNotificationService();
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        await using var reporter = new ScheduledRunReporter(
            notifications,
            tracker,
            "gameDetection",
            OperationType.GameDetection,
            Events,
            "probe.complete",
            new RunNotice(NotificationMode.All, RunTrigger.Manual),
            CancellationToken.None);

        Assert.False(reporter.Token.IsCancellationRequested);

        bool canceled = reporter.RequestCancellation();

        Assert.True(canceled);
        Assert.True(reporter.Token.IsCancellationRequested);
    }
}
