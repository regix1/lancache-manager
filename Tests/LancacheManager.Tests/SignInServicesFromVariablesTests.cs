using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// What a start does to the people of a sign-in service whose <c>Security__*</c> variables changed. The service gone
/// from the variables is a service removed. A secret that cannot be read removes nothing. An address that names another
/// service leaves the stored list behind.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SignInServicesFromVariablesTests : IDisposable
{
    private const string Member = "allowed-member";
    private const string Owner = "owner-subject";
    private const string Address = "https://login.example.test";
    private const string Elsewhere = "https://elsewhere.example.test";
    private const string AuthorityVariable = "Security:Oidc:Authority";
    private const string SecretVariable = "Security:GitHub:ClientSecret";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-services-from-variables-{Guid.NewGuid():N}");

    public SignInServicesFromVariablesTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Only the variables ever knew the service. The next start finds none of them.</summary>
    [Fact]
    public async Task AServiceGoneFromTheVariablesSignsItsPeopleOutAsync()
    {
        await using SignInModeScene scene = await GitHubFromVariablesAsync(modeToo: false);
        (string member, string owner) = await SignInBothAsync(scene);

        await using SignInModeScene restarted = scene.Restart(new Dictionary<string, string?>());
        await restarted.StartAsync();

        Assert.True(await restarted.Sessions.ValidateSessionAsync(member) is null, "a person of the removed service is still signed in");
        Assert.True(await restarted.Sessions.ValidateSessionAsync(owner) is not null, "the owner's password session ended");
    }

    /// <summary>
    /// The mode and its only service come from variables, and the file with the client secret cannot be read at this
    /// start. The server runs without single sign-on until it can.
    /// </summary>
    [Fact]
    public async Task ASecretThatCannotBeReadSignsNobodyOutAsync()
    {
        await using SignInModeScene scene = await GitHubFromVariablesAsync(modeToo: true);
        (string member, string owner) = await SignInBothAsync(scene);
        Dictionary<string, string?> variables = GitHubVariables(modeToo: true);
        variables.Remove(SecretVariable);
        variables[SecretVariable + "File"] = Path.Combine(_root, "no-such-secret-file");

        await using SignInModeScene restarted = scene.Restart(variables);
        await restarted.StartAsync();

        Assert.Null(restarted.Access.GetLoginSettings("github", setup: false));
        Assert.True(await restarted.Sessions.ValidateSessionAsync(member) is not null, "a person nobody took off the list was signed out");
        Assert.True(await restarted.Sessions.ValidateSessionAsync(owner) is not null, "the owner was signed out");
    }

    /// <summary>
    /// An earlier version wrote the file. The variable names another service now, and the owner finishes the setup
    /// there. From then on the stored row belongs to that service, so the old list must not come along.
    /// </summary>
    [Fact]
    public void TheOwnersFirstSignInAtTheNewAddressLeavesTheOldListBehind()
    {
        StateTestMethods.CreateStateService(_root).UpdateAccess(access =>
        {
            access.Mode = AccountMode.Oidc;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
            access.Logins.Add(new OidcSettings
            {
                Id = "customOidc",
                Kind = LoginKind.CustomOidc,
                Authority = Address,
                ClientId = "client",
                ClientSecret = "secret",
                DisplayName = "Company sign-in",
                AllowedSubjects = [Member],
                OwnerIssuer = Address,
                OwnerSubject = Owner
            });
        });
        AccessService moved = StateTestMethods.NewAccessService(_root, (AuthorityVariable, Elsewhere));
        OidcSettings login = Assert.IsType<OidcSettings>(moved.GetLoginSettings("customOidc", setup: true));

        Assert.True(moved.PromotePendingLogin("customOidc", login.Revision, Elsewhere, Owner));

        foreach (AccessService access in new[] { moved, StateTestMethods.NewAccessService(_root, (AuthorityVariable, Elsewhere)) })
        {
            Assert.False(MaySignIn(access, Member), "the ID on the old list is let in at the new service");
            Assert.Empty(Assert.Single(access.GetLoginServices(includeAllowedSubjects: true)).AllowedSubjects!);
        }
    }

    /// <summary>The settings page shows the list that is in force, and an address in capital letters is the same one.</summary>
    [Theory]
    [InlineData("https://LOGIN.EXAMPLE.TEST/", true)]
    [InlineData(Elsewhere, false)]
    public void ThePageShowsTheListInForce(string variable, bool inForce)
    {
        NewCredentialsKeepTheAllowedUsersTests.Connect(StateTestMethods.NewAccessService(_root), new LoginSetupRequest
        {
            Kind = LoginKind.CustomOidc,
            Authority = Address,
            ClientId = "client",
            ClientSecret = "secret",
            AllowedSubjects = [Member]
        });

        AccessService restarted = StateTestMethods.NewAccessService(_root, (AuthorityVariable, variable));

        Assert.Equal(inForce, MaySignIn(restarted, Member));
        Assert.Equal(
            inForce ? [Member] : [],
            Assert.Single(restarted.GetLoginServices(includeAllowedSubjects: true)).AllowedSubjects!);
    }

    private static bool MaySignIn(AccessService access, string subject)
        => NewCredentialsKeepTheAllowedUsersTests.MaySignIn(access, LoginKind.CustomOidc, subject);

    private static Dictionary<string, string?> GitHubVariables(bool modeToo)
    {
        var variables = new Dictionary<string, string?>
        {
            ["Security:GitHub:ClientId"] = "client",
            [SecretVariable] = "secret",
            ["Security:GitHub:AllowedSubjects"] = Member
        };
        if (modeToo)
            variables["Security:SignInMode"] = nameof(AccountMode.Oidc);
        return variables;
    }

    /// <summary>A finished setup with single sign-on only, whose one service the variables hold.</summary>
    private static Task<SignInModeScene> GitHubFromVariablesAsync(bool modeToo)
        => SignInModeScene.CreateAsync(GitHubVariables(modeToo), access =>
        {
            access.Mode = modeToo ? null : AccountMode.Oidc;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });

    /// <summary>The allowed member signs in through the service, the owner with a password. Returns both cookies.</summary>
    private static async Task<(string Member, string Owner)> SignInBothAsync(SignInModeScene scene)
    {
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await scene.SeedAsync(owner);
        OidcSettings login = Assert.IsType<OidcSettings>(scene.Access.GetLoginSettings("github", setup: false));
        ExternalSignInResult member = Assert.IsType<ExternalSignInResult>(
            await ActivatorUtilities.CreateInstance<ExternalSignInService>(scene.App).TryCreateSessionAsync(
                login, owner: false, GitHubEvents.Issuer, Member, new DefaultHttpContext { RequestServices = scene.App }));
        return (member.RawToken, (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).RawToken);
    }
}
