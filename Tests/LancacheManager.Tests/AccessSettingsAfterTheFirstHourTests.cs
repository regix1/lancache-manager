using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// An installation with sign-in on and no account belongs to nobody yet. For an hour after a start the API key alone
/// may set it up. After that hour a leaked key is not enough: it neither switches sign-in off, nor opens the hour
/// again, nor makes its holder the first administrator, with a password or through single sign-on, in any number of
/// requests. A restart opens the hour again. With sign-in off every browser is an administrator already, so turning it
/// on works at any time and opens the hour for the first account.
/// </summary>
// The switches touch the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AccessSettingsAfterTheFirstHourTests
{
    private const string DatabasePending = "Runtime:DatabaseSetupPending";
    private static readonly AccountMode[] _modes = Enum.GetValues<AccountMode>();

    /// <summary>
    /// A finished setup, one that waits for its access step, and one whose database is still to be set up, which the
    /// open hour lets point at another database.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task AfterTheHourTheKeyAloneChangesNothingAsync(bool setupFinished, bool databasePending)
    {
        await using SignInModeScene scene = await SignInModeScene.CreateAsync(
            databasePending ? new Dictionary<string, string?> { [DatabasePending] = "true" } : new Dictionary<string, string?>(),
            _ => { });
        List<AccountMode[]> attempts =
        [
            .. _modes.Select(mode => new[] { mode }),
            .. _modes.SelectMany(first => _modes.Select(second => new[] { first, second }))
        ];

        var wrong = new List<string>();
        foreach (AccountMode[] attempt in attempts)
        {
            scene.State.UpdateAccess(access =>
            {
                access.Mode = setupFinished ? AccountMode.ApiKeyPassword : null;
                access.SetupVersion = setupFinished ? AccessSettings.RequiredSetupVersion : 0;
                access.PendingOidc = null;
                access.PendingMode = null;
                access.Logins.Clear();
            });
            await using (AppDbContext context = await scene.Database.Factory.CreateDbContextAsync())
                await context.UserAccounts.ExecuteDeleteAsync();
            scene.App.GetRequiredService<AccountClaimWindow>().Expire();
            Assert.True(scene.Access.IsAuthenticationEnabled(), "sign-in is off before the attempt, so the test proves nothing");

            var gained = new List<string>();
            foreach (AccountMode mode in attempt)
            {
                await SaveAsync(scene, mode);
                gained.AddRange(await GainedAsync(scene, mode));
                if (gained.Count > 0)
                    break;
            }
            if (gained.Count > 0)
                wrong.Add($"[{string.Join(", then ", attempt)}] {string.Join(" and ", gained)}");
        }

        Assert.True(wrong.Count == 0,
            $"after the hour, with the API key alone, {wrong.Count} of {attempts.Count} attempts gained something: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// The hour ended before anybody made an account. A restart opens it again, and within it the key saves every mode,
    /// one after the other.
    /// </summary>
    [Fact]
    public async Task ARestartOpensTheHourForTheSettingsAgainAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        installation.App.GetRequiredService<AccountClaimWindow>().Expire();
        await using SignInModeScene restarted = installation.Restart(new Dictionary<string, string?>());
        await restarted.StartAsync();

        foreach (AccountMode mode in new[]
        {
            AccountMode.Password, AccountMode.ApiKeyPassword, AccountMode.Unauthenticated, AccountMode.Password,
            AccountMode.Unauthenticated, AccountMode.ApiKeyPassword
        })
        {
            ActionResult<AccessSetupResponse>? saved = await SaveAsync(restarted, mode);
            Assert.True(saved?.Result is OkObjectResult, $"saving {mode} was answered {FullDiskDeleteRoutesTests.Describe(saved?.Result)}");
            Assert.Equal(mode, restarted.Access.GetMode());
        }
        foreach (AccountMode mode in new[] { AccountMode.Oidc, AccountMode.ApiKeyOidc })
        {
            await SaveAsync(restarted, mode);
            Assert.True(await StartsSetupSignInAsync(restarted), $"the test sign-in of a service saved for {mode} does not start");
        }
    }

    /// <summary>
    /// Sign-in was switched off long ago, which deleted every account. The hour is over, in the same process or in one
    /// started since.
    /// </summary>
    [Theory]
    [InlineData(AccountMode.Password, false)]
    [InlineData(AccountMode.Password, true)]
    [InlineData(AccountMode.ApiKeyPassword, false)]
    [InlineData(AccountMode.ApiKeyPassword, true)]
    [InlineData(AccountMode.Oidc, false)]
    [InlineData(AccountMode.Oidc, true)]
    public async Task TheOwnerStillTurnsSignInOnAfterTheHourAsync(AccountMode mode, bool restartedSince)
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner);
        UserSession session = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
        ActionResult<AccessSetupResponse> off = await installation.Controller<AccessController>(session)
            .SetUpAsync(installation.UnauthenticatedSwitchRequest(accountCount: 1));
        Assert.IsType<OkObjectResult>(off.Result);

        SignInModeScene? restarted = restartedSince ? installation.Restart(new Dictionary<string, string?>()) : null;
        try
        {
            SignInModeScene scene = restarted ?? installation;
            if (restartedSince)
                await scene.StartAsync();
            scene.App.GetRequiredService<AccountClaimWindow>().Expire();

            ActionResult<AccessSetupResponse>? on = await SaveAsync(scene, mode);

            Assert.True(on?.Result is OkObjectResult, $"turning sign-in on was answered {FullDiskDeleteRoutesTests.Describe(on?.Result)}");
            if (mode == AccountMode.Oidc)
            {
                // The owner's test sign-in turns sign-in on and makes the first account.
                Assert.True(await StartsSetupSignInAsync(scene), "the owner's test sign-in does not start");
                Assert.Contains("loginTest=success", await SetupSignInAsync(scene, "owner"), StringComparison.Ordinal);
            }
            else
            {
                Assert.True(await SetupSignInMeetsTheFirstAdministratorTests.CreateOwnerAsync(scene), "the first administrator cannot be created after sign-in was turned on");
            }
            Assert.Equal(mode, scene.Access.GetMode());
            Assert.Single((await scene.LeftoverAccountsAsync()).Usernames);
        }
        finally
        {
            if (restarted is not null) await restarted.DisposeAsync();
        }
    }

    /// <summary>
    /// The first account can come from a setup sign-in too: through a service the environment completes, or through one
    /// saved within the hour that still waits for its test sign-in. Both routes that start it are tried.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AfterTheHourTheKeyAloneMakesNoFirstAdministratorThroughSingleSignOnAsync(bool fromTheEnvironment, bool olderRoute)
    {
        await using SignInModeScene scene = await UnclaimedWithAServiceAsync(fromTheEnvironment);
        if (!fromTheEnvironment)
            Assert.IsType<OkObjectResult>((await SaveAsync(scene, AccountMode.Oidc))?.Result);
        scene.App.GetRequiredService<AccountClaimWindow>().Expire();

        bool started = await StartsSetupSignInAsync(scene, olderRoute);
        if (started)
            await SetupSignInAsync(scene, "somebody-with-the-key");

        List<string> accounts = (await scene.LeftoverAccountsAsync()).Usernames;
        Assert.True(!started && accounts.Count == 0,
            $"after the hour, with the API key alone, the setup sign-in {(started ? "started" : "was refused")} and "
            + (accounts.Count == 0 ? "no account exists" : "its identity is the main administrator"));
    }

    /// <summary>What the check of the hour leaves alone: the open hour, and the main administrator, who is signed in.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ASetupSignInStillStartsWithinTheHourAndForTheMainAdministratorAsync(bool fromTheEnvironment, bool ownerAfterTheHour)
    {
        await using SignInModeScene scene = await UnclaimedWithAServiceAsync(fromTheEnvironment);
        if (!fromTheEnvironment)
            Assert.IsType<OkObjectResult>((await SaveAsync(scene, AccountMode.Oidc))?.Result);
        UserSession? session = null;
        string? cookie = null;
        if (ownerAfterTheHour)
        {
            UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
            await scene.SeedAsync(owner);
            (string token, session) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
            cookie = $"LancacheManager.Session={token}";
            scene.App.GetRequiredService<AccountClaimWindow>().Expire();
        }

        Assert.True(await StartsSetupSignInAsync(scene, session: session), "the setup sign-in does not start");
        Assert.Contains("loginTest=success", await SetupSignInAsync(scene, "owner", cookie), StringComparison.Ordinal);
        Assert.Single((await scene.LeftoverAccountsAsync()).Usernames);
    }

    /// <summary>
    /// An environment that names the owner has decided who that is, so a setup sign-in within the hour takes that
    /// identity and no other.
    /// </summary>
    [Theory]
    [InlineData("the-named-owner", true)]
    [InlineData("somebody-with-the-key", false)]
    public async Task ASetupSignInTakesOnlyTheOwnerTheEnvironmentNamesAsync(string subject, bool accepted)
    {
        await using SignInModeScene scene = await UnclaimedWithAServiceAsync(
            fromTheEnvironment: true, ("Security:GitHub:OwnerSubject", "the-named-owner"));

        string location = await SetupSignInAsync(scene, subject);

        int accounts = (await scene.LeftoverAccountsAsync()).Usernames.Count;
        Assert.True(accounts == (accepted ? 1 : 0),
            $"the setup sign-in of {subject} ended at {location} and left {accounts} main administrators, though the environment names the owner");
    }

    /// <summary>Sign-in on, a finished setup, no account and, from the environment, a complete GitHub service.</summary>
    private static Task<SignInModeScene> UnclaimedWithAServiceAsync(bool fromTheEnvironment, params (string Key, string Value)[] more)
    {
        var settings = new Dictionary<string, string?>();
        if (fromTheEnvironment)
        {
            settings["Security:GitHub:ClientId"] = "client";
            settings["Security:GitHub:ClientSecret"] = "secret";
        }
        foreach ((string key, string value) in more)
            settings[key] = value;
        return SignInModeScene.CreateAsync(settings, access =>
        {
            access.Mode = AccountMode.ApiKeyPassword;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });
    }

    /// <summary>
    /// GitHub answers the setup sign-in with this identity, in a browser that holds <paramref name="cookie"/> when it is
    /// signed in. Returns where the browser goes next.
    /// </summary>
    private static async Task<string> SetupSignInAsync(SignInModeScene scene, string subject, string? cookie = null)
    {
        OidcSettings login = Assert.IsType<OidcSettings>(scene.Access.GetLoginSettings("github", setup: true));
        AuthenticationProperties properties = ExternalSignInDatabaseOutageTests.Transaction("github", login.Revision, setup: true);
        properties.Items["access_sign_in_off"] = scene.Access.IsAuthenticationEnabled() ? "false" : "true";
        HttpContext callback = await ExternalSignInDatabaseOutageTests.CallbackAsync(LoginKind.GitHub, scene.Access,
            ActivatorUtilities.CreateInstance<ExternalSignInService>(scene.App), properties, scene.App, cookie, subject: subject);
        return callback.Response.Headers.Location.ToString();
    }

    /// <summary>What the holder of the key has now that sign-in and the hour kept from them.</summary>
    private static async Task<List<string>> GainedAsync(SignInModeScene scene, AccountMode mode)
    {
        var gained = new List<string>();
        if (!scene.Access.IsAuthenticationEnabled())
            gained.Add("sign-in is off");
        if (scene.App.GetRequiredService<AccountClaimWindow>().IsOpen)
            gained.Add("the hour is open again");
        if (await SetupSignInMeetsTheFirstAdministratorTests.CreateOwnerAsync(scene))
            gained.Add("they are the first administrator");
        if (mode is AccountMode.Oidc or AccountMode.ApiKeyOidc && await StartsSetupSignInAsync(scene))
            gained.Add("a service of their own signs them in as the owner");
        return gained;
    }

    /// <summary>
    /// Saves the mode with the API key and no session, with a sign-in service where the mode needs one. Null when the
    /// settings themselves were refused.
    /// </summary>
    private static async Task<ActionResult<AccessSetupResponse>?> SaveAsync(SignInModeScene scene, AccountMode mode)
    {
        AccessSetupRequest request = mode is AccountMode.Oidc or AccountMode.ApiKeyOidc
            ? ExternalSignInDatabaseOutageTests.SetupRequest(LoginKind.GitHub, clientId: "own-client")
            : new AccessSetupRequest { Mode = mode };
        request.Mode = mode;
        request.ApiKey = scene.ApiKey.GetApiKey();
        request.AcknowledgeUnauthenticated = mode == AccountMode.Unauthenticated;
        try
        {
            return await scene.Controller<AccessController>(null).SetUpAsync(request);
        }
        catch (ValidationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Asks for a setup sign-in with the API key, on <paramref name="session"/> when there is one, through the route the
    /// page uses or the older one that names no service.
    /// </summary>
    private static async Task<bool> StartsSetupSignInAsync(SignInModeScene scene, bool olderRoute = false, UserSession? session = null)
    {
        AccessController controller = scene.Controller<AccessController>(session);
        string apiKey = scene.ApiKey.GetApiKey();
        ActionResult<OidcStartResponse> answer = olderRoute
            ? await controller.StartOidcAsync(new OidcStartRequest { ApiKey = apiKey, Setup = true })
            : await controller.StartLoginAsync(new LoginStartRequest { LoginId = "github", ApiKey = apiKey, Setup = true });
        return answer.Result is OkObjectResult;
    }
}
