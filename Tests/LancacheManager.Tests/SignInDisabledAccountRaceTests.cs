using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// A password sign-in whose account is disabled after the initial check and before the sign-in is stamped must end
/// with a refusal and leave no unrevoked session for that account, even if the account is later enabled again.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SignInDisabledAccountRaceTests
{
    [Fact]
    public async Task APasswordSignInWhileTheAccountIsDisabled_IsRefusedAndLeavesNoLiveSessionAsync()
    {
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        member.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(member, SignInRaceTests.MemberPassword);

        await using SignInModeScene scene = await SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
        {
            access.Mode = AccountMode.Password;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });
        await scene.SeedAsync(owner, member);

        UserSession ownerSession = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
        (string heldToken, _) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        var request = new DefaultHttpContext();
        request.Request.Headers.Cookie = $"LancacheManager.Session={heldToken}";

        ActionResult<LoginResponse> answer = await SignInRaceTests.SignInAsync(scene, member, async () =>
        {
            ActionResult<AccountResponse> disabled = await scene.Controller<AccountsController>(ownerSession)
                .SetDisabledAsync(member.Id, new SetAccountDisabledRequest { Disabled = true });
            Assert.IsType<OkObjectResult>(disabled.Result);
        }, request);

        SignInRaceTests.AssertInvalidCredentials(answer);
        Assert.Empty(request.Response.Headers.SetCookie.ToString());
        Assert.NotNull(await scene.Sessions.ValidateSessionAsync(heldToken));

        await using AppDbContext read = await scene.Database.Factory.CreateDbContextAsync();
        List<UserSession> memberSessions = await read.UserSessions
            .Where(session => session.AccountId == member.Id)
            .ToListAsync();
        Assert.NotEmpty(memberSessions);
        Assert.All(memberSessions, session => Assert.True(session.IsRevoked, "a session created while the account was disabled stayed unrevoked"));

        List<IdentityAuditEvent> audited = await read.IdentityAuditEntries
            .Where(entry => entry.TargetAccountId == member.Id && entry.Event != IdentityAuditEvent.AccountDisabled)
            .Select(entry => entry.Event)
            .ToListAsync();
        Assert.Equal([IdentityAuditEvent.LoginFailed], audited);
    }
}
