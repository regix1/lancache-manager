using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace LancacheManager.Tests;

/// <summary>
/// A list of allowed users can be stored although the sign-in status cannot name it to the browser that opens the
/// sign-in settings. The status then says that there is one, so the page does not take it for an empty list, and new
/// credentials saved without a word about the list leave its people allowed.
/// </summary>
// The scenes write the process-wide shared session, so this runs with the other classes that touch it.
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AllowedUsersThePageCannotNameTests : IDisposable
{
    private const string Member = "allowed-member";
    private const string Address = "https://login.example.test";
    private const string Elsewhere = "https://elsewhere.example.test";
    private const string Tenant = "3f2b1c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d";
    private const string OtherTenant = "9f2b1c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d";
    private const string SecretVariable = "Security:GitHub:ClientSecret";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-unnamed-allowed-users-{Guid.NewGuid():N}");
    private readonly string _appleKey = SocialLoginTests.NewAppleKey();

    public AllowedUsersThePageCannotNameTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Sign-in is off and the database does not answer while the status asks whether an account exists.</summary>
    [Fact]
    public async Task TheListOutlivesAPageReadWhileTheAccountsCannotBeReadAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.GitHubInstallationAsync(
            AccountMode.Unauthenticated, github => github.AllowedSubjects = [Member]);
        (string RawToken, UserSession Session)? shared =
            await scene.Sessions.GetOrCreateAuthDisabledAdminSessionAsync(new DefaultHttpContext());
        Assert.NotNull(shared);
        var withoutDatabase = new AccessService(
            scene.State, new ConfigurationBuilder().Build(), new ThrowingDbContextFactory());

        await AssertListOutlivesReadAndSaveAsync(
            scene, () => StatusAsync(scene, shared.Value.Session, withoutDatabase), callerMayBeTold: false);
    }

    /// <summary>
    /// Single sign-on is on and the owner deletes every account. Whoever opens the settings next is signed in to nothing.
    /// </summary>
    [Fact]
    public async Task TheListOutlivesAPageReadAfterEveryAccountWasDeletedAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.GitHubInstallationAsync(
            AccountMode.ApiKeyOidc, github => github.AllowedSubjects = [Member]);
        UserSession owner = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);
        Assert.IsType<OkObjectResult>((await scene.Controller<AccountsController>(owner).WipeAccountsAsync()).Result);
        Assert.Empty((await scene.LeftoverAccountsAsync()).Usernames);
        Assert.True(NewCredentialsKeepTheAllowedUsersTests.MaySignIn(scene.Access, LoginKind.GitHub, Member),
            "the delete itself took the person off the list, so the test proves nothing");

        await AssertListOutlivesReadAndSaveAsync(scene, () => StatusAsync(scene, null), callerMayBeTold: false);
    }

    /// <summary>
    /// The client secret came from a variable that is gone after a restart, so the stored service is not complete. The
    /// owner opens the settings to type the secret, with another variable of the service still set or with none left.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheListOutlivesAPageReadWhileTheServiceIsIncompleteAsync(bool anotherVariableIsSet)
    {
        await using SignInModeScene installation = await SignInModeScene.CreateAsync(
            new Dictionary<string, string?> { [SecretVariable] = "secret-from-the-environment" },
            access =>
            {
                access.Mode = AccountMode.ApiKeyOidc;
                access.SetupVersion = AccessSettings.RequiredSetupVersion;
            });
        NewCredentialsKeepTheAllowedUsersTests.Connect(installation.Access, new LoginSetupRequest
        {
            Kind = LoginKind.GitHub,
            ClientId = "client",
            AllowedSubjects = [Member]
        });
        Assert.True(NewCredentialsKeepTheAllowedUsersTests.MaySignIn(installation.Access, LoginKind.GitHub, Member));

        await using SignInModeScene restarted = installation.Restart(anotherVariableIsSet
            ? new Dictionary<string, string?> { ["Security:GitHub:DisplayName"] = "Company sign-in" }
            : new Dictionary<string, string?>());
        Assert.Null(restarted.Access.GetLoginSettings("github", setup: false));
        UserSession owner = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(restarted);

        await AssertListOutlivesReadAndSaveAsync(restarted, () => StatusAsync(restarted, owner), callerMayBeTold: true);
    }

    /// <summary>
    /// Every setting a service cannot work without, of every service, taken out of the environment. The owner types it on
    /// the page and says nothing about the allowed users: they stay allowed at the same address and nowhere else.
    /// </summary>
    [Fact]
    public void AMissingSettingTypedAgainKeepsTheAllowedUsers()
    {
        var wrong = new List<string>();
        int missingSettings = 0;
        foreach (LoginKind kind in Enum.GetValues<LoginKind>())
        {
            Dictionary<EnvironmentField, string> settings = SettingsOf(kind);
            foreach ((EnvironmentField missing, string value) in settings)
            {
                (string Typed, bool Allowed)[] attempts = missing switch
                {
                    EnvironmentField.Authority => [(value, true), (Elsewhere, false)],
                    EnvironmentField.Tenant => [(value, true), (OtherTenant, false)],
                    _ => [(value, true)]
                };
                foreach ((string typed, bool allowed) in attempts)
                {
                    string root = Path.Combine(_root, Guid.NewGuid().ToString("N"));
                    NewCredentialsKeepTheAllowedUsersTests.Connect(
                        StateTestMethods.NewAccessService(root, Variables(kind, settings)),
                        new LoginSetupRequest { Kind = kind, AllowedSubjects = [Member] });

                    AccessService access = StateTestMethods.NewAccessService(
                        root, Variables(kind, settings.Where(setting => setting.Key != missing)));
                    Assert.Null(access.GetLoginSettings(AccessService.LoginId(kind), setup: false));
                    missingSettings++;
                    NewCredentialsKeepTheAllowedUsersTests.Connect(access, Typing(kind, missing, typed));

                    if (NewCredentialsKeepTheAllowedUsersTests.MaySignIn(access, kind, Member) != allowed)
                    {
                        wrong.Add($"{kind} without its {missing}: the user of the stored list is "
                            + (allowed ? "refused" : "let in at another address"));
                    }
                }
            }
        }

        Assert.True(missingSettings > 0, "no service became incomplete, so the test proves nothing");
        Assert.True(wrong.Count == 0,
            $"after the missing setting was typed, without a word about the allowed users: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// The page reads the status and saves new credentials with the list left alone. It can only leave the list out of the
    /// save when the status is not the one an installation without a list gives; else it sends its empty box.
    /// </summary>
    private static async Task AssertListOutlivesReadAndSaveAsync(
        SignInModeScene scene, Func<Task<string>> read, bool callerMayBeTold)
    {
        string status = await read();
        StoreList(scene, []);
        string statusWithoutAList = await read();
        StoreList(scene, [Member]);
        Assert.Equal(status, await read());

        var wrong = new List<string>();
        bool told = status != statusWithoutAList;
        if (!told)
            wrong.Add("the status is the one an installation without a list gives, so the page shows an empty box");
        if (!callerMayBeTold && status.Contains(Member, StringComparison.Ordinal))
            wrong.Add("the status names the allowed user to a caller who may not know them");

        NewCredentialsKeepTheAllowedUsersTests.Connect(scene.Access, new LoginSetupRequest
        {
            Kind = LoginKind.GitHub,
            ClientId = "new-client",
            ClientSecret = "new-secret",
            AllowedSubjects = told ? null : []
        });
        if (!NewCredentialsKeepTheAllowedUsersTests.MaySignIn(scene.Access, LoginKind.GitHub, Member))
            wrong.Add("after the save the allowed user is refused");

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private static void StoreList(SignInModeScene scene, List<string> allowed)
        => scene.State.UpdateAccess(access => Assert.Single(access.Logins).AllowedSubjects = allowed);

    /// <summary>The sign-in status as text, without the end of the session, which moves with every read.</summary>
    private static async Task<string> StatusAsync(SignInModeScene scene, UserSession? caller, params object[] parts)
    {
        AuthStatusResponse status = await AllowedUsersTheStatusHidesTests.StatusAsync(scene, caller, parts);
        status.ExpiresAt = null;
        return JsonSerializer.Serialize(status);
    }

    /// <summary>The settings a service cannot work without.</summary>
    private Dictionary<EnvironmentField, string> SettingsOf(LoginKind kind)
    {
        var settings = new Dictionary<EnvironmentField, string> { [EnvironmentField.ClientId] = "client" };
        if (kind == LoginKind.Apple)
        {
            settings[EnvironmentField.TeamId] = "TEAM123456";
            settings[EnvironmentField.KeyId] = "KEY1234567";
            settings[EnvironmentField.PrivateKey] = _appleKey;
        }
        else
        {
            settings[EnvironmentField.ClientSecret] = "secret";
        }
        if (kind == LoginKind.CustomOidc)
            settings[EnvironmentField.Authority] = Address;
        if (kind == LoginKind.Microsoft)
            settings[EnvironmentField.Tenant] = Tenant;
        return settings;
    }

    private static (string Key, string? Value)[] Variables(LoginKind kind, IEnumerable<KeyValuePair<EnvironmentField, string>> settings)
        => [.. settings.Select(setting => (
            $"Security:{NewCredentialsKeepTheAllowedUsersTests.SectionOf(kind)}:{setting.Key}", (string?)setting.Value))];

    /// <summary>What the page sends when only one setting is typed and the environment supplies the others.</summary>
    private static LoginSetupRequest Typing(LoginKind kind, EnvironmentField field, string value)
    {
        string? Typed(EnvironmentField candidate) => candidate == field ? value : null;
        return new LoginSetupRequest
        {
            Kind = kind,
            ClientId = Typed(EnvironmentField.ClientId) ?? string.Empty,
            ClientSecret = Typed(EnvironmentField.ClientSecret) ?? string.Empty,
            Authority = Typed(EnvironmentField.Authority),
            Tenant = Typed(EnvironmentField.Tenant),
            TeamId = Typed(EnvironmentField.TeamId),
            KeyId = Typed(EnvironmentField.KeyId),
            PrivateKey = Typed(EnvironmentField.PrivateKey)
        };
    }
}
