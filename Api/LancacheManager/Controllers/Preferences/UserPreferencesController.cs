using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using LancacheManager.Models;
using LancacheManager.Core.Services;
using LancacheManager.Core.Interfaces;
using LancacheManager.Middleware;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Filters;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using static LancacheManager.Core.Services.UserPreferencesService;

namespace LancacheManager.Controllers;

/// <summary>
/// RESTful controller for user preferences management.
/// Uses session-based auth via HttpContext.Items["Session"].
/// </summary>
[ApiController]
[Route("api/user-preferences")]
[Authorize]
public class UserPreferencesController : ControllerBase
{
    private readonly ILogger<UserPreferencesController> _logger;
    private readonly UserPreferencesService _preferencesService;
    private readonly ISignalRNotificationService _notifications;
    private readonly SessionService _sessionService;
    private readonly StateService _stateService;
    private readonly IPathResolver _pathResolver;

    // Held across a preference store and the start of its push, here, on the session rate route and around a
    // preferences reset's push, so a session's pushes start in the order its rows were stored; otherwise two
    // saves together can leave a session's windows on the value the server no longer holds. The save never
    // waits for the push to end.
    internal static readonly SemaphoreSlim PreferencesWriteLock = new(1, 1);

    internal Func<Task>? RateLockRead { get; init; }

    public UserPreferencesController(
        ILogger<UserPreferencesController> logger,
        UserPreferencesService preferencesService,
        ISignalRNotificationService notifications,
        SessionService sessionService,
        StateService stateService,
        IPathResolver pathResolver)
    {
        _logger = logger;
        _preferencesService = preferencesService;
        _notifications = notifications;
        _sessionService = sessionService;
        _stateService = stateService;
        _pathResolver = pathResolver;
    }

    /// <summary>
    /// Gets the caller's own preferences via their session, or defaults when no session or no stored
    /// preferences exist yet.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(UserPreferencesDto), StatusCodes.Status200OK)]
    public ActionResult<UserPreferencesDto> GetPreferences()
    {
        var sessionId = GetSessionId();

        if (sessionId == null)
        {
            _logger.LogInformation("No session found, returning default preferences");
            return Ok(UserPreferencesDto.Default());
        }

        var preferences = _preferencesService.GetPreferences(sessionId.Value);
        if (preferences == null)
        {
            _logger.LogInformation("No preferences found for session {SessionId}, returning defaults", sessionId);
            return Ok(UserPreferencesDto.Default());
        }

        return Ok(preferences);
    }

