// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Middleware;
using LancacheManager.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Controllers.Base;

/// <summary>
/// Abstract base controller for daemon session endpoints.
/// Provides the shared sign-in, owned-games, cache-status, selected-apps, prefill, run and end-session
/// REST endpoints for every daemon controller. Session creation is served by the prefill hub, and the
/// admin active-session list by <c>PrefillAdminController.GetActiveSessions</c>, so this class does not
/// route them.
/// Subclasses provide the route prefix and platform-specific thread limit resolution.
/// </summary>
/// <typeparam name="TService">The concrete daemon service type (must extend PrefillDaemonServiceBase)</typeparam>
[ApiController]
public abstract class DaemonControllerBase<TService> : ControllerBase
    where TService : PrefillDaemonServiceBase
{
    protected readonly TService _daemonService;
    protected readonly ILogger _logger;
    protected readonly StateService _stateService;
    protected readonly UserPreferencesService _userPreferencesService;

    /// <summary>
    /// Platform display name used in log messages (e.g., "Steam" or "Epic").
    /// </summary>
    protected readonly string _platformName;

    protected DaemonControllerBase(
        TService daemonService,
        ILogger logger,
        StateService stateService,
        UserPreferencesService userPreferencesService,
        string platformName)
    {
        _daemonService = daemonService;
        _logger = logger;
        _stateService = stateService;
        _userPreferencesService = userPreferencesService;
        _platformName = platformName;
    }

    /// <summary>
    /// Resolves the effective thread limit for the given user session.
    /// Returns null for admin users (no limit).
    /// </summary>
    protected abstract int? ResolveThreadLimit(UserSession session);

    /// <summary>
    /// Lists the games owned by the logged-in session, for the prefill picker.
    /// </summary>
    /// <remarks>
    /// The list comes from the daemon rather than a local catalog, so it reflects what
    /// that account can actually download.
    /// </remarks>
    [HttpGet("sessions/{sessionId}/games")]
    [ProducesResponseType(typeof(List<OwnedGame>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<OwnedGame>>> GetOwnedGamesAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var ownershipResult = ValidateSessionOwnership(sessionId);
        if (ownershipResult != null)
        {
            return ownershipResult;
        }

        List<OwnedGame> games = await _daemonService.GetOwnedGamesAsync(sessionId, cancellationToken);
        return Ok(games);
    }

    /// <summary>
    /// Splits the requested apps into up-to-date and stale groups.
    /// </summary>
    /// <remarks>
    /// This lets the picker show what a prefill would actually download. App ids are passed
    /// in the request body rather than the query string because a full selection is far too long for a URL.
    /// </remarks>
    [HttpPost("sessions/{sessionId}/cache-status")]
    [ProducesResponseType(typeof(PrefillCacheStatusResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<PrefillCacheStatusResponse>> GetCacheStatusAsync(string sessionId, [FromBody] PrefillCacheStatusRequest request, CancellationToken cancellationToken = default)
    {
        var ownershipResult = ValidateSessionOwnership(sessionId);
        if (ownershipResult != null)
        {
            return ownershipResult;
        }

        if (request.AppIds == null || request.AppIds.Count == 0)
        {
            return BadRequest(ApiResponse.Error("No app IDs provided"));
        }

        var expiresAtUtc = _daemonService.CacheStatusClock.GetUtcNow().AddSeconds(120);
        var status = await _daemonService.GetCacheStatusAsync(
            sessionId,
            request.AppIds,
            expiresAtUtc,
            request.OperatingSystems,
            cancellationToken);
        var normalized = status.Normalize(request.AppIds);
        var (upToDate, outdated, unknown) = normalized.ResolveAppIds(request.AppIds);

        return Ok(new PrefillCacheStatusResponse
        {
            Apps = normalized.Apps,
            UpToDateAppIds = upToDate,
            OutdatedAppIds = outdated,
            UnknownAppIds = unknown,
            Message = normalized.Message
        });
    }

    /// <summary>
    /// Stores which apps the next prefill should cover.
    /// </summary>
    /// <remarks>
    /// An empty list is the picker's "clear selection" action and is accepted; only a missing
    /// list is rejected, so clearing a selection never has to be expressed as a delete.
    /// </remarks>
    [HttpPost("sessions/{sessionId}/selected-apps")]
    [ProducesResponseType(typeof(SelectedAppsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult> SetSelectedAppsAsync(string sessionId, [FromBody] SetSelectedAppsRequest request)
    {
        var ownershipResult = ValidateSessionOwnership(sessionId);
        if (ownershipResult != null)
        {
            return ownershipResult;
        }

        if (request.AppIds == null)
        {
            return BadRequest(ApiResponse.Required("AppIds"));
        }

        await _daemonService.SetSelectedAppsAsync(sessionId, request.AppIds);
        return Ok(new SelectedAppsResponse { Message = "Apps selected", Count = request.AppIds.Count });
    }

    /// <summary>
    /// Starts a prefill for the session's current selection and returns when the daemon accepts the run.
    /// </summary>
    /// <remarks>
    /// The response carries the run id and its accepted state, not the finished outcome; progress and the
    /// outcome arrive over the hub. A prefill that is already in flight for this session comes back as
    /// 409 Conflict instead of starting a second one.
    /// </remarks>
    [HttpPost("sessions/{sessionId}/prefill")]
    [ProducesResponseType(typeof(PrefillResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<PrefillResult>> StartPrefillAsync(string sessionId, [FromBody] StartPrefillRequest? request, CancellationToken cancellationToken = default)
    {
        var ownershipResult = ValidateSessionOwnership(sessionId);
        if (ownershipResult != null)
        {
            return ownershipResult;
        }

        // Enforce thread limit for guest users: a picked value is capped here, and Auto stays Auto with the limit as
        // its cap, so it shares the budget with the other runs and never goes above the limit.
        var userSession = HttpContext.GetUserSession();
        int? threadLimit = null;
        if (userSession != null)
        {
            threadLimit = ResolveThreadLimit(userSession);
            if (threadLimit.HasValue && request?.MaxConcurrency is int picked)
                request.MaxConcurrency = Math.Min(picked, threadLimit.Value);
        }

        PrefillDownloadMode.RefuseUnknown(request?.Mode);
        // Only an admin picks the download mode (the defaults route refuses anyone else), so any other caller's run
        // takes the stored one. A request with no session keeps its pick, as it keeps its thread choice above.
        var mode = userSession is { SessionType: not SessionType.Admin } ? null : request?.Mode;

        _logger.LogInformation("Starting {Platform} prefill for session {SessionId}", _platformName, sessionId);

        try
        {
            var result = await _daemonService.PrefillAsync(
                sessionId,
                all: request?.All ?? false,
                recent: request?.Recent ?? false,
                recentlyPurchased: request?.RecentlyPurchased ?? false,
                top: request?.Top,
                force: request?.Force ?? false,
                operatingSystems: request?.OperatingSystems,
                maxConcurrency: request?.MaxConcurrency, appIds: request?.AppIds,
                cancellationToken: cancellationToken,
                autoConcurrencyCap: threadLimit, mode: mode);

            if (result.RequiresLogin)
            {
                throw new ValidationException("Log in before downloading.")
                {
                    StageKey = "management.schedules.services.scheduledPrefill.config.persistentContainer.downloadRequiresAuth"
                };
            }

            if (!result.Success)
            {
                throw new ServiceUnavailableException("The container could not start the prefill. Try again.")
                {
                    StageKey = "errors.prefill.startUnavailable"
                };
            }

            return Ok(result);
        }
        catch (PrefillAlreadyRunningException ex)
        {
            // A prefill is already in flight for this session (local start guard OR the daemon's
            // "already in progress" rejection). Surface as 409 Conflict, not a 500. ex.Message is
            // developer-authored on this exception type (never raw framework/internal text), so
            // it is safe to surface via the canonical ApiResponse factory.
            _logger.LogInformation("{Platform} prefill rejected for session {SessionId}: {Message}",
                _platformName, sessionId, ex.Message);
            throw new ConflictException(ex.Message) { StageKey = "prefill.log.alreadyRunning" };
        }
    }

    /// <summary>
    /// Builds the daemon service status shown on a platform's management card.
    /// </summary>
    /// <remarks>
    /// This is shared by every daemon controller but routed only by the platforms whose card
    /// polls it over REST, so it is not an action here; a controller that needs the route
    /// declares its own <c>status</c> action and calls this one.
    /// </remarks>
    protected ActionResult GetStatus()
    {
        var sessions = _daemonService.GetAllSessions().ToList();

        return Ok(new
        {
            dockerAvailable = _daemonService.IsDockerAvailable,
            activeSessions = sessions.Count,
            // Authenticated session count lets login-required daemon cards (e.g. Xbox) reflect a
            // logged-in state and swap/hide their login control, rather than always showing "Login".
            authenticatedSessions = sessions.Count(s => s.AuthState == DaemonAuthState.Authenticated),
            maxSessionsPerUser = 1,
            sessionTimeoutMinutes = 120
        });
    }

    [HttpGet("sessions/{sessionId}/runs")]
    public ActionResult<IReadOnlyList<DaemonRunStatus>> GetRuns(string sessionId)
    {
        var ownershipResult = ValidateSessionOwnership(sessionId);
        if (ownershipResult is not null) return ownershipResult;
        return Ok(_daemonService.GetRuns(sessionId));
    }

    [HttpPost("sessions/{sessionId}/runs/{runId:guid}/cancel")]
    public async Task<ActionResult> CancelPrefillRunAsync(string sessionId, Guid runId)
    {
        var ownershipResult = ValidateSessionOwnership(sessionId);
        if (ownershipResult is not null) return ownershipResult;
        await PrefillDaemonServiceBase.RunCancelPrefillAsync(
            () => _daemonService.CancelPrefillRunAsync(sessionId, runId, false),
            sessionId,
            _logger,
            CancellationToken.None);
        return Ok();
    }

    /// <summary>
    /// Ends a reconnecting prefill run on the session.
    /// </summary>
    [HttpPost("sessions/{sessionId}/runs/{runId:guid}/end-reconnecting")]
    public async Task<ActionResult> EndReconnectingRunAsync(string sessionId, Guid runId)
    {
        ActionResult? ownershipResult = ValidateSessionOwnership(sessionId);
        if (ownershipResult is not null) return ownershipResult;
        if (!await _daemonService.EndReconnectingRunAsync(sessionId, runId)) throw new DaemonCommandException();
        return Ok();
    }

    /// <summary>
    /// Ends the session at once and removes its container.
    /// </summary>
    /// <remarks>
    /// A removal the daemon host could not finish answers 503 with the key of the failure, and ending the
    /// session again reruns it. A session that has ended answers 404.
    /// </remarks>
    [HttpDelete("sessions/{sessionId}")]
    public async Task<ActionResult> EndSessionAsync(string sessionId)
    {
        // A session whose teardown failed has left the live list, so it is also found among the unfinished teardowns.
        DaemonSession? session = _daemonService.GetAllSessions(includeTerminating: true)
            .FirstOrDefault((DaemonSession candidate) => candidate.Id == sessionId);
        ActionResult? ownershipResult = ValidateSessionOwnership(session);
        if (ownershipResult is not null) return ownershipResult;
        _logger.LogInformation("Force ending {Platform} session {SessionId}", _platformName, sessionId);
        await _daemonService.TerminateSessionAsync(sessionId, "User ended session", force: true,
            reasonKey: PrefillDaemonServiceBase.EndedByUserReasonKey);
        return Ok();
    }

    /// <summary>
    /// Starts or resumes the interactive login flow for the session.
    /// </summary>
    /// <remarks>
    /// Returns the initial credential challenge, or a logged-in status when the daemon needs no
    /// prompt. Refuses a missing or empty <c>loginId</c> so a cancel arriving before dispatch can
    /// identify this request. Takes no request token so a page reload does not end the sign-in.
    /// </remarks>
    [HttpPost("sessions/{sessionId}/login")]
    [ProducesResponseType(typeof(CredentialChallenge), StatusCodes.Status200OK)]
    public async Task<ActionResult<CredentialChallenge>> StartLoginAsync(
        string sessionId,
        [FromBody] SessionLoginRequest request)
    {
        ActionResult? ownershipResult = ValidateSessionOwnership(sessionId);
        if (ownershipResult is not null)
        {
            return ownershipResult;
        }

        if (request.LoginId is null || request.LoginId == Guid.Empty)
        {
            return BadRequest(new ErrorResponse
            {
                Error = "loginId must be a non-empty UUID.",
                StageKey = "errors.prefill.loginIdInvalid"
            });
        }

        DaemonSession session = _daemonService.GetSession(sessionId)!;
        bool loginCommandDispatched = false;
        CredentialChallenge? challenge = await _daemonService.StartPersistentLoginAsync(
            sessionId,
            TimeSpan.FromSeconds(30),
            () => loginCommandDispatched = true,
            HttpContext.GetRequiredSessionId(),
            request.LoginId);

        if (challenge is null)
        {
            (PersistentLoginStatusResponse? loggedIn, ErrorResponse? refusal) =
                await _daemonService.ResolveStartWithoutChallengeAsync(session, loginCommandDispatched);
            if (loggedIn is not null)
            {
                return Ok(loggedIn);
            }

            return BadRequest(refusal);
        }

        challenge.SessionId = session.Id;
        return Ok(challenge);
    }

    /// <summary>
    /// Provides an encrypted credential in response to a login challenge.
    /// </summary>
    /// <remarks>
    /// A credential the daemon rejects as redundant or already resolved logs a warning without the
    /// credential value and still answers 200 so the next challenge tells the page what counts.
    /// </remarks>
    [HttpPost("sessions/{sessionId}/credential")]
    [ProducesResponseType(typeof(MessageOnlyResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageOnlyResponse>> ProvideCredentialAsync(
        string sessionId,
        [FromBody] SessionCredentialRequest request)
    {
        ActionResult? ownershipResult = ValidateSessionOwnership(sessionId);
        if (ownershipResult is not null)
        {
            return ownershipResult;
        }

        if (request.Challenge is null || string.IsNullOrEmpty(request.Credential))
        {
            return BadRequest(new ErrorResponse
            {
                Error = "Challenge and credential is required",
                StageKey = "errors.prefill.credentialRequired"
            });
        }

        try
        {
            await _daemonService.ProvideCredentialAsync(
                sessionId,
                request.Challenge,
                request.Credential);
        }
        catch (DaemonCredentialRejectedException ex)
        {
            _logger.LogWarning(ex,
                "Ignoring rejected {CredentialType} credential for {Platform} session {SessionId} - likely a redundant resend",
                request.Challenge.CredentialType, _platformName, sessionId);
        }

        return Ok(new MessageOnlyResponse { Message = "Credential sent" });
    }

    /// <summary>
    /// Reads the current credential challenge or login state, without waiting.
    /// </summary>
    /// <remarks>
    /// With <c>loginAttempt</c>, answers how that sign-in ended once it ended other than signed in.
    /// Answers 204 when no challenge is open and the session is not logged in.
    /// </remarks>
    [HttpGet("sessions/{sessionId}/challenge")]
    [ProducesResponseType(typeof(CredentialChallenge), StatusCodes.Status200OK)]
    public async Task<ActionResult<CredentialChallenge>> GetChallengeAsync(
        string sessionId,
        [FromQuery] long? loginAttempt = null,
        CancellationToken cancellationToken = default)
    {
        ActionResult? ownershipResult = ValidateSessionOwnership(sessionId);
        if (ownershipResult is not null)
        {
            return ownershipResult;
        }

        DaemonSession session = _daemonService.GetSession(sessionId)!;
        (CredentialChallenge? challenge, PersistentLoginStatusResponse? status) =
            await _daemonService.ReadLoginChallengeAsync(session, loginAttempt, cancellationToken);
        if (status is not null)
        {
            return Ok(status);
        }

        if (challenge is null)
        {
            return NoContent();
        }

        return Ok(challenge);
    }

    /// <summary>
    /// Cancels a pending interactive login and resets auth state.
    /// </summary>
    /// <remarks>
    /// A cancel for an older login attempt or a request that already ended answers 200 without
    /// canceling a newer login.
    /// </remarks>
    [HttpPost("sessions/{sessionId}/cancel-login")]
    [ProducesResponseType(typeof(MessageOnlyResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageOnlyResponse>> CancelLoginAsync(
        string sessionId,
        [FromBody] SessionCancelLoginRequest request)
    {
        ActionResult? ownershipResult = ValidateSessionOwnership(sessionId);
        if (ownershipResult is not null)
        {
            return ownershipResult;
        }

        if (request.LoginId == Guid.Empty || (request.LoginId is null && request.LoginAttempt is null))
        {
            return BadRequest(new ErrorResponse
            {
                Error = "A non-empty loginId or loginAttempt is required.",
                StageKey = "errors.prefill.loginIdentityRequired"
            });
        }

        if (!await _daemonService.CancelLoginAsync(sessionId, request.LoginAttempt, request.LoginId, request.StopReason))
        {
            return Ok(new MessageOnlyResponse { Message = "Login already canceled" });
        }

        return Ok(new MessageOnlyResponse { Message = "Login canceled" });
    }

    /// <summary>
    /// Validates that the current user owns the specified session.
    /// Returns an error ActionResult if validation fails, or null if the session is valid and owned.
    /// </summary>
    protected ActionResult? ValidateSessionOwnership(string sessionId) =>
        ValidateSessionOwnership(_daemonService.GetSession(sessionId));

    /// <summary>
    /// The same check for a session the caller has already looked up; null when none was found.
    /// </summary>
    protected ActionResult? ValidateSessionOwnership(DaemonSession? session)
    {
        var currentSessionId = HttpContext.GetRequiredSessionId();

        if (session == null)
        {
            return NotFound(ApiResponse.NotFound("Session"));
        }

        if (session.IsPersistent || session.UserId != currentSessionId)
        {
            return NotFound(ApiResponse.NotFound("Session"));
        }

        return null;
    }

}
