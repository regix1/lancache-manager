using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The owner enters new credentials for a sign-in service that is already connected. The users allowed to sign in
/// through it are a setting of their own: a save that does not mention them leaves them as they are, as long as the
/// service still asks the same issuer and no environment variable sets the list. The same ID at another issuer can be
/// another person, so nothing is carried over there. Only whoever may change these settings is told who is allowed.
/// </summary>
// The status scenes write the process-wide shared session, so this runs with the other classes that touch it.
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class NewCredentialsKeepTheAllowedUsersTests : IDisposable
{
    private const string Member = "allowed-member";
    private const string Stranger = "never-allowed";
    private const string EnvironmentMember = "allowed-by-the-environment";
    private const string Issuer = "https://login.example.test";
    private const string Tenant = "3f2b1c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d";
    private const string OtherTenant = "9f2b1c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-new-credentials-{Guid.NewGuid():N}");
    private readonly string _appleKey = SocialLoginTests.NewAppleKey();

    public NewCredentialsKeepTheAllowedUsersTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Every sign-in service, set up on the page alone and with one of its settings in the environment.</summary>
    public static TheoryData<LoginKind, string?, string?> EveryService()
    {
        var services = new TheoryData<LoginKind, string?, string?>();
        foreach (LoginKind kind in Enum.GetValues<LoginKind>())
        {
            services.Add(kind, null, null);
            services.Add(kind, $"Security:{SectionOf(kind)}:ClientId", "client-from-the-environment");
        }
        services.Add(LoginKind.CustomOidc, "Security:Oidc:Authority", Issuer);
        services.Add(LoginKind.Microsoft, "Security:Microsoft:Tenant", Tenant);
        return services;
    }

    [Theory]
    [MemberData(nameof(EveryService))]
    public void NewCredentialsThatDoNotNameTheAllowedUsersLeaveThemAllowed(LoginKind kind, string? variable, string? value)
    {
        (string, string?)[] environment = variable is null ? [] : [(variable, value)];
        Connect(StateTestMethods.NewAccessService(_root, environment), Credentials(kind, "first-secret", Member));
        LoginSetupRequest again = Credentials(kind, "second-secret");
        if (kind == LoginKind.CustomOidc)
        {
            // The same address as before, typed with a slash at its end.
            again.Authority += "/";
        }
        if (variable?.EndsWith(":Authority", StringComparison.Ordinal) == true)
        {
            // The page leaves a setting out that the environment supplies.
            again.Authority = null;
        }

        AccessService access = StateTestMethods.NewAccessService(_root, environment);
        Connect(access, again);

        var wrong = new List<string>();
        AccessService restarted = StateTestMethods.NewAccessService(_root, environment);
        foreach (var (when, process) in new[] { ("after the save", access), ("after a restart", restarted) })
        {
            if (!MaySignIn(process, kind, Member))
                wrong.Add($"{when} the allowed user is refused");
            if (MaySignIn(process, kind, Stranger))
                wrong.Add($"{when} a user nobody allowed is let in");
        }
        Assert.True(wrong.Count == 0,
            $"new credentials for {kind}, saved without a word about its allowed users: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// Every save that has a reason to shut the stored users out: another issuer or tenant, another service, a list the
    /// owner emptied or typed again, and an account deleted while the new credentials wait for their test sign-in.
    /// </summary>
    [Fact]
    public void NobodyIsLetInWhomTheOwnerOrAnotherIssuerShutsOut()
    {
        var wrong = new List<string>();
        void Refused(string save, AccessService access, LoginKind kind)
        {
            if (MaySignIn(access, kind, Member))
                wrong.Add($"{save}: the user of the old list is let in");
        }

        AccessService custom = StateTestMethods.NewAccessService(_root);
        Connect(custom, Credentials(LoginKind.CustomOidc, "first-secret", Member));

        Connect(custom, Credentials(LoginKind.Google, "secret"));
        Refused("another service", custom, LoginKind.Google);

        LoginSetupRequest elsewhere = Credentials(LoginKind.CustomOidc, "second-secret");
        elsewhere.Authority = "https://login.example.test/another-realm";
        Connect(custom, elsewhere);
        Refused("another issuer", custom, LoginKind.CustomOidc);

        // Back at the first issuer the list is still gone: the save above stored none.
        Connect(custom, Credentials(LoginKind.CustomOidc, "third-secret"));
        Refused("the first issuer again", custom, LoginKind.CustomOidc);

        Connect(custom, Credentials(LoginKind.Microsoft, "first-secret", Member));
        LoginSetupRequest otherTenant = Credentials(LoginKind.Microsoft, "second-secret");
        otherTenant.Tenant = OtherTenant;
        Connect(custom, otherTenant);
        Refused("another tenant", custom, LoginKind.Microsoft);

        Connect(custom, Credentials(LoginKind.GitHub, "first-secret", Member));
        Connect(custom, Credentials(LoginKind.GitHub, "second-secret", []));
        Refused("an emptied list", custom, LoginKind.GitHub);

        Connect(custom, Credentials(LoginKind.GitHub, "third-secret", Member));
        Connect(custom, Credentials(LoginKind.GitHub, "fourth-secret", "somebody-else"));
        Refused("a list typed again", custom, LoginKind.GitHub);
        if (!MaySignIn(custom, LoginKind.GitHub, "somebody-else"))
            wrong.Add("a list typed again: its own user is refused");

        Connect(custom, Credentials(LoginKind.GitHub, "fifth-secret", Member));
        OidcSettings active = Assert.IsType<OidcSettings>(custom.GetLoginSettings("github", setup: false));
        Guid account = custom.GetOrCreateAccountId("github", IssuerOf(active), Member, active.Revision);
        Connect(custom, Credentials(LoginKind.GitHub, "sixth-secret"), whileItWaits: () => custom.ForgetAccounts([account]));
        Refused("an account deleted before the test sign-in", custom, LoginKind.GitHub);

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>
    /// While a variable sets the list, the variable decides. New credentials saved meanwhile write neither its users
    /// nor the replaced ones to disk, so nobody is allowed once the variable is gone.
    /// </summary>
    [Fact]
    public void AListSetByTheEnvironmentIsNotStoredWithNewCredentials()
    {
        Connect(StateTestMethods.NewAccessService(_root), Credentials(LoginKind.CustomOidc, "first-secret", Member));
        AccessService access = StateTestMethods.NewAccessService(_root, ("Security:Oidc:AllowedSubjects", EnvironmentMember));

        Connect(access, Credentials(LoginKind.CustomOidc, "second-secret"));

        Assert.True(MaySignIn(access, LoginKind.CustomOidc, EnvironmentMember), "the user the environment allows is refused");
        Assert.False(MaySignIn(access, LoginKind.CustomOidc, Member), "a user the environment does not name is let in");
        AccessService without = StateTestMethods.NewAccessService(_root);
        Assert.False(MaySignIn(without, LoginKind.CustomOidc, EnvironmentMember),
            "the variable is gone and the user it allowed is still let in");
        Assert.False(MaySignIn(without, LoginKind.CustomOidc, Member),
            "the variable is gone and a user it had shut out is let in again");
    }

    /// <summary>
    /// The form can only show the stored list when the sign-in status carries it. That status answers everybody, also
    /// people who are not signed in, so the list goes to the main administrator alone.
    /// </summary>
    [Theory]
    [InlineData(AccountMode.ApiKeyOidc, true)]
    [InlineData(AccountMode.Password, true)]
    // An installation that still has to confirm its sign-in mode tells an anonymous caller more than others do.
    [InlineData(AccountMode.Password, false)]
    public async Task OnlyTheMainAdministratorIsToldWhoIsAllowedAsync(AccountMode mode, bool setupFinished)
    {
        await using SignInModeScene scene = await SignInModeScene.GitHubInstallationAsync(
            mode, github => github.AllowedSubjects = [Member]);
        if (!setupFinished)
        {
            scene.State.UpdateAccess(access => access.SetupVersion = 0);
        }
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount admin = SignInModeScene.Account(Guid.NewGuid(), "admin", SessionType.Admin, mainAdmin: false);
        UserAccount user = SignInModeScene.Account(Guid.NewGuid(), "user", SessionType.User, mainAdmin: false);
        await scene.SeedAsync(owner, admin, user);

        var told = new List<string>();
        foreach (var (caller, session) in new (string, UserSession?)[]
        {
            ("nobody signed in", null),
            ("a guest", (await scene.Sessions.CreateGuestSessionAsync(new DefaultHttpContext()))?.Session),
            ("a user", (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), user)).Session),
            ("another administrator", (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), admin)).Session),
            ("the main administrator", (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session)
        })
        {
            ActionResult<AuthStatusResponse> answer = await scene.Controller<AuthController>(session)
                .GetStatusAsync(AuthStatusSessionCookieTests._antiforgeryToken);
            AuthStatusResponse status = Assert.IsType<AuthStatusResponse>(Assert.IsType<OkObjectResult>(answer.Result).Value);
            Assert.Equal("github", Assert.Single(status.LoginServices).Id);
            if (JsonSerializer.Serialize(status).Contains(Member, StringComparison.Ordinal))
                told.Add(caller);
        }

        Assert.Equal(["the main administrator"], told);
    }

    internal static string SectionOf(LoginKind kind) => kind == LoginKind.CustomOidc ? "Oidc" : kind.ToString();

    /// <summary>New credentials that name exactly the users in <paramref name="allowed"/>.</summary>
    internal LoginSetupRequest Credentials(LoginKind kind, string secret, params string[] allowed)
    {
        LoginSetupRequest request = Credentials(kind, secret);
        request.AllowedSubjects = [.. allowed];
        return request;
    }

    /// <summary>New credentials that do not mention the allowed users at all.</summary>
    private LoginSetupRequest Credentials(LoginKind kind, string secret)
        => new()
        {
            Kind = kind,
            ClientId = $"{kind}-client",
            ClientSecret = kind == LoginKind.Apple ? string.Empty : secret,
            Authority = kind == LoginKind.CustomOidc ? Issuer : null,
            Tenant = kind == LoginKind.Microsoft ? Tenant : null,
            TeamId = kind == LoginKind.Apple ? "TEAM123456" : null,
            KeyId = kind == LoginKind.Apple ? "KEY1234567" : null,
            PrivateKey = kind == LoginKind.Apple ? _appleKey : null
        };

    /// <summary>Saves the credentials and finishes their test sign-in as the owner.</summary>
    internal static void Connect(AccessService access, LoginSetupRequest credentials, Action? whileItWaits = null)
    {
        AccessSetupResponse saved = access.Apply(
            new AccessSetupRequest { Mode = AccountMode.Oidc, ApiKey = "checked-by-controller", Login = credentials }, null);
        string loginId = Assert.IsType<string>(saved.PendingLoginId);
        whileItWaits?.Invoke();
        OidcSettings pending = Assert.IsType<OidcSettings>(access.GetLoginSettings(loginId, setup: true));
        Assert.True(access.PromotePendingLogin(loginId, pending.Revision, IssuerOf(pending), "owner"));
    }

    internal static bool MaySignIn(AccessService access, LoginKind kind, string subject)
    {
        OidcSettings login = Assert.IsType<OidcSettings>(access.GetLoginSettings(AccessService.LoginId(kind), setup: false));
        return access.IdentityAllowed(login.Id, login.Revision, setup: false, ownerOnly: false, IssuerOf(login), subject);
    }

    internal static string IssuerOf(OidcSettings login)
        => login.Kind == LoginKind.GitHub ? GitHubEvents.Issuer : login.Authority;
}
