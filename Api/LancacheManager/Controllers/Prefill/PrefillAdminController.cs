// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Middleware;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Controllers;

/// <summary>
/// Admin endpoints for managing prefill sessions and prefill user bans.
/// Requires authentication. Terminate, ban and lift change other people's prefill, so a user-role
/// account is refused them; it ends its own prefill from the prefill panel.
/// </summary>
[ApiController]
[Route("api/prefill-admin")]
[Authorize]
public class PrefillAdminController : ControllerBase
{
    private readonly PrefillSessionService _sessionService;
    private readonly SteamDaemonService _steamDaemonService;
    private readonly EpicPrefillDaemonService _epicDaemonService;
    private readonly BattleNetDaemonService _battleNetDaemonService;
    private readonly RiotDaemonService _riotDaemonService;
    private readonly XboxPrefillDaemonService _xboxDaemonService;
    private readonly PrefillCacheService _cacheService;
    private readonly ISignalRNotificationService _notifications;
    private readonly ILogger<PrefillAdminController> _logger;

    public PrefillAdminController(
        PrefillSessionService sessionService,
        SteamDaemonService steamDaemonService,
        EpicPrefillDaemonService epicDaemonService,
        BattleNetDaemonService battleNetDaemonService,
        RiotDaemonService riotDaemonService,
        XboxPrefillDaemonService xboxDaemonService,
        PrefillCacheService cacheService,
        ISignalRNotificationService notifications,
        ILogger<PrefillAdminController> logger)
    {
        _sessionService = sessionService;
        _steamDaemonService = steamDaemonService;
        _epicDaemonService = epicDaemonService;
        _battleNetDaemonService = battleNetDaemonService;
        _riotDaemonService = riotDaemonService;
        _xboxDaemonService = xboxDaemonService;
        _cacheService = cacheService;
        _notifications = notifications;
        _logger = logger;
    }

    /// <summary>
    /// Builds the answer to a new ban.
    /// </summary>
    private static BannedPrefillUserDto ToBanDto(BannedPrefillUser ban) => new()
    {
        Id = ban.Id,
        Username = ban.Username,
        BanReason = ban.BanReason,
        BannedBySessionId = TryParseGuid(ban.BannedBySessionId),
        BannedAtUtc = ban.BannedAtUtc,
        BannedBy = ban.BannedBy,
        IsLifted = ban.IsLifted,
        IsActive = !ban.IsLifted
    };

    /// <summary>
    /// Parses a session id string to Guid, returning null for null/empty/invalid values.
    /// Used at the entity/DTO boundary for fields that legacy-store UserSession.Id as string.
    /// </summary>
    private static Guid? TryParseGuid(string? value)
        => Guid.TryParse(value, out var guid) ? guid : null;

    #region Session Management

