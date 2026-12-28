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
/// sign-in while the sign-in mode or the password is saved, and the delete of every account while another request
/// deletes or adds one. Also a setup sign-in that saved its login before the database failed: the
/// browser is told the setup is saved.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SignInRaceTests : IDisposable
{
    internal const string MemberPassword = "member-password";
    private const string NewMemberPassword = "Chosen-Badger-3";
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

        AssertInvalidCredentials(answer);
        Assert.True(await MemberSessionRevokedAsync(scene, member),
            "a member's password session made while single sign-on only was saved outlived the switch");
    }

    /// <summary>
    /// The owner sets a new password for the member after the old one was checked. The sign-in with the old
    /// one is refused like any wrong password, the browser keeps the session it held, and the new password
    /// stays, also when the checked hash was due for a rewrite.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APasswordSignInWhileThePasswordIsReplaced_IsRefusedAndTheNewPasswordStaysAsync(bool dueForRewrite)
    {
        (SignInModeScene scene, UserAccount owner, UserAccount member) = await SceneAsync();
        await using SignInModeScene installation = scene;
        if (dueForRewrite)
            await StoreMemberHashAsync(scene.Database.Factory, member.Id, AccountLoginTests.NewHasher(1_000).HashPassword(member, MemberPassword));
        UserSession saving = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
        (string heldToken, _) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        var request = new DefaultHttpContext();
        request.Request.Headers.Cookie = $"LancacheManager.Session={heldToken}";

        ActionResult<LoginResponse> answer = await SignInAsync(scene, member, async () =>
        {
            ActionResult<AccountResponse> edited = await scene.Controller<AccountsController>(saving)
                .EditAccountAsync(member.Id, new EditAccountRequest { Username = member.Username, Password = NewMemberPassword });
            Assert.IsType<OkObjectResult>(edited.Result);
        }, request);

        AssertInvalidCredentials(answer);
        Assert.Empty(request.Response.Headers.SetCookie.ToString());
        Assert.True(await MemberSessionRevokedAsync(scene, member), "the old password left a live session behind");
        Assert.NotNull(await scene.Sessions.ValidateSessionAsync(heldToken));
        Assert.Equal(
            PasswordVerificationResult.Success,
            new PasswordHasher<UserAccount>().VerifyHashedPassword(
                member, await AccountLoginTests.StoredHashAsync(scene.Database, member.Id), NewMemberPassword));
        await using AppDbContext read = await scene.Database.Factory.CreateDbContextAsync();
        List<IdentityAuditEvent> audited = await read.IdentityAuditEntries
            .Where(entry => entry.TargetAccountId == member.Id && entry.Event != IdentityAuditEvent.PasswordChanged)
            .Select(entry => entry.Event)
            .ToListAsync();
        Assert.Equal([IdentityAuditEvent.LoginFailed], audited);
    }

    /// <summary>
    /// A change that leaves the typed password in force does not refuse the sign-in, and a hash another
    /// sign-in already rewrote is not written a second time.
    /// </summary>
    [Theory]
    [InlineData("renamed")]
    [InlineData("hash rewritten")]
    public async Task APasswordSignInBesideAnotherChangeOfTheAccount_SignsInAsync(string change)
    {
        (SignInModeScene scene, UserAccount owner, UserAccount member) = await SceneAsync();
        await using SignInModeScene installation = scene;
        await StoreMemberHashAsync(scene.Database.Factory, member.Id, AccountLoginTests.NewHasher(1_000).HashPassword(member, MemberPassword));
        UserSession saving = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
        string rewritten = new PasswordHasher<UserAccount>().HashPassword(member, MemberPassword);

        ActionResult<LoginResponse> answer = await SignInAsync(scene, member, async () =>
        {
            if (change == "hash rewritten")
            {
                await StoreMemberHashAsync(scene.Database.Factory, member.Id, rewritten);
                return;
            }
            ActionResult<AccountResponse> edited = await scene.Controller<AccountsController>(saving)
                .EditAccountAsync(member.Id, new EditAccountRequest { Username = "renamed" });
            Assert.IsType<OkObjectResult>(edited.Result);
        });

        Assert.IsType<OkObjectResult>(answer.Result);
        Assert.False(await MemberSessionRevokedAsync(scene, member));
        string stored = await AccountLoginTests.StoredHashAsync(scene.Database, member.Id);
        Assert.Equal(
            PasswordVerificationResult.Success,
            new PasswordHasher<UserAccount>().VerifyHashedPassword(member, stored, MemberPassword));
        if (change == "hash rewritten")
            Assert.Equal(rewritten, stored);
    }

    /// <summary>
    /// A password change holds the account lock from its read to its save. The sign-in waits for that save
    /// before it compares the hash, so it cannot read the old hash and then store over the new one.
    /// </summary>
    [Fact]
    public async Task APasswordSignInBesideAPasswordChangeBeingSaved_WaitsForTheSaveAsync()
    {
        (SignInModeScene scene, _, UserAccount member) = await SceneAsync();
        await using SignInModeScene installation = scene;
        Task<ActionResult<LoginResponse>> signingIn;
        bool waited;
        await AccountsController._accountWriteLock.WaitAsync();
        try
        {
            signingIn = SignInAsync(scene, member, () => Task.CompletedTask);
            // Passes after the full second; a sign-in that does not wait ends long before it.
            await Task.WhenAny(signingIn, Task.Delay(TimeSpan.FromSeconds(1)));
            waited = !signingIn.IsCompleted;
            await StoreMemberHashAsync(scene.Database.Factory, member.Id, new PasswordHasher<UserAccount>().HashPassword(member, NewMemberPassword));
        }
        finally
        {
            AccountsController._accountWriteLock.Release();
        }

        ActionResult<LoginResponse> answer = await signingIn;
        Assert.True(waited, "the sign-in did not wait for the password change");
        AssertInvalidCredentials(answer);
        Assert.True(await MemberSessionRevokedAsync(scene, member), "the old password left a live session behind");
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
        (IDbContextFactory<AppDbContext> contexts, Func<int> loads) = scene.WatchAccountLoads(async load =>
        {
            if (load <= 2)
                await scene.DeleteElsewhereAsync(accounts[load - 1].Id);
        });
        var access = new AccessService(scene.State, new ConfigurationBuilder().Build(), contexts);

        var deleted = (await access.DeleteEveryAccountAsync(null, null, scene.App)).Deleted;

        // Three attempts, and one more look for an account that was saved meanwhile.
        Assert.Equal(4, loads());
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
        IDbContextFactory<AppDbContext> contexts = scene.WatchAccountLoads(async load =>
        {
            if (load != 1)
                return;
            await scene.DeleteElsewhereAsync(accounts[0].Id);
            await scene.SeedAsync(added);
            scene.Logins.Storage.SaveSavedLogin(added.Id, scene.Logins.Credentials());
            Assert.True(File.Exists(scene.Logins.SavedPath(added.Id)), "the added account's saved login was not written");
        }).Contexts;
        var access = new AccessService(scene.State, new ConfigurationBuilder().Build(), contexts);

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
        (IDbContextFactory<AppDbContext> contexts, Func<int> loads) = scene.WatchAccountLoads(
            load => scene.DeleteElsewhereAsync(accounts[load - 1].Id));
        var access = new AccessService(scene.State, new ConfigurationBuilder().Build(), contexts);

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
        UserSession saving = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
        return await SignInAsync(scene, member, async () =>
        {
            ActionResult<AccessSetupResponse> saved = await scene.Controller<AccessController>(saving)
                .SetUpAsync(new AccessSetupRequest { Mode = mode, ApiKey = scene.ApiKey.GetApiKey() });
            Assert.True(saved.Result is OkObjectResult, $"saving {mode} was answered {(saved.Result as ObjectResult)?.StatusCode}");
        });
    }

    /// <summary>
    /// The member's password sign-in, with <paramref name="meanwhile"/> run after the password was checked
    /// and before the session is made. <paramref name="request"/> is the browser's request, a new one when null.
    /// </summary>
    internal static async Task<ActionResult<LoginResponse>> SignInAsync(
        SignInModeScene scene, UserAccount member, Func<Task> meanwhile, DefaultHttpContext? request = null)
    {
        ServiceProvider app = scene.App;
        request ??= new DefaultHttpContext();
        request.RequestServices = app;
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
            AccessModeRead = meanwhile
        };
        controller.ControllerContext = new ControllerContext { HttpContext = request };
        return await controller.LoginAsync(new LoginRequest { Username = member.Username, Password = MemberPassword });
    }

    /// <summary>Stores the account's password hash as another request would, with no sign-in or edit around it.</summary>
    internal static async Task StoreMemberHashAsync(IDbContextFactory<AppDbContext> contexts, Guid accountId, string hash)
    {
        await using AppDbContext context = await contexts.CreateDbContextAsync();
        await context.UserAccounts.Where(account => account.Id == accountId)
            .ExecuteUpdateAsync(update => update.SetProperty(account => account.PasswordHash, hash));
    }

    internal static void AssertInvalidCredentials(ActionResult<LoginResponse> answer)
    {
        ObjectResult refused = Assert.IsType<ObjectResult>(answer.Result);
        Assert.Equal(StatusCodes.Status401Unauthorized, refused.StatusCode);
        Assert.Equal(CredentialRefusalResponse.InvalidCredentials, Assert.IsType<CredentialRefusalResponse>(refused.Value).StageKey);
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
