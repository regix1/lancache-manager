using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// With sign-in off no account exists. Each account write checks the mode before it saves, so the switch to
/// sign-in off can save its mode between that check and the save, after its own account delete has run. The
/// switch is run inside that gap here: while an external sign-in saves its new account (a member's, and an
/// owner's, which the login already names as its owner), while the first administrator's password is hashed,
/// and while an administrator's Create account hashes the new password. Each must leave no account and no
/// live account session once sign-in is off.
/// </summary>
// Ending every session touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AccountWriteDuringSignInOffSwitchTests
{
    private const string GitHubIssuer = "https://github.com";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExternalSignInWhoseAccountSaveLandsAfterTheSwitch_LeavesNoAccountAsync(bool owner)
    {
        var ownerAccountId = Guid.NewGuid();
        await using var installation = await InstallationAsync(login =>
        {
            if (!owner)
                return;
            login.OwnerIssuer = GitHubIssuer;
            login.OwnerSubject = "owner-subject";
            login.OwnerAccountId = ownerAccountId;
        });
        UserSession? switcher = null;
        if (!owner)
        {
            // The member signs in while the owner, signed in already, turns sign-in off. An owner whose account
            // is not saved yet has none of its own to switch from, so the switch then runs with no account.
            var ownerAccount = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
            await installation.SeedAsync(ownerAccount);
            (_, switcher) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), ownerAccount);
        }

        var switchOnAccountSave = new SwitchOnAccountSave(() => SwitchToUnauthenticatedAsync(installation, switcher));
        var callbackDatabase = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(installation.Database.Options)
            .AddInterceptors(switchOnAccountSave)
            .Options);
        var signIns = new ExternalSignInService(
            installation.Access,
            callbackDatabase,
            installation.Sessions,
            installation.App.GetRequiredService<ISignalRNotificationService>(),
            NullLogger<ExternalSignInService>.Instance);
        var settings = Assert.IsType<OidcSettings>(installation.Access.GetLoginSettings("github", setup: false));

        var signIn = await signIns.TryCreateSessionAsync(
            settings,
            owner,
            GitHubIssuer,
            owner ? "owner-subject" : "member-subject",
            new DefaultHttpContext { RequestServices = installation.App });

        Assert.True(switchOnAccountSave.Switched is OkObjectResult,
            $"the switch inside the account save was answered {(switchOnAccountSave.Switched as ObjectResult)?.StatusCode}");
        Assert.False(installation.Access.IsAuthenticationEnabled(), "the switch did not turn sign-in off");
        Assert.Null(signIn);
        await AssertNoAccountAsync(installation, owner ? "an owner's sign-in" : "a member's sign-in");
    }

    [Fact]
    public async Task AFirstAdministratorSavedAfterTheSwitch_IsTakenBackAsync()
    {
        await using var installation = await InstallationAsync(_ => { });
        var hashing = new SwitchWhileHashing(() => SwitchToUnauthenticatedAsync(installation, caller: null));
        var controller = ActivatorUtilities.CreateInstance<AccountSetupController>(installation.App, (IPasswordHasher<UserAccount>)hashing);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = installation.App } };

        var created = await controller.CreateFirstAdminAsync(new AccountCredentialsRequest
        {
            Username = "admin",
            Password = "Correct-Horse-9",
            ApiKey = installation.ApiKey.GetApiKey()
        });

        Assert.True(hashing.Switched is OkObjectResult,
            $"the switch inside the password hash was answered {(hashing.Switched as ObjectResult)?.StatusCode}");
        var conflict = Assert.IsType<ConflictObjectResult>(created.Result);
        Assert.Equal(AccountSetupRefusalResponse.SignInOff, Assert.IsType<AccountSetupRefusalResponse>(conflict.Value).StageKey);
        await AssertNoAccountAsync(installation, "the first administrator's create");
    }

    [Fact]
    public async Task AnAccountCreatedAfterTheSwitch_IsTakenBackAsync()
    {
        await using var installation = await InstallationAsync(_ => { });
        var ownerAccount = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(ownerAccount);
        var (_, ownerSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), ownerAccount);
        var hashing = new SwitchWhileHashing(() => SwitchToUnauthenticatedAsync(installation, ownerSession));
        var controller = ActivatorUtilities.CreateInstance<AccountsController>(installation.App, (IPasswordHasher<UserAccount>)hashing);
        var request = new DefaultHttpContext { RequestServices = installation.App };
        request.Items["Session"] = ownerSession;
        controller.ControllerContext = new ControllerContext { HttpContext = request };

        var created = await controller.CreateAccountAsync(new CreateAccountRequest
        {
            Username = "member",
            Password = "Correct-Horse-9"
        });

        Assert.True(hashing.Switched is OkObjectResult,
            $"the switch inside the password hash was answered {(hashing.Switched as ObjectResult)?.StatusCode}");
        var conflict = Assert.IsType<ConflictObjectResult>(created.Result);
        Assert.Equal(AccountRefusalResponse.SignInOff, Assert.IsType<AccountRefusalResponse>(conflict.Value).StageKey);
        await AssertNoAccountAsync(installation, "an administrator's Create account");
    }

    private static Task<SignInModeScene> InstallationAsync(Action<OidcSettings> login)
        => SignInModeScene.CreateAsync(
            new Dictionary<string, string?>(),
            access =>
            {
                var github = new OidcSettings
                {
                    Id = "github",
                    Kind = LoginKind.GitHub,
                    ClientId = "github-client",
                    ClientSecret = "secret",
                    DisplayName = "GitHub"
                };
                login(github);
                access.Mode = AccountMode.ApiKeyOidc;
                access.SetupVersion = AccessSettings.RequiredSetupVersion;
                access.Logins.Add(github);
            });

    /// <summary>The confirmed switch to unauthenticated mode, confirming the count the table holds now.</summary>
    private static async Task<IActionResult?> SwitchToUnauthenticatedAsync(SignInModeScene installation, UserSession? caller)
    {
        var count = (await installation.Access.AccountIdsAsync()).Count;
        var saved = await installation.Controller<AccessController>(caller).SetUpAsync(
            installation.UnauthenticatedSwitchRequest(count));
        return saved.Result;
    }

    private static async Task AssertNoAccountAsync(SignInModeScene installation, string write)
    {
        var (accounts, liveSessions) = await installation.LeftoverAccountsAsync();
        Assert.True(accounts.Count == 0 && liveSessions == 0,
            $"{write} that saved after the switch left {accounts.Count} account(s) ({string.Join(", ", accounts)}) "
            + $"and {liveSessions} live account session(s) with sign-in off");
    }

    /// <summary>Runs the switch once, when a new account is about to be saved, before the insert is sent.</summary>
    private sealed class SwitchOnAccountSave(Func<Task<IActionResult?>> runSwitch) : SaveChangesInterceptor
    {
        public IActionResult? Switched { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saving,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Switched is null
                && saving.Context?.ChangeTracker.Entries<UserAccount>().Any(entry => entry.State == EntityState.Added) == true)
            {
                Switched = await runSwitch();
            }
            return await base.SavingChangesAsync(saving, result, cancellationToken);
        }
    }

    /// <summary>The shipped hasher, with the switch run to its end while the password is hashed.</summary>
    private sealed class SwitchWhileHashing(Func<Task<IActionResult?>> runSwitch) : IPasswordHasher<UserAccount>
    {
        private readonly PasswordHasher<UserAccount> _hasher = new();

        public IActionResult? Switched { get; private set; }

        public string HashPassword(UserAccount user, string password)
        {
            // The hash is synchronous; the switch runs on a pool thread so no test context is blocked.
            Switched = Task.Run(runSwitch).GetAwaiter().GetResult();
            return _hasher.HashPassword(user, password);
        }

        public PasswordVerificationResult VerifyHashedPassword(UserAccount user, string hashedPassword, string providedPassword)
            => _hasher.VerifyHashedPassword(user, hashedPassword, providedPassword);
    }
}
