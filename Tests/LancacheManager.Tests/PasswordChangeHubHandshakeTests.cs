using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using LancacheManager.Controllers;
using LancacheManager.Hubs;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// Changing a password reissues the caller's session token and ends every hub connection opened under
/// the old token. A WebSocket authenticates on the HTTP upgrade request, while the SignalR handshake
/// can arrive seconds later. Every mapped hub must close a connection opened with the old token no
/// matter whether the password change runs before or after that handshake, while still accepting a
/// new connection carrying the reissued cookie.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class PasswordChangeHubHandshakeTests
{
    private const string HandshakeFrame = "{\"protocol\":\"json\",\"version\":1}\u001e";
    private const string ProbeFrame = "{\"type\":1,\"invocationId\":\"ready\",\"target\":\"__probe\",\"arguments\":[]}\u001e";
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task PasswordChangeClosesEveryHubConnectionAcrossHandshakeOrders()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        var hubPaths = MappedHubPaths(host);
        Assert.NotEmpty(hubPaths);

        var (username, currentPassword) = await host.NewAccountAsync();
        using var ownerClient = host.Application.CreateClient();
        await EndpointAuthorizationHost.PrimeAntiforgeryAsync(ownerClient);
        var apiKey = host.Application.Services.GetRequiredService<ApiKeyService>().GetApiKey();

        string tokenCookie;
        using (var login = await ownerClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest { ApiKey = apiKey, Username = username, Password = currentPassword }))
        {
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            tokenCookie = EndpointAuthorizationHost.ExtractSessionCookie(login);
        }
        await EndpointAuthorizationHost.PrimeAntiforgeryAsync(ownerClient);

        // Order 1: upgrade and handshake complete before the password change.
        var registeredSockets = new List<(string HubPath, WebSocket Socket)>();
        try
        {
            foreach (var hubPath in hubPaths)
            {
                var socket = await OpenHubSocketAsync(host, hubPath, tokenCookie);
                registeredSockets.Add((hubPath, socket));
                await SendFrameAsync(socket, HandshakeFrame);
                await SendFrameAsync(socket, ProbeFrame);
                Assert.True(
                    await ReadUntilAsync(socket, "\"invocationId\":\"ready\"", IoTimeout),
                    $"Hub {hubPath} did not finish its initial handshake before the password change.");
            }

            var passwordAfterFirst = "Qp7!vmK4xrLz";
            tokenCookie = await ChangePasswordAsync(ownerClient, currentPassword, passwordAfterFirst);
            currentPassword = passwordAfterFirst;

            var registeredClosed = await Task.WhenAll(
                registeredSockets.Select(entry => WaitForCloseAsync(entry.Socket, CloseTimeout)));
            for (var i = 0; i < registeredSockets.Count; i++)
            {
                Assert.True(
                    registeredClosed[i],
                    $"Hub {registeredSockets[i].HubPath} kept an already-registered WebSocket open after a password change.");
            }
        }
        finally
        {
            foreach (var (_, socket) in registeredSockets)
            {
                socket.Dispose();
            }
        }

        // Order 2: upgrade runs before the password change, handshake arrives after the password change.
        var oldCookie = tokenCookie;
        var pendingSockets = new List<(string HubPath, WebSocket Socket)>();
        try
        {
            foreach (var hubPath in hubPaths)
            {
                var socket = await OpenHubSocketAsync(host, hubPath, oldCookie);
                pendingSockets.Add((hubPath, socket));
            }

            var passwordAfterSecond = "Wz9#dnT6yqHb";
            tokenCookie = await ChangePasswordAsync(ownerClient, currentPassword, passwordAfterSecond);

            foreach (var (_, socket) in pendingSockets)
            {
                await SendFrameAsync(socket, HandshakeFrame);
            }

            var pendingClosed = await Task.WhenAll(
                pendingSockets.Select(entry => WaitForCloseAsync(entry.Socket, CloseTimeout)));
            var survivingHubs = pendingSockets
                .Where((_, index) => !pendingClosed[index])
                .Select(entry => entry.HubPath)
                .ToArray();
            Assert.True(
                survivingHubs.Length == 0,
                $"Hub connection(s) survived a password change when the SignalR handshake arrived after the change: {string.Join(", ", survivingHubs)}");
        }
        finally
        {
            foreach (var (_, socket) in pendingSockets)
            {
                socket.Dispose();
            }
        }

        // Order 3: upgrade attempted after the password change with the old cookie is refused.
        foreach (var hubPath in hubPaths)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => OpenHubSocketAsync(host, hubPath, oldCookie));
        }

        // Positive control: a new connection carrying the reissued cookie connects and receives updates.
        using var reissuedSocket = await OpenHubSocketAsync(host, "/hubs/downloads", tokenCookie);
        await SendFrameAsync(reissuedSocket, HandshakeFrame);
        Assert.True(
            await ReadUntilAsync(reissuedSocket, SignalREvents.ActivityUpdated, IoTimeout),
            "The download hub did not accept a new connection carrying the reissued cookie after a password change.");
    }

    private static string[] MappedHubPaths(EndpointAuthorizationHost host)
    {
        return host.Application.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(route => route.RoutePattern.RawText)
            .Where(path => path is not null
                && path.StartsWith("/hubs/", StringComparison.Ordinal)
                && path.EndsWith("/negotiate", StringComparison.Ordinal))
            .Select(path => path![..^"/negotiate".Length])
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static async Task<string> ChangePasswordAsync(
        HttpClient client,
        string currentPassword,
        string newPassword)
    {
        using var response = await client.PostAsJsonAsync(
            "/api/auth/password",
            new ChangePasswordRequest
            {
                CurrentPassword = currentPassword,
                NewPassword = newPassword
            });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return EndpointAuthorizationHost.ExtractSessionCookie(response);
    }

    private static async Task<WebSocket> OpenHubSocketAsync(
        EndpointAuthorizationHost host,
        string hubPath,
        string cookie)
    {
        var webSocketClient = host.Application.Server.CreateWebSocketClient();
        webSocketClient.ConfigureRequest = request => request.Headers.Cookie = cookie;
        using CancellationTokenSource timeout = new();
        timeout.CancelAfter(IoTimeout);
        return await webSocketClient.ConnectAsync(new Uri($"ws://localhost{hubPath}"), timeout.Token);
    }

    private static async Task SendFrameAsync(WebSocket socket, string frame)
    {
        using CancellationTokenSource timeout = new();
        timeout.CancelAfter(IoTimeout);
        await socket.SendAsync(
            Encoding.UTF8.GetBytes(frame),
            WebSocketMessageType.Text,
            endOfMessage: true,
            timeout.Token);
    }

    private static async Task<bool> ReadUntilAsync(WebSocket socket, string marker, TimeSpan timeout)
    {
        var buffer = new byte[4096];
        var received = new StringBuilder();
        using CancellationTokenSource deadline = new();
        deadline.CancelAfter(timeout);

        while (!received.ToString().Contains(marker, StringComparison.Ordinal))
        {
            WebSocketReceiveResult result;
            try
            {
                result = await socket.ReceiveAsync(buffer, deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                return false;
            }
            catch (WebSocketException)
            {
                return false;
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                return false;
            }

            received.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
        }

        return true;
    }

    private static async Task<bool> WaitForCloseAsync(WebSocket socket, TimeSpan timeout)
    {
        var buffer = new byte[4096];
        var received = new StringBuilder();
        using CancellationTokenSource deadline = new();
        deadline.CancelAfter(timeout);

        while (!deadline.IsCancellationRequested)
        {
            try
            {
                var result = await socket.ReceiveAsync(buffer, deadline.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return true;
                }

                received.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (received.ToString().Contains("\"type\":7", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            catch (WebSocketException)
            {
                return true;
            }
            catch (IOException)
            {
                return true;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                return false;
            }
        }

        return false;
    }
}
