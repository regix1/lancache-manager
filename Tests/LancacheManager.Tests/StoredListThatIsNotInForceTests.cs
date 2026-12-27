using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace LancacheManager.Tests;

/// <summary>
/// A stored list of allowed users can belong to another sign-in service than the one in use, or not say which one it
/// belongs to. Nobody on it can sign in then. The settings page and the log say so, the list goes along with new
/// credentials until their test sign-in shows whether it is the same service, and a list that goes is logged.
/// </summary>
// The status scenes write the process-wide shared session, so this runs with the other classes that touch it.
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class StoredListThatIsNotInForceTests : IDisposable
{
    private const string Person = "person-subject";
    private const string LoginId = "customOidc";
    private const string Address = SignInWhileItsAccountIsDeletedTests.Address;
    private const string Elsewhere = "https://elsewhere.example.test";
    private const string PublicName = "https://public-name.example.test";
    private const string AuthorityVariable = "Security:Oidc:Authority";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-list-not-in-force-{Guid.NewGuid():N}");

    public StoredListThatIsNotInForceTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>
    /// A list no sign-in can tie to the service has to be named in the next save, so the main administrator sees it.
    /// Any other list out of force is only said to exist. Somebody else never sees an ID.
    /// </summary>
    [Theory]
    [InlineData("another address", Address, Address, false)]
    [InlineData("unknown address", null, PublicName, false)]
    [InlineData("unknown service", null, null, true)]
    public async Task TheSettingsPageIsToldThatAListIsStoredAsync(string row, string? savedAddress, string? issuer, bool named)
    {
        await using SignInModeScene scene = await SignInModeScene.CreateAsync(
            new Dictionary<string, string?> { [AuthorityVariable] = Elsewhere },
            access => access.Logins.Add(Stored(savedAddress, issuer)));
        scene.State.UpdateAccess(access =>
        {
            access.Mode = AccountMode.ApiKeyPassword;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });

        LoginServiceResponse beforeAnAccount = Assert.Single(
            (await AllowedUsersTheStatusHidesTests.StatusAsync(scene, caller: null)).LoginServices);
        UserSession owner = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);
        LoginServiceResponse toTheOwner = Assert.Single(
            (await AllowedUsersTheStatusHidesTests.StatusAsync(scene, owner)).LoginServices);
        LoginServiceResponse toAnybody = Assert.Single(
            (await AllowedUsersTheStatusHidesTests.StatusAsync(scene, caller: null)).LoginServices);

        var wrong = new List<string>();
        if (toTheOwner.AllowedSubjectsHidden == named)
            wrong.Add($"the main administrator is {(named ? "told that the list cannot be shown" : "not told that a list is stored")}");
        if (toTheOwner.AllowedSubjects is not { } shown || !shown.SequenceEqual(named ? [Person] : Array.Empty<string>()))
            wrong.Add($"the main administrator's box holds [{string.Join(", ", toTheOwner.AllowedSubjects ?? [])}]");
        if (!beforeAnAccount.AllowedSubjectsHidden || beforeAnAccount.AllowedSubjects is not null)
            wrong.Add("whoever sets sign-in up without an account is not told that a list is stored, or sees its IDs");
        if (toAnybody.AllowedSubjectsHidden || toAnybody.AllowedSubjects is not null)
            wrong.Add("a visitor learns that a list is stored");
        Assert.True(wrong.Count == 0, $"{row}: {string.Join("; ", wrong)}");
    }

    /// <summary>New credentials saved without a word about the list, and the test sign-in that finishes them.</summary>
    [Theory]
    [InlineData("another address, the same issuer", Address, PublicName, PublicName, true)]
    [InlineData("another address, another issuer", Address, Address, Elsewhere, false)]
    [InlineData("unknown address, the same issuer", null, PublicName, PublicName, true)]
    [InlineData("unknown address, another issuer", null, PublicName, Elsewhere, false)]
    [InlineData("unknown service", null, null, Elsewhere, false)]
    public void TheTestSignInDecidesAboutTheList(string row, string? savedAddress, string? issuer, string tokenIssuer, bool stays)
    {
        StateService state = StateWith(access => access.Logins.Add(Stored(savedAddress, issuer)));
        var log = new CapturingLogger<AccessService>();
        AccessService access = NewAccess(state, Elsewhere, log);
        int atTheStart = log.Entries.Count;

        access.Apply(NewCredentials(), null);
        int afterTheSave = log.Entries.Count;
        List<string> storedMeanwhile = [.. state.GetState().Access.Logins.Single().AllowedSubjects];
        long revision = Assert.IsType<OidcSettings>(access.GetLoginSettings(LoginId, setup: true)).Revision;
        Assert.True(access.PromotePendingLogin(LoginId, revision, tokenIssuer, "owner"));

        var wrong = new List<string>();
        if (atTheStart != 1)
            wrong.Add($"the start wrote {atTheStart} log lines about the list");
        if (afterTheSave != atTheStart || !storedMeanwhile.SequenceEqual([Person]))
            wrong.Add("the save already ended the list");
        if (log.Entries.Count - afterTheSave != (stays ? 0 : 1))
            wrong.Add($"the test sign-in wrote {log.Entries.Count - afterTheSave} log lines");
        foreach (AccessService process in new[] { access, NewAccess(state, Elsewhere, new CapturingLogger<AccessService>()) })
        {
            OidcSettings service = Assert.IsType<OidcSettings>(process.GetLoginSettings(LoginId, setup: false));
            if (process.IdentityAllowed(LoginId, service.Revision, setup: false, ownerOnly: false, tokenIssuer, Person) != stays)
                wrong.Add($"the ID on the list is {(stays ? "refused" : "let in")}");
        }
        Assert.True(wrong.Count == 0, $"{row}: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// The update came while new credentials of 1.10.7 waited for their test sign-in. That sign-in confirms their list,
    /// also when the service names another issuer than its address.
    /// </summary>
    [Fact]
    public void AServiceThatWaitedDuringTheUpdateKeepsItsList()
    {
        StateService state = StateWith(access =>
        {
            OidcSettings waiting = Stored(savedAddress: null, issuer: null);
            waiting.OwnerSubject = null;
            waiting.Revision = 1;
            access.Revision = 1;
            access.PendingOidc = waiting;
            access.PendingMode = AccountMode.Oidc;
        });
        var log = new CapturingLogger<AccessService>();
        AccessService access = NewAccess(state, Address, log);
        // The start also writes an error, because no complete service is in force yet.
        Assert.Single(log.Entries, entry => entry.Level == LogLevel.Warning);

        Assert.True(access.PromotePendingLogin(LoginId, 1, PublicName, "owner"));

        AccessService restarted = NewAccess(state, Address, log);
        Assert.Single(log.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.True(restarted.IdentityAllowed(LoginId, 1, setup: false, ownerOnly: false, PublicName, Person),
            "the ID that was typed for the waiting service is refused after its test sign-in");
    }

    /// <summary>The start's line says what helps: a sign-in only where one can show that the service is the same.</summary>
    [Theory]
    [InlineData(Address, Address, "saved for another address", false)]
    [InlineData(null, PublicName, "not known for which address", true)]
    [InlineData(null, null, "not known for which service", false)]
    public void TheStartSaysWhyNobodyOnTheListCanSignIn(string? savedAddress, string? issuer, string reason, bool aSignInHelps)
    {
        var log = new CapturingLogger<AccessService>();

        NewAccess(StateWith(access => access.Logins.Add(Stored(savedAddress, issuer))), Elsewhere, log);

        string line = Assert.Single(log.Entries).Message;
        Assert.Contains(reason, line, StringComparison.Ordinal);
        Assert.Equal(aSignInHelps, line.Contains("brings the list back", StringComparison.Ordinal));
    }

    private StateService StateWith(Action<AccessSettings> change)
    {
        StateService state = StateTestMethods.CreateStateService(_root);
        state.UpdateAccess(access =>
        {
            access.Mode = AccountMode.Oidc;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
            change(access);
        });
        return state;
    }

    internal static AccessService NewAccess(StateService state, string address, CapturingLogger<AccessService> log)
        => new(
            state,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [AuthorityVariable] = address })
                .Build(),
            dbContextFactory: null!,
            log);

    /// <summary>A service whose address comes from the variable, with one person on its list.</summary>
    private static OidcSettings Stored(string? savedAddress, string? issuer)
    {
        OidcSettings service = SignInWhileItsAccountIsDeletedTests.Service(LoginKind.CustomOidc);
        service.Authority = string.Empty;
        service.SavedAuthority = savedAddress;
        service.OwnerIssuer = issuer;
        service.AllowedSubjects = [Person];
        service.IdentityVersion = 1;
        return service;
    }

    private static AccessSetupRequest NewCredentials()
        => new()
        {
            Mode = AccountMode.Oidc,
            Login = new LoginSetupRequest { Kind = LoginKind.CustomOidc, ClientId = "client", ClientSecret = "new-secret" }
        };
}
