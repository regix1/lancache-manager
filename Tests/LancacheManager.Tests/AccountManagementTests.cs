using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The account-management rules: the primary administrator owns the installation, ordinary users
/// share one account level, and the owner is hidden from every other account holder and cannot be
/// taken away from whoever holds it. New accounts are always ordinary users.
///
/// Every caller below is built by seeding an account row and a session that names it, rather than by
/// taking another session and flipping its type: the
/// checks read the account row, so a caller whose row says something other than its session does
/// would prove nothing about either.
/// </summary>
public sealed class AccountManagementTests : IDisposable
{
    private const string SeedPassword = "Seeded-Walrus-7";
    private const string NewPassword = "Chosen-Badger-3";

    private readonly string _root;

    /// <summary>The Steam, Epic and Xbox login stores a delete clears an account's game logins from.</summary>
    private readonly IntegrationFixture _logins = new();

    public AccountManagementTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"lcm-account-management-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    /// <summary>
    /// A user sees only its own account; the owner, an administrator and another user are excluded.
    /// </summary>
    [Fact]
    public async Task AUserIsAnsweredTheAccountListWithoutTheAdministrators()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        await SeedAccountAsync(database.Factory, "second-admin", SessionType.Admin);
        var caller = await SeedAccountAsync(database.Factory, "reader", SessionType.User);
        await SeedAccountAsync(database.Factory, "other-reader", SessionType.User);

        var controller = await NewControllerAsync(database.Factory, caller);
        var listed = AccountsOf(await controller.GetAccountsAsync());

