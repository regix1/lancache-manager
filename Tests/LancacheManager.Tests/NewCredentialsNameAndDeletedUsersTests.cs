using LancacheManager.Models;
using LancacheManager.Security;
using static LancacheManager.Tests.NewCredentialsKeepTheAllowedUsersTests;

namespace LancacheManager.Tests;

/// <summary>
/// What else survives new credentials for a connected sign-in service: the name on its button, and the deletion of a
/// user who was allowed before. The list of allowed users is shown to the form only where the form can change it.
/// </summary>
public sealed class NewCredentialsNameAndDeletedUsersTests : IDisposable
{
    private const string Member = "allowed-member";
    private const string NameVariable = "Security:GitHub:DisplayName";
    private const string ListVariable = "Security:GitHub:AllowedSubjects";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-new-credentials-name-{Guid.NewGuid():N}");

    public NewCredentialsNameAndDeletedUsersTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>
    /// The user's first sign-in comes after the new credentials were saved, so only the connected service knows the
    /// account. The waiting one took over the list, and deleting the account has to reach it too.
    /// </summary>
    [Fact]
    public void AUserDeletedAfterAFirstSignInDuringTheWaitStaysOut()
    {
        AccessService access = StateTestMethods.NewAccessService(_root);
        Connect(access, Credentials("first-secret", allowed: [Member]));

        Connect(access, Credentials("second-secret"), whileItWaits: () =>
        {
            OidcSettings connected = Assert.IsType<OidcSettings>(access.GetLoginSettings("github", setup: false));
            Guid account = access.GetOrCreateAccountId("github", GitHubEvents.Issuer, Member, connected.Revision);
            access.ForgetAccounts([account]);
        });

        OidcSettings login = Assert.IsType<OidcSettings>(access.GetLoginSettings("github", setup: false));
        Assert.Equal("second-secret", login.ClientSecret);
        Assert.False(
            access.IdentityAllowed(login.Id, login.Revision, setup: false, ownerOnly: false, GitHubEvents.Issuer, Member),
            "the deleted user is let in again");
        Assert.True(
            access.IdentityAllowed(login.Id, login.Revision, setup: false, ownerOnly: false, GitHubEvents.Issuer, "owner"),
            "the owner is refused");
    }

    [Theory]
    [InlineData(null, "Our company", null)]
    [InlineData("", "GitHub", null)]
    [InlineData("Another name", "Another name", null)]
    // One setting from the environment, and the name from the page.
    [InlineData(null, "Our company", "client-from-the-environment")]
    public void ALeftOutNameStaysAndAnEmptyOneIsTheServicesOwn(string? sent, string expected, string? clientId)
    {
        (string, string?)[] environment = clientId is null ? [] : [("Security:GitHub:ClientId", clientId)];
        Connect(StateTestMethods.NewAccessService(_root, environment), Credentials("first-secret", name: "Our company"));
        AccessService access = StateTestMethods.NewAccessService(_root, environment);

        Connect(access, Credentials("second-secret", name: sent));

        Assert.Equal(expected, Assert.Single(access.GetLoginServices()).DisplayName);
        Assert.Equal(expected, Assert.Single(StateTestMethods.NewAccessService(_root, environment).GetLoginServices()).DisplayName);
    }

    [Fact]
    public void ANameSetByTheEnvironmentIsNotStored()
    {
        Connect(StateTestMethods.NewAccessService(_root), Credentials("first-secret", name: "Our company"));
        AccessService access = StateTestMethods.NewAccessService(_root, (NameVariable, "From the environment"));

        Connect(access, Credentials("second-secret"));

        Assert.Equal("From the environment", Assert.Single(access.GetLoginServices()).DisplayName);
        Assert.NotEqual("From the environment", Assert.Single(StateTestMethods.NewAccessService(_root).GetLoginServices()).DisplayName);
    }

    /// <summary>The form cannot change a list that a variable sets, so it is told about the variable and not the list.</summary>
    [Fact]
    public void TheListIsHandedOutOnlyWhenAskedForAndNotWhenAVariableSetsIt()
    {
        Connect(StateTestMethods.NewAccessService(_root), Credentials("first-secret", allowed: [Member]));

        Assert.Null(Assert.Single(StateTestMethods.NewAccessService(_root).GetLoginServices()).AllowedSubjects);
        Assert.Equal(
            [Member],
            Assert.Single(StateTestMethods.NewAccessService(_root).GetLoginServices(includeAllowedSubjects: true)).AllowedSubjects);
        LoginServiceResponse fromVariable = Assert.Single(
            StateTestMethods.NewAccessService(_root, (ListVariable, "somebody-else")).GetLoginServices(includeAllowedSubjects: true));
        Assert.Null(fromVariable.AllowedSubjects);
        Assert.Contains(EnvironmentField.AllowedSubjects, fromVariable.EnvironmentFields);
    }

    private static LoginSetupRequest Credentials(string secret, string? name = null, List<string>? allowed = null) => new()
    {
        Kind = LoginKind.GitHub,
        ClientId = "github-client",
        ClientSecret = secret,
        DisplayName = name,
        AllowedSubjects = allowed
    };
}
