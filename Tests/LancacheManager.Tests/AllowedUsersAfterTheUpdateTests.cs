using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using LancacheManager.Controllers;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// Release 1.10.7 stored a sign-in service without the address its people were allowed at. At the update that row must
/// not carry a person of the old service over to another one that allows the same ID, and it must not shut out the
/// people of a service that is still the same.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AllowedUsersAfterTheUpdateTests
{
    internal const string Person = "person-subject";
    // The owner's ID in the row that SignInWhileItsAccountIsDeletedTests.Service makes.
    internal const string Owner = "owner";
    private const string Address = SignInWhileItsAccountIsDeletedTests.Address;
    internal const string Elsewhere = "https://elsewhere.example.test";
    // A service can be reached at one address and name another in its tokens.
    internal const string PublicName = "https://public-name.example.test";
    private const string AuthorityVariable = "Security:Oidc:Authority";
    private const string ListVariable = "Security:Oidc:AllowedSubjects";

    /// <summary>
    /// The update comes with a list in a variable that names the same ID. When the address in the variable is another
    /// one now, that ID is somebody else's.
    /// </summary>
    [Theory]
    [InlineData(true, Address, true)]
    [InlineData(true, PublicName, true)]
    [InlineData(false, Address, true)]
    [InlineData(true, Address, false)]
    [InlineData(true, PublicName, false)]
    [InlineData(false, Address, false)]
    public async Task APersonOfTheOldServiceIsOutWhenTheVariablesNameAnotherAsync(bool addressTyped, string issuer, bool moved)
    {
        (SignInModeScene scene, UserAccount owner, UserAccount person) = await InstallationOf1107Async(addressTyped, issuer);
        await using SignInModeScene release = scene;
        string session = await SessionTokenAsync(scene, person);

        await using SignInModeScene updated = scene.Restart(new Dictionary<string, string?>
        {
            [AuthorityVariable] = moved ? Elsewhere : Address,
            [ListVariable] = Person
        });
        await updated.StartAsync();

        bool signedIn = await updated.Sessions.ValidateSessionAsync(session) is not null;
        UserSession administrator = (await updated.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
        ActionResult<MessageResponse> deleted =
            await updated.Controller<AccountsController>(administrator).DeleteAccountAsync(person.Id);

        var wrong = new List<string>();
        if (signedIn == moved)
            wrong.Add($"the person of the old service is {(signedIn ? "still signed in" : "signed out")}");
        // An account the variables still allow is not deleted, because the next sign-in would make it again.
        if (deleted.Result is OkObjectResult != moved)
            wrong.Add($"the administrator's delete of that account is answered {FullDiskDeleteRoutesTests.Describe(deleted.Result)}");
        Assert.True(wrong.Count == 0,
            $"the service {(moved ? "moved" : "is the same")} at the update: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// Nothing changes at the update, and the service names another issuer than its address, so the row alone does not
    /// say that it is still the same service. The first person who comes back from it shows that.
    /// </summary>
    [Theory]
    [InlineData(Owner)]
    [InlineData(Person)]
    public async Task TheListIsInForceAfterTheFirstSignInAtTheSameServiceAsync(string first)
    {
        (SignInModeScene scene, UserAccount owner, UserAccount person) = await InstallationOf1107Async(addressTyped: false, PublicName);
        await using SignInModeScene release = scene;
        // Both browsers still send the session cookie they got before the update.
        string ownerCookie = $"LancacheManager.Session={await SessionTokenAsync(scene, owner)}";
        string? personCookie = $"LancacheManager.Session={await SessionTokenAsync(scene, person)}";
        var variables = new Dictionary<string, string?> { [AuthorityVariable] = Address };
        await using SignInModeScene updated = scene.Restart(variables);
        await updated.StartAsync();

        var wrong = new List<string>();
        if (first == Owner)
        {
            if ((await ComeBackAsync(updated, PublicName, Owner, ownerCookie)).Refused is { } refusal)
                wrong.Add($"the owner is refused: {refusal}");
        }
        else
        {
            // Whether this first try already ends signed in is not said here; the next one has to.
            personCookie = (await ComeBackAsync(updated, PublicName, Person, personCookie)).Cookie;
        }

        (string? refused, personCookie) = await ComeBackAsync(updated, PublicName, Person, personCookie);
        if (refused is not null)
            wrong.Add($"a person on the list is refused: {refused}");

        await using SignInModeScene restarted = updated.Restart(variables);
        await restarted.StartAsync();
        if ((await ComeBackAsync(restarted, PublicName, Person, personCookie)).Refused is { } later)
            wrong.Add($"a person on the list is refused after another restart: {later}");
        if ((await restarted.LeftoverAccountsAsync()).Usernames.Count != 2)
            wrong.Add("the person signs in to a second account");

        Assert.True(wrong.Count == 0, $"nothing changed at the update, and the {first} signed in first: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// Before anybody signed in after the update, the administrator saves new credentials for the service. The page
    /// shows no list then, so the save names none, and the stored list has to outlive it. The sign-in that finishes the
    /// save tells whether it is still the same service.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheListOutlivesASaveBeforeTheFirstSignInAtTheSameServiceAsync(bool moved)
    {
        (SignInModeScene scene, UserAccount owner, UserAccount person) = await InstallationOf1107Async(addressTyped: false, PublicName);
        await using SignInModeScene release = scene;
        string? personCookie = $"LancacheManager.Session={await SessionTokenAsync(scene, person)}";
        string issuer = moved ? Elsewhere : PublicName;
        var variables = new Dictionary<string, string?> { [AuthorityVariable] = moved ? Elsewhere : Address };
        await using SignInModeScene updated = scene.Restart(variables);
        await updated.StartAsync();
        (string token, UserSession administrator) =
            await updated.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner, SignInMethod.External);

        ActionResult<AccessSetupResponse> saved = await updated.Controller<AccessController>(administrator).SetUpAsync(
            new AccessSetupRequest
            {
                Mode = AccountMode.Oidc,
                ApiKey = updated.ApiKey.GetApiKey(),
                Login = new LoginSetupRequest { Kind = LoginKind.CustomOidc, ClientId = "client", ClientSecret = "new-secret" }
            });
        Assert.IsType<OkObjectResult>(saved.Result);
        var wrong = new List<string>();
        if (!moved && updated.State.GetState().Access.Logins.Single().AllowedSubjects is not [Person])
            wrong.Add("the stored list is gone after the save");
        if ((await ComeBackAsync(updated, issuer, Owner, $"LancacheManager.Session={token}", administrator)).Refused is { } unfinished)
            wrong.Add($"the administrator's test sign-in is refused: {unfinished}");

        (string? refused, personCookie) = await ComeBackAsync(updated, issuer, Person, personCookie);
        if (refused is null == moved)
            wrong.Add($"the ID on the list is {(moved ? "let in" : $"refused: {refused}")}");
        await using SignInModeScene restarted = updated.Restart(variables);
        await restarted.StartAsync();
        string? later = (await ComeBackAsync(restarted, issuer, Person, personCookie)).Refused;
        if (later is null == moved)
            wrong.Add($"the ID on the list is {(moved ? "let in" : $"refused: {later}")} after another restart");
        Assert.True(wrong.Count == 0,
            $"the service {(moved ? "moved" : "is the same")} and was saved on the page after the update: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// The address in the variable changes together with the update. A sign-in at the new service, which can give the
    /// same IDs to other people, does not bring the old list back.
    /// </summary>
    [Theory]
    [InlineData(Address)]
    [InlineData(PublicName)]
    public async Task ASignInAtAnotherServiceDoesNotBringTheOldListBackAsync(string issuer)
    {
        (SignInModeScene scene, _, _) = await InstallationOf1107Async(addressTyped: false, issuer);
        await using SignInModeScene release = scene;
        await using SignInModeScene updated = scene.Restart(new Dictionary<string, string?> { [AuthorityVariable] = Elsewhere });
        await updated.StartAsync();

        var letIn = new List<string>();
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            foreach (string subject in new[] { Owner, Person })
            {
                // Somebody else's browser, which was never signed in here.
                if ((await ComeBackAsync(updated, Elsewhere, subject, cookie: null)).Refused is null)
                    letIn.Add($"{subject} at try {attempt}");
            }
        }

        Assert.True(letIn.Count == 0, $"people of another service are let in by the old row: {string.Join(", ", letIn)}");
    }

    /// <summary>
    /// The installation as 1.10.7 left it: a service with an owner and one person who signed in, its address typed on
    /// the page or left to the variable, and no word about the address the list was saved for.
    /// </summary>
    internal static async Task<(SignInModeScene Scene, UserAccount Owner, UserAccount Person)> InstallationOf1107Async(
        bool addressTyped, string issuer)
    {
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount person = SignInModeScene.Account(Guid.NewGuid(), "person", SessionType.User, mainAdmin: false);
        person.PasswordHash = string.Empty;
        OidcSettings service = SignInWhileItsAccountIsDeletedTests.Service(LoginKind.CustomOidc);
        service.Authority = addressTyped ? Address : string.Empty;
        service.OwnerIssuer = issuer;
        service.OwnerAccountId = owner.Id;
        service.AllowedSubjects = [Person];
        service.AccountIds[AccessService.IdentityKey(issuer, Person)] = person.Id;
        service.IdentityVersion = 1;
        Assert.Null(service.SavedAuthority);
        SignInModeScene scene = await SignInModeScene.CreateAsync(
            new Dictionary<string, string?> { [AuthorityVariable] = addressTyped ? null : Address },
            access =>
            {
                access.Mode = AccountMode.Oidc;
                access.SetupVersion = AccessSettings.RequiredSetupVersion;
                access.Logins.Add(service);
            });
        await scene.SeedAsync(owner, person);
        return (scene, owner, person);
    }

    internal static async Task<string> SessionTokenAsync(SignInModeScene scene, UserAccount account)
        => (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account, SignInMethod.External)).RawToken;

    /// <summary>
    /// A browser starts a sign-in and comes back from the service, whose token names this issuer and ID. Returns why it
    /// was refused, or null when it is signed in, and the session cookie the browser holds afterwards. With
    /// <paramref name="administrator"/> it is the sign-in that finishes that session's save.
    /// </summary>
    internal static async Task<(string? Refused, string? Cookie)> ComeBackAsync(
        SignInModeScene scene, string issuer, string subject, string? cookie, UserSession? administrator = null)
    {
        bool setup = administrator is not null;
        ActionResult<OidcStartResponse> started = await scene.Controller<AccessController>(administrator).StartLoginAsync(
            new LoginStartRequest
            {
                LoginId = AccessService.LoginId(LoginKind.CustomOidc),
                Setup = setup,
                ApiKey = setup ? scene.ApiKey.GetApiKey() : string.Empty
            });
        string url = Assert.IsType<OidcStartResponse>(Assert.IsType<OkObjectResult>(started.Result).Value).Url;
        string token = Uri.UnescapeDataString(url[(url.IndexOf("token=", StringComparison.Ordinal) + 6)..]);
        AuthenticationProperties properties = Assert.IsType<AuthenticationProperties>(
            Assert.IsType<ChallengeResult>(scene.Controller<AccessController>(null).GetOidcChallenge(token)).Properties);

        var callback = new DefaultHttpContext { RequestServices = scene.App };
        if (cookie is not null)
            callback.Request.Headers.Cookie = cookie;
        OidcEvents events = ActivatorUtilities.CreateInstance<OidcEvents>(
            scene.App, ActivatorUtilities.CreateInstance<ExternalSignInService>(scene.App), TimeProvider.System);
        string scheme = AccessService.GetScheme(LoginKind.CustomOidc, setup);
        var validated = new TokenValidatedContext(
            callback,
            new AuthenticationScheme(scheme, scheme, typeof(OpenIdConnectHandler)),
            new OpenIdConnectOptions(),
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", subject)], scheme)),
            properties)
        {
            SecurityToken = new JwtSecurityToken(issuer: issuer)
        };
        await events.TokenValidated(validated);
        if (validated.Result?.Failure is { } failure)
            return (failure.Message, cookie);

        string location = await events.CompleteSignInAsync(properties, callback);
        string answered = SetupSignInMeetsTheFirstAdministratorTests.SessionCookieOf(callback);
        return (await scene.AuthenticateAsync(answered)).Result.Succeeded ? (null, answered) : (location, cookie);
    }
}
