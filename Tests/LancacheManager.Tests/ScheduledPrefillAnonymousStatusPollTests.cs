using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LancacheManager.Core.Services.SteamPrefill;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies that the step-2b live-status poll in <c>ScheduledPrefillService.RunServiceAsync</c>
/// (<c>status?.Status == "logged-in"</c>) does not skip anonymous-service (BattleNet/Riot)
/// scheduled runs. BattleNet's and Riot's <c>status</c> handler always reports
/// <c>IsLoggedIn=true</c> because anonymous services have no login step.
/// <see cref="SocketDaemonClient"/> is shared across all daemon types and
/// <see cref="DaemonClientBase.GetStatusAsync"/> maps <c>isLoggedIn</c> to
/// <c>Status = "logged-in"/"not-logged-in"</c>. This test drives a real Unix-domain-socket fake
/// daemon over the production length-prefixed JSON protocol and verifies the mapped
/// <c>Status</c> is <c>"logged-in"</c>.
/// </summary>
public class ScheduledPrefillAnonymousStatusPollTests
{
    [Fact]
    public async Task GetStatusAsync_AnonymousDaemonStatusShape_MapsToLoggedIn()
    {
        var socketPath = Path.Combine(Path.GetTempPath(), $"fakedaemon_{Guid.NewGuid():N}.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        listener.Listen(1);

        var serverTask = RunFakeAnonymousDaemonAsync(listener);

        try
        {
            using var client = new SocketDaemonClient(socketPath, sharedSecret: null, logger: NullLogger<SocketDaemonClient>.Instance)
            { SignInLostStageKey = "errors.steam.signInLost" };
            using CancellationTokenSource cts = new();
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            var status = await client.GetStatusAsync(cts.Token);

            Assert.NotNull(status);
            // The exact string ScheduledPrefillService.RunServiceAsync's step-2b poll checks:
            // `status?.Status == "logged-in"`.
            Assert.Equal("logged-in", status!.Status);

            await serverTask;
        }
        finally
        {
            try { listener.Close(); } catch { /* best-effort cleanup */ }
            try { File.Delete(socketPath); } catch { /* best-effort cleanup */ }
        }
    }

    // Emulates BattleNet's and Riot's HandleStatus (anonymous daemons always report
    // IsLoggedIn=true) over the same length-prefixed JSON protocol every daemon speaks through
    // the shared SocketDaemonClient.
    private static async Task RunFakeAnonymousDaemonAsync(Socket listener)
    {
        using var connection = await listener.AcceptAsync();
        using var stream = new NetworkStream(connection, ownsSocket: false);

        var lengthBuffer = new byte[4];
        await ReadExactlyAsync(stream, lengthBuffer);
        var length = BitConverter.ToInt32(lengthBuffer, 0);
        var requestBuffer = new byte[length];
        await ReadExactlyAsync(stream, requestBuffer);

        using var request = JsonDocument.Parse(Encoding.UTF8.GetString(requestBuffer));
        var requestId = request.RootElement.GetProperty("id").GetString();

        var responseJson = JsonSerializer.Serialize(new
        {
            id = requestId,
            success = true,
            data = new { isLoggedIn = true, isInitialized = true },
            completedAt = DateTime.UtcNow
        });

        var responseBytes = Encoding.UTF8.GetBytes(responseJson);
        await stream.WriteAsync(BitConverter.GetBytes(responseBytes.Length));
        await stream.WriteAsync(responseBytes);
        await stream.FlushAsync();
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead));
            if (read == 0)
            {
                throw new IOException("Fake daemon connection closed before the response was sent.");
            }

            totalRead += read;
        }
    }
}
