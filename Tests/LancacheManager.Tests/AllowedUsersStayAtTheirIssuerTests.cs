using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;

namespace LancacheManager.Tests;

/// <summary>
/// The list of allowed users names IDs of one sign-in service. The same ID at another service can be another person,
/// so a list typed for one address is not in force once <c>Security__Oidc__Authority</c> names another. It stays in
/// force while the variables name the same service, or set anything but its address.
/// </summary>
public sealed class AllowedUsersStayAtTheirIssuerTests : IDisposable
{
    private const string Member = "1002";
    private const string Owner = "1001";
    private const string EnvironmentMember = "1003";
    private const string Address = "https://login.example.test";
    private const string Elsewhere = "https://elsewhere.example.test";
    private const string AuthorityVariable = "Security:Oidc:Authority";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-allowed-users-issuer-{Guid.NewGuid():N}");

    public AllowedUsersStayAtTheirIssuerTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>
    /// The address the service had, typed on the page or set by the variable while the list was typed, and the address
    /// the variable names afterwards.
    /// </summary>
    [Theory]
    [InlineData(false, Elsewhere)]
    [InlineData(true, Elsewhere)]
    [InlineData(false, Address + "/another-realm")]
    [InlineData(true, Address + "/another-realm")]
    public void AListTypedForOneServiceLetsNobodyInAtAnother(bool addressFromTheVariable, string movedTo)
    {
        (string, string?)[] before = addressFromTheVariable ? [(AuthorityVariable, Address)] : [];
        AccessService access = StateTestMethods.NewAccessService(_root, before);
        NewCredentialsKeepTheAllowedUsersTests.Connect(access, Credentials(addressFromTheVariable, Member));
        Assert.True(MaySignIn(access, Member), "the user the owner allowed is refused before the move, so the test proves nothing");
        // The allowed user has signed in before, so the old address holds a link to an account.
        OidcSettings login = Assert.IsType<OidcSettings>(access.GetLoginSettings("customOidc", setup: false));
        access.GetOrCreateAccountId(login.Id, Address, Member, login.Revision);

        AccessService moved = StateTestMethods.NewAccessService(_root, (AuthorityVariable, movedTo));

        var wrong = new List<string>();
        if (MaySignIn(moved, Member))
            wrong.Add("the ID on the old list is let in");
        if (MaySignIn(moved, Owner))
            wrong.Add("the ID of the owner is let in");
        // New credentials for the new address, saved without a word about the allowed users.
        NewCredentialsKeepTheAllowedUsersTests.Connect(moved, Credentials(withoutAddress: true));
        if (MaySignIn(moved, Member))
            wrong.Add("the ID on the old list is let in after new credentials were saved");
        Assert.True(wrong.Count == 0, $"the variable moved the service to {movedTo}: {string.Join("; ", wrong)}");
    }

    [Theory]
    [InlineData(AuthorityVariable, Address)]
    [InlineData(AuthorityVariable, Address + "/")]
    [InlineData("Security:Oidc:ClientSecret", "secret-from-the-environment")]
    [InlineData("Security:Oidc:DisplayName", "Company sign-in")]
    public void AListStaysInForceWhileTheServiceIsTheSame(string variable, string value)
    {
        NewCredentialsKeepTheAllowedUsersTests.Connect(StateTestMethods.NewAccessService(_root), Credentials(withoutAddress: false, Member));

        AccessService restarted = StateTestMethods.NewAccessService(_root, (variable, value));

        Assert.True(MaySignIn(restarted, Member), $"{variable} = {value} shut the allowed user out, though the service is the same");
    }

