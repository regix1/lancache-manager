using System.Collections.Concurrent;
using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // A saved login that is gone is refused before anything else happens, so the failure an earlier sign-in left on the
    // session must not become this run's reason.
    [Fact]
    public async Task ARefusedSavedLogInNamesItsOwnReasonAfterAnEarlierFailureAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var client = new ScriptedLoginDaemonClient();
        using var s = await StartSignedInSteamAsync(client, operationTracker: tracker);
        await client.RaiseStatusAsync(LogOffStatus(s.Instance));
        s.Session.LastLoginFailureMessage = "Login timeout - daemon may not be ready";
        s.Session.LastLoginFailure = RunWarning.FromKey("prefill.persistent.loginTimedOut");
        var ended = new List<OperationInfo>();
        tracker.OperationCompleting += ended.Add;

        await Record.ExceptionAsync(() => DaemonTestMethods.StartSavedLoginAsync(s.Daemon, s.Session).WaitAsync(TestTimeout));

        var run = Assert.Single(ended);
        Assert.Equal(OperationStatus.Failed, run.Status);
        Assert.Equal("errors.integration.accountRequired", run.FailureReason?.StageKey);
    }

    // Run now, pressed before the first tick adopted the container, adopts it itself and finds the schedule's own run
    // from before the restart. It says so instead of blaming the run slots, and the next tick watches that run.
    [Fact]
    public async Task RunNowBesideARunFromBeforeARestartSaysTheScheduleIsRunningAsync()
    {
        var config = Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true);
        var scheduleId = config.Steam.Schedules[0].Id;
        config.Steam.Schedules[0] = new ScheduledPrefillSchedule
        {
            Id = scheduleId,
            Name = "Nightly",
            Enabled = true,
            IntervalHours = -1,
            SelectedAppIds = ["20"]
        };
        config.Epic.Schedules.Clear();
        config.Xbox.Schedules.Clear();
        config.BattleNet.Schedules.Clear();
        config.Riot.Schedules.Clear();
        var (_, database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        var container = RunningPersistentContainer(sessionId);
        var client = DispatchProxy.Create<IDaemonClient, RunClient>();
        var firstGateway = new RecordingContainerGateway();
        firstGateway.AddContainer(container);
        Guid runId;
        using (var first = new TestSteamDaemon(MakeDeps(database, sessions, config), firstGateway, () => client))
        {
            await first.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
            if (first.LastHeadlessSelfAuthAttempt is { } attempt) await attempt.WaitAsync(TestTimeout);
            var started = await first.PrefillAsync(sessionId, appIds: ["20"], scheduleId: scheduleId,
                scheduleName: "Nightly", notificationMode: "visible").WaitAsync(TestTimeout);
            runId = started.RunId!.Value;
        }

        var gateway = new RecordingContainerGateway { HoldListContainers = true };
        gateway.AddContainer(container);
        var deps = MakeDeps(database, sessions, config);
        using var daemon = new TestSteamDaemon(deps, gateway, () => client);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        gateway.HoldListContainers = false;
        Assert.Null(daemon.GetActivePersistentSession());

        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, ScheduleNotifications>();
        var events = (ScheduleNotifications)(object)notifications;
        events.Release.TrySetResult();
        using var services = new ServiceCollection().AddSingleton<SteamDaemonService>(daemon)
            .AddSingleton<IUnifiedOperationTracker>(tracker).AddSingleton(notifications).BuildServiceProvider();
        using var scheduler = ScheduledPrefillRecoveryTests.CreateScheduler(services, deps.StateService);
        try
        {
            Assert.NotNull(scheduler.TriggerServiceRun(PrefillPlatform.Steam, scheduleId));
            await WaitUntilAsync(() => events.Events.Any(sent => sent.Event == SignalREvents.ScheduledPrefillCompleted));

            var card = Assert.Single(events.Events, sent => sent.Event == SignalREvents.ScheduledPrefillCompleted).Value;
            Assert.Equal("signalr.scheduledPrefill.skippedOverlap", card.GetProperty("stageKey").GetString());
            Assert.Equal(1, ((RunClient)(object)client).StartCount);

            // The refused start frees its schedule after its ending is sent, and the tick restores no run before that.
            var claimed = (ConcurrentDictionary<Guid, Guid>)CacheScanGateHarness.GetField(scheduler, "_runningSchedules")!;
            await WaitUntilAsync(() => claimed.IsEmpty);
            MethodInfo tick = typeof(ScheduledPrefillService).GetMethod("ExecuteWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await ((Task)tick.Invoke(scheduler, [CancellationToken.None])!).WaitAsync(TestTimeout);
            await WaitUntilAsync(() => tracker.GetOperation(runId) is not null);
            Assert.Equal(OperationStatus.Running, tracker.GetOperation(runId)!.Status);
        }
        finally
        {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }
}
