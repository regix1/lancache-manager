using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using static LancacheManager.Tests.ScheduledPrefillServiceTests;
using Harness = LancacheManager.Tests.ScheduledPrefillWaitsForCacheRemovalTests.Harness;

namespace LancacheManager.Tests;

/// <summary>
/// A scheduled Steam prefill that comes due while its container cannot take a run waits: the schedule stays due, the
/// schedule list says Queued, no card is written, and the first tick after the container is free starts it once.
/// </summary>
public sealed class ScheduledPrefillWaitsForBusyContainerTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("slots")]
    [InlineData("image-change")]
    [InlineData("reconnect")]
    [InlineData("sign-out")]
    [InlineData("sign-in")]
    [InlineData("closed")]
    public async Task ADueScheduleStartsOnceWhenItsContainerIsFreeAsync(string reason)
    {
        await using Harness test = await Harness.CreateAsync("daily");
        Func<Task> free = await OccupyAsync(test, reason);
        int startsBefore = test.Prefill.Client.StartCount;

        for (int tick = 0; tick < 2; tick++)
        {
            await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
            Assert.Equal(startsBefore, test.Prefill.Client.StartCount);
            Assert.Empty(test.SteamRuns());
            Assert.Equal(test.Basis, test.LastRun(PrefillPlatform.Steam));
            Assert.True(test.Row(PrefillPlatform.Steam).Queued);
        }

        await free();
        Assert.False(test.Row(PrefillPlatform.Steam).Queued);
        // The started run stays open, so this tick ends only when the scheduler stops.
        Task running = InvokeExecuteWorkAsync(test.Scheduler);
        await OperationRepairTests.WaitForAsync(() => test.Prefill.Client.StartCount == startsBefore + 1);
        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
        Assert.Equal(startsBefore + 1, test.Prefill.Client.StartCount);
        Assert.Single(test.SteamRuns());
        await test.Scheduler.StopAsync(CancellationToken.None);
        await running.WaitAsync(Bound);
    }

    // A save that turns a schedule to startup-only starts nothing before the next app start. This one was startup-only
    // when the app started, so a save keeps the startup run it waits for.
    [Fact]
    public async Task AWaitingStartupRunSurvivesASaveOfItsScheduleAsync()
    {
        await using Harness test = await Harness.CreateAsync("startup");
        Func<Task> free = await OccupyAsync(test, "sign-out");
        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
        Assert.True(test.Row(PrefillPlatform.Steam).Queued);

        test.ChangeSteam("startup", enabled: true);

        Assert.True(test.Row(PrefillPlatform.Steam).Queued);
        await free();
        Task running = InvokeExecuteWorkAsync(test.Scheduler);
        await test.WaitForStartAsync();
        await test.Scheduler.StopAsync(CancellationToken.None);
        await running.WaitAsync(Bound);
    }

    // The due check reads the system clock, so the test moves the stored last run back in place of the time.
    [Theory]
    [InlineData("daily")]
    [InlineData("interval")]
    public async Task AScheduleThatWaitedPastItsNextPlannedTimeStartsOnceAsync(string kind)
    {
        await using Harness test = await Harness.CreateAsync(kind);
        Func<Task> free = await OccupyAsync(test, "sign-out");
        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
        DateTime threeDaysOlder = test.Basis.AddDays(-3);
        test.SetLastRun(PrefillPlatform.Steam, threeDaysOlder);
        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
        Assert.Equal(0, test.Prefill.Client.StartCount);
        Assert.Equal(threeDaysOlder, test.LastRun(PrefillPlatform.Steam));
        Assert.True(test.Row(PrefillPlatform.Steam).Queued);

        await free();
        Task running = InvokeExecuteWorkAsync(test.Scheduler);
        await test.WaitForStartAsync();
        await FinishAsync(test, test.Prefill.Session.Runs.Values.Single());
        await running.WaitAsync(Bound);

        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
        Assert.Equal(1, test.Prefill.Client.StartCount);
        Assert.False(test.Row(PrefillPlatform.Steam).Queued);
    }

    [Theory]
    [InlineData("outcome-unknown", "signalr.scheduledPrefill.skippedContainerBusy")]
    [InlineData("instance-changed", "signalr.scheduledPrefill.skippedContainerBusy")]
    [InlineData("run-limit", "errors.prefill.runLimit")]
    public async Task AStartRefusedAfterTheTickLookedIsSkippedAndTheScheduleStaysDueAsync(string code, string stageKey)
    {
        await using Harness test = await Harness.CreateAsync("daily");
        test.Prefill.Client.StartRefusal = code;
        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);

        OperationRun refused = Assert.Single(test.SteamRuns());
        Assert.Equal("skipped", refused.Status);
        Assert.Equal(stageKey, StageKey(test, refused));
        Assert.Equal(test.Basis, test.LastRun(PrefillPlatform.Steam));

        test.Prefill.Client.StartRefusal = null;
        Task running = InvokeExecuteWorkAsync(test.Scheduler);
        await OperationRepairTests.WaitForAsync(() => test.Prefill.Client.StartCount == 2);
        await test.Scheduler.StopAsync(CancellationToken.None);
        await running.WaitAsync(Bound);
    }

    [Fact]
    public async Task ADueScheduleWithNoContainerEndsBySayingSoAsync()
    {
        await using Harness test = await Harness.CreateAsync("daily");
        PrefillRunTests.SetField(test.Prefill.Daemon, "_containerGateway", new RecordingContainerGateway());
        ScheduledPrefillRecoveryTests.EndSession(test.Prefill.Daemon, test.Prefill.Session);
        Assert.False(test.Row(PrefillPlatform.Steam).Queued);

        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);

        Assert.Equal("signalr.scheduledPrefill.needsPersistentContainer", Assert.Single(test.SteamRuns()).Error);
        Assert.NotEqual(test.Basis, test.LastRun(PrefillPlatform.Steam));
    }

    // A database error at the start kept a running container the app does not list until the next image check.
    [Fact]
    public async Task ADueScheduleStaysDueUntilItsKeptContainerIsTakenBackAsync()
    {
        await using Harness test = await Harness.CreateAsync("daily");
        PrefillRunTests.SetField(test.Prefill.Daemon, "_containerGateway", new RecordingContainerGateway());
        PrefillRunTests.SetField(test.Prefill.Daemon, "_readoptOwed", true);
        // A listed session means the container is back, so it holds no schedule.
        Assert.False(test.Row(PrefillPlatform.Steam).Queued);
        ScheduledPrefillRecoveryTests.EndSession(test.Prefill.Daemon, test.Prefill.Session);

        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);

        Assert.Equal(0, test.Prefill.Client.StartCount);
        Assert.Empty(test.SteamRuns());
        Assert.Equal(test.Basis, test.LastRun(PrefillPlatform.Steam));
        Assert.True(test.Row(PrefillPlatform.Steam).Queued);
    }

    [Fact]
    public async Task ADaemonWithoutConcurrentRunsThatReportsNoSlotsIsNotBusyAsync()
    {
        await using Harness test = await Harness.CreateAsync("daily");
        DaemonStatus status = RunClient.Capabilities(test.Prefill.Client.InstanceId);
        status.ProtocolVersion = 1;
        status.MaxConcurrentRuns = 0;
        test.Prefill.Client.Status = status;
        test.Prefill.Session.Capabilities = status;
        Assert.False(test.Row(PrefillPlatform.Steam).Queued);

        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);

        Assert.Equal("errors.prefill.daemonOutdated", Assert.Single(test.SteamRuns()).Error);
    }

    [Fact]
    public async Task ACanceledImageChangeHoldsNoScheduleAsync()
    {
        await using Harness test = await Harness.CreateAsync("daily");
        await OccupyAsync(test, "image-change");
        Assert.True(test.Row(PrefillPlatform.Steam).Queued);
        SetImageChange(test, canceled: true);
        Assert.False(test.Row(PrefillPlatform.Steam).Queued);
    }

    [Theory]
    [InlineData("sign-out", "signalr.scheduledPrefill.skippedContainerBusy")]
    [InlineData("slots", "errors.prefill.runLimit")]
    public async Task ARunNowOnABusyContainerIsRefusedWithACardAsync(string reason, string stageKey)
    {
        await using Harness test = await Harness.CreateAsync("daily");
        await OccupyAsync(test, reason);
        int startsBefore = test.Prefill.Client.StartCount;

        Guid? runNow = test.Scheduler.TriggerServiceRun(
            PrefillPlatform.Steam, ScheduledPrefillConfigFactory.GetDefaultScheduleId(PrefillPlatform.Steam));
        await test.EndDetachedRunsAsync();

        OperationRun refused = Assert.Single(test.SteamRuns());
        Assert.Equal(runNow, refused.OperationId);
        Assert.Equal(stageKey, StageKey(test, refused));
        Assert.Equal(startsBefore, test.Prefill.Client.StartCount);
    }

    [Fact]
    public async Task AScheduleWhoseRunHasNotStartedStaysDueWithoutASecondCardAsync()
    {
        await using Harness test = await Harness.CreateAsync("daily");
        // A held change keeps the Start between adding its run and asking the daemon.
        PersistentPrefillChangeLease change =
            await test.Prefill.Daemon.PersistentChangeGate.EnterChangeAsync(CancellationToken.None);
        Task running = InvokeExecuteWorkAsync(test.Scheduler);
        await OperationRepairTests.WaitForAsync(() => test.Prefill.Session.Runs.Values.Any(run => run.AdmissionPending));
        await OperationRepairTests.WaitForAsync(() => test.LastRun(PrefillPlatform.Riot) != test.Basis);

        test.SetLastRun(PrefillPlatform.Riot, test.Basis);
        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
        Assert.Equal(test.Basis, test.LastRun(PrefillPlatform.Steam));
        Assert.NotEqual(test.Basis, test.LastRun(PrefillPlatform.Riot));
        Assert.Single(test.SteamRuns());

        await change.DisposeAsync();
        await WaitForAdmissionAsync(test);
        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
        Assert.NotEqual(test.Basis, test.LastRun(PrefillPlatform.Steam));
        Assert.Single(test.SteamRuns());
        Assert.Equal(1, test.Prefill.Client.StartCount);
        await test.Scheduler.StopAsync(CancellationToken.None);
        await running.WaitAsync(Bound);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AScheduleWhoseRunTakesTheLastSlotOrReconnectsIsStampedAtTheNextTickAsync(bool reconnecting)
    {
        await using Harness test = await Harness.CreateAsync("daily");
        test.Prefill.Client.Status!.MaxConcurrentRuns = 1;
        test.Prefill.Session.Capabilities!.MaxConcurrentRuns = 1;
        Task running = InvokeExecuteWorkAsync(test.Scheduler);
        await test.WaitForStartAsync();
        await WaitForAdmissionAsync(test);
        Assert.Equal(test.Basis, test.LastRun(PrefillPlatform.Steam));

        test.Prefill.Session.Recovering = reconnecting;
        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);

        Assert.NotEqual(test.Basis, test.LastRun(PrefillPlatform.Steam));
        Assert.Single(test.SteamRuns());
        Assert.Equal(1, test.Prefill.Client.StartCount);
        test.Prefill.Session.Recovering = false;
        await test.Scheduler.StopAsync(CancellationToken.None);
        await running.WaitAsync(Bound);
    }

    // A skipped run's row has no error; its card words the last line the run reported.
    private static string? StageKey(Harness test, OperationRun run) =>
        Assert.IsType<ScheduledPrefillServiceRunState>(test.Tracker.GetOperation(run.OperationId)!.Metadata).StageKey;

    private static Task WaitForAdmissionAsync(Harness test) => OperationRepairTests.WaitForAsync(
        () => test.Prefill.Client.StartCount == 1 && test.Prefill.Session.Runs.Values.All(run => !run.AdmissionPending));

    /// <summary>Makes the Steam container unable to take a run and returns what frees it again.</summary>
    private static async Task<Func<Task>> OccupyAsync(Harness test, string reason)
    {
        DaemonSession session = test.Prefill.Session;
        switch (reason)
        {
            case "slots":
                // Without a fixed status the client lists the runs it was given.
                test.Prefill.Client.Status = null;
                test.Prefill.Client.MaxConcurrentRuns = 4;
                session.Capabilities!.MaxConcurrentRuns = 4;
                DaemonRun first = await test.Prefill.StartAsync("1");
                foreach (string app in new[] { "2", "3", "4" }) await test.Prefill.StartAsync(app);
                return () => FinishAsync(test, first);
            case "image-change":
                SetImageChange(test, canceled: false);
                return () => Free(() => PrefillRunTests.SetField(test.Prefill.Daemon, "_pendingImageChange", null!));
            case "reconnect":
                session.Recovering = true;
                return () => Free(() => session.Recovering = false);
            case "sign-out":
                session.LoggingOut = true;
                return () => Free(() => session.LoggingOut = false);
            case "sign-in":
                session.LoginOperationId = Guid.NewGuid();
                return () => Free(() => session.LoginOperationId = null);
            default:
                session.AdmissionClosed = true;
                return () => Free(() => session.AdmissionClosed = false);
        }

        static Task Free(Action change)
        {
            change();
            return Task.CompletedTask;
        }
    }

    private static async Task FinishAsync(Harness test, DaemonRun run)
    {
        test.Prefill.Client.Status = null;
        test.Prefill.Client.Set(run, "completed", 100, "completed");
        await test.Prefill.RefreshAsync();
        await run.Completion.Task.WaitAsync(Bound);
    }

    private static void SetImageChange(Harness test, bool canceled) =>
        PrefillRunTests.SetField(test.Prefill.Daemon, "_pendingImageChange", new PersistentImageChange
        {
            Session = test.Prefill.Session,
            ContainerId = "container",
            ConfiguredImage = "image",
            DesiredImageId = "image-id",
            ExpiresAt = DateTime.UtcNow.AddMinutes(5),
            LastLoginAt = DateTime.UtcNow,
            Authenticated = true,
            SigningInAgain = false,
            NeedsRelogin = false,
            SettingsOnly = false,
            Canceled = canceled
        });
}
