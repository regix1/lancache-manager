using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.ScheduledPrefillRecoveryTests;

namespace LancacheManager.Tests;

public sealed class ScheduledPrefillRunningScheduleTickTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DueTickSkipsAlreadyRunningScheduleWithoutOverlapCardAsync()
    {
        IUnifiedOperationTracker trackerProxy = DispatchProxy.Create<IUnifiedOperationTracker, ScheduleTracker>();
        var tracker = (ScheduleTracker)trackerProxy;
        tracker.Tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);

        ISignalRNotificationService notificationsProxy = DispatchProxy.Create<ISignalRNotificationService, ScheduleNotifications>();
        var notifications = (ScheduleNotifications)notificationsProxy;
        IStateService state = DispatchProxy.Create<IStateService, ScheduleState>();

        Guid riotScheduleId = ScheduledPrefillConfigFactory.GetDefaultScheduleId(PrefillPlatform.Riot);
        Guid battleNetScheduleId = ScheduledPrefillConfigFactory.GetDefaultScheduleId(PrefillPlatform.BattleNet);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int holdFirstStarted = 1;

        notifications.OnSend = (eventName, value) =>
        {
            if (eventName == SignalREvents.ScheduledPrefillStarted
                && TryReadScheduleId(value) == riotScheduleId
                && Interlocked.Exchange(ref holdFirstStarted, 0) == 1)
            {
                started.TrySetResult();
                return release.Task;
            }

            return Task.CompletedTask;
        };

        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton(trackerProxy)
            .AddSingleton(notificationsProxy)
            .BuildServiceProvider();
        using ScheduledPrefillService service = CreateScheduler(services, state);

        Assert.NotNull(service.TriggerServiceRun(PrefillPlatform.Riot, riotScheduleId));
        await started.Task.WaitAsync(TestTimeout);

        try
        {
            await RunDueTickAsync(service).WaitAsync(TestTimeout);

            (string Event, JsonElement Value)[] events = notifications.Events.ToArray();
            int riotStartedCount = events.Count(entry =>
                entry.Event == SignalREvents.ScheduledPrefillStarted
                && TryReadScheduleId(entry.Value) == riotScheduleId);
            bool riotCompletedEarly = events.Any(entry =>
                entry.Event == SignalREvents.ScheduledPrefillCompleted
                && TryReadScheduleId(entry.Value) == riotScheduleId);
            bool emittedOverlapSkip = events.Any(entry =>
                entry.Value.TryGetProperty("stageKey", out JsonElement stageKey)
                && stageKey.GetString() == "signalr.scheduledPrefill.skippedOverlap");
            bool battleNetStarted = events.Any(entry =>
                entry.Event == SignalREvents.ScheduledPrefillStarted
                && TryReadScheduleId(entry.Value) == battleNetScheduleId);

            Assert.True(battleNetStarted, "The due tick did not start the other due schedule.");
            Assert.Null(service.TriggerServiceRun(PrefillPlatform.Riot, riotScheduleId));
            Assert.True(
                !riotCompletedEarly && !emittedOverlapSkip && riotStartedCount == 1,
                $"Due tick opened a duplicate run or overlap skip card for the already-running Riot schedule (riotStartedCount={riotStartedCount}, riotCompletedEarly={riotCompletedEarly}, emittedOverlapSkip={emittedOverlapSkip}).");
        }
        finally
        {
            release.TrySetResult();
            using CancellationTokenSource stopLimit = new();
            stopLimit.CancelAfter(TestTimeout);
            await service.StopAsync(stopLimit.Token);
        }
    }

    private static Guid? TryReadScheduleId(JsonElement value)
        => value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty("scheduleId", out JsonElement id)
            && id.ValueKind == JsonValueKind.String
            && id.TryGetGuid(out Guid parsed)
            ? parsed
            : null;

    private static async Task RunDueTickAsync(ScheduledPrefillService service)
    {
        MethodInfo executeWork = typeof(ScheduledPrefillService).GetMethod("ExecuteWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var detachedRuns = (ConcurrentDictionary<Guid, Task>)typeof(ScheduledPrefillService)
            .GetField("_detachedRuns", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        HashSet<Guid> before = detachedRuns.Keys.ToHashSet();

        await (Task)executeWork.Invoke(service, [CancellationToken.None])!;
        await Task.WhenAll(detachedRuns.Where(entry => !before.Contains(entry.Key)).Select(entry => entry.Value));
    }
}
