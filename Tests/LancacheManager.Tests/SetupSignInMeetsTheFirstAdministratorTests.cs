using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// While no account exists, the API key alone starts a setup sign-in, and the identity that comes back becomes the main
/// administrator. When the owner makes the first administrator with a password in the meantime, the installation belongs
/// to the owner: the identity that comes back then gets neither the owner's account nor the owner's place at the service.
/// </summary>
// The sign-ins retire the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SetupSignInMeetsTheFirstAdministratorTests
{
    private const string Visitor = "somebody-with-the-key";
    private const string OwnerName = "the-owner";

    /// <summary>
    /// The first administrator is made after the sign-in started, while the person is at the service, and before each
    /// query on the accounts that the returning sign-in sends.
    /// </summary>
    [Theory]
    [InlineData(LoginKind.GitHub, true)]
    [InlineData(LoginKind.GitHub, false)]
    [InlineData(LoginKind.CustomOidc, true)]
    [InlineData(LoginKind.CustomOidc, false)]
    public async Task ASetupSignInStartedBeforeTheFirstAdministratorGetsNothingAsync(LoginKind kind, bool fromTheEnvironment)
    {
        var wrong = new List<string>();
        async Task<bool> TryAsync(string order, bool afterTheStart, bool atTheService, int? beforeQuery)
        {
            await using SignInModeScene scene = await UnclaimedAsync(kind, fromTheEnvironment);
            Task<bool>? created = null;
            string token = await StartAsync(scene, kind, null);
            if (afterTheStart)
                Assert.True(await (created = CreateOwnerAsync(scene)), "the owner could not make the first administrator");
            if (scene.Controller<AccessController>(null).GetOidcChallenge(token) is not ChallengeResult challenge)
                return true;
            if (atTheService)
                Assert.True(await (created = CreateOwnerAsync(scene)), "the owner could not make the first administrator");

            int queries = 0;
            var gate = new CleanupCommandGate
            {
                ReaderStarting = async (command, cancellationToken) =>
                {
                    if (!command.CommandText.Contains("\"UserAccounts\"", StringComparison.Ordinal) || ++queries != beforeQuery)
                        return;
                    created = CreateOwnerAsync(scene);
                    // A create that waits for the sign-in to finish must not hold it up. The second only ends the wait.
                    await Task.WhenAny(created, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken));
                }
            };
            var contexts = new TestDbContextFactory(
                new DbContextOptionsBuilder<AppDbContext>(scene.Database.Options).AddInterceptors(gate).Options);
            HttpContext callback = await ReturnAsync(scene, kind, challenge, Visitor, cookie: null, contexts);
            if (created is null)
                return false;
            // The visitor was first when the owner is refused, and the owner reads that an account exists.
            if (!await created)
                return true;

            var gained = new List<string>();
            if ((await scene.AuthenticateAsync(SessionCookieOf(callback))).Result.Succeeded)
                gained.Add("is signed in as the main administrator");
            if (scene.Access.GetLoginSettings(AccessService.LoginId(kind), setup: false)?.OwnerSubject == Visitor)
                gained.Add("is stored as the owner at the service");
            if ((await scene.LeftoverAccountsAsync()).Usernames is not [OwnerName])
                gained.Add("has an account beside the owner's");
            if (gained.Count > 0)
                wrong.Add($"{order}, the visitor {string.Join(" and ", gained)}");
            return true;
        }

        await TryAsync("first administrator made after the sign-in started", afterTheStart: true, atTheService: false, null);
        await TryAsync("first administrator made while the visitor is at the service", afterTheStart: false, atTheService: true, null);
        for (int query = 1; await TryAsync(
            $"first administrator made before account query {query} of the returning sign-in",
            afterTheStart: false, atTheService: false, query); query++)
        {
            Assert.True(query < 50, "the returning sign-in never ran out of account queries");
        }

        Assert.True(wrong.Count == 0,
            $"{kind} {(fromTheEnvironment ? "from the environment" : "saved by the visitor")}: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// The main administrator, who is signed in, connects a service at any time. Within the first hour a setup sign-in also
    /// still makes the first account when nobody else has made one.
    /// </summary>
    [Theory]
    [InlineData(LoginKind.GitHub, true, true)]
    [InlineData(LoginKind.GitHub, false, true)]
    [InlineData(LoginKind.CustomOidc, true, true)]
    [InlineData(LoginKind.CustomOidc, false, true)]
    [InlineData(LoginKind.GitHub, true, false)]
    [InlineData(LoginKind.GitHub, false, false)]
    [InlineData(LoginKind.CustomOidc, true, false)]
    [InlineData(LoginKind.CustomOidc, false, false)]
    public async Task ASetupSignInOfTheOwnerStillCompletesAsync(LoginKind kind, bool fromTheEnvironment, bool ownerExists)
    {
        await using SignInModeScene scene = await UnclaimedAsync(kind, fromTheEnvironment);
        UserSession? session = null;
        string? cookie = null;
        if (ownerExists)
        {
            Assert.True(await CreateOwnerAsync(scene), "the owner could not make the first administrator");
            await using AppDbContext context = await scene.Database.Factory.CreateDbContextAsync();
            var browser = new DefaultHttpContext { RequestServices = scene.App };
            (string RawToken, UserSession Session) signedIn =
                await scene.Sessions.CreateAccountSessionAsync(browser, await context.UserAccounts.SingleAsync());
            scene.Sessions.SetSessionCookie(browser, signedIn.RawToken, signedIn.Session.ExpiresAtUtc);
            session = signedIn.Session;
            cookie = SessionCookieOf(browser);
        }

        string token = await StartAsync(scene, kind, session);
        ChallengeResult challenge = Assert.IsType<ChallengeResult>(scene.Controller<AccessController>(session).GetOidcChallenge(token));
        HttpContext callback = await ReturnAsync(scene, kind, challenge, "owner-at-the-service", cookie, scene.Database.Factory);

        Assert.Contains("loginTest=success", callback.Response.Headers.Location.ToString(), StringComparison.Ordinal);
        Assert.Equal("owner-at-the-service",
            scene.Access.GetLoginSettings(AccessService.LoginId(kind), setup: false)?.OwnerSubject);
        Assert.True((await scene.AuthenticateAsync(SessionCookieOf(callback))).Result.Succeeded, "the owner is not signed in");
        string username = Assert.Single((await scene.LeftoverAccountsAsync()).Usernames);
        if (ownerExists)
            Assert.Equal(OwnerName, username);
    }

    /// <summary>
    /// Sign-in on, no account and a service that waits for its setup sign-in: one the environment completes, or one saved
    /// with the API key alone.
    /// </summary>
    private static async Task<SignInModeScene> UnclaimedAsync(LoginKind kind, bool fromTheEnvironment)
    {
        AccessSetupRequest request = ExternalSignInDatabaseOutageTests.SetupRequest(kind, clientId: "client");
        var settings = new Dictionary<string, string?>();
        if (fromTheEnvironment)
        {
            string section = $"Security:{NewCredentialsKeepTheAllowedUsersTests.SectionOf(kind)}";
            settings[$"{section}:ClientId"] = request.Login!.ClientId;
            settings[$"{section}:ClientSecret"] = request.Login.ClientSecret;
            settings[$"{section}:Authority"] = request.Login.Authority;
        }
        SignInModeScene scene = await SignInModeScene.CreateAsync(settings, access =>
        {
            access.Mode = AccountMode.ApiKeyPassword;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });
        if (!fromTheEnvironment)
        {
            request.ApiKey = scene.ApiKey.GetApiKey();
            Assert.IsType<OkObjectResult>((await scene.Controller<AccessController>(null).SetUpAsync(request)).Result);
        }
        return scene;
    }

    /// <summary>Starts the setup sign-in with the API key and gives the token of the link to the service.</summary>
    private static async Task<string> StartAsync(SignInModeScene scene, LoginKind kind, UserSession? caller)
    {
        AccessController controller = scene.Controller<AccessController>(caller);
        controller.Request.Host = new HostString("localhost");
        ActionResult<OidcStartResponse> started = await controller.StartLoginAsync(new LoginStartRequest
        {
            LoginId = AccessService.LoginId(kind),
            ApiKey = scene.ApiKey.GetApiKey(),
            Setup = true
        });
        string url = Assert.IsType<OidcStartResponse>(Assert.IsType<OkObjectResult>(started.Result).Value).Url;
        return Uri.UnescapeDataString(url[(url.IndexOf("token=", StringComparison.Ordinal) + 6)..]);
    }

    /// <summary>The service sends the browser back with this identity.</summary>
    private static Task<HttpContext> ReturnAsync(
        SignInModeScene scene, LoginKind kind, ChallengeResult challenge, string subject, string? cookie, IDbContextFactory<AppDbContext> contexts)
        => ExternalSignInDatabaseOutageTests.CallbackAsync(
            kind,
            scene.Access,
            ActivatorUtilities.CreateInstance<ExternalSignInService>(scene.App, contexts),
            challenge.Properties!,
            scene.App,
            cookie,
            subject: subject);

    /// <summary>Asks for the first administrator with the API key.</summary>
    internal static async Task<bool> CreateOwnerAsync(SignInModeScene scene)
        => (await scene.Controller<AccountSetupController>(null).CreateFirstAdminAsync(new AccountCredentialsRequest
        {
            Username = OwnerName,
            Password = "Correct-Horse-9",
            ApiKey = scene.ApiKey.GetApiKey()
        })).Result is OkObjectResult;

    /// <summary>The session cookie an answer wrote, or an empty text.</summary>
    internal static string SessionCookieOf(HttpContext answered)
        => answered.Response.Headers.SetCookie.ToString().Split(';')[0];
}
