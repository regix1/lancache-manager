using System.Net;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Filters;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// Who may hold a live connection. The session cookie alone is not enough, because a browser sends it along for a page
/// on another port of the same host. A guest keeps the connection only while the guest session lasts.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class LiveConnectionCallerTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TheSessionCookieAloneOpensNoLiveConnectionAsync()
    {
        using var host = new EndpointAuthorizationHost();
        string cookie = await GuestCookieAsync(host);
        string[] hubs = PasswordChangeHubHandshakeTests.MappedHubPaths(host);
        Assert.NotEmpty(hubs);

        var wrong = new List<string>();
        foreach (string hub in hubs)
        {
            using var negotiation = new DownloadHubCookieConnectionTests.HubOverLongPolling(
                host.Application.Server.CreateClient(), cookie, hub);
            HttpStatusCode negotiated = await negotiation.NegotiateAsync();
            if (negotiated != HttpStatusCode.Unauthorized)
                wrong.Add($"{hub} answered negotiate with {(int)negotiated}");
            if (await OpensSocketAsync(host, hub, cookie))
                wrong.Add($"{hub} opened a web socket");
        }

        Assert.True(wrong.Count == 0, "with nothing but the session cookie: " + string.Join("; ", wrong));
    }

    // Every hub connection goes through this filter, which knows the session as it was when the connection was made.
    // What counts is the end that is stored now: one guest's session is over, one was extended, one just goes on.
    [Fact]
    public async Task AGuestWhoseTimeHasEndedLosesTheLiveConnectionAsync()
    {
        using var host = new EndpointAuthorizationHost();
        IServiceProvider app = host.Application.Services;
        TimeSpan anHour = TimeSpan.FromHours(1);
        AccountHolderHubAccessTests.RecordingHubContext ended = await ConnectGuestAsync(app, "ended", anHour, TimeSpan.FromMinutes(-1));
        // This end is over before the first pass below.
        AccountHolderHubAccessTests.RecordingHubContext extended = await ConnectGuestAsync(app, "extended", TimeSpan.FromSeconds(3), anHour);
        AccountHolderHubAccessTests.RecordingHubContext live = await ConnectGuestAsync(app, "live", anHour, anHour);
        Assert.False(ended.Aborted || extended.Aborted || live.Aborted, "a guest was refused while the session was valid");

        // This host starts without a database, so its own copy of the service does not run. The first pass comes five
        // seconds after the start.
        using UserSessionActivityReconciler reconciler = ActivatorUtilities.CreateInstance<UserSessionActivityReconciler>(app);
        await reconciler.StartAsync(CancellationToken.None);
        bool cut = await Task.Run(() => SpinWait.SpinUntil(() => ended.Aborted, TimeSpan.FromSeconds(20)));
        await reconciler.StopAsync(CancellationToken.None);

        Assert.True(cut, "the guest's time has ended, but the live connection stays open");
        Assert.False(extended.Aborted, "a guest whose session was extended lost the live connection");
        Assert.False(live.Aborted, "a guest whose session goes on lost the live connection");
    }

    /// <summary>
    /// A guest who connects while the session has <paramref name="known"/> left, and whose stored session has
    /// <paramref name="stored"/> left now.
    /// </summary>
    private static async Task<AccountHolderHubAccessTests.RecordingHubContext> ConnectGuestAsync(
        IServiceProvider app, string connectionId, TimeSpan known, TimeSpan stored)
    {
        UserSession guest = GuestRateLockRaceTests.Guest(Guid.NewGuid());
        guest.ExpiresAtUtc = DateTime.UtcNow + stored;
        await using (AppDbContext context = await app.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            context.UserSessions.Add(guest);
            await context.SaveChangesAsync();
        }

        using IServiceScope scope = app.CreateScope();
        var request = new DefaultHttpContext();
        guest.ExpiresAtUtc = DateTime.UtcNow + known;
        request.Items["Session"] = guest;
        var connection = new AccountHolderHubAccessTests.RecordingHubContext(request, connectionId);
        await ActivatorUtilities.CreateInstance<SessionHubFilter>(scope.ServiceProvider).OnConnectedAsync(
            new HubLifetimeContext(connection, scope.ServiceProvider, ActivatorUtilities.CreateInstance<DownloadHub>(scope.ServiceProvider)),
            _ => Task.CompletedTask);
        return connection;
    }

    /// <summary>The cookie of a guest who may prefill from every service, so no hub refuses the guest for a missing right.</summary>
    private static async Task<string> GuestCookieAsync(EndpointAuthorizationHost host)
    {
        using HttpClient guest = await host.CreateGuestClientAsync();
        Guid id = await AccountHolderRouteAccessTests.SessionIdAsync(guest);
        await using AppDbContext context = await host.Application.Services
            .GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        UserSession row = await context.UserSessions.SingleAsync(session => session.Id == id);
        foreach (PrefillPlatform service in Enum.GetValues<PrefillPlatform>())
            FailedGuestPrefillSaveGivesNoRightTests.SetRight(row, service, DateTime.UtcNow.AddHours(1));
        await context.SaveChangesAsync();
        return guest.DefaultRequestHeaders.GetValues("Cookie").Single();
    }

    private static async Task<bool> OpensSocketAsync(EndpointAuthorizationHost host, string hub, string cookie)
    {
        try
        {
            using var socket = new SignedInHubSocket(await PasswordChangeHubHandshakeTests.OpenHubSocketAsync(host, hub, cookie));
            await socket.SendFrameAsync(SignedInHubSocket.HandshakeFrame, Bound);
            await socket.SendFrameAsync(SignedInHubSocket.ProbeFrame, Bound);
            return await socket.ReadUntilAsync("\"invocationId\":\"ready\"", Bound);
        }
        catch (InvalidOperationException)
        {
            // The test server's answer to an upgrade that was not accepted.
            return false;
        }
    }
}
