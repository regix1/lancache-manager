using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// Everybody can read the sign-in status. That a list of allowed users is stored is told only to whoever may set
/// sign-in up, and a service that lacks a setting is shown to them alone. A save that says nothing about the name of
/// the sign-in button keeps it, also for such a service.
/// </summary>
// The scenes write the process-wide shared session, so this runs with the other classes that touch it.
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AllowedUsersTheStatusHidesTests
{
    private const string Member = "allowed-member";
    private const string ButtonName = "Company sign-in";

    /// <summary>
    /// Sign-in is on, an account exists, GitHub is connected and Google lacks its secret. Both hold a list. While the
    /// accounts cannot be read the server cannot rule out that this caller sets sign-in up, so it says that lists exist.
    /// </summary>
    [Fact]
    public async Task OnlyWhoeverMaySetSignInUpLearnsThatAListIsStoredAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.GitHubInstallationAsync(
            AccountMode.ApiKeyOidc, github => github.AllowedSubjects = [Member]);
        scene.State.UpdateAccess(access => access.Logins.Add(LacksItsSecret()));
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount person = SignInModeScene.Account(Guid.NewGuid(), "person", SessionType.User, mainAdmin: false);
        await scene.SeedAsync(owner, person);
        (_, UserSession ownerSession) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        (_, UserSession personSession) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), person);
        var withoutDatabase = new AccessService(scene.State, new ConfigurationBuilder().Build(), new ThrowingDbContextFactory());

        (string Who, AuthStatusResponse Status, string Expected)[] callers =
        [
            ("a visitor", await StatusAsync(scene, null), "github says nothing"),
            ("an ordinary user", await StatusAsync(scene, personSession),"github says nothing"),
            ("the owner", await StatusAsync(scene, ownerSession),"github names the list, google names the list"),
            ("a visitor while the accounts cannot be read", await StatusAsync(scene, null, withoutDatabase),
                "github says there is a list, google says there is a list")
        ];

        foreach ((string who, AuthStatusResponse status, string expected) in callers)
        {
            string told = string.Join(", ", status.LoginServices.Concat(status.IncompleteLoginServices).Select(service =>
                $"{service.Id} " + (service.AllowedSubjects is [Member]
                    ? "names the list"
                    : service.AllowedSubjectsHidden ? "says there is a list" : "says nothing")));
            Assert.True(told == expected, $"{who}: {told}, expected {expected}");
        }
    }

    /// <summary>The owner types the missing secret. The name is left alone, emptied, or was never stored.</summary>
    [Theory]
    [InlineData(ButtonName, null, ButtonName)]
    [InlineData(ButtonName, "", "Google")]
    [InlineData("", null, "Google")]
    public async Task TheButtonKeepsItsNameWhenAMissingSettingIsTypedAsync(string stored, string? typed, string expected)
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        scene.State.UpdateAccess(access =>
        {
            OidcSettings google = LacksItsSecret();
            google.DisplayName = stored;
            access.Logins.Add(google);
        });

        NewCredentialsKeepTheAllowedUsersTests.Connect(scene.Access, new LoginSetupRequest
        {
            Kind = LoginKind.Google,
            ClientId = "client",
            ClientSecret = "typed-secret",
            DisplayName = typed
        });

        LoginServiceResponse connected = Assert.Single(scene.Access.GetLoginServices(includeAllowedSubjects: true));
        Assert.Equal(expected, connected.DisplayName);
        Assert.Equal([Member], connected.AllowedSubjects!);
    }

    /// <summary>
    /// An installation from before the issuer was stored: the service is reached at one address, names another in its
    /// tokens, and only the account link was kept. The first start of the upgrade deletes the account and cannot find
    /// its ID on the list. The person's next sign-in shows it.
    /// </summary>
    [Fact]
    public async Task APersonDeletedAtTheUpgradeIsRefusedUntilTheOwnerAllowsThemAgainAsync()
    {
        const string deleted = "deleted-person";
        const string tokenIssuer = "https://login.example.test";
        UserAccount person = SignInModeScene.Account(Guid.NewGuid(), "person", SessionType.User, mainAdmin: false);
        await using SignInModeScene scene = await SignInModeScene.GitHubInstallationAsync(AccountMode.Oidc, login =>
        {
            login.Id = "customOidc";
            login.Kind = LoginKind.CustomOidc;
            login.Authority = "https://inside.example.test";
            login.IdentityVersion = 1;
            login.AllowedSubjects = [deleted, Member];
            login.AccountIds[AccessService.IdentityKey(tokenIssuer, deleted)] = person.Id;
        });
        await scene.SeedAsync(SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true), person);
        await using SignInModeScene upgraded = scene.Restart(new Dictionary<string, string?>());
        await using (AppDbContext context = await upgraded.Database.Factory.CreateDbContextAsync())
            await ActivatorUtilities.CreateInstance<AccountResetService>(upgraded.App, context).RunAsync();
        Assert.Equal(["owner"], (await upgraded.LeftoverAccountsAsync()).Usernames);

        bool Allowed(string subject)
        {
            OidcSettings login = Assert.IsType<OidcSettings>(upgraded.Access.GetLoginSettings("customOidc", setup: false));
            return upgraded.Access.IdentityAllowed(login.Id, login.Revision, setup: false, ownerOnly: false, tokenIssuer, subject);
        }

        Assert.False(Allowed(deleted), "the deleted person is let in");
        Assert.True(Allowed(Member), "a person whose account was not deleted is refused");
        Assert.Equal([Member], Assert.Single(upgraded.State.GetState().Access.Logins).AllowedSubjects);
        upgraded.State.UpdateAccess(access => Assert.Single(access.Logins).AllowedSubjects.Add(deleted));
        Assert.True(Allowed(deleted), "the owner allowed the person again, and they are still refused");
    }

    private static OidcSettings LacksItsSecret() => new()
    {
        Id = "google",
        Kind = LoginKind.Google,
        Authority = "https://accounts.google.com",
        ClientId = "client",
        DisplayName = ButtonName,
        AllowedSubjects = [Member]
    };

    /// <summary>The sign-in status as <paramref name="caller"/> reads it, or as a visitor does when there is none.</summary>
    internal static async Task<AuthStatusResponse> StatusAsync(SignInModeScene scene, UserSession? caller, params object[] parts)
    {
        ActionResult<AuthStatusResponse> answer = await scene.Controller<AuthController>(caller, parts)
            .GetStatusAsync(AuthStatusSessionCookieTests._antiforgeryToken);
        return Assert.IsType<AuthStatusResponse>(Assert.IsType<OkObjectResult>(answer.Result).Value);
    }
}
