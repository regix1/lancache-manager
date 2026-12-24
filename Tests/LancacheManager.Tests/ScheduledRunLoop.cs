using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// Runs one Scheduled or Startup attempt through a schedule's own background loop and returns what
/// <c>RunCompleted</c> and the schedule registry recorded for it.
/// </summary>
internal static class ScheduledRunLoop
{
    internal sealed record ScheduledRunEnd(
        string? Error,
        RunWarning? Reason,
        DateTime? NextRunUtc,
        DateTime EndedAtUtc,
        DateTime? LastRunUtc,
        ScheduledRunCompleteEvent? Card);

    internal static async Task<ScheduledRunEnd> RunToEndAsync(
        ScheduledBackgroundService schedule,
        UnifiedOperationTracker tracker,
        CacheScanGate? cacheScanGate,
        RunTrigger trigger)
    {
        if (trigger == RunTrigger.Startup)
        {
            schedule.SetRunOnStartup(true);
        }

        ScheduledRunCompleteEvent? card = null;
        ISignalRNotificationService notifications = CacheScanGateHarness.CreateProxy<ISignalRNotificationService>((method, args) =>
        {
            if (args?.Length > 1 && args[1] is ScheduledRunCompleteEvent runComplete && runComplete.ServiceKey == schedule.ServiceKey)
            {
                card = runComplete;
            }

            return method.ReturnType == typeof(Task) ? Task.CompletedTask : null;
        });

        Func<string, RunTrigger, Task<string?>>? previousGate = ScheduledServiceBase.ScheduleRunGate;
        Func<string, CancellationToken, Task>? previousWait = ScheduledServiceBase.WaitForDownloadAnswer;
        try
        {
            _ = new ServiceScheduleRegistry(
                [schedule],
                CacheScanGateHarness.VisibleClientsStateService(),
                notifications,
                ScheduleExecutionTestService.Create(),
                tracker,
                activityRegistry: null,
                cacheScanGate: cacheScanGate);
            ScheduledServiceBase.ScheduleRunGate = null;
            ScheduledServiceBase.WaitForDownloadAnswer = null;

            var ended = new TaskCompletionSource<(string? Error, RunWarning? Reason, DateTime? NextRunUtc, DateTime EndedAtUtc)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Action<RunNotice, string, string?, RunWarning?, bool, bool>? existingHook = schedule.RunCompleted;
            schedule.RunCompleted = (notice, serviceKey, error, reason, canceled, kept) =>
            {
                DateTime? nextRunUtc = schedule.NextRunUtc;
                DateTime endedAtUtc = DateTime.UtcNow;
                existingHook?.Invoke(notice, serviceKey, error, reason, canceled, kept);
                if (notice.Trigger == trigger)
                {
                    ended.TrySetResult((error, reason, nextRunUtc, endedAtUtc));
                }
            };

            if (trigger == RunTrigger.Scheduled)
            {
                await schedule.HoldRunAsync(new RunNotice(NotificationMode.All, RunTrigger.Scheduled), _ => { });
                schedule.ReleaseHeldRun(_ => null);
            }

            await schedule.StartAsync(CancellationToken.None);
            (string? error, RunWarning? reason, DateTime? nextRunUtc, DateTime endedAtUtc) outcome;
            try
            {
                // RunCompleted has no token overload.
                outcome = await ended.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            finally
            {
                await schedule.StopAsync(CancellationToken.None);
            }

            return new ScheduledRunEnd(
                outcome.error,
                outcome.reason,
                outcome.nextRunUtc,
                outcome.endedAtUtc,
                schedule.LastRunUtc,
                card);
        }
        finally
        {
            ScheduledServiceBase.ScheduleRunGate = previousGate;
            ScheduledServiceBase.WaitForDownloadAnswer = previousWait;
        }
    }
}
