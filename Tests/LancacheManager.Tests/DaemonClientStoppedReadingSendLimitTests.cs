using System.Reflection;
using System.Security.Cryptography;
using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Tests;

/// <summary>
/// A daemon that keeps its connection open but stops reading fills the socket buffers. A command's own write then
/// waits on it while holding the send lock, or the command waits on that lock behind another write that waits.
/// Every command sent to a daemon gives up within the 10 s a Start's send has, so nothing waits on it for good.
/// </summary>
public sealed class DaemonClientStoppedReadingSendLimitTests
{
    private static readonly string[] Commands =
    [
        "status", "cancel-prefill", "get-operation", "change-concurrency", "cancel-login", "logout", "get-cdn-info",
        "set-selected-apps", "clear-cache", "provide-credential", "shutdown"
    ];

    // Each command waits once on its own write, after frames of the same command fill the buffers, and once on the
    // send lock, behind a 50 MB write the buffers never take, over the Unix socket and over TCP.
    public static TheoryData<bool, string, string> Cases()
    {
        var cases = new TheoryData<bool, string, string>();
        foreach (var command in Commands)
        {
            cases.Add(false, command, "ownWrite");
            cases.Add(true, command, "ownWrite");
            cases.Add(false, command, "sendLock");
            cases.Add(true, command, "sendLock");
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ACommandToADaemonThatStoppedReadingEndsAtItsTenSecondSendLimitAsync(bool useTcp, string command,
        string waitsOn)
    {
        using var endpoint = DaemonClientConnectionLifecycleTests.LoopbackEndpoint.Create(useTcp);
        using var client = endpoint.CreateClient();
        var transport = (DaemonClientBase)client;
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        transport.CacheStatusClock = clock;
        using CancellationTokenSource timeout = new();
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = new TaskCompletionSource<System.Net.Sockets.Socket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            using var connection = await endpoint.AcceptAsync(timeout.Token);
            accepted.SetResult(connection);
            // The daemon keeps the connection open and reads nothing.
            await release.Task.WaitAsync(timeout.Token);
        }, timeout.Token);
        var sendLock = (SemaphoreSlim)typeof(DaemonClientBase)
            .GetField("_sendLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(client)!;
        var runId = Guid.NewGuid();
        var instance = Guid.NewGuid().ToString();
        // A credential is sent encrypted to the key of the daemon's challenge.
        using var daemonKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var point = daemonKey.ExportParameters(false).Q;
        byte[] publicKey = [0x04, .. point.X!, .. point.Y!];
        var challenge = new CredentialChallenge
        {
            ChallengeId = Guid.NewGuid().ToString(),
            CredentialType = "password",
            ServerPublicKey = Convert.ToBase64String(publicKey)
        };
        Task Send(CancellationToken cancellationToken) => command switch
        {
            "status" => transport.GetStatusAsync(cancellationToken),
            "cancel-prefill" => transport.CancelPrefillAsync(runId, instance, cancellationToken),
            "get-operation" => transport.GetOperationAsync(runId, instance, cancellationToken: cancellationToken),
            "change-concurrency" => transport.ChangeConcurrencyAsync(runId, instance, 4, cancellationToken),
            "cancel-login" => transport.CancelLoginWithOutcomeAsync(cancellationToken),
            "logout" => transport.LogoutWithReasonAsync(cancellationToken),
            "get-cdn-info" => transport.GetCdnInfoAsync(cancellationToken),
            "set-selected-apps" => transport.SetSelectedAppsAsync(["10"], cancellationToken),
            "clear-cache" => transport.ClearCacheAsync(cancellationToken),
            "provide-credential" => transport.ProvideCredentialAsync(challenge, "credential", cancellationToken),
            "shutdown" => transport.ShutdownAsync(cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(command), command, "No such daemon command in this test.")
        };

        try
        {
            Task stuck;
            if (waitsOn == "ownWrite")
            {
                // Each frame the socket buffers take frees the send lock at once; the first one they cannot take
                // keeps it. A frame that went out stops waiting for its answer at once, as its caller gave up, so
                // the TCP buffers' thousands of frames leave no command waiting on the connection the cut ends.
                // Connected first, so each frame's write has started by the time its call returns.
                await transport.ConnectAsync(timeout.Token);
                stuck = Task.CompletedTask;
                var full = false;
                for (var frame = 0; frame < 500_000 && !full; frame++)
                {
                    var caller = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    stuck = Send(caller.Token);
                    full = !SpinWait.SpinUntil(() => sendLock.CurrentCount == 1, TimeSpan.FromSeconds(2));
                    if (full) continue;
                    await caller.CancelAsync();
                    await stuck.ContinueWith(_ => caller.Dispose(), TaskScheduler.Default);
                }
                Assert.True(full, "The socket buffers never filled, so no write waited on the daemon.");
            }
            else
            {
                // A 50 MB command, more than the socket buffers hold, keeps the send lock while its write waits.
                _ = transport.SendCommandAsync("large",
                    new Dictionary<string, string> { ["value"] = new string('x', 50 * 1024 * 1024) },
                    TimeSpan.FromSeconds(30), timeout.Token);
                // Its bytes reaching the daemon's side show its write has begun, so the write is what waits.
                var daemonSide = await accepted.Task.WaitAsync(timeout.Token);
                Assert.True(SpinWait.SpinUntil(() => daemonSide.Available > 0, TimeSpan.FromSeconds(10)),
                    "The large command's write never reached the daemon.");
                Assert.Equal(0, sendLock.CurrentCount);
                stuck = Send(timeout.Token);
            }
            Assert.False(stuck.IsCompleted);

            clock.Advance(TimeSpan.FromSeconds(10));

            Assert.True(SpinWait.SpinUntil(() => stuck.IsCompleted, TimeSpan.FromSeconds(5)),
                $"A {command} command to a daemon that stopped reading was still waiting 10 s after it was sent, "
                + $"on {(waitsOn == "ownWrite" ? "its own write" : "the send lock another write holds")}, holding "
                + "every later command.");
            // Part of a frame may be on the wire, so the connection is ended.
            Assert.True(SpinWait.SpinUntil(() => !transport.IsConnected, TimeSpan.FromSeconds(3)));
        }
        finally { release.TrySetResult(); }
        await server;
    }
}
