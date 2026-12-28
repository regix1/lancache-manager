using LancacheManager.Controllers;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// The environment names the address of the sign-in service, and the owner types the list of allowed users in the save
/// that stores the service for the first time. The people on that list can sign in from then on.
/// </summary>
// The sign-ins retire the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ListTypedInTheFirstSaveTests
{
    private const string Member = "allowed-member";
    private const string Address = "https://login.example.test";

    [Theory]
    [InlineData(Address, false, false, false)]
    [InlineData(Address, true, false, false)]
    [InlineData(Address, true, true, false)]
    [InlineData(Address + "/", false, false, false)]
    [InlineData(Address + "/", true, true, false)]
    [InlineData(Address, false, false, true)]
    [InlineData(Address, true, true, true)]
    public async Task APersonOnTheListSignsInAfterTheFirstSaveAsync(
        string address, bool credentialsFromTheEnvironment, bool modeFromTheEnvironment, bool olderRequest)
    {
        var settings = new Dictionary<string, string?> { ["Security:Oidc:Authority"] = address };
        if (credentialsFromTheEnvironment)
        {
            settings["Security:Oidc:ClientId"] = "client";
            settings["Security:Oidc:ClientSecret"] = "secret";
        }
        if (modeFromTheEnvironment)
            settings["Security:SignInMode"] = "Oidc";
        await using SignInModeScene scene = await SignInModeScene.CreateAsync(settings, access =>
        {
            access.Mode = AccountMode.ApiKeyPassword;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });
        string clientId = credentialsFromTheEnvironment ? string.Empty : "client";
        string clientSecret = credentialsFromTheEnvironment ? string.Empty : "secret";
        AccessSetupRequest request = new() { Mode = AccountMode.Oidc, ApiKey = scene.ApiKey.GetApiKey() };
        if (olderRequest)
            request.Oidc = new OidcSetupRequest { ClientId = clientId, ClientSecret = clientSecret, AllowedSubjects = [Member] };
        else
            request.Login = new LoginSetupRequest
            {
                Kind = LoginKind.CustomOidc,
                ClientId = clientId,
                ClientSecret = clientSecret,
                AllowedSubjects = [Member]
            };
        Assert.IsType<OkObjectResult>((await scene.Controller<AccessController>(null).SetUpAsync(request)).Result);
        OidcSettings pending = Assert.IsType<OidcSettings>(scene.Access.GetLoginSettings("customOidc", setup: true));
        HttpContext owner = await ReturnAsync(scene, LoginKind.CustomOidc, pending.Revision, setup: true, "owner");
        Assert.Contains("loginTest=success", owner.Response.Headers.Location.ToString(), StringComparison.Ordinal);

        await using SignInModeScene restarted = scene.Restart(settings);
        var wrong = new List<string>();
        foreach ((string when, SignInModeScene process) in new[] { ("after the save", scene), ("after a restart", restarted) })
        {
            if (!NewCredentialsKeepTheAllowedUsersTests.MaySignIn(process.Access, LoginKind.CustomOidc, Member))
            {
                wrong.Add($"{when} the person on the list is refused");
                continue;
            }
            OidcSettings login = Assert.IsType<OidcSettings>(process.Access.GetLoginSettings("customOidc", setup: false));
            HttpContext person = await ReturnAsync(process, LoginKind.CustomOidc, login.Revision, setup: false, Member);
            if (!(await process.AuthenticateAsync(SetupSignInMeetsTheFirstAdministratorTests.SessionCookieOf(person))).Result.Succeeded)
                wrong.Add($"{when} the person on the list ends at {person.Response.Headers.Location} without a session");
        }
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>The service sends the browser back with this identity.</summary>
    internal static Task<HttpContext> ReturnAsync(SignInModeScene scene, LoginKind kind, long revision, bool setup, string subject)
        => ExternalSignInDatabaseOutageTests.CallbackAsync(
            kind,
            scene.Access,
            ActivatorUtilities.CreateInstance<ExternalSignInService>(scene.App),
            ExternalSignInDatabaseOutageTests.Transaction(AccessService.LoginId(kind), revision, setup),
            scene.App,
            cookie: null,
            subject: subject);
}
