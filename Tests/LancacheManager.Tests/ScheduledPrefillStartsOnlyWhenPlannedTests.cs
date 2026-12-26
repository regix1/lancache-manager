using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services.Scheduling;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using static LancacheManager.Tests.ScheduledPrefillServiceTests;
using Harness = LancacheManager.Tests.ScheduledPrefillWaitsForCacheRemovalTests.Harness;

namespace LancacheManager.Tests;

/// <summary>
/// A scheduled prefill starts at its planned time, inside its hours and once: saving a schedule starts nothing, a
/// planned time that is missed or waited out past the hours is skipped, a run that ended while the app restarted is not
/// repeated, and a person's Run starts the schedule whose button was pressed. The scheduler reads the system clock, so
/// the tests move the stored last run or the stored hours in place of the time.
/// </summary>
public sealed class ScheduledPrefillStartsOnlyWhenPlannedTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private static readonly Guid SteamSchedule = ScheduledPrefillConfigFactory.GetDefaultScheduleId(PrefillPlatform.Steam);

    // Every timing a prefill can have before the save, through every route that saves a timing.
    public static TheoryData<string, string> TimingSaves()
    {
        var saves = new TheoryData<string, string>();
        foreach (string before in new[] { "daily", "interval", "custom", "startup", "paused" })
            foreach (string route in new[] { "timing", "schedule", "config" })
                saves.Add(before, route);
        return saves;
    }

    [Theory]
    [MemberData(nameof(TimingSaves))]
    public async Task SavingACustomScheduleStartsNothingUntilItsNextPlannedTimeAsync(string before, string route)
    {
        await using Harness test = await Harness.CreateAsync(before);
        test.SetLastRun(PrefillPlatform.Steam, DateTime.UtcNow.AddHours(-23));
        CustomSchedule anHourAgo = DailyAt(DateTime.UtcNow.AddHours(-1));

        await SaveAsync(test, route, "Nightly", 24, anHourAgo);
        int starts = await StartsOfATickAsync(test);

        Assert.True(starts == 0, $"saving a custom schedule over '{before}' through '{route}' started a prefill");
        ScheduledPrefillServiceScheduleDto row = test.Row(PrefillPlatform.Steam);
        Assert.False(row.Queued);
        Assert.True(row.NextRunUtc > DateTime.UtcNow, $"the next run {row.NextRunUtc:O} is in the past");

        // A day later the planned time has gone by. A save that changes only the name keeps that run.
        test.SetLastRun(PrefillPlatform.Steam, DateTime.UtcNow.AddHours(-23));
        await SaveAsync(test, "schedule", "Renamed", 24, anHourAgo);
        Assert.Equal(1, await StartsOfATickAsync(test));
    }

    [Theory]
    [InlineData("daily", "timing")]
    [InlineData("daily", "schedule")]
    [InlineData("daily", "config")]
    [InlineData("custom", "timing")]
    [InlineData("custom", "schedule")]
    [InlineData("custom", "config")]
    [InlineData("startup", "enabled")]
    [InlineData("daily", "created")]
    public async Task SavingStartupOnlyStartsNothingUntilTheNextAppStartAsync(string before, string route)
    {
        await using Harness test = await Harness.CreateAsync(before);
        test.SetLastRun(PrefillPlatform.Steam, DateTime.UtcNow);
        switch (route)
        {
            case "enabled":
                test.ChangeSteam(before, enabled: false);
                await test.Controller.SetEnabledAsync(PrefillPlatform.Steam, SteamSchedule, new() { Enabled = true });
                break;
            case "created":
                await test.Controller.CreateScheduleAsync(PrefillPlatform.Steam, Record(Guid.NewGuid(), "At the start", -1, null));
                break;
            default:
                await SaveAsync(test, route, "Nightly", -1, custom: null);
                break;
        }

        int starts = await StartsOfATickAsync(test);

        Assert.True(starts == 0, $"saving 'startup only' over '{before}' through '{route}' started a prefill");
        Assert.DoesNotContain(test.Rows(), row => row.Queued);

        test.RestartScheduler();
        Assert.Equal(1, await StartsOfATickAsync(test));
    }

    [Fact]
    public async Task APlannedTimeMissedOutsideTheHoursIsSkippedAsync()
    {
        await using Harness test = await Harness.CreateAsync("daily");
        // The app was off at the planned time and comes back when the hours are over.
        await SetHoursAsync(test, open: false);

        int starts = await StartsOfATickAsync(test);

        Assert.True(starts == 0, "a prefill started outside its hours");
        AssertSkippedToTheNextPlannedTime(test);

        // A person's Run is not held to the hours.
        Assert.IsType<AcceptedResult>(await test.Controller.RunService(PrefillPlatform.Steam, SteamSchedule));
        await test.WaitForStartAsync();
    }

    [Theory]
    [InlineData("removal", false, true)]
    [InlineData("removal", true, true)]
    [InlineData("removal", true, false)]
    [InlineData("busy", false, true)]
    [InlineData("busy", true, true)]
    [InlineData("busy", true, false)]
    public async Task AWaitThatOutlastsTheHoursIsSkippedAsync(string reason, bool tickBeforeTheRelease, bool hoursEnd)
    {
        await using Harness test = await Harness.CreateAsync("daily");
        await SetHoursAsync(test, open: true);
        Guid removal = Guid.Empty;
        if (reason == "removal") removal = test.BeginRepair();
        else test.Prefill.Session.LoggingOut = true;

        // Inside its hours the schedule waits.
        Assert.Equal(0, await StartsOfATickAsync(test));
        Assert.True(test.Row(PrefillPlatform.Steam).Queued);

        if (hoursEnd) await SetHoursAsync(test, open: false);
        if (tickBeforeTheRelease) Assert.Equal(0, await StartsOfATickAsync(test));
        if (reason == "removal") test.Tracker.EndRepair(removal, error: null);
        else test.Prefill.Session.LoggingOut = false;
        int starts = await StartsOfATickAsync(test);

        if (!hoursEnd)
        {
            Assert.Equal(1, starts);
            return;
        }
        Assert.True(starts == 0, $"a prefill that waited for '{reason}' started after its hours");
        AssertSkippedToTheNextPlannedTime(test);
    }

    // The tick takes the running container back before it starts anything, and Docker can take its time to answer.
    [Fact]
    public async Task HoursThatEndWhileTheTickTakesTheContainerBackAreKeptAsync()
    {
        await using Harness test = await Harness.CreateAsync("daily");
        await SetHoursAsync(test, open: true);
        TakeBackInTheTick(test, () => SetHoursAsync(test, open: false));

        int starts = await StartsOfATickAsync(test);

        Assert.NotNull(test.Prefill.Daemon.GetActivePersistentSession());
        Assert.True(starts == 0, "a prefill started after its hours ended during the tick");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task RunStartsItsScheduleWhileAnotherScheduleOfTheServiceRunsAsync(bool nightlyFirst, bool firstRunIsPlanned)
    {
        await using Harness test = await Harness.CreateAsync("daily");
        Guid weekly = Guid.NewGuid();
        await test.Controller.CreateScheduleAsync(PrefillPlatform.Steam, Record(weekly, "Weekly", 168, null, app: "30"));
        (Guid first, Guid second) = nightlyFirst ? (SteamSchedule, weekly) : (weekly, SteamSchedule);
        if (firstRunIsPlanned) Assert.Equal(1, await StartsOfATickAsync(test));
        else Assert.IsType<AcceptedResult>(await test.Controller.RunService(PrefillPlatform.Steam, first));
        await test.WaitForStartAsync();

        ActionResult answer = await test.Controller.RunService(PrefillPlatform.Steam, second);

        Assert.True(answer is AcceptedResult, $"Run on the second schedule answered {answer.GetType().Name}");
        await OperationRepairTests.WaitForAsync(() => test.Prefill.Client.StartCount == 2);
        Assert.All(test.Rows().Where(row => row.ServiceId == PrefillPlatform.Steam), row => Assert.True(row.IsRunning));
        // The schedule that runs already takes no second run.
        Assert.IsType<ConflictObjectResult>(await test.Controller.RunService(PrefillPlatform.Steam, first));
        Assert.IsType<ConflictObjectResult>(await test.Controller.RunService(PrefillPlatform.Steam, second));
    }

    [Theory]
    [InlineData("completed", false)]
    [InlineData("failed", false)]
    [InlineData("canceled", false)]
    [InlineData("completed", true)]
    public async Task ARunThatEndsWhileTheAppRestartsIsNotStartedAgainAsync(string end, bool takenBackInTheTick)
    {
        await using Harness test = await Harness.CreateAsync("daily");
        Task running = InvokeExecuteWorkAsync(test.Scheduler);
        await OperationRepairTests.WaitForAsync(() => test.Prefill.Client.StartCount == 1
            && test.Prefill.Session.Runs.Values.All(run => !run.AdmissionPending));
        DaemonRun run = Assert.Single(test.Prefill.Session.Runs.Values);
        // The app stops before the next tick, and the run goes on in its container.
        await test.Scheduler.StopAsync(CancellationToken.None);
        await running.WaitAsync(Bound);
        test.Prefill.Client.Status = null;
        test.Prefill.Client.Set(run, end, 100, end);
        await test.Prefill.RefreshAsync();
        await run.Completion.Task.WaitAsync(Bound);
        DateTime endedAt = Assert.IsType<DateTime>(run.CompletedAtUtc);

        test.RestartScheduler();
        if (takenBackInTheTick) TakeBackInTheTick(test, () => Task.CompletedTask);
        int startsAgain = await StartsOfATickAsync(test);

        Assert.True(startsAgain == 0, $"a run that ended '{end}' while the app restarted was started a second time");
        ScheduledPrefillServiceScheduleDto row = test.Row(PrefillPlatform.Steam);
        Assert.False(row.Queued);
        Assert.True(row.NextRunUtc >= endedAt.AddHours(24), $"the next run {row.NextRunUtc:O} is not a day after the run");

        // The ended run stays listed. It never moves a newer starting point back.
        DateTime newer = DateTime.UtcNow;
        test.SetLastRun(PrefillPlatform.Steam, newer);
        Assert.Equal(0, await StartsOfATickAsync(test));
        Assert.Equal(newer, test.LastRun(PrefillPlatform.Steam));
    }

    // A refused start is not a run that ended: its schedule stays due at the ticks after it and after a restart.
    [Theory]
    [InlineData("run-limit")]
    [InlineData("outcome-unknown")]
    [InlineData("instance-changed")]
    public async Task AStartTheContainerRefusedStaysDueAtLaterTicksAsync(string code)
    {
        await using Harness test = await Harness.CreateAsync("daily");
        test.Prefill.Client.StartRefusal = code;
        for (int tick = 1; tick <= 3; tick++)
        {
            if (tick == 3) test.RestartScheduler();
            await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
            Assert.Equal(tick, test.Prefill.Client.StartCount);
            Assert.Equal(test.Basis, test.LastRun(PrefillPlatform.Steam));
        }

        test.Prefill.Client.StartRefusal = null;
        Assert.Equal(1, await StartsOfATickAsync(test));
    }

    /// <summary>
    /// How many prefills one tick starts. A started run stays open, so the tick is over when it ended or started one.
    /// </summary>
    private static async Task<int> StartsOfATickAsync(Harness test)
    {
        int before = test.Prefill.Client.StartCount;
        Task tick = InvokeExecuteWorkAsync(test.Scheduler);
        await OperationRepairTests.WaitForAsync(() => tick.IsCompleted || test.Prefill.Client.StartCount > before);
        if (tick.IsCompleted) await tick;
        return test.Prefill.Client.StartCount - before;
    }

    private static void AssertSkippedToTheNextPlannedTime(Harness test)
    {
        Assert.Empty(test.SteamRuns());
        ScheduledPrefillServiceScheduleDto row = test.Row(PrefillPlatform.Steam);
        Assert.False(row.Queued);
        Assert.True(row.NextRunUtc > DateTime.UtcNow, $"the next run {row.NextRunUtc:O} is in the past");
    }

    private static CustomSchedule DailyAt(DateTime planned) =>
        new() { Expression = $"{planned.Minute} {planned.Hour} * * *", TimeZoneId = "UTC" };

    /// <summary>
    /// Gives the Steam schedule hours that hold its planned time, and now only when open. Its last run stays a day old,
    /// so a planned time has gone by since.
    /// </summary>
    private static async Task SetHoursAsync(Harness test, bool open)
    {
        await SaveAsync(test, "timing", "Nightly", 24, ScheduleRunsInsideItsHoursTests.Hours(open));
        test.SetLastRun(PrefillPlatform.Steam, test.Basis);
    }

    /// <summary>Takes the container's session away and gives it back when the next tick asks Docker for its containers.</summary>
    private static void TakeBackInTheTick(Harness test, Func<Task> meanwhile)
    {
        var gateway = new RecordingContainerGateway();
        gateway.OnList = async () =>
        {
            gateway.OnList = null;
            await meanwhile();
            PrefillRunTests.InjectSession(test.Prefill.Daemon, test.Prefill.Session);
        };
        PrefillRunTests.SetField(test.Prefill.Daemon, "_containerGateway", gateway);
        ScheduledPrefillRecoveryTests.EndSession(test.Prefill.Daemon, test.Prefill.Session);
    }

    private static async Task SaveAsync(Harness test, string route, string name, double intervalHours, CustomSchedule? custom)
    {
        SetScheduledPrefillScheduleRequest record = Record(SteamSchedule, name, intervalHours, custom);
        switch (route)
        {
            case "timing":
                await test.Controller.SetTimingAsync(PrefillPlatform.Steam, SteamSchedule,
                    new() { IntervalHours = intervalHours, CustomSchedule = custom });
                break;
            case "schedule":
                await test.Controller.SetScheduleAsync(PrefillPlatform.Steam, SteamSchedule, record);
                break;
            default:
                ScheduledPrefillConfigDto config = Assert.IsType<ScheduledPrefillConfigDto>(
                    Assert.IsType<OkObjectResult>(test.Controller.GetConfig().Result).Value);
                config.Steam.Schedules[0] = record;
                await test.Controller.SetConfigAsync(config);
                break;
        }
    }

    private static SetScheduledPrefillScheduleRequest Record(
        Guid id, string name, double intervalHours, CustomSchedule? custom, string app = "20") => new()
    {
        Id = id,
        Name = name,
        Enabled = true,
        IntervalHours = intervalHours,
        CustomSchedule = custom,
        NotificationMode = NotificationMode.Silent,
        SelectedAppIds = [app],
        OperatingSystems = [ScheduledPrefillOperatingSystem.Windows],
        MaxConcurrency = new ScheduledPrefillMaxConcurrencyDto { Mode = ScheduledPrefillMaxConcurrencyMode.Auto }
    };
}
