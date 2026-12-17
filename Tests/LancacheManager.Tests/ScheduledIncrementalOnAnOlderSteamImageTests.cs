using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The download mode is Incremental and the Steam image does not list the mode, so every Start is refused with
/// "update the image or choose Full". A scheduled run refused that way has to tell the person that, not that a
/// cache removal or cache clear is running, which no update or mode change would ever end.
/// </summary>
public sealed class ScheduledIncrementalOnAnOlderSteamImageTests
{
    [Fact]
    public async Task AScheduledRunRefusedForItsModeNamesTheModeNotACacheRemovalAsync()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        using var settings = new PrefillModeHandOverTests();
        await settings.UseSteamSettingsAsync(fixture, "incremental", listsMode: false);
        fixture.Client.Status = fixture.Client.Advertised();
        using var services = new ServiceCollection().AddSingleton(fixture.Daemon).BuildServiceProvider();
        using var scheduler = new ScheduledPrefillService(NullLogger<ScheduledPrefillService>.Instance,
            services.GetRequiredService<IServiceScopeFactory>(), DispatchProxy.Create<IStateService, ScheduleState>());
        var scheduleId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var run = new ScheduledPrefillServiceRun(
            new ScheduledPrefillServiceConfigDto
            {
                ServiceId = PrefillPlatform.Steam,
                ScheduleId = scheduleId,
                ScheduleName = "Nightly",
                Enabled = true,
                NotificationMode = NotificationMode.All,
                IntervalHours = 24,
                Preset = ScheduledPrefillPreset.All,
                SelectedAppIds = ["20"],
                OperatingSystems = [],
                MaxConcurrency = new ScheduledPrefillMaxConcurrencyDto { Mode = ScheduledPrefillMaxConcurrencyMode.Auto }
            },
            operationId, operationId.ToString(), operationId.ToString(),
            new ScheduledPrefillServiceRunState(PrefillPlatform.Steam, scheduleId, "Nightly",
                new RunNotice(NotificationMode.All, RunTrigger.Manual)))
            { Token = CancellationToken.None };

        await (Task<ScheduledPrefillServiceRunResult>)typeof(ScheduledPrefillService)
            .GetMethod("RunServiceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(scheduler, [run, services, DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                ScheduledPrefillConfigFactory.CreateDefault(), null])!;

        Assert.True(fixture.Client.StartCount == 0,
            $"the start reached the daemon ({fixture.Client.StartCount}), so the mode check never refused it and this case proves nothing");
        Assert.True(run.State.Snapshot.StageKey == "errors.prefill.modeNeedsNewerDaemon",
            $"a scheduled Steam run refused because the image cannot run Incremental was reported as "
            + $"{run.State.Snapshot.Stage} with {run.State.Snapshot.StageKey}, so the person never reads "
            + "\"update the image or choose Full\"");
    }
}
