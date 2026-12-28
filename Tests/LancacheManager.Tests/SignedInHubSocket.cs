using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// Shared loopback SignalR test host, authentication handler, and WebSocket framing helper.
/// </summary>
internal sealed class SignedInHubSocket : IDisposable
{
    internal const string HandshakeFrame = "{\"protocol\":\"json\",\"version\":1}\u001e";
    internal const string ProbeFrame = "{\"type\":1,\"invocationId\":\"ready\",\"target\":\"__probe\",\"arguments\":[]}\u001e";
    private const char RecordSeparator = '\u001e';

    private readonly WebSocket _socket;
    private readonly StringBuilder _received = new();

    internal SignedInHubSocket(WebSocket socket)
    {
        _socket = socket;
    }

    internal WebSocket Socket => _socket;

    internal static async Task<WebApplication> StartHostAsync(
        string contentRoot,
        SessionService sessions,
        Action<IServiceCollection>? configureServices,
        Action<WebApplication> mapHubs,
        CancellationToken cancellationToken = default)
    {
        WebApplicationBuilder setup = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = contentRoot });
        setup.Logging.ClearProviders();
        setup.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        // Program.cs's AddSignalR call, without its two hub filters.
        setup.Services.AddSignalR(options =>
        {
            options.KeepAliveInterval = TimeSpan.FromSeconds(10);
            options.ClientTimeoutInterval = TimeSpan.FromMinutes(10);
            options.HandshakeTimeout = TimeSpan.FromSeconds(30);
            options.EnableDetailedErrors = false;
        }).AddJsonProtocol(options =>
        {
            options.PayloadSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
            options.PayloadSerializerOptions.DictionaryKeyPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        });
        // The hub's [Authorize] passes; the hub itself still refuses a connection whose cookie names no live session.
        setup.Services.AddAuthentication(SignedIn.Name).AddScheme<AuthenticationSchemeOptions, SignedIn>(SignedIn.Name, null);
        setup.Services.AddAuthorization();
        setup.Services.AddSingleton(new ConnectionTrackingService(NullLogger<ConnectionTrackingService>.Instance));
        setup.Services.AddSingleton(sessions);
        configureServices?.Invoke(setup.Services);
        WebApplication app = setup.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        mapHubs(app);
        await app.StartAsync(cancellationToken);
        return app;
    }

    internal static async Task<SignedInHubSocket> ConnectAsync(
        Uri hubUri,
        string sessionCookie,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ClientWebSocket socket = new();
        socket.Options.SetRequestHeader("Cookie", sessionCookie);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        await socket.ConnectAsync(hubUri, deadline.Token);
        return new SignedInHubSocket(socket);
    }

    internal Task SendFrameAsync(string frame, TimeSpan timeout, CancellationToken cancellationToken = default)
        => SendFrameAsync(_socket, frame, timeout, cancellationToken);

    internal static async Task SendFrameAsync(
        WebSocket socket,
        string frame,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        await socket.SendAsync(
            Encoding.UTF8.GetBytes(frame),
            WebSocketMessageType.Text,
            endOfMessage: true,
            deadline.Token);
    }

    /// <summary>
    /// Reads complete SignalR JSON records until one contains <paramref name="marker"/>, keeping any trailing
    /// records from the same WebSocket receive in <see cref="_received"/> for subsequent reads.
    /// </summary>
    internal async Task<string?> ReadFrameContainingAsync(
        string marker,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        byte[] buffer = new byte[4096];
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        while (true)
        {
            string? next = TakeNextFrame();
            if (next is not null)
            {
                if (next.Contains(marker, StringComparison.Ordinal))
                {
                    return next;
                }
                continue;
            }

            WebSocketReceiveResult result;
            try
            {
                result = await _socket.ReceiveAsync(buffer, deadline.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (WebSocketException)
            {
                return null;
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            _received.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
        }
    }

    internal async Task<bool> ReadUntilAsync(
        string marker,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
        => await ReadFrameContainingAsync(marker, timeout, cancellationToken) is not null;

    internal async Task<JsonElement> CallAsync(string method, string invocationId, TimeSpan timeout)
    {
        await SendFrameAsync(
            $"{{\"type\":1,\"invocationId\":\"{invocationId}\",\"target\":\"{method}\",\"arguments\":[]}}\u001e", timeout);
        string? frame = await ReadFrameContainingAsync($"\"invocationId\":\"{invocationId}\"", timeout);
        Assert.True(frame is not null, $"no answer for {method} ({invocationId})");
        using JsonDocument document = JsonDocument.Parse(frame);
        Assert.True(document.RootElement.TryGetProperty("result", out JsonElement result), frame);
        return result.Clone();
    }

    private string? TakeNextFrame()
    {
        string buffered = _received.ToString();
        int separatorIndex = buffered.IndexOf(RecordSeparator);
        if (separatorIndex < 0)
        {
            return null;
        }

        string frame = buffered[..separatorIndex];
        _received.Remove(0, separatorIndex + 1);
        return frame;
    }

    public void Dispose() => _socket.Dispose();

    /// <summary>
    /// Signs every request in, so the hub's [Authorize] attribute passes, and publishes the cookie's session on
    /// the request as the app's own handler does, because the hub takes its session from there.
    /// </summary>
    private sealed class SignedIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Name = "SignedIn";

        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            // Every socket in this test host connects with the session cookie.
            SessionService sessions = Context.RequestServices.GetRequiredService<SessionService>();
            Context.Items["Session"] = await sessions.ValidateSessionAsync(SessionService.TokenFromCookie(Context)!);
            return AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(Name)), Name));
        }
    }
}
