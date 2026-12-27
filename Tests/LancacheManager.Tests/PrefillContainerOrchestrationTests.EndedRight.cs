using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Filters;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // The page asks for its running prefills after a reconnect and then follows them. Once the guest's right for the
    // service is over it gets none back, and it gets them again after an admin extended the right.
    [Fact]
    public async Task AReconnectedPageGetsItsPrefillBackOnlyWhileTheRightLastsAsync()
    {
        GuestPrefillScene scene = await OpenGuestPrefillAsync(PrefillPlatform.Steam, rightMinutes: 30, sessionMinutes: 600);
        await using ServiceProvider app = scene.App;
        SteamDaemonHub hub = ActivatorUtilities.CreateInstance<SteamDaemonHub>(app);
        hub.Context = new GuestHubContext(new DefaultHttpContext(), scene.Guest);
        DaemonSessionDto own = Assert.Single(await hub.GetMySessionsAsync());

        await SetGuestAsync(app, scene.Guest, guest => guest.SteamPrefillExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1));

        Assert.Empty(await hub.GetMySessionsAsync());
        await Assert.ThrowsAsync<HubException>(() => hub.SubscribeToSessionAsync(own.Id));

        await scene.ExtendRightAsync();

        Assert.Equal(own.Id, Assert.Single(await hub.GetMySessionsAsync()).Id);
    }

    // The list of prefill sessions shows the stored end, so the moved end is stored with the prefill.
    [Fact]
    public async Task AnExtendedRightMovesTheStoredEndTooAsync()
    {
        GuestPrefillScene scene = await OpenGuestPrefillAsync(PrefillPlatform.Epic, rightMinutes: 30, sessionMinutes: 60);
        await using ServiceProvider app = scene.App;
        DaemonSession prefill = Assert.Single(app.GetRequiredService<EpicPrefillDaemonService>().GetUserSessions(scene.Guest));
        DateTime before = await StoredEndAsync();

        await scene.ExtendRightAsync();

        Assert.Equal(prefill.ExpiresAt, await StoredEndAsync());
        Assert.True(await StoredEndAsync() > before.AddMinutes(25), "the stored end of the prefill did not move");

        async Task<DateTime> StoredEndAsync()
        {
            await using AppDbContext context = await app.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            return (await context.PrefillSessions.AsNoTracking().SingleAsync(row => row.SessionId == prefill.Id)).ExpiresAtUtc;
        }
    }

    // The connection knows the guest's session as it was when it opened. After its end the stored session answers.
    [Fact]
    public async Task ACallAfterTheGuestTimeIsRefusedAndAnExtendedGuestGoesOnAsync()
    {
        (_, IDbContextFactory<AppDbContext> contexts) = NewDatabase();
        (ServiceProvider app, _, _) = await NewGuestStartAppAsync(contexts, authenticationEnabled: true);
        await using ServiceProvider services = app;

        Assert.True(await CallsAsync(knownMinutes: 10, storedMinutes: 10), "a guest with time left was refused");
        Assert.True(await CallsAsync(knownMinutes: -1, storedMinutes: 10), "a guest whose session was extended was refused");
        Assert.False(await CallsAsync(knownMinutes: -1, storedMinutes: -1), "a guest whose time is over could still call the hub");

        async Task<bool> CallsAsync(int knownMinutes, int storedMinutes)
        {
            DateTime now = DateTime.UtcNow;
            Guid id = await SeedGuestAsync(contexts, row => row.ExpiresAtUtc = now.AddMinutes(storedMinutes));
            var request = new DefaultHttpContext();
            request.Items["Session"] = new UserSession
            {
                Id = id, SessionType = SessionType.Guest, SessionTokenHash = "unused", ExpiresAtUtc = now.AddMinutes(knownMinutes)
            };
            var connection = new AccountHolderHubAccessTests.RecordingHubContext(request, Guid.NewGuid().ToString("N"));
            SteamDaemonHub hub = ActivatorUtilities.CreateInstance<SteamDaemonHub>(app);
            var filter = new SessionHubFilter(
                new ConnectionTrackingService(NullLogger<ConnectionTrackingService>.Instance),
                app.GetRequiredService<SessionService>(),
                NullLogger<SessionHubFilter>.Instance);
            await filter.OnConnectedAsync(new HubLifetimeContext(connection, app, hub), _ => Task.CompletedTask);
            bool reached = false;
            Exception? refused = await Record.ExceptionAsync(async () => await filter.InvokeMethodAsync(
                new HubInvocationContext(connection, app, hub, typeof(SteamDaemonHub).GetMethod(nameof(SteamDaemonHub.GetMySessionsAsync))!, []),
                _ =>
                {
                    reached = true;
                    return ValueTask.FromResult<object?>(null);
                }));
            Assert.Equal(reached, refused is null);
            Assert.Equal(!reached, connection.Aborted);
            return reached;
        }
    }

    private static async Task SetGuestAsync(IServiceProvider app, Guid id, Action<UserSession> change)
    {
        await using AppDbContext context = await app.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        change(await context.UserSessions.SingleAsync(row => row.Id == id));
        await context.SaveChangesAsync();
    }
}
