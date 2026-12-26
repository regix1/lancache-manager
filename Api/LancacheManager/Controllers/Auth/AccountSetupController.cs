using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Controllers;

[ApiController]
[Route("api/account-setup")]
public class AccountSetupController : ControllerBase
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ApiKeyService _apiKeyService;
    private readonly AccountClaimWindow _claimWindow;
    private readonly IPasswordHasher<UserAccount> _passwordHasher;
    private readonly IdentityAuditService _identityAuditService;
    private readonly ISignalRNotificationService _notifications;
    private readonly ILogger<AccountSetupController> _logger;
    private readonly AccessService? _accessService;

    public AccountSetupController(
        IDbContextFactory<AppDbContext> dbContextFactory,
        ApiKeyService apiKeyService,
        AccountClaimWindow claimWindow,
        IPasswordHasher<UserAccount> passwordHasher,
        IdentityAuditService identityAuditService,
        ISignalRNotificationService notifications,
        ILogger<AccountSetupController> logger,
        AccessService? accessService = null)
    {
        _dbContextFactory = dbContextFactory;
        _apiKeyService = apiKeyService;
        _claimWindow = claimWindow;
        _passwordHasher = passwordHasher;
        _identityAuditService = identityAuditService;
        _notifications = notifications;
        _logger = logger;
        _accessService = accessService;
    }

    /// <summary>
    /// Creates the account that owns the installation.
    /// </summary>
    /// <remarks>
    /// Anonymous at the routing layer and never open, the same shape the setup repair endpoints use
    /// through SetupController.RequireApiKeyAsync: there is no session to require, because this is what a person
    /// does before any account exists to sign in as, and it has to work whether authentication is
    /// enabled or not - an installation that ran with it off still needs a first account the day it
    /// is turned on.
    ///
    /// What is required instead is the API key, and unlike the setup repair endpoints an
    /// authenticated caller is not accepted in its place: with no accounts yet, the only sessions
    /// that can exist are a guest's and an API-key caller's, and a guest must not be able to claim
    /// the installation.
    ///
    /// The key comes out of the body rather than the X-Api-Key header so that narrowing the header
    /// leaves this endpoint working.
    /// </remarks>
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    // No antiforgery token, because there is nothing here to forge. The API key in the body is the
    // proof, and a page on another origin can neither read it nor guess it. Requiring a token would
    // instead break the first-run claim on an installation that has no account to sign in as yet.
    [IgnoreAntiforgeryToken]
    [HttpPost("first-admin")]
    [ProducesResponseType(typeof(MessageResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageResponse>> CreateFirstAdminAsync([FromBody] AccountCredentialsRequest request)
    {
        if (!_apiKeyService.ValidateApiKey(request.ApiKey))
        {
            // A missing key and a wrong one are answered identically. Nothing here can tell the two
            // callers apart usefully, and the endpoint is reachable by anyone who can reach the port.
            return StatusCode(
                StatusCodes.Status401Unauthorized,
                new AccountSetupRefusalResponse
                {
                    StageKey = AccountSetupRefusalResponse.ApiKeyRequired,
                    Error = "A valid API key is required"
                });
        }

        // A finished setup running with sign-in off keeps no accounts: switching to it deleted them, and the
        // first administrator is created once sign-in is turned back on. A setup still in progress may
        // create one, whatever the legacy setting says.
        if (_accessService?.AllowsKeyRecovery() == true)
        {
            return Conflict(new AccountSetupRefusalResponse
            {
                StageKey = AccountSetupRefusalResponse.SignInOff,
                Error = "Sign-in is turned off, which keeps no accounts. Turn sign-in on to create the first administrator"
            });
        }

        if (!_claimWindow.IsOpen)
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new AccountSetupRefusalResponse
                {
                    StageKey = AccountSetupRefusalResponse.ClaimWindowClosed,
                    Error = "The window for creating the first account has closed. Restart the application to reopen it."
                });
        }

        await using var context = await _dbContextFactory.CreateDbContextAsync();

        // The count is what produces a readable refusal; it is not what makes the creation safe.
        // Two requests can both pass it, which is why the insert below is allowed to be the decider.
        if (await context.UserAccounts.AnyAsync())
        {
            return Conflict(new AccountSetupRefusalResponse
            {
                StageKey = AccountSetupRefusalResponse.AccountExists,
                Error = "An account already exists on this installation"
            });
        }

        var account = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = request.Username.Trim(),
            Role = SessionType.Admin,
            IsMainAdmin = true,
            CreatedAtUtc = DateTime.UtcNow
        };
        account.PasswordHash = _passwordHasher.HashPassword(account, request.Password);

        context.UserAccounts.Add(account);

        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateException ex)
        {
            // IX_UserAccounts_Username and IX_UserAccounts_IsMainAdmin are the only constraints this
            // insert can break (AppDbContext.OnModelCreating), and both of them mean a request that
            // passed the same count check committed first. Re-reading is what separates that from a
            // write that failed for some other reason, which has to stay a 500 rather than be
            // reported as an account that already exists.
            if (!await context.UserAccounts.AnyAsync())
            {
                throw;
            }

            _logger.LogWarning(ex, "A concurrent request created the first account; this one was refused");
            return Conflict(new AccountSetupRefusalResponse
            {
                StageKey = AccountSetupRefusalResponse.AccountExists,
                Error = "An account already exists on this installation"
            });
        }

        // The switch to sign-in off deletes the accounts it finds once its mode is saved. A create whose check
        // above read sign-in on but whose save landed after that delete is taken back here.
        if (_accessService?.AllowsKeyRecovery() == true)
        {
            context.UserAccounts.Remove(account);
            await context.SaveChangesAsync();
            return Conflict(new AccountSetupRefusalResponse
            {
                StageKey = AccountSetupRefusalResponse.SignInOff,
                Error = "Sign-in is turned off, which keeps no accounts. Turn sign-in on to create the first administrator"
            });
        }

        // No actor: the caller proved the API key and has neither an account nor, necessarily, a
        // session.
        await _identityAuditService.RecordAsync(
            IdentityAuditEvent.AccountCreated,
            performedByAccountId: null,
            performedBySessionId: null,
            targetAccountId: account.Id);

        _logger.LogInformation("First administrator account {Username} created", account.Username);

        // The setup status treats an open window plus an existing account as recovery. Leaving the
        // hour running after this create would send the operator back to the same form to "recover"
        // the password they just set.
        _claimWindow.Expire();

        // With authentication off the Users page is open to anyone, and its accounts table is loaded
        // once; without this it does not list the account just created.
        await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);

        return Ok(MessageResponse.Ok("Account created"));
    }

    /// <summary>
    /// Establishes the first local credential for a main administrator created by external sign-in.
    /// </summary>
    [Authorize]
    [EnableRateLimiting("auth")]
    [HttpPost("main-admin-password")]
    [ProducesResponseType(typeof(MessageResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageResponse>> SetMainAdminPasswordAsync(
        [FromBody] AccountCredentialsRequest request,
        [FromServices] AccountLockout accountLockout)
    {
        if (!_apiKeyService.ValidateApiKey(request.ApiKey))
        {
            return Unauthorized(ApiResponse.Error("A valid API key is required"));
        }

        var session = HttpContext.GetUserSession();
        if (session?.AccountId is not { } accountId)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ApiResponse.Error("The main administrator must authorize this change"));
        }

        await using var context = await _dbContextFactory.CreateDbContextAsync();
        var account = await context.UserAccounts
            .SingleOrDefaultAsync(candidate => candidate.Id == accountId && candidate.IsMainAdmin);
        if (account is null)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ApiResponse.Error("The main administrator must authorize this change"));
        }
        if (!string.IsNullOrEmpty(account.PasswordHash))
        {
            return Conflict(ApiResponse.Error("Local credentials are already set; to change the password, run ./data/scripts/reset-main-admin-password.sh on the host"));
        }

        account.Username = request.Username.Trim();
        account.PasswordHash = _passwordHasher.HashPassword(account, request.Password);
        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateException ex)
        {
            if (!await context.UserAccounts.AnyAsync(candidate => candidate.Username == account.Username && candidate.Id != account.Id))
            {
                throw;
            }

            _logger.LogWarning(ex, "The main administrator's local username is already in use");
            return Conflict(ApiResponse.Error("That username is already taken"));
        }

        accountLockout.Clear(account.Id);
        await _identityAuditService.RecordAsync(
            IdentityAuditEvent.PasswordChanged,
            performedByAccountId: account.Id,
            performedBySessionId: session.Id,
            targetAccountId: account.Id);

        // The username changed, and another account holder's accounts table still shows the old one.
        await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);

        return Ok(MessageResponse.Ok("Local credentials set"));
    }

    /// <summary>
    /// Opens main-administrator password recovery after the host script proves the installation key.
    /// </summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [IgnoreAntiforgeryToken]
    [HttpPost("open-main-admin-recovery")]
    [ProducesResponseType(typeof(MessageResponse), StatusCodes.Status200OK)]
    public ActionResult<MessageResponse> OpenMainAdminRecovery([FromBody] RecoveryWindowRequest request)
    {
        if (!_apiKeyService.ValidateApiKey(request.ApiKey))
        {
            return StatusCode(
                StatusCodes.Status401Unauthorized,
                new AccountSetupRefusalResponse
                {
                    StageKey = AccountSetupRefusalResponse.ApiKeyRequired,
                    Error = "A valid API key is required"
                });
        }

        var peerAddress = HttpContext.Items.TryGetValue(AccountClaimWindow.PeerAddressKey, out var originalPeer)
            ? originalPeer as IPAddress
            : HttpContext.Connection.RemoteIpAddress;
        if (peerAddress?.IsIPv4MappedToIPv6 == true)
        {
            peerAddress = peerAddress.MapToIPv4();
        }

        if (peerAddress is null
            || !IPAddress.IsLoopback(peerAddress)
            || !_claimWindow.ValidateRecoveryToken(request.RecoveryToken))
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new AccountSetupRefusalResponse
                {
                    StageKey = AccountSetupRefusalResponse.RecoveryWindowClosed,
                    Error = "Password recovery must be opened from the application host"
                });
        }

        // A normal restart opens the first-account claim deadline, but it must not advertise
        // password recovery by itself. The host script calls this route immediately after its
        // deliberate restart, joining proof of the key with the short post-start window.
        if (!_claimWindow.OpenRecovery())
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new AccountSetupRefusalResponse
                {
                    StageKey = AccountSetupRefusalResponse.RecoveryWindowClosed,
                    Error = "The window for recovering the main administrator password has closed. Restart the application and run the recovery script again."
                });
        }

        return Ok(MessageResponse.Ok("Password recovery opened"));
    }

    /// <summary>
    /// Sets a new password for the account that owns the installation.
    /// </summary>
    /// <remarks>
    /// The main administrator cannot be deleted, disabled or demoted by anybody, and this
    /// application sends no mail, so a forgotten password has no other way back: without this the
    /// installation is unreachable and the operator's only remedy is the database. The API key is
    /// what proves the caller owns the installation, read from the body rather than the X-Api-Key
    /// header so that narrowing the header leaves this working.
    ///
    /// It writes one column. The account is selected by the main-administrator flag rather than by
    /// anything the caller sends, and role and flag are read from the stored row and left alone, so
    /// there is no argument here that promotes anybody, unseats the main administrator, or reaches
    /// another account.
    ///
    /// SessionService arrives on the action rather than the constructor because only this endpoint
    /// needs it, the way SessionsController.UpdateClientInfoAsync takes its lookup services.
    /// </remarks>
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    // Same reason as first-admin above, and the same consequence: this is the way back in when the
    // password is lost, so it has to work when nothing else does.
    [IgnoreAntiforgeryToken]
    [HttpPost("recover-main-admin")]
    [ProducesResponseType(typeof(MessageResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageResponse>> RecoverMainAdminPasswordAsync(
        [FromBody] AccountCredentialsRequest request,
        [FromServices] SessionService sessionService,
        [FromServices] AccountLockout accountLockout)
    {
        if (!_apiKeyService.ValidateApiKey(request.ApiKey))
        {
            return StatusCode(
                StatusCodes.Status401Unauthorized,
                new AccountSetupRefusalResponse
                {
                    StageKey = AccountSetupRefusalResponse.ApiKeyRequired,
                    Error = "A valid API key is required"
                });
        }

        // Recovery is a narrower state than the first-account window: a routine restart opens the
        // latter, while only the host script can open the former after proving the API key.
        if (!_claimWindow.IsRecoveryOpen)
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new AccountSetupRefusalResponse
                {
                    StageKey = AccountSetupRefusalResponse.RecoveryWindowClosed,
                    Error = "The window for recovering the main administrator password has closed. Run the recovery script to reopen it."
                });
        }

        await using var context = await _dbContextFactory.CreateDbContextAsync();

        // Trimmed to match how the name was stored (CreateFirstAdminAsync above), so a pasted name
        // carrying a trailing space is the same name rather than an unexplained refusal. Case is
        // left to the column: Username is citext (AppDbContext.OnModelCreating), which is what makes the
        // unique index treat "Admin" and "admin" as one person.
        var username = request.Username.Trim();

        var account = await context.UserAccounts
            .SingleOrDefaultAsync(a => a.IsMainAdmin && a.Username == username);

        if (account == null)
        {
            // Either the installation has no main administrator yet or the caller named somebody
            // else. Both are the same answer: this endpoint resets one account and that was not it.
            return NotFound(new AccountSetupRefusalResponse
            {
                StageKey = AccountSetupRefusalResponse.MainAdminNotFound,
                Error = "No main administrator account is registered under that name"
            });
        }

        // The main administrator's cookie replaces the one this browser holds, as on a password sign-in:
        // a guest ends here, before anything changes, and an account or administrator session just before
        // the new cookie is set, with the new session taken back when that end fails. The cookie is read
        // rather than the request's session, which the session check swaps for the shared one while
        // authentication is off.
        var existingToken = SessionService.TokenFromCookie(HttpContext);
        UserSession? existingSession = null;
        if (!string.IsNullOrEmpty(existingToken))
        {
            existingSession = await sessionService.ValidateSessionAsync(existingToken);
            if (existingSession is { SessionType: SessionType.Guest })
            {
                await sessionService.EndGuestSessionAsync(existingSession.Id, HttpContext.RequestServices);
            }
        }

        // A sign-in compares and rewrites the stored hash under this lock, so it cannot put the old password back.
        await AccountsController._accountWriteLock.WaitAsync();
        try
        {
            account.PasswordHash = _passwordHasher.HashPassword(account, request.Password);
            await context.SaveChangesAsync();
        }
        finally
        {
            AccountsController._accountWriteLock.Release();
        }

        // A password reached this endpoint because somebody lost it, which is also the shape of
        // somebody else having found it. Sessions it already opened would otherwise outlive the
        // reset and keep the intruder signed in.
        await sessionService.RevokeAccountSessionsAsync(account.Id, HttpContext.RequestServices);

        // The revoke sends no list event of its own, so an open Users page would keep showing those
        // sessions as current, which is what an operator checking for an intruder looks at.
        await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);

        // Getting the password wrong enough times to lock the account is what sends an operator here,
        // and the lock is a separate term from the password in the sign-in refusal, so a new password
        // does not override it. Without this the operator is told "Password reset" and then refused
        // with the same sentence a wrong password gets.
        accountLockout.Clear(account.Id);

        var session = await sessionService.CreateAccountSessionAsync(HttpContext, account);
        try
        {
            await sessionService.EndReplacedSessionAsync(existingSession, HttpContext.RequestServices);
        }
        catch
        {
            await sessionService.TakeBackSessionAsync(session.Session.Id);
            throw;
        }

        sessionService.SetSessionCookie(HttpContext, session.RawToken, session.Session.ExpiresAtUtc);

        await _notifications.NotifyAllAsync(SignalREvents.UserSessionCreated, new
        {
            sessionId = session.Session.Id.ToString(),
            sessionType = session.Session.SessionType
        });

        // No actor: the caller proved the API key and has neither an account nor a session.
        await _identityAuditService.RecordAsync(
            IdentityAuditEvent.MainAdminPasswordRecovered,
            performedByAccountId: null,
            performedBySessionId: null,
            targetAccountId: account.Id);

        _logger.LogInformation("Password recovered for main administrator {Username}", account.Username);

        // Same reason as first-admin: GetSetupStatus reports recovery while the window is open and
        // an account exists. A local client clear is overwritten by the next status fetch, which
        // re-opens the wizard and invites another reset of a password that already landed.
        _claimWindow.Expire();

        return Ok(MessageResponse.Ok("Password reset"));
    }
}
