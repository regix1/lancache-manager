using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    private const string CleanupIncompleteKey = "errors.prefill.cleanupIncomplete";

    // A Stop that fails tells the admin pages so. A session update taken before the failure and still on its way to a
    // subscriber never reaches the admin pages after that, since the pages keep the last update they get.
    [Fact]
    public async Task TheFailedStopsUpdateIsTheLastTheAdminPagesGetInEveryOrderAsync()
    {
        var failures = new List<string>();
        foreach (var updateHeldAcrossFailure in new[] { true, false })
        {
            var (_, contexts) = NewDatabase();
            var history = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
            var notifications = DispatchProxy.Create<ISignalRNotificationService, EventRecordingNotificationsProxy>();
            var recorder = (EventRecordingNotificationsProxy)(object)notifications;
            var gateway = new RecordingContainerGateway();
            using var daemon = new TestSteamDaemon(
                MakeDeps(contexts, history, Config(PersistenceMode.FullPersistence, true), notifications: notifications), gateway);
            var guest = AddGuest(daemon, gateway, Guid.NewGuid());
            guest.Audience = new SessionAudience(guest.UserId, MainAdminOnly: false, OwnGroup: false);
            await history.CreateSessionAsync(guest.Id, guest.UserId, guest.ContainerId, guest.ContainerName, guest.ExpiresAt, DateTime.UtcNow);
            daemon.AddSubscriber(guest.Id, "subscriber-connection");
            var sendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sendRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var holds = updateHeldAcrossFailure ? 1 : 0;
            async Task HoldSubscriberSendAsync()
            {
                sendEntered.TrySetResult();
                await sendRelease.Task;
            }
            recorder.SendHandler = target => target == "subscriber-connection" && Interlocked.Exchange(ref holds, 0) == 1
                ? HoldSubscriberSendAsync()
                : Task.CompletedTask;

            // An ordered session update takes its snapshot, then sends to the session's own subscriber before the admins.
            Task update = DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "NotifyHubAsync", guest, SignalREvents.DaemonSessionUpdated, new object());
            if (updateHeldAcrossFailure)
                await sendEntered.Task.WaitAsync(RequestAnswerBound);
            else
                await update.WaitAsync(RequestAnswerBound);

            gateway.FailNextRemoveContainer(new InvalidOperationException("Injected removal failure"));
            Assert.NotNull(await Record.ExceptionAsync(() => daemon.TerminateSessionAsync(guest.Id, force: true)));
            // The failure's own update gets its chance to go out while the older update is still on its way.
            SpinWait.SpinUntil(() => AdminSessionUpdates(recorder).Any(sent => sent.ErrorMessage == CleanupIncompleteKey),
                TimeSpan.FromSeconds(1));
            sendRelease.TrySetResult();
            await update.WaitAsync(RequestAnswerBound);
            Assert.True(SpinWait.SpinUntil(() => AdminSessionUpdates(recorder).Any(sent => sent.ErrorMessage == CleanupIncompleteKey),
                RequestAnswerBound), "the admin pages never got the failed Stop's update");

            var last = AdminSessionUpdates(recorder).Last();
            if (last.ErrorMessage != CleanupIncompleteKey)
                failures.Add($"update {(updateHeldAcrossFailure ? "still on its way during" : "sent before")} the failed Stop: "
                    + $"the admin pages' last update shows status {last.Status} with error {last.ErrorMessage ?? "none"}, "
                    + $"not the failed Stop's {CleanupIncompleteKey}");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    // A database fault on the main-admin ownership read during a Stop neither turns a saved stop into a failure nor
    // drops the failed Stop's admin update and presence report. The session's ownership was never read before the Stop.
    [Fact]
    public async Task AFailedOwnershipReadDuringAStopKeepsTheStopsOutcomeAndReportsAsync()
    {
        var failures = new List<string>();
        foreach (var removalFails in new[] { false, true })
        {
            var writes = new SessionWrites();
            var (options, database) = NewDatabase(writes);
            var contexts = new SwitchableDbContextFactory();
            contexts.Recover(database);
            var history = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
            var notifications = DispatchProxy.Create<ISignalRNotificationService, EventRecordingNotificationsProxy>();
            var recorder = (EventRecordingNotificationsProxy)(object)notifications;
            var activity = DispatchProxy.Create<IActivityRegistry, ActivityReportRecorder>();
            var reports = (ActivityReportRecorder)(object)activity;
            var gateway = new RecordingContainerGateway();
            using var daemon = new TestSteamDaemon(
                MakeDeps(contexts, history, Config(PersistenceMode.FullPersistence, true), notifications: notifications),
                gateway, activity: activity);
            var guest = AddGuest(daemon, gateway, Guid.NewGuid());
            await history.CreateSessionAsync(guest.Id, guest.UserId, guest.ContainerId, guest.ContainerName, guest.ExpiresAt, DateTime.UtcNow);
            var presence = $"{ActivityDomains.PrefillSession}/{guest.Id}/{ActivityAspects.Present}";

            if (!removalFails)
            {
                // The database stops answering once the stop is saved.
                writes.OnTerminationSave = contexts.Fail;
                var stop = await Record.ExceptionAsync(() => daemon.TerminateSessionAsync(guest.Id, force: true));

                Assert.Equal(PrefillSessionStatus.Canceled, (await GetRowAsync(options, guest.Id))!.Status);
                Assert.False(gateway.ContainsContainer(guest.ContainerId));
                if (stop is not null)
                    failures.Add($"a Stop whose stop was saved and whose container is gone answered {stop.GetType().Name}: {stop.Message}");
                if (!reports.Reports.Contains($"{presence}=False"))
                    failures.Add("a Stop whose stop was saved never reported the session gone");
            }
            else
            {
                gateway.FailNextRemoveContainer(new InvalidOperationException("Injected removal failure"));
                contexts.Fail();
                Assert.NotNull(await Record.ExceptionAsync(() => daemon.TerminateSessionAsync(guest.Id, force: true)));

                if (!SpinWait.SpinUntil(() => AdminSessionUpdates(recorder).Any(sent => sent.ErrorMessage == CleanupIncompleteKey),
                        RequestAnswerBound))
                    failures.Add("a Stop whose container removal failed never sent the admin pages its cleanup-incomplete update");
                if (!SpinWait.SpinUntil(() => reports.Reports.Contains($"{presence}=True"), TimeSpan.FromSeconds(1)))
                    failures.Add("a Stop whose container removal failed never reported the session still present");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    private static List<DaemonSessionDto> AdminSessionUpdates(EventRecordingNotificationsProxy recorder)
        => recorder.Arguments
            .Where(args => args is [string eventName, DaemonSessionDto, SessionAudience] && eventName == SignalREvents.DaemonSessionUpdated)
            .Select(args => (DaemonSessionDto)args[1]!)
            .ToList();
}
