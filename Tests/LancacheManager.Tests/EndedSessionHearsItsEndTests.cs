using System.Net;
using System.Net.Http.Json;
using LancacheManager.Controllers;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A page whose session was ended leaves its screens when it hears so. The server closes the session's connections
/// at the same moment, and a page that only sees its connection close goes on trying to connect, so the message
/// has to arrive before the close, on the transport a browser uses and on the one it falls back to.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class EndedSessionHearsItsEndTests
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(30);
    private static readonly string _end = $"\"target\":\"{SignalREvents.UserSessionRevoked}\"";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARevokedGuestHearsItBeforeItsConnectionClosesAsync(bool overWebSocket)
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        using HttpClient owner = await host.CreateAdminClientAsync();
        var lost = new List<int>();
        for (int attempt = 0; attempt < 15; attempt++)
        {
            using HttpClient guest = await host.CreateGuestClientAsync();
            Guid session = await AccountHolderRouteAccessTests.SessionIdAsync(guest);
            using IDisposable window = await ConnectAsync(
                host, guest.DefaultRequestHeaders.GetValues("Cookie").Single(), overWebSocket);
            // Listening before the end, as a page is: an ended session is refused a new poll.
            Task<bool> hears = HearsAsync(window, _end);

            using HttpResponseMessage revoked = await owner.PatchAsync($"/api/sessions/{session}/revoke", content: null);
            Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);

            if (!await hears)
            {
                lost.Add(attempt);
            }
        }

        // An end that falls between two polls is refused with the next poll and never read, which a slow
        // computer can meet now and then. An open socket has no such gap.
        int allowed = overWebSocket ? 0 : 3;
        Assert.True(lost.Count <= allowed, $"the message was lost in the attempts {string.Join(", ", lost)}");
    }

    /// <summary>
    /// The person is signed in on a second device. A new password there, or an administrator who disables the
    /// account, ends the session of this window.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWindowHearsThatItsAccountsSessionsWereEndedAsync(bool disabled)
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        using HttpClient owner = await host.CreateAdminClientAsync();
        (string username, string password) = await host.NewAccountAsync();
        UserAccount person;
        await using (AppDbContext context = await host.Application.Services
            .GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            person = await context.UserAccounts.SingleAsync(account => account.Username == username);
        }

        using IServiceScope scope = host.Application.Services.CreateScope();
        (string cookie, _) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.User, person);
        using IDisposable window = await ConnectAsync(host, cookie, overWebSocket: true);
        if (disabled)
        {
            using HttpResponseMessage answer = await owner.PutAsJsonAsync(
                $"/api/accounts/{person.Id}/disabled", new SetAccountDisabledRequest { Disabled = true });
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }
        else
        {
            using HttpClient device = await AccountPasswordTests.SignedInClientAsync(host, username, password);
            using HttpResponseMessage answer = await device.PostAsJsonAsync(
                "/api/auth/password", new ChangePasswordRequest { CurrentPassword = password, NewPassword = "Another-Contract-7" });
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }

        Assert.True(await HearsAsync(window, _end), "the window was never told that its session ended");
    }

    private static async Task<IDisposable> ConnectAsync(EndpointAuthorizationHost host, string cookie, bool overWebSocket)
    {
        if (overWebSocket)
        {
            return await GuestReadsOnlyTheNumbersOfAResetTests.ConnectAsync(host, cookie);
        }

        return await LiveEventsReachOnlyWhoTheyConcernTests.ConnectAsync(host, cookie);
    }

    private static Task<bool> HearsAsync(IDisposable window, string marker)
        => window is SignedInHubSocket socket
            ? socket.ReadUntilAsync(marker, _wait)
            : ((DownloadHubCookieConnectionTests.HubOverLongPolling)window).ReceivedAsync(marker);
}
