// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;
using LancacheManager.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using LancacheManager.Core.Services.SteamKit2;


namespace LancacheManager.Controllers;

/// <summary>
/// RESTful controller for Steam authentication (SteamKit2)
/// Handles Steam login, logout, and authentication status
/// </summary>
[ApiController]
[Route("api/steam-auth")]
[Authorize(Policy = "AccountHolder")]
public class SteamAuthController : ControllerBase
{
    private readonly SteamKit2Service _steamKit2Service;
    private readonly StateService _stateService;
    private readonly ILogger<SteamAuthController> _logger;

    public SteamAuthController(
        SteamKit2Service steamKit2Service,
        StateService stateService,
        ILogger<SteamAuthController> logger)
    {
        _steamKit2Service = steamKit2Service;
        _stateService = stateService;
        _logger = logger;
    }

    /// <summary>
    /// Gets the Steam authentication status.
    /// </summary>
    /// <remarks>
    /// This is a public endpoint, needed for SteamAuthContext before authentication.
    /// With <c>attemptId</c>, also returns how that sign-in ended once it ended.
    /// </remarks>
    [HttpGet("status")]
    [ProducesResponseType(typeof(SteamAuthStatusResponse), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<SteamAuthStatusResponse>> GetStatus([FromQuery] Guid? attemptId = null, CancellationToken cancellationToken = default)
    {
        var caller = await IntegrationLease.ResolveCallerAsync(HttpContext);
        var access = _steamKit2Service.GetIntegrationAccess(caller);
        // Read before the account flag: a completed ending is recorded after the account is marked signed in, so a read
        // that finds it also finds the account signed in, unless a sign-out came after.
        var loginEnding = attemptId is null ? null : _steamKit2Service.GetIntegrationLoginEnding(caller, attemptId.Value);
        bool isAuthenticated = _steamKit2Service.HasReadableSteamLogin;
        var authMode = isAuthenticated ? SteamAuthMode.Authenticated : SteamAuthMode.Anonymous;
        var username = isAuthenticated && access.CanManage ? _stateService.GetSteamUsername() : null;
        var isConnected = _steamKit2Service.GetProgress().IsConnected;

        var authModeWire = authMode.ToWireString();
        return Ok(new SteamAuthStatusResponse
        {
            CanManage = access.CanManage,
            CanSignIn = access.CanSignIn,
            CanLogout = access.CanLogout,
            CanCancel = access.CanCancel,
            CanRecover = access.CanRecover,
            OwnershipReason = access.OwnershipReason,
            AttemptId = access.AttemptId,
            LoginExpiresAtUtc = access.LoginExpiresAtUtc,
            LoginEnding = loginEnding,
            PendingPrompt = attemptId is { } asked && access.AttemptId == asked ? _steamKit2Service.GetPendingLoginPrompt(asked) : null,
            Mode = authModeWire,
            Username = username ?? string.Empty,
            IsAuthenticated = isAuthenticated,
            // Legacy fields for backward compatibility
            AuthMode = authModeWire,
            IsConnected = isConnected
        });
    }

    /// <summary>
    /// Logs in to Steam.
    /// </summary>
    /// <remarks>
    /// Request body depends on auth mode: Anonymous requires no body, Credentials requires
    /// { "username": "...", "password": "..." }, and Guard Code requires { "guardCode": "..." }.
    /// This endpoint does NOT require LANCache Manager authentication, since users need to be able
    /// to log in to Steam before authenticating to the app.
    /// </remarks>
    [HttpPost("login")]
    [EnableRateLimiting("steam-auth")]
    [ProducesResponseType(typeof(SteamLoginResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> LoginAsync([FromBody] SteamLoginRequest? request, CancellationToken cancellationToken)
    {
        var caller = await IntegrationLease.ResolveCallerAsync(HttpContext);
        // If user provides credentials, they want to authenticate (regardless of current mode)
        if (request != null && !string.IsNullOrEmpty(request.Username) && !string.IsNullOrEmpty(request.Password))
        {
            // User wants to switch to authenticated mode. The request's token ends only the wait for the
            // turn to sign in: once begun, the sign-in runs under its own cancel source, so a browser that
            // goes away mid-poll does not throw out a confirmation already approved on the phone.
            var result = await _steamKit2Service.AuthenticateAsync(
                request.Username,
                request.Password,
                request.TwoFactorCode,
                request.EmailCode,
                request.AllowMobileConfirmation,
                caller: caller,
                attemptId: request.AttemptId,
                recover: request.Recover,
                cancellationToken: cancellationToken
            );

            if (result.Success)
            {
                _logger.LogInformation("Steam authentication successful for user: {Username}", request.Username);

                // Authentication publishes no mapping lifecycle. A successful result is the only
                // path allowed to start the depot crawl below.
                if (request.AutoStartPicsRebuild)
                {
                    _logger.LogInformation("Auto-starting PICS depot mapping rebuild after login");
                    await _steamKit2Service.StartRebuildThroughQueueAsync(
                        incrementalOnly: false,
                        new RunNotice(_steamKit2Service.EffectiveNotificationMode, RunTrigger.Manual),
                        CancellationToken.None);
                }

                return Ok(SteamLoginResponseMapper.CreateSuccessResponse(request.Username, result.OperationId, result.AttemptId, result.ExpiresAtUtc));
            }

            return SteamLoginResponseMapper.MapChallengeOrFailure(result)!;
        }

        // No credentials provided - just return current status
        var authMode = _stateService.GetSteamAuthMode();

        if (authMode == SteamAuthMode.Anonymous)
        {
            return Ok(new SteamLoginResponse
            {
                Message = "Steam is running in anonymous mode. Provide username and password to authenticate.",
                AuthMode = "anonymous",
                Status = "connected"
            });
        }
        else if (authMode == SteamAuthMode.Authenticated)
        {
            var username = _steamKit2Service.GetIntegrationAccess(caller).CanManage ? _stateService.GetSteamUsername() : null;
            return Ok(new SteamLoginResponse
            {
                Message = "Steam is authenticated",
                AuthMode = "authenticated",
                Username = username,
                Status = "connected"
            });
        }
        else
        {
            return BadRequest(ApiResponse.Error($"Unknown Steam auth mode: {authMode?.ToWireString() ?? "(none)"}"));
        }
    }

    /// <summary>
    /// Cancels an in-flight sign-in.
    /// </summary>
    /// <remarks>
    /// Used when the user closes the login modal. The credentials poll outlives the request that
    /// started it, so without this it keeps waiting on a phone confirmation nobody is going to give.
    /// Does NOT clear credentials or sign out an already-authenticated account, and does not touch a
    /// depot crawl running beside the sign-in. Mirrors <c>POST /api/xbox/game-mappings/auth/cancel</c>.
    /// </remarks>
    [HttpPost("login/cancel")]
    [ProducesResponseType(typeof(MessageOnlyResponse), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<MessageOnlyResponse>> CancelLogin([FromBody] IntegrationLoginRequest? request = null)
    {
        _steamKit2Service.CancelLogin(await IntegrationLease.ResolveCallerAsync(HttpContext), request?.AttemptId);
        return Ok(new MessageOnlyResponse { Message = "Steam sign-in canceled" });
    }

    /// <summary>
    /// Sets the Steam authentication mode.
    /// </summary>
    /// <remarks>
    /// Request body: { "mode": "anonymous" | "authenticated" }. Used during setup to explicitly
    /// save the user's auth mode choice.
    /// </remarks>
    [HttpPut("mode")]
    [ProducesResponseType(typeof(SteamModeResponse), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<SteamModeResponse>> SetMode([FromBody] SetSteamModeRequest request)
    {
        if (request?.Mode is null)
        {
            return BadRequest(ApiResponse.Error("Mode is required"));
        }

        var mode = request.Mode.Value;
        await _steamKit2Service.SetModeAsync(await IntegrationLease.ResolveCallerAsync(HttpContext), mode);
        var wire = mode.ToWireString();
        _logger.LogInformation("Steam auth mode set to: {Mode}", wire);

        return Ok(new SteamModeResponse
        {
            Success = true,
            Message = $"Steam authentication mode set to {wire}",
            Mode = wire
        });
    }

    /// <summary>
    /// Logs out from Steam.
    /// </summary>
    /// <remarks>
    /// DELETE is the proper method here for removing/ending sessions. This endpoint does NOT
    /// require LANCache Manager authentication.
    /// </remarks>
    [HttpDelete]
    [ProducesResponseType(typeof(MessageResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageResponse>> LogoutAsync()
    {
        await _steamKit2Service.LogoutAsync(await IntegrationLease.ResolveCallerAsync(HttpContext));
        _logger.LogInformation("Steam logout completed");

        return Ok(MessageResponse.Ok("Logged out from Steam successfully"));
    }
}
