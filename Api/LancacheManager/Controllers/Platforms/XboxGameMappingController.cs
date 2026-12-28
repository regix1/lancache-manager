// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Core.Services.Xbox;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Controllers;

/// <summary>
/// REST API endpoints for Xbox / Microsoft Store game mappings.
/// Manages the cumulative, SHARED catalog of Xbox games discovered through user logins (an admin
/// sees the union of all users' titles, by design - mirrors Epic's shared catalog model).
///
/// AccountHolder read of the global mapping/catalog. Resolution is automatic (the Rust ingest + the
/// RustLogProcessor post-pass + the xboxMapping schedule), so this controller only exposes the
/// catalog read plus the manager-side login.
/// </summary>
[ApiController]
[Route("api/xbox/game-mappings")]
[Authorize(Policy = "AccountHolder")]
public class XboxGameMappingController : ControllerBase
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly XboxCatalogMappingService _xboxCatalogMappingService;

    public XboxGameMappingController(
        IDbContextFactory<AppDbContext> dbContextFactory,
        XboxCatalogMappingService xboxCatalogMappingService)
    {
        _dbContextFactory = dbContextFactory;
        _xboxCatalogMappingService = xboxCatalogMappingService;
    }

    /// <summary>
    /// Gets all Xbox game mappings, optionally paginated.
    /// </summary>
    [HttpGet]
    [Authorize(Roles = "admin")]
    [ProducesResponseType(typeof(List<XboxGameMappingDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<XboxGameMappingDto>>> GetAllMappingsAsync(
        [FromQuery] int? skip = null,
        [FromQuery] int? take = null,
        CancellationToken cancellationToken = default)
    {
        await using AppDbContext db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var query = db.XboxGameMappings
            .AsNoTracking()
            .OrderBy(m => m.Title)
            .AsQueryable();

        if (skip.HasValue)
            query = query.Skip(skip.Value);
        if (take.HasValue)
            query = query.Take(take.Value);

        var dtos = await query
            .Select(m => new XboxGameMappingDto
            {
                ProductId = m.ProductId,
                Title = m.Title,
                DiscoveredAtUtc = m.DiscoveredAtUtc,
                LastSeenAtUtc = m.LastSeenAtUtc,
                ImageUrl = m.ImageUrl
            })
            .ToListAsync(cancellationToken);

        return Ok(dtos);
    }

    /// <summary>
    /// Gets mapping statistics (total games discovered, last updated).
    /// </summary>
    [HttpGet("stats")]
    [ProducesResponseType(typeof(XboxMappingStatsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<XboxMappingStatsDto>> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        await using AppDbContext db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        int totalGames = await db.XboxGameMappings.CountAsync(cancellationToken);
        DateTime? lastUpdated = totalGames > 0
            ? await db.XboxGameMappings.MaxAsync(m => m.LastSeenAtUtc, cancellationToken)
            : (DateTime?)null;

        return Ok(new XboxMappingStatsDto
        {
            TotalGames = totalGames,
            LastUpdatedUtc = lastUpdated
        });
    }

    /// <summary>
    /// Gets the current manager-side mapping auth status.
    /// </summary>
    /// <remarks>
    /// Includes authenticated state, gamertag, last collection, and count. Mirrors Epic's
    /// <c>GET auth-status</c>. Synchronous, no I/O. With <c>attemptId</c>, also returns how that sign-in ended once it ended.
    /// </remarks>
    [HttpGet("auth-status")]
    [ProducesResponseType(typeof(XboxMappingAuthStatus), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<XboxMappingAuthStatus>> GetAuthStatus(
        [FromQuery] Guid? attemptId = null,
        CancellationToken cancellationToken = default)
    {
        return Ok(_xboxCatalogMappingService.GetAuthStatus(await IntegrationLease.ResolveCallerAsync(HttpContext), attemptId));
    }

    /// <summary>
    /// Starts the daemon-free Xbox MSA device-code login.
    /// </summary>
    /// <remarks>
    /// Returns the <c>userCode</c>/<c>verificationUri</c> for the user to approve in their browser
    /// and kicks a background poll loop. No Docker container and no prefill daemon are created.
    /// Authentication state is surfaced via <c>XboxMappingAuthStateChanged</c>; approved catalog
    /// work then uses the tracked Xbox mapping lifecycle (there is no code-paste complete step, the
    /// backend polls the token endpoint).
    /// </remarks>
    [HttpPost("auth/login")]
    [ProducesResponseType(typeof(XboxDeviceCodeChallenge), StatusCodes.Status200OK)]
    public async Task<ActionResult<XboxDeviceCodeChallenge>> StartLoginAsync([FromBody] IntegrationLoginRequest? request = null)
    {
        // Cancellation can come from a superseding login, logout, closing the sign-in window, or
        // shutdown. Let the global exception middleware classify it as a quiet 499 instead of
        // logging the expected TaskCanceledException as a failed login here.
        var challenge = await _xboxCatalogMappingService.StartLoginAsync(
            await IntegrationLease.ResolveCallerAsync(HttpContext), request?.AttemptId, request?.Recover ?? false);
        return Ok(challenge);
    }

    /// <summary>
    /// Cancels a pending device-code login poll.
    /// </summary>
    /// <remarks>
    /// Used e.g. when the user closes the login modal. Does NOT clear credentials or sign out an
    /// already-authenticated account. Unlike <see cref="LogoutAsync"/>, this only stops a poll that
    /// has not completed.
    /// </remarks>
    [HttpPost("auth/cancel")]
    [ProducesResponseType(typeof(MessageOnlyResponse), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<MessageOnlyResponse>> CancelLogin([FromBody] IntegrationLoginRequest? request = null)
    {
        _xboxCatalogMappingService.CancelLogin(await IntegrationLease.ResolveCallerAsync(HttpContext), request?.AttemptId);
        return Ok(new MessageOnlyResponse { Message = "Xbox login canceled" });
    }

    /// <summary>
    /// Logs out the manager-side mapping session and clears saved credentials.
    /// </summary>
    /// <remarks>
    /// No Docker container to stop.
    /// </remarks>
    [HttpDelete("auth")]
    [ProducesResponseType(typeof(MessageOnlyResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageOnlyResponse>> LogoutAsync()
    {
        await _xboxCatalogMappingService.LogoutAsync(await IntegrationLease.ResolveCallerAsync(HttpContext));
        return Ok(new MessageOnlyResponse { Message = "Xbox mapping logged out" });
    }

    /// <summary>
    /// Search games by title (case-insensitive partial match).
    /// </summary>
    [HttpGet("search")]
    [Authorize(Roles = "admin")]
    [ProducesResponseType(typeof(List<XboxGameMappingDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<XboxGameMappingDto>>> SearchGamesAsync(
        [FromQuery] string q,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(q) || q.Length < 2)
            return BadRequest(ApiResponse.Error("Search query must be at least 2 characters"));

        await using AppDbContext db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var pattern = $"%{q}%";
        var dtos = await db.XboxGameMappings
            .AsNoTracking()
            .Where(m => EF.Functions.Like(m.Title, pattern))
            .OrderBy(m => m.Title)
            .Select(m => new XboxGameMappingDto
            {
                ProductId = m.ProductId,
                Title = m.Title,
                DiscoveredAtUtc = m.DiscoveredAtUtc,
                LastSeenAtUtc = m.LastSeenAtUtc,
                ImageUrl = m.ImageUrl
            })
            .ToListAsync(cancellationToken);

        return Ok(dtos);
    }
}
