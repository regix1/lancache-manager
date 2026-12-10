using System.Reflection;
using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Tests;

/// <summary>
/// A session that has been reconnecting for 30 s shows stalled, with the 30 s counted from the moment it started
/// reconnecting. That holds for every way a session starts reconnecting, and whether the daemon read the reconnect
/// sends has failed yet or is still waiting on a stopped daemon's connect.
/// </summary>
[Collection(nameof(AutoShareCollection))]
public sealed class ReconnectStalledClockTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StalledAfter = TimeSpan.FromSeconds(30);

    private static readonly string[] Starts =
    [
        "the daemon connection drops",
        "a stop gets no answer",
        "a Start's acknowledgment is lost",
        "a stop after a sign-out fails"
    ];

    [Fact]
    public async Task ASessionReconnectingForThirtySecondsShowsStalledHoweverItStartedReconnectingAsync()
    {
        Assert.NotEmpty(Starts);
        var wrong = new List<string>();
        foreach (var start in Starts)
        {
            foreach (var sweepFirst in new[] { true, false })
            {
                var label = $"{start}, minute sweep {(sweepFirst ? "before" : "after")} the daemon read fails";
                var health = await HealthThirtySecondsAfterAsync(start, sweepFirst);
                if (health != DaemonSessionHealth.Stalled)
                    wrong.Add($"{label}: shown {health}");
            }
        }

        Assert.True(wrong.Count == 0,
            "A session reconnecting for 30 s is not shown stalled at that moment: " + string.Join("; ", wrong));
    }

    private static async Task<DaemonSessionHealth> HealthThirtySecondsAfterAsync(string start, bool sweepFirst)
    {
        // The 10 s checks wait on this clock, which never moves, so only the steps below read the daemon.
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        await using var fixture = await RunFixture.CreateAsync(persistent: true, cacheStatusClock: clock);
        PrefillRunTests.UseStallTimeout(fixture.Daemon, 3600);
        var client = (ScriptedRunClient)(object)DispatchProxy.Create<IDaemonClient, ScriptedRunClient>();
        client.InstanceId = fixture.Client.InstanceId;
        fixture.Session.Client = (IDaemonClient)(object)client;
        // A stopped daemon: a status read waits on its connect until the test ends. Only the read the test sends
        // itself while `failAtOnce` is set fails at once, so no read the reconnect started in the background can
        // finish, and redo the stall state, after the sweep below.
        var daemonDown = new TaskCompletionSource<DaemonStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failAtOnce = 0;
        Task<DaemonStatus?> ReadStatus() => Volatile.Read(ref failAtOnce) == 1
            ? Task.FromResult<DaemonStatus?>(null)
            : daemonDown.Task;
        try
        {
            if (start == "a Start's acknowledgment is lost")
            {
                client.LoseAcknowledgment = true;
                client.StatusRead = ReadStatus;
                await fixture.Daemon.PrefillAsync(fixture.Session.Id, appIds: ["10"], notificationMode: "silent")
                    .WaitAsync(Bound);
            }
            else
            {
                var run = await fixture.StartAsync("10");
                client.StatusRead = ReadStatus;
                client.CompleteCancellation = false;
                switch (start)
                {
                    case "the daemon connection drops":
                        await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "OnDisconnectedAsync",
                            fixture.Session, fixture.Session.Client).WaitAsync(Bound);
                        break;
                    case "a stop gets no answer":
                        client.AfterCancel = _ => Task.FromException(new IOException("The stop got no answer."));
                        await fixture.Daemon.CancelPrefillRunAsync(fixture.Session.Id, run.PrefillRunId, true)
                            .WaitAsync(Bound);
                        break;
                    default:
                        client.AfterCancel = _ => Task.FromException(new InvalidOperationException("The stop failed."));
                        var signedOut = client.Advertised();
                        signedOut.Status = "awaiting-login";
                        await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "ApplyStatusAsync",
                            fixture.Session, signedOut, null).WaitAsync(Bound);
                        break;
                }
            }
            var reconnectingSince = clock.GetUtcNow().UtcDateTime;
            Assert.True(DaemonSessionDto.FromSession(fixture.Session).Recovering,
                $"The session is not reconnecting after {start}.");

            if (!sweepFirst)
            {
                // A read of the daemon fails, and its whole pass ends, before the sweep.
                Volatile.Write(ref failAtOnce, 1);
                await fixture.Daemon.RefreshRunsAsync(fixture.Session.Id).WaitAsync(Bound);
                Volatile.Write(ref failAtOnce, 0);
            }
            await fixture.Daemon.ProcessSessionExpiryAsync(reconnectingSince + StalledAfter).WaitAsync(Bound);
            return DaemonSessionDto.FromSession(fixture.Session).Health;
        }
        finally
        {
            daemonDown.TrySetResult(null);
        }
    }
}
