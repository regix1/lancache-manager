using System.Reflection;
using System.Text.Json;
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
    // A scheduled run that is still going when the manager restarts stays that schedule's one run, whether the manager
    // adopts the container at startup or, because Docker did not answer then, at the scheduler's first tick. The
    // schedule is due at that tick: it runs at startup only, or the restart came before its first run time was stored.
    [Theory]
    [InlineData(PersistenceMode.KeepAcrossRestart, true, -1)]
    [InlineData(PersistenceMode.KeepAcrossRestart, false, -1)]
    [InlineData(PersistenceMode.KeepAcrossRestart, false, 24)]
    [InlineData(PersistenceMode.FullPersistence, true, -1)]
    [InlineData(PersistenceMode.FullPersistence, false, -1)]
    [InlineData(PersistenceMode.FullPersistence, false, 24)]
    public async Task AScheduleWhoseRunOutlivesARestartGetsNoSecondStartAsync(
        PersistenceMode mode, bool adoptedAtStartup, double intervalHours)
    {
        var config = Config(mode, steamEnabled: true);
        var scheduleId = config.Steam.Schedules[0].Id;
        config.Steam.Schedules[0] = new ScheduledPrefillSchedule
        {
            Id = scheduleId,
            Name = "Nightly",
            Enabled = true,
            IntervalHours = intervalHours,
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
        var steam = (RunClient)(object)client;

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

        var gateway = new RecordingContainerGateway { HoldListContainers = !adoptedAtStartup };
        gateway.AddContainer(container);
        var deps = MakeDeps(database, sessions, config);
        using var daemon = new TestSteamDaemon(deps, gateway, () => client);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        gateway.HoldListContainers = false;
        Assert.Equal(adoptedAtStartup, daemon.GetActivePersistentSession() is not null);
        if (daemon.GetActivePersistentSession() is { } adopted)
        {
            // The adopted session reads its running prefill from the daemon before it takes another command.
            await WaitUntilAsync(() => !adopted.Recovering);
        }

        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, ScheduleNotifications>();
        var events = (ScheduleNotifications)(object)notifications;
        events.Release.TrySetResult();
        using var services = new ServiceCollection().AddSingleton<SteamDaemonService>(daemon)
            .AddSingleton<IUnifiedOperationTracker>(tracker).AddSingleton(notifications).BuildServiceProvider();
        using var scheduler = ScheduledPrefillRecoveryTests.CreateScheduler(services, deps.StateService);
        var tick = typeof(ScheduledPrefillService).GetMethod("ExecuteWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        // A card that ended although the daemon's run still goes on.
        JsonElement[] EndedCards() => events.Events
            .Where(sent => sent.Event == SignalREvents.ScheduledPrefillCompleted).Select(sent => sent.Value).ToArray();
        try
        {
            await ((Task)tick.Invoke(scheduler, [CancellationToken.None])!).WaitAsync(TestTimeout);
            await WaitUntilAsync(() => tracker.GetOperation(runId) is not null || EndedCards().Length > 0);

            Assert.True(EndedCards().Length == 0,
                "the schedule was started again beside its own running prefill, and the second start ended with: "
                    + string.Join(" | ", EndedCards().Select(card => card.GetRawText())));
            Assert.Equal(1, steam.StartCount);
            Assert.Equal(OperationStatus.Running, tracker.GetOperation(runId)!.Status);

            var run = daemon.GetRun(sessionId, runId)!;
            steam.Set(run, "completed", 100, "completed");
            await daemon.RefreshRunsAsync(sessionId).WaitAsync(TestTimeout);
            // The card's event goes out before the operation ends.
            await WaitUntilAsync(() => tracker.GetOperation(runId)!.Status.IsTerminal());
            Assert.Equal(OperationStatus.Completed, tracker.GetOperation(runId)!.Status);
            Assert.Single(EndedCards());
        }
        finally
        {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }
}
