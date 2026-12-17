using System.Net.Sockets;
using System.Text.Json;
using LancacheManager.Core.Services.SteamPrefill;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// On a daemon that runs one prefill at a time, the reconnect clock runs from the last drop of a connection that had
/// come back and authenticated: a later drop of such a connection starts a new 30 s, even when no recovery pass read
/// the daemon while it was connected, and the drop of an attempt that never authenticated starts none.
/// </summary>
public sealed partial class PrefillContainerOrchestrationTests
{
    [Fact]
    public async Task Health_Protocol1_SecondDropAfterAnyReconnect_StartsANewThirtySecondsAsync()
    {
        var wrong = new List<string>();
        foreach (var leaseHeld in new[] { false, true })
        {
            foreach (var firstReadFailed in new[] { true, false })
            {
                var label = (leaseHeld
                        ? "a recovery pass reconnects the client while a Prefill Sessions reset holds the recovery lease"
                        : "a daemon command that is not a recovery pass reconnects the client")
                    + ", the first drop's daemon read "
                    + (firstReadFailed ? "failed before the reconnect" : "still waiting");
                wrong.AddRange((await HealthAfterSecondDropAsync(leaseHeld, firstReadFailed))
                    .Select(result => $"{label}: {result}"));
            }
        }

        Assert.True(wrong.Count == 0,
            "A second drop does not start a new 30 s reconnect clock: " + string.Join("; ", wrong));
    }

    [Fact]
    public async Task Health_Protocol1_DropsOfAttemptsThatNeverAuthenticated_KeepTheLastAuthenticatedDropsThirtySecondsAsync()
    {
        var bound = TimeSpan.FromSeconds(10);
        await using var fixture = await ReconnectingRunFixtureAsync();
        var clock = (CacheStatusClock)fixture.Daemon.CacheStatusClock;
        var instanceId = fixture.Client.InstanceId;

        using var up = Protocol1Daemon(instanceId);
        var upDrops = await ConnectWithDropHandlerAsync(fixture, up.Client, bound);
        up.Drop();
        Assert.True(await upDrops.WaitAsync(bound), "The authenticated connection's drop was not handled.");
        var lastAuthenticatedDrop = clock.GetUtcNow().UtcDateTime;

        // The daemon now accepts each connection and closes it while the client authenticates.
        using var refusing = DaemonClientConnectionLifecycleTests.LoopbackEndpoint.Create(true);
        using var stop = new CancellationTokenSource();
        var closeEach = Task.Run(() => CloseEachDuringAuthenticationAsync(refusing, stop.Token));
        using var attempting = refusing.CreateClient(sharedSecret: "daemon-secret");
        var attemptDrops = DropHandler(fixture, attempting);
        fixture.Session.Client = attempting;
        var attempts = attempting.ConnectAsync(stop.Token);
        Assert.True(await attemptDrops.WaitAsync(bound) && await attemptDrops.WaitAsync(bound),
            "Two drops of attempts that never authenticated were not handled.");
        refusing.Dispose();
        await stop.CancelAsync();
        await Task.WhenAll(attempts, closeEach).ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(bound);
        Assert.False(attempting is DaemonClientBase { IsAuthenticated: true },
            "The attempts were meant to end before they authenticated.");

        fixture.Session.NextRecoveryAtUtc = lastAuthenticatedDrop.AddHours(1);
        await fixture.Daemon.ProcessSessionExpiryAsync(lastAuthenticatedDrop.AddSeconds(30)).WaitAsync(bound);
        var health = DaemonSessionDto.FromSession(fixture.Session).Health;
        Assert.True(health == DaemonSessionHealth.Stalled,
            "A daemon that accepts each connection and closes it during authentication is shown "
            + $"{health} 30 s after the last drop of a connection that had authenticated.");
    }

