using System.Net;
using System.Net.WebSockets;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// The token a page asks for before it opens a live connection. It opens one only for the session it was made for, over
/// every transport and behind a proxy as well.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class HubTokenTests
{
    [Fact]
    public async Task ALiveConnectionTakesOnlyTheTokenOfItsOwnSessionAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using IServiceScope scope = host.Application.Services.CreateScope();
        (string username, _) = await host.NewAccountAsync();
        UserAccount account;
        await using (AppDbContext context = await host.Application.Services
            .GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            account = await context.UserAccounts.SingleAsync(row => row.Username == username);
        }

        // One account that signs in, and signs in again in the same browser.
        string before = (await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.User, account)).Cookie;
        string now = (await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.User, account)).Cookie;
        using HttpClient page = host.Application.Server.CreateClient();
        string oldToken = await DownloadHubCookieConnectionTests.HubTokenAsync(page, before);
        string ownToken = await DownloadHubCookieConnectionTests.HubTokenAsync(page, now);
        page.DefaultRequestHeaders.Add("Cookie", now);
        Guid sessionId = await AccountHolderRouteAccessTests.SessionIdAsync(page);
        string otherPurpose = host.Application.Services.GetRequiredService<ProtectedSessionIds>().Protect("guest-ban", sessionId);

        foreach ((string sent, string? token, bool connects) in new (string, string?, bool)[]
        {
            ("its own token", ownToken, true),
            ("the token of the sign-in before", oldToken, false),
            ("a damaged token", ownToken[..^4] + "AAAA", false),
            ("a value made for something else", otherPurpose, false),
            ("an empty token", string.Empty, false)
        })
        {
            using var negotiation = new DownloadHubCookieConnectionTests.HubOverLongPolling(
                host.Application.Server.CreateClient(), now) { Token = token };
            HttpStatusCode answer = await negotiation.NegotiateAsync();
            Assert.True(
                answer == (connects ? HttpStatusCode.OK : HttpStatusCode.Unauthorized),
                $"negotiate with {sent} was answered {(int)answer}");
            Assert.True(await OpensSocketAsync(host, now, token) == connects, $"a web socket with {sent} was {(connects ? "refused" : "opened")}");
        }
    }

    // A proxy in front of the app ends HTTPS, passes another host name on and may ask for a password of its own.
    [Fact]
    public async Task ALiveConnectionOpensBehindAProxyAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using IServiceScope scope = host.Application.Services.CreateScope();
        string cookie = (await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.Admin)).Cookie;
        HttpClient client = host.Application.Server.CreateClient();
        client.BaseAddress = new Uri("http://cache.example:8443");
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.10");
        client.DefaultRequestHeaders.Add("Authorization", "Basic cHJveHk6cGFzc3dvcmQ=");
        using var connection = new DownloadHubCookieConnectionTests.HubOverLongPolling(client, cookie);

        await connection.AddTokenAsync();

        Assert.Equal(HttpStatusCode.OK, await connection.NegotiateAsync());
        await connection.StartAsync();
        Assert.True(await connection.ReceivedAsync(Hubs.SignalREvents.ActivityUpdated));
    }

    [Fact]
    public async Task TheTokenIsGivenOnlyToASessionAndIsNeverStoredAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using IServiceScope scope = host.Application.Services.CreateScope();
        using HttpClient page = host.Application.Server.CreateClient();
        using (HttpResponseMessage signedOut = await page.GetAsync("/api/auth/hub-token"))
            Assert.Equal(HttpStatusCode.Unauthorized, signedOut.StatusCode);

        page.DefaultRequestHeaders.Add(
            "Cookie", (await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.Guest)).Cookie);
        using HttpResponseMessage answer = await page.GetAsync("/api/auth/hub-token");

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.True(answer.Headers.CacheControl?.NoStore, "a browser or a proxy may keep the token");
    }

    private static async Task<bool> OpensSocketAsync(EndpointAuthorizationHost host, string cookie, string? token)
    {
        try
        {
            using WebSocket socket = await PasswordChangeHubHandshakeTests.OpenHubSocketAsync(host, "/hubs/downloads", cookie, token);
            return true;
        }
        catch (InvalidOperationException)
        {
            // The test server's answer to an upgrade that was not accepted.
            return false;
        }
    }
}
