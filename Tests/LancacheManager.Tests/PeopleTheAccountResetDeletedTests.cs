using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// The first start of an upgraded installation deletes every account but the main administrator's. The people whose
/// accounts it deletes also leave the list of allowed users of their sign-in service, or their next sign-in would make a
/// new account. That holds too when the service knows no owner of its own, as after the owner deleted every account and
/// made the new main administrator with a password.
/// </summary>
// The scene writes the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class PeopleTheAccountResetDeletedTests
{
    private const string Deleted = "deleted-person";
    private const string NotYetHere = "person-without-an-account";
    private const string TokenIssuer = "https://login.example.test";

    /// <summary>
    /// An OpenID Connect service can be reached at one address and name another in its tokens.
    /// </summary>
    [Theory]
    [InlineData(LoginKind.GitHub, "")]
    [InlineData(LoginKind.CustomOidc, TokenIssuer)]
    [InlineData(LoginKind.CustomOidc, "https://inside.example.test")]
    public async Task APersonTheFirstStartDeletedDoesNotSignInAgainAsync(LoginKind kind, string address)
    {
        await using SignInModeScene installation = await SignInModeScene.GitHubInstallationAsync(AccountMode.Oidc, login =>
        {
            login.Id = AccessService.LoginId(kind);
            login.Kind = kind;
            login.Authority = address;
            login.AllowedSubjects = [Deleted, NotYetHere];
        });
        await installation.SeedAsync(SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true));
        Assert.True(await SignsInAsync(installation, kind, Deleted), "the allowed person is refused before the upgrade");
        Assert.Equal(2, (await installation.LeftoverAccountsAsync()).Usernames.Count);

        await using SignInModeScene upgraded = installation.Restart(new Dictionary<string, string?>());
        await using (AppDbContext context = await upgraded.Database.Factory.CreateDbContextAsync())
        {
            Assert.False(await context.AccountResets.AnyAsync(), "the reset has run before, so this start would delete nobody");
            await ActivatorUtilities.CreateInstance<AccountResetService>(upgraded.App, context).RunAsync();
        }
        Assert.Equal(["owner"], (await upgraded.LeftoverAccountsAsync()).Usernames);

        var wrong = new List<string>();
        if (await SignsInAsync(upgraded, kind, Deleted))
            wrong.Add("the deleted person signs in again with a new account");
        if (!await SignsInAsync(upgraded, kind, NotYetHere))
            wrong.Add("a person on the list who had no account is refused");
        Assert.True(wrong.Count == 0, $"{kind} at '{address}', after the first start of the upgrade: {string.Join("; ", wrong)}");
    }

    /// <summary>The service sends the person back. True when their browser is signed in afterwards.</summary>
    private static async Task<bool> SignsInAsync(SignInModeScene scene, LoginKind kind, string subject)
    {
        OidcSettings login = Assert.IsType<OidcSettings>(scene.Access.GetLoginSettings(AccessService.LoginId(kind), setup: false));
        if (!scene.Access.IdentityAllowed(login.Id, login.Revision, setup: false, ownerOnly: false,
            kind == LoginKind.GitHub ? GitHubEvents.Issuer : TokenIssuer, subject))
        {
            return false;
        }
        HttpContext callback = await ExternalSignInDatabaseOutageTests.CallbackAsync(
            kind,
            scene.Access,
            ActivatorUtilities.CreateInstance<ExternalSignInService>(scene.App),
            ExternalSignInDatabaseOutageTests.Transaction(login.Id, login.Revision, setup: false),
            scene.App,
            cookie: null,
            subject: subject);
        return (await scene.AuthenticateAsync(SetupSignInMeetsTheFirstAdministratorTests.SessionCookieOf(callback))).Result.Succeeded;
    }
}
