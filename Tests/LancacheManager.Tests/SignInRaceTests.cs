using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Sign-in and account writes that land while another request changes the same thing: a password
/// sign-in while the sign-in mode is saved, and the delete of every account while another request
/// deletes or adds one. Also a setup sign-in that saved its login before the database failed: the
/// browser is told the setup is saved.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SignInRaceTests : IDisposable
{
    private const string MemberPassword = "member-password";
    private const string GuestToken = "guest-token-before-the-setup";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-sign-in-race-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(LoginKind.GitHub)]
    [InlineData(LoginKind.CustomOidc)]
    public async Task ASetupSignInWhoseGuestEndFailsAfterTheLoginIsSaved_LandsOnTheSetupSavedPageAsync(LoginKind kind)
    {
        await using var database = await TestDatabase.CreateAsync();
        var state = StateTestMethods.CreateStateService(Path.Combine(_root, kind.ToString()));
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var access = new AccessService(state, new ConfigurationBuilder().Build(), database.Factory);
        var loginId = AccessService.LoginId(kind);
        access.Apply(ExternalSignInDatabaseOutageTests.SetupRequest(kind, clientId: $"{kind}-client"), null);
        var pending = Assert.IsType<OidcSettings>(access.GetLoginSettings(loginId, setup: true));
        var guestId = Guid.NewGuid();
        await using (var seed = await database.Factory.CreateDbContextAsync())
        {
            seed.UserSessions.Add(new UserSession
            {
                Id = guestId,
                SessionTokenHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(GuestToken))),
                SessionType = SessionType.Guest,
                IpAddress = "10.0.0.5",
                UserAgent = "browser",
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                LastSeenAtUtc = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        // The setup sign-in comes from a browser that holds a guest session, and the database fails while that
        // guest session is ended, after the login was saved.
        var refusal = new ExternalSignInLateCleanupFailurePageTests.LateDatabaseFailure(
            saving: context => context.ChangeTracker.Entries<UserSession>().Any(entry =>
                entry.State == EntityState.Modified && entry.Entity.Id == guestId && entry.Entity.IsRevoked),
            reading: _ => false);
        var refusing = ExternalSignInLateCleanupFailurePageTests.Failing(database, refusal);
        var signIns = ExternalSignInLateCleanupFailurePageTests.SignIns(access, refusing, state, notifications);
        await using var app = new ServiceCollection().BuildServiceProvider();
        var (callback, thrown) = await ExternalSignInDatabaseOutageTests.CallbackCatchingAsync(kind, access, signIns,
            ExternalSignInDatabaseOutageTests.Transaction(loginId, pending.Revision, setup: true), app,
            $"LancacheManager.Session={GuestToken}");

        Assert.True(refusal.Failed, "the guest session end was never refused, so this case proves nothing");
        Assert.Null(thrown);
        Assert.NotNull(access.GetLoginSettings(loginId, setup: false));
        Assert.Equal(
            $"/?accessSetup=1&loginTest=success&loginId={Uri.EscapeDataString(loginId)}",
            callback!.Response.Headers.Location.ToString());
    }

    [Fact]
    public async Task APasswordSignInWhileSingleSignOnOnlyIsSaved_EndsTheNewSessionAsync()
    {
        var (scene, owner, member) = await SceneAsync();
        await using var _ = scene;

        var answer = await SignInDuringSaveAsync(scene, owner, member, AccountMode.Oidc);

        var refused = Assert.IsType<ObjectResult>(answer.Result);
        Assert.Equal(StatusCodes.Status401Unauthorized, refused.StatusCode);
        Assert.Equal(CredentialRefusalResponse.InvalidCredentials, Assert.IsType<CredentialRefusalResponse>(refused.Value).StageKey);
        Assert.True(await MemberSessionRevokedAsync(scene, member),
            "a member's password session made while single sign-on only was saved outlived the switch");
    }

    [Fact]
    public async Task APasswordSignInWhileKeyAndPasswordIsSaved_KeepsTheNewSessionAsync()
    {
        var (scene, owner, member) = await SceneAsync();
        await using var _ = scene;

        var answer = await SignInDuringSaveAsync(scene, owner, member, AccountMode.ApiKeyPassword);

        Assert.IsType<OkObjectResult>(answer.Result);
        Assert.False(await MemberSessionRevokedAsync(scene, member),
            "a member's password session ended though the saved mode still signs in with a password");
    }

    [Fact]
    public async Task DeletingEveryAccountWhileTwoAreDeletedElsewhere_DeletesTheRestAndAuditsEachOnceAsync()
    {
        var (scene, accounts) = await AccountsAsync(5);
        await using var _ = scene;
        var (access, loads) = LoadWatchingAccess(scene, async load =>
        {
            if (load <= 2)
                await DeleteElsewhereAsync(scene, accounts[load - 1].Id);
        });

        var deleted = (await access.DeleteEveryAccountAsync(null, null, scene.App)).Deleted;

        Assert.Equal(3, loads());
        Assert.Equal(3, deleted);
        Assert.Empty((await scene.LeftoverAccountsAsync()).Usernames);
        Assert.Equal(
            accounts.Skip(2).Select(account => (Guid?)account.Id).Order(),
            (await AuditedAsync(scene)).Order());
    }

    [Fact]
    public async Task AnAccountAddedBeforeTheRetry_IsDeletedWithItsSavedLoginAsync()
    {
        var (scene, accounts) = await AccountsAsync(2);
        await using var _ = scene;
        var added = SignInModeScene.Account(Guid.NewGuid(), "added", SessionType.User, mainAdmin: false);
        var (access, _) = LoadWatchingAccess(scene, async load =>
        {
            if (load != 1)
                return;
            await DeleteElsewhereAsync(scene, accounts[0].Id);
            await scene.SeedAsync(added);
            scene.Logins.Storage.SaveSavedLogin(added.Id, scene.Logins.Credentials());
            Assert.True(File.Exists(scene.Logins.SavedPath(added.Id)), "the added account's saved login was not written");
        });

        await access.DeleteEveryAccountAsync(null, null, scene.App);

        Assert.Empty((await scene.LeftoverAccountsAsync()).Usernames);
        Assert.False(File.Exists(scene.Logins.SavedPath(added.Id)),
            "the account added between the load and the retry kept its saved game login");
    }

    [Fact]
    public async Task DeletingEveryAccountWhileThreeAreDeletedElsewhere_StopsAndKeepsTheRestAsync()
    {
        var (scene, accounts) = await AccountsAsync(5);
        await using var _ = scene;
        var (access, loads) = LoadWatchingAccess(scene, load => DeleteElsewhereAsync(scene, accounts[load - 1].Id));

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => access.DeleteEveryAccountAsync(null, null, scene.App));

        Assert.Equal(3, loads());
        Assert.Equal(
            accounts.Skip(3).Select(account => account.Username).Order(),
            (await scene.LeftoverAccountsAsync()).Usernames.Order());
        Assert.Empty(await AuditedAsync(scene));
    }

    /// <summary>A finished password setup with an owner and a member who signs in with a password.</summary>
    private static async Task<(SignInModeScene Scene, UserAccount Owner, UserAccount Member)> SceneAsync()
    {
        var owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        var member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        member.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(member, MemberPassword);
        var scene = await SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
        {
            access.Mode = AccountMode.Password;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
            access.Logins.Add(new OidcSettings
            {
                Id = "github",
                Kind = LoginKind.GitHub,
                ClientId = "github-client",
                ClientSecret = "secret",
                DisplayName = "GitHub"
            });
        });
        await scene.SeedAsync(owner, member);
        return (scene, owner, member);
    }

    /// <summary>
    /// The member's password sign-in, with the owner saving <paramref name="mode"/> after the sign-in read
    /// the mode and before it made its session.
    /// </summary>
    private static async Task<ActionResult<LoginResponse>> SignInDuringSaveAsync(
        SignInModeScene scene, UserAccount owner, UserAccount member, AccountMode mode)
    {
        var saving = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
        var app = scene.App;
        var controller = new AuthController(
            app.GetRequiredService<SessionService>(),
            NullLogger<AuthController>.Instance,
            app.GetRequiredService<IDbContextFactory<AppDbContext>>(),
            app.GetRequiredService<StateService>(),
            app.GetRequiredService<ISignalRNotificationService>(),
            app.GetRequiredService<ApiKeyService>(),
            app.GetRequiredService<IPasswordHasher<UserAccount>>(),
            app.GetRequiredService<AccountLockout>(),
            app.GetRequiredService<IdentityAuditService>(),
            app.GetRequiredService<AccessService>())
        {
            AccessModeRead = async () =>
            {
                var saved = await scene.Controller<AccessController>(saving)
                    .SetUpAsync(new AccessSetupRequest { Mode = mode, ApiKey = scene.ApiKey.GetApiKey() });
                Assert.True(saved.Result is OkObjectResult, $"saving {mode} was answered {(saved.Result as ObjectResult)?.StatusCode}");
            }
        };
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = app } };
        return await controller.LoginAsync(new LoginRequest { Username = member.Username, Password = MemberPassword });
    }

    private static async Task<bool> MemberSessionRevokedAsync(SignInModeScene scene, UserAccount member)
    {
        await using var read = await scene.Database.Factory.CreateDbContextAsync();
        return (await read.UserSessions.SingleAsync(session => session.AccountId == member.Id)).IsRevoked;
    }

    private static async Task<(SignInModeScene Scene, List<UserAccount> Accounts)> AccountsAsync(int count)
    {
        var scene = await SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
        {
            access.Mode = AccountMode.ApiKeyPassword;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });
        var accounts = Enumerable.Range(0, count)
            .Select(index => SignInModeScene.Account(Guid.NewGuid(), $"account-{index}", SessionType.User, mainAdmin: false))
            .ToList();
        await scene.SeedAsync([.. accounts]);
        return (scene, accounts);
    }

    /// <summary>
    /// An access service on the scene's database that runs <paramref name="loaded"/> after each account
    /// load is sent, with the load's number, before its rows are read; <c>Loads</c> reads how many loads ran.
    /// </summary>
    private static (AccessService Access, Func<int> Loads) LoadWatchingAccess(SignInModeScene scene, Func<int, Task> loaded)
    {
        var count = 0;
        var gate = new CleanupCommandGate
        {
            ReaderFinished = async (command, _) =>
            {
                if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.Ordinal)
                    && command.CommandText.Contains("FROM \"UserAccounts\"", StringComparison.Ordinal))
                    await loaded(++count);
            }
        };
        var access = new AccessService(
            scene.State,
            new ConfigurationBuilder().Build(),
            new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(scene.Database.Options).AddInterceptors(gate).Options));
        return (access, () => count);
    }

    /// <summary>Another request deletes the account.</summary>
    private static async Task DeleteElsewhereAsync(SignInModeScene scene, Guid accountId)
    {
        await using var other = await scene.Database.Factory.CreateDbContextAsync();
        await other.UserAccounts.Where(account => account.Id == accountId).ExecuteDeleteAsync();
    }

    /// <summary>The account each account-deleted audit row names, one entry per row.</summary>
    private static async Task<List<Guid?>> AuditedAsync(SignInModeScene scene)
    {
        await using var read = await scene.Database.Factory.CreateDbContextAsync();
        return await read.IdentityAuditEntries
            .Where(entry => entry.Event == IdentityAuditEvent.AccountDeleted)
            .Select(entry => entry.TargetAccountId)
            .ToListAsync();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
