using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// An always-on prefill container that is down keeps its session reconnecting with no time limit. A schedule delete
/// needs nothing from the container, so it goes through for every service. Only a run that is open or reconnecting
/// keeps a schedule.
/// </summary>
public sealed class ScheduleDeleteWhileContainerIsDownTests
{
    [Fact]
    public async Task ADownContainerKeepsNoScheduleFromBeingDeletedAsync()
    {
        var wrong = new List<string>();
        // The container's last run finished before the connection dropped, or was ended by the app after the drop.
        foreach (bool finishedFirst in new[] { true, false })
        {
            await using RunFixture fixture = await RunFixture.CreateAsync(persistent: true);
            using var schedules = new ScheduledPrefillConfigControllerTests.Harness(
                services => services.AddSingleton(fixture.Daemon));
            var added = new Dictionary<PrefillPlatform, Guid>();
            foreach (PrefillPlatform platform in Enum.GetValues<PrefillPlatform>())
            {
                added[platform] = Guid.NewGuid();
                await schedules.Controller.CreateScheduleAsync(
                    platform, ScheduledPrefillConfigControllerTests.Schedule(added[platform], "Second"));
            }

            DaemonRun run = await fixture.StartAsync("10", added[PrefillPlatform.Steam]);
            await AssertKeptAsync(schedules.Controller, added[PrefillPlatform.Steam], "its run is open");
            if (finishedFirst)
            {
                fixture.Client.Set(run, "completed", 100, "completed");
                await fixture.RefreshAsync();
            }

            fixture.Client.Offline = true;
            await DaemonTestMethods.InvokePrivateHandlerAsync(
                fixture.Daemon, "OnDisconnectedAsync", fixture.Session, fixture.Session.Client);
            if (!finishedFirst)
            {
                await AssertKeptAsync(schedules.Controller, added[PrefillPlatform.Steam], "its run is reconnecting");
                await DaemonTestMethods.InvokePrivateHandlerAsync(
                    fixture.Daemon, "EndOverdueReconnectingRunsAsync", fixture.Session, DateTime.UtcNow.AddDays(1));
            }

            Assert.True(run.CompletedAtUtc.HasValue, "the run did not end, so this case proves nothing");
            Assert.True(fixture.Session.Recovering, "the session is not reconnecting, so this case proves nothing");

            foreach ((PrefillPlatform platform, Guid id) in added)
            {
                Exception? refusal = await Record.ExceptionAsync(() => schedules.Controller.DeleteScheduleAsync(platform, id));
                bool stays = schedules.State.GetScheduledPrefillConfig().GetSchedulesInRunOrder()
                    .Any(schedule => schedule.ScheduleId == id);
                if (refusal is not null || stays)
                    wrong.Add($"the {platform} schedule (last run finished before the drop: {finishedFirst}): {refusal?.Message}");
            }
        }

        Assert.True(wrong.Count == 0,
            "while the always-on Steam container is down, with no open run, these schedules cannot be deleted: "
            + string.Join("; ", wrong));
    }

    private static async Task AssertKeptAsync(ScheduledPrefillConfigController controller, Guid scheduleId, string reason)
    {
        Exception? refusal = await Record.ExceptionAsync(
            () => controller.DeleteScheduleAsync(PrefillPlatform.Steam, scheduleId));
        Assert.True(refusal is ConflictException, $"the Steam schedule was deleted although {reason}: {refusal?.Message}");
        Assert.Equal("errors.prefill.scheduleRunning", (refusal as ConflictException)?.StageKey);
    }
}
