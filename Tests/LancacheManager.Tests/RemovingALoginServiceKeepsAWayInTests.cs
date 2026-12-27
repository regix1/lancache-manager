using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// Removing a sign-in service never leaves an installation without a way to sign in. The mode in use can come from
/// <c>Security__SignInMode</c> and differ from the saved one, and that variable can be taken away later, so the rule
/// is checked for every saved mode under every mode of the environment, and again after a start without variables.
/// </summary>
// The scenes with accounts write the process-wide shared session, so this runs with the other classes that touch it.
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class RemovingALoginServiceKeepsAWayInTests : IDisposable
{
    private const string Password = "Correct-horse-battery-7";
    private const string GoogleIssuer = "https://accounts.google.com";
    private const string GoogleMember = "google-member";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-remove-login-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    /// <summary>
    /// The last service stays while single sign-on is in use, as the dialog says, and can go in every other mode.
    /// One of two services can always go.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void TheModeInUseDecidesWhetherTheLastServiceCanGo(int services)
    {
        var wrong = new List<string>();
        int cases = 0;
        foreach (var (saved, environment) in EveryPairOfModes())
        {
            cases++;
            string name = $"saved {Name(saved)}, environment {Name(environment)}";
            string install = NewInstall(saved, services);
            AccessService access = StateTestMethods.NewAccessService(install, Mode(environment));
            AccountMode inUse = access.GetMode();

            bool refused = TryRemove(access);

            bool mustStay = services == 1 && UsesSingleSignOn(inUse);
            if (refused != mustStay)
            {
                wrong.Add($"{name}: {inUse} is in use and the {(services == 1 ? "only" : "first of two")} service "
                    + (refused ? "could not be removed" : "was removed"));
            }
            wrong.AddRange(LockedOut(access).Select(problem => $"{name}: {problem}"));

            AccessService later = StateTestMethods.NewAccessService(install);
            wrong.AddRange(LockedOut(later).Select(problem => $"{name}, after the variable is gone: {problem}"));
            AccountMode laterMode = later.GetMode();
            if (laterMode == AccountMode.Unauthenticated && saved != AccountMode.Unauthenticated)
            {
                wrong.Add($"{name}, after the variable is gone: the server is open to everybody");
            }
            // A saved mode that still works is kept.
            if ((services == 2 || refused || !UsesSingleSignOn(saved)) && laterMode != (saved ?? AccountMode.ApiKeyPassword))
            {
                wrong.Add($"{name}, after the variable is gone: {laterMode} runs in place of the saved mode");
            }
        }

        Assert.True(cases > 0, "no pair of modes was checked");
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {cases} pairs of modes: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// The second service comes from the environment and goes with its variables, so the stored one is the last that
    /// a start without them finds.
    /// </summary>
    [Fact]
    public void AServiceOfTheEnvironmentIsNoReasonToLockTheInstallationLater()
    {
        var wrong = new List<string>();
        int cases = 0;
        foreach (var (saved, environment) in EveryPairOfModes())
        {
            cases++;
            string install = NewInstall(saved, services: 1);
            AccessService access = StateTestMethods.NewAccessService(install,
            [
                .. Mode(environment),
                ("Security:Google:ClientId", "google-client"),
                ("Security:Google:ClientSecret", "google-secret")
            ]);
            Assert.Equal(["github", "google"], access.GetLoginServices().Select(service => service.Id).Order());

            string outcome = TryRemove(access) ? "refused" : "removed";

            string name = $"saved {Name(saved)}, environment {Name(environment)}, the stored service {outcome}";
            wrong.AddRange(LockedOut(access).Select(problem => $"{name}: {problem}"));
            wrong.AddRange(LockedOut(StateTestMethods.NewAccessService(install)).Select(problem => $"{name}, after the variables are gone: {problem}"));
        }

        Assert.True(cases > 0, "no pair of modes was checked");
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {cases} pairs of modes: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// Setup was finished through a service that only variables supply, and the variables are gone at the next start,
    /// although nobody removed a service. The sign-in page is then told that the main administrator has a password, set
    /// before, or by the host's recovery script because single sign-on left the account without one, and it signs in.
    /// </summary>
    [Theory]
    [InlineData(AccountMode.Oidc, true)]
    [InlineData(AccountMode.ApiKeyOidc, true)]
    [InlineData(AccountMode.Oidc, false)]
    [InlineData(AccountMode.ApiKeyOidc, false)]
    public async Task TheMainAdministratorCanSignInOnceTheVariablesOfTheOnlyServiceAreGoneAsync(AccountMode mode, bool modeFromEnvironment)
    {
        var wrong = new List<string>();
        foreach (bool passwordSetBefore in new[] { true, false })
        {
            var (installation, owner) = await SetUpThroughTheEnvironmentAsync(mode, modeFromEnvironment);
            await using SignInModeScene before = installation;
            var credentials = new AccountCredentialsRequest { Username = "owner", Password = Password, ApiKey = before.ApiKey.GetApiKey() };
            if (passwordSetBefore)
            {
                UserSession? session = await before.Sessions.GetSessionByIdAsync(owner.SessionId);
                ActionResult<MessageResponse> set = await before.Controller<AccountSetupController>(session)
                    .SetMainAdminPasswordAsync(credentials, before.App.GetRequiredService<AccountLockout>());
                Assert.IsType<OkObjectResult>(set.Result);
            }

            await using SignInModeScene later = before.Restart(new Dictionary<string, string?>());
            await later.StartAsync();
            if (!passwordSetBefore)
            {
                await using AppDbContext read = await later.Database.Factory.CreateDbContextAsync();
                credentials.Username = (await read.UserAccounts.SingleAsync(account => account.IsMainAdmin)).Username;
                Assert.True(later.App.GetRequiredService<AccountClaimWindow>().OpenRecovery());
                ActionResult<MessageResponse> recovered = await later.Controller<AccountSetupController>(null)
                    .RecoverMainAdminPasswordAsync(credentials, later.Sessions, later.App.GetRequiredService<AccountLockout>());
                Assert.IsType<OkObjectResult>(recovered.Result);
            }

            string name = passwordSetBefore ? "password set before" : "password set by the recovery script";
            ActionResult<AuthStatusResponse> answer = await later.Controller<AuthController>(null)
                .GetStatusAsync(AuthStatusSessionCookieTests._antiforgeryToken);
            AuthStatusResponse page = Assert.IsType<AuthStatusResponse>(Assert.IsType<OkObjectResult>(answer.Result).Value);
            // The page can offer the main administrator a password only when the status says there is one.
            if (page.LoginServices.Count != 0 || !page.OwnerPasswordEnabled)
            {
                wrong.Add($"{name}: the sign-in page is told of {page.LoginServices.Count} services and "
                    + (page.OwnerPasswordEnabled ? "a password" : "no password") + " of the main administrator");
            }
            if (!await SignsInAsync(later, credentials.Username, Password, credentials.ApiKey))
            {
                wrong.Add($"{name}: the server refuses the main administrator's own credentials");
            }
        }

        Assert.True(wrong.Count == 0, $"setup finished in {mode}, then the variables were removed: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// Whoever could not sign in while the variables were set cannot sign in after they are gone either. Each person
    /// tries on both sides of the restart, so a case that proves nothing shows.
    /// </summary>
    [Theory]
    [InlineData(AccountMode.Oidc, true)]
    [InlineData(AccountMode.ApiKeyOidc, true)]
    [InlineData(AccountMode.Oidc, false)]
    [InlineData(AccountMode.ApiKeyOidc, false)]
    public async Task NobodyNewCanSignInOnceTheVariablesOfTheOnlyServiceAreGoneAsync(AccountMode mode, bool modeFromEnvironment)
    {
        var (installation, _) = await SetUpThroughTheEnvironmentAsync(mode, modeFromEnvironment);
        await using SignInModeScene before = installation;
        UserAccount withPassword = SignInModeScene.Account(Guid.NewGuid(), "local-user", SessionType.User, mainAdmin: false);
        withPassword.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(withPassword, Password);
        UserAccount disabled = SignInModeScene.Account(Guid.NewGuid(), "disabled-user", SessionType.User, mainAdmin: false);
        disabled.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(disabled, Password);
        disabled.IsDisabled = true;
        await before.SeedAsync(withPassword, disabled);
        await using AppDbContext read = await before.Database.Factory.CreateDbContextAsync();
        string owner = (await read.UserAccounts.SingleAsync(account => account.IsMainAdmin)).Username;
        string key = before.ApiKey.GetApiKey();

        var gotIn = new List<string>();
        async Task EverybodyTriesAsync(string when, SignInModeScene process)
        {
            if (!process.Access.IsAuthenticationEnabled() || !process.Sessions.IsAuthenticationEnabled())
                gotIn.Add($"{when}: everybody, because sign-in is off");
            if (await SignsInAsync(process, owner, "", key))
                gotIn.Add($"{when}: somebody with the key and the main administrator's name, who has no password");
            if (await SignsInAsync(process, "", "", key))
                gotIn.Add($"{when}: somebody with the key alone");
            if (await SignsInAsync(process, withPassword.Username, Password, key))
                gotIn.Add($"{when}: a user whose local password single sign-on does not accept");
            if (await SignsInAsync(process, withPassword.Username, Password, ""))
                gotIn.Add($"{when}: a user with a local password and no key");
            if (await SignsInAsync(process, disabled.Username, Password, key))
                gotIn.Add($"{when}: a user whose account is disabled");
            var claim = new AccountCredentialsRequest { Username = owner, Password = Password, ApiKey = key };
            AccountSetupController setup = process.Controller<AccountSetupController>(null);
            if ((await setup.CreateFirstAdminAsync(claim)).Result is OkObjectResult)
                gotIn.Add($"{when}: somebody who claimed the installation with the key");
            ActionResult<MessageResponse> recovered = await setup.RecoverMainAdminPasswordAsync(
                claim, process.Sessions, process.App.GetRequiredService<AccountLockout>());
            if (recovered.Result is OkObjectResult)
                gotIn.Add($"{when}: somebody who reset the main administrator's password without the recovery script");
        }

        long revision = Assert.IsType<OidcSettings>(before.Access.GetLoginSettings("google", setup: false)).Revision;
        bool AllowedThroughGoogle(SignInModeScene process)
            => process.Access.IdentityAllowed("google", revision, setup: false, ownerOnly: false, GoogleIssuer, GoogleMember);

        await EverybodyTriesAsync("with the variables", before);
        Assert.True(AllowedThroughGoogle(before), "the user the variables allow is refused while they are set, so this case proves nothing");
        await using SignInModeScene later = before.Restart(new Dictionary<string, string?>());
        await later.StartAsync();
        await EverybodyTriesAsync("without the variables", later);
        if (AllowedThroughGoogle(later))
            gotIn.Add("without the variables: a user of the service that is gone");

        Assert.True(gotIn.Count == 0, $"setup finished in {mode}, then the variables were removed: {string.Join("; ", gotIn)}");
    }

    /// <summary>
    /// A setup the main administrator finished through Google, which is known from variables alone. The mode comes from
    /// a variable too, or was picked on the page.
    /// </summary>
    private static async Task<(SignInModeScene Installation, ExternalSignInResult Owner)> SetUpThroughTheEnvironmentAsync(
        AccountMode mode, bool modeFromEnvironment)
    {
        var variables = new Dictionary<string, string?>
        {
            ["Security:Google:ClientId"] = "google-client",
            ["Security:Google:ClientSecret"] = "google-secret",
            ["Security:Google:AllowedSubjects"] = GoogleMember
        };
        if (modeFromEnvironment)
            variables["Security:SignInMode"] = mode.ToString();
        SignInModeScene installation = await SignInModeScene.CreateAsync(variables, _ => { });
        ExternalSignInService signIns = SocialLoginTests.NewSignIns(installation.Access, installation.Database.Factory, installation.Sessions);
        OidcSettings google = Assert.IsType<OidcSettings>(installation.Access.GetLoginSettings("google", setup: true));
        ExternalSignInResult owner = Assert.IsType<ExternalSignInResult>(
            await signIns.TryCreateSessionAsync(
                google, owner: true, GoogleIssuer, "owner-subject", new DefaultHttpContext(), setup: true));
        if (modeFromEnvironment)
        {
            Assert.True(await signIns.CompleteSetupAsync(
                owner,
                () => installation.Access.PromotePendingLogin("google", google.Revision, GoogleIssuer, "owner-subject", owner.AccountId)));
        }
        else
        {
            installation.Access.Apply(new AccessSetupRequest { Mode = mode, ApiKey = "checked-by-controller" }, owner.AccountId);
        }
        Assert.Equal(mode, installation.Access.GetMode());
        Assert.False(installation.Access.IsSetupRequired());
        return (installation, owner);
    }

    internal static async Task<bool> SignsInAsync(SignInModeScene process, string username, string password, string apiKey)
    {
        ActionResult<LoginResponse> answer = await process.Controller<AuthController>(null)
            .LoginAsync(new LoginRequest { Username = username, Password = password, ApiKey = apiKey });
        return answer.Result is OkObjectResult;
    }

    private static IEnumerable<(AccountMode? Saved, AccountMode? Environment)> EveryPairOfModes()
    {
        AccountMode?[] modes = [null, .. Enum.GetValues<AccountMode>()];
        return modes.SelectMany(saved => modes.Select(environment => (saved, environment)));
    }

    /// <summary>A finished installation with one or two sign-in services stored, each complete and tested.</summary>
    private string NewInstall(AccountMode? saved, int services)
    {
        string install = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        StateTestMethods.CreateStateService(install).UpdateAccess(access =>
        {
            access.Mode = saved;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
            access.Logins.Add(Service("github", LoginKind.GitHub));
            if (services == 2)
                access.Logins.Add(Service("google", LoginKind.Google));
        });
        return install;
    }

    private static OidcSettings Service(string id, LoginKind kind) => new()
    {
        Id = id,
        Kind = kind,
        ClientId = $"{id}-client",
        ClientSecret = "secret",
        DisplayName = id
    };

    private static (string Key, string? Value)[] Mode(AccountMode? environment)
        => environment is null ? [] : [("Security:SignInMode", environment.ToString())];

    /// <summary>Removes the stored GitHub service. True when the removal was refused.</summary>
    private static bool TryRemove(AccessService access)
    {
        try
        {
            Assert.True(access.RemoveLogin("github"));
            return false;
        }
        catch (ConflictException)
        {
            Assert.Contains(access.GetLoginServices(), service => service.Id == "github");
            return true;
        }
    }

    private static IEnumerable<string> LockedOut(AccessService access)
        => UsesSingleSignOn(access.GetMode()) && access.GetLoginServices().Count == 0
            ? [$"{access.GetMode()} is in use with no sign-in service, so the sign-in page offers no way in"]
            : [];

    private static bool UsesSingleSignOn(AccountMode? mode) => mode is AccountMode.Oidc or AccountMode.ApiKeyOidc;

    private static string Name(AccountMode? mode) => mode?.ToString() ?? "not set";
}
