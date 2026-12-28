// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Runtime.ExceptionServices;
using FluentValidation;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Filters;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using LancacheManager.Validators;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Controllers;

/// <summary>
/// Reads and writes the accounts people sign in with.
/// </summary>
/// <remarks>
/// Three rules run through every action here, and each of them is enforced against the caller's own
/// account row rather than against the claims on their cookie. The row is the current answer; a claim
/// is a copy taken when the session was minted.
///
/// Every account holder that is not the owner is restricted by <see cref="MainAdminVisibility"/>:
/// administrators see every account but the owner's, and user-role accounts see only their own.
/// This is enforced by the query every action loads its target through, so an account a caller
/// cannot see is also an account they cannot name by id, and edit, disable or delete of it answers 404.
///
/// The account that owns the installation cannot be deleted, disabled or edited, by anybody
/// including itself. The wipe action is the exception: only that account can run it, and it
/// deletes every row including its own.
///
/// Administrator and user values remain stored and returned for the primary and ordinary identities,
/// but account creation always creates an ordinary user account.
/// </remarks>
[ApiController]
[Route("api/accounts")]
[Authorize(Policy = "AccountHolder")]
public class AccountsController : ControllerBase
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly IPasswordHasher<UserAccount> _passwordHasher;
    private readonly SessionService _sessionService;
    private readonly IdentityAuditService _identityAuditService;
    private readonly AccountLockout _accountLockout;
    private readonly ISignalRNotificationService _notifications;
    private readonly ILogger<AccountsController> _logger;
    private readonly AccessService _accessService;

    // Orders each write of an account from its read to its save so two saves from the same copy
    // cannot both pass the version check, and a delete cannot land between another write's read
    // and save. Pushes, session revocations, and game-login clears stay outside this lock.
    internal static readonly SemaphoreSlim _accountWriteLock = new(1, 1);

    // Below the browser's LONG_CHANGE_TIMEOUT_MS (120 s); a container removal already started does
    // not stop at the token.
    private static readonly TimeSpan _persistentLoginClearLimit = TimeSpan.FromSeconds(60);

    public AccountsController(
        IDbContextFactory<AppDbContext> dbContextFactory,
        IPasswordHasher<UserAccount> passwordHasher,
        SessionService sessionService,
        IdentityAuditService identityAuditService,
        AccountLockout accountLockout,
        ISignalRNotificationService notifications,
        ILogger<AccountsController> logger,
        AccessService accessService)
    {
        _dbContextFactory = dbContextFactory;
        _passwordHasher = passwordHasher;
        _sessionService = sessionService;
        _identityAuditService = identityAuditService;
        _accountLockout = accountLockout;
        _notifications = notifications;
        _logger = logger;
        _accessService = accessService;
    }

    /// <summary>
    /// Lists the accounts the caller may see. The owner gets every account, an administrator gets
    /// every account but the owner's, and a user gets only their own.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(List<AccountResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<AccountResponse>>> GetAccountsAsync(
        CancellationToken cancellationToken = default)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        UserAccount? caller = await LoadCallerAccountAsync(context, HttpContext.GetUserSession(), cancellationToken);

        List<UserAccount> accounts = await MainAdminVisibility.AccountsVisibleTo(context, caller)
            .OrderBy(a => a.Username)
            .ToListAsync(cancellationToken);

        return Ok(accounts.Select(account => ToResponse(account, caller?.Id)).ToList());
    }

    /// <summary>
    /// Reads one account, through the same query the list is built from. An account the caller may
    /// not see answers as one that does not exist.
    /// </summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(AccountResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AccountResponse>> GetAccountAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        UserAccount? caller = await LoadCallerAccountAsync(context, HttpContext.GetUserSession(), cancellationToken);

        UserAccount? account = await MainAdminVisibility.AccountsVisibleTo(context, caller)
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (account == null)
        {
            return NotFoundAccount();
        }

        return Ok(ToResponse(account, caller?.Id));
    }

    /// <summary>
    /// Creates an account.
    /// </summary>
    /// <remarks>
    /// Every account created here is an ordinary user account; owner creation remains a separate
    /// setup path.
    ///
    /// Throttled because it takes a password, which is the coverage rule every route that accepts a
    /// secret is held to.
    /// </remarks>
    [HttpPost]
    [EnableRateLimiting("accounts")]
    [ProducesResponseType(typeof(AccountResponse), StatusCodes.Status201Created)]
    public async Task<ActionResult<AccountResponse>> CreateAccountAsync([FromBody] CreateAccountRequest request)
    {
        // With sign-in off every browser shares one session and no account can be signed in to. An
        // account made then would also stop that session changing access, since it is not the owner.
        if (!_accessService.IsAuthenticationEnabled())
        {
            return Conflict(new AccountRefusalResponse
            {
                StageKey = AccountRefusalResponse.SignInOff,
                Error = "Sign-in is turned off, which keeps no accounts. Turn sign-in on before creating an account"
            });
        }

        await using var context = await _dbContextFactory.CreateDbContextAsync();
        var session = HttpContext.GetUserSession();
        var caller = await LoadCallerAccountAsync(context, session);

        // The rules the first account was created under, run against this one, so an account made
        // here cannot hold a password that could not have been chosen at setup. The single validator
        // is the one place those rules live.
        var credentials = new AccountCredentialsRequest
        {
            Username = request.Username.Trim(),
            Password = request.Password
        };

        var validated = new AccountCredentialsRequestValidator().Validate(credentials);
        if (!validated.IsValid)
        {
            return CredentialsRefused(validated.Errors[0].ErrorMessage);
        }

        var account = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = credentials.Username,
            Role = SessionType.User,
            IsMainAdmin = false,
            IsDisabled = true,
            CreatedAtUtc = DateTimeExtensions.StoredNow()
        };
        account.PasswordHash = _passwordHasher.HashPassword(account, request.Password);

        context.UserAccounts.Add(account);

        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateException ex)
        {
            // IX_UserAccounts_Username is the only constraint this insert can break, nothing here
            // setting IsMainAdmin (IX_UserAccounts_IsMainAdmin in AppDbContext.OnModelCreating). Re-reading is what separates a name that
            // is taken from a write that failed for some other reason, which has to stay a 500.
            if (!await context.UserAccounts.AnyAsync(a => a.Username == credentials.Username))
            {
                throw;
            }

            _logger.LogWarning(ex, "Account {Username} was not created: the name is already taken", credentials.Username);
            return Conflict(new AccountRefusalResponse
            {
                StageKey = AccountRefusalResponse.UsernameTaken,
                Error = "That username is already taken"
            });
        }

        // The switch to sign-in off deletes the accounts it finds once its mode is saved. A create whose check
        // above read sign-in on but whose save landed after that delete is taken back here.
        // The delete of every account can land in the same way, and the only account left must not be an ordinary one.
        // A key change ends the sessions before it deletes the other accounts, so a row that delete missed belongs to
        // a session that has ended.
        bool signInOff = !_accessService.IsAuthenticationEnabled();
        bool mainAdminMissing = !await context.UserAccounts.AnyAsync(a => a.IsMainAdmin);
        if (signInOff || mainAdminMissing || !await LiveSessionFilter.IsLiveAsync(HttpContext))
        {
            // That delete can have taken this row already.
            await context.UserAccounts.Where(a => a.Id == account.Id).ExecuteDeleteAsync();
            if (!signInOff && !mainAdminMissing)
            {
                return Challenge();
            }

            return Conflict(signInOff
                ? new AccountRefusalResponse
                {
                    StageKey = AccountRefusalResponse.SignInOff,
                    Error = "Sign-in is turned off, which keeps no accounts. Turn sign-in on before creating an account"
                }
                : new AccountRefusalResponse
                {
                    StageKey = AccountRefusalResponse.MainAdminMissing,
                    Error = "There is no main administrator, so no account can be created. Create the main administrator first"
                });
        }

        // Saved switched off so a failed delete or a stop before it leaves no usable account.
        await context.UserAccounts.Where(a => a.Id == account.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(a => a.IsDisabled, false));
        account.IsDisabled = false;

        await RecordAsync(IdentityAuditEvent.AccountCreated, caller, session, account.Id);

        _logger.LogInformation("Account {Username} created with the {Role} role", account.Username, account.Role);

        // Another account holder's accounts table is loaded once and never asked again, so without
        // this it shows the list as it was before this write until that person reloads the page.
        await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);

        return Created($"/api/accounts/{account.Id}", ToResponse(account, caller?.Id));
    }

    /// <summary>
    /// Renames an account and, when the request carries one, sets a new password on it.
    /// </summary>
    /// <remarks>
    /// A password set by somebody else is the only way back into an account that is not the main
    /// administrator: the recovery endpoint resets that one account and no other, and there is no mail
    /// server to send a link with. On your own account the password is refused here, because a session left
    /// open would be enough to replace it: <c>POST /api/auth/password</c> asks for the current one. The sessions the old password opened are ended for the same reason recovery ends them -
    /// a password is replaced because somebody lost it, which is also the shape of somebody else
    /// having found it.
    ///
    /// The main administrator is refused here as well as on role change, disable and delete. Anyone
    /// who could set that account's password could sign in as the installation owner, which is the
    /// escalation those refusals exist to close.
    ///
    /// Throttled because it takes a password.
    ///
    /// A 409 response has two meanings: <see cref="AccountRefusalResponse"/> when the requested
    /// username is taken, or <see cref="ChangedElsewhereResponse{T}"/> when the account changed
    /// after <see cref="EditAccountRequest.ExpectedUpdatedAtUtc"/> or no longer has
    /// <see cref="EditAccountRequest.ExpectedFingerprint"/>.
    /// </remarks>
    [HttpPut("{id:guid}")]
    [HandlerChecksCaller]
    [EnableRateLimiting("accounts")]
    [ProducesResponseType(typeof(AccountResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AccountResponse>> EditAccountAsync(Guid id, [FromBody] EditAccountRequest request)
    {
        UserSession? session = HttpContext.GetUserSession();
        UserAccount? caller;
        UserAccount? account;
        await _accountWriteLock.WaitAsync();
        try
        {
            await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync();
            caller = await LoadCallerAccountAsync(context, session);

            account = await MainAdminVisibility.AccountsVisibleTo(context, caller).FirstOrDefaultAsync(a => a.Id == id);
            if (account == null)
            {
                return NotFoundAccount();
            }

            if (account.IsMainAdmin)
            {
                return MainAdminRefused();
            }

            // Before anything reads the password, so the answer tells nothing about a guessed one.
            if (request.Password != null && account.Id == caller?.Id)
            {
                return OwnPasswordRefused();
            }

            AccountCredentialsRequest credentials = new()
            {
                Username = request.Username.Trim(),
                Password = request.Password ?? string.Empty
            };

            // A request that leaves the password alone is not made to restate one, so the password rules
            // are run only against a password the caller actually sent.
            AccountCredentialsRequestValidator validator = new();
            FluentValidation.Results.ValidationResult validated = request.Password == null
                ? validator.Validate(credentials, options => options.IncludeProperties(c => c.Username))
                : validator.Validate(credentials);

            if (!validated.IsValid)
            {
                return CredentialsRefused(validated.Errors[0].ErrorMessage);
            }

            // A save whose name and optional password already match the stored account is a retry
            // of a lost answer, so it proceeds even with an older time or fingerprint under the route's
            // rate limit.
            bool changedElsewhere =
                (request.ExpectedUpdatedAtUtc is { } expectedUpdatedAt
                    && !(account.UpdatedAtUtc ?? account.CreatedAtUtc).IsUnchangedSince(expectedUpdatedAt))
                || (request.ExpectedFingerprint is { } expectedFingerprint
                    && !string.Equals(ToResponse(account, caller?.Id).Fingerprint, expectedFingerprint, StringComparison.Ordinal));
            if (changedElsewhere
                && !(string.Equals(account.Username, credentials.Username, StringComparison.Ordinal)
                    && (request.Password == null
                        || _passwordHasher.VerifyHashedPassword(account, account.PasswordHash, request.Password)
                            != PasswordVerificationResult.Failed)))
            {
                return Conflict(new ChangedElsewhereResponse<AccountResponse> { Current = ToResponse(account, caller?.Id) });
            }

            account.Username = credentials.Username;
            account.UpdatedAtUtc = DateTimeExtensions.StoredNow();
            if (request.Password != null)
            {
                account.PasswordHash = _passwordHasher.HashPassword(account, request.Password);
            }

            try
            {
                await context.SaveChangesAsync();
            }
            catch (DbUpdateException ex)
            {
                if (!await context.UserAccounts.AnyAsync(a => a.Username == credentials.Username && a.Id != account.Id))
                {
                    throw;
                }

                _logger.LogWarning(ex, "Account {AccountId} was not renamed: the name is already taken", account.Id);
                return Conflict(new AccountRefusalResponse
                {
                    StageKey = AccountRefusalResponse.UsernameTaken,
                    Error = "That username is already taken"
                });
            }
        }
        finally
        {
            _accountWriteLock.Release();
        }

        if (request.Password != null)
        {
            await _sessionService.RevokeAccountSessionsAsync(account.Id, HttpContext.RequestServices);

            // Somebody who locked themselves out is the reason an administrator sets a password for
            // them, and the lock is a separate term from the password in the sign-in refusal, so the
            // count of failures has to go with the password that produced them.
            _accountLockout.Clear(account.Id);

            // The caller is the actor and the account is the target, which is what separates this row
            // from the one a person changing their own password writes. Without it the trail cannot
            // answer who could have signed in as this account.
            await RecordAsync(IdentityAuditEvent.PasswordChanged, caller, session, account.Id);
        }

        _logger.LogInformation("Account {AccountId} edited", account.Id);

        await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);

        return Ok(ToResponse(account, caller?.Id));
    }

    /// <summary>
    /// Turns an account off, or back on.
    /// </summary>
    /// <remarks>
    /// One action for both directions because they are one column, and because an installation that
    /// can disable an account and not re-enable it has locked somebody out permanently by mistake.
    ///
    /// Disabling ends the account's live sessions rather than waiting for them to expire. Session
    /// validation reads the flag too, so a session survives the disable by no more than its next
    /// request either way, but leaving the row live would leave it counted and shown as signed in.
    /// </remarks>
    [HttpPut("{id:guid}/disabled")]
    [HandlerChecksCaller]
    [ProducesResponseType(typeof(AccountResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AccountResponse>> SetDisabledAsync(Guid id, [FromBody] SetAccountDisabledRequest request)
    {
        UserSession? session = HttpContext.GetUserSession();
        UserAccount? caller;
        UserAccount? account;
        await _accountWriteLock.WaitAsync();
        try
        {
            await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync();
            caller = await LoadCallerAccountAsync(context, session);

            account = await MainAdminVisibility.AccountsVisibleTo(context, caller).FirstOrDefaultAsync(a => a.Id == id);
            if (account == null)
            {
                return NotFoundAccount();
            }

            if (account.IsMainAdmin)
            {
                return MainAdminRefused();
            }

            if (account.Id == caller?.Id)
            {
                return SelfRefused();
            }

            account.IsDisabled = request.Disabled;
            await context.SaveChangesAsync();
        }
        finally
        {
            _accountWriteLock.Release();
        }

        if (request.Disabled)
        {
            await _sessionService.RevokeAccountSessionsAsync(account.Id, HttpContext.RequestServices);
        }

        await RecordAsync(
            request.Disabled ? IdentityAuditEvent.AccountDisabled : IdentityAuditEvent.AccountEnabled,
            caller,
            session,
            account.Id);

        _logger.LogInformation(
            "Account {AccountId} was {State}", account.Id, request.Disabled ? "disabled" : "enabled");

        await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);

        return Ok(ToResponse(account, caller?.Id));
    }

    /// <summary>
    /// Deletes an account.
    /// </summary>
    /// <remarks>
    /// The row goes and the sessions it opened are revoked. Session validation rejects a session
    /// whose account is gone, so the revocation is not what makes the person signed out; it is what
    /// stops the rows sitting in the session list as live.
    /// </remarks>
    [HttpDelete("{id:guid}")]
    [HandlerChecksCaller]
    [ProducesResponseType(typeof(MessageResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageResponse>> DeleteAccountAsync(Guid id)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();
        var session = HttpContext.GetUserSession();
        var caller = await LoadCallerAccountAsync(context, session);

        var account = await MainAdminVisibility.AccountsVisibleTo(context, caller).FirstOrDefaultAsync(a => a.Id == id);
        if (account == null)
        {
            return NotFoundAccount();
        }

        if (account.IsMainAdmin)
        {
            return MainAdminRefused();
        }

        if (account.Id == caller?.Id)
        {
            return SelfRefused();
        }

        if (_accessService.IsAllowedByEnvironment(account.Id))
        {
            return EnvironmentRefused();
        }

        // Before the row goes, as the account reset does, so a clear that fails deletes nothing and can
        // be retried; a game login saved by a deleted account would keep signing prefill in as them.
        var ids = new HashSet<Guid> { account.Id };
        await AccessService.ClearGameLoginsAsync(HttpContext.RequestServices, ids, CancellationToken.None);

        await _accountWriteLock.WaitAsync();
        bool saveConflicted = false;
        try
        {
            if (!await context.UserAccounts.AnyAsync(a => a.Id == account.Id))
            {
                return NotFoundAccount();
            }

            context.UserAccounts.Remove(account);
            context.IdentityAuditEntries.Add(new IdentityAuditEntry
            {
                Event = IdentityAuditEvent.AccountDeleted,
                PerformedByAccountId = caller?.Id,
                PerformedBySessionId = session?.Id,
                TargetAccountId = account.Id,
                PerformedAtUtc = DateTime.UtcNow
            });
            context.DeletedAccounts.Add(new DeletedAccount
            {
                AccountId = account.Id
            });
            try
            {
                await context.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                // Another writer deleted the row, or the delete saved and its answer was lost.
                saveConflicted = true;
            }
        }
        finally
        {
            _accountWriteLock.Release();
        }
        try
        {
            // After the delete is saved, so a failed save leaves the account its sign-in links.
            try
            {
                await _accessService.ForgetDeletedAccountsAsync(ids);
            }
            finally
            {
                await _sessionService.RevokeAccountSessionsAsync(account.Id, HttpContext.RequestServices);
            }
        }
        finally
        {
            // Until its sessions ended the account could still store a game login after the clear above.
            // The delete is saved, so a clear that fails here must not report it as failed.
            try
            {
                await AccessService.ClearGameLoginsAsync(HttpContext.RequestServices, ids, accountsGone: true, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Game logins were not all cleared after account {AccountId} was deleted", account.Id);
            }
        }

        if (saveConflicted)
        {
            Guid? callerId = caller?.Id;
            Guid? sessionId = session?.Id;
            await using AppDbContext auditContext = await _dbContextFactory.CreateDbContextAsync();
            bool ownEntrySaved = await auditContext.IdentityAuditEntries.AnyAsync(entry =>
                entry.Event == IdentityAuditEvent.AccountDeleted
                && entry.TargetAccountId == account.Id
                && entry.PerformedByAccountId == callerId
                && entry.PerformedBySessionId == sessionId);
            if (!ownEntrySaved)
            {
                return NotFoundAccount();
            }
        }

        _logger.LogInformation("Account {AccountId} deleted", account.Id);

        await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);

        return Ok(MessageResponse.Ok("Account deleted"));
    }

    /// <summary>
    /// Deletes every account, including the one that owns the installation, and ends every session.
    /// </summary>
    /// <remarks>
    /// Single-account delete refuses the main administrator so that row cannot vanish by accident.
    /// This is the explicit exception: the owner is emptying the table so the first-admin wizard can
    /// run again. Anyone who is not that owner is refused with its own message and stage key, because
    /// a refusal that talks about an ordinary account role names an action the person did not take.
    /// A missing account row - API key only, or authentication off - is not treated as ownership.
    ///
    /// The delete is <see cref="AccessService.DeleteEveryAccountAsync"/>, the one the switch to
    /// unauthenticated access runs: each removed row is recorded as
    /// <see cref="IdentityAuditEvent.AccountDeleted"/> in the delete's own save, the saved game logins
    /// go with the accounts, and every session is deleted rather than revoked one account at a time;
    /// when that delete fails, the answer says the sessions were kept. After the accounts are deleted,
    /// always-on prefill containers are signed out within <see cref="_persistentLoginClearLimit"/>; any
    /// service not cleared in time is named in <see cref="AccountWipeResponse.FailedLoginServices"/>.
    /// The claim window is opened again so first-admin creation does not wait for a restart on a
    /// process that has already been up longer than the hour.
    /// </remarks>
    [HttpPost("wipe")]
    [HandlerChecksCaller]
    [ProducesResponseType(typeof(AccountWipeResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageResponse>> WipeAccountsAsync()
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();
        var session = HttpContext.GetUserSession();
        var caller = await LoadCallerAccountAsync(context, session);

        if (caller?.IsMainAdmin != true)
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new AccountRefusalResponse
                {
                    StageKey = AccountRefusalResponse.WipeRequiresMainAdmin,
                    Error = "Only the account that owns this installation can delete every account"
                });
        }

        var accountIds = await context.UserAccounts.Select(account => account.Id).ToListAsync();
        if (accountIds.Any(_accessService.IsAllowedByEnvironment))
        {
            return EnvironmentRefused();
        }

        Guid callerId = caller.Id;
        List<PrefillDaemonServiceBase> ordered = PrefillDaemonServiceBase.OrderPersistentLoginClear(HttpContext.RequestServices, callerId);
        bool? accountsGone = false;
        AccountWipeResult? wiped = null;
        Exception? deleteFailure = null;
        try
        {
            wiped = await _accessService.DeleteEveryAccountAsync(
                callerId, session?.Id, HttpContext.RequestServices, () => accountsGone = true);
        }
        catch (Exception ex)
        {
            deleteFailure = ex;
            if (accountsGone != true)
            {
                try
                {
                    await using AppDbContext checkContext = await _dbContextFactory.CreateDbContextAsync();
                    accountsGone = !await checkContext.UserAccounts.AnyAsync(account => account.Id == callerId);
                }
                catch (Exception checkEx)
                {
                    _logger.LogWarning(
                        checkEx,
                        "Could not check whether account {AccountId} was deleted after wiping accounts failed",
                        callerId);
                    accountsGone = null;
                }
            }
        }

        var clearResults = new List<ClearPersistentLoginServiceResultDto>();
        try
        {
            if (accountsGone == true)
            {
                using var clearLimit = new CancellationTokenSource(_persistentLoginClearLimit);
                try
                {
                    await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(
                        HttpContext.RequestServices, signedOut: null, clearResults, clearLimit.Token);
                }
                catch (OperationCanceledException) when (clearLimit.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        "Clearing always-on prefill logins did not finish within {Seconds} seconds after every account was deleted",
                        _persistentLoginClearLimit.TotalSeconds);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not clear always-on prefill logins after every account was deleted");
                }
            }
        }
        finally
        {
            PrefillDaemonServiceBase.SettlePersistentLoginClear(
                ordered, accountsGone == true, accountsGone is null ? callerId : null);
        }

        if (deleteFailure is not null)
        {
            ExceptionDispatchInfo.Capture(deleteFailure).Throw();
        }

        List<PrefillPlatform> failedLoginServices = Enum.GetValues<PrefillPlatform>()
            .Where(platform => platform.RequiresLogin()
                && !clearResults.Any(result => result.Service == platform && result.Success))
            .ToList();
        if (failedLoginServices.Count > 0)
        {
            _logger.LogWarning(
                "Always-on prefill logins were not cleared for: {Services}",
                string.Join(", ", failedLoginServices));
        }

        _logger.LogWarning("Every account was deleted, including the one that owns the installation");

        if (wiped is { SessionsKept: true })
        {
            return Ok(new AccountWipeResponse
            {
                Message = "Every account was deleted, but the signed-in sessions could not all be ended. Restart LANCache Manager to end them.",
                StageKey = "management.auth.wipe.sessionsKept",
                FailedLoginServices = failedLoginServices
            });
        }

        return Ok(new AccountWipeResponse
        {
            Message = "Accounts deleted",
            FailedLoginServices = failedLoginServices
        });
    }

    private static async Task<UserAccount?> LoadCallerAccountAsync(
        AppDbContext context,
        UserSession? session,
        CancellationToken cancellationToken = default)
    {
        return session?.AccountId is { } accountId
            ? await context.UserAccounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken)
            : null;
    }

    /// <summary>
    /// Records the change against the caller. Both actor columns are null for a caller that has
    /// neither an account nor a session row, and a failed write is swallowed inside the audit service
    /// so that a logging fault cannot undo an account change that already committed.
    /// </summary>
    private Task RecordAsync(
        IdentityAuditEvent auditEvent, UserAccount? caller, UserSession? session, Guid targetAccountId)
    {
        return _identityAuditService.RecordAsync(auditEvent, caller?.Id, session?.Id, targetAccountId);
    }

    private static AccountResponse ToResponse(UserAccount account, Guid? callerId)
    {
        return new AccountResponse
        {
            Id = account.Id,
            Username = account.Username,
            Role = account.Role,
            IsMainAdmin = account.IsMainAdmin,
            IsDisabled = account.IsDisabled,
            HasPassword = account.Id == callerId ? !string.IsNullOrEmpty(account.PasswordHash) : null,
            CreatedAtUtc = DateTime.SpecifyKind(account.CreatedAtUtc, DateTimeKind.Utc),
            LastLoginAtUtc = account.LastLoginAtUtc is { } lastLogin
                ? DateTime.SpecifyKind(lastLogin, DateTimeKind.Utc)
                : null,
            UpdatedAtUtc = account.UpdatedAtUtc is { } updatedAt
                ? DateTime.SpecifyKind(updatedAt, DateTimeKind.Utc)
                : null,
            // Forms open across an update send back the text the older version made, so the names and the
            // order of these values are part of it.
            Fingerprint = StoredVersion.Of(new { account.Id, account.Username, account.PasswordHash })
        };
    }

    private NotFoundObjectResult NotFoundAccount()
    {
        return NotFound(new AccountRefusalResponse
        {
            StageKey = AccountRefusalResponse.AccountNotFound,
            Error = "No such account"
        });
    }

    private ObjectResult MainAdminRefused()
    {
        return StatusCode(
            StatusCodes.Status403Forbidden,
            new AccountRefusalResponse
            {
                StageKey = AccountRefusalResponse.MainAdminProtected,
                Error = "The account that owns this installation cannot be changed here"
            });
    }

    /// <summary>
    /// Refuses deleting an account an environment variable allows. It is removed from the variable
    /// first; otherwise its next sign-in would create it again.
    /// </summary>
    private ObjectResult EnvironmentRefused()
    {
        return StatusCode(
            StatusCodes.Status409Conflict,
            new AccountRefusalResponse
            {
                StageKey = AccountRefusalResponse.EnvironmentManaged,
                Error = "This account is allowed by an environment variable. Remove it from the variable before deleting it"
            });
    }

    /// <summary>
    /// Refuses a change the caller is making to its own account. Delete and disable both end the
    /// caller's own sessions, and neither can be put back by the person who did it.
    /// Renaming your own account is not refused.
    /// </summary>
    private ObjectResult SelfRefused()
    {
        return StatusCode(
            StatusCodes.Status403Forbidden,
            new AccountRefusalResponse
            {
                StageKey = AccountRefusalResponse.SelfProtected,
                Error = "You cannot delete or disable the account you are signed in as"
            });
    }

    /// <summary>Refuses a new password for the caller's own account that comes without the current one.</summary>
    private ObjectResult OwnPasswordRefused()
    {
        return StatusCode(
            StatusCodes.Status403Forbidden,
            new AccountRefusalResponse
            {
                StageKey = AccountRefusalResponse.OwnPassword,
                Error = "Change your own password through POST /api/auth/password, which asks for the current one"
            });
    }

    private BadRequestObjectResult CredentialsRefused(string error)
    {
        return BadRequest(new AccountRefusalResponse
        {
            StageKey = AccountRefusalResponse.CredentialsRejected,
            Error = error
        });
    }
}
