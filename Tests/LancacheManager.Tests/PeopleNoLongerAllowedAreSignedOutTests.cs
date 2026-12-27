using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A single sign-on session never runs out, so a person who may no longer sign in has to be signed out when that
/// changes: taken off the list of allowed users on the page or by a variable, or with their sign-in service gone or
/// moved to another issuer. The owner, everybody still allowed, password sessions and the session that saved the
/// change stay.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class PeopleNoLongerAllowedAreSignedOutTests
{
    private const string OwnerSubject = "owner-subject";
    private const string Removed = "removed-subject";
    private const string Staying = "staying-subject";
    private const string Address = SignInWhileItsAccountIsDeletedTests.Address;
    // What the service writes in its tokens: the address with a slash at its end.
    private const string TokenIssuer = Address + "/";

    public enum Change
    {
        ListSavedWithoutThem,
        ServiceRemovedOnThePage,
        ListOfTheEnvironmentWithoutThem,
        ServiceMovedToAnotherIssuer,
        ServiceMovedByTheEnvironment
    }

    /// <summary>Every change, for a GitHub service and an OpenID Connect one. GitHub has one issuer only.</summary>
    public static TheoryData<LoginKind, Change> EveryChange()
    {
        var changes = new TheoryData<LoginKind, Change>();
        foreach (Change change in Enum.GetValues<Change>())
        {
            changes.Add(LoginKind.CustomOidc, change);
            if (change is not (Change.ServiceMovedToAnotherIssuer or Change.ServiceMovedByTheEnvironment))
                changes.Add(LoginKind.GitHub, change);
        }
        return changes;
    }

    [Theory]
    [MemberData(nameof(EveryChange))]
    public async Task APersonWhoMayNoLongerSignInIsSignedOutAsync(LoginKind kind, Change change)
    {
        LoginKind otherKind = kind == LoginKind.GitHub ? LoginKind.CustomOidc : LoginKind.GitHub;
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await using SignInModeScene scene = await InstallationAsync(
            new Dictionary<string, string?>(), Service(otherKind, owner.Id), Service(kind, owner.Id));
        await scene.SeedAsync(owner);

        string saving = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).RawToken;
        string ownerElsewhere = await SignInAsync(scene, otherKind, OwnerSubject, isOwner: true);
        string removed = await SignInAsync(scene, kind, Removed);
        // A session from before the way of signing in was recorded. Its account has no password, so it was single sign-on.
        string removedEarlier = await SignInAsync(scene, kind, Removed);
        Guid earlierId = Assert.IsType<UserSession>(await scene.Sessions.ValidateSessionAsync(removedEarlier)).Id;
        await using (AppDbContext context = await scene.Database.Factory.CreateDbContextAsync())
        {
            await context.UserSessions.Where(session => session.Id == earlierId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.SignInMethod, (SignInMethod?)null));
        }
        string staying = await SignInAsync(scene, kind, Staying);
        string throughTheOther = await SignInAsync(scene, otherKind, Staying);
        bool wholeServiceGoes = change is not (Change.ListSavedWithoutThem or Change.ListOfTheEnvironmentWithoutThem);

        SignInModeScene? restarted = null;
        try
        {
            switch (change)
            {
                case Change.ListSavedWithoutThem:
                    saving = await SaveServiceAsync(scene, saving, kind, Address, [Staying], waiting: removed);
                    break;
                case Change.ServiceMovedToAnotherIssuer:
                    saving = await SaveServiceAsync(scene, saving, kind, "https://elsewhere.example.test", allowed: null, waiting: removed);
                    break;
                case Change.ServiceRemovedOnThePage:
                    IActionResult answer = await scene.Controller<AccessController>(await scene.Sessions.ValidateSessionAsync(saving))
                        .RemoveLoginAsync(AccessService.LoginId(kind), new RemoveLoginRequest { ApiKey = scene.ApiKey.GetApiKey() });
                    Assert.IsType<NoContentResult>(answer);
                    break;
                case Change.ListOfTheEnvironmentWithoutThem:
                    restarted = scene.Restart(new Dictionary<string, string?>
                    {
                        [$"Security:{NewCredentialsKeepTheAllowedUsersTests.SectionOf(kind)}:AllowedSubjects"] = Staying
                    });
                    await restarted.StartAsync();
                    break;
                case Change.ServiceMovedByTheEnvironment:
                    // The list typed for the old issuer is not in force at the new one.
                    restarted = scene.Restart(new Dictionary<string, string?>
                    {
                        ["Security:Oidc:Authority"] = "https://elsewhere.example.test"
                    });
                    await restarted.StartAsync();
                    break;
            }

            SessionService sessions = (restarted ?? scene).Sessions;
            var wrong = new List<string>();
            foreach ((string who, string token, bool signedIn) in new[]
            {
                ("the person who may no longer sign in", removed, false),
                ("that person in a session with no recorded way of signing in", removedEarlier, false),
                ("the other person of that service", staying, !wholeServiceGoes),
                ("a person of the other service", throughTheOther, true),
                ("the owner in another browser", ownerElsewhere, true),
                ("the browser of the owner that saves the changes", saving, true)
            })
            {
                bool still = await sessions.ValidateSessionAsync(token) is not null;
                if (still != signedIn)
                    wrong.Add($"{who} is {(still ? "still signed in" : "signed out")}");
            }
            Assert.True(wrong.Count == 0, $"{kind}, {change}: {string.Join("; ", wrong)}");
        }
        finally
        {
            if (restarted is not null) await restarted.DisposeAsync();
        }
    }

    /// <summary>
    /// A secret file that cannot be read at a start leaves the service incomplete until the next one. Nobody was taken
    /// off a list, so nobody is signed out, whether the page or the environment holds the settings.
    /// </summary>
    [Theory]
    [InlineData(LoginKind.GitHub, false)]
    [InlineData(LoginKind.GitHub, true)]
    [InlineData(LoginKind.CustomOidc, false)]
    [InlineData(LoginKind.CustomOidc, true)]
    public async Task AServiceThatIsOnlyIncompleteSignsNobodyOutAsync(LoginKind kind, bool fromTheEnvironment)
    {
        LoginKind otherKind = kind == LoginKind.GitHub ? LoginKind.CustomOidc : LoginKind.GitHub;
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        string section = $"Security:{NewCredentialsKeepTheAllowedUsersTests.SectionOf(kind)}";
        var variables = new Dictionary<string, string?>();
        if (fromTheEnvironment)
        {
            variables[$"{section}:ClientId"] = "client";
            variables[$"{section}:AllowedSubjects"] = $"{Removed},{Staying}";
            if (kind == LoginKind.CustomOidc)
                variables[$"{section}:Authority"] = Address;
        }
        await using SignInModeScene scene = fromTheEnvironment
            ? await InstallationAsync(new Dictionary<string, string?>(variables) { [$"{section}:ClientSecret"] = "secret" }, Service(otherKind, owner.Id))
            : await InstallationAsync(variables, Service(otherKind, owner.Id), Service(kind, owner.Id));
        await scene.SeedAsync(owner);
        string person = await SignInAsync(scene, kind, Staying);
        string throughTheOther = await SignInAsync(scene, otherKind, Staying);

        await using SignInModeScene restarted = scene.Restart(new Dictionary<string, string?>(variables)
        {
            [$"{section}:ClientSecretFile"] = Path.Combine(scene.Root, "no-such-secret-file")
        });
        await restarted.StartAsync();

        Assert.Null(restarted.Access.GetLoginSettings(AccessService.LoginId(kind), setup: false));
        Assert.True(await restarted.Sessions.ValidateSessionAsync(person) is not null, "a person of the incomplete service was signed out");
        Assert.True(await restarted.Sessions.ValidateSessionAsync(throughTheOther) is not null, "a person of the other service was signed out");
    }

    /// <summary>
    /// The person of a service may have a password too. Where passwords sign in, that session does not depend on the
    /// service or its list.
    /// </summary>
    [Theory]
    [InlineData(Change.ServiceRemovedOnThePage)]
    [InlineData(Change.ListOfTheEnvironmentWithoutThem)]
    public async Task APasswordSessionStaysAsync(Change change)
    {
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await using SignInModeScene scene = await SignInModeScene.GitHubInstallationAsync(
            AccountMode.Password, github => github.AllowedSubjects = [Removed]);
        OidcSettings login = Assert.IsType<OidcSettings>(scene.Access.GetLoginSettings("github", setup: false));
        Guid linked = scene.Access.GetOrCreateAccountId("github", GitHubEvents.Issuer, Removed, login.Revision);
        UserAccount person = SignInModeScene.Account(linked, "person", SessionType.User, mainAdmin: false);
        await scene.SeedAsync(owner, person);
        UserSession saving = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
        string token = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), person)).RawToken;

        if (change == Change.ServiceRemovedOnThePage)
        {
            Assert.IsType<NoContentResult>(await scene.Controller<AccessController>(saving)
                .RemoveLoginAsync("github", new RemoveLoginRequest { ApiKey = scene.ApiKey.GetApiKey() }));
        }
        else
        {
            await using SignInModeScene restarted = scene.Restart(
                new Dictionary<string, string?> { ["Security:GitHub:AllowedSubjects"] = Staying });
            await restarted.StartAsync();
        }

        Assert.True(await scene.Sessions.ValidateSessionAsync(token) is not null, $"{change} ended a password session");
    }

    /// <summary>
    /// The owner saves the service with this list and finishes its test sign-in in the same browser. Until then the old
    /// list is in force. Returns the cookie value that browser holds afterwards: the sign-in replaces its session.
    /// </summary>
    private static async Task<string> SaveServiceAsync(
        SignInModeScene scene, string saving, LoginKind kind, string address, List<string>? allowed, string waiting)
    {
        ActionResult<AccessSetupResponse> saved = await scene.Controller<AccessController>(await scene.Sessions.ValidateSessionAsync(saving))
            .SetUpAsync(new AccessSetupRequest
            {
                Mode = AccountMode.Oidc,
                ApiKey = scene.ApiKey.GetApiKey(),
                Login = new LoginSetupRequest
                {
                    Kind = kind,
                    ClientId = "client",
                    ClientSecret = "new-secret",
                    Authority = kind == LoginKind.CustomOidc ? address : null,
                    AllowedSubjects = allowed
                }
            });
        Assert.IsType<OkObjectResult>(saved.Result);
        Assert.True(await scene.Sessions.ValidateSessionAsync(waiting) is not null,
            "a session ended while the new settings still waited for their test sign-in");

        string loginId = AccessService.LoginId(kind);
        OidcSettings pending = Assert.IsType<OidcSettings>(scene.Access.GetLoginSettings(loginId, setup: true));
        AuthenticationProperties properties = ExternalSignInDatabaseOutageTests.Transaction(loginId, pending.Revision, setup: true);
        string cookie = $"LancacheManager.Session={saving}";
        HttpContext callback;
        string location;
        if (kind == LoginKind.GitHub)
        {
            callback = await ExternalSignInDatabaseOutageTests.CallbackAsync(
                kind, scene.Access, SignIns(scene), properties, scene.App, cookie, subject: OwnerSubject);
            location = callback.Response.Headers.Location.ToString();
        }
        else
        {
            properties.Items["oidc_issuer"] = address + "/";
            properties.Items["oidc_subject"] = OwnerSubject;
            OidcEvents events = ActivatorUtilities.CreateInstance<OidcEvents>(scene.App, SignIns(scene), TimeProvider.System);
            callback = new DefaultHttpContext { RequestServices = scene.App };
            callback.Request.Headers.Cookie = cookie;
            location = await events.CompleteSignInAsync(properties, callback);
        }
        Assert.Contains("loginTest=success", location, StringComparison.Ordinal);
        return SetupSignInMeetsTheFirstAdministratorTests.SessionCookieOf(callback).Split('=', 2)[1];
    }

    /// <summary>Signs in through the service and returns the session's cookie value.</summary>
    private static async Task<string> SignInAsync(SignInModeScene scene, LoginKind kind, string subject, bool isOwner = false)
    {
        OidcSettings login = Assert.IsType<OidcSettings>(scene.Access.GetLoginSettings(AccessService.LoginId(kind), setup: false));
        ExternalSignInResult signedIn = Assert.IsType<ExternalSignInResult>(await SignIns(scene).TryCreateSessionAsync(
            login, isOwner, IssuerOf(kind), subject, new DefaultHttpContext { RequestServices = scene.App }));
        return signedIn.RawToken;
    }

    private static ExternalSignInService SignIns(SignInModeScene scene)
        => ActivatorUtilities.CreateInstance<ExternalSignInService>(scene.App);

    private static OidcSettings Service(LoginKind kind, Guid ownerId)
    {
        OidcSettings service = SignInWhileItsAccountIsDeletedTests.Service(kind);
        service.AllowedSubjects = [Removed, Staying];
        service.OwnerIssuer = IssuerOf(kind);
        service.OwnerSubject = OwnerSubject;
        service.OwnerAccountId = ownerId;
        return service;
    }

    /// <summary>A finished setup with single sign-on only, these variables and these services saved on the page.</summary>
    private static Task<SignInModeScene> InstallationAsync(Dictionary<string, string?> variables, params OidcSettings[] saved)
        => SignInModeScene.CreateAsync(variables, access =>
        {
            access.Mode = AccountMode.Oidc;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
            access.Logins.AddRange(saved);
        });

    private static string IssuerOf(LoginKind kind) => kind == LoginKind.GitHub ? GitHubEvents.Issuer : TokenIssuer;
}
