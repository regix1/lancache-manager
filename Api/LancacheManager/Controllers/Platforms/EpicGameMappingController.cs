// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using LancacheManager.Infrastructure.Services;

namespace LancacheManager.Controllers;

/// <summary>
/// REST API endpoints for Epic Games game mappings.
/// Manages the cumulative catalog of Epic games discovered through user logins.
/// </summary>
[ApiController]
[Route("api/epic/game-mappings")]
[Authorize(Policy = "AccountHolder")]
public class EpicGameMappingController : ControllerBase
{
    private readonly EpicMappingService _epicMappingService;
    private readonly IServiceScheduleRegistry _schedules;
    private readonly ILogger<EpicGameMappingController> _logger;

    public EpicGameMappingController(
        EpicMappingService epicMappingService,
        IServiceScheduleRegistry schedules,
        ILogger<EpicGameMappingController> logger)
    {
        _epicMappingService = epicMappingService;
        _schedules = schedules;
        _logger = logger;
    }

    /// <summary>
    /// Gets all Epic game mappings, optionally paginated and sorted.
    /// </summary>
    [HttpGet]
    [Authorize(Roles = "admin")]
    [ProducesResponseType(typeof(List<EpicGameMappingDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<EpicGameMappingDto>>> GetAllMappingsAsync(
        [FromQuery] int? skip = null,
        [FromQuery] int? take = null,
        CancellationToken cancellationToken = default)
    {
        List<EpicGameMapping> mappings = await _epicMappingService.GetAllMappingsAsync(cancellationToken);

        var dtos = mappings.Select(m => new EpicGameMappingDto
        {
            AppId = m.AppId,
            Name = m.Name,
            DiscoveredAtUtc = m.DiscoveredAtUtc,
            LastSeenAtUtc = m.LastSeenAtUtc,
            Source = m.Source,
            ImageUrl = m.ImageUrl
        }).ToList();

        if (skip.HasValue)
            dtos = dtos.Skip(skip.Value).ToList();
        if (take.HasValue)
            dtos = dtos.Take(take.Value).ToList();

        return Ok(dtos);
    }

    /// <summary>
    /// Gets mapping statistics (total games, last updated, etc.)
    /// </summary>
    [HttpGet("stats")]
    [ProducesResponseType(typeof(EpicMappingStats), StatusCodes.Status200OK)]
    public async Task<ActionResult<EpicMappingStats>> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        return Ok(await _epicMappingService.GetStatsAsync(cancellationToken));
    }

    /// <summary>
    /// Gets the current mapping auth status (authenticated, displayName, etc.)
    /// </summary>
    /// <remarks>
    /// With <c>attemptId</c>, also returns how that sign-in ended once it ended.
    /// </remarks>
    [HttpGet("auth-status")]
    [ProducesResponseType(typeof(EpicMappingAuthStatus), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<EpicMappingAuthStatus>> GetAuthStatus(
        [FromQuery] Guid? attemptId = null,
        CancellationToken cancellationToken = default)
    {
        return Ok(_epicMappingService.GetAuthStatus(await IntegrationLease.ResolveCallerAsync(HttpContext), attemptId));
    }

    /// <summary>
    /// Starts the mapping login flow by returning the Epic authorization URL.
    /// </summary>
    /// <remarks>
    /// No Docker container is created; the URL points directly to Epic's login page.
    /// </remarks>
    [HttpPost("auth/login")]
    [ProducesResponseType(typeof(EpicLoginUrlResponse), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<EpicLoginUrlResponse>> StartLogin(
        [FromBody] IntegrationLoginRequest? request = null, CancellationToken cancellationToken = default)
    {
        IntegrationCaller caller = await IntegrationLease.ResolveCallerAsync(HttpContext);
        return Ok(await _epicMappingService.GetAuthorizationUrl(caller, request?.AttemptId, request?.Recover ?? false, cancellationToken));
    }

    /// <summary>
    /// Logs out mapping session and clears saved credentials.
    /// </summary>
    [HttpDelete("auth")]
    [ProducesResponseType(typeof(MessageOnlyResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageOnlyResponse>> LogoutAsync()
    {
        await _epicMappingService.LogoutAsync(await IntegrationLease.ResolveCallerAsync(HttpContext));
        return Ok(ApiResponse.Message("Epic mapping logged out"));
    }

    /// <summary>
    /// Completes the Epic login flow using an authorization code.
    /// </summary>
    /// <remarks>
    /// Exchanges the authorization code for tokens and saves credentials; the game collection then runs in the background.
    /// </remarks>
    [HttpPost("auth/complete")]
    [ProducesResponseType(typeof(EpicAuthCompleteResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<EpicAuthCompleteResponse>> CompleteAuthAsync([FromBody] EpicAuthCompleteRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.AuthorizationCode))
        {
            return BadRequest(ApiResponse.Error("Authorization code is required"));
        }

        await _epicMappingService.OnAuthCodeReceivedAsync(
            request.AuthorizationCode.Trim(),
            caller: await IntegrationLease.ResolveCallerAsync(HttpContext), attemptId: request.AttemptId);
        var status = _epicMappingService.GetAuthStatus();
        return Ok(new EpicAuthCompleteResponse
        {
            Message = "Sign-in saved; game collection running",
            DisplayName = status.DisplayName,
            GamesDiscovered = 0
        });
    }

    /// <summary>
    /// Gets the current schedule status (interval, next run, last run, processing state).
    /// </summary>
    [HttpGet("schedule")]
    [ProducesResponseType(typeof(EpicScheduleStatus), StatusCodes.Status200OK)]
    public ActionResult<EpicScheduleStatus> GetScheduleStatus()
    {
        return Ok(_epicMappingService.GetScheduleStatus());
    }

    /// <summary>
    /// Cancels the current Epic catalog refresh if one is running.
    /// </summary>
    /// <remarks>
    /// Mirrors the pattern used by DELETE /api/depots/rebuild for Steam.
    /// </remarks>
    [HttpDelete("schedule/refresh")]
    [ProducesResponseType(typeof(EpicRefreshCancelResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<EpicRefreshCancelResponse>> CancelRefreshAsync([FromBody] IntegrationLoginRequest? request = null)
    {
        var canceled = await _epicMappingService.CancelRefreshAsync(await IntegrationLease.ResolveCallerAsync(HttpContext), request?.AttemptId);
        if (canceled)
        {
            return Ok(new EpicRefreshCancelResponse { Canceled = true, Message = "Epic catalog refresh canceled" });
        }
        return NotFound(new NotFoundResponse
        {
            Error = "No active refresh to cancel",
            StageKey = "errors.epic.noActiveRefresh"
        });
    }

    /// <summary>
    /// Updates the Epic catalog refresh interval, in hours.
    /// </summary>
    /// <remarks>
    /// Set to 0 to disable the refresh schedule.
    /// </remarks>
    [HttpPut("schedule/interval")]
    [ProducesResponseType(typeof(EpicScheduleIntervalResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<EpicScheduleIntervalResponse>> UpdateScheduleIntervalAsync([FromBody] double intervalHours)
    {
        if (intervalHours < 0)
        {
            return BadRequest(ApiResponse.Error("Interval must be non-negative"));
        }

        if (_schedules.Get(_epicMappingService.ScheduleServiceKey) is null)
        {
            return NotFound(ApiResponse.NotFound("Schedule"));
        }

        _schedules.SetInterval(_epicMappingService.ScheduleServiceKey, intervalHours);
        await _schedules.BroadcastSchedulesAsync();
        _logger.LogInformation("Epic refresh interval updated to {Hours} hours", intervalHours);
        return Ok(new EpicScheduleIntervalResponse { IntervalHours = intervalHours, Message = $"Refresh interval set to {intervalHours} hours" });
    }

    /// <summary>
    /// Search games by name (case-insensitive partial match).
    /// </summary>
    [HttpGet("search")]
    [Authorize(Roles = "admin")]
    [ProducesResponseType(typeof(List<EpicGameMappingDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<EpicGameMappingDto>>> SearchGamesAsync(
        [FromQuery] string q,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(q) || q.Length < 2)
            return BadRequest(ApiResponse.Error("Search query must be at least 2 characters"));

        List<EpicGameMapping> results = await _epicMappingService.SearchAsync(q, cancellationToken);

        var dtos = results.Select(m => new EpicGameMappingDto
        {
            AppId = m.AppId,
            Name = m.Name,
            DiscoveredAtUtc = m.DiscoveredAtUtc,
            LastSeenAtUtc = m.LastSeenAtUtc,
            Source = m.Source,
            ImageUrl = m.ImageUrl
        }).ToList();

        return Ok(dtos);
    }
}
