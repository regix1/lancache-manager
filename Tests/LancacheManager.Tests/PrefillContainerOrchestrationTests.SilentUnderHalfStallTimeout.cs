using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A run reads Stalled only once it has been silent for more than half its stall timeout: the manual timeout is 180 s
/// by default and a schedule's is 30 min, so a run silent just under half of either still reads Running.
/// </summary>
public sealed partial class PrefillContainerOrchestrationTests
{
    [Fact]
    public async Task Health_ManualRunSilentJustUnderHalfStallTimeout_StaysRunningUntilPastHalfAsync()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var run = await fixture.StartAsync("10");
        var now = DateTime.UtcNow;
        fixture.Session.NextRecoveryAtUtc = now.AddHours(1);
        run.LastProgressTicksUtc = now.AddSeconds(-85).Ticks;
        fixture.Recorder.Invocations.Clear();

        await fixture.Daemon.ProcessSessionExpiryAsync(now).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(fixture.Session.Stalled);
        Assert.Empty(UpdatedSessions(fixture.Recorder, fixture.Session.Id));

        await fixture.Daemon.ProcessSessionExpiryAsync(now.AddSeconds(6)).WaitAsync(TimeSpan.FromSeconds(10));

        var pushed = Assert.Single(UpdatedSessions(fixture.Recorder, fixture.Session.Id));
        Assert.Equal(DaemonSessionHealth.Stalled, pushed.Health);
    }

    [Fact]
    public async Task Health_ScheduledRunSilentJustUnderHalfItsStallTimeout_StaysRunningUntilPastHalfAsync()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var config = Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true);
        typeof(PrefillDaemonServiceBase).GetField("_stateService", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fixture.Daemon, OrchestrationStateService.New(config, 90));
        var run = await fixture.StartAsync("10", Guid.NewGuid());
        var now = DateTime.UtcNow;
        fixture.Session.NextRecoveryAtUtc = now.AddHours(1);
        var half = config.StallTimeout / 2;
        run.LastProgressTicksUtc = (now - half + TimeSpan.FromMinutes(1)).Ticks;
        fixture.Recorder.Invocations.Clear();

        await fixture.Daemon.ProcessSessionExpiryAsync(now).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(fixture.Session.Stalled);
        Assert.Empty(UpdatedSessions(fixture.Recorder, fixture.Session.Id));

        await fixture.Daemon.ProcessSessionExpiryAsync(now.AddMinutes(2)).WaitAsync(TimeSpan.FromSeconds(10));

        var pushed = Assert.Single(UpdatedSessions(fixture.Recorder, fixture.Session.Id));
        Assert.Equal(DaemonSessionHealth.Stalled, pushed.Health);
    }
}