    private async Task<List<string>> HealthAfterSecondDropAsync(bool leaseHeld, bool firstReadFailed)
    {
        var bound = TimeSpan.FromSeconds(10);
        await using var fixture = await ReconnectingRunFixtureAsync();
        var clock = (CacheStatusClock)fixture.Daemon.CacheStatusClock;
        var instanceId = fixture.Client.InstanceId;

        // The first connection is up and authenticated, then the daemon goes away and refuses reconnects, so the
        // drop's own background read keeps retrying its connect until the test ends.
        using var first = Protocol1Daemon(instanceId);
        var firstDrops = await ConnectWithDropHandlerAsync(fixture, first.Client, bound);
        first.Drop();
        Assert.True(await firstDrops.WaitAsync(bound), "The first drop was not handled.");
        var firstDrop = clock.GetUtcNow().UtcDateTime;
        Assert.True(DaemonSessionDto.FromSession(fixture.Session).Recovering,
            "The session is not reconnecting after the first drop.");
        if (firstReadFailed)
        {
            // A read of the stopped daemon fails at once, as when its socket is gone, and its pass ends here.
            using var gone = new SocketDaemonClient(Path.Combine(NewTempRoot(), "gone-dir", "daemon.sock"), null,
                NullLogger.Instance)
            {
                SignInLostStageKey = "errors.prefill.steamSessionLost"
            };
            fixture.Session.Client = gone;
            await fixture.Daemon.RefreshRunsAsync(fixture.Session.Id).WaitAsync(bound);
        }

        // The connection comes back and authenticates.
        using var second = Protocol1Daemon(instanceId);
        var secondDrops = DropHandler(fixture, second.Client);
        fixture.Session.Client = second.Client;
        if (leaseHeld)
        {
            // The reset holds the lease, so the pass whose status read reconnects the client returns without its
            // work, and the reset starts no pass when it lets go.
            await fixture.Session.RecoveryWork.WaitAsync(bound);
            try
            {
                await fixture.Daemon.RefreshRunsAsync(fixture.Session.Id).WaitAsync(bound);
            }
            finally
            {
                fixture.Session.RecoveryWork.Release();
            }
        }
        else
        {
            await second.Client.ConnectAsync().WaitAsync(bound);
        }
        Assert.True(second.Client is DaemonClientBase { IsAuthenticated: true },
            "The reconnected client did not authenticate.");

        // The second drop, before the minute sweep reads the session.
        clock.Advance(TimeSpan.FromSeconds(1));
        second.Drop();
        Assert.True(await secondDrops.WaitAsync(bound), "The second drop was not handled.");
        var secondDrop = clock.GetUtcNow().UtcDateTime;
        fixture.Session.NextRecoveryAtUtc = secondDrop.AddHours(1);

        var results = new List<string>();
        await fixture.Daemon.ProcessSessionExpiryAsync(firstDrop.AddSeconds(30)).WaitAsync(bound);
        var early = DaemonSessionDto.FromSession(fixture.Session).Health;
        if (early == DaemonSessionHealth.Stalled)
            results.Add("shown Stalled 30 s after the first drop, before 30 s had passed since the second drop");
        await fixture.Daemon.ProcessSessionExpiryAsync(secondDrop.AddSeconds(30)).WaitAsync(bound);
        var due = DaemonSessionDto.FromSession(fixture.Session).Health;
        if (due != DaemonSessionHealth.Stalled)
            results.Add($"shown {due} 30 s after the second drop");
        return results;
    }

    /// <summary>
    /// A persistent session on a daemon that runs one prefill at a time, with a run started. The 10 s checks wait on
    /// a clock that never moves, so only the test's own steps read the daemon.
    /// </summary>
    private static async Task<RunFixture> ReconnectingRunFixtureAsync()
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        var fixture = await RunFixture.CreateAsync(persistent: true, cacheStatusClock: clock);
        PrefillRunTests.UseStallTimeout(fixture.Daemon, 3600);
        await fixture.StartAsync("10");
        fixture.Session.Capabilities = Protocol1Status(fixture.Client.InstanceId);
        fixture.Session.Recovering = true;
        return fixture;
    }

    /// <summary>A loopback daemon that reports one prefill at a time and answers every other command.</summary>
    private static DaemonClientConnectionLifecycleTests.ScriptedDaemon Protocol1Daemon(string instanceId)
        => new(command => command == "status"
            ? new DaemonClientConnectionLifecycleTests.Reply(true, Result: Protocol1StatusReply(instanceId))
            : new DaemonClientConnectionLifecycleTests.Reply(true));

    /// <summary>The status a signed-in daemon that runs one prefill at a time sends on the wire.</summary>
    private static JsonElement Protocol1StatusReply(string instanceId)
        => JsonSerializer.SerializeToElement(new
        {
            isLoggedIn = true,
            isInitialized = true,
            protocolVersion = 1,
            daemonInstanceId = instanceId,
            features = Array.Empty<string>()
        });

    /// <summary>
    /// A daemon that accepts each connection, reads its first request (the client's authentication) and closes it,
    /// until <paramref name="cancellationToken"/> is canceled.
    /// </summary>
    private static async Task CloseEachDuringAuthenticationAsync(
        DaemonClientConnectionLifecycleTests.LoopbackEndpoint endpoint, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            using Socket connection = await endpoint.AcceptAsync(cancellationToken);
            await using var stream = new NetworkStream(connection, ownsSocket: false);
            await DaemonClientConnectionLifecycleTests.ReadRequestWithBodyAsync(stream, cancellationToken);
        }
    }

    /// <summary>
    /// Hands each drop the client raises to the session's drop handler, as the session wires it
    /// (PrefillDaemonServiceBase.SessionLifecycle.cs:1511-1514). The count is released once per handled drop.
    /// </summary>
    private static SemaphoreSlim DropHandler(RunFixture fixture, IDaemonClient client)
    {
        var handled = new SemaphoreSlim(0);
        client.OnDisconnected += async () =>
        {
            await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "OnDisconnectedAsync",
                fixture.Session, client);
            handled.Release();
        };
        return handled;
    }

    private static async Task<SemaphoreSlim> ConnectWithDropHandlerAsync(RunFixture fixture, IDaemonClient client,
        TimeSpan bound)
    {
        var handled = DropHandler(fixture, client);
        await client.ConnectAsync().WaitAsync(bound);
        Assert.True(client is DaemonClientBase { IsAuthenticated: true }, "The first client did not authenticate.");
        fixture.Session.Client = client;
        return handled;
    }
}
