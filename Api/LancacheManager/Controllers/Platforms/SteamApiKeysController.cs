// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Models;
using LancacheManager.Infrastructure.Filters;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Core.Services.SteamKit2;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Controllers;

/// <summary>
/// RESTful controller for Steam Web API key management
/// Handles Steam Web API key storage, testing, and status checking
/// Note: Renamed from SteamWebApiController for proper resource-based naming
/// </summary>
[ApiController]
[Route("api/steam-api-keys")]
[Authorize(Policy = "AccountHolder")]
public class SteamApiKeysController : ControllerBase
{
    private readonly SteamWebApiService _steamWebApiService;
    private readonly ISignalRNotificationService _notifications;
    private readonly ILogger<SteamApiKeysController> _logger;

    public SteamApiKeysController(
        SteamWebApiService steamWebApiService,
        ISignalRNotificationService notifications,
        ILogger<SteamApiKeysController> logger)
    {
        _steamWebApiService = steamWebApiService;
        _notifications = notifications;
        _logger = logger;
    }

    /// <summary>
    /// Gets the Steam Web API status.
    /// </summary>
    /// <remarks>
    /// Reports V2 and V1 availability. This is the status endpoint for the API keys resource.
    /// </remarks>
    [HttpGet("status")]
    [ProducesResponseType(typeof(SteamApiStatusResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<SteamApiStatusResponse>> GetStatusAsync(CancellationToken cancellationToken = default)
        => ReadStatusAsync(forceRefresh: false, cancellationToken);

    /// <summary>
    /// Asks Steam again whether the Web API answers, and returns the new status.
    /// </summary>
    [HttpPost("status/refresh")]
    [ProducesResponseType(typeof(SteamApiStatusResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<SteamApiStatusResponse>> RefreshStatusAsync(CancellationToken cancellationToken = default)
        => ReadStatusAsync(forceRefresh: true, cancellationToken);

    private async Task<ActionResult<SteamApiStatusResponse>> ReadStatusAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        IntegrationCaller caller = await IntegrationLease.ResolveCallerAsync(HttpContext);
        SteamWebApiService.ApiStatus status = await _steamWebApiService.GetApiStatusAsync(forceRefresh, cancellationToken);

        return Ok(new SteamApiStatusResponse
        {
            CanManage = !caller.AuthenticationEnabled || caller.OwnsInstallation,
            OwnershipReason = caller.AuthenticationEnabled && !caller.OwnsInstallation ? "main-owner-required" : null,
            Version = status.Version.ToString(),
            IsV2Available = status.IsV2Available,
            IsV1Available = status.IsV1Available,
            HasApiKey = status.HasApiKey,
            IsFullyOperational = status.IsFullyOperational,
            Message = status.Message,
            LastChecked = status.LastChecked
        });
    }

    /// <summary>
    /// Tests a Steam Web API key without saving it.
    /// </summary>
    /// <remarks>
    /// POST is used here for testing/validation, not resource creation. Request body:
    /// { "apiKey": "..." }.
    ///
    /// Validation is handled automatically by FluentValidation (see TestApiKeyRequestValidator).
    ///
    /// This endpoint appears redundant with the validation in POST /api/steam-api-keys, but both
    /// are intentionally kept for UX purposes: /test allows users to test a key without saving it
    /// (try before commit), and POST (save) validates as a safety check before persisting. Both
    /// endpoints are actively used by the frontend setup wizard and settings modal.
    /// </remarks>
    [HttpPost("test")]
    [ProducesResponseType(typeof(ApiKeyTestResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<ApiKeyTestResponse>> TestKeyAsync(
        [FromBody] TestApiKeyRequest request,
        CancellationToken cancellationToken = default)
    {
        // Validation is handled automatically by FluentValidation
        var isValid = await _steamWebApiService.TestApiKeyAsync(request.ApiKey, cancellationToken);

        return Ok(new ApiKeyTestResponse { Valid = isValid });
    }

    /// <summary>
    /// Saves a Steam Web API key with encrypted storage.
    /// </summary>
    /// <remarks>
    /// POST is the proper method here for creating/saving resources. Request body:
    /// { "apiKey": "..." }.
    ///
    /// Validation is handled automatically by FluentValidation (see SaveApiKeyRequestValidator).
    /// </remarks>
    [HttpPost]
    [ProducesResponseType(typeof(ApiKeySaveResponse), StatusCodes.Status201Created)]
    public async Task<ActionResult<ApiKeySaveResponse>> SaveKeyAsync([FromBody] SaveApiKeyRequest request)
    {
        var caller = await IntegrationLease.ResolveCallerAsync(HttpContext);
        if (caller.AuthenticationEnabled && !caller.OwnsInstallation) IntegrationLease.Refuse("main-owner-required");
        var version = _steamWebApiService.IntegrationReleaseVersion;
        // Validation is handled automatically by FluentValidation
        // Test the key first
        var isValid = await _steamWebApiService.TestApiKeyAsync(request.ApiKey);

        if (!isValid)
        {
            return BadRequest(new ErrorResponse
            {
                Error = "Invalid API key",
                Message = "Steam refused this Steam Web API key. Check it at https://steamcommunity.com/dev/apikey",
                StageKey = "errors.steam.apiKeyInvalid"
            });
        }

        // The session can have ended while Steam answered.
        if (!await LiveSessionFilter.IsLiveAsync(HttpContext))
        {
            return Challenge();
        }

        // Save the key
        _steamWebApiService.SaveApiKey(request.ApiKey, version, caller.AuthenticationEnabled ? caller.AccountId : null);

        _logger.LogInformation("Steam Web API key saved successfully");

        await _notifications.NotifyAdminAsync(SignalREvents.SteamWebApiKeyChanged);

        return Created("/api/steam-api-keys/status", new ApiKeySaveResponse
        {
            Message = "Steam Web API key saved successfully",
            Encrypted = true
        });
    }

    /// <summary>
    /// Removes the configured Steam Web API key.
    /// </summary>
    /// <remarks>
    /// DELETE is the proper method here for removing resources.
    /// </remarks>
    [HttpDelete("current")]
    [ProducesResponseType(typeof(MessageResponse), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<MessageResponse>> RemoveKey()
    {
        var caller = await IntegrationLease.ResolveCallerAsync(HttpContext);
        if (caller.AuthenticationEnabled && !caller.OwnsInstallation) IntegrationLease.Refuse("main-owner-required");
        _steamWebApiService.RemoveApiKey(caller.AuthenticationEnabled ? caller.AccountId : null);

        _logger.LogInformation("Steam Web API key removed successfully");

        await _notifications.NotifyAdminAsync(SignalREvents.SteamWebApiKeyChanged);

        return Ok(MessageResponse.Ok("Steam Web API key removed successfully"));
    }
}
