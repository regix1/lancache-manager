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
    // A ban saved by an older release from an account holder's prefill without a game username recorded the sign-in
    // session ID in BannedUserId instead of the account ID. After a new sign-in the ban still holds for that account,
    // leaves the main administrator free, and stops nobody once lifted.
    [Fact]
    public async Task AnEarlierAccountSessionBanHoldsAfterANewSignInAsync()
    {
        (_, IDbContextFactory<AppDbContext> contexts) = NewDatabase();
        var containers = new RecordingContainerGateway();
        (ServiceProvider app, _, UserAccount owner) =
            await NewGuestStartAppAsync(contexts, authenticationEnabled: true, containers);
        await using ServiceProvider services = app;
        var member = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = "member",
            Role = SessionType.User,
            CreatedAtUtc = DateTime.UtcNow,
            PasswordHash = "not-used-here"
        };
        await using (AppDbContext context = await contexts.CreateDbContextAsync())
        {
            context.UserAccounts.Add(member);
            await context.SaveChangesAsync();
        }

        SessionService sessions = app.GetRequiredService<SessionService>();
        var history = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        Guid memberEarlierSignIn = (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), member)).Session.Id;
        Guid ownerEarlierSignIn = (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session.Id;

        await history.CreateSessionAsync(
            "member-earlier-prefill", memberEarlierSignIn, "removed", "removed",
            DateTime.UtcNow, DateTime.UtcNow, PrefillPlatform.BattleNet.ToString());
        await history.TerminateSessionAsync("member-earlier-prefill", "ended");
        await history.CreateSessionAsync(
            "owner-earlier-prefill", ownerEarlierSignIn, "removed", "removed",
            DateTime.UtcNow, DateTime.UtcNow, PrefillPlatform.BattleNet.ToString());
        await history.TerminateSessionAsync("owner-earlier-prefill", "ended");

        BannedPrefillUser memberBan = await history.BanByUserIdAsync(memberEarlierSignIn);
        await history.BanByUserIdAsync(ownerEarlierSignIn);

        await using (AppDbContext context = await contexts.CreateDbContextAsync())
        {
            List<UserSession> earlierSignIns = await context.UserSessions
                .Where(row => row.Id == memberEarlierSignIn || row.Id == ownerEarlierSignIn)
                .ToListAsync();
            context.UserSessions.RemoveRange(earlierSignIns);
            await context.SaveChangesAsync();
        }

        Guid memberLaterSignIn = (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), member)).Session.Id;
        Guid ownerLaterSignIn = (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session.Id;

        Assert.False(
            await history.IsUserIdBannedAsync(ownerLaterSignIn),
            "an earlier session ban locked out the main administrator after a new sign-in");
        CreateSessionResult ownerOpened = await OpenPrefillAsync(app, PrefillPlatform.BattleNet, ownerLaterSignIn);
        Assert.NotEqual("errors.prefill.banned", ownerOpened.StageKey);

        Assert.True(
            await history.IsUserIdBannedAsync(memberLaterSignIn),
            "an earlier ban on the account holder's sign-in session did not hold after a new sign-in");
        CreateSessionResult memberOpened = await OpenPrefillAsync(app, PrefillPlatform.BattleNet, memberLaterSignIn);
        Assert.Equal("errors.prefill.banned", memberOpened.StageKey);

        await history.LiftBanAsync(memberBan.Id);
        Assert.False(
            await history.IsUserIdBannedAsync(memberLaterSignIn),
            "a lifted earlier ban still stopped the account holder");
        CreateSessionResult memberOpenedAfterLift = await OpenPrefillAsync(app, PrefillPlatform.BattleNet, memberLaterSignIn);
        Assert.NotEqual("errors.prefill.banned", memberOpenedAfterLift.StageKey);
    }

    // An older release stored the ban of an account under its sign-in session. A new ban of that account finds that
    // entry, so one lift frees the account, and another account is never refused by it.
    [Fact]
    public async Task ANewBanOfAnAccountKeepsItsEarlierSessionBanAsTheOnlyEntryAsync()
    {
        (_, IDbContextFactory<AppDbContext> contexts) = NewDatabase();
        (ServiceProvider app, _, _) =
            await NewGuestStartAppAsync(contexts, authenticationEnabled: true, new RecordingContainerGateway());
        await using ServiceProvider services = app;
        var banned = new UserAccount
        {
            Id = Guid.NewGuid(), Username = "member", Role = SessionType.User, CreatedAtUtc = DateTime.UtcNow, PasswordHash = "not-used-here"
        };
        var other = new UserAccount
        {
            Id = Guid.NewGuid(), Username = "other-member", Role = SessionType.User, CreatedAtUtc = DateTime.UtcNow, PasswordHash = "not-used-here"
        };
        await using (AppDbContext context = await contexts.CreateDbContextAsync())
        {
            context.UserAccounts.AddRange(banned, other);
            await context.SaveChangesAsync();
        }
        SessionService sessions = app.GetRequiredService<SessionService>();
        var history = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        Guid earlier = await SignInAndPrefillAsync(banned, "earlier-prefill");
        Guid later = await SignInAndPrefillAsync(banned, "later-prefill");
        Guid somebodyElse = await SignInAndPrefillAsync(other, "other-prefill");
        BannedPrefillUser earlierBan = await history.BanByUserIdAsync(earlier);

        BannedPrefillUser? again = await history.BanUserBySessionAsync("later-prefill");

        Assert.Equal(earlierBan.Id, again?.Id);
        Assert.Equal(earlierBan.Id, Assert.Single(await history.GetActiveBansAsync()).Id);
        Assert.True(await history.IsUserIdBannedAsync(later), "the earlier ban does not hold for the account");
        Assert.False(await history.IsUserIdBannedAsync(somebodyElse), "the earlier ban refuses another account");
        await history.LiftBanAsync(earlierBan.Id);
        Assert.False(await history.IsUserIdBannedAsync(later), "one lift did not free the account");

        async Task<Guid> SignInAndPrefillAsync(UserAccount account, string prefillId)
        {
            Guid signIn = (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account)).Session.Id;
            await history.CreateSessionAsync(
                prefillId, signIn, "removed", "removed", DateTime.UtcNow, DateTime.UtcNow, PrefillPlatform.BattleNet.ToString());
            return signIn;
        }
    }
}
