// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Filters;
using LancacheManager.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Core.Services.Xbox;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;


namespace LancacheManager.Controllers;

/// <summary>
/// RESTful controller for API key management
/// Handles API key retrieval, regeneration, and validation
/// </summary>
[ApiController]
[Route("api/api-keys")]
[Authorize(Policy = "AccountHolder")]
public class ApiKeysController : ControllerBase
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ApiKeyService _apiKeyService;
    private readonly SteamKit2Service _steamKit2Service;
    private readonly XboxCatalogMappingService _xboxCatalogMappingService;
    private readonly EpicMappingService _epicMappingService;
    private readonly SteamAuthStorageService _steamAuthStorage;
    private readonly XboxAuthStorageService _xboxAuthStorage;
    private readonly EpicAuthStorageService _epicAuthStorage;
    private readonly StateService _stateService;
    private readonly SessionService _sessionService;
    private readonly IdentityAuditService _identityAuditService;
    private readonly IConfiguration _configuration;
    private readonly AuthenticationHelper _authenticationHelper;
    private readonly ILogger<ApiKeysController> _logger;
    private readonly AccessService? _accessService;

    public ApiKeysController(
        IDbContextFactory<AppDbContext> dbContextFactory,
        ApiKeyService apiKeyService,
        SteamKit2Service steamKit2Service,
        XboxCatalogMappingService xboxCatalogMappingService,
        EpicMappingService epicMappingService,
        SteamAuthStorageService steamAuthStorage,
        XboxAuthStorageService xboxAuthStorage,
        EpicAuthStorageService epicAuthStorage,
        StateService stateService,
        SessionService sessionService,
        IdentityAuditService identityAuditService,
        IConfiguration configuration,
        AuthenticationHelper authenticationHelper,
        ILogger<ApiKeysController> logger,
        AccessService? accessService = null)
    {
        _dbContextFactory = dbContextFactory;
        _apiKeyService = apiKeyService;
        _steamKit2Service = steamKit2Service;
        _xboxCatalogMappingService = xboxCatalogMappingService;
        _epicMappingService = epicMappingService;
        _steamAuthStorage = steamAuthStorage;
        _xboxAuthStorage = xboxAuthStorage;
        _epicAuthStorage = epicAuthStorage;
        _stateService = stateService;
        _sessionService = sessionService;
        _identityAuditService = identityAuditService;
        _configuration = configuration;
        _authenticationHelper = authenticationHelper;
        _logger = logger;
        _accessService = accessService;
    }

    /// <summary>
    /// Reports whether the request's API key is a valid admin key.
    /// </summary>
    /// <remarks>
    /// Does not echo the key itself back. Has no UI caller today; it exists as a standalone check
    /// an API key holder can run before trying the key against another endpoint.
    /// </remarks>
    [HttpGet("status")]
    [ProducesResponseType(typeof(ApiKeyStatusResponse), StatusCodes.Status200OK)]
    public ActionResult<ApiKeyStatusResponse> GetStatus()
    {
        var apiKey = Request.Headers["X-Api-Key"].FirstOrDefault();

        if (string.IsNullOrEmpty(apiKey))
        {
            return Ok(new ApiKeyStatusResponse
            {
                HasApiKey = false
            });
        }

        var isValid = _apiKeyService.ValidateApiKey(apiKey);

        return Ok(new ApiKeyStatusResponse
        {
            HasApiKey = isValid
        });
    }

    /// <summary>
    /// Regenerates the admin API key.
    /// </summary>
    /// <remarks>
    /// This logs out all Steam sessions and revokes all device registrations. When authentication
    /// is disabled, the current API key is still required so an open authorization policy cannot
    /// rotate the credential that protects database recovery.
    ///
    /// It also ends every signed-in session, the caller's own included, because each of them was
    /// opened against the key that has just stopped being valid; when that fails, the answer says the
    /// sessions were kept. The new key travels in the response
    /// so the caller can read it on the way out.
    ///
    /// With authentication on, the account that owns the installation is the only one that may ask
    /// for it. Rotating signs every other person out and hands the new credential to whoever asked,
    /// so an ordinary administrator holding it could lock the rest of them out. The check reads the
    /// caller's stored account row, because the claim on the cookie says "admin" for every
    /// administrator and a check that read it would admit all of them.
    ///
    /// With authentication on it is also how the owner takes the installation back: every other
    /// account is deleted along with the sessions, and the owning account keeps its username and
    /// password so it signs back in with those and the new key.
    ///
    /// Steam, Xbox, and Epic sign-ins are cleared with the key, including the stored Steam Web API
    /// key. The owner signs those platforms back in after they sign back into the app.
    /// </remarks>
    [HttpPost("regenerate")]
    [HandlerChecksCaller]
    [EnableRateLimiting("auth")]
    [ProducesResponseType(typeof(ApiKeyRegenerateResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> RegenerateApiKeyAsync()
    {
        var authenticationEnabled = _accessService is not null
            ? _accessService.IsAuthenticationEnabled()
            : SignInEnvironment.ReadMode(_configuration) is { } environmentMode
                ? environmentMode != AccountMode.Unauthenticated
                : _configuration.GetValue<bool>("Security:EnableAuthentication", true);
        if (!authenticationEnabled)
        {
            var apiKeyResult = _authenticationHelper.ValidateApiKey(HttpContext);
            if (!apiKeyResult.IsAuthenticated)
            {
                return KeyRefused(apiKeyResult);
            }
        }
        else
        {
            // A guest never reaches here, and neither does a caller holding only the key: with
            // authentication on the header stands in for a session on the API reference alone
            // (the X-Api-Key branch of SessionAuthenticationHandler.HandleAuthenticateAsync). What is left is an account holder, and only
            // one account row answers true.
            var callerSession = HttpContext.GetUserSession();
            var ownsInstallation = false;
            if (callerSession?.AccountId is { } callerAccountId)
            {
                await using var accounts = await _dbContextFactory.CreateDbContextAsync();
                ownsInstallation = await MainAdminVisibility.OwnsInstallationAsync(accounts, callerAccountId);
            }

            if (!ownsInstallation)
            {
                return StatusCode(
                    StatusCodes.Status403Forbidden,
                    ApiResponse.Error("Only the account that owns this installation can rotate the API key."));
            }
        }

        bool steamWasAuthenticated = false;
        bool hadSteamWebApiKey = false;
        try
        {
            steamWasAuthenticated = _stateService.GetSteamAuthMode() == SteamAuthMode.Authenticated;
            hadSteamWebApiKey = !string.IsNullOrWhiteSpace(_steamAuthStorage.GetAuthData().SteamApiKey);
        }
        catch (Exception ex) when (ex is ServiceUnavailableException or IOException)
        {
            // Only the log line at the end names these two, so a saved Steam login that cannot be read must not keep the old key.
            _logger.LogWarning(ex, "The saved Steam login could not be read during API key rotation");
        }
        var hadXbox = _xboxAuthStorage.HasSavedCredentials();
        var hadEpic = _epicAuthStorage.HasSavedCredentials();

        // Saved before anything is signed out or wiped, so a key that cannot be saved leaves every login as it was.
        // A caller who showed the key alone may replace only that key: of two changes at once with one key, the
        // second is refused as with any wrong key.
        AccountClaimWindow claimWindow = HttpContext.RequestServices.GetRequiredService<AccountClaimWindow>();
        (string oldKey, string newKey)? change = authenticationEnabled
            ? _apiKeyService.RegenerateApiKey()
            : _apiKeyService.RegenerateApiKey(AuthenticationHelper.ExtractApiKey(HttpContext)!);
        if (change is null)
        {
            return KeyRefused(_authenticationHelper.ValidateApiKey(HttpContext));
        }

        string newKey = change.Value.newKey;
        // Opened with the old key, so it would let that key set the owner's password.
        claimWindow.CloseRecovery();
        _apiKeyService.DisplayApiKey(revealKey: true);

        var loginsKept = false;
        // Stop process work before taking the three admission gates in their fixed order.
        // A process that could not sign out may still hold its login, so the answer names the logins as kept.
        try { await _steamKit2Service.ClearAllSteamAuthAsync(); }
        catch (Exception ex) { loginsKept = true; _logger.LogWarning(ex, "Steam process logout failed during API key rotation"); }
        try { await _epicMappingService.LogoutAsync(); }
        catch (Exception ex) { loginsKept = true; _logger.LogWarning(ex, "Epic process logout failed during API key rotation"); }
        try { await _xboxCatalogMappingService.LogoutAsync(); }
        catch (Exception ex) { loginsKept = true; _logger.LogWarning(ex, "Xbox process logout failed during API key rotation"); }

        ApiKeyRegenerateResponse response;
        UserSession? session;
        int endedSessions;
        var sessionsKept = false;
        // The three release leases hold the login gates until every session opened against the old key
        // is gone. They end before the saved-login clear below, which waits on the same gates.
        await using (var steamRelease = await _steamAuthStorage.BeginIntegrationReleaseAsync())
        await using (var epicRelease = await _epicAuthStorage.BeginIntegrationReleaseAsync())
        await using (var xboxRelease = await _xboxAuthStorage.BeginIntegrationReleaseAsync())
        {
            // The key is already changed, so a wipe that fails must not keep the new key from the caller.
            try { _steamAuthStorage.CompleteIntegrationRelease(steamRelease); }
            catch (Exception ex) { loginsKept = true; _logger.LogError(ex, "Steam saved login was not cleared during API key rotation"); }
            try { _epicAuthStorage.CompleteIntegrationRelease(epicRelease); }
            catch (Exception ex) { loginsKept = true; _logger.LogError(ex, "Epic saved login was not cleared during API key rotation"); }
            try { _xboxAuthStorage.CompleteIntegrationRelease(xboxRelease); }
            catch (Exception ex) { loginsKept = true; _logger.LogError(ex, "Xbox saved login was not cleared during API key rotation"); }

            // Built before anything is revoked. The caller signs in with the key, so the session making
            // this request is one of the ones about to end, and a rotation that only confirms itself
            // leaves that admin outside the screen that was going to show them the key they now need.
            response = new ApiKeyRegenerateResponse
            {
                Success = true,
                Message = "API key regenerated successfully.",
                ApiKey = newKey,
                Warning = "Every signed-in session was ended. Sign in again with this key."
            };

            // Read while the rows still exist. An X-Api-Key caller and a caller running with
            // authentication disabled both run as a shared session that belongs to no account, so the
            // account half of the actor is null for them.
            session = HttpContext.GetUserSession();
            await _identityAuditService.RecordAsync(
                IdentityAuditEvent.ApiKeyRotated,
                session?.AccountId,
                session?.Id,
                targetAccountId: null);

            // Guests included: every one of these sessions was opened against the key that has just
            // stopped being valid. Only the session rows go, so every account can sign in again with the
            // new key.
            try { endedSessions = await _sessionService.ClearAllSessionsAsync(HttpContext.RequestServices); }
            catch (Exception ex)
            {
                sessionsKept = true;
                endedSessions = 0;
                _logger.LogError(ex, "Signed-in sessions were not all ended during API key rotation");
            }

            // Kept when the clear failed, so the next start clears what this rotation could not.
            if (!sessionsKept)
            {
                try { _apiKeyService.MarkOldSessionsCleared(newKey); }
                catch (Exception ex) { _logger.LogWarning(ex, "The record of sessions to clear was not removed after API key rotation"); }
            }
        }

        // The leases cleared the logins in use. The copies every account keeps for its next sign-in go here, also with
        // sign-in off, where a copy can be left from before; the clear waits on the gates the leases held.
        try { await AccessService.ClearGameLoginsAsync(HttpContext.RequestServices, accountIds: null, CancellationToken.None); }
        catch (Exception ex) { loginsKept = true; _logger.LogError(ex, "Not every saved copy of a game login was cleared during API key rotation"); }
        if (loginsKept)
        {
            response.StageKey = "management.auth.rotatedModal.loginsKept";
            response.Message = "API key regenerated, but the saved Steam, Epic or Xbox logins could not all be cleared. Sign out of them on the Management page, or regenerate the key again.";
        }

        // The sessions are ended (or reported kept above), so these rows take nothing the key still
        // guards. Only the branch above that identified the caller as the owning account does this: on the other branch the
        // caller has presented nothing but the key and is nobody in particular, and deleting other
        // people's accounts is a wider power than rotating a credential.
        var removedAccounts = 0;
        if (authenticationEnabled)
        {
            // The key has already changed and the sessions were ended or reported kept, so a failure here
            // must not keep the new key from the caller. The answer tells the caller the accounts were kept;
            // they can be deleted on the Users page or removed by the next rotation.
            try
            {
                await using AppDbContext accounts = await _dbContextFactory.CreateDbContextAsync();
                List<UserAccount> otherAccounts;
                HashSet<Guid> removedIds;
                // A conflict means another request changed or deleted an account between this attempt's load and
                // its save. Three attempts clear the case seen, one other request deleting an account, with room
                // for a second.
                const int maxAttempts = 3;
                for (int attempt = 1; ; attempt++)
                {
                    // A failed attempt leaves its deletes tracked. Sent again, they would delete an account that
                    // is already gone and fail the same way.
                    accounts.ChangeTracker.Clear();
                    // Accounts an environment variable allows stay: deleting them would only let their next
                    // sign-in create them again.
                    otherAccounts = (await accounts.UserAccounts.Where(a => !a.IsMainAdmin).ToListAsync())
                        .Where(account => _accessService?.IsAllowedByEnvironment(account.Id) != true)
                        .ToList();
                    // The release above cleared only the active logins. Each removed account's saved game logins
                    // go before its row, as the account reset does, so a clear that fails deletes no account.
                    removedIds = otherAccounts.Select(account => account.Id).ToHashSet();
                    await AccessService.ClearGameLoginsAsync(HttpContext.RequestServices, removedIds, CancellationToken.None);
                    accounts.UserAccounts.RemoveRange(otherAccounts);
                    DateTime now = DateTime.UtcNow;
                    accounts.IdentityAuditEntries.AddRange(otherAccounts.Select(account => new IdentityAuditEntry
                    {
                        Event = IdentityAuditEvent.AccountDeleted,
                        PerformedByAccountId = session?.AccountId,
                        PerformedBySessionId = session?.Id,
                        TargetAccountId = account.Id,
                        PerformedAtUtc = now
                    }));
                    accounts.DeletedAccounts.AddRange(otherAccounts.Select(account => new DeletedAccount
                    {
                        AccountId = account.Id
                    }));
                    try
                    {
                        await accounts.SaveChangesAsync();
                        break;
                    }
                    catch (DbUpdateConcurrencyException) when (attempt < maxAttempts)
                    {
                        // The save rolled back whole, so the next attempt loads the accounts that remain.
                    }
                }
                removedAccounts = otherAccounts.Count;
                try
                {
                    // After the delete is saved, so a failed save leaves every account its sign-in links.
                    if (_accessService is not null)
                    {
                        await _accessService.ForgetDeletedAccountsAsync(removedIds);
                    }

                    // A sign-in that read its account before the delete can have saved a session after the clear above.
                    foreach (Guid removedId in removedIds)
                    {
                        await _sessionService.RevokeAccountSessionsAsync(removedId, HttpContext.RequestServices);
                    }
                }
                finally
                {
                    // A request let in before its session ended could still store a game login after the clear
                    // above. The accounts are gone, so a clear that fails here must not skip their audit rows.
                    try
                    {
                        await AccessService.ClearGameLoginsAsync(HttpContext.RequestServices, removedIds, accountsGone: true, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Game logins were not all cleared after the other accounts were removed during API key rotation");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not finish removing the other accounts during API key rotation");
                // Set only once the delete is saved: a later failure leaves no account behind. Logins
                // already kept above stay named, or the dialog would read as if they were cleared.
                if (removedAccounts == 0 && loginsKept)
                {
                    response.StageKey = "management.auth.rotatedModal.loginsAndAccountsKept";
                    response.Message = "API key regenerated, but the saved Steam, Epic or Xbox logins could not all be cleared and the other user accounts may not have been removed and may still be able to sign in. Sign out of the logins on the Management page, check the Users page and delete any that remain, or regenerate the key again.";
                }
                else if (removedAccounts == 0)
                {
                    response.StageKey = "management.auth.rotatedModal.accountsKept";
                    response.Message = "API key regenerated, but the other user accounts may not have been removed and may still be able to sign in. Their saved Steam, Epic and Xbox logins may already be gone. Check the Users page and delete any that remain, or regenerate the key again.";
                }
            }
        }

        // The modal shows one notice, and regenerating again also repeats the login and account steps, so
        // sessions that stay signed in with the old key's access are the notice that wins.
        if (sessionsKept)
        {
            response.StageKey = "management.auth.rotatedModal.sessionsKept";
            response.Message = "API key regenerated, but the signed-in sessions could not all be ended, so people who signed in before the change can stay signed in. Regenerate the key again.";
            response.Warning = "Not every signed-in session was ended.";
        }

        _logger.LogWarning(
            "API key regenerated | Sessions ended: {EndedSessions} | Accounts removed: {RemovedAccounts} | Steam PICS: {SteamLogout} | Steam Web API Key: {WebApiKey} | Xbox: {Xbox} | Epic: {Epic}",
            endedSessions,
            removedAccounts,
            steamWasAuthenticated ? "Logged out" : "Cleared",
            hadSteamWebApiKey ? "Removed" : "None",
            hadXbox ? "Cleared" : "None",
            hadEpic ? "Cleared" : "None");

        return Ok(response);
    }

    // Every refusal of the helper has its text.
    private ObjectResult KeyRefused(AuthenticationHelper.AuthResult result)
        => StatusCode(result.StatusCode, ApiResponse.Error(result.ErrorMessage!));
}
