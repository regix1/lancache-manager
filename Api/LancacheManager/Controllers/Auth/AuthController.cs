// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Filters;
using LancacheManager.Infrastructure.Services;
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

[ApiController]
[Route("api/auth")]
[Authorize]
public class AuthController : ControllerBase
{
    private readonly SessionService _sessionService;
    private readonly ILogger<AuthController> _logger;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly StateService _stateService;
    private readonly ISignalRNotificationService _signalR;
    private readonly ApiKeyService _apiKeyService;
    private readonly IPasswordHasher<UserAccount> _passwordHasher;
    private readonly AccountLockout _accountLockout;
    private readonly IdentityAuditService _identityAuditService;
    private readonly AccessService? _accessService;

    // Held across the store and the start of its push, so pushes start in the order the values were stored;
    // otherwise two saves together can leave every screen on the value the server no longer holds. The save
    // never waits for the push to end.
    private static readonly SemaphoreSlim _guestConfigWriteLock = new(1, 1);

    internal Func<Task>? AccessModeRead { get; init; }

    public AuthController(
        SessionService sessionService,
        ILogger<AuthController> logger,
        IDbContextFactory<AppDbContext> dbContextFactory,
        StateService stateService,
        ISignalRNotificationService signalR,
        ApiKeyService apiKeyService,
        IPasswordHasher<UserAccount> passwordHasher,
        AccountLockout accountLockout,
        IdentityAuditService identityAuditService,
        AccessService? accessService = null)
    {
        _sessionService = sessionService;
        _logger = logger;
        _dbContextFactory = dbContextFactory;
        _stateService = stateService;
        _signalR = signalR;
        _apiKeyService = apiKeyService;
        _passwordHasher = passwordHasher;
        _accountLockout = accountLockout;
        _identityAuditService = identityAuditService;
        _accessService = accessService;
    }

    /// <summary>
    /// A hash of a password nobody holds, verified against when the username names no account.
    /// Static so it is produced once and then reused: the point is to spend the same time on the
    /// compare as a real account does, not to spend it building something to compare with.
    /// </summary>
    private static string? _absentAccountHash;

