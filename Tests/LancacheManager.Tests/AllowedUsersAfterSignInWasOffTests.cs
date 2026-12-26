using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The list of people allowed to sign in belongs to the connected service, not to the credentials that are typed again.
/// Whoever may replace the credentials sees that list, and a save that does not change it keeps it.
/// </summary>
// The scenes write the process-wide shared session, so this runs with the other classes that touch it.
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AllowedUsersAfterSignInWasOffTests
{
    private const string Member = "allowed-member";
    private const string Issuer = "https://login.example.test";

    /// <summary>
    /// The owner switches sign-in off, which deletes every account and keeps the service with its list. Later the page
    /// reads the sign-in status, new credentials are typed and the list is left as it is, before and after a restart.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewCredentialsAfterSignInWasOffKeepTheAllowedUsersAsync(bool restarted)
    {
        await using SignInModeScene installation = await SignInModeScene.GitHubInstallationAsync(
            AccountMode.ApiKeyOidc, github => github.AllowedSubjects = [Member]);
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner);
        UserSession signedIn = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
        ActionResult<AccessSetupResponse> off = await installation.Controller<AccessController>(signedIn)
            .SetUpAsync(installation.UnauthenticatedSwitchRequest(accountCount: 1));
        Assert.IsType<OkObjectResult>(off.Result);
        Assert.Empty((await installation.LeftoverAccountsAsync()).Usernames);

        SignInModeScene? next = restarted ? installation.Restart(new Dictionary<string, string?>()) : null;
        try
        {
            SignInModeScene scene = next ?? installation;
            LoginServiceResponse shown = await ShownServiceAsync(scene);
            var wrong = new List<string>();
            if (shown.AllowedSubjects is not [Member])
                wrong.Add("the page gets no list and shows an empty box");

            // The page leaves an untouched list out when it was shown one, and sends its empty box when it was not
            // (AccessSetup.tsx, the login of the save).
            NewCredentialsKeepTheAllowedUsersTests.Connect(scene.Access, new LoginSetupRequest
            {
                Kind = LoginKind.GitHub,
                ClientId = "new-client",
                ClientSecret = "new-secret",
                AllowedSubjects = shown.AllowedSubjects is null ? [] : null
            });
            if (!NewCredentialsKeepTheAllowedUsersTests.MaySignIn(scene.Access, LoginKind.GitHub, Member))
                wrong.Add("after the save the allowed user is refused");

            Assert.True(wrong.Count == 0, "new credentials after sign-in was off: " + string.Join("; ", wrong));
        }
        finally
        {
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// A variable can switch sign-in off while the accounts are still there. The owner can then sign in and is told
    /// the list, so the status, which answers everybody, does not name it to the shared session.
    /// </summary>
    [Fact]
    public async Task TheListStaysHiddenWhileAccountsExistAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.GitHubInstallationAsync(
            AccountMode.Unauthenticated, github => github.AllowedSubjects = [Member]);
        await scene.SeedAsync(SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true));

        Assert.Null((await ShownServiceAsync(scene)).AllowedSubjects);
    }

    /// <summary>The older form of the request, with the optional settings left out of the JSON a program sends.</summary>
    [Fact]
    public async Task AnOlderRequestWithoutAListOrANameKeepsBothAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        NewCredentialsKeepTheAllowedUsersTests.Connect(scene.Access, new LoginSetupRequest
        {
            Kind = LoginKind.CustomOidc,
            Authority = Issuer,
            ClientId = "first-client",
            ClientSecret = "first-secret",
            DisplayName = "Company sign-in",
            AllowedSubjects = [Member]
        });

        AccessSetupResponse saved = scene.Access.Apply(
            new AccessSetupRequest
            {
                Mode = AccountMode.Oidc,
                ApiKey = "checked-by-controller",
                Oidc = JsonSerializer.Deserialize<OidcSetupRequest>(
                    $$"""{ "authority": "{{Issuer}}", "clientId": "new-client", "clientSecret": "new-secret" }""",
                    JsonSerializerOptions.Web)
            },
            null);
        string loginId = Assert.IsType<string>(saved.PendingLoginId);
        OidcSettings pending = Assert.IsType<OidcSettings>(scene.Access.GetLoginSettings(loginId, setup: true));
        Assert.True(scene.Access.PromotePendingLogin(loginId, pending.Revision, Issuer, "owner"));

        var wrong = new List<string>();
        if (!NewCredentialsKeepTheAllowedUsersTests.MaySignIn(scene.Access, LoginKind.CustomOidc, Member))
            wrong.Add("the allowed user is refused");
        string name = Assert.Single(scene.Access.GetLoginServices()).DisplayName;
        if (name != "Company sign-in")
            wrong.Add($"the sign-in button is now called '{name}'");
        Assert.True(wrong.Count == 0, "after a request that names neither: " + string.Join("; ", wrong));
    }

    /// <summary>The connected service as the sign-in status names it to a browser while sign-in is off.</summary>
    private static async Task<LoginServiceResponse> ShownServiceAsync(SignInModeScene scene)
    {
        (string RawToken, UserSession Session)? shared =
            await scene.Sessions.GetOrCreateAuthDisabledAdminSessionAsync(new DefaultHttpContext());
        Assert.NotNull(shared);
        ActionResult<AuthStatusResponse> answer = await scene.Controller<AuthController>(shared.Value.Session)
            .GetStatusAsync(AuthStatusSessionCookieTests._antiforgeryToken);
        AuthStatusResponse status = Assert.IsType<AuthStatusResponse>(Assert.IsType<OkObjectResult>(answer.Result).Value);
        Assert.Equal(AccountMode.Unauthenticated, status.AccountMode);
        return Assert.Single(status.LoginServices);
    }
}
