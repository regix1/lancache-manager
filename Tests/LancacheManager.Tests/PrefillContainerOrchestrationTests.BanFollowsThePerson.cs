using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // While the container starts there is no running prefill yet that the ban could end, so the start itself asks again.
    [Fact]
    public async Task ABanDuringTheStartOfAContainerEndsThatStartAsync()
    {
        (DbContextOptions<AppDbContext> options, IDbContextFactory<AppDbContext> contexts) = NewDatabase();
        var containers = new RecordingContainerGateway { HoldStartContainer = true };
        (ServiceProvider app, _, _) = await NewGuestStartAppAsync(contexts, authenticationEnabled: true, containers);
        await using ServiceProvider services = app;
        var account = new UserAccount
        {
            Id = Guid.NewGuid(), Username = "member", Role = SessionType.User, CreatedAtUtc = DateTime.UtcNow, PasswordHash = "not-used-here"
        };
        await using (AppDbContext context = await contexts.CreateDbContextAsync())
        {
            context.UserAccounts.Add(account);
            await context.SaveChangesAsync();
        }
        Guid person = (await app.GetRequiredService<SessionService>()
            .CreateAccountSessionAsync(new DefaultHttpContext(), account)).Session.Id;
        const string earlier = "an-earlier-prefill";
        await new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance).CreateSessionAsync(
            earlier, person, "removed", "removed", DateTime.UtcNow, DateTime.UtcNow, PrefillPlatform.Riot.ToString());

        Task<CreateSessionResult> opening = OpenPrefillAsync(app, PrefillPlatform.BattleNet, person);
        await containers.StartContainerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await BanAsync(options, app, earlier);
        containers.ReleaseStartContainer.TrySetResult();
        CreateSessionResult opened = await opening;

        Assert.Equal("errors.prefill.banned", opened.StageKey);
        Assert.Empty(app.GetRequiredService<BattleNetDaemonService>().GetUserSessions(person));
        Assert.Equal(0, containers.ContainerCount);
    }

    // Two people can use one game account. Each keeps an entry of their own, so lifting one frees nobody else.
    [Fact]
    public async Task TwoPeopleWithOneGameAccountAreBannedApartAsync()
    {
        (_, IDbContextFactory<AppDbContext> contexts) = NewDatabase();
        var history = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();

        BannedPrefillUser byName = await history.BanUserAsync("the-game-account");
        BannedPrefillUser firstBan = await history.BanUserAsync("the-game-account", bannedUserId: first);
        BannedPrefillUser secondBan = await history.BanUserAsync("the-game-account", bannedUserId: second);

        Assert.Equal(byName.Id, firstBan.Id);
        Assert.NotEqual(firstBan.Id, secondBan.Id);
        Assert.True(await history.IsUserIdBannedAsync(first), "the ban by name did not take its person along");
        await history.LiftBanAsync(firstBan.Id);
        Assert.False(await history.IsUserIdBannedAsync(first));
        Assert.True(await history.IsUserIdBannedAsync(second), "lifting one ban freed the other person");
    }

    // The admin bans by a prefill of a guest session the browser has left since. The ban stays on that session, the
    // browser's cookie names it at every later start, and a browser without that cookie stays free.
    [Fact]
    public async Task ABanOfAnEarlierGuestSessionReachesTheNextStartOfThatBrowserAsync()
    {
        (_, IDbContextFactory<AppDbContext> contexts) = NewDatabase();
        var history = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        GuestBanCookie starts = AccountLoginTests.NewGuestBanCookie(contexts);
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        Guid third = Guid.NewGuid();
        Guid somebodyElse = Guid.NewGuid();
        string cookie = await StartAsync(first, null);
        cookie = await StartAsync(second, cookie);
        await history.BanByUserIdAsync(first);

        foreach (string? without in new[] { null, cookie[..^4] + "AAAA" })
        {
            string other = await StartAsync(somebodyElse, without);
            Assert.False(await history.IsUserIdBannedAsync(somebodyElse, starts.Read(RequestWith(other))),
                "a browser without the guest's cookie was banned");
        }
        cookie = await StartAsync(third, cookie);

        Assert.True(await history.IsUserIdBannedAsync(third, starts.Read(RequestWith(cookie))),
            "the banned guest is free after a new start");
        Assert.Equal(first, Assert.Single(await history.GetActiveBansAsync()).BannedUserId);

        async Task<string> StartAsync(Guid sessionId, string? sent)
        {
            HttpContext request = RequestWith(sent);
            await starts.RememberAsync(request, sessionId, heldGuestSessionId: null);
            return SetupSignInMeetsTheFirstAdministratorTests.SessionCookieOf(request);
        }

        static HttpContext RequestWith(string? cookie)
        {
            var request = new DefaultHttpContext();
            if (cookie is not null)
                request.Request.Headers.Cookie = cookie;
            return request;
        }
    }
}
