using LancacheManager.Core.Services.SteamPrefill;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A session reconnecting for 30 s reads Stalled at the next 10 s reconnect check, not only at the minute sweep. The
/// checks and the 30 s stall threshold both run on the daemon's clock.
/// </summary>
public sealed partial class PrefillContainerOrchestrationTests
{
    [Fact]
    public async Task Health_ReconnectCheckThirtySecondsAfterTheDrop_PushesStalledWithoutTheMinuteSweepAsync()
    {
        var bound = TimeSpan.FromSeconds(10);
        await using var fixture = await ReconnectingRunFixtureAsync();
        var clock = (CacheStatusClock)fixture.Daemon.CacheStatusClock;
        var run = Assert.Single(fixture.Session.Runs.Values);

        // The daemon is gone with its socket, so each read fails at once and its pass marks the run reconnecting,
        // which starts the 10 s checks.
        using var gone = new SocketDaemonClient(Path.Combine(NewTempRoot(), "gone-dir", "daemon.sock"), null,
            NullLogger.Instance)
        {
            SignInLostStageKey = "errors.prefill.steamSessionLost"
        };
        fixture.Session.Client = gone;
        var timersBefore = clock.ActiveTimerCount;
        await fixture.Daemon.RefreshRunsAsync(fixture.Session.Id).WaitAsync(bound);
        Assert.True(run.Recovering);
        Assert.Equal(1, Volatile.Read(ref fixture.Session.RecoveryChecksRunning));
        Assert.NotNull(fixture.Session.RecoveringSinceUtc);
        Assert.False(fixture.Session.Stalled);
        await clock.WaitForActiveTimersAsync(timersBefore + 1);

        lock (fixture.Session.PrefillLock)
            fixture.Session.RecoveringSinceUtc = clock.GetUtcNow().UtcDateTime.AddSeconds(-31);
        fixture.Recorder.Invocations.Clear();

        clock.Advance(TimeSpan.FromSeconds(10));

        Assert.True(SpinWait.SpinUntil(
                () => UpdatedSessions(fixture.Recorder, fixture.Session.Id)
                    .Any(update => update.Health == DaemonSessionHealth.Stalled),
                bound),
            "The 10 s reconnect check did not push Stalled 30 s after the drop.");
        Assert.True(fixture.Session.Stalled);
    }
}
