using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// Deleting the account of a person who signs in through a service also takes them off its list of allowed users, or
/// their next sign-in would make a new account. That holds too when the service knows no owner of its own: after every
/// account was deleted, the new main administrator signs in with a password, and the list still names people.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class DeletedPeopleLeaveTheAllowedListTests
{
    private const string Deleted = "deleted-person";
    private const string Staying = "staying-person";
    private const string NotYetHere = "person-without-an-account";
    private const string Address = SignInWhileItsAccountIsDeletedTests.Address;

    public enum Deletion
    {
        OneAccount,
        EveryAccount,
        ApiKeyChanged
    }

    /// <summary>
    /// The issuer is what the service writes in its tokens. OpenID Connect services may add a slash to their address or
    /// name another one.
    /// </summary>
    [Theory]
    [InlineData(LoginKind.GitHub, GitHubEvents.Issuer, Deletion.OneAccount)]
    [InlineData(LoginKind.GitHub, GitHubEvents.Issuer, Deletion.EveryAccount)]
    [InlineData(LoginKind.GitHub, GitHubEvents.Issuer, Deletion.ApiKeyChanged)]
    [InlineData(LoginKind.CustomOidc, Address, Deletion.OneAccount)]
    [InlineData(LoginKind.CustomOidc, Address + "/", Deletion.OneAccount)]
    [InlineData(LoginKind.CustomOidc, "https://public-name.example.test", Deletion.OneAccount)]
    public async Task ADeletedPersonDoesNotSignInAgainAsync(LoginKind kind, string issuer, Deletion deletion)
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserSession owner = await NewOwnerAfterEveryAccountWasDeletedAsync(scene, kind);
        ExternalSignInResult person = Assert.IsType<ExternalSignInResult>(await SignInAsync(scene, kind, issuer, Deleted));
        ExternalSignInResult staying = Assert.IsType<ExternalSignInResult>(await SignInAsync(scene, kind, issuer, Staying));

        switch (deletion)
        {
            case Deletion.OneAccount:
                Assert.IsType<OkObjectResult>(
                    (await scene.Controller<AccountsController>(owner).DeleteAccountAsync(person.AccountId)).Result);
                break;
            case Deletion.EveryAccount:
                Assert.IsType<OkObjectResult>((await scene.Controller<AccountsController>(owner).WipeAccountsAsync()).Result);
                break;
            case Deletion.ApiKeyChanged:
                Assert.IsType<OkObjectResult>(await scene.Rotation(owner).RegenerateApiKeyAsync());
                break;
        }

        var wrong = new List<string>();
        if (LoginOf(scene, kind).AccountIds.ContainsValue(person.AccountId))
            wrong.Add("the delete left the person's sign-in link in place");
        if (await SignInAsync(scene, kind, issuer, Deleted) is not null)
            wrong.Add("the deleted person signs in again with a new account");
        ExternalSignInResult? stayingAgain = await SignInAsync(scene, kind, issuer, Staying);
        if (deletion == Deletion.OneAccount && stayingAgain?.AccountId != staying.AccountId)
            wrong.Add("a person whose account was not deleted no longer signs in to it");
        if (deletion != Deletion.OneAccount && stayingAgain is not null)
            wrong.Add("the other person, deleted as well, signs in again with a new account");
        // With every account gone there is no main administrator, and this test does not say who may come first then.
        if (deletion != Deletion.EveryAccount && await SignInAsync(scene, kind, issuer, NotYetHere) is null)
            wrong.Add("a person on the list who had no account is refused");
        Assert.True(wrong.Count == 0, $"{kind}, tokens from {issuer}, {deletion}: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// The owner connects the service, deletes every account and makes the new first administrator with a password.
    /// Nobody on the list has signed in before that, so the list is kept whole. Returns the new owner's session.
    /// </summary>
    private static async Task<UserSession> NewOwnerAfterEveryAccountWasDeletedAsync(SignInModeScene scene, LoginKind kind)
    {
        UserSession firstSession = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);
        LoginSetupRequest credentials = Assert.IsType<LoginSetupRequest>(
            ExternalSignInDatabaseOutageTests.SetupRequest(kind, clientId: "client").Login);
        credentials.AllowedSubjects = [Deleted, Staying, NotYetHere];
        NewCredentialsKeepTheAllowedUsersTests.Connect(scene.Access, credentials);
        OidcSettings connected = LoginOf(scene, kind);
        scene.Access.SetOidcOwnerAccount(connected.Id, firstSession.AccountId!.Value, connected.Revision);

        Assert.IsType<OkObjectResult>((await scene.Controller<AccountsController>(firstSession).WipeAccountsAsync()).Result);
        Assert.True(await SetupSignInMeetsTheFirstAdministratorTests.CreateOwnerAsync(scene), "the new first administrator cannot be created");

        OidcSettings kept = LoginOf(scene, kind);
        Assert.Null(kept.OwnerIssuer);
        Assert.Equal([Deleted, Staying, NotYetHere], kept.AllowedSubjects);
        await using AppDbContext context = await scene.Database.Factory.CreateDbContextAsync();
        UserAccount second = await context.UserAccounts.SingleAsync();
        return (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), second)).Session;
    }

    /// <summary>The service sends the person back with this identity. Null when they are not on the list.</summary>
    internal static async Task<ExternalSignInResult?> SignInAsync(SignInModeScene scene, LoginKind kind, string issuer, string subject)
    {
        OidcSettings login = LoginOf(scene, kind);
        return scene.Access.IdentityAllowed(login.Id, login.Revision, setup: false, ownerOnly: false, issuer, subject)
            ? await ActivatorUtilities.CreateInstance<ExternalSignInService>(scene.App).TryCreateSessionAsync(
                login, owner: false, issuer, subject, new DefaultHttpContext { RequestServices = scene.App })
            : null;
    }

    private static OidcSettings LoginOf(SignInModeScene scene, LoginKind kind)
        => Assert.IsType<OidcSettings>(scene.Access.GetLoginSettings(AccessService.LoginId(kind), setup: false));
}
