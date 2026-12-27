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
/// The operator takes a person off the list in <c>Security__&lt;Service&gt;__AllowedSubjects</c> or on the page, or
/// leaves the list empty, and restarts while a secret file of that service cannot be read at the same start. Those
/// people are signed out, and the main administrator stays signed in. A service that only lacks a setting and still
/// names somebody on its list while its issuer is unknown signs nobody out.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ListVariableOfAnIncompleteServiceTests
{
    private const string Removed = "removed-subject";
    private const string Staying = "staying-subject";

    public enum Start
    {
        /// <summary>The variable of the list is gone, so no list says who is allowed.</summary>
        ListVariableGone,
        /// <summary>The stored list is empty.</summary>
        StoredListEmpty,
        /// <summary>The variable of the list is set, but names nobody.</summary>
        VariableNamesNobody,
        /// <summary>The list is empty and the custom service's authority variable is missing.</summary>
        AuthorityMissing,
        /// <summary>The list names IDs, and nothing says which service they belong to.</summary>
        IssuerUnknown
    }

    /// <summary>Every sign-in service, set up on the page or by variables.</summary>
    public static TheoryData<LoginKind, bool> EveryService()
    {
        var services = new TheoryData<LoginKind, bool>();
        foreach (LoginKind kind in Enum.GetValues<LoginKind>())
        {
            services.Add(kind, false);
            services.Add(kind, true);
        }
        return services;
    }

    [Theory]
    [MemberData(nameof(EveryService))]
    public async Task APersonTheVariableTookOffTheListIsSignedOutAsync(LoginKind kind, bool fromVariables)
    {
        Installation installed = await InstallAsync(kind, fromVariables);
        await using SignInModeScene scene = installed.Scene;
        installed.Variables[$"{SectionOf(kind)}:AllowedSubjects"] = Staying;

        await using SignInModeScene restarted = await StartWithoutTheSecretAsync(installed, kind);

        var wrong = new List<string>();
        if (await restarted.Sessions.ValidateSessionAsync(installed.Removed.RawToken) is not null)
            wrong.Add("the person the variable no longer names is still signed in");
        if (await restarted.Sessions.ValidateSessionAsync(installed.Staying.RawToken) is null)
            wrong.Add("the person the variable still names is signed out");
        if (await restarted.Sessions.ValidateSessionAsync(installed.OwnerToken) is null)
            wrong.Add("the main administrator is signed out");
        Assert.True(wrong.Count == 0,
            $"{kind}, set up {(fromVariables ? "by variables" : "on the page")}: {string.Join("; ", wrong)}");
    }

    /// <summary>Everything that deletes the accounts of other people, for every service.</summary>
    public static TheoryData<LoginKind, bool, bool> EveryDeletion()
    {
        var deletions = new TheoryData<LoginKind, bool, bool>();
        foreach (LoginKind kind in Enum.GetValues<LoginKind>())
        {
            foreach (bool fromVariables in new[] { false, true })
            {
                deletions.Add(kind, fromVariables, false);
                deletions.Add(kind, fromVariables, true);
            }
        }
        return deletions;
    }

    /// <summary>
    /// A new API key and the account reset at the start delete the accounts of other people, except of those a variable
    /// allows. The list of an incomplete service still says who that is.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryDeletion))]
    public async Task APersonTheVariableNamesKeepsTheirAccountAsync(LoginKind kind, bool fromVariables, bool resetAtTheStart)
    {
        Installation installed = await InstallAsync(kind, fromVariables);
        await using SignInModeScene scene = installed.Scene;
        installed.Variables[$"{SectionOf(kind)}:AllowedSubjects"] = Staying;
        await using SignInModeScene restarted = await StartWithoutTheSecretAsync(installed, kind);

        if (resetAtTheStart)
        {
            await using AppDbContext reset = await restarted.Database.Factory.CreateDbContextAsync();
            Assert.False(await reset.AccountResets.AnyAsync(), "the reset has run before, so this start would delete nobody");
            await ActivatorUtilities.CreateInstance<AccountResetService>(restarted.App, reset).RunAsync();
        }
        else
        {
            UserSession owner = Assert.IsType<UserSession>(await restarted.Sessions.ValidateSessionAsync(installed.OwnerToken));
            Assert.IsType<OkObjectResult>(await restarted.Rotation(owner).RegenerateApiKeyAsync());
        }

        await using AppDbContext context = await restarted.Database.Factory.CreateDbContextAsync();
        List<Guid> left = await context.UserAccounts.Select(account => account.Id).ToListAsync();
        var wrong = new List<string>();
        if (!left.Contains(installed.Staying.AccountId))
            wrong.Add("the account of the person the variable names is deleted");
        if (left.Contains(installed.Removed.AccountId))
            wrong.Add("the account of the person it does not name is kept");
        Assert.True(wrong.Count == 0,
            $"{kind}, set up {(fromVariables ? "by variables" : "on the page")}, {(resetAtTheStart ? "account reset" : "new API key")}: "
            + string.Join("; ", wrong));
    }

    /// <summary>Every sign-in service, set up on the page.</summary>
    public static TheoryData<LoginKind> EveryKind()
    {
        var kinds = new TheoryData<LoginKind>();
        foreach (LoginKind kind in Enum.GetValues<LoginKind>())
        {
            kinds.Add(kind);
        }
        return kinds;
    }

    [Theory]
    [MemberData(nameof(EveryKind))]
    public async Task APersonTakenOffTheStoredListIsSignedOutAsync(LoginKind kind)
    {
        Installation installed = await InstallAsync(kind, fromVariables: false);
        await using SignInModeScene scene = installed.Scene;
        scene.State.UpdateAccess(access => access.Logins.Single(login => login.Kind == kind).AllowedSubjects = [Staying]);

        await using SignInModeScene restarted = await StartWithoutTheSecretAsync(installed, kind);

        var wrong = new List<string>();
        if (await restarted.Sessions.ValidateSessionAsync(installed.Removed.RawToken) is not null)
            wrong.Add("the person taken off the stored list is still signed in");
        if (await restarted.Sessions.ValidateSessionAsync(installed.Staying.RawToken) is null)
            wrong.Add("the person still on the stored list is signed out");
        if (await restarted.Sessions.ValidateSessionAsync(installed.OwnerToken) is null)
            wrong.Add("the main administrator is signed out");
        Assert.True(wrong.Count == 0, $"{kind}: {string.Join("; ", wrong)}");
    }

    public static TheoryData<LoginKind, Start> EveryEmptyList()
    {
        var starts = new TheoryData<LoginKind, Start>();
        foreach (LoginKind kind in Enum.GetValues<LoginKind>())
        {
            starts.Add(kind, Start.ListVariableGone);
            starts.Add(kind, Start.StoredListEmpty);
        }
        starts.Add(LoginKind.CustomOidc, Start.VariableNamesNobody);
        starts.Add(LoginKind.CustomOidc, Start.AuthorityMissing);
        return starts;
    }

    [Theory]
    [MemberData(nameof(EveryEmptyList))]
    public async Task AnEmptyListOfAnIncompleteServiceSignsBothPeopleOutAsync(LoginKind kind, Start start)
    {
        bool fromVariables = start != Start.StoredListEmpty;
        Installation installed = await InstallAsync(kind, fromVariables);
        await using SignInModeScene scene = installed.Scene;
        switch (start)
        {
            case Start.StoredListEmpty:
                scene.State.UpdateAccess(access => access.Logins.Single(login => login.Kind == kind).AllowedSubjects = []);
                break;
            case Start.VariableNamesNobody:
                installed.Variables[$"{SectionOf(kind)}:AllowedSubjects"] = ",";
                break;
            case Start.AuthorityMissing:
                installed.Variables.Remove($"{SectionOf(kind)}:Authority");
                break;
        }

        await using SignInModeScene restarted = await StartWithoutTheSecretAsync(installed, kind);

        var wrong = new List<string>();
        if (await restarted.Sessions.ValidateSessionAsync(installed.Removed.RawToken) is not null)
            wrong.Add($"{Removed} is still signed in");
        if (await restarted.Sessions.ValidateSessionAsync(installed.Staying.RawToken) is not null)
            wrong.Add($"{Staying} is still signed in");
        if (await restarted.Sessions.ValidateSessionAsync(installed.OwnerToken) is null)
            wrong.Add("the main administrator is signed out");
        Assert.True(wrong.Count == 0, $"{kind}, {start}: {string.Join("; ", wrong)}");
    }

    public static TheoryData<LoginKind, Start> EveryOtherStart()
    {
        var starts = new TheoryData<LoginKind, Start>();
        // The other services have one issuer each.
        starts.Add(LoginKind.CustomOidc, Start.IssuerUnknown);
        return starts;
    }

    [Theory]
    [MemberData(nameof(EveryOtherStart))]
    public async Task AnyOtherIncompleteServiceSignsNobodyOutAsync(LoginKind kind, Start start)
    {
        Installation installed = await InstallAsync(kind, fromVariables: true);
        await using SignInModeScene scene = installed.Scene;
        if (start == Start.IssuerUnknown)
        {
            // An account link of 1.10.7, which stored no issuer without an owner, and an address that is missing now.
            scene.State.UpdateAccess(access =>
            {
                OidcSettings stored = access.Logins.Single(login => login.Kind == kind);
                stored.OwnerIssuer = null;
                stored.SavedAuthority = null;
            });
            installed.Variables.Remove($"{SectionOf(kind)}:Authority");
            installed.Variables[$"{SectionOf(kind)}:AllowedSubjects"] = Staying;
        }

        await using SignInModeScene restarted = await StartWithoutTheSecretAsync(installed, kind);

        var signedOut = new List<string>();
        if (await restarted.Sessions.ValidateSessionAsync(installed.Removed.RawToken) is null)
            signedOut.Add(Removed);
        if (await restarted.Sessions.ValidateSessionAsync(installed.Staying.RawToken) is null)
            signedOut.Add(Staying);
        Assert.True(signedOut.Count == 0, $"{kind}, {start}: signed out {string.Join(" and ", signedOut)}");
    }

    /// <summary>The next start with these variables and a secret file that is not there.</summary>
    private static async Task<SignInModeScene> StartWithoutTheSecretAsync(Installation installed, LoginKind kind)
    {
        string secret = kind == LoginKind.Apple ? "PrivateKeyFile" : "ClientSecretFile";
        SignInModeScene restarted = installed.Scene.Restart(new Dictionary<string, string?>(installed.Variables)
        {
            [$"{SectionOf(kind)}:{secret}"] = Path.Combine(installed.Scene.Root, "no-such-secret-file")
        });
        await restarted.StartAsync();
        Assert.Null(restarted.Access.GetLoginSettings(AccessService.LoginId(kind), setup: false));
        return restarted;
    }

    /// <summary>
    /// The service works, both people are on its list, and they and the main administrator are signed in.
    /// <see cref="Installation.Variables"/> holds what the service gets from variables, without its list and its secret.
    /// </summary>
    private static async Task<Installation> InstallAsync(LoginKind kind, bool fromVariables)
    {
        using var credentials = new NewCredentialsKeepTheAllowedUsersTests();
        LoginSetupRequest service = credentials.Credentials(kind, "secret", Removed, Staying);
        string section = SectionOf(kind);
        var variables = new Dictionary<string, string?>();
        var first = new Dictionary<string, string?>();
        if (fromVariables)
        {
            variables[$"{section}:ClientId"] = service.ClientId;
            variables[$"{section}:Authority"] = service.Authority;
            variables[$"{section}:Tenant"] = service.Tenant;
            variables[$"{section}:TeamId"] = service.TeamId;
            variables[$"{section}:KeyId"] = service.KeyId;
            first = new Dictionary<string, string?>(variables)
            {
                [$"{section}:ClientSecret"] = service.ClientSecret,
                [$"{section}:PrivateKey"] = service.PrivateKey,
                [$"{section}:AllowedSubjects"] = $"{Removed},{Staying}"
            };
        }
        SignInModeScene scene = await SignInModeScene.CreateAsync(first, access =>
        {
            access.Mode = AccountMode.Oidc;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });
        if (!fromVariables)
            NewCredentialsKeepTheAllowedUsersTests.Connect(scene.Access, service);

        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await scene.SeedAsync(owner);
        return new Installation(
            scene,
            variables,
            await SignInAsync(scene, kind, Removed),
            await SignInAsync(scene, kind, Staying),
            (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).RawToken);
    }

    /// <summary>The person's first sign-in through the service.</summary>
    private static async Task<ExternalSignInResult> SignInAsync(SignInModeScene scene, LoginKind kind, string subject)
    {
        Assert.True(NewCredentialsKeepTheAllowedUsersTests.MaySignIn(scene.Access, kind, subject));
        OidcSettings login = Assert.IsType<OidcSettings>(scene.Access.GetLoginSettings(AccessService.LoginId(kind), setup: false));
        return Assert.IsType<ExternalSignInResult>(await ActivatorUtilities.CreateInstance<ExternalSignInService>(scene.App)
            .TryCreateSessionAsync(
                login,
                owner: false,
                NewCredentialsKeepTheAllowedUsersTests.IssuerOf(login),
                subject,
                new DefaultHttpContext { RequestServices = scene.App }));
    }

    private static string SectionOf(LoginKind kind) => $"Security:{NewCredentialsKeepTheAllowedUsersTests.SectionOf(kind)}";

    /// <summary>The installation before the restart, with the sign-ins of the three browsers.</summary>
    private sealed record Installation(
        SignInModeScene Scene,
        Dictionary<string, string?> Variables,
        ExternalSignInResult Removed,
        ExternalSignInResult Staying,
        string OwnerToken);
}
