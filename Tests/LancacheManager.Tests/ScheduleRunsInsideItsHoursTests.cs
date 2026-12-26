using System.Reflection;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Services.Scheduling;
using LancacheManager.Models;
using GatedConfigurableProbeService = LancacheManager.Tests.ConfigurableScheduledServiceManualRunTests.GatedConfigurableProbeService;
using LoopProbe = LancacheManager.Tests.ScheduleRunQueueTests.LoopProbe;

namespace LancacheManager.Tests;

/// <summary>
/// A schedule with hours starts its own runs inside them, also a run that was held for a download and the retry of a run
/// that failed, on both schedule loops. A person's Run Now is not held to the hours.
/// </summary>
[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class ScheduleRunsInsideItsHoursTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("configurable", false)]
    [InlineData("configurable", true)]
    [InlineData("background", false)]
    [InlineData("background", true)]
    public async Task AHeldRunReleasedAfterTheHoursIsSkippedAsync(string loop, bool open)
    {
        using Probe probe = Create(loop, failFirstRun: false, onFirstRun: () => { });
        ScheduledServiceBase schedule = probe.Schedule;
        var runNowEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        schedule.RunCompleted = (notice, _, _, _, _, _) =>
        {
            if (notice.Trigger == RunTrigger.Manual) runNowEnded.TrySetResult();
        };
        schedule.UpdateCustomSchedule(Hours(open));
        await schedule.StartAsync(CancellationToken.None);
        try
        {
            await OperationRepairTests.WaitForAsync(() => schedule.NextRunUtc is not null);
            await schedule.HoldRunAsync(new RunNotice(NotificationMode.All, RunTrigger.Scheduled), _ => { });
            schedule.ReleaseHeldRun(_ => null);
            await WaitUntilIdleAsync(probe);

            int runs = probe.RunCount();
            Assert.True(runs == (open ? 1 : 0), $"{runs} held run(s) of the {loop} loop started, with now inside its hours: {open}");

            await schedule.TryTriggerImmediateRunAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual));
            await runNowEnded.Task.WaitAsync(Bound);
            Assert.Equal(runs + 1, probe.RunCount());
        }
        finally
        {
            await schedule.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("configurable", false, false)]
    [InlineData("configurable", true, false)]
    [InlineData("background", false, false)]
    [InlineData("background", true, false)]
    // A person's scan of another type runs between the failure and the retry.
    [InlineData("background", false, true)]
    [InlineData("background", true, true)]
    public async Task ARetryThatComesDueAfterTheHoursIsSkippedAsync(string loop, bool staysOpen, bool extraScan)
    {
        CustomSchedule hours = Hours(open: true);
        ScheduledServiceBase? schedule = null;
        using Probe probe = Create(loop, failFirstRun: true, onFirstRun: () =>
        {
            if (extraScan)
                _ = schedule!.TryTriggerImmediateRunAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual)
                {
                    RequestedScanType = DetectionScanType.Full
                });
            // The loop reads the system clock, so the hours end while the run works in place of the time passing. A
            // saved change would wake the loop and drop the retry for that reason.
            if (!staysOpen)
                typeof(CustomSchedule).GetProperty(nameof(CustomSchedule.WindowStart))!
                    .SetValue(hours, Hours(open: false).WindowStart);
        });
        schedule = probe.Schedule;
        var firstRunEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        schedule.RunCompleted = (_, _, _, _, _, _) => firstRunEnded.TrySetResult();
        schedule.UpdateCustomSchedule(hours);
        await schedule.StartAsync(CancellationToken.None);
        try
        {
            await OperationRepairTests.WaitForAsync(() => schedule.NextRunUtc is not null);
            await schedule.HoldRunAsync(new RunNotice(NotificationMode.All, RunTrigger.Scheduled), _ => { });
            schedule.ReleaseHeldRun(_ => null);
            await firstRunEnded.Task.WaitAsync(Bound);
            // The next planned time is back as soon as the retry is dropped, before the person's scan has run. The loop
            // sleeps only when no run is left to take, and the retry has no delay here, so it is past both by then.
            await OperationRepairTests.WaitForAsync(() => IsAsleep(schedule));
            Assert.True(schedule.NextRunUtc > DateTime.UtcNow.AddHours(1));

            int runs = probe.RunCount() - (extraScan ? 1 : 0);
            Assert.True(runs == (staysOpen ? 2 : 1), $"{runs} run(s) of the {loop} loop started, with the hours still open: {staysOpen}");
        }
        finally
        {
            await schedule.StopAsync(CancellationToken.None);
        }
    }

    // Only a sleep of the loop makes this source, and the wake that ends the sleep cancels it, so the wake for the first
    // run left a canceled one or none.
    private static bool IsAsleep(ScheduledServiceBase schedule)
        => typeof(ScheduledServiceBase).GetField("_intervalChangedCts", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(schedule) is CancellationTokenSource { IsCancellationRequested: false };

    // The loop is done with a held run once that run no longer waits and is not the run in progress.
    private static async Task WaitUntilIdleAsync(Probe probe)
    {
        using CancellationTokenSource limit = new();
        limit.CancelAfter(Bound);
        while (await probe.HasPendingRunAsync() || (await probe.Schedule.ReadRunStatusAsync()).Run is not null)
            await Task.Delay(10, limit.Token);
    }

    /// <summary>A daily time six hours from now, in hours that hold it, and hold now only when open.</summary>
    internal static CustomSchedule Hours(bool open)
    {
        DateTime now = DateTime.UtcNow;
        DateTime planned = now.AddHours(6);
        return new CustomSchedule
        {
            Expression = $"{planned.Minute} {planned.Hour} * * *",
            TimeZoneId = "UTC",
            WindowStart = TimeOnly.FromDateTime(now.AddHours(open ? -1 : 5)),
            WindowEnd = TimeOnly.FromDateTime(now.AddHours(7))
        };
    }

    private static Probe Create(string loop, bool failFirstRun, Action onFirstRun)
    {
        if (loop == "configurable")
        {
            var configurable = new GatedConfigurableProbeService(TimeSpan.FromHours(6))
            {
                FailFirstRun = failFirstRun,
                OnFirstRun = onFirstRun
            };
            configurable.ReleaseFirstRun();
            return new Probe(configurable, () => configurable.RunCount, configurable.HasPendingRunAsync);
        }

        var background = new LoopProbe("gameDetection") { OwnScanType = DetectionScanType.Incremental };
        background.Work = () =>
        {
            if (background.WorkRuns > 1) return Task.CompletedTask;
            onFirstRun();
            return failFirstRun ? throw new InvalidOperationException("The first run fails") : Task.CompletedTask;
        };
        return new Probe(background, () => background.WorkRuns, background.HasRequestAsync);
    }

    private sealed record Probe(ScheduledServiceBase Schedule, Func<int> RunCount, Func<Task<bool>> HasPendingRunAsync) : IDisposable
    {
        public void Dispose() => Schedule.Dispose();
    }
}
