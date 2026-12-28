// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AccessController : ControllerBase
{
    private readonly AccessService _accessService;
    private readonly ApiKeyService _apiKeyService;
    private readonly AccountClaimWindow _claimWindow;
    private readonly OidcChallengeStore _challenges;
    private readonly SessionService? _sessionService;
    private readonly IOptionsMonitorCache<OpenIdConnectOptions> _oidcOptions;
    private readonly IOptionsMonitorCache<OAuthOptions> _oauthOptions;
    private readonly ILogger<AccessController> _logger;

    public AccessController(
        AccessService accessService,
        ApiKeyService apiKeyService,
        AccountClaimWindow claimWindow,
        OidcChallengeStore challenges,
        IOptionsMonitorCache<OpenIdConnectOptions> oidcOptions,
        IOptionsMonitorCache<OAuthOptions> oauthOptions,
        SessionService? sessionService = null,
        ILogger<AccessController>? logger = null)
    {
        _accessService = accessService;
        _apiKeyService = apiKeyService;
        _claimWindow = claimWindow;
        _challenges = challenges;
        _sessionService = sessionService;
        _oidcOptions = oidcOptions;
        _oauthOptions = oauthOptions;
        _logger = logger ?? NullLogger<AccessController>.Instance;
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("setup")]
    [ProducesResponseType(typeof(AccessSetupResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AccessSetupResponse>> SetUpAsync([FromBody] AccessSetupRequest request)
    {
        if (!_apiKeyService.ValidateApiKey(request.ApiKey))
        {
            return Unauthorized(ApiResponse.Error("A valid API key is required"));
        }
        using IDisposable setupLease = await ExternalSignInService.EnterSetupAsync();
        if (await ClaimWindowRefusalAsync() is { } refused)
        {
            return refused;
        }

        bool signInWasOff = !_accessService.IsAuthenticationEnabled();
        var session = HttpContext.GetUserSession();
        var recovery = request.Recovery
            && _accessService.AllowsKeyRecovery()
            && _claimWindow.IsRecoveryOpen;
        // With sign-in already off every browser holds full admin, so the main-admin check guards nothing
        // for the switch to unauthenticated access, and an account left from an earlier mode with no main
        // admin would otherwise block the wipe for good. The confirm with the count still gates the delete.
        var wipeWithSignInOff = request.Mode == AccountMode.Unauthenticated && !_accessService.IsAuthenticationEnabled();
        // The session was read before the body arrived, and the owner can have ended it since.
        if (!recovery
            && !wipeWithSignInOff
            && await _accessService.RequiresMainAdminAsync()
            && (!await _accessService.IsMainAdminAsync(session)
                || (_sessionService is not null && await _sessionService.GetLiveSessionAsync(session!.Id) is null)))
        {
            return StatusCode(StatusCodes.Status403Forbidden, ApiResponse.Error("The main administrator must authorize this change"));
        }

        if (request.Mode is AccountMode.Password or AccountMode.ApiKeyPassword
            && !await _accessService.CanUsePasswordAsync())
        {
            return Conflict(ApiResponse.Error("Set local credentials for the main administrator before selecting password sign-in"));
        }

        // Unauthenticated access keeps no accounts, so the switch deletes them first, once the person has
        // confirmed it. Done before the mode is saved: a delete that fails leaves sign-in on, and a
        // request the save would refuse deletes nothing. A save that fails after the delete leaves sign-in
        // on with no account, the first-admin state; the same Confirm finishes the switch, since with no
        // account left it skips the confirm and the delete.
        var sessionsKept = false;
        if (request.Mode == AccountMode.Unauthenticated)
        {
            _accessService.ValidateSetupRequest(request);
            // An account an environment login allows is deleted with the rest: with sign-in off nobody can
            // sign in to it, and that login's next sign-in creates it again once sign-in is back on.
            var accountIds = await _accessService.AccountIdsAsync();
            // The confirm names the count it showed. A request with no count, or with a different count
            // than the table holds now, asks again with the current number. An account created after this
            // read is deleted too, by the deletes below: unauthenticated access keeps no accounts.
            if (accountIds.Count > 0 && request.ConfirmedAccountCount != accountIds.Count)
            {
                return Conflict(new AccountRefusalResponse
                {
                    StageKey = AccountRefusalResponse.WipeConfirmRequired,
                    Error = $"Turning sign-in off deletes all {accountIds.Count} accounts. Confirm to continue",
                    Context = new Dictionary<string, object?> { ["count"] = accountIds.Count }
                });
            }
            if (accountIds.Count > 0)
            {
                // Deleted accounts cannot be put back, so a key replaced since the check above is seen here.
                if (!_apiKeyService.ValidateApiKey(request.ApiKey))
                {
                    return Unauthorized(ApiResponse.Error("A valid API key is required"));
                }
                sessionsKept = (await _accessService.DeleteEveryAccountAsync(session?.AccountId, session?.Id, HttpContext.RequestServices)).SessionsKept;
            }
        }

        // Asked inside the save, so a key replaced since the check above changes nothing.
        if (_accessService.Apply(request, session?.AccountId, () => _apiKeyService.ValidateApiKey(request.ApiKey))
            is not { } response)
        {
            return Unauthorized(ApiResponse.Error("A valid API key is required"));
        }
        // An account that a sign-in or a create saved between the delete and the mode save still exists. Every
        // account write reads the mode again after it saves and takes itself back once sign-in reads off, so a
        // write this load misses is one that saw sign-in off.
        if (request.Mode == AccountMode.Unauthenticated)
        {
            // The mode is already saved, so a failed delete must not answer as if the switch failed or skip
            // the claim-window and options steps below.
            try
            {
                if ((await _accessService.AccountIdsAsync()).Count > 0)
                {
                    // Each wipe ends every session, so the last one that ran its clear decides whether any are kept.
                    sessionsKept = (await _accessService.DeleteEveryAccountAsync(session?.AccountId, session?.Id, HttpContext.RequestServices)).SessionsKept;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An account saved while sign-in was being switched off could not be deleted");
                response.StageKey = "management.access.accountsKept";
            }
            // Kept sessions are the notice that wins, as in the API key rotation.
            if (sessionsKept)
            {
                response.StageKey = "management.access.sessionsKept";
            }
        }
        if (!response.RequiresLoginTest
            && _accessService.IsAuthenticationEnabled()
            && _sessionService is not null
            && await _sessionService.RetireSharedAdminSessionAsync() is { } retired)
        {
            // Every browser now has to sign in under a session of its own, so no page can reach the prefill the
            // shared session started. A stop that fails is logged by the stop and stays listed for an admin.
            await PrefillDaemonServiceBase.TerminateGuestSessionsAsync(PrefillDaemonServiceBase.ResolveAllDaemons(HttpContext.RequestServices),
                retired, "Shared session retired", PrefillDaemonServiceBase.AccessEndedReasonKey, retired.ToString());
        }
        // A change that waits for a test sign-in ends these sessions once that sign-in succeeds instead.
        if (!response.RequiresLoginTest
            && _accessService.IsAuthenticationEnabled()
            && _sessionService is not null)
        {
            await _sessionService.EndSessionsTheModeRefusesAsync(_accessService, HttpContext.RequestServices, session?.Id);
        }
        // Sign-in back on with no account: the first-admin wizard comes next, and the hour it may create the
        // account in has usually passed since the start or since the accounts were deleted. Any other save leaves
        // the hour as it is, or the key alone could open it again at any time.
        if (!response.RequiresLoginTest
            && signInWasOff
            && _accessService.IsAuthenticationEnabled()
            && !await _accessService.RequiresMainAdminAsync())
        {
            _claimWindow.Reopen();
        }
        else if (recovery && !response.RequiresOidcTest)
        {
            _claimWindow.Expire();
        }
        response.CallbackUrls = response.CallbackUrls
            .Select(path => $"{Request.Scheme}://{Request.Host}{Request.PathBase}{path}")
            .ToList();
        ClearOptions();
        return Ok(response);
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [IgnoreAntiforgeryToken]
    [HttpPost("oidc/start")]
    [ProducesResponseType(typeof(OidcStartResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<OidcStartResponse>> StartOidcAsync([FromBody] OidcStartRequest request)
    {
        var loginId = _accessService.GetCompatibleLoginId(request.Setup);
        if (loginId is null)
        {
            return Conflict(ApiResponse.Error("A login service must be selected"));
        }
        return await StartLoginCoreAsync(new LoginStartRequest
        {
            LoginId = loginId,
            ApiKey = request.ApiKey,
            Setup = request.Setup,
            Recovery = request.Recovery,
            Owner = request.Owner
        });
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [IgnoreAntiforgeryToken]
    [HttpPost("login/start")]
    [ProducesResponseType(typeof(OidcStartResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<OidcStartResponse>> StartLoginAsync([FromBody] LoginStartRequest request)
        => StartLoginCoreAsync(request);

    private async Task<ActionResult<OidcStartResponse>> StartLoginCoreAsync(LoginStartRequest request)
    {
        var settings = _accessService.GetLoginSettings(request.LoginId, request.Setup);
        if (settings is null)
        {
            return Conflict(ApiResponse.Error("Login service settings are not available"));
        }

        string? shownKeyHash = null;
        if (request.Setup)
        {
            if (!_apiKeyService.ValidateApiKey(request.ApiKey))
            {
                return Unauthorized(ApiResponse.Error("A valid pending login setup and API key are required"));
            }
            shownKeyHash = ApiKeyService.HashOf(request.ApiKey);
            if (await ClaimWindowRefusalAsync() is { } refused)
            {
                return refused;
            }

            var recovery = request.Recovery
                && _accessService.AllowsKeyRecovery()
                && _claimWindow.IsRecoveryOpen;
            if (!recovery
                && await _accessService.RequiresMainAdminAsync()
                && !await _accessService.IsMainAdminAsync(HttpContext.GetUserSession()))
            {
                return StatusCode(StatusCodes.Status403Forbidden, ApiResponse.Error("The main administrator must authorize this change"));
            }
        }
        else
        {
            var ownerSignIn = request.Owner && settings.OwnerSubject is not null;
            // With sign-in off every browser already has full admin and no account may exist.
            if (!_accessService.IsAuthenticationEnabled()
                || _accessService.IsSetupRequired()
                || (!_accessService.UsesOidc() && !ownerSignIn))
            {
                return Conflict(ApiResponse.Error("External sign-in is not available"));
            }

            var keyRequired = _accessService.RequiresApiKeyForOidc()
                || (ownerSignIn && _accessService.RequiresApiKeyForPassword());
            if (keyRequired)
            {
                if (!_apiKeyService.ValidateApiKey(request.ApiKey))
                {
                    return Unauthorized(ApiResponse.Error("A valid API key is required"));
                }
                shownKeyHash = ApiKeyService.HashOf(request.ApiKey);
            }
        }

        var host = Request.Host.Host;
        var hostIsAddress = IPAddress.TryParse(host, out var address);
        var loopback = string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || (hostIsAddress && IPAddress.IsLoopback(address!));
        // Google and Microsoft accept plain HTTP callbacks only on loopback, and Apple only an HTTPS
        // domain. A custom OpenID Connect service and GitHub may run on plain HTTP on the LAN.
        if ((settings.Kind is LoginKind.Google or LoginKind.Microsoft && !Request.IsHttps && !loopback)
            || (settings.Kind == LoginKind.Apple
                && (!Request.IsHttps
                    || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
                    || hostIsAddress)))
        {
            return Conflict(ApiResponse.Error(settings.Kind == LoginKind.Apple
                ? "Apple sign-in requires an HTTPS domain address"
                : "External sign-in requires an HTTPS application address"));
        }

        var scheme = AccessService.GetScheme(settings.Kind, request.Setup);
        ClearOptions(scheme);
        string token = _challenges.Create(settings.Revision, request.Setup, request.Owner, settings.Id, shownKeyHash);
        if (request.Setup
            && request.Recovery
            && _accessService.AllowsKeyRecovery()
            && _claimWindow.IsRecoveryOpen)
        {
            _claimWindow.Expire();
        }
        return Ok(new OidcStartResponse
        {
            Url = $"/api/auth/login/challenge?token={Uri.EscapeDataString(token)}"
        });
    }

    [AllowAnonymous]
    [HttpGet("oidc/challenge")]
    [HttpGet("login/challenge")]
    public IActionResult GetOidcChallenge([FromQuery] string? token)
    {
        var challenge = _challenges.Take(token);
        var settings = challenge is null
            ? null
            : _accessService.GetLoginSettings(challenge.LoginId, challenge.Setup);
        if (challenge is null
            || settings is null
            || settings.Revision != challenge.Revision
            || !_apiKeyService.IsCurrentKey(challenge.ShownKeyHash))
        {
            return BadRequest(ApiResponse.Error("OIDC sign-in request expired"));
        }

        var properties = new AuthenticationProperties
        {
            RedirectUri = "/",
            // The one stored start time of this attempt; a failed callback compares it with the
            // handler's RemoteAuthenticationTimeout to tell an expired attempt from a broken one.
            IssuedUtc = DateTimeOffset.UtcNow
        };
        properties.Items["access_revision"] = challenge.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture);
        properties.Items["access_setup"] = challenge.Setup ? "true" : "false";
        properties.Items["access_owner"] = challenge.Owner ? "true" : "false";
        // A setup that started with sign-in off is the only sign-in that may finish while sign-in is off.
        properties.Items["access_sign_in_off"] = _accessService.IsAuthenticationEnabled() ? "false" : "true";
        properties.Items["login_id"] = challenge.LoginId;
        if (challenge.ShownKeyHash is not null)
        {
            properties.Items[ExternalSignInService.ShownKeyItem] = challenge.ShownKeyHash;
        }
        return Challenge(properties, AccessService.GetScheme(settings.Kind, challenge.Setup));
    }

    /// <summary>
    /// Completes an Apple sign-in. Apple's callback is a cross-site form post that carries no session
    /// cookie, so its handler keeps the verified identity in the Apple cookie and redirects here; this
    /// top-level GET carries the session cookie the browser holds now, and the sign-in ends that session.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("login/apple/complete")]
    public async Task<IActionResult> CompleteAppleSignInAsync([FromServices] OidcEvents events)
    {
        var verified = await HttpContext.AuthenticateAsync(AccessService.AppleCookieScheme);
        await HttpContext.SignOutAsync(AccessService.AppleCookieScheme);
        return Redirect(await events.CompleteSignInAsync(verified.Succeeded ? verified.Properties : null, HttpContext));
    }

    [EnableRateLimiting("auth")]
    [HttpDelete("login-services/{id}")]
    public async Task<IActionResult> RemoveLoginAsync(
        [FromRoute] string id,
        [FromBody] RemoveLoginRequest request)
    {
        if (!_apiKeyService.ValidateApiKey(request.ApiKey))
        {
            return Unauthorized(ApiResponse.Error("A valid API key is required"));
        }
        if (!await _accessService.IsMainAdminAsync(HttpContext.GetUserSession()))
        {
            return StatusCode(StatusCodes.Status403Forbidden, ApiResponse.Error("The main administrator must authorize this change"));
        }
        if (!_accessService.RemoveLogin(id, await _accessService.HasOwnerPasswordAsync()))
        {
            return NotFound(ApiResponse.Error("Login service was not found"));
        }

        ClearOptions();
        await HttpContext.RequestServices.GetRequiredService<ISignalRNotificationService>()
            .NotifyAllAsync(SignalREvents.SignInConnectionsChanged);
        // The people of the removed service can no longer sign in. While the access step waits for a mode there is
        // none to judge the sessions by; saving the mode ends them.
        if (_accessService.IsAuthenticationEnabled()
            && !_accessService.IsSetupRequired()
            && _sessionService is not null)
        {
            await _sessionService.EndSessionsTheModeRefusesAsync(
                _accessService, HttpContext.RequestServices, HttpContext.GetUserSession()?.Id);
        }
        return NoContent();
    }

    /// <summary>
    /// The refusal for an installation that has sign-in on and no account once the hour for making the first one
    /// is over, or null. Until then the API key alone sets it up; afterwards a restart opens the hour again.
    /// </summary>
    private async Task<ObjectResult?> ClaimWindowRefusalAsync()
    {
        if (_claimWindow.IsOpen
            || !_accessService.IsAuthenticationEnabled()
            || await _accessService.RequiresMainAdminAsync())
        {
            return null;
        }

        return StatusCode(StatusCodes.Status403Forbidden, AccountSetupRefusalResponse.AfterClaimWindow());
    }

    private void ClearOptions(string? scheme = null)
    {
        if (scheme is not null)
        {
            if (scheme is AccessService.GitHubScheme or AccessService.GitHubSetupScheme)
            {
                _oauthOptions.TryRemove(scheme);
            }
            else
            {
                _oidcOptions.TryRemove(scheme);
            }
            return;
        }

        foreach (var loginKind in Enum.GetValues<LoginKind>())
        {
            var active = AccessService.GetScheme(loginKind, setup: false);
            var setup = AccessService.GetScheme(loginKind, setup: true);
            if (loginKind == LoginKind.GitHub)
            {
                _oauthOptions.TryRemove(active);
                _oauthOptions.TryRemove(setup);
            }
            else
            {
                _oidcOptions.TryRemove(active);
                _oidcOptions.TryRemove(setup);
            }
        }
    }
}