    /// <summary>
    /// A list typed while the variable names the service is saved without an address of its own. It belongs to the
    /// service the variable named then, also in a file an earlier version wrote, which knows only the owner's issuer.
    /// </summary>
    [Theory]
    [InlineData(false, Address, true)]
    [InlineData(false, Address + "/", true)]
    [InlineData(false, Elsewhere, false)]
    [InlineData(true, Address, true)]
    [InlineData(true, Address + "/", true)]
    [InlineData(true, Elsewhere, false)]
    public void AListTypedUnderTheVariableBelongsToTheServiceItNamed(bool writtenByAnEarlierVersion, string address, bool inForce)
    {
        if (writtenByAnEarlierVersion)
        {
            StateTestMethods.CreateStateService(_root).UpdateAccess(access =>
            {
                access.Mode = AccountMode.Oidc;
                access.SetupVersion = AccessSettings.RequiredSetupVersion;
                access.Logins.Add(new OidcSettings
                {
                    Id = "customOidc",
                    Kind = LoginKind.CustomOidc,
                    Authority = string.Empty,
                    ClientId = "client",
                    ClientSecret = "secret",
                    DisplayName = "Company sign-in",
                    AllowedSubjects = [Member],
                    OwnerIssuer = Address,
                    OwnerSubject = Owner
                });
            });
        }
        else
        {
            NewCredentialsKeepTheAllowedUsersTests.Connect(
                StateTestMethods.NewAccessService(_root, (AuthorityVariable, Address)), Credentials(withoutAddress: true, Member));
        }

        AccessService restarted = StateTestMethods.NewAccessService(_root, (AuthorityVariable, address));

        Assert.True(MaySignIn(restarted, Member) == inForce,
            $"the variable named {Address} when the list was typed and names {address} now: the ID on the list is "
            + (inForce ? "refused" : "let in"));
    }

    /// <summary>
    /// The address that was typed is compared, not the name the service gives itself in its tokens, which can be another.
    /// </summary>
    [Fact]
    public void AListStaysInForceWhenTheTokensNameAnotherIssuerThanTheAddress()
    {
        AccessService access = StateTestMethods.NewAccessService(_root);
        access.Apply(new AccessSetupRequest { Mode = AccountMode.Oidc, Login = Credentials(withoutAddress: false, Member) }, null);
        OidcSettings pending = Assert.IsType<OidcSettings>(access.GetLoginSettings("customOidc", setup: true));
        Assert.True(access.PromotePendingLogin("customOidc", pending.Revision, "https://public-name.example.test", Owner));

        AccessService restarted = StateTestMethods.NewAccessService(_root, (AuthorityVariable, Address));

        Assert.True(MaySignIn(restarted, Member), "the allowed user is shut out, though the variable repeats the typed address");
    }

    [Fact]
    public void AListSetByTheEnvironmentIsInForceAtTheNewService()
    {
        NewCredentialsKeepTheAllowedUsersTests.Connect(StateTestMethods.NewAccessService(_root), Credentials(withoutAddress: false, Member));

        AccessService moved = StateTestMethods.NewAccessService(
            _root, (AuthorityVariable, Elsewhere), ("Security:Oidc:AllowedSubjects", EnvironmentMember));

        Assert.True(MaySignIn(moved, EnvironmentMember), "the user the environment allows is refused");
        Assert.False(MaySignIn(moved, Member), "the ID on the old list is let in");
    }

    /// <summary>
    /// People who could sign in are refused from this start on, so the log says so once, beside the other lines about
    /// sign-in variables, and not again on every sign-in.
    /// </summary>
    [Fact]
    public void TheLogTellsTheOwnerOnceThatTheListIsNotInForce()
    {
        NewCredentialsKeepTheAllowedUsersTests.Connect(StateTestMethods.NewAccessService(_root), Credentials(withoutAddress: false, Member));

        int[] lines = [LinesLogged(Address), LinesLogged(Elsewhere)];

        Assert.True(lines is [0, 1],
            $"the same address wrote {lines[0]} log lines and another address {lines[1]}, expected 0 and 1");
    }

    private int LinesLogged(string address)
    {
        var log = new CapturingLogger<AccessService>();
        AccessService access = StoredListThatIsNotInForceTests.NewAccess(StateTestMethods.CreateStateService(_root), address, log);
        for (int signIn = 0; signIn < 3; signIn++)
            MaySignIn(access, Member);
        return log.Entries.Count;
    }

    private static bool MaySignIn(AccessService access, string subject)
        => NewCredentialsKeepTheAllowedUsersTests.MaySignIn(access, LoginKind.CustomOidc, subject);

    /// <summary>Credentials as the page sends them. It leaves the address out while the variable supplies it.</summary>
    private static LoginSetupRequest Credentials(bool withoutAddress, params string[] allowed)
        => new()
        {
            Kind = LoginKind.CustomOidc,
            ClientId = "client",
            ClientSecret = "secret",
            Authority = withoutAddress ? null : Address,
            AllowedSubjects = allowed.Length == 0 ? null : [.. allowed]
        };
}