        Assert.Equal(
            new[] { "reader" },
            listed.Select(a => a.Username).OrderBy(name => name, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// An administrator is answered every account but the owner's.
    /// </summary>
    [Fact]
    public async Task AnAdministratorIsAnsweredEveryAccountExceptTheOwner()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var caller = await SeedAccountAsync(database.Factory, "second-admin", SessionType.Admin);
        await SeedAccountAsync(database.Factory, "reader", SessionType.User);

        var controller = await NewControllerAsync(database.Factory, caller);
        var listed = AccountsOf(await controller.GetAccountsAsync());

        Assert.Equal(
            new[] { "reader", "second-admin" },
            listed.Select(a => a.Username).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain(listed, a => a.IsMainAdmin);
    }

    /// <summary>
    /// The owner is answered everybody, themselves included.
    /// </summary>
    [Fact]
    public async Task TheOwnerIsAnsweredEveryAccount()
    {
        await using var database = await TestDatabase.CreateAsync();
        var caller = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        await SeedAccountAsync(database.Factory, "second-admin", SessionType.User);
        await SeedAccountAsync(database.Factory, "reader", SessionType.User);

        var controller = await NewControllerAsync(database.Factory, caller);
        var listed = AccountsOf(await controller.GetAccountsAsync());

        Assert.Equal(
            new[] { "owner", "reader", "second-admin" },
            listed.Select(a => a.Username).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        Assert.True(listed.Single(a => a.Username == "owner").IsMainAdmin);
    }

    [Fact]
    public async Task MainAdministratorOwnershipDoesNotDependOnTheLegacyRole()
    {
        await using var database = await TestDatabase.CreateAsync();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var administrator = await SeedAccountAsync(database.Factory, "second-admin", SessionType.User);

        var ownerController = await NewControllerAsync(database.Factory, owner);
        Assert.Equal(
            new[] { "owner", "second-admin" },
            AccountsOf(await ownerController.GetAccountsAsync())
                .Select(account => account.Username)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray());

        var administratorController = await NewControllerAsync(database.Factory, administrator);
        Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await administratorController.GetAccountAsync(owner.Id)));
        Assert.Equal(StatusCodes.Status200OK, StatusOf(await ownerController.WipeAccountsAsync()));
    }

    /// <summary>
    /// Every verb, not only the list. An account an ordinary caller is not shown is also an
    /// account they cannot name.
    /// </summary>
    [Fact]
    public async Task ASecondAdministratorCannotReachTheOwnerByItsId()
    {
        await using var database = await TestDatabase.CreateAsync();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var caller = await SeedAccountAsync(database.Factory, "second-admin", SessionType.User);

        var controller = await NewControllerAsync(database.Factory, caller);
        var id = owner.Id;

        var refusals = new (string Verb, ActionResult? Result)[]
        {
            ("get", (await controller.GetAccountAsync(id)).Result),
            ("edit", (await controller.EditAccountAsync(
                id, new EditAccountRequest { Username = "taken-over", Password = NewPassword })).Result),
            ("disable", (await controller.SetDisabledAsync(
                id, new SetAccountDisabledRequest { Disabled = true })).Result),
            ("delete", (await controller.DeleteAccountAsync(id)).Result)
        };

        foreach (var (verb, result) in refusals)
        {
            var status = StatusOf(result);
            Assert.True(
                status == StatusCodes.Status404NotFound,
                $"{verb} answered an ordinary caller {status} for the owner, not 404.");
            Assert.Equal(AccountRefusalResponse.AccountNotFound, StageKeyOf(result));
        }

        var stored = await ReadAccountAsync(database, owner.Id);
        Assert.Equal("owner", stored.Username);
        Assert.True(stored.IsMainAdmin);
        Assert.False(stored.IsDisabled);
    }

    /// <summary>
    /// A user account cannot read, edit, disable or delete another ordinary account: each request
    /// answers 404 with the not-found key and leaves the row as it was. Separate targets keep one
    /// refusal from hiding another.
    /// </summary>
    [Fact]
    public async Task AUserCannotReachAnAdministratorAccountByItsId()
    {
        await using var database = await TestDatabase.CreateAsync();
        var caller = await SeedAccountAsync(database.Factory, "reader", SessionType.User);
        var controller = await NewControllerAsync(database.Factory, caller);
        var read = await SeedAccountAsync(database.Factory, "read-admin", SessionType.User);
        var edited = await SeedAccountAsync(database.Factory, "edit-admin", SessionType.User);
        var disabled = await SeedAccountAsync(database.Factory, "disable-admin", SessionType.User);
        var deleted = await SeedAccountAsync(database.Factory, "delete-admin", SessionType.User);

        ActionResult? readResult = (await controller.GetAccountAsync(read.Id)).Result;
        Assert.Equal(StatusCodes.Status404NotFound, StatusOf(readResult));
        Assert.Equal(AccountRefusalResponse.AccountNotFound, StageKeyOf(readResult));

        var refusals = new (string Verb, ActionResult? Result)[]
        {
            ("edit", (await controller.EditAccountAsync(
                edited.Id, new EditAccountRequest { Username = "taken-over", Password = NewPassword })).Result),
            ("disable", (await controller.SetDisabledAsync(
                disabled.Id, new SetAccountDisabledRequest { Disabled = true })).Result),
            ("delete", (await controller.DeleteAccountAsync(deleted.Id)).Result)
        };

        foreach (var (verb, result) in refusals)
        {
            var status = StatusOf(result);
            Assert.True(
                status == StatusCodes.Status404NotFound,
                $"{verb} answered a user {status} for another account, not 404.");
            Assert.Equal(AccountRefusalResponse.AccountNotFound, StageKeyOf(result));
        }

        Assert.Equal("edit-admin", (await ReadAccountAsync(database, edited.Id)).Username);
        Assert.False((await ReadAccountAsync(database, disabled.Id)).IsDisabled);
        await using var context = database.Factory.CreateDbContext();
        Assert.True(await context.UserAccounts.AnyAsync(account => account.Id == deleted.Id));
    }

    /// <summary>
    /// Nine attempts on the account that owns the installation: edit, delete and disable, tried by
    /// two ordinary users and by that account itself. All nine are refused,
    /// and the row is exactly as it was afterwards.
    ///
    /// A caller who is not the owner is answered 404 because the account is not one they may see at
    /// all. The owner is answered 403 because they may see the row and still may not touch it.
    /// Closing delete on its own is worth nothing while demoting or editing the password is open,
    /// and closing those is worth nothing while the account can be disabled, so the four are one rule.
    /// </summary>
    [Fact]
    public async Task TheMainAdministratorCannotBeEditedDeletedDisabledOrDemotedByAnybody()
    {
        await using var database = await TestDatabase.CreateAsync();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var administrator = await SeedAccountAsync(database.Factory, "second-admin", SessionType.User);
        var reader = await SeedAccountAsync(database.Factory, "reader", SessionType.User);

        foreach (var caller in new[] { reader, administrator, owner })
        {
            var controller = await NewControllerAsync(database.Factory, caller);

            var expected = caller.IsMainAdmin
                ? StatusCodes.Status403Forbidden
                : StatusCodes.Status404NotFound;

            var attempts = new (string Verb, int Status)[]
            {
                ("edit", StatusOf(await controller.EditAccountAsync(
                    owner.Id, new EditAccountRequest { Username = "taken-over", Password = NewPassword }))),
                ("delete", StatusOf(await controller.DeleteAccountAsync(owner.Id))),
                ("disable", StatusOf(await controller.SetDisabledAsync(owner.Id, new SetAccountDisabledRequest { Disabled = true })))
            };

            foreach (var (verb, status) in attempts)
            {
                Assert.True(
                    status == expected,
                    $"{caller.Username} was answered {status} when it tried to {verb} the main administrator, not {expected}.");
            }
        }

        var stored = await ReadAccountAsync(database, owner.Id);
        Assert.True(stored.IsMainAdmin);
        Assert.Equal("owner", stored.Username);
        Assert.Equal(SessionType.Admin, stored.Role);
        Assert.False(stored.IsDisabled);
    }

    /// <summary>
    /// The caller below carries an ordinary account session, creates only an ordinary account and
    /// still cannot perform owner-only work.
    /// </summary>
    [Fact]
    public async Task TheAdministratorRoleCheckReadsTheCallersAccountRowRatherThanItsClaim()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var caller = await SeedAccountAsync(database.Factory, "second-admin", SessionType.User);

        var session = await SeedSessionAsync(database.Factory, caller);
        Assert.Equal(SessionType.User, session.SessionType);

        var controller = NewController(database.Factory, session);
        var created = await controller.CreateAccountAsync(NewAccountRequest("minted-by-claim"));

        Assert.Equal(StatusCodes.Status201Created, StatusOf(created));
        Assert.Equal(SessionType.User, AccountOf(created).Role);
        Assert.False(AccountOf(created).IsMainAdmin);
        var wipe = await controller.WipeAccountsAsync();
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(wipe));
        Assert.Equal(AccountRefusalResponse.WipeRequiresMainAdmin, StageKeyOf(wipe));
    }

    /// <summary>
    /// With authentication turned off the shared accountless session creates no account, since that
    /// mode keeps none and an account made then could never be signed in to. The real owner remains
    /// protected.
    /// </summary>
    [Fact]
    public async Task WithAuthenticationDisabledACallerWithNoAccountCreatesNoAccount()
    {
        await using var database = await TestDatabase.CreateAsync();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var session = await SeedSessionAsync(database.Factory, account: null);

        var controller = NewController(database.Factory, session, authenticationEnabled: false);

        var created = await controller.CreateAccountAsync(NewAccountRequest("minted-with-auth-off"));
        Assert.Equal(StatusCodes.Status409Conflict, StatusOf(created));
        Assert.Equal(AccountRefusalResponse.SignInOff, StageKeyOf(created));

        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await controller.DeleteAccountAsync(owner.Id)));
        Assert.Equal(
            StatusCodes.Status403Forbidden,
            StatusOf(await controller.SetDisabledAsync(owner.Id, new SetAccountDisabledRequest { Disabled = true })));
        await using var context = database.Factory.CreateDbContext();
        Assert.Equal([owner.Id], await context.UserAccounts.Select(account => account.Id).ToListAsync());
        Assert.Empty(context.IdentityAuditEntries);
    }

    /// <summary>
    /// With sign-in on, an admin session without an account is the one everybody shared before the switch. The app
    /// refuses it at each request, so a create that began before the switch leaves no account.
    /// </summary>
    [Fact]
    public async Task WithAuthenticationEnabledACallerWithNoAccountCannotCreateAnAdministrator()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var session = await SeedSessionAsync(database.Factory, account: null);

        var controller = NewController(database.Factory, session);

        ActionResult<AccountResponse> created = await controller.CreateAccountAsync(NewAccountRequest("minted-with-a-key"));

        Assert.IsType<ChallengeResult>(created.Result);
        await using AppDbContext context = database.Factory.CreateDbContext();
        Assert.Equal(["owner"], await context.UserAccounts.Select(account => account.Username).ToListAsync());
    }

    /// <summary>
    /// The four real mutations name their caller and target.
    /// </summary>
    [Fact]
    public async Task TheFiveAccountEventsAreRecordedAgainstTheCallerAndTheTarget()
    {
        await using var database = await TestDatabase.CreateAsync();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var session = await SeedSessionAsync(database.Factory, owner);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, NotificationCalls>();
        var notificationCalls = (NotificationCalls)(object)notifications;
        var controller = NewController(database.Factory, session, notifications: notifications);
        var before = DateTime.UtcNow;

        var created = await controller.CreateAccountAsync(NewAccountRequest("audited"));
        Assert.Equal(StatusCodes.Status201Created, StatusOf(created));
        var target = AccountOf(created).Id;

        Assert.Equal(
            StatusCodes.Status200OK,
            StatusOf(await controller.SetDisabledAsync(target, new SetAccountDisabledRequest { Disabled = true })));
        Assert.Equal(
            StatusCodes.Status200OK,
            StatusOf(await controller.SetDisabledAsync(target, new SetAccountDisabledRequest { Disabled = false })));
        Assert.Equal(StatusCodes.Status200OK, StatusOf(await controller.DeleteAccountAsync(target)));
        Assert.Equal(4, notificationCalls.Count);

        await using var context = database.Factory.CreateDbContext();
        var entries = await context.IdentityAuditEntries.OrderBy(e => e.Id).ToListAsync();

        Assert.Equal(
            new[]
            {
                IdentityAuditEvent.AccountCreated,
                IdentityAuditEvent.AccountDisabled,
                IdentityAuditEvent.AccountEnabled,
                IdentityAuditEvent.AccountDeleted
            },
            entries.Select(e => e.Event).ToArray());

        foreach (var entry in entries)
        {
            Assert.Equal(owner.Id, entry.PerformedByAccountId);
            Assert.Equal(session.Id, entry.PerformedBySessionId);
            Assert.Equal(target, entry.TargetAccountId);
            Assert.InRange(entry.PerformedAtUtc, before, DateTime.UtcNow);
        }
    }

    /// <summary>
    /// Delete and disable, tried by an ordinary account on itself. Both remain protected.
    ///
    /// The same two verbs on somebody else's row are attempted afterwards by the owner, because a
    /// guard that refused everybody would pass the first half of this test on its own. A user is
    /// refused those on anyone else, so the owner is the caller that still reaches them.
    /// </summary>
    [Fact]
    public async Task AnAccountCannotBeDeletedDisabledOrDemotedByItself()
    {
        await using var database = await TestDatabase.CreateAsync();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var caller = await SeedAccountAsync(database.Factory, "second-admin", SessionType.User);
        var controller = await NewControllerAsync(database.Factory, caller);

        var refusals = new (string Verb, ActionResult? Result)[]
        {
            ("delete", (await controller.DeleteAccountAsync(caller.Id)).Result),
            ("disable", (await controller.SetDisabledAsync(
                caller.Id, new SetAccountDisabledRequest { Disabled = true })).Result)
        };

        foreach (var (verb, result) in refusals)
        {
            var status = StatusOf(result);
            Assert.True(
                status == StatusCodes.Status403Forbidden,
                $"An account was answered {status} when it tried to {verb} itself, not 403.");
            Assert.Equal(AccountRefusalResponse.SelfProtected, StageKeyOf(result));
        }

        var unchanged = await ReadAccountAsync(database, caller.Id);
        Assert.Equal(SessionType.User, unchanged.Role);
        Assert.False(unchanged.IsDisabled);

        // Renaming your own account stays open: it does not sign the caller out. A new password is
        // refused here, because this request does not ask for the current one.
        ActionResult<AccountResponse> withPassword = await controller.EditAccountAsync(
            caller.Id, new EditAccountRequest { Username = "renamed-itself", Password = NewPassword });
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(withPassword));
        Assert.Equal(AccountRefusalResponse.OwnPassword, StageKeyOf(withPassword.Result));
        Assert.Equal("second-admin", (await ReadAccountAsync(database, caller.Id)).Username);

        ActionResult<AccountResponse> renamed = await controller.EditAccountAsync(
            caller.Id, new EditAccountRequest { Username = "renamed-itself" });
        Assert.Equal(StatusCodes.Status200OK, StatusOf(renamed));
        Assert.Equal("renamed-itself", (await ReadAccountAsync(database, caller.Id)).Username);

        var disabled = await SeedAccountAsync(database.Factory, "reader", SessionType.User);
        var deleted = await SeedAccountAsync(database.Factory, "another-reader", SessionType.User);
        var ownerController = await NewControllerAsync(database.Factory, owner);

        Assert.Equal(
            StatusCodes.Status200OK,
            StatusOf(await ownerController.SetDisabledAsync(disabled.Id, new SetAccountDisabledRequest { Disabled = true })));
        Assert.Equal(StatusCodes.Status200OK, StatusOf(await ownerController.DeleteAccountAsync(deleted.Id)));
    }

    /// <summary>
    /// An administrator replacing somebody else's password can sign in as that account afterwards, so
    /// the row that says who did it is the only thing that answers "who could have been signed in as
    /// this account". The actor and the target are different accounts, which is what separates this
    /// from a person changing their own password.
    /// </summary>
    [Fact]
    public async Task ReplacingAnotherAccountsPasswordIsRecordedAgainstTheAdministratorWhoDidIt()
    {
        await using var database = await TestDatabase.CreateAsync();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var target = await SeedAccountAsync(database.Factory, "reader", SessionType.User);
        var session = await SeedSessionAsync(database.Factory, owner);
        var controller = NewController(database.Factory, session);

        // A rename on its own leaves the password alone, so it writes no row and the single entry
        // read below is the one the password produced.
        Assert.Equal(
            StatusCodes.Status200OK,
            StatusOf(await controller.EditAccountAsync(target.Id, new EditAccountRequest { Username = "renamed" })));

        Assert.Equal(
            StatusCodes.Status200OK,
            StatusOf(await controller.EditAccountAsync(
                target.Id, new EditAccountRequest { Username = "renamed", Password = NewPassword })));

        await using var context = database.Factory.CreateDbContext();
        var entry = await context.IdentityAuditEntries.SingleAsync();

        Assert.Equal(IdentityAuditEvent.PasswordChanged, entry.Event);
        Assert.Equal(owner.Id, entry.PerformedByAccountId);
        Assert.Equal(session.Id, entry.PerformedBySessionId);
        Assert.Equal(target.Id, entry.TargetAccountId);
    }

    /// <summary>
    /// The other half of the same event. A person changing their own password is the actor and the
    /// target, so the trail tells the two apart by comparing the two columns rather than by carrying
    /// a second event.
    /// </summary>
    [Fact]
    public async Task ChangingYourOwnPasswordIsRecordedAgainstTheAccountItself()
    {
        await using var database = await TestDatabase.CreateAsync();
        var account = await SeedAccountAsync(database.Factory, "reader", SessionType.User);
        var session = await SeedSessionAsync(database.Factory, account);

        var configuration = NewConfiguration(authenticationEnabled: true);
        var controller = NewAuthController(
            database.Factory,
            session,
            new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, pathResolver: null!),
            new AccountLockout(NullLogger<AccountLockout>.Instance),
            configuration);

        var changed = await controller.ChangePasswordAsync(new ChangePasswordRequest
        {
            CurrentPassword = SeedPassword,
            NewPassword = NewPassword
        });

        Assert.Equal(StatusCodes.Status200OK, StatusOf(changed));

        await using var context = database.Factory.CreateDbContext();
        var entry = await context.IdentityAuditEntries.SingleAsync();

        Assert.Equal(IdentityAuditEvent.PasswordChanged, entry.Event);
        Assert.Equal(account.Id, entry.PerformedByAccountId);
        Assert.Equal(session.Id, entry.PerformedBySessionId);
        Assert.Equal(account.Id, entry.TargetAccountId);
    }

    /// <summary>
    /// An audit trail that can undo the change it is recording turns a logging fault into an account
    /// that half exists. The account is created whether or not the row lands.
    /// </summary>
    [Fact]
    public async Task AFailedAuditWriteStillLeavesTheAccountCreated()
    {
        await using var database = await TestDatabase.CreateAsync();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var session = await SeedSessionAsync(database.Factory, owner);

        var controller = NewController(
            database.Factory,
            session,
            auditService: new IdentityAuditService(new ThrowingDbContextFactory(), NullLogger<IdentityAuditService>.Instance));

        var created = await controller.CreateAccountAsync(NewAccountRequest("audit-is-broken"));

        Assert.Equal(StatusCodes.Status201Created, StatusOf(created));

        await using var context = database.Factory.CreateDbContext();
        Assert.True(await context.UserAccounts.AnyAsync(a => a.Username == "audit-is-broken"));
        Assert.Empty(context.IdentityAuditEntries);
    }

    /// <summary>
    /// Disabling and deleting are real mutations and end the target's sessions.
    /// </summary>
    [Fact]
    public async Task ChangingTheRoleDisablingAndDeletingAllEndTheAccountsSessions()
    {
        await using var database = await TestDatabase.CreateAsync();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var callerSession = await SeedSessionAsync(database.Factory, owner);
        var controller = NewController(database.Factory, callerSession);

        var disabled = await SeedAccountAsync(database.Factory, "disabled", SessionType.User);
        var deleted = await SeedAccountAsync(database.Factory, "deleted", SessionType.User);

        var disabledSession = await SeedSessionAsync(database.Factory, disabled);
        var deletedSession = await SeedSessionAsync(database.Factory, deleted);

        Assert.Equal(
            StatusCodes.Status200OK,
            StatusOf(await controller.SetDisabledAsync(disabled.Id, new SetAccountDisabledRequest { Disabled = true })));
        Assert.Equal(StatusCodes.Status200OK, StatusOf(await controller.DeleteAccountAsync(deleted.Id)));

        await using var context = database.Factory.CreateDbContext();
        foreach (var sessionId in new[] { disabledSession.Id, deletedSession.Id })
        {
            Assert.True(
                (await context.UserSessions.SingleAsync(s => s.Id == sessionId)).IsRevoked,
                $"Session {sessionId} outlived the change to the account it belongs to.");
        }

        // The caller's own session is untouched: neither change was about the caller.
        Assert.False((await context.UserSessions.SingleAsync(s => s.Id == callerSession.Id)).IsRevoked);
    }

    /// <summary>
    /// The rules an account's credentials pass at setup are the rules they pass here, so a password
    /// that could not have been chosen for the first account cannot be arrived at by creating a
    /// second one. Renaming without sending a password does not have to restate one.
    /// </summary>
    [Fact]
    public async Task CreatingAndEditingAnAccountRunTheStoredCredentialRules()
    {
        await using var database = await TestDatabase.CreateAsync();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var controller = await NewControllerAsync(database.Factory, owner);

        var weak = await controller.CreateAccountAsync(
            new CreateAccountRequest { Username = "weak", Password = "short" });
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(weak));
        Assert.Equal(AccountRefusalResponse.CredentialsRejected, StageKeyOf(weak));

        var created = await controller.CreateAccountAsync(NewAccountRequest("renamed-later"));
        Assert.Equal(StatusCodes.Status201Created, StatusOf(created));
        var target = AccountOf(created).Id;

        var renamed = await controller.EditAccountAsync(target, new EditAccountRequest { Username = "renamed" });
        Assert.Equal(StatusCodes.Status200OK, StatusOf(renamed));
        Assert.Equal("renamed", AccountOf(renamed).Username);

        var taken = await controller.EditAccountAsync(target, new EditAccountRequest { Username = "owner" });
        Assert.Equal(StatusCodes.Status409Conflict, StatusOf(taken));
        Assert.Equal(AccountRefusalResponse.UsernameTaken, StageKeyOf(taken));

        var stored = await ReadAccountAsync(database, target);
        Assert.Equal("renamed", stored.Username);
        Assert.Equal(owner.Id, (await ReadAccountAsync(database, owner.Id)).Id);
    }

    /// <summary>
    /// Somebody who locked themselves out is the reason an administrator sets a password for them, so
    /// the count of failures has to go with the password that produced them. The lock and the password
    /// are separate terms in the sign-in refusal, and both refusals read the same by design, so leaving
    /// the count standing sends the person back to what looks like a wrong password.
    /// </summary>
    [Fact]
    public async Task SettingAnAccountsPasswordLetsALockedOutAccountSignInAgain()
    {
        await using var database = await TestDatabase.CreateAsync();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var target = await SeedAccountAsync(database.Factory, "reader", SessionType.User);

        var lockout = new AccountLockout(NullLogger<AccountLockout>.Instance);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            lockout.RecordFailure(target.Id);
        }

        Assert.True(lockout.IsLocked(target.Id));

        var controller = NewController(
            database.Factory,
            await SeedSessionAsync(database.Factory, owner),
            lockout: lockout);

        var edited = await controller.EditAccountAsync(
            target.Id,
            new EditAccountRequest { Username = "reader", Password = NewPassword });
        Assert.Equal(StatusCodes.Status200OK, StatusOf(edited));

        var configuration = NewConfiguration(authenticationEnabled: true);
        var apiKeyService = new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, pathResolver: null!);
        var signIn = NewAuthController(database.Factory, caller: null, apiKeyService, lockout, configuration);

        var signedIn = await signIn.LoginAsync(new LoginRequest
        {
            Username = "reader",
            Password = NewPassword,
            ApiKey = apiKeyService.GetApiKey()
        });

        Assert.Equal(StatusCodes.Status200OK, StatusOf(signedIn));
    }

    /// <summary>
    /// The owner's account is withheld from an ordinary account and the unique index still
    /// refuses a second row holding its name, so both duplicate-name paths answer that name the
    /// way they answer a name a visible account holds. The probe behind them reads the whole table
    /// on purpose: narrowed to the visible accounts, a taken name would answer 500.
    /// </summary>
    [Fact]
    public async Task ANameTheOwnerHoldsIsRefusedLikeAnyOtherTakenName()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var caller = await SeedAccountAsync(database.Factory, "second-admin", SessionType.User);
        var visible = await SeedAccountAsync(database.Factory, "reader", SessionType.User);

        var controller = await NewControllerAsync(database.Factory, caller);

        var hiddenName = await controller.CreateAccountAsync(NewAccountRequest("owner"));
        var visibleName = await controller.CreateAccountAsync(NewAccountRequest("reader"));

        Assert.Equal(StatusCodes.Status409Conflict, StatusOf(hiddenName));
        Assert.Equal(StatusOf(visibleName), StatusOf(hiddenName));
        Assert.Equal(AccountRefusalResponse.UsernameTaken, StageKeyOf(hiddenName));
        Assert.Equal(StageKeyOf(visibleName), StageKeyOf(hiddenName));

        // The caller renames its own account: a user editing another account is refused before the
        // name is looked at.
        var renamed = await controller.EditAccountAsync(
            caller.Id, new EditAccountRequest { Username = "owner" });

        Assert.Equal(StatusCodes.Status409Conflict, StatusOf(renamed));
        Assert.Equal(AccountRefusalResponse.UsernameTaken, StageKeyOf(renamed));
    }

    /// <summary>
    /// The owner emptying the table is the exception to the rule that the main administrator cannot
    /// be deleted: every row goes, including that one, and every session goes with them so the
    /// first-admin wizard is what the next request sees.
    /// </summary>
    [Fact]
    public async Task TheMainAdministratorCanWipeEveryAccountAndSession()
    {
        await using var database = await TestDatabase.CreateAsync();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var administrator = await SeedAccountAsync(database.Factory, "second-admin", SessionType.User);
        var reader = await SeedAccountAsync(database.Factory, "reader", SessionType.User);

        var ownerSession = await SeedSessionAsync(database.Factory, owner);
        await SeedSessionAsync(database.Factory, administrator);
        await SeedSessionAsync(database.Factory, reader);

        var controller = NewController(database.Factory, ownerSession);
        var wiped = await controller.WipeAccountsAsync();

        Assert.Equal(StatusCodes.Status200OK, StatusOf(wiped));

        await using var context = database.Factory.CreateDbContext();
        Assert.Equal(0, await context.UserAccounts.CountAsync());
        Assert.Equal(0, await context.UserSessions.CountAsync());
        // Each removed row is recorded against the owner who asked.
        var deletions = await context.IdentityAuditEntries.Where(entry => entry.Event == IdentityAuditEvent.AccountDeleted).ToListAsync();
        Assert.Equal(
            new[] { owner.Id, administrator.Id, reader.Id }.Order(),
            deletions.Select(entry => entry.TargetAccountId!.Value).Order());
        Assert.All(deletions, entry => Assert.Equal((owner.Id, ownerSession.Id), (entry.PerformedByAccountId!.Value, entry.PerformedBySessionId!.Value)));
    }

    /// <summary>
    /// An ordinary account is still refused: the check reads IsMainAdmin on the stored row, not the
    /// session type. The table is left as it was.
    /// </summary>
    [Fact]
    public async Task ANonMainAdministratorCannotWipeAccounts()
    {
        await using var database = await TestDatabase.CreateAsync();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var caller = await SeedAccountAsync(database.Factory, "second-admin", SessionType.User);
        await SeedAccountAsync(database.Factory, "reader", SessionType.User);

        var controller = await NewControllerAsync(database.Factory, caller);
        var wiped = await controller.WipeAccountsAsync();

        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(wiped));
        Assert.Equal(AccountRefusalResponse.WipeRequiresMainAdmin, StageKeyOf(wiped));

        await using var context = database.Factory.CreateDbContext();
        Assert.Equal(3, await context.UserAccounts.CountAsync());
        Assert.True(await context.UserAccounts.AnyAsync(a => a.Id == owner.Id && a.IsMainAdmin));
    }

    /// <summary>
    /// A user is refused the same way, not 404: wipe names no other account, so the visibility
    /// query never runs.
    /// </summary>
    [Fact]
    public async Task AUserCannotWipeAccounts()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var caller = await SeedAccountAsync(database.Factory, "reader", SessionType.User);

        var controller = await NewControllerAsync(database.Factory, caller);
        var wiped = await controller.WipeAccountsAsync();

        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(wiped));
        Assert.Equal(AccountRefusalResponse.WipeRequiresMainAdmin, StageKeyOf(wiped));

        await using var context = database.Factory.CreateDbContext();
        Assert.Equal(2, await context.UserAccounts.CountAsync());
    }

    /// <summary>
    /// A caller with no account row is the API-key-only or shared-authentication shape. Account
    /// compatibility may admit it, but wipe must not: emptying the table is not a standing right of
    /// an accountless session.
    /// </summary>
    [Fact]
    public async Task ACallerWithNoAccountCannotWipeAccounts()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var session = await SeedSessionAsync(database.Factory, account: null);

        var withAuthOn = NewController(database.Factory, session);
        var refusedOn = await withAuthOn.WipeAccountsAsync();
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(refusedOn));
        Assert.Equal(AccountRefusalResponse.WipeRequiresMainAdmin, StageKeyOf(refusedOn));

        var withAuthOff = NewController(database.Factory, session, authenticationEnabled: false);
        var refusedOff = await withAuthOff.WipeAccountsAsync();
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(refusedOff));
        Assert.Equal(AccountRefusalResponse.WipeRequiresMainAdmin, StageKeyOf(refusedOff));

        await using var context = database.Factory.CreateDbContext();
        Assert.Equal(1, await context.UserAccounts.CountAsync());
    }

    /// <summary>
    /// First-admin creation checks the hour-from-start window, not whether the table is empty. A
    /// wipe on a process that has already been up longer than that hour has to open a new one or
    /// every submit on the next screen is refused until a restart.
    /// </summary>
    [Fact]
    public async Task WipingAccountsReopensTheFirstAdministratorWindow()
    {
        await using var database = await TestDatabase.CreateAsync();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var ownerSession = await SeedSessionAsync(database.Factory, owner);

        var claimWindow = new AccountClaimWindow(NullLogger<AccountClaimWindow>.Instance);
        claimWindow.Expire();
        Assert.False(claimWindow.IsOpen);

        var controller = NewController(database.Factory, ownerSession, claimWindow: claimWindow);
        var wiped = await controller.WipeAccountsAsync();

        Assert.Equal(StatusCodes.Status200OK, StatusOf(wiped));
        Assert.True(claimWindow.IsOpen);
    }

    /// <summary>
    /// The SSO link is removed only after the account delete is saved, so a failed save leaves the
    /// account still able to sign in through its link.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedAccountDeleteKeepsTheSignInLink(bool wipe)
    {
        await using var database = await TestDatabase.CreateAsync();
        using var files = new IntegrationFixture();
        var owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        var member = await SeedAccountAsync(database.Factory, "member", SessionType.User);
        files.State.UpdateAccess(access => access.Logins =
        [
            new OidcSettings
            {
                Id = "customOidc",
                DisplayName = string.Empty,
                IdentityVersion = 1,
                AccountIds = new Dictionary<string, Guid>(StringComparer.Ordinal)
                {
                    [AccessService.IdentityKey("https://sso.example.test", "member")] = member.Id
                }
            }
        ]);
        TestDbContextFactory failing = DeletingContexts(
            database, () => throw new DbUpdateException("The account delete could not be saved"));
        // The delete-every-account action deletes through AccessService, so its context fails too.
        var access = new AccessService(files.State, new ConfigurationBuilder().Build(), failing);
        var controller = NewController(failing, await SeedSessionAsync(database.Factory, owner), accessService: access);

        await Assert.ThrowsAnyAsync<DbUpdateException>(async () =>
        {
            if (wipe)
            {
                await controller.WipeAccountsAsync();
            }
            else
            {
                await controller.DeleteAccountAsync(member.Id);
            }
        });

        Assert.Contains(member.Id, files.State.GetState().Access.Logins.Single().AccountIds.Values);
    }

    /// <summary>
    /// The account stores a Steam, an Epic and an Xbox login after the delete cleared them and before the
    /// delete is saved, and holds a sign-in open at each. None of it outlives the account.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGameLoginStoredWhileTheAccountIsDeletedGoesWithIt(bool wipe)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        UserAccount owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = await SeedAccountAsync(database.Factory, "member", SessionType.User);
        var late = new LateGameLogins(_logins, member.Id);
        TestDbContextFactory watched = DeletingContexts(database, late.StoreAsync);
        AccountsController controller = NewController(watched, await SeedSessionAsync(database.Factory, owner));

        int status = wipe
            ? StatusOf(await controller.WipeAccountsAsync())
            : StatusOf(await controller.DeleteAccountAsync(member.Id));

        Assert.Equal(StatusCodes.Status200OK, status);
        late.AssertGone();
    }

    /// <summary>
    /// The clear after the delete fails at the Steam store. The accounts are gone by then, so the delete is
    /// answered as finished, the failure is logged, and the other two stores are cleared all the same.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedClearAfterTheDeleteLeavesTheDeleteFinished(bool wipe)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        UserAccount owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = await SeedAccountAsync(database.Factory, "member", SessionType.User);
        var late = new LateGameLogins(_logins, member.Id);
        TestDbContextFactory watched = DeletingContexts(database, async () =>
        {
            await late.StoreAsync();
            _logins.Storage.FailDelete = true;
        });
        var controllerLog = new CapturingLogger<AccountsController>();
        var accessLog = new CapturingLogger<AccessService>();
        AccountsController controller = NewController(
            watched,
            await SeedSessionAsync(database.Factory, owner),
            accessService: new AccessService(_logins.State, new ConfigurationBuilder().Build(), watched, accessLog),
            logger: controllerLog);

        int status;
        try
        {
            status = wipe
                ? StatusOf(await controller.WipeAccountsAsync())
                : StatusOf(await controller.DeleteAccountAsync(member.Id));
        }
        finally
        {
            _logins.Storage.FailDelete = false;
        }

        Assert.Equal(StatusCodes.Status200OK, status);
        await using AppDbContext read = database.Factory.CreateDbContext();
        Assert.False(await read.UserAccounts.AnyAsync(account => account.Id == member.Id));
        late.AssertGone(steamKept: true);
        LogEntry failure = Assert.Single(
            wipe ? accessLog.Entries : controllerLog.Entries, entry => entry.Level == LogLevel.Error);
        Assert.IsType<IOException>(failure.Exception);
    }

    /// <summary>
    /// The account's sessions could not be ended after its delete was saved. The request answers with that
    /// error, and the logins stored meanwhile are cleared all the same.
    /// </summary>
    [Fact]
    public async Task AGameLoginStoredWhileTheAccountIsDeletedGoesWhenItsSessionsCannotBeEnded()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        UserAccount owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = await SeedAccountAsync(database.Factory, "member", SessionType.User);
        var late = new LateGameLogins(_logins, member.Id);
        bool deleting = false;
        TestDbContextFactory watched = DeletingContexts(
            database,
            async () =>
            {
                await late.StoreAsync();
                deleting = true;
            },
            new CleanupCommandGate
            {
                ReaderStarting = (command, _) => deleting && command.CommandText.Contains("FROM \"UserSessions\"", StringComparison.Ordinal)
                    ? throw new InvalidOperationException("The sessions could not be read")
                    : Task.CompletedTask
            });
        AccountsController controller = NewController(watched, await SeedSessionAsync(database.Factory, owner));

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => controller.DeleteAccountAsync(member.Id));

        Assert.Equal("The sessions could not be read", thrown.Message);
        late.AssertGone();
    }

    /// <summary>
    /// The sign-in links of the deleted accounts cannot be removed, because the state file refuses the write.
    /// The request answers with that error, and the logins stored meanwhile are cleared all the same.
    /// </summary>
    [Fact]
    public async Task AGameLoginStoredWhileEveryAccountIsDeletedGoesWhenTheSignInLinksStayAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        UserAccount owner = await SeedAccountAsync(database.Factory, "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = await SeedAccountAsync(database.Factory, "member", SessionType.User);
        var late = new LateGameLogins(_logins, member.Id);
        TestDbContextFactory watched = DeletingContexts(database, async () =>
        {
            await late.StoreAsync();
            _logins.State.FailWrites = true;
        });
        AccountsController controller = NewController(watched, await SeedSessionAsync(database.Factory, owner));

        await Assert.ThrowsAsync<ServiceUnavailableException>(() => controller.WipeAccountsAsync());

        await using AppDbContext read = database.Factory.CreateDbContext();
        Assert.False(await read.UserAccounts.AnyAsync());
        late.AssertGone();
    }

    internal static TestDbContextFactory DeletingContexts(
        TestDatabase database, Func<Task> deleting, params IInterceptor[] others)
        => new(new DbContextOptionsBuilder<AppDbContext>(database.Options)
            .AddInterceptors([new BeforeAccountDelete(deleting), .. others])
            .Options);

    /// <summary>Runs <paramref name="deleting"/> as a save that deletes accounts starts.</summary>
    private sealed class BeforeAccountDelete(Func<Task> deleting) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saving,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (saving.Context?.ChangeTracker.Entries<UserAccount>().Any(entry => entry.State == EntityState.Deleted) == true)
            {
                await deleting();
            }
            return await base.SavingChangesAsync(saving, result, cancellationToken);
        }
    }

    /// <summary>One account's Steam, Epic and Xbox logins, stored and then signed in again at the same moment.</summary>
    internal sealed class LateGameLogins(IntegrationFixture stores, Guid accountId)
    {
        private IntegrationLogin? _steamSignIn;
        private IntegrationLogin? _epicSignIn;
        private IntegrationLogin? _xboxSignIn;

        public async Task StoreAsync()
        {
            var caller = new IntegrationCaller(accountId, Guid.NewGuid(), AuthenticationEnabled: true);
            stores.Storage.SaveAuthData(new SteamAuthData { OwnerAccountId = accountId, Mode = "authenticated", Username = "steam", RefreshToken = "steam" });
            stores.Epic.SaveAuthData(new EpicAuthData { OwnerAccountId = accountId, RefreshToken = "epic", AccountId = "epic" });
            stores.Xbox.SaveAuthData(new XboxAuthData { OwnerAccountId = accountId, RefreshToken = "xbox", DeviceKeyPkcs8 = "xbox" });
            _steamSignIn = await stores.Storage.BeginIntegrationLoginAsync(caller);
            _epicSignIn = await stores.Epic.BeginIntegrationLoginAsync(caller);
            _xboxSignIn = await stores.Xbox.BeginIntegrationLoginAsync(caller);
        }

        /// <param name="steamKept">The Steam store refused the clear, so what it holds is not looked at.</param>
        public void AssertGone(bool steamKept = false)
        {
            Assert.NotNull(_steamSignIn);
            (string What, bool Kept)[] kept =
            [
                ("the saved Steam login", !steamKept && stores.Storage.HasSavedLogin(accountId)),
                ("the active Steam login", !steamKept && stores.Storage.GetAuthData().OwnerAccountId == accountId),
                ("the open Steam sign-in", !steamKept && stores.Storage.IsIntegrationLoginCurrent(_steamSignIn)),
                ("the saved Epic login", stores.Epic.HasSavedLogin(accountId)),
                ("the active Epic login", stores.Epic.GetAuthData().OwnerAccountId == accountId),
                ("the open Epic sign-in", stores.Epic.IsIntegrationLoginCurrent(_epicSignIn!)),
                ("the saved Xbox login", stores.Xbox.HasSavedLogin(accountId)),
                ("the active Xbox login", stores.Xbox.GetAuthData().OwnerAccountId == accountId),
                ("the open Xbox sign-in", stores.Xbox.IsIntegrationLoginCurrent(_xboxSignIn!))
            ];
            Assert.Empty(kept.Where(login => login.Kept).Select(login => login.What));
        }
    }

    public void Dispose()
    {
        _logins.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private async Task<AccountsController> NewControllerAsync(TestDbContextFactory factory, UserAccount caller)
    {
        return NewController(factory, await SeedSessionAsync(factory, caller));
    }

    private AccountsController NewController(
        TestDbContextFactory factory,
        UserSession caller,
        bool authenticationEnabled = true,
        IdentityAuditService? auditService = null,
        AccountLockout? lockout = null,
        AccountClaimWindow? claimWindow = null,
        ISignalRNotificationService? notifications = null,
        AccessService? accessService = null,
        ILogger<AccountsController>? logger = null)
    {
        var configuration = NewConfiguration(authenticationEnabled);
        // One service list for the controller and the request, as the app has: the delete-every-account
        // action runs in AccessService and resolves the session service, the claim window, the
        // notifications and the login stores from the request.
        var services = new ServiceCollection()
            .AddSingleton<IDbContextFactory<AppDbContext>>(factory)
            .AddSingleton<IPasswordHasher<UserAccount>>(new PasswordHasher<UserAccount>())
            .AddSingleton(new SessionService(
                factory,
                new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, pathResolver: null!),
                NullLogger<SessionService>.Instance,
                stateService: null!,
                signalR: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                configuration))
            .AddSingleton(auditService ?? new IdentityAuditService(factory, NullLogger<IdentityAuditService>.Instance))
            .AddSingleton(lockout ?? new AccountLockout(NullLogger<AccountLockout>.Instance))
            .AddSingleton(claimWindow ?? new AccountClaimWindow(NullLogger<AccountClaimWindow>.Instance))
            .AddSingleton(notifications ?? DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>())
            .AddSingleton(logger ?? NullLogger<AccountsController>.Instance)
            .AddSingleton(accessService ?? new AccessService(_logins.State, configuration, factory))
            .AddSingleton<SteamAuthStorageService>(_logins.Storage)
            .AddSingleton(_logins.Epic)
            .AddSingleton(_logins.Xbox)
            .BuildServiceProvider();
        var controller = ActivatorUtilities.CreateInstance<AccountsController>(services);

        var httpContext = new DefaultHttpContext { RequestServices = services };
        httpContext.Items["Session"] = caller;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    /// <summary>
    /// The sign-in controller, built by hand for the same reason the account controller above is: the
    /// two account rules these tests cross into, a lock cleared with a password and the row a password
    /// change writes, are only observable through it. <paramref name="caller"/> is null for the sign-in
    /// path, which reaches the controller with no session yet.
    /// </summary>
    private static AuthController NewAuthController(
        TestDbContextFactory factory,
        UserSession? caller,
        ApiKeyService apiKeyService,
        AccountLockout lockout,
        IConfiguration configuration)
    {
        var controller = new AuthController(
            new SessionService(
                factory,
                apiKeyService,
                NullLogger<SessionService>.Instance,
                stateService: null!,
                signalR: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                configuration),
            NullLogger<AuthController>.Instance,
            factory,
            stateService: null!,
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            apiKeyService,
            new PasswordHasher<UserAccount>(),
            lockout,
            new IdentityAuditService(factory, NullLogger<IdentityAuditService>.Instance));

        var httpContext = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        httpContext.Items["Session"] = caller;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private IConfiguration NewConfiguration(bool authenticationEnabled) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:ApiKeyPath"] = Path.Combine(_root, $"api_key-{authenticationEnabled}.txt"),
                ["Security:EnableAuthentication"] = authenticationEnabled.ToString()
            })
            .Build();

    private static CreateAccountRequest NewAccountRequest(string username) =>
        new() { Username = username, Password = NewPassword };

    private static async Task<UserAccount> SeedAccountAsync(
        TestDbContextFactory factory,
        string username,
        SessionType role,
        bool mainAdmin = false)
    {
        var account = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = username,
            Role = role,
            IsMainAdmin = mainAdmin,
            CreatedAtUtc = DateTime.UtcNow
        };
        account.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(account, SeedPassword);

        await using var context = factory.CreateDbContext();
        context.UserAccounts.Add(account);
        await context.SaveChangesAsync();
        return account;
    }

    /// <summary>
    /// A stored session for an account, or the shape both account-less callers have - a request
    /// carrying only the API key, and the shared session used while authentication is disabled - when
    /// <paramref name="account"/> is null.
    /// </summary>
    private static async Task<UserSession> SeedSessionAsync(TestDbContextFactory factory, UserAccount? account)
    {
        var now = DateTime.UtcNow;
        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            SessionTokenHash = Guid.NewGuid().ToString("N"),
            SessionType = account?.Role ?? SessionType.Admin,
            AccountId = account?.Id,
            CreatedAtUtc = now,
            LastSeenAtUtc = now,
            ExpiresAtUtc = now.AddDays(1)
        };

        await using var context = factory.CreateDbContext();
        context.UserSessions.Add(session);
        await context.SaveChangesAsync();
        return session;
    }

    private static async Task<UserAccount> ReadAccountAsync(TestDatabase database, Guid id)
    {
        await using var context = database.Factory.CreateDbContext();
        return await context.UserAccounts.SingleAsync(a => a.Id == id);
    }

    private static int StatusOf(ActionResult? result) =>
        Assert.IsAssignableFrom<ObjectResult>(result).StatusCode ?? 0;

    private static string StageKeyOf(ActionResult? result) =>
        Assert.IsType<AccountRefusalResponse>(Assert.IsAssignableFrom<ObjectResult>(result).Value).StageKey;

    private static int StatusOf<T>(ActionResult<T> result) => StatusOf(result.Result);

    private static string StageKeyOf<T>(ActionResult<T> result) => StageKeyOf(result.Result);

    private static AccountResponse AccountOf(ActionResult<AccountResponse> result) =>
        Assert.IsType<AccountResponse>(Assert.IsAssignableFrom<ObjectResult>(result.Result).Value);

    private static List<AccountResponse> AccountsOf(ActionResult<List<AccountResponse>> result) =>
        Assert.IsType<List<AccountResponse>>(Assert.IsAssignableFrom<ObjectResult>(result.Result).Value);

    public class NotificationCalls : DispatchProxy
    {
        public int Count { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Count++;
            return targetMethod?.ReturnType == typeof(Task) ? Task.CompletedTask : null;
        }
    }
}
