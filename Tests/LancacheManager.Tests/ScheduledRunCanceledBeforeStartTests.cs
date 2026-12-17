using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A scheduled run (the Epic and Steam mappings among them) creates its reporter, hops onto a worker and only
/// then starts its card. A cancel can land before the card starts, while its Started broadcast is going out,
/// or after it. In every order the run gets one card that starts and then ends Canceled, so the run never
/// stops without a row and without a terminal broadcast.
/// </summary>
public sealed class ScheduledRunCanceledBeforeStartTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static readonly ScheduledRunEventNames Events = new(
        "ProbeRunStarted",
        "ProbeRunProgress",
        "ProbeRunComplete");

    public enum CancelMoment
    {
        BeforeStart,
        DuringStartedBroadcast,
        AfterStart
    }

    [Theory]
    [InlineData(CancelMoment.BeforeStart)]
    [InlineData(CancelMoment.DuringStartedBroadcast)]
    [InlineData(CancelMoment.AfterStart)]
    public async Task ACanceledRun_StartsItsCardAndEndsItCanceledInEveryOrderAsync(CancelMoment moment)
    {
        var notifications = new ScheduledRunReporterTests.CapturingNotificationService(
            moment == CancelMoment.DuringStartedBroadcast ? Events.Started : null);
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var work = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using (var reporter = new ScheduledRunReporter(
            notifications,
            tracker,
            "gameDetection",
            OperationType.GameDetection,
            Events,
            "probe.complete",
            new RunNotice(NotificationMode.All, RunTrigger.Manual),
            CancellationToken.None))
        {
            if (moment == CancelMoment.BeforeStart)
            {
                reporter.RequestCancellation();
            }

            Task run = RunAsync(reporter, work.Task);
            if (moment == CancelMoment.DuringStartedBroadcast)
            {
                await notifications.WhenBlockedSendBeginsAsync().WaitAsync(Wait);
                reporter.RequestCancellation();
                notifications.ReleaseBlockedSend();
            }
            else if (moment == CancelMoment.AfterStart)
            {
                await notifications.WhenEventAsync(Events.Started).WaitAsync(Wait);
                reporter.RequestCancellation();
            }

            try
            {
                await run.WaitAsync(Wait);
            }
            finally
            {
                work.TrySetResult();
            }
        }

        List<ScheduledRunStartedEvent> started = notifications.PayloadsFor<ScheduledRunStartedEvent>(Events.Started);
        List<ScheduledRunCompleteEvent> ended = notifications.PayloadsFor<ScheduledRunCompleteEvent>(Events.Complete);
        Assert.True(
            started.Count == 1 && ended.Count == 1,
            $"A cancel that landed {moment} left the run with {started.Count} Started and {ended.Count} terminal broadcasts, so no card shows that the run existed or that it was canceled");
        Assert.Equal(started[0].OperationId, ended[0].OperationId);
        Assert.Equal(OperationStatus.Canceled, ended[0].Status);
        Assert.Equal(OperationStatus.Canceled, tracker.GetOperation(started[0].OperationId)?.Status);
    }

    /// <summary>
    /// The run shape of a scheduled refresh (EpicMappingService.TryStartRefresh): start the card, work on the
    /// run's token, and end the card canceled when a cancel reaches the run.
    /// </summary>
    private static async Task RunAsync(ScheduledRunReporter reporter, Task work)
    {
        try
        {
            await reporter.StartAsync("probe.starting");
            // TaskCompletionSource.Task takes no token
            await work.WaitAsync(reporter.Token);
            await reporter.CompleteAsync(success: true);
        }
        catch (OperationCanceledException) when (reporter.Token.IsCancellationRequested)
        {
            await reporter.CompleteAsync(success: false, canceled: true);
        }
    }
}