    /// <summary>
    /// Returns session and setup status for the current request.
    /// </summary>
    /// <remarks>
    /// Anonymous so the frontend can call it before login to decide whether to show the login
    /// screen, the setup wizard, or the app. When authentication is disabled,
    /// <see cref="SessionAuthenticationHandler"/> has already minted the shared admin session for
    /// this request, so this reports it exactly like a real login rather than special-casing the
    /// disabled-auth state here too.
    /// </remarks>
    [AllowAnonymous]
    [HttpGet("status")]
    [ProducesResponseType(typeof(AuthStatusResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AuthStatusResponse>> GetStatusAsync(
        [FromServices] AntiforgeryToken antiforgeryToken,
        CancellationToken cancellationToken = default)
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";

        // Under disabled auth the shared admin session is resolved and its cookie set by
        // SessionAuthenticationHandler, which runs for every request rather than only this one, so
        // the session is already here.
        var session = HttpContext.GetUserSession();
        var authenticationEnabled = _sessionService.IsAuthenticationEnabled();
        var rawToken = SessionService.TokenFromCookie(HttpContext);
        if (authenticationEnabled && session != null && !string.IsNullOrEmpty(rawToken))
        {
            // Authentication runs before the action. A guest can sign in to an account while an
            // earlier status request is still waiting to run here, so confirm the cookie again before
            // this response reports or rotates that old session.
            session = await _sessionService.ValidateSessionAsync(rawToken);
        }

        bool hasData = false;
        bool hasBeenInitialized = false;
        bool hasDataLoaded = false;

        try
        {
            using AppDbContext context = _dbContextFactory.CreateDbContext();
            hasData = await context.Downloads.AnyAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) { _logger.LogWarning(ex, "Failed to check if database has data"); }

        try { hasBeenInitialized = _stateService.GetSetupCompleted(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to check if setup has been completed"); }

        try { hasDataLoaded = _stateService.HasDataLoaded(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to check if data has been loaded"); }

        // Nothing copies IsMainAdmin onto the session row, so the account row is what answers it. Only an
        // account-backed session reaches the query: a guest, an API-key caller and the
        // disabled-authentication session all leave AccountId null (UserSession.cs:29).
        var isMainAdmin = false;
        var ownerPasswordEnabled = false;
        // Null while the server cannot tell.
        bool? accountExists = null;
        if (session?.AccountId is { } accountId)
        {
            try
            {
                using AppDbContext context = _dbContextFactory.CreateDbContext();
                isMainAdmin = await MainAdminVisibility.OwnsInstallationAsync(context, accountId, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested) { _logger.LogWarning(ex, "Failed to check if the session's account is the main admin"); }
        }

        if (_accessService is not null)
        {
            try { ownerPasswordEnabled = await _accessService.HasOwnerPasswordAsync(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to check if the main admin has local credentials"); }

            // While no account exists nobody is the main administrator, yet the setup takes new credentials for
            // a stored service. It then says that a list of allowed users is stored, and with sign-in off it
            // shows the list it would replace.
            try { accountExists = await _accessService.RequiresMainAdminAsync(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to check if an account exists"); }
        }

        // Determine per-service prefill access
        var steamPrefillEnabled = false;
        DateTime? steamPrefillExpiresAt = null;
        var epicPrefillEnabled = false;
        DateTime? epicPrefillExpiresAt = null;
        var battlenetPrefillEnabled = false;
        DateTime? battlenetPrefillExpiresAt = null;
        var riotPrefillEnabled = false;
        DateTime? riotPrefillExpiresAt = null;
        var xboxPrefillEnabled = false;
        DateTime? xboxPrefillExpiresAt = null;

        if (session != null)
        {
            if (session.SessionType.IsAccountHolder())
            {
                steamPrefillEnabled = true;
                epicPrefillEnabled = true;
                battlenetPrefillEnabled = true;
                riotPrefillEnabled = true;
                xboxPrefillEnabled = true;
            }
            else if (session.SessionType == SessionType.Guest)
            {
                steamPrefillEnabled = session.SteamPrefillExpiresAtUtc != null && session.SteamPrefillExpiresAtUtc > DateTime.UtcNow;
                steamPrefillExpiresAt = steamPrefillEnabled
                    ? DateTime.SpecifyKind(session.SteamPrefillExpiresAtUtc!.Value, DateTimeKind.Utc) : null;

                epicPrefillEnabled = session.EpicPrefillExpiresAtUtc != null && session.EpicPrefillExpiresAtUtc > DateTime.UtcNow;
                epicPrefillExpiresAt = epicPrefillEnabled
                    ? DateTime.SpecifyKind(session.EpicPrefillExpiresAtUtc!.Value, DateTimeKind.Utc) : null;

                battlenetPrefillEnabled = session.BattleNetPrefillExpiresAtUtc != null && session.BattleNetPrefillExpiresAtUtc > DateTime.UtcNow;
                battlenetPrefillExpiresAt = battlenetPrefillEnabled
                    ? DateTime.SpecifyKind(session.BattleNetPrefillExpiresAtUtc!.Value, DateTimeKind.Utc) : null;

                riotPrefillEnabled = session.RiotPrefillExpiresAtUtc != null && session.RiotPrefillExpiresAtUtc > DateTime.UtcNow;
                riotPrefillExpiresAt = riotPrefillEnabled
                    ? DateTime.SpecifyKind(session.RiotPrefillExpiresAtUtc!.Value, DateTimeKind.Utc) : null;

                xboxPrefillEnabled = session.XboxPrefillExpiresAtUtc != null && session.XboxPrefillExpiresAtUtc > DateTime.UtcNow;
                xboxPrefillExpiresAt = xboxPrefillEnabled
                    ? DateTime.SpecifyKind(session.XboxPrefillExpiresAtUtc!.Value, DateTimeKind.Utc) : null;
            }
        }

        // Backward-compat: prefillEnabled is true if any service is active
        var prefillEnabled = steamPrefillEnabled || epicPrefillEnabled || battlenetPrefillEnabled || riotPrefillEnabled || xboxPrefillEnabled;

        // Token renewal: once per renewal period the browser leaves here holding a fresh cookie, so a token
        // that leaked from an earlier response stops working shortly after the browser uses the new one.
        // Not for a caller carrying the key: SessionAuthenticationHandler resolves a session for it only
        // while authentication is enabled, the header is present and the path is /scalar or the OpenAPI
        // document (SessionAuthenticationHandler.cs:70-74), that is one session every key caller shares
        // (SessionService._apiKeySession), and no copy of its token is kept
        // (SessionService.GetOrCreateApiKeySessionAsync). Rotating it writes a cookie for that shared
        // session (SessionService.RotateSessionTokenAsync) and retires the token the
        // previous caller was handed, so a key caller would leave here holding a credential belonging to
        // all of them that the next status call breaks. The key authenticates each of its requests on its
        // own. The flag does not repeat the path test: off those two routes the header resolves no session
        // at all, so the only caller it holds back from rotation is one that already carries a cookie and
        // sends the header as well. With authentication disabled the header is never read and the session
        // is the shared one whose cookie the browser runs on, so that path keeps rotating.
        var authenticatedWithApiKey = authenticationEnabled && Request.Headers.ContainsKey("X-Api-Key");
        if (session != null && !authenticatedWithApiKey)
        {
            await _sessionService.RotateSessionTokenAsync(session, HttpContext);
        }

        // The browser also leaves here holding the antiforgery token for whoever this request resolved
        // to. This is the call the client makes on load and again after every sign-in, guest start and
        // sign-out, which is exactly the set of moments the caller changes and the previous token stops
        // matching. Issued for an anonymous caller too, because signing in is itself a POST and needs
        // one. Rotating the session token above does not weaken this: the token here is not the cookie
        // that was just refreshed, and no rotation hands out a value that would pass without it.
        antiforgeryToken.Issue(HttpContext);

        // This route is anonymous, so which settings come from the environment is told only to an
        // account holder, or to whoever is completing setup.
        var modeState = _accessService?.GetModeState();
        var showsEnvironment = session?.SessionType.IsAccountHolder() == true
            || (modeState?.SetupRequired ?? false);
        bool namesAllowedSubjects = isMainAdmin || (!authenticationEnabled && accountExists == false);
        bool mayConfigure = isMainAdmin || accountExists != true;
        List<LoginServiceResponse> loginServices = _accessService?.GetLoginServices(namesAllowedSubjects, mayConfigure) ?? [];
        List<LoginServiceResponse> incompleteLoginServices =
            _accessService?.GetIncompleteLoginServices(namesAllowedSubjects, mayConfigure, showsEnvironment) ?? [];
        if (!showsEnvironment)
        {
            foreach (LoginServiceResponse loginService in loginServices.Concat(incompleteLoginServices))
            {
                loginService.EnvironmentFields = [];
            }
        }

        // authenticationEnabled was resolved above (it gates the admin-session mint). When disabled,
        // the minted session makes IsAuthenticated/SessionType below resolve to a real admin session.
        return Ok(new AuthStatusResponse
        {
            AuthenticationEnabled = authenticationEnabled,
            AccountMode = modeState?.Mode
                ?? (authenticationEnabled ? AccountMode.ApiKeyPassword : AccountMode.Unauthenticated),
            AuthenticationSetupRequired = modeState?.SetupRequired ?? false,
            OidcDisplayName = _accessService?.GetOidcDisplayName(),
            OidcPending = _accessService?.HasPendingOidc() ?? false,
            OwnerOidcEnabled = _accessService?.HasOidcOwner() ?? false,
            OwnerPasswordEnabled = ownerPasswordEnabled,
            SignInModeFromEnvironment = showsEnvironment && (modeState?.ModeFromEnvironment ?? false),
            LoginServices = loginServices,
            IncompleteLoginServices = incompleteLoginServices,
            OwnerLoginServices = _accessService?.GetOwnerLoginServices() ?? [],
            LoginSetupPending = _accessService?.HasPendingOidc() ?? false,
            PendingLoginKind = _accessService?.GetPendingLoginKind(),
            IsAuthenticated = !authenticationEnabled || session != null,
            SessionType = !authenticationEnabled ? Models.SessionType.Admin : session?.SessionType,
            SessionId = session?.Id,
            ExpiresAt = session != null ? DateTime.SpecifyKind(session.ExpiresAtUtc, DateTimeKind.Utc) : (DateTime?)null,
            AccountId = session?.AccountId,
            // Anonymous mode grants the shared session ordinary administrator access, but ownership
            // still belongs only to the account-backed main-administrator session.
            IsMainAdmin = isMainAdmin,
            HasData = hasData,
            HasBeenInitialized = hasBeenInitialized,
            HasDataLoaded = hasDataLoaded,
            GuestAccessEnabled = _sessionService.IsGuestAccessEnabled(),
            GuestDurationHours = _sessionService.GetGuestDurationHours(),
            PrefillEnabled = prefillEnabled,
            SteamPrefillEnabled = steamPrefillEnabled,
            SteamPrefillExpiresAt = steamPrefillExpiresAt,
            EpicPrefillEnabled = epicPrefillEnabled,
            EpicPrefillExpiresAt = epicPrefillExpiresAt,
            BattlenetPrefillEnabled = battlenetPrefillEnabled,
            BattlenetPrefillExpiresAt = battlenetPrefillExpiresAt,
            RiotPrefillEnabled = riotPrefillEnabled,
            RiotPrefillExpiresAt = riotPrefillExpiresAt,
            XboxPrefillEnabled = xboxPrefillEnabled,
            XboxPrefillExpiresAt = xboxPrefillExpiresAt
        });
    }

    /// <summary>
    /// Returns the token a page sends with each live connection it opens.
    /// </summary>
    /// <remarks>
    /// The live connections under /hubs refuse a caller who sends the session cookie alone. The token
    /// belongs to the session of this request, so a page asks for a new one before each connection.
    /// </remarks>
    [HttpGet("hub-token")]
    [ProducesResponseType(typeof(HubTokenResponse), StatusCodes.Status200OK)]
    public ActionResult<HubTokenResponse> GetHubToken([FromServices] ProtectedSessionIds sessionIds)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(new HubTokenResponse
        {
            Token = sessionIds.Protect(HubTokenMiddleware.Purpose, HttpContext.GetRequiredSessionId())
        });
    }

    /// <summary>
    /// Signs an account in with a username and password, plus the installation key when selected.
    /// </summary>
    /// <remarks>
    /// Password mode checks the account credentials alone; API-key-and-password mode checks all
    /// three values. In anonymous mode only the main administrator may use this endpoint, so an
    /// expired owner session can be restored without granting ordinary accounts an optional login.
    ///
    /// Every way this can fail is answered identically - the same status and the same body - because a
    /// caller who can tell them apart learns which usernames exist, which passwords are close, and
    /// whether their guessing is having an effect. That includes an account locked by too many recent
    /// failures, which is the one that would otherwise confirm a username outright.
    ///
    /// If the browser already held a session, it is revoked so the sign-in does not leave two live
    /// sessions for the same browser: a guest first, an account or administrator session just before the
    /// new cookie is set.
    /// </remarks>
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("login")]
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<LoginResponse>> LoginAsync([FromBody] LoginRequest request)
    {
        var account = await FindAccountAsync(request.Username);

        // The password is verified before anything else is decided, and against a throwaway hash when
        // there is no usable local credential, so an unknown username or an external-only account costs
        // the same PBKDF2 work as a real one. Skipping
        // it would answer in a few milliseconds instead of a few hundred, which is a username oracle
        // that no shared error message hides. This mirrors what ApiKeyService.ValidateApiKey:107-112
        // does for a key of the wrong length.
        var password = VerifyPassword(account, request.Password);
        var passwordMatched = password is PasswordVerificationResult.Success
            or PasswordVerificationResult.SuccessRehashNeeded;
        var passwordMode = _accessService?.UsesPassword() ?? true;
        var ownerSignIn = _accessService?.AllowsOwnerPassword(account) ?? false;
        passwordMode |= ownerSignIn;
        var keyRequired = ownerSignIn
            ? _accessService?.RequiresApiKeyForOidc() ?? true
            : _accessService?.RequiresApiKeyForPassword() ?? true;
        var keyMatched = !keyRequired || _apiKeyService.ValidateApiKey(request.ApiKey);

        // Checked after the password rather than instead of it, for the same reason: a locked account
        // that answered without hashing would be recognizable by how fast it refused.
        var locked = account != null && _accountLockout.IsLocked(account.Id);

        if (!passwordMode || account == null || account.IsDisabled || !passwordMatched || !keyMatched || locked)
        {
            if (passwordMode
                && account != null
                && !string.IsNullOrEmpty(account.PasswordHash)
                && !account.IsDisabled
                && !locked
                && keyMatched
                && !passwordMatched)
            {
                // Only a wrong password against a real, usable account is counted. In modes that
                // require the installation key, a caller without it is not making a credible attempt
                // on this account; counting those would let anyone lock any account they can name.
                // Unknown usernames and untrusted key attempts are the per-IP limiter's to bound.
                _accountLockout.RecordFailure(account.Id);
            }

            _logger.LogWarning("Failed login attempt from {IP}", HttpContext.Connection.RemoteIpAddress);

            // No session and, when the username was unknown, no account either.
            await _identityAuditService.RecordAsync(
                IdentityAuditEvent.LoginFailed,
                performedByAccountId: account?.Id,
                performedBySessionId: null,
                targetAccountId: account?.Id);

            return InvalidCredentialsRefused();
        }

        // The new cookie replaces the one this browser holds, so no browser could sign the old session
        // out afterwards. A guest ends here, before its prefill could outlive it; an account or
        // administrator session ends as the last step before the new cookie is set, and a failure there
        // takes the new session back, so a failed sign-in leaves the person on the session they held.
        var existingToken = SessionService.TokenFromCookie(HttpContext);
        UserSession? existingSession = null;
        if (!string.IsNullOrEmpty(existingToken))
        {
            existingSession = await _sessionService.ValidateSessionAsync(existingToken);
            if (existingSession is { SessionType: SessionType.Guest })
            {
                await _sessionService.EndGuestSessionAsync(existingSession.Id, HttpContext.RequestServices);
            }
        }

        if (AccessModeRead is not null)
        {
            await AccessModeRead();
        }

        (string RawToken, UserSession Session)? result = keyRequired
            ? await _sessionService.CreateAdminSessionAsync(request.ApiKey, HttpContext, account)
            : await _sessionService.CreateAccountSessionAsync(HttpContext, account);
        if (result is null)
        {
            // The key checked above is the key this rechecks, so the two disagree only when the key was
            // rotated in between - ApiKeyService.RegenerateApiKey replaces it for the whole process.
            // The caller is told what everyone else is told, having genuinely arrived with a key that no
            // longer works.
            _logger.LogWarning("Login lost a race with an API key rotation");
            await _identityAuditService.RecordAsync(
                IdentityAuditEvent.LoginFailed,
                performedByAccountId: account.Id,
                performedBySessionId: null,
                targetAccountId: account.Id);
            return InvalidCredentialsRefused();
        }

        var (rawToken, session) = result.Value;

        _accountLockout.Clear(account.Id);
        try
        {
            // A mode saved after the read above ended the password sessions it refuses before this one
            // existed, and every other session already existed for that sweep. So only this session is
            // read against the sweep's rule again, and it ends here when the saved mode refuses it. A new
            // password is stored before the account's sessions are ended, so a password replaced since the
            // check above either ended this session already or is seen by the stamp. A new API key is stored
            // before the sessions are cleared in the same way, so the key is asked again here.
            bool refusedByMode = _accessService is not null
                && !_accessService.UsesPassword()
                && !_accessService.AllowsOwnerPassword(account);
            if (refusedByMode
                || (keyRequired && !_apiKeyService.ValidateApiKey(request.ApiKey))
                || !await StampSignInAsync(
                    account.Id,
                    account.PasswordHash,
                    request.Password,
                    rewriteHash: password == PasswordVerificationResult.SuccessRehashNeeded))
            {
                await _sessionService.RevokeSessionAsync(session.Id);
                await _identityAuditService.RecordAsync(
                    IdentityAuditEvent.LoginFailed,
                    performedByAccountId: account.Id,
                    performedBySessionId: null,
                    targetAccountId: account.Id);
                return InvalidCredentialsRefused();
            }
            await _sessionService.EndReplacedSessionAsync(existingSession, HttpContext.RequestServices);
        }
        catch
        {
            await _sessionService.TakeBackSessionAsync(session.Id);
            throw;
        }

        // The account is the actor and the target: it is the identity the event is about.
        await _identityAuditService.RecordAsync(
            IdentityAuditEvent.LoginSucceeded,
            performedByAccountId: account.Id,
            performedBySessionId: session.Id,
            targetAccountId: account.Id);

        _sessionService.SetSessionCookie(HttpContext, rawToken, session.ExpiresAtUtc);

        // Broadcast session created
        await _signalR.NotifySessionAsync(SignalREvents.UserSessionCreated, new
        {
            sessionId = session.Id.ToString(),
            sessionType = session.SessionType
        }, new SessionAudience(session.Id, account.IsMainAdmin, OwnGroup: false,
            UserAccountId: session.SessionType == SessionType.User ? account.Id : null));

        return Ok(new LoginResponse
        {
            Success = true,
            SessionType = session.SessionType,
            ExpiresAt = DateTime.SpecifyKind(session.ExpiresAtUtc, DateTimeKind.Utc)
        });
    }

    /// <summary>
    /// Changes the password of the account the caller is signed in as.
    /// </summary>
    /// <remarks>
    /// Only your own, and only with the current password: a session that has been left open on a shared
    /// machine is not permission to change what the password is.
    ///
    /// A wrong current password counts against the same per-account limit a failed sign-in does. Without
    /// that, an attacker holding any live session guesses here instead of at the sign-in screen and the
    /// lockout never fires.
    ///
    /// The session's token is replaced on success and the one the caller arrived with stops working,
    /// so a stolen cookie does not outlive the password it was obtained under.
    /// </remarks>
    [EnableRateLimiting("auth")]
    [HttpPost("password")]
    [ProducesResponseType(typeof(MessageResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageResponse>> ChangePasswordAsync([FromBody] ChangePasswordRequest request)
    {
        // [Authorize] answers a caller with no session at all, which is a 401 and no body. What reaches
        // here without an account is a session that has one of the two shapes that never had one: a
        // caller carrying only the API key, and the shared session used while authentication is
        // disabled. Neither has a password to change.
        var session = HttpContext.GetUserSession();
        if (session?.AccountId is not { } accountId)
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new CredentialRefusalResponse
                {
                    StageKey = CredentialRefusalResponse.AccountRequired,
                    Error = "This session is not signed in as an account"
                });
        }

        await using var context = await _dbContextFactory.CreateDbContextAsync();
        await AccountsController._accountWriteLock.WaitAsync();
        try
        {
            UserAccount? account = await context.UserAccounts.FirstOrDefaultAsync(a => a.Id == accountId);
            if (account == null)
            {
                // The account was deleted while this session was open. SessionService.ValidateSessionAsync
                // rejects such a session on its next request, so this is the same answer arriving here
                // first rather than a state of its own.
                return StatusCode(
                    StatusCodes.Status403Forbidden,
                    new CredentialRefusalResponse
                    {
                        StageKey = CredentialRefusalResponse.AccountRequired,
                        Error = "This session is not signed in as an account"
                    });
            }

            if (_accountLockout.IsLocked(accountId))
            {
                return StatusCode(
                    StatusCodes.Status403Forbidden,
                    new CredentialRefusalResponse
                    {
                        StageKey = CredentialRefusalResponse.AccountLocked,
                        Error = "Too many failed password attempts. Try again later."
                    });
            }

            PasswordVerificationResult current = _passwordHasher.VerifyHashedPassword(account, account.PasswordHash, request.CurrentPassword);
            if (current == PasswordVerificationResult.Failed)
            {
                _accountLockout.RecordFailure(accountId);
                return StatusCode(
                    StatusCodes.Status401Unauthorized,
                    new CredentialRefusalResponse
                    {
                        StageKey = CredentialRefusalResponse.PasswordIncorrect,
                        Error = "The current password is incorrect"
                    });
            }

            // The rules the account was created under, run against the replacement, so a password that
            // could not have been chosen at sign-up cannot be arrived at by changing to it. The single
            // validator is the one place those rules live, which is why this builds one rather than
            // restating them.
            FluentValidation.Results.ValidationResult proposed = new AccountCredentialsRequestValidator().Validate(
                new AccountCredentialsRequest { Username = account.Username, Password = request.NewPassword });
            if (!proposed.IsValid)
            {
                return BadRequest(new CredentialRefusalResponse
                {
                    StageKey = CredentialRefusalResponse.PasswordRejected,
                    Error = proposed.Errors[0].ErrorMessage
                });
            }

            account.PasswordHash = _passwordHasher.HashPassword(account, request.NewPassword);
            account.UpdatedAtUtc = DateTimeExtensions.StoredNow();
            await context.SaveChangesAsync();
        }
        finally
        {
            AccountsController._accountWriteLock.Release();
        }

        _accountLockout.Clear(accountId);

        // Every other place a password is replaced ends the account's sessions
        // (AccountsController.EditAccountAsync, AccountSetupController.RecoverMainAdminPasswordAsync),
        // and this is the one a person reaches for when they believe somebody else knows the password.
        // Rotating the caller's own token says nothing about the sessions the same account has open
        // elsewhere, and an account holder's session does not expire. The caller's own is spared for
        // the reason the rotation below is preferred to a revoke.
        await _sessionService.RevokeAccountSessionsAsync(accountId, HttpContext.RequestServices, session.Id);
        await _signalR.NotifyAllAsync(SignalREvents.AccountsChanged);

        // The session survives the change and gets a new token, rather than being revoked: changing a
        // password should not sign the caller out. The token the caller arrived with was obtained under
        // the old password, so it ends in the same write, whatever the renewal timer says, and the live
        // connections opened with it are dropped.
        var rotated = await _sessionService.ReissueSessionTokenAsync(session, HttpContext);

        if (rotated == null)
        {
            // Reached when the session row is gone, which is what regenerating the API key does to
            // every session (SessionService.ClearAllSessionsAsync). The password is already changed and
            // the caller has to sign in again, which is what the missing row means anyway.
            _logger.LogWarning("Session {SessionId} was gone before its token could be replaced", session.Id);
        }

        // The account is both the actor and the target, which is what tells this apart from the row an
        // administrator setting somebody else's password writes.
        await _identityAuditService.RecordAsync(
            IdentityAuditEvent.PasswordChanged,
            performedByAccountId: accountId,
            performedBySessionId: session.Id,
            targetAccountId: accountId);

        _logger.LogInformation("Password changed for account {AccountId}", accountId);

        return Ok(MessageResponse.Ok("Password changed"));
    }

    /// <summary>
    /// Starts a time-limited guest session.
    /// </summary>
    /// <remarks>
    /// For each prefill service enabled by default, grants that service's guest-prefill access
    /// immediately so the guest does not have to ask an admin to turn it on. Rejected when guest
    /// access is turned off, and while setup is unfinished.
    ///
    /// Rate limited because it is the one endpoint that writes rows for a caller who presented
    /// nothing: each call inserts a session and up to five prefill grants.
    /// </remarks>
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("guest")]
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<LoginResponse>> StartGuestAsync([FromServices] GuestBanCookie guestBanCookie)
    {
        if (!_sessionService.IsGuestAccessEnabled())
        {
            throw new ForbiddenException("Guest access is disabled") { StageKey = "errors.guest.disabled" };
        }

        // An unfinished installation serves the setup wizard and nothing else, and a guest cannot
        // finish it: the wizard's saves are admin-gated and it offers no way out. A guest session
        // handed out in that state leaves the caller looking at a screen that refuses everything, so
        // the session is refused instead.
        if (!_stateService.GetSetupCompleted())
        {
            throw new ForbiddenException("Setup is not complete") { StageKey = "errors.guest.setupIncomplete" };
        }

        // Nobody owns an installation that has authentication on and no account yet, so a guest
        // session there reads the cache of an installation whose owner has not signed in once. The
        // account count only decides this while authentication is on: an installation running with
        // it off is account-less on purpose and always will be, and a bare no-account test would
        // refuse guests there forever. FirstAdminSessionResetService guards itself the same way.
        if (_sessionService.IsAuthenticationEnabled())
        {
            await using var context = await _dbContextFactory.CreateDbContextAsync();
            if (!await context.UserAccounts.AnyAsync())
            {
                throw new ForbiddenException("No administrator account exists yet")
                {
                    StageKey = "errors.guest.noAdministrator"
                };
            }
        }

        // A second tab still on the sign-in screen shares this browser's cookie, and the new guest's
        // cookie replaces it, so no browser could sign the old session out afterwards. A guest ends
        // here, before its prefill could outlive it; a signed-in session ends as the last step before the
        // guest gets its cookie, and any failure after the guest session is made takes it back, so a
        // failed start leaves the person on the session they held. The shared session used while
        // authentication is off is every anonymous caller's, so it is never the one replaced.
        var existingToken = SessionService.TokenFromCookie(HttpContext);
        UserSession? existingSession = null;
        if (!string.IsNullOrEmpty(existingToken))
        {
            existingSession = await _sessionService.ValidateSessionAsync(existingToken);
            if (existingSession is { SessionType: SessionType.Guest })
            {
                await _sessionService.EndGuestSessionAsync(existingSession.Id, HttpContext.RequestServices);
            }
        }

        var result = await _sessionService.CreateGuestSessionAsync(HttpContext);
        if (result == null)
        {
            return StatusCode(500, new ErrorResponse
            {
                Error = "Failed to create guest session",
                StageKey = "errors.guest.sessionFailed"
            });
        }

        var (rawToken, session) = result.Value;
        try
        {
            // Auto-grant per-service prefill access if enabled by default
            if (_sessionService.IsSteamPrefillEnabled())
            {
                await _sessionService.GrantSteamPrefillAccessAsync(session.Id, _sessionService.GetGuestPrefillDurationHours());
            }

            if (_sessionService.IsEpicPrefillEnabled())
            {
                await _sessionService.GrantEpicPrefillAccessAsync(session.Id, _stateService.GetEpicGuestPrefillDurationHours());
            }

            if (_sessionService.IsBattleNetPrefillEnabled())
            {
                await _sessionService.GrantBattleNetPrefillAccessAsync(session.Id, _stateService.GetBattleNetGuestPrefillDurationHours());
            }

            if (_sessionService.IsRiotPrefillEnabled())
            {
                await _sessionService.GrantRiotPrefillAccessAsync(session.Id, _stateService.GetRiotGuestPrefillDurationHours());
            }

            if (_stateService.GetXboxGuestPrefillEnabledByDefault())
            {
                await _sessionService.GrantXboxPrefillAccessAsync(session.Id, _stateService.GetXboxGuestPrefillDurationHours());
            }

            await guestBanCookie.RememberAsync(HttpContext, session.Id,
                existingSession is { SessionType: SessionType.Guest } ? existingSession.Id : null);

            await _sessionService.EndReplacedSessionAsync(existingSession, HttpContext.RequestServices);
        }
        catch
        {
            await _sessionService.TakeBackSessionAsync(session.Id);
            throw;
        }

        _sessionService.SetSessionCookie(HttpContext, rawToken, session.ExpiresAtUtc);

        // Broadcast session created
        await _signalR.NotifySessionAsync(SignalREvents.UserSessionCreated, new
        {
            sessionId = session.Id.ToString(),
            sessionType = session.SessionType
        }, new SessionAudience(session.Id, MainAdminOnly: false, OwnGroup: true));

        return Ok(new LoginResponse
        {
            Success = true,
            SessionType = session.SessionType,
            ExpiresAt = DateTime.SpecifyKind(session.ExpiresAtUtc, DateTimeKind.Utc)
        });
    }

    /// <summary>
    /// Lightweight presence heartbeat for the current session.
    /// </summary>
    /// <remarks>
    /// The authenticated request itself triggers
    /// SessionAuthenticationHandler.UpdateLastSeenAsync (throttled to 60s server-side), which
    /// broadcasts SessionLastSeenUpdated on SignalR. Called by useActivityTracker while the tab is
    /// active so the user's presence dot stays "active" instead of flipping to "away" when no
    /// other API calls happen to be in-flight.
    /// </remarks>
    [HttpPost("heartbeat")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult Heartbeat()
    {
        return Ok();
    }

    /// <summary>
    /// Revokes the caller's session and clears the session cookie.
    /// </summary>
    /// <remarks>
    /// Succeeds when the caller had no session to begin with. The cookie is always cleared; when the
    /// session cannot be marked ended, the answer is 500 with code <c>sessionCookieCleared</c> and the
    /// session stays valid on the server until it expires, with no cookie left in this browser for it.
    /// With authentication off, the shared session every browser uses is left as it is.
    /// </remarks>
    [AllowAnonymous]
    [HttpPost("logout")]
    [ProducesResponseType(typeof(LogoutResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<LogoutResponse>> LogoutAsync()
    {
        var rawToken = SessionService.TokenFromCookie(HttpContext);
        var revoked = true;
        if (!string.IsNullOrEmpty(rawToken))
        {
            // A database that cannot be read cannot say whose session the cookie names, so nothing is ended,
            // but the cookie is still cleared below for the same reason as a failed revoke.
            UserSession? session = null;
            try
            {
                session = await _sessionService.ValidateSessionAsync(rawToken);
            }
            catch (Exception ex)
            {
                revoked = false;
                _logger.LogError(ex, "Could not read the session on sign-out; its cookie is cleared anyway");
            }

            // With authentication off every browser shares one session and the next request is handed it
            // again, so signing it out ends nothing; revoking it would only drop every browser's live
            // connections and leave their prefill under an id no page holds. Any other session a cookie
            // names there is ended by the authentication handler, which swaps it for the shared one.
            if (session != null
                && (_sessionService.IsAuthenticationEnabled()
                    || HttpContext.GetUserSession()?.Id == session.Id && !_sessionService.IsSharedAdminSession(session.Id)))
            {
                // A guest who signs out loses prefill access, so their running prefill stops the same way
                // it does when an admin revokes the guest.
                var guest = session.SessionType == SessionType.Guest;
                if (guest)
                    PrefillDaemonServiceBase.GuestGate.EnterStop(session.Id);
                var cleanup = guest
                    ? PrefillDaemonServiceBase.TerminateGuestSessionsAsync(PrefillDaemonServiceBase.ResolveAllDaemons(HttpContext.RequestServices),
                        session.Id, "Guest signed out", PrefillDaemonServiceBase.AccessEndedReasonKey, session.Id.ToString())
                    : Task.FromResult(new GuestPrefillStopResult(0, 0));
                GuestPrefillStopResult stopped;
                try
                {
                    // The browser is told it signed out whatever happens here, so a failed save still ends
                    // with the cookie cleared below; otherwise the next page load signs the person back in.
                    try
                    {
                        await _sessionService.RevokeSessionAsync(session.Id, signedOut: true);
                    }
                    catch (Exception ex)
                    {
                        revoked = false;
                        _logger.LogError(ex, "Could not end session {SessionId} on sign-out; its cookie is cleared anyway", session.Id);
                    }

                    // Any other session's prefill stops after the revoke, so a start still finishing for it finds
                    // the session revoked and ends itself.
                    if (!guest)
                        cleanup = PrefillDaemonServiceBase.TerminateGuestSessionsAsync(PrefillDaemonServiceBase.ResolveAllDaemons(HttpContext.RequestServices),
                            session.Id, "Signed out", PrefillDaemonServiceBase.AccessEndedReasonKey, session.Id.ToString());

                    // Broadcast session revoked. The revoke told the session's own windows and closed them.
                    if (revoked)
                        await _signalR.NotifySessionAsync(SignalREvents.UserSessionRevoked, new
                        {
                            sessionId = session.Id.ToString(),
                            sessionType = session.SessionType
                        }, await _sessionService.GetAudienceAsync(session.Id) with { OwnGroup = false });
                }
                finally
                {
                    try { stopped = await cleanup; }
                    finally { if (guest) PrefillDaemonServiceBase.GuestGate.ExitStop(session.Id); }
                }
                // A failed cleanup does not fail the sign-out. A guest's stays pending for "Clear all guests" to
                // retry; any other session's stays listed for an admin to stop.
                if (!stopped.Success)
                    _logger.LogWarning("Session {SessionId} signed out, but prefill cleanup is incomplete: {FailedSessions} sessions and {PendingStarts} starts remain",
                        session.Id, stopped.FailedSessions, stopped.PendingStarts);
            }
        }

        _sessionService.ClearSessionCookie(HttpContext);

        if (!revoked)
            return StatusCode(StatusCodes.Status500InternalServerError, new ErrorResponse
            {
                Error = "Signed out on this device, but the session could not be ended on the server.",
                Code = ErrorResponse.SessionCookieClearedCode
            });

        return Ok(new LogoutResponse { Success = true, Message = "Logged out successfully" });
    }

    /// <summary>
    /// Returns whether guest mode is locked and the duration a new guest session would get.
    /// </summary>
    /// <remarks>
    /// Requires a session, so the guest-mode settings reach callers who already hold one rather than
    /// anyone who can reach the port. A caller with no session is answered 401 and gets neither value
    /// from here.
    /// </remarks>
    [HttpGet("guest/status")]
    [ProducesResponseType(typeof(GuestStatusResponse), StatusCodes.Status200OK)]
    public ActionResult<GuestStatusResponse> GetGuestStatus()
    {
        return Ok(new GuestStatusResponse
        {
            IsLocked = _sessionService.IsGuestModeLocked(),
            DurationHours = _sessionService.GetGuestDurationHours()
        });
    }

    // --- Guest Configuration Endpoints ---

    /// <summary>
    /// Returns the guest-mode duration and lock state, for the guest onboarding screen.
    /// </summary>
    /// <remarks>
    /// Any session may read it, a guest's included, so the guest onboarding screen shows these
    /// settings once the visitor has signed in rather than to anyone who can reach the port.
    /// </remarks>
    [HttpGet("guest/config")]
    [ProducesResponseType(typeof(GuestConfigResponse), StatusCodes.Status200OK)]
    public ActionResult<GuestConfigResponse> GetGuestConfig()
    {
        return Ok(new GuestConfigResponse
        {
            DurationHours = _sessionService.GetGuestDurationHours(),
            IsLocked = _sessionService.IsGuestModeLocked()
        });
    }

    /// <summary>
    /// Returns the current default guest-session duration, for the admin settings screen.
    /// </summary>
    /// <remarks>
    /// Also reports where the value comes from: a UI override, the environment/appsettings, or the
    /// built-in default when neither sets it.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("guest/config/duration")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(GuestDurationResponse), StatusCodes.Status200OK)]
    public ActionResult<GuestDurationResponse> GetGuestDuration()
    {
        return Ok(new GuestDurationResponse
        {
            DurationHours = _sessionService.GetGuestDurationHours(),
            Source = _sessionService.GetGuestDurationSource(),
            CanEdit = true,
            EnvVarValue = _sessionService.GetGuestDurationDefault()
        });
    }

    /// <summary>
    /// Sets or clears the UI override for the default guest-session duration.
    /// </summary>
    /// <remarks>
    /// A null <c>DurationHours</c> clears the override and reverts to the environment/appsettings
    /// default; existing guest sessions keep whatever duration they were granted with.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("guest/config/duration")]
    [ProducesResponseType(typeof(GuestDurationResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<GuestDurationResponse>> SetGuestDurationAsync([FromBody] GuestDurationRequest request)
    {
        if (request.DurationHours.HasValue && (request.DurationHours.Value < 1 || request.DurationHours.Value > 720))
        {
            return BadRequest(ApiResponse.Invalid("Duration must be between 1 and 720 hours"));
        }

        int effectiveHours;
        string source;
        await _guestConfigWriteLock.WaitAsync();
        try
        {
            if (request.DurationHours is null)
            {
                _sessionService.ClearDurationOverride();
                _logger.LogInformation("Guest duration UI override cleared (will revert to env/appsettings default)");
            }
            else
            {
                _sessionService.SetGuestDurationHours(request.DurationHours.Value);
                _logger.LogInformation("Default guest duration updated to {Hours}h (existing sessions unchanged)", request.DurationHours.Value);
            }

            // Broadcast the effective (post-merge) value, not the raw request value, so clients
            // see the env/appsettings fallback when the override is cleared.
            effectiveHours = _sessionService.GetGuestDurationHours();
            source = _sessionService.GetGuestDurationSource();
            var announced = new
            {
                durationHours = effectiveHours
            };
            PushOrder.Send(() => _signalR.NotifyAllAsync(SignalREvents.GuestDurationUpdated, announced));
        }
        finally
        {
            _guestConfigWriteLock.Release();
        }

        return Ok(new GuestDurationResponse
        {
            DurationHours = effectiveHours,
            Source = source,
            CanEdit = true,
            EnvVarValue = _sessionService.GetGuestDurationDefault()
        });
    }

    /// <summary>
    /// Locks or unlocks guest mode.
    /// </summary>
    /// <remarks>
    /// While locked, no new guest sessions can be started; existing guest sessions are unaffected.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("guest/config/lock")]
    [ProducesResponseType(typeof(GuestLockResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<GuestLockResponse>> SetGuestLockAsync([FromBody] GuestLockRequest request)
    {
        await _guestConfigWriteLock.WaitAsync();
        try
        {
            _sessionService.SetGuestModeLocked(request.IsLocked);

            PushOrder.Send(() => _signalR.NotifyAllAsync(SignalREvents.GuestModeLockChanged, new
            {
                isLocked = request.IsLocked
            }));
        }
        finally
        {
            _guestConfigWriteLock.Release();
        }

        return Ok(new GuestLockResponse
        {
            Success = true,
            IsLocked = request.IsLocked,
            Message = request.IsLocked ? "Guest mode locked" : "Guest mode unlocked"
        });
    }

    // --- Guest Prefill Endpoints ---

    /// <summary>
    /// Returns the Steam guest-prefill defaults.
    /// </summary>
    /// <remarks>
    /// Also includes the Epic and Battle.net enabled flags that predate those services getting
    /// their own guest-prefill config endpoints below. Any session may read it, a guest's
    /// included, once the visitor has signed in.
    /// </remarks>
    [HttpGet("guest/prefill/config")]
    [ProducesResponseType(typeof(GuestPrefillConfigResponse), StatusCodes.Status200OK)]
    public ActionResult<GuestPrefillConfigResponse> GetGuestPrefillConfig()
    {
        return Ok(new GuestPrefillConfigResponse
        {
            EnabledByDefault = _sessionService.IsSteamPrefillEnabled(),
            DurationHours = _sessionService.GetGuestPrefillDurationHours(),
            MaxThreadCount = _stateService.GetDefaultGuestMaxThreadCount(),
            EpicMaxThreadCount = _stateService.GetEpicDefaultGuestMaxThreadCount()
        });
    }

    /// <summary>
    /// Saves the Steam guest-prefill defaults.
    /// </summary>
    /// <remarks>
    /// Optionally also saves the Battle.net and Riot defaults alongside them, but only when the
    /// caller supplies values for those since they are separate anonymous services. Turning a
    /// service on that was off grants it immediately to every eligible active guest session
    /// instead of waiting for their next login.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("guest/prefill/config")]
    [ProducesResponseType(typeof(SetGuestPrefillConfigResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<SetGuestPrefillConfigResponse>> SetGuestPrefillConfigAsync([FromBody] GuestPrefillConfigRequest request)
    {
        if (!GuestPrefillValidation.TryValidateDurationHours(request.DurationHours, out string durationError)
            || (request.BattleNetDurationHours is { } battleNetHours
                && !GuestPrefillValidation.TryValidateDurationHours(battleNetHours, out durationError))
            || (request.RiotDurationHours is { } riotHours
                && !GuestPrefillValidation.TryValidateDurationHours(riotHours, out durationError)))
        {
            return BadRequest(ApiResponse.Invalid(durationError));
        }

        await _guestConfigWriteLock.WaitAsync();
        try
        {
            var wasSteamEnabled = _sessionService.IsSteamPrefillEnabled();
            var wasBattleNetEnabled = _stateService.GetBattleNetGuestPrefillEnabledByDefault();
            var wasRiotEnabled = _stateService.GetRiotGuestPrefillEnabledByDefault();

            var turnedOn = new List<(PrefillPlatform Service, int DurationHours)>();
            if (request.EnabledByDefault && !wasSteamEnabled)
                turnedOn.Add((PrefillPlatform.Steam, request.DurationHours));
            if (request.BattleNetEnabledByDefault is true && !wasBattleNetEnabled)
                turnedOn.Add((PrefillPlatform.BattleNet,
                    request.BattleNetDurationHours ?? _stateService.GetBattleNetGuestPrefillDurationHours()));
            if (request.RiotEnabledByDefault is true && !wasRiotEnabled)
                turnedOn.Add((PrefillPlatform.Riot,
                    request.RiotDurationHours ?? _stateService.GetRiotGuestPrefillDurationHours()));

            Dictionary<PrefillPlatform, int> grantCounts = await StoreGuestPrefillDefaultsAsync(turnedOn, () =>
            {
                _sessionService.SetSteamGuestPrefillEnabled(request.EnabledByDefault);
                _sessionService.SetGuestPrefillDurationHours(request.DurationHours);
                _stateService.SetDefaultGuestMaxThreadCount(request.MaxThreadCount);

                // Battle.net is an optional, anonymous service; only update when the caller supplies values.
                if (request.BattleNetEnabledByDefault.HasValue)
                    _stateService.SetBattleNetGuestPrefillEnabledByDefault(request.BattleNetEnabledByDefault.Value);
                if (request.BattleNetDurationHours.HasValue)
                    _stateService.SetBattleNetGuestPrefillDurationHours(request.BattleNetDurationHours.Value);

                // Riot is an optional, anonymous service; only update when the caller supplies values.
                if (request.RiotEnabledByDefault.HasValue)
                    _stateService.SetRiotGuestPrefillEnabledByDefault(request.RiotEnabledByDefault.Value);
                if (request.RiotDurationHours.HasValue)
                    _stateService.SetRiotGuestPrefillDurationHours(request.RiotDurationHours.Value);
            });
            int steamGrantCount = grantCounts.GetValueOrDefault(PrefillPlatform.Steam);
            int battleNetGrantCount = grantCounts.GetValueOrDefault(PrefillPlatform.BattleNet);
            int riotGrantCount = grantCounts.GetValueOrDefault(PrefillPlatform.Riot);

            if (steamGrantCount > 0 || battleNetGrantCount > 0 || riotGrantCount > 0)
            {
                _logger.LogInformation(
                    "Default guest prefill config updated: enabled={Enabled}, duration={Hours}h, maxThreads={MaxThreads}; granted to {SteamCount} Steam, {BattleNetCount} Battle.net, {RiotCount} Riot guest session(s)",
                    request.EnabledByDefault, request.DurationHours, request.MaxThreadCount,
                    steamGrantCount, battleNetGrantCount, riotGrantCount);
            }
            else
            {
                _logger.LogInformation(
                    "Default guest prefill config updated: enabled={Enabled}, duration={Hours}h, maxThreads={MaxThreads} (existing sessions unchanged)",
                    request.EnabledByDefault, request.DurationHours, request.MaxThreadCount);
            }

            // Each payload is read under the lock: the push leaves later, when another save may already
            // have stored newer values.
            var steamConfig = new
            {
                enabledByDefault = _sessionService.IsSteamPrefillEnabled(),
                durationHours = _sessionService.GetGuestPrefillDurationHours(),
                maxThreadCount = _stateService.GetDefaultGuestMaxThreadCount()
            };
            PushOrder.Send(() => _signalR.NotifyAllAsync(SignalREvents.GuestPrefillConfigChanged, steamConfig));

            // Each service's guest panel listens only for its own event, so every service this save
            // wrote is announced.
            if (request.BattleNetEnabledByDefault.HasValue || request.BattleNetDurationHours.HasValue)
            {
                var battleNetConfig = new
                {
                    enabledByDefault = _stateService.GetBattleNetGuestPrefillEnabledByDefault(),
                    durationHours = _stateService.GetBattleNetGuestPrefillDurationHours(),
                    battleNetMaxThreadCount = _stateService.GetBattleNetDefaultGuestMaxThreadCount()
                };
                PushOrder.Send(() => _signalR.NotifyAllAsync(SignalREvents.BattleNetGuestPrefillConfigChanged, battleNetConfig));
            }
            if (request.RiotEnabledByDefault.HasValue || request.RiotDurationHours.HasValue)
            {
                var riotConfig = new
                {
                    enabledByDefault = _stateService.GetRiotGuestPrefillEnabledByDefault(),
                    durationHours = _stateService.GetRiotGuestPrefillDurationHours(),
                    riotMaxThreadCount = _stateService.GetRiotDefaultGuestMaxThreadCount()
                };
                PushOrder.Send(() => _signalR.NotifyAllAsync(SignalREvents.RiotGuestPrefillConfigChanged, riotConfig));
            }
        }
        finally
        {
            _guestConfigWriteLock.Release();
        }

        return Ok(new SetGuestPrefillConfigResponse
        {
            Success = true,
            EnabledByDefault = _sessionService.IsSteamPrefillEnabled(),
            DurationHours = _sessionService.GetGuestPrefillDurationHours(),
            MaxThreadCount = _stateService.GetDefaultGuestMaxThreadCount()
        });
    }

    // --- Epic Guest Prefill Endpoints ---

    /// <summary>
    /// Returns the Epic guest-prefill defaults.
    /// </summary>
    /// <remarks>
    /// Any session may read it, a guest's included, so the guest onboarding screen shows these
    /// defaults once the visitor has signed in rather than to anyone who can reach the port.
    /// </remarks>
    [HttpGet("guest/epic-prefill/config")]
    [ProducesResponseType(typeof(EpicGuestPrefillConfigResponse), StatusCodes.Status200OK)]
    public ActionResult<EpicGuestPrefillConfigResponse> GetEpicPrefillConfig()
    {
        return Ok(new EpicGuestPrefillConfigResponse
        {
            EnabledByDefault = _stateService.GetEpicGuestPrefillEnabledByDefault(),
            DurationHours = _stateService.GetEpicGuestPrefillDurationHours(),
            MaxThreadCount = _stateService.GetEpicDefaultGuestMaxThreadCount()
        });
    }

    /// <summary>
    /// Saves the Epic guest-prefill defaults.
    /// </summary>
    /// <remarks>
    /// Turning it on when it was off grants Epic prefill immediately to every eligible active
    /// guest session instead of waiting for their next login.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("guest/epic-prefill/config")]
    [ProducesResponseType(typeof(SetGuestPrefillConfigResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<SetGuestPrefillConfigResponse>> SetEpicPrefillConfigAsync([FromBody] EpicGuestPrefillConfigRequest request)
    {
        if (!GuestPrefillValidation.TryValidateDurationHours(request.DurationHours, out var durationError))
        {
            return BadRequest(ApiResponse.Invalid(durationError));
        }

        await _guestConfigWriteLock.WaitAsync();
        try
        {
            var wasEnabled = _stateService.GetEpicGuestPrefillEnabledByDefault();

            var turnedOn = new List<(PrefillPlatform Service, int DurationHours)>();
            if (request.EnabledByDefault && !wasEnabled)
                turnedOn.Add((PrefillPlatform.Epic, request.DurationHours));
            Dictionary<PrefillPlatform, int> grantCounts = await StoreGuestPrefillDefaultsAsync(turnedOn, () =>
            {
                _stateService.SetEpicGuestPrefillEnabledByDefault(request.EnabledByDefault);
                _stateService.SetEpicGuestPrefillDurationHours(request.DurationHours);
                _stateService.SetEpicDefaultGuestMaxThreadCount(request.MaxThreadCount);
            });
            int grantCount = grantCounts.GetValueOrDefault(PrefillPlatform.Epic);

            if (grantCount > 0)
            {
                _logger.LogInformation(
                    "Default Epic guest prefill config updated: enabled={Enabled}, duration={Hours}h, maxThreads={MaxThreads}; granted to {GrantCount} eligible guest session(s)",
                    request.EnabledByDefault, request.DurationHours, request.MaxThreadCount, grantCount);
            }
            else
            {
                _logger.LogInformation(
                    "Default Epic guest prefill config updated: enabled={Enabled}, duration={Hours}h, maxThreads={MaxThreads} (existing sessions unchanged)",
                    request.EnabledByDefault, request.DurationHours, request.MaxThreadCount);
            }

            // Read under the lock: the push leaves later, when another save may already have stored newer values.
            var announced = new
            {
                enabledByDefault = _stateService.GetEpicGuestPrefillEnabledByDefault(),
                durationHours = _stateService.GetEpicGuestPrefillDurationHours(),
                epicMaxThreadCount = _stateService.GetEpicDefaultGuestMaxThreadCount()
            };
            PushOrder.Send(() => _signalR.NotifyAllAsync(SignalREvents.EpicGuestPrefillConfigChanged, announced));
        }
        finally
        {
            _guestConfigWriteLock.Release();
        }

        return Ok(new SetGuestPrefillConfigResponse
        {
            Success = true,
            EnabledByDefault = _stateService.GetEpicGuestPrefillEnabledByDefault(),
            DurationHours = _stateService.GetEpicGuestPrefillDurationHours(),
            MaxThreadCount = _stateService.GetEpicDefaultGuestMaxThreadCount()
        });
    }

    // --- Battle.net Guest Prefill Endpoints (anonymous - no account login, has a thread limit) ---

    /// <summary>
    /// Returns the Battle.net guest-prefill defaults.
    /// </summary>
    /// <remarks>
    /// Any session may read it, a guest's included, so the guest onboarding screen shows these
    /// defaults once the visitor has signed in rather than to anyone who can reach the port.
    /// </remarks>
    [HttpGet("guest/battlenet-prefill/config")]
    [ProducesResponseType(typeof(EpicGuestPrefillConfigResponse), StatusCodes.Status200OK)]
    public ActionResult<EpicGuestPrefillConfigResponse> GetBattleNetPrefillConfig()
    {
        return Ok(new EpicGuestPrefillConfigResponse
        {
            EnabledByDefault = _stateService.GetBattleNetGuestPrefillEnabledByDefault(),
            DurationHours = _stateService.GetBattleNetGuestPrefillDurationHours(),
            MaxThreadCount = _stateService.GetBattleNetDefaultGuestMaxThreadCount()
        });
    }

    /// <summary>
    /// Saves the Battle.net guest-prefill defaults.
    /// </summary>
    /// <remarks>
    /// Turning it on when it was off grants Battle.net prefill immediately to every eligible
    /// active guest session instead of waiting for their next login.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("guest/battlenet-prefill/config")]
    [ProducesResponseType(typeof(SetGuestPrefillConfigResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<SetGuestPrefillConfigResponse>> SetBattleNetPrefillConfigAsync([FromBody] BattleNetGuestPrefillConfigRequest request)
    {
        if (!GuestPrefillValidation.TryValidateDurationHours(request.DurationHours, out var durationError))
        {
            return BadRequest(ApiResponse.Invalid(durationError));
        }

        await _guestConfigWriteLock.WaitAsync();
        try
        {
            var wasEnabled = _stateService.GetBattleNetGuestPrefillEnabledByDefault();

            var turnedOn = new List<(PrefillPlatform Service, int DurationHours)>();
            if (request.EnabledByDefault && !wasEnabled)
                turnedOn.Add((PrefillPlatform.BattleNet, request.DurationHours));
            Dictionary<PrefillPlatform, int> grantCounts = await StoreGuestPrefillDefaultsAsync(turnedOn, () =>
            {
                _stateService.SetBattleNetGuestPrefillEnabledByDefault(request.EnabledByDefault);
                _stateService.SetBattleNetGuestPrefillDurationHours(request.DurationHours);
                if (request.MaxThreadCountSent)
                    _stateService.SetBattleNetDefaultGuestMaxThreadCount(request.MaxThreadCount);
            });
            int grantCount = grantCounts.GetValueOrDefault(PrefillPlatform.BattleNet);

            if (grantCount > 0)
            {
                _logger.LogInformation(
                    "Default Battle.net guest prefill config updated: enabled={Enabled}, duration={Hours}h, maxThreads={MaxThreads}; granted to {GrantCount} eligible guest session(s)",
                    request.EnabledByDefault, request.DurationHours, _stateService.GetBattleNetDefaultGuestMaxThreadCount(), grantCount);
            }
            else
            {
                _logger.LogInformation(
                    "Default Battle.net guest prefill config updated: enabled={Enabled}, duration={Hours}h, maxThreads={MaxThreads} (existing sessions unchanged)",
                    request.EnabledByDefault, request.DurationHours, _stateService.GetBattleNetDefaultGuestMaxThreadCount());
            }

            // Read under the lock: the push leaves later, when another save may already have stored newer values.
            var announced = new
            {
                enabledByDefault = _stateService.GetBattleNetGuestPrefillEnabledByDefault(),
                durationHours = _stateService.GetBattleNetGuestPrefillDurationHours(),
                battleNetMaxThreadCount = _stateService.GetBattleNetDefaultGuestMaxThreadCount()
            };
            PushOrder.Send(() => _signalR.NotifyAllAsync(SignalREvents.BattleNetGuestPrefillConfigChanged, announced));
        }
        finally
        {
            _guestConfigWriteLock.Release();
        }

        return Ok(new SetGuestPrefillConfigResponse
        {
            Success = true,
            EnabledByDefault = _stateService.GetBattleNetGuestPrefillEnabledByDefault(),
            DurationHours = _stateService.GetBattleNetGuestPrefillDurationHours(),
            MaxThreadCount = _stateService.GetBattleNetDefaultGuestMaxThreadCount()
        });
    }

    // --- Riot Guest Prefill Endpoints (anonymous - no account login, has a thread limit) ---

    /// <summary>
    /// Returns the Riot guest-prefill defaults.
    /// </summary>
    /// <remarks>
    /// Any session may read it, a guest's included, so the guest onboarding screen shows these
    /// defaults once the visitor has signed in rather than to anyone who can reach the port.
    /// </remarks>
    [HttpGet("guest/riot-prefill/config")]
    [ProducesResponseType(typeof(EpicGuestPrefillConfigResponse), StatusCodes.Status200OK)]
    public ActionResult<EpicGuestPrefillConfigResponse> GetRiotPrefillConfig()
    {
        return Ok(new EpicGuestPrefillConfigResponse
        {
            EnabledByDefault = _stateService.GetRiotGuestPrefillEnabledByDefault(),
            DurationHours = _stateService.GetRiotGuestPrefillDurationHours(),
            MaxThreadCount = _stateService.GetRiotDefaultGuestMaxThreadCount()
        });
    }

    /// <summary>
    /// Saves the Riot guest-prefill defaults.
    /// </summary>
    /// <remarks>
    /// Turning it on when it was off grants Riot prefill immediately to every eligible active
    /// guest session instead of waiting for their next login.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("guest/riot-prefill/config")]
    [ProducesResponseType(typeof(SetGuestPrefillConfigResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<SetGuestPrefillConfigResponse>> SetRiotPrefillConfigAsync([FromBody] RiotGuestPrefillConfigRequest request)
    {
        if (!GuestPrefillValidation.TryValidateDurationHours(request.DurationHours, out var durationError))
        {
            return BadRequest(ApiResponse.Invalid(durationError));
        }

        await _guestConfigWriteLock.WaitAsync();
        try
        {
            var wasEnabled = _stateService.GetRiotGuestPrefillEnabledByDefault();

            var turnedOn = new List<(PrefillPlatform Service, int DurationHours)>();
            if (request.EnabledByDefault && !wasEnabled)
                turnedOn.Add((PrefillPlatform.Riot, request.DurationHours));
            Dictionary<PrefillPlatform, int> grantCounts = await StoreGuestPrefillDefaultsAsync(turnedOn, () =>
            {
                _stateService.SetRiotGuestPrefillEnabledByDefault(request.EnabledByDefault);
                _stateService.SetRiotGuestPrefillDurationHours(request.DurationHours);
                if (request.MaxThreadCountSent)
                    _stateService.SetRiotDefaultGuestMaxThreadCount(request.MaxThreadCount);
            });
            int grantCount = grantCounts.GetValueOrDefault(PrefillPlatform.Riot);

            if (grantCount > 0)
            {
                _logger.LogInformation(
                    "Default Riot guest prefill config updated: enabled={Enabled}, duration={Hours}h, maxThreads={MaxThreads}; granted to {GrantCount} eligible guest session(s)",
                    request.EnabledByDefault, request.DurationHours, _stateService.GetRiotDefaultGuestMaxThreadCount(), grantCount);
            }
            else
            {
                _logger.LogInformation(
                    "Default Riot guest prefill config updated: enabled={Enabled}, duration={Hours}h, maxThreads={MaxThreads} (existing sessions unchanged)",
                    request.EnabledByDefault, request.DurationHours, _stateService.GetRiotDefaultGuestMaxThreadCount());
            }

            // Read under the lock: the push leaves later, when another save may already have stored newer values.
            var announced = new
            {
                enabledByDefault = _stateService.GetRiotGuestPrefillEnabledByDefault(),
                durationHours = _stateService.GetRiotGuestPrefillDurationHours(),
                riotMaxThreadCount = _stateService.GetRiotDefaultGuestMaxThreadCount()
            };
            PushOrder.Send(() => _signalR.NotifyAllAsync(SignalREvents.RiotGuestPrefillConfigChanged, announced));
        }
        finally
        {
            _guestConfigWriteLock.Release();
        }

        return Ok(new SetGuestPrefillConfigResponse
        {
            Success = true,
            EnabledByDefault = _stateService.GetRiotGuestPrefillEnabledByDefault(),
            DurationHours = _stateService.GetRiotGuestPrefillDurationHours(),
            MaxThreadCount = _stateService.GetRiotDefaultGuestMaxThreadCount()
        });
    }

    // --- Xbox Guest Prefill Endpoints (login-required - mirrors Epic, has a thread limit) ---

    /// <summary>
    /// Returns the Xbox guest-prefill defaults.
    /// </summary>
    /// <remarks>
    /// Any session may read it, a guest's included, so the guest onboarding screen shows these
    /// defaults once the visitor has signed in rather than to anyone who can reach the port.
    /// </remarks>
    [HttpGet("guest/xbox-prefill/config")]
    [ProducesResponseType(typeof(EpicGuestPrefillConfigResponse), StatusCodes.Status200OK)]
    public ActionResult<EpicGuestPrefillConfigResponse> GetXboxPrefillConfig()
    {
        return Ok(new EpicGuestPrefillConfigResponse
        {
            EnabledByDefault = _stateService.GetXboxGuestPrefillEnabledByDefault(),
            DurationHours = _stateService.GetXboxGuestPrefillDurationHours(),
            MaxThreadCount = _stateService.GetXboxDefaultGuestMaxThreadCount()
        });
    }

    /// <summary>
    /// Saves the Xbox guest-prefill defaults.
    /// </summary>
    /// <remarks>
    /// Turning it on when it was off grants Xbox prefill immediately to every eligible active
    /// guest session instead of waiting for their next login.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("guest/xbox-prefill/config")]
    [ProducesResponseType(typeof(SetGuestPrefillConfigResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<SetGuestPrefillConfigResponse>> SetXboxPrefillConfigAsync([FromBody] XboxGuestPrefillConfigRequest request)
    {
        if (!GuestPrefillValidation.TryValidateDurationHours(request.DurationHours, out var durationError))
        {
            return BadRequest(ApiResponse.Invalid(durationError));
        }

        await _guestConfigWriteLock.WaitAsync();
        try
        {
            var wasEnabled = _stateService.GetXboxGuestPrefillEnabledByDefault();

            var turnedOn = new List<(PrefillPlatform Service, int DurationHours)>();
            if (request.EnabledByDefault && !wasEnabled)
                turnedOn.Add((PrefillPlatform.Xbox, request.DurationHours));
            Dictionary<PrefillPlatform, int> grantCounts = await StoreGuestPrefillDefaultsAsync(turnedOn, () =>
            {
                _stateService.SetXboxGuestPrefillEnabledByDefault(request.EnabledByDefault);
                _stateService.SetXboxGuestPrefillDurationHours(request.DurationHours);
                _stateService.SetXboxDefaultGuestMaxThreadCount(request.MaxThreadCount);
            });
            int grantCount = grantCounts.GetValueOrDefault(PrefillPlatform.Xbox);

            if (grantCount > 0)
            {
                _logger.LogInformation(
                    "Default Xbox guest prefill config updated: enabled={Enabled}, duration={Hours}h, maxThreads={MaxThreads}; granted to {GrantCount} eligible guest session(s)",
                    request.EnabledByDefault, request.DurationHours, request.MaxThreadCount, grantCount);
            }
            else
            {
                _logger.LogInformation(
                    "Default Xbox guest prefill config updated: enabled={Enabled}, duration={Hours}h, maxThreads={MaxThreads} (existing sessions unchanged)",
                    request.EnabledByDefault, request.DurationHours, request.MaxThreadCount);
            }

            // Read under the lock: the push leaves later, when another save may already have stored newer values.
            var announced = new
            {
                enabledByDefault = _stateService.GetXboxGuestPrefillEnabledByDefault(),
                durationHours = _stateService.GetXboxGuestPrefillDurationHours(),
                xboxMaxThreadCount = _stateService.GetXboxDefaultGuestMaxThreadCount()
            };
            PushOrder.Send(() => _signalR.NotifyAllAsync(SignalREvents.XboxGuestPrefillConfigChanged, announced));
        }
        finally
        {
            _guestConfigWriteLock.Release();
        }

        return Ok(new SetGuestPrefillConfigResponse
        {
            Success = true,
            EnabledByDefault = _stateService.GetXboxGuestPrefillEnabledByDefault(),
            DurationHours = _stateService.GetXboxGuestPrefillDurationHours(),
            MaxThreadCount = _stateService.GetXboxDefaultGuestMaxThreadCount()
        });
    }

    /// <summary>
    /// Grants or revokes one guest session's prefill access for one service.
    /// </summary>
    /// <remarks>
    /// Used by the admin session list to flip an individual guest's access without waiting for
    /// their grant to expire or changing the site-wide default. Turning a service off also ends the
    /// guest's running prefill session of that service.
    ///
    /// A session excluded by <see cref="MainAdminVisibility"/> answers as one that does not exist,
    /// the same way the session list and every other by-id session route answer it.
    /// </remarks>
    /// <param name="service">"steam" (default) | "epic" | "battlenet" | "riot" | "xbox".</param>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("guest/prefill/toggle/{sessionId:guid}")]
    [HandlerChecksCaller]
    [ProducesResponseType(typeof(GuestPrefillToggleResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<GuestPrefillToggleResponse>> ToggleGuestPrefillAsync(Guid sessionId, [FromBody] GuestPrefillToggleRequest request, [FromQuery] string service = "steam")
    {
        if (!await _sessionService.CallerMaySeeSessionAsync(HttpContext.GetUserSession(), sessionId))
        {
            return NotFound(ApiResponse.NotFound("Session"));
        }

        var normalizedService = service.Trim().ToLowerInvariant();
        PrefillPlatform platform = normalizedService.ToPrefillPlatform() ?? PrefillPlatform.Steam;

        // The default-grant saves announce grants under this lock too, so a toggle and a config save
        // announce in the order they stored.
        DateTime? prefillExpiresAt;
        UserSession? updatedSession;
        await _guestConfigWriteLock.WaitAsync();
        try
        {
            if (platform == PrefillPlatform.Epic)
            {
                if (request.Enabled)
                    await _sessionService.GrantEpicPrefillAccessAsync(sessionId, _stateService.GetEpicGuestPrefillDurationHours());
                else
                    await _sessionService.RevokeEpicPrefillAccessAsync(sessionId);
            }
            else if (platform == PrefillPlatform.BattleNet)
            {
                // Battle.net is anonymous; this grant only gates feature access (not an account login)
                if (request.Enabled)
                    await _sessionService.GrantBattleNetPrefillAccessAsync(sessionId, _stateService.GetBattleNetGuestPrefillDurationHours());
                else
                    await _sessionService.RevokeBattleNetPrefillAccessAsync(sessionId);
            }
            else if (platform == PrefillPlatform.Riot)
            {
                // Riot is anonymous; this grant only gates feature access (not an account login)
                if (request.Enabled)
                    await _sessionService.GrantRiotPrefillAccessAsync(sessionId, _stateService.GetRiotGuestPrefillDurationHours());
                else
                    await _sessionService.RevokeRiotPrefillAccessAsync(sessionId);
            }
            else if (platform == PrefillPlatform.Xbox)
            {
                // Xbox is login-required (Microsoft device-code); this grant gates feature access
                if (request.Enabled)
                    await _sessionService.GrantXboxPrefillAccessAsync(sessionId, _stateService.GetXboxGuestPrefillDurationHours());
                else
                    await _sessionService.RevokeXboxPrefillAccessAsync(sessionId);
            }
            else
            {
                // Default to steam for backward compatibility
                if (request.Enabled)
                    await _sessionService.GrantSteamPrefillAccessAsync(sessionId, _sessionService.GetGuestPrefillDurationHours());
                else
                    await _sessionService.RevokeSteamPrefillAccessAsync(sessionId);
            }

            updatedSession = await _sessionService.GetSessionByIdAsync(sessionId);

            if (platform == PrefillPlatform.Epic)
            {
                prefillExpiresAt = updatedSession?.EpicPrefillExpiresAtUtc != null
                    ? DateTime.SpecifyKind(updatedSession.EpicPrefillExpiresAtUtc.Value, DateTimeKind.Utc)
                    : (DateTime?)null;
            }
            else if (platform == PrefillPlatform.BattleNet)
            {
                prefillExpiresAt = updatedSession?.BattleNetPrefillExpiresAtUtc != null
                    ? DateTime.SpecifyKind(updatedSession.BattleNetPrefillExpiresAtUtc.Value, DateTimeKind.Utc)
                    : (DateTime?)null;
            }
            else if (platform == PrefillPlatform.Riot)
            {
                prefillExpiresAt = updatedSession?.RiotPrefillExpiresAtUtc != null
                    ? DateTime.SpecifyKind(updatedSession.RiotPrefillExpiresAtUtc.Value, DateTimeKind.Utc)
                    : (DateTime?)null;
            }
            else if (platform == PrefillPlatform.Xbox)
            {
                prefillExpiresAt = updatedSession?.XboxPrefillExpiresAtUtc != null
                    ? DateTime.SpecifyKind(updatedSession.XboxPrefillExpiresAtUtc.Value, DateTimeKind.Utc)
                    : (DateTime?)null;
            }
            else
            {
                prefillExpiresAt = updatedSession?.SteamPrefillExpiresAtUtc != null
                    ? DateTime.SpecifyKind(updatedSession.SteamPrefillExpiresAtUtc.Value, DateTimeKind.Utc)
                    : (DateTime?)null;
            }

            var announced = new
            {
                sessionId = sessionId.ToString(),
                service = normalizedService,
                enabled = request.Enabled,
                prefillExpiresAt
            };
            SessionAudience audience = await _sessionService.GetAudienceAsync(sessionId);
            PushOrder.Send(() => _signalR.NotifySessionAsync(SignalREvents.GuestPrefillPermissionChanged, announced, audience));
        }
        finally
        {
            _guestConfigWriteLock.Release();
        }

        // Extending the right moves the end of a prefill that already runs.
        if (request.Enabled && PrefillDaemonServiceBase.ResolveDaemon(HttpContext.RequestServices, platform) is { } daemon)
            await daemon.MoveGuestEndAsync(sessionId);

        // A start still under way ends itself: the prefill hub reads the stored access again once its container is up.
        if (!request.Enabled && updatedSession?.SessionType == SessionType.Guest
            && await StopGuestPrefillsAsync(sessionId, platform) is > 0 and int unfinished)
        {
            ErrorResponse error = ApiResponse.Error("Prefill access is off, but the running prefill could not be stopped.",
                $"{unfinished} sessions still require cleanup.");
            error.StatusCode = StatusCodes.Status503ServiceUnavailable;
            error.StageKey = "errors.prefill.accessOffCleanupIncomplete";
            return StatusCode(StatusCodes.Status503ServiceUnavailable, error);
        }

        return Ok(new GuestPrefillToggleResponse
        {
            Success = true,
            SessionId = sessionId.ToString(),
            Service = normalizedService,
            Enabled = request.Enabled,
            PrefillExpiresAt = prefillExpiresAt
        });
    }

    /// <summary>
    /// Finds the account a username names. The column is citext, so the comparison is
    /// case-insensitive at the database and "Admin" and "admin" are the same person - which is the
    /// same rule the unique index enforces (AppDbContext.cs:213-217).
    /// </summary>
    private async Task<UserAccount?> FindAccountAsync(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return null;
        }

        var trimmed = username.Trim();
        await using var context = await _dbContextFactory.CreateDbContextAsync();
        return await context.UserAccounts.FirstOrDefaultAsync(a => a.Username == trimmed);
    }

    /// <summary>
    /// Verifies a password, spending the same work whether or not the username named a local credential.
    /// </summary>
    /// <remarks>
    /// An unknown username that returned without hashing would answer in a few milliseconds where a
    /// known one takes a few hundred, which tells a caller which usernames exist no matter how
    /// carefully the two are given the same message. Verifying against a hash nobody holds is what
    /// closes that, and it is the same move ApiKeyService.ValidateApiKey:107-112 makes for a key of
    /// the wrong length.
    ///
    /// The stand-in hash is produced by the injected hasher so it carries the configured iteration
    /// count: the count is read out of the hash itself, so a cheaper one would be a cheaper compare
    /// and would leak the same thing. Two requests arriving before it exists each build one and one
    /// wins, which costs a hash rather than a fault.
    /// </remarks>
    private PasswordVerificationResult VerifyPassword(UserAccount? account, string password)
    {
        if (account != null && !string.IsNullOrEmpty(account.PasswordHash))
        {
            return _passwordHasher.VerifyHashedPassword(account, account.PasswordHash, password);
        }

        _absentAccountHash ??= _passwordHasher.HashPassword(new UserAccount(), Guid.NewGuid().ToString());
        _passwordHasher.VerifyHashedPassword(new UserAccount(), _absentAccountHash, password);
        return PasswordVerificationResult.Failed;
    }

    /// <summary>
    /// Records the sign-in on the account row: the time it happened, and a replacement hash when the
    /// stored one was written at a lower iteration count than the application now configures.
    /// </summary>
    /// <remarks>
    /// One <c>SaveChangesAsync</c> covers both, so an installation whose hasher was stepped up cannot
    /// end up with a rewritten hash and no record of the sign-in, or the reverse. The rehash is the
    /// only moment the raw password is in hand, which is why it happens here rather than on a sweep.
    ///
    /// The read and the save run under the lock an account edit and a person's own password change hold, so
    /// neither can replace the stored hash between them. A hash that is no longer <paramref name="checkedHash"/> was replaced since the
    /// password was verified: nothing is written over it, and the sign-in goes on only when the password
    /// verifies against it too, as it does after another sign-in rewrote the same password. Returns false
    /// when the account is disabled or the password does not verify against the replacement hash.
    /// </remarks>
    private async Task<bool> StampSignInAsync(Guid accountId, string checkedHash, string password, bool rewriteHash)
    {
        await AccountsController._accountWriteLock.WaitAsync();
        try
        {
            await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync();
            UserAccount? account = await context.UserAccounts.FirstOrDefaultAsync(a => a.Id == accountId);
            if (account == null)
            {
                // The account was deleted between the sign-in and this write. The session it just minted is
                // rejected on its next request by SessionService.ValidateSessionAsync, so there is nothing
                // to stamp and nothing left to sign in as.
                return true;
            }

            if (account.IsDisabled)
            {
                return false;
            }

            bool replaced = !string.Equals(account.PasswordHash, checkedHash, StringComparison.Ordinal);
            if (replaced && VerifyPassword(account, password) == PasswordVerificationResult.Failed)
            {
                return false;
            }

            account.LastLoginAtUtc = DateTime.UtcNow;
            if (rewriteHash && !replaced)
            {
                account.PasswordHash = _passwordHasher.HashPassword(account, password);
            }

            await context.SaveChangesAsync();
            return true;
        }
        finally
        {
            AccountsController._accountWriteLock.Release();
        }
    }

    /// <summary>
    /// Stores guest prefill defaults and gives the signed-in guests every service in <paramref name="turnedOn"/>.
    /// The rights are written first and committed after the defaults are stored: a failure before that refuses the
    /// request with neither, so saving again still counts as turning the service on, and a guest who has the right
    /// already is passed over. A failure after it no longer refuses the request, because the defaults are in force; the
    /// second grant then gives the right to the guests still without it. The guests' pages hear of a right only once it
    /// is surely stored. Returns the number of guests granted per service.
    /// </summary>
    private async Task<Dictionary<PrefillPlatform, int>> StoreGuestPrefillDefaultsAsync(
        List<(PrefillPlatform Service, int DurationHours)> turnedOn,
        Action store)
    {
        var grantCounts = new Dictionary<PrefillPlatform, int>();
        if (turnedOn.Count == 0)
        {
            StoreInOneWrite();
            return grantCounts;
        }

        var granted = new HashSet<(PrefillPlatform Service, GuestPrefillGrantResult Guest)>();
        bool stored = false;
        bool committed = false;
        try
        {
            await _sessionService.GrantDefaultPrefillToEligibleGuestSessionsAsync(turnedOn, granted, () =>
            {
                StoreInOneWrite();
                stored = true;
            });
            committed = true;
        }
        catch (Exception ex) when (stored)
        {
            _logger.LogError(ex, "The guest prefill defaults are stored, but the database did not confirm the guests' rights; they are granted again");
        }

        // A guest who signed in after the first grant and before the store got the old default.
        foreach ((PrefillPlatform service, int durationHours) in turnedOn)
        {
            var late = new HashSet<(PrefillPlatform Service, GuestPrefillGrantResult Guest)>();
            HashSet<Guid> lateLoaded = [];
            bool lateCommitted = false;
            try
            {
                lateLoaded = await _sessionService.GrantDefaultPrefillToEligibleGuestSessionsAsync([(service, durationHours)], late);
                lateCommitted = true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "The {Service} guest prefill default is stored, but not every signed-in guest could be granted it", service);
            }

            // Once this grant is through, every guest of the first one holds the right, also when its commit was lost,
            // as long as the second load still saw that guest. A guest in both was granted again, so only the later end counts.
            IEnumerable<GuestPrefillGrantResult> first = committed
                ? GuestsOf(service, granted)
                : lateCommitted
                    ? GuestsOf(service, granted).Where((GuestPrefillGrantResult guest) => lateLoaded.Contains(guest.SessionId))
                    : [];
            IEnumerable<GuestPrefillGrantResult> second = lateCommitted ? GuestsOf(service, late) : [];
            await AnnounceGrantsAsync(service, [.. second.UnionBy(first, (GuestPrefillGrantResult guest) => guest.SessionId)]);
        }

        return grantCounts;

        void StoreInOneWrite() => _stateService.UpdateState((AppState _) => store());

        static IEnumerable<GuestPrefillGrantResult> GuestsOf(
            PrefillPlatform service, HashSet<(PrefillPlatform Service, GuestPrefillGrantResult Guest)> grants)
            => grants.Where(grant => grant.Service == service).Select(grant => grant.Guest);

        async Task AnnounceGrantsAsync(PrefillPlatform service, IReadOnlyList<GuestPrefillGrantResult> guests)
        {
            // The browser's names for the services are the enum names in lower case; ToService() gives the log names.
            EmitDefaultPrefillGrants(guests, service.ToString().ToLowerInvariant());
            grantCounts[service] = grantCounts.GetValueOrDefault(service) + guests.Count;
            foreach (GuestPrefillGrantResult guest in guests)
            {
                if (PrefillDaemonServiceBase.ResolveDaemon(HttpContext.RequestServices, service) is { } daemon)
                    await daemon.MoveGuestEndAsync(guest.SessionId);
            }
        }
    }

    /// <summary>
    /// Ends the prefills a guest runs on one service after the right for it ended. Returns how many could not be
    /// ended.
    /// </summary>
    private async Task<int> StopGuestPrefillsAsync(Guid sessionId, PrefillPlatform platform)
    {
        if (PrefillDaemonServiceBase.ResolveDaemon(HttpContext.RequestServices, platform) is not { } daemon)
            return 0;

        Task[] stops = daemon.GetAllSessions(includeTerminating: true)
            .Where((DaemonSession prefill) => prefill.UserId == sessionId && PrefillSessionService.IsTerminatableByAdmin(prefill))
            .Select((DaemonSession prefill) => daemon.TerminateSessionAsync(prefill.Id, "Guest prefill access turned off", force: true,
                HttpContext.GetUserSession()?.Id.ToString(), reasonKey: PrefillDaemonServiceBase.AccessEndedReasonKey))
            .ToArray();
        try { await Task.WhenAll(stops); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Prefill cleanup for session {SessionId} is incomplete; unfinished stages remain available for retry", sessionId);
        }
        return stops.Count((Task stop) => !stop.IsCompletedSuccessfully);
    }

    private void EmitDefaultPrefillGrants(
        IReadOnlyList<GuestPrefillGrantResult> grants,
        string service)
    {
        foreach (var grant in grants)
        {
            PushOrder.Send(() => _signalR.NotifySessionAsync(SignalREvents.GuestPrefillPermissionChanged, new
            {
                sessionId = grant.SessionId.ToString(),
                service,
                enabled = true,
                prefillExpiresAt = DateTime.SpecifyKind(grant.PrefillExpiresAtUtc, DateTimeKind.Utc)
            }, new SessionAudience(grant.SessionId, MainAdminOnly: false, OwnGroup: true)));
        }
    }

    private ObjectResult InvalidCredentialsRefused()
        => StatusCode(
            StatusCodes.Status401Unauthorized,
            new CredentialRefusalResponse
            {
                StageKey = CredentialRefusalResponse.InvalidCredentials,
                Error = "Invalid API key, username or password"
            });
}

