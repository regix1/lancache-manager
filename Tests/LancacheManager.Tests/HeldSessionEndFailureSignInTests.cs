using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// A browser signed in to one account signs in again: with a password, through the main administrator's password
/// recovery, or with Continue as guest. The new cookie replaces the one the browser holds, so the session it held is
/// ended. When the database refuses that end, the sign-in fails, and a failed sign-in must leave the browser on the
/// session it held: no new session cookie in the answer, and no new session left live that no browser holds.
/// </summary>
public sealed class HeldSessionEndFailureSignInTests : IDisposable
{
    private const string Password = "Correct-Horse-9";
    private const string NewPassword = "Remembered-Otter-4";
    private const string SessionCookie = "LancacheManager.Session";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-held-session-end-{Guid.NewGuid():N}");

    [Fact]
    public async Task ASignInWhoseHeldSessionCannotBeEndedLeavesTheBrowserOnItAsync()
    {
        var doors = new (string Name, Func<SignInDoor, Task<IActionResult>> SignIn)[]
        {
            ("password sign-in", async door => (await door.Auth.LoginAsync(new LoginRequest
            {
                Username = "owner",
                Password = Password,
                ApiKey = door.ApiKeys.GetApiKey()
            })).Result!),
            ("main administrator password recovery", async door => (await door.Setup.RecoverMainAdminPasswordAsync(
                new AccountCredentialsRequest { Username = "owner", Password = NewPassword, ApiKey = door.ApiKeys.GetApiKey() },
                door.Sessions,
                new AccountLockout(NullLogger<AccountLockout>.Instance))).Result!),
            ("guest start", async door => (await door.Auth.StartGuestAsync(
                AccountLoginTests.NewGuestBanCookie(door.Contexts))).Result!)
        };
        Assert.NotEmpty(doors);

        var wrong = new List<string>();
        foreach (var (name, signIn) in doors)
        {
            await using var database = await TestDatabase.CreateAsync();
            var root = Path.Combine(_root, name.Replace(' ', '-'));
            Directory.CreateDirectory(root);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Security:ApiKeyPath"] = Path.Combine(root, "api_key.txt"),
                    ["Security:EnableAuthentication"] = "true"
                })
                .Build();
            var apiKeys = new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, pathResolver: null!);
            var state = CreateStateService(root);
            state.SetSetupCompleted(true);
            var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();

            var owner = Account("owner", SessionType.Admin, mainAdmin: true);
            var member = Account("member", SessionType.User, mainAdmin: false);
            await using (var context = database.Factory.CreateDbContext())
            {
                context.UserAccounts.AddRange(owner, member);
                await context.SaveChangesAsync();
            }

            // The browser is signed in to the member's account.
            var working = new SessionService(database.Factory, apiKeys, NullLogger<SessionService>.Instance, state,
                notifications, configuration);
            var (heldToken, held) = await working.CreateAccountSessionAsync(new DefaultHttpContext(), member);

            // The database refuses the save that ends the member's session.
            var refusal = new ExternalSignInLateCleanupFailurePageTests.LateDatabaseFailure(
                saving: context => context.ChangeTracker.Entries<UserSession>().Any(entry =>
                    entry.State == EntityState.Modified && entry.Entity.Id == held.Id && entry.Entity.IsRevoked),
                reading: _ => false);
            var failing = ExternalSignInLateCleanupFailurePageTests.Failing(database, refusal);
            var door = NewDoor(failing, apiKeys, state, notifications, configuration, heldToken);

            IActionResult? answer = null;
            Exception? thrown = null;
            try
            {
                answer = await signIn(door);
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            if (!refusal.Failed)
            {
                wrong.Add($"{name}: ending the held session was never refused, so this case proves nothing");
                continue;
            }

            var status = thrown is not null
                ? StatusCodes.Status500InternalServerError
                : (answer as IStatusCodeActionResult)?.StatusCode ?? StatusCodes.Status200OK;
            var newCookie = door.Request.Response.Headers.SetCookie
                .Any(header => header?.StartsWith($"{SessionCookie}=", StringComparison.Ordinal) == true);
            List<Guid> liveOthers;
            bool heldLive;
            await using (var read = database.Factory.CreateDbContext())
            {
                var sessions = await read.UserSessions.AsNoTracking().ToListAsync();
                liveOthers = sessions.Where(s => s.Id != held.Id && !s.IsRevoked).Select(s => s.Id).ToList();
                heldLive = sessions.Any(s => s.Id == held.Id && !s.IsRevoked);
            }

            if (status < StatusCodes.Status400BadRequest)
            {
                if (heldLive)
                    wrong.Add($"{name}: answered {status} while the session the new cookie replaced stays live, "
                        + "so no browser can ever end it");
                continue;
            }

            if (newCookie)
            {
                wrong.Add($"{name}: answered {status} ({thrown?.Message}) yet set a new session cookie, so the person "
                    + "sees an error while signed in on the new session and the held session stays live with no browser "
                    + "able to end it");
                continue;
            }
            if (liveOthers.Count > 0)
                wrong.Add($"{name}: answered {status} and left {liveOthers.Count} new session(s) live that no browser holds");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private static UserAccount Account(string username, SessionType role, bool mainAdmin)
    {
        var account = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = username,
            Role = role,
            IsMainAdmin = mainAdmin,
            CreatedAtUtc = DateTime.UtcNow
        };
        account.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(account, Password);
        return account;
    }

    private static SignInDoor NewDoor(IDbContextFactory<AppDbContext> contexts, ApiKeyService apiKeys, StateService state,
        ISignalRNotificationService notifications, IConfiguration configuration, string heldToken)
    {
        var sessions = new SessionService(contexts, apiKeys, NullLogger<SessionService>.Instance, state, notifications,
            configuration);
        var request = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        request.Request.Headers.Cookie = $"{SessionCookie}={heldToken}";
        var controllerContext = new ControllerContext { HttpContext = request };

        var auth = new AuthController(
            sessions,
            NullLogger<AuthController>.Instance,
            contexts,
            state,
            notifications,
            apiKeys,
            new PasswordHasher<UserAccount>(),
            new AccountLockout(NullLogger<AccountLockout>.Instance),
            new IdentityAuditService(contexts, NullLogger<IdentityAuditService>.Instance))
        {
            ControllerContext = controllerContext
        };

        var recovery = new AccountClaimWindow(NullLogger<AccountClaimWindow>.Instance);
        Assert.True(recovery.OpenRecovery());
        var setup = new AccountSetupController(
            contexts,
            apiKeys,
            recovery,
            new PasswordHasher<UserAccount>(),
            new IdentityAuditService(contexts, NullLogger<IdentityAuditService>.Instance),
            notifications,
            NullLogger<AccountSetupController>.Instance)
        {
            ControllerContext = controllerContext
        };

        return new SignInDoor(auth, setup, sessions, apiKeys, request, contexts);
    }

    private sealed record SignInDoor(
        AuthController Auth,
        AccountSetupController Setup,
        SessionService Sessions,
        ApiKeyService ApiKeys,
        DefaultHttpContext Request,
        IDbContextFactory<AppDbContext> Contexts);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