    /// <summary>
    /// Replaces the caller's own preferences.
    /// </summary>
    /// <remarks>
    /// The stored/broadcast values are not always exactly what was sent: clock fields are settled
    /// against each other and an unrecognized refresh rate is dropped. A caller that is not an admin
    /// cannot write the admin-only columns, and the announcement leaves out the thread caps.
    /// </remarks>
    [HttpPut]
    [ProducesResponseType(typeof(MessageResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> SavePreferencesAsync([FromBody] UserPreferencesDto preferences)
    {
        var session = GetSession();
        if (session == null)
        {
            return BadRequest(new MessageResponse { Success = false, Message = "No session found" });
        }

        var sessionId = session.Id;

        // What the server stored is not always what arrived: the clock columns are settled against each
        // other and an unrecognized refresh rate is dropped. Sending the request body on would tell every
        // client the values were taken as written.
        await PreferencesWriteLock.WaitAsync();
        try
        {
            NotFoundObjectResult? missingTheme = RefuseMissingTheme(preferences.SelectedTheme);
            if (missingTheme != null) return missingTheme;

            var stored = await _preferencesService.SavePreferencesAsync(
                sessionId,
                preferences,
                preserveAdminFields: session.SessionType != SessionType.Admin,
                guestRefreshRateLocked: session.SessionType == SessionType.Guest && _stateService.GetGuestRefreshRateLocked());
            if (stored != null)
            {
                await SendUpdatedAsync(sessionId, stored);
                return Ok(MessageResponse.Ok("Preferences saved successfully"));
            }
        }
        finally
        {
            PreferencesWriteLock.Release();
        }

        return StatusCode(500, new MessageResponse { Success = false, Message = "Error saving preferences" });
    }

    /// <summary>
    /// Announces stored preferences to the session's own windows and to the account holders who may see the
    /// session. Call it under <see cref="PreferencesWriteLock"/>.
    /// </summary>
    private async Task SendUpdatedAsync(Guid sessionId, UserPreferencesDto preferences)
    {
        RedactForBroadcast(preferences);
        SessionAudience audience = await _sessionService.GetAudienceAsync(sessionId);
        PushOrder.Send(() => _notifications.NotifySessionAsync(
            SignalREvents.UserPreferencesUpdated, new { sessionId, preferences }, audience));
    }

    /// <summary>
    /// Takes the thread caps off preferences that are about to be announced. The announcement reaches
    /// account holders besides the session it names, and no client reads a cap from it.
    /// The refresh lock and the allowed time formats stay: the named session's own window applies them
    /// from this event, so leaving them out would put that window back on the defaults after its own save.
    /// </summary>
    internal static void RedactForBroadcast(UserPreferencesDto stored)
    {
        stored.SteamMaxThreadCount = null;
        stored.EpicMaxThreadCount = null;
        stored.XboxMaxThreadCount = null;
        stored.BattleNetMaxThreadCount = null;
        stored.RiotMaxThreadCount = null;
    }

    /// <summary>
    /// Updates a single preference by key for the caller's own session.
    /// </summary>
    /// <remarks>
    /// Only an admin may write admin-only keys. <paramref name="saveId"/> is the saving window's id for
    /// this write, copied into the push so that window can tell its own announcement from another writer's.
    /// </remarks>
    [HttpPatch("{key}")]
    [ProducesResponseType(typeof(MessageResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdatePreferenceAsync(
        string key,
        [FromBody] JsonElement value,
        [FromQuery, StringLength(64)] string? saveId = null)
    {
        var session = GetSession();
        if (session == null)
        {
            return BadRequest(new MessageResponse { Success = false, Message = "No session found" });
        }

        var sessionId = session.Id;

        var preferenceKey = PreferenceKeyJsonConverter.ParseFromString(key);
        if (preferenceKey == PreferenceKey.Unknown)
            return BadRequest(new MessageResponse { Success = false, Message = "Invalid preference key" });

        // Only an admin writes the admin-only preference keys, its own lock among them
        if (session.SessionType != SessionType.Admin && UserPreferencesService.IsAdminOnlyKey(preferenceKey))
            return Forbid();

        // The guest and user pages hide their rate picker while the administrator has locked it; this
        // keeps the lock for a request sent without that page.
        if (session.SessionType != SessionType.Admin
            && preferenceKey == PreferenceKey.RefreshRate
            && _preferencesService.IsRefreshRateLocked(
                sessionId, session.SessionType == SessionType.Guest && _stateService.GetGuestRefreshRateLocked()))
            return Forbid();

        if (RateLockRead is not null)
        {
            await RateLockRead();
        }

        // The check above answers the page; the write itself keeps a lock committed after it, and is
        // refused the same way.
        await PreferencesWriteLock.WaitAsync();
        try
        {
            if (preferenceKey == PreferenceKey.SelectedTheme && value.ValueKind == JsonValueKind.String)
            {
                NotFoundObjectResult? missingTheme = RefuseMissingTheme(value.GetString());
                if (missingTheme != null) return missingTheme;
            }

            UserPreferencesDto? preferences;
            try
            {
                preferences = await _preferencesService.UpdatePreferenceAsync(
                    sessionId,
                    preferenceKey,
                    value,
                    preserveAdminFields: session.SessionType != SessionType.Admin,
                    guestRefreshRateLocked: session.SessionType == SessionType.Guest && _stateService.GetGuestRefreshRateLocked());
            }
            catch (ForbiddenException)
            {
                return Forbid();
            }

            if (preferences != null)
            {
                RedactForBroadcast(preferences);
                SessionAudience audience = await _sessionService.GetAudienceAsync(sessionId);
                PushOrder.Send(() => _notifications.NotifySessionAsync(
                    SignalREvents.UserPreferencesUpdated, new { sessionId, preferences, saveId }, audience));
                return Ok(MessageResponse.Ok("Preference updated successfully"));
            }
        }
        finally
        {
            PreferencesWriteLock.Release();
        }

        // A bad key was already rejected at the ParseFromString check above, and a missing session at the
        // top, so the only way the service comes back empty here is that the write itself failed. Saying
        // "invalid preference key" a second time named the one cause that cannot apply, which is what kept
        // a lost concurrent write looking like a client mistake.
        return StatusCode(500, new MessageResponse { Success = false, Message = "Error updating preference" });
    }

    /// <summary>
    /// Writes the three clock preference columns in one go.
    /// </summary>
    /// <remarks>
    /// A literal segment wins over the "{key}" route above, so this reaches the clock write rather
    /// than being read as a preference key.
    /// </remarks>
    [HttpPatch("clock")]
    [ProducesResponseType(typeof(MessageResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateClockPreferencesAsync([FromBody] ClockPreferences clock)
    {
        var session = GetSession();
        if (session == null)
        {
            return BadRequest(new MessageResponse { Success = false, Message = "No session found" });
        }

        var sessionId = session.Id;

        await PreferencesWriteLock.WaitAsync();
        try
        {
            var preferences = await _preferencesService.UpdateClockPreferencesAsync(sessionId, clock);

            if (preferences != null)
            {
                await SendUpdatedAsync(sessionId, preferences);
                return Ok(MessageResponse.Ok("Preference updated successfully"));
            }
        }
        finally
        {
            PreferencesWriteLock.Release();
        }

        return StatusCode(500, new MessageResponse { Success = false, Message = "Error updating preference" });
    }

    /// <summary>
    /// Gets a session's preferences by ID. A session belonging to the owner answers as one that
    /// does not exist.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("session/{sessionId}")]
    [ProducesResponseType(typeof(UserPreferencesDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<UserPreferencesDto>> GetForSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        if (!await _sessionService.CallerMaySeeSessionAsync(GetSession(), sessionId, cancellationToken))
        {
            return NotFound(ApiResponse.NotFound("Session"));
        }

        var preferences = _preferencesService.GetPreferences(sessionId);
        if (preferences == null)
        {
            return Ok(UserPreferencesDto.Default());
        }

        return Ok(preferences);
    }

    /// <summary>
    /// Replaces a session's preferences by ID. A session belonging to the owner answers as one
    /// that does not exist, and a user-role account is refused any session its account does not hold.
    /// </summary>
    /// <remarks>
    /// An admin's save writes the admin-only columns; a user-role account's save of its own account's
    /// session keeps them as stored, the same as its own save. The announcement leaves out the thread
    /// caps, and a session removed before the save lands answers 404.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPut("session/{sessionId}")]
    [HandlerChecksCaller]
    [ProducesResponseType(typeof(MessageResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageResponse>> SaveForSessionAsync(Guid sessionId, [FromBody] UserPreferencesDto preferences)
    {
        if (!await _sessionService.CallerMaySeeSessionAsync(GetSession(), sessionId))
        {
            return NotFound(ApiResponse.NotFound("Session"));
        }

        if (!await _sessionService.CallerMayChangeSessionAsync(GetSession(), sessionId))
        {
            return Forbid();
        }

        // A user-role caller reaches only its own account's sessions, whose unset lock leaves the rate free.
        await PreferencesWriteLock.WaitAsync();
        try
        {
            NotFoundObjectResult? missingTheme = RefuseMissingTheme(preferences.SelectedTheme);
            if (missingTheme != null) return missingTheme;

            var stored = await _preferencesService.SavePreferencesAsync(
                sessionId,
                preferences,
                preserveAdminFields: GetSession()!.SessionType != SessionType.Admin);
            if (stored != null)
            {
                await SendUpdatedAsync(sessionId, stored);
                return Ok(MessageResponse.Ok("Preferences saved successfully"));
            }
        }
        finally
        {
            PreferencesWriteLock.Release();
        }

        // The save finds no session when it was removed between the caller's read and this write.
        if (await _sessionService.GetSessionByIdAsync(sessionId) == null)
        {
            return NotFound(ApiResponse.NotFound("Session"));
        }

        return StatusCode(500, new MessageResponse { Success = false, Message = "Error saving preferences" });
    }

    /// <summary>
    /// Updates a single preference by key for a session by ID. A session belonging to the owner
    /// answers as one that does not exist, and a user-role account is refused any session its account
    /// does not hold or any admin-only key.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpPatch("session/{sessionId}/{key}")]
    [HandlerChecksCaller]
    [ProducesResponseType(typeof(MessageResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MessageResponse>> UpdateForSessionAsync(
        Guid sessionId,
        string key,
        [FromBody] JsonElement value)
    {
        if (!await _sessionService.CallerMaySeeSessionAsync(GetSession(), sessionId))
        {
            return NotFound(ApiResponse.NotFound("Session"));
        }

        if (!await _sessionService.CallerMayChangeSessionAsync(GetSession(), sessionId))
        {
            return Forbid();
        }

        var preferenceKey = PreferenceKeyJsonConverter.ParseFromString(key);
        if (preferenceKey == PreferenceKey.Unknown)
        {
            return BadRequest(new MessageResponse { Success = false, Message = "Invalid preference key" });
        }

        var caller = GetSession()!;
        var preserveAdminFields = caller.SessionType != SessionType.Admin;
        if (preserveAdminFields && UserPreferencesService.IsAdminOnlyKey(preferenceKey))
        {
            return Forbid();
        }

        await PreferencesWriteLock.WaitAsync();
        try
        {
            if (preferenceKey == PreferenceKey.SelectedTheme && value.ValueKind == JsonValueKind.String)
            {
                NotFoundObjectResult? missingTheme = RefuseMissingTheme(value.GetString());
                if (missingTheme != null) return missingTheme;
            }

            UserPreferencesDto? stored;
            try
            {
                stored = await _preferencesService.UpdatePreferenceAsync(
                    sessionId,
                    preferenceKey,
                    value,
                    preserveAdminFields: preserveAdminFields);
            }
            catch (ForbiddenException)
            {
                return Forbid();
            }

            if (stored != null)
            {
                await SendUpdatedAsync(sessionId, stored);
                return Ok(MessageResponse.Ok("Preference updated successfully"));
            }
        }
        finally
        {
            PreferencesWriteLock.Release();
        }

        // The save finds no session when it was removed between the caller's read and this write.
        if (await _sessionService.GetSessionByIdAsync(sessionId) == null)
        {
            return NotFound(ApiResponse.NotFound("Session"));
        }

        return StatusCode(500, new MessageResponse { Success = false, Message = "Error updating preference" });
    }

    // Asked under the preferences lock: a delete that lands after it resets the choice stored here.
    private NotFoundObjectResult? RefuseMissingTheme(string? themeId)
    {
        if (string.IsNullOrEmpty(themeId) || ThemeController.ThemeExists(_pathResolver.GetThemesDirectory(), themeId))
        {
            return null;
        }

        return NotFound(new ErrorResponse
        {
            Error = $"Theme '{themeId}' not found on server",
            StageKey = "errors.themes.notFound",
            Context = new Dictionary<string, object?> { ["id"] = themeId }
        });
    }

    private UserSession? GetSession() => HttpContext.GetUserSession();
    private Guid? GetSessionId() => GetSession()?.Id;
}