    /// <summary>
    /// Gets all prefill sessions (paginated) the caller may see. The owner gets every session, an
    /// administrator gets every session but the owner's, and a user gets only their own plus
    /// always-on containers without the game account name.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("sessions")]
    [ProducesResponseType(typeof(PrefillSessionsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<PrefillSessionsResponse>> GetSessionsAsync(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? status = null,
        [FromQuery] string? platform = null,
        CancellationToken cancellationToken = default)
    {
        UserSession? caller = HttpContext.GetUserSession();
        VisibleAccounts visible = await _sessionService.VisibleAccountsAsync(caller, cancellationToken);
        var (sessions, totalCount) = await _sessionService.GetSessionsAsync(caller, page, pageSize, status, platform, cancellationToken);

        // Also get in-memory sessions for live data from all services
        var steamSessions = _steamDaemonService.GetAllSessions(includeTerminating: true);
        var epicSessions = _epicDaemonService.GetAllSessions(includeTerminating: true);
        var battleNetSessions = _battleNetDaemonService.GetAllSessions(includeTerminating: true);
        var riotSessions = _riotDaemonService.GetAllSessions(includeTerminating: true);
        var xboxSessions = _xboxDaemonService.GetAllSessions(includeTerminating: true);
        var liveSessions = steamSessions.Concat(epicSessions).Concat(battleNetSessions).Concat(riotSessions).Concat(xboxSessions).ToList();

        // Enrich DB sessions with live data.
        // DaemonSession.Id is a 16-char daemon-local id (string); PrefillSession.SessionId is a Guid.
        // Compare via their canonical string forms so matching remains consistent.
        List<PrefillSessionDto> enrichedSessions = sessions.Select(s =>
        {
            DaemonSession? liveSession = liveSessions.FirstOrDefault(ls => ls.Id == s.SessionId);
            PrefillSessionDto sessionRow = PrefillSessionDto.FromEntity(s, liveSession);
            if (visible.OwnAccountId is not null && sessionRow.IsPersistent)
            {
                sessionRow.Username = null;
                sessionRow.AccountUsername = null;
            }
            return sessionRow;
        }).ToList();

        var (lastCacheIp, lastCacheIpSource) = GetLastPrefillCacheRouting();

        return Ok(new PrefillSessionsResponse
        {
            Sessions = enrichedSessions,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            LastPrefillCacheIp = lastCacheIp,
            LastPrefillCacheIpSource = lastCacheIpSource
        });
    }

    /// <summary>
    /// Most recent LANCACHE_IP injection across the five daemon services. All services resolve
    /// through the same shared locator, so any recorded value is representative; a service that
    /// found an IP wins over one that only recorded a source with no IP.
    /// </summary>
    private (string? Ip, string? Source) GetLastPrefillCacheRouting()
    {
        var services = GetDaemons();

        var withIp = services.FirstOrDefault(s => s.LastInjectedLancacheIp != null);
        if (withIp != null)
        {
            return (withIp.LastInjectedLancacheIp, withIp.LastLancacheIpSource);
        }

        var attempted = services.FirstOrDefault(s => s.LastLancacheIpSource != null);
        return (null, attempted?.LastLancacheIpSource);
    }

    /// <summary>
    /// Gets all currently active (in-memory) sessions the caller may see. The owner gets every
    /// session, an administrator gets every session but the owner's, and a user gets only their own
    /// (including a live session whose stored row has not been written yet) plus always-on
    /// containers without the game account name.
    /// </summary>
    /// <remarks>
    /// <see cref="DaemonSessionDto.UserId"/> is the auth session that created the container, so this
    /// list uses the same visibility rule as the session list.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("sessions/active")]
    [ProducesResponseType(typeof(List<DaemonSessionDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<DaemonSessionDto>>> GetActiveSessionsAsync(CancellationToken cancellationToken = default)
    {
        UserSession? caller = HttpContext.GetUserSession();
        VisibleAccounts visibleAccounts = await _sessionService.VisibleAccountsAsync(caller, cancellationToken);
        List<DaemonSession> sessions = GetDaemons().SelectMany(daemon => daemon.GetAllSessions(includeTerminating: true))
            .ToList();

        var visible = new List<DaemonSessionDto>();
        foreach (DaemonSession session in sessions)
        {
            bool canSee = await _sessionService.CallerMaySeeSessionAsync(caller, session.Id, cancellationToken)
                || (visibleAccounts.OwnAccountId is not null && caller is not null && session.UserId == caller.Id);
            if (!canSee)
            {
                continue;
            }

            DaemonSessionDto sessionSnapshot = DaemonSessionDto.FromSession(session);
            visible.Add(visibleAccounts.OwnAccountId is not null && sessionSnapshot.IsPersistent ? sessionSnapshot.WithoutAccount() : sessionSnapshot);
        }

        return Ok(visible);
    }

    /// <summary>
    /// Gets prefill history for a specific session. A session an account the caller may not see started
    /// answers as one that does not exist.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("sessions/{sessionId}/history")]
    [ProducesResponseType(typeof(List<PrefillHistoryEntryDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<PrefillHistoryEntryDto>>> GetSessionHistoryAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (!await _sessionService.CallerMaySeeSessionAsync(HttpContext.GetUserSession(), sessionId, cancellationToken))
        {
            return NotFound(ApiResponse.NotFound("Session"));
        }

        var history = await _sessionService.GetHistoryAsync(sessionId, cancellationToken);

        return Ok(history.Select(h => new PrefillHistoryEntryDto
        {
            Id = h.Id,
            SessionId = h.SessionId.ToString(),
            AppId = h.AppId,
            AppName = h.AppName,
            StartedAtUtc = h.StartedAtUtc,
            CompletedAtUtc = h.CompletedAtUtc,
            BytesDownloaded = h.BytesDownloaded,
            TotalBytes = h.TotalBytes,
            Status = h.Status.ToString(),
            ErrorMessage = h.ErrorMessage,
            Reason = h.Reason
        }).ToList());
    }

    /// <summary>
    /// Terminates a specific session.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("sessions/{sessionId}/terminate")]
    [ProducesResponseType(typeof(MessageOnlyResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageOnlyResponse>> TerminateAsync(
        string sessionId,
        [FromBody] TerminateSessionRequest? request = null)
    {
        if (!await _sessionService.CallerMaySeeSessionAsync(HttpContext.GetUserSession(), sessionId))
            return NotFound(ApiResponse.NotFound("Session"));
        var adminSessionId = HttpContext.GetRequiredSessionId();
        var reason = request?.Reason ?? "Terminated by admin";
        var target = GetDaemons().SelectMany(daemon => daemon.GetAllSessions(includeTerminating: true))
            .FirstOrDefault(session => session.Id == sessionId);
        var history = target == null ? await _sessionService.GetSessionAsync(sessionId) : null;
        if ((target != null && !PrefillSessionService.IsTerminatableByAdmin(target))
            || (history != null && !PrefillSessionService.IsTerminatableByAdmin(history)))
            return BadRequest(ApiResponse.Error("This session belongs to a persistent container. Stop it from Management > Schedules instead."));
        var owner = target?.IsTemporary == true ? target.UserId : history?.CreatedBySessionId;
        var guest = owner.HasValue ? await _sessionService.GetGuestSessionAsync(owner.Value) : null;
        if (guest != null)
            PrefillDaemonServiceBase.GuestGate.EnterStop(guest.Id);
        try
        {
            var stopped = guest != null
                ? await PrefillDaemonServiceBase.TerminateGuestSessionsAsync(GetDaemons(), guest.Id, reason,
                    PrefillDaemonServiceBase.StoppedByAdminReasonKey, adminSessionId.ToString())
                : await StopSessionAsync(sessionId, reason, PrefillDaemonServiceBase.StoppedByAdminReasonKey,
                    request?.Force ?? false, adminSessionId.ToString());
            if (!stopped.Success)
            {
                var error = ApiResponse.Error("Prefill cleanup is incomplete. Retry this action.",
                    $"{stopped.FailedSessions} sessions and {stopped.PendingStarts} starts still require cleanup.");
                error.StatusCode = StatusCodes.Status503ServiceUnavailable;
                error.StageKey = "errors.prefill.cleanupIncomplete";
                return StatusCode(StatusCodes.Status503ServiceUnavailable, error);
            }
            return Ok(new MessageOnlyResponse { Message = "Session terminated" });
        }
        finally { if (guest != null) PrefillDaemonServiceBase.GuestGate.ExitStop(guest.Id); }
    }

    private PrefillDaemonServiceBase[] GetDaemons() =>
        PrefillDaemonServiceBase.ResolveAllDaemons(HttpContext.RequestServices).ToArray();

    private async Task<GuestPrefillStopResult> StopSessionAsync(string sessionId, string reason, string reasonKey, bool force, string terminatedBy)
    {
        var stops = GetDaemons().Select(daemon => daemon.TerminateSessionAsync(sessionId, reason, force, terminatedBy,
            reasonKey: reasonKey)).ToArray();
        try { await Task.WhenAll(stops); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Session {SessionId} cleanup is incomplete; unfinished stages remain available for retry", sessionId);
        }
        return new GuestPrefillStopResult(stops.Count(stop => !stop.IsCompletedSuccessfully), 0);
    }

    /// <summary>
    /// The sessions of one daemon service this caller may both see and tear down.
    /// </summary>
    /// <remarks>
    /// Persistent containers are excluded: they have their own stop path
    /// (PersistentPrefillController.StopAsync) and must survive a guest "end all sessions" sweep.
    /// A session the caller may not see is excluded on the session list's rule.
    /// </remarks>
    private async Task<List<DaemonSession>> TerminatableByCallerAsync(
        PrefillDaemonServiceBase service,
        UserSession? caller)
    {
        var terminatable = new List<DaemonSession>();
        foreach (var session in service.GetAllSessions(includeTerminating: true).Where(PrefillSessionService.IsTerminatableByAdmin))
        {
            if (await _sessionService.CallerMaySeeSessionAsync(caller, session.Id))
            {
                terminatable.Add(session);
            }
        }

        return terminatable;
    }

    /// <summary>
    /// Terminates all active sessions, less the ones an account the caller may not see started.
    /// </summary>
    /// <remarks>
    /// The count in the reply is of the sessions this caller could see, so a sweep by a second
    /// administrator cannot report that a withheld session was there.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("sessions/terminate-all")]
    [ProducesResponseType(typeof(TerminatedSessionsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<TerminatedSessionsResponse>> TerminateAllAsync([FromBody] TerminateSessionRequest? request = null)
    {
        var caller = HttpContext.GetUserSession();
        var adminSessionId = HttpContext.GetRequiredSessionId();
        var adminSessionIdString = adminSessionId.ToString();
        var reason = request?.Reason ?? "All sessions terminated by admin";
        var force = request?.Force ?? true;

        var steamSessions = await TerminatableByCallerAsync(_steamDaemonService, caller);
        var epicSessions = await TerminatableByCallerAsync(_epicDaemonService, caller);
        var battleNetSessions = await TerminatableByCallerAsync(_battleNetDaemonService, caller);
        var riotSessions = await TerminatableByCallerAsync(_riotDaemonService, caller);
        var xboxSessions = await TerminatableByCallerAsync(_xboxDaemonService, caller);
        var count = steamSessions.Count
            + epicSessions.Count
            + battleNetSessions.Count
            + riotSessions.Count
            + xboxSessions.Count;

        _logger.LogWarning("Admin session {AdminId} terminating all {Count} non-persistent sessions: {Reason}",
            adminSessionId, count, reason);

        const string reasonKey = PrefillDaemonServiceBase.StoppedByAdminReasonKey;
        var stops = steamSessions.Select(session => _steamDaemonService.TerminateSessionAsync(session.Id, reason, force, adminSessionIdString, reasonKey: reasonKey))
            .Concat(epicSessions.Select(session => _epicDaemonService.TerminateSessionAsync(session.Id, reason, force, adminSessionIdString, reasonKey: reasonKey)))
            .Concat(battleNetSessions.Select(session => _battleNetDaemonService.TerminateSessionAsync(session.Id, reason, force, adminSessionIdString, reasonKey: reasonKey)))
            .Concat(riotSessions.Select(session => _riotDaemonService.TerminateSessionAsync(session.Id, reason, force, adminSessionIdString, reasonKey: reasonKey)))
            .Concat(xboxSessions.Select(session => _xboxDaemonService.TerminateSessionAsync(session.Id, reason, force, adminSessionIdString, reasonKey: reasonKey)))
            .ToArray();
        try { await Task.WhenAll(stops); }
        catch (Exception)
        {
            var failed = stops.Count(stop => !stop.IsCompletedSuccessfully);
            var error = ApiResponse.Error("Some prefill sessions could not be terminated. Retry this action.",
                $"{count - failed} sessions terminated; {failed} sessions still require cleanup.");
            error.StatusCode = StatusCodes.Status503ServiceUnavailable;
            error.StageKey = "errors.prefill.terminateAllIncomplete";
            return StatusCode(StatusCodes.Status503ServiceUnavailable, error);
        }

        return Ok(new TerminatedSessionsResponse { Count = count });
    }

    #endregion

    #region Ban Management

    /// <summary>
    /// Gets all active bans. The owner gets every ban, an administrator gets every ban without the
    /// owner's acting session id, and a user gets an empty list.
    /// </summary>
    /// <remarks>
    /// For administrators a ban is a shared moderation record, so every row is answered and only
    /// <see cref="BannedPrefillUserDto.BannedBySessionId"/> is withheld when it belongs to the owner.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("bans")]
    [ProducesResponseType(typeof(List<BannedPrefillUserDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<BannedPrefillUserDto>>> GetBansAsync([FromQuery] bool includeLifted = false, CancellationToken cancellationToken = default)
    {
        UserSession? caller = HttpContext.GetUserSession();
        VisibleAccounts visible = await _sessionService.VisibleAccountsAsync(caller, cancellationToken);
        if (visible.OwnAccountId is not null)
        {
            return Ok(new List<BannedPrefillUserDto>());
        }

        var bans = includeLifted
            ? await _sessionService.GetAllBansAsync(cancellationToken)
            : await _sessionService.GetActiveBansAsync(cancellationToken);

        var hiddenSessionIds = await _sessionService.HiddenSessionIdsAsync(caller, cancellationToken);

        return Ok(bans.Select(b => new BannedPrefillUserDto
        {
            Id = b.Id,
            Username = b.Username,
            BanReason = b.BanReason,
            BannedBySessionId = TryParseGuid(b.BannedBySessionId) is { } bannedBySessionId
                && !hiddenSessionIds.Contains(bannedBySessionId)
                    ? bannedBySessionId
                    : null,
            BannedAtUtc = b.BannedAtUtc,
            BannedBy = b.BannedBy,
            IsLifted = b.IsLifted,
            LiftedAtUtc = b.LiftedAtUtc,
            LiftedBy = b.LiftedBy,
            IsActive = !b.IsLifted
        }).ToList());
    }

    /// <summary>
    /// Bans a prefill user by session ID.
    /// </summary>
    /// <remarks>
    /// Looks up the person and the username from the session and ends every prefill they run. A session an
    /// account the caller may not see started answers as one that does not exist, so the ban cannot be used to confirm it is there.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("bans/by-session/{sessionId}")]
    [ProducesResponseType(typeof(BannedPrefillUserDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<BannedPrefillUserDto>> BanBySessionAsync(
        string sessionId,
        [FromBody] BanRequest request)
    {
        if (!await _sessionService.CallerMaySeeSessionAsync(HttpContext.GetUserSession(), sessionId))
            return NotFound(ApiResponse.NotFound("Session"));
        var adminSessionId = HttpContext.GetRequiredSessionId().ToString();
        var target = GetDaemons().SelectMany(daemon => daemon.GetAllSessions(includeTerminating: true))
            .FirstOrDefault(session => session.Id == sessionId);
        var history = target == null ? await _sessionService.GetSessionAsync(sessionId) : null;
        if ((target != null && !PrefillSessionService.IsTerminatableByAdmin(target))
            || (history != null && !PrefillSessionService.IsTerminatableByAdmin(history)))
            return BadRequest(ApiResponse.Error("This session belongs to a persistent container. Stop it from Management > Schedules instead."));
        var owner = target?.IsTemporary == true ? target.UserId : history?.CreatedBySessionId;
        var guest = owner.HasValue ? await _sessionService.GetGuestSessionAsync(owner.Value) : null;
        if (guest != null)
            PrefillDaemonServiceBase.GuestGate.EnterStop(guest.Id);
        var cleanup = guest != null
            ? PrefillDaemonServiceBase.TerminateGuestSessionsAsync(GetDaemons(), guest.Id, "Banned by admin",
                PrefillDaemonServiceBase.BannedReasonKey, adminSessionId)
            : Task.FromResult(new GuestPrefillStopResult(0, 0));
        try
        {
            BannedPrefillUser? ban = await _sessionService.BanUserBySessionAsync(sessionId, request.Reason, adminSessionId);
            if (ban == null)
                return BadRequest(ApiResponse.Error("Could not ban user - session not found or has no identity to ban."));
            // The ban is stored whether or not the stop succeeds, so it is announced before the stop's result is
            // read. The stop starts first, so a window that is slow to read the push does not hold it up.
            Task<GuestPrefillStopResult> stopping = guest != null
                ? cleanup
                : StopSessionAsync(sessionId, "Banned by admin", PrefillDaemonServiceBase.BannedReasonKey,
                    force: true, adminSessionId);
            Task<int> stoppingOthers = KickBannedSessionsAsync();
            await _notifications.NotifyAdminAsync(SignalREvents.PrefillBansChanged);
            GuestPrefillStopResult stopped = await stopping;
            return BanAnswer(ban, new GuestPrefillStopResult(stopped.FailedSessions + await stoppingOthers, stopped.PendingStarts));
        }
        finally
        {
            try { await cleanup; }
            finally { if (guest != null) PrefillDaemonServiceBase.GuestGate.ExitStop(guest.Id); }
        }
    }

    // Ends what a banned person or username still runs on every service and returns how many sessions could not be ended.
    private async Task<int> KickBannedSessionsAsync() =>
        (await Task.WhenAll(GetDaemons().Select(daemon => daemon.KickBannedSessionsAsync()))).Sum();

    private ActionResult<BannedPrefillUserDto> BanAnswer(BannedPrefillUser ban, GuestPrefillStopResult stopped)
    {
        if (stopped.Success)
            return Ok(ToBanDto(ban));

        ErrorResponse error = ApiResponse.Error("The ban was saved, but prefill cleanup is incomplete. Retry this action.",
            $"{stopped.FailedSessions} sessions and {stopped.PendingStarts} starts still require cleanup.");
        error.StatusCode = StatusCodes.Status503ServiceUnavailable;
        error.StageKey = "errors.prefill.banSavedCleanupIncomplete";
        return StatusCode(StatusCodes.Status503ServiceUnavailable, error);
    }

    /// <summary>
    /// Bans a prefill user by username and ends the prefills that username runs.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("bans")]
    [ProducesResponseType(typeof(BannedPrefillUserDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<BannedPrefillUserDto>> BanByUsernameAsync([FromBody] BanByUsernameRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Username))
        {
            return BadRequest(ApiResponse.Required("Username"));
        }

        var adminSessionId = HttpContext.GetRequiredSessionId();
        var adminSessionIdString = adminSessionId.ToString();

        BannedPrefillUser ban = await _sessionService.BanUserAsync(
            request.Username,
            request.Reason,
            request.SessionId?.ToString(),
            adminSessionIdString);

        _logger.LogWarning("Admin session {AdminId} banned prefill user {Username}. Reason: {Reason}",
            adminSessionId, ban.Username, request.Reason);

        Task<int> stopping = KickBannedSessionsAsync();
        await _notifications.NotifyAdminAsync(SignalREvents.PrefillBansChanged);

        return BanAnswer(ban, new GuestPrefillStopResult(await stopping, PendingStarts: 0));
    }

    /// <summary>
    /// Lifts a ban.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpPost("bans/{banId}/lift")]
    [ProducesResponseType(typeof(MessageOnlyResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageOnlyResponse>> LiftBanAsync(long banId)
    {
        var adminSessionId = HttpContext.GetRequiredSessionId();
        var adminSessionIdString = adminSessionId.ToString();

        var ban = await _sessionService.LiftBanAsync(banId, adminSessionIdString);

        if (ban == null)
        {
            return NotFound(ApiResponse.Error("Ban not found or already lifted"));
        }

        _logger.LogInformation("Admin session {AdminId} lifted ban {BanId}", adminSessionId, banId);

        await _notifications.NotifyAdminAsync(SignalREvents.PrefillBansChanged);

        return Ok(new MessageOnlyResponse { Message = "Ban lifted" });
    }

    #endregion

    #region Prefill Cache

    /// <summary>
    /// Gets all cached apps with their cache timestamps.
    /// </summary>
    [Authorize(Policy = "AnyPrefillAccess")]
    [HttpGet("cache")]
    [ProducesResponseType(typeof(List<CachedAppDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<CachedAppDto>>> GetCachedAppsAsync([FromQuery] PrefillPlatform? service, CancellationToken cancellationToken = default)
    {
        if (!service.HasValue || !Enum.IsDefined(service.Value))
        {
            return BadRequest(ApiResponse.Error("A valid prefill service is required"));
        }
        List<CachedAppInfo> apps = await _cacheService.GetCachedAppsAsync(service.Value, cancellationToken);

        return Ok(apps.Select(a => new CachedAppDto
        {
            AppId = a.AppId,
            AppName = a.AppName,
            DepotCount = a.DepotCount,
            TotalBytes = a.TotalBytes,
            CachedAtUtc = a.CachedAtUtc
        }).ToList());
    }

    /// <summary>
    /// Clears the entire prefill cache.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpDelete("cache")]
    [ProducesResponseType(typeof(MessageOnlyResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageOnlyResponse>> ClearAllCacheAsync([FromQuery] PrefillPlatform? service)
    {
        if (!service.HasValue || !Enum.IsDefined(service.Value))
        {
            return BadRequest(ApiResponse.Error("A valid prefill service is required"));
        }
        var removed = await _cacheService.ClearAllCacheAsync(service.Value);
        _logger.LogInformation("Entire prefill cache cleared by session {SessionId}", HttpContext.GetRequiredSessionId());
        if (removed.RemovedApps + removed.RemovedDepots > 0)
        {
            await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
        }
        return Ok(new MessageOnlyResponse { Message = "Prefill cache cleared" });
    }

    /// <summary>
    /// Clears the prefill cache for a single app so its next prefill downloads it again.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpDelete("cache/{appId}")]
    [ProducesResponseType(typeof(PrefillCacheRemovalResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<PrefillCacheRemovalResponse>> ClearAppCacheAsync(string appId, [FromQuery] PrefillPlatform? service)
    {
        if (!service.HasValue || !Enum.IsDefined(service.Value))
        {
            return BadRequest(ApiResponse.Error("A valid prefill service is required"));
        }
        var (removedApps, removedDepots) = await _cacheService.ClearAppCacheAsync(service.Value, appId);
        _logger.LogInformation("Prefill cache cleared for app {AppId} ({Count} depots) by session {SessionId}", appId, removedDepots, HttpContext.GetRequiredSessionId());
        if (removedApps + removedDepots > 0)
        {
            await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
        }
        return Ok(new PrefillCacheRemovalResponse
        {
            Message = $"Prefill cache cleared for app {appId}",
            RemovedDepots = removedDepots,
            RemovedApps = removedApps
        });
    }

    #endregion
}


