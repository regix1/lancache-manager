using System.Net;
using LancacheManager.Controllers;
using LancacheManager.Hubs;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using HubOverLongPolling = LancacheManager.Tests.DownloadHubCookieConnectionTests.HubOverLongPolling;

namespace LancacheManager.Tests;

/// <summary>
/// With sign-in off every request is the administrator's, so the token of the live connection is all that keeps another
/// website out of it. Security:AllowedOrigins set to "*" lets other websites read the app's answers, but never that
/// token. A website the owner named keeps reading it.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class LiveConnectionTokenStaysOnItsSiteTests
{
    private const string TokenRoute = "/api/auth/hub-token";
    private const string AllowsReading = "Access-Control-Allow-Origin";
    private const string Named = "https://panel.example";

    [Fact]
    public async Task WithAnyOriginAllowedNoOtherWebsiteReadsTheTokenAsync()
    {
        using var host = new EndpointAuthorizationHost(authenticationEnabled: false);
        using WebApplicationFactory<SetupController> app = WithAllowedOrigins(host, "*");
        using HttpClient website = app.CreateClient();

        var wrong = new List<string>();
        // Another website, another port of this host, and a page without an address of its own.
        foreach (string origin in new[] { "https://elsewhere.example", "http://localhost:8081", "null" })
        {
            using HttpResponseMessage open = await AskAsync(website, "/api/auth/status", origin);
            Assert.True(open.Headers.Contains(AllowsReading), "the setting did not reach the app: no website may read any answer");

            // The routes find an address without regard to case and to a slash at its end.
            foreach (string address in new[] { TokenRoute, TokenRoute + "/", "/API/Auth/Hub-Token" })
            {
                using HttpResponseMessage answer = await AskAsync(website, address, origin);
                if (answer.Headers.TryGetValues(AllowsReading, out IEnumerable<string>? allowed))
                    wrong.Add($"{address} lets {origin} read the answer ({(int)answer.StatusCode}, {AllowsReading}: {string.Join(',', allowed)})");
            }
        }
        Assert.True(wrong.Count == 0, "the token of the live connection: " + string.Join("; ", wrong));

        // The app's own page sends no Origin with this read.
        using var page = new HubOverLongPolling(app.Server.CreateClient(), string.Empty);
        await page.AddTokenAsync();
        Assert.Equal(HttpStatusCode.OK, await page.NegotiateAsync());
        await page.StartAsync();
        Assert.True(await page.ReceivedAsync(SignalREvents.ActivityUpdated), "the app's own page no longer gets live updates");
    }

    [Fact]
    public async Task AWebsiteTheOwnerNamedStillReadsTheTokenAsync()
    {
        using var host = new EndpointAuthorizationHost(authenticationEnabled: false);
        using WebApplicationFactory<SetupController> app = WithAllowedOrigins(host, Named);
        using HttpClient website = app.CreateClient();

        using HttpResponseMessage answer = await AskAsync(website, TokenRoute, Named);
        using HttpResponseMessage refused = await AskAsync(website, TokenRoute, "https://elsewhere.example");

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal(Named, Assert.Single(answer.Headers.GetValues(AllowsReading)));
        Assert.False(refused.Headers.Contains(AllowsReading), "a website the owner did not name reads the token");
    }

    private static WebApplicationFactory<SetupController> WithAllowedOrigins(EndpointAuthorizationHost host, string origins)
        => host.Application.WithWebHostBuilder(webHost => webHost.UseSetting("Security:AllowedOrigins", origins));

    private static async Task<HttpResponseMessage> AskAsync(HttpClient website, string address, string origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Add("Origin", origin);
        return await website.SendAsync(request);
    }
}
