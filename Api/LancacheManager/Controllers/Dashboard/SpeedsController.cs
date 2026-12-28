// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class SpeedsController : ControllerBase
{
    private readonly RustSpeedTrackerService _speedTrackerService;
    private readonly IDbContextFactory<AppDbContext> _contextFactory;
    private readonly IStateService _stateRepository;
    private readonly CacheScanGate _cacheScanGate;

    public SpeedsController(
        RustSpeedTrackerService speedTrackerService,
        IDbContextFactory<AppDbContext> contextFactory,
        IStateService stateRepository,
        CacheScanGate cacheScanGate)
    {
        _speedTrackerService = speedTrackerService;
        _contextFactory = contextFactory;
        _stateRepository = stateRepository;
        _cacheScanGate = cacheScanGate;
    }

    /// <summary>
    /// Gets current download speeds for all active games and clients.
    /// </summary>
    /// <remarks>
    /// Hidden-client and evicted-data filtering happen inside the tracker's shared client-visible
    /// snapshot builder, which the SignalR broadcast also uses, so both transports always expose
    /// identical visibility semantics. With prefill separation on, a live prefill container's
    /// traffic is left out; with it off it appears like any other client.
    /// </remarks>
    [HttpGet("current")]
    [ProducesResponseType(typeof(DownloadSpeedSnapshot), StatusCodes.Status200OK)]
    public ActionResult<DownloadSpeedSnapshot> GetCurrentSpeeds()
    {
        return Ok(_speedTrackerService.GetCurrentSnapshot());
    }

    /// <summary>
    /// Says whether a cache scan would be refused right now, and why.
    /// </summary>
    /// <remarks>
    /// Answers from the same gate the scan routes use, so a control that reads this can never
    /// offer an action the server is about to refuse. Deliberately NOT derived from the
    /// client-visible speeds: hiding a client keeps it off the dashboard, it does not stop its
    /// bytes reaching the cache. Blocked is also true while the tracker has not reported yet,
    /// which is not the same as nothing downloading, and the reason says which it is.
    /// </remarks>
    [HttpGet("scan-blocked")]
    [ProducesResponseType(typeof(CacheScanBlockedResponse), StatusCodes.Status200OK)]
    public ActionResult<CacheScanBlockedResponse> GetCacheScanBlocked()
    {
        var reason = _cacheScanGate.CheckDownloadInProgress();
        return Ok(new CacheScanBlockedResponse { Blocked = reason != null, Reason = reason });
    }

    /// <summary>
    /// Get historical download speeds for a time period
    /// </summary>
    /// <param name="minutes">Number of minutes to look back (default: 60)</param>
    [HttpGet("history")]
    [ProducesResponseType(typeof(SpeedHistorySnapshot), StatusCodes.Status200OK)]
    public async Task<ActionResult<SpeedHistorySnapshot>> GetSpeedHistoryAsync([FromQuery] int minutes = 60, CancellationToken cancellationToken = default)
    {
        // Clamp to reasonable values
        minutes = Math.Clamp(minutes, 5, 1440); // 5 minutes to 24 hours

        var periodEnd = DateTime.UtcNow;
        var periodStart = periodEnd.AddMinutes(-minutes);

        await using AppDbContext context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var hiddenClientIps = _stateRepository.GetHiddenClientIps();
        var evictedMode = _stateRepository.GetEvictedDataMode();

        // Query downloads within the time period
        var query = context.Downloads
            .Where(d => d.EndTimeUtc >= periodStart && d.StartTimeUtc <= periodEnd)
            .ApplyClientFilters(hiddenClientIps, [], _stateRepository.GetHiddenPrefillRules());

        // Apply eviction filter (hide/remove modes exclude evicted downloads)
        query = query.ApplyEvictedFilter(evictedMode);

        // Summed in the database rather than over loaded entities: a busy cache has hundreds of
        // thousands of downloads in a 24 hour window, and the response only needs these two numbers.
        // The sum is written out because TotalBytes is computed from these two columns and no
        // column holds it.
        var withData = query.Where(d => (d.CacheHitBytes + d.CacheMissBytes) > 0);
        long totalBytes = await withData.SumAsync(d => d.CacheHitBytes + d.CacheMissBytes, cancellationToken);
        int totalSessions = await withData.CountAsync(cancellationToken);
        var totalDuration = (periodEnd - periodStart).TotalSeconds;

        return Ok(new SpeedHistorySnapshot
        {
            PeriodStartUtc = periodStart,
            PeriodEndUtc = periodEnd,
            PeriodMinutes = minutes,
            TotalBytes = totalBytes,
            AverageBytesPerSecond = totalDuration > 0 ? totalBytes / totalDuration : 0,
            TotalSessions = totalSessions
        });
    }
}
