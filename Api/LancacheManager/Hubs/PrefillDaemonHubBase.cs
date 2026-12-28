// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace LancacheManager.Hubs;

/// <summary>
/// Abstract base SignalR hub for prefill daemon sessions (Steam, Epic, etc.).
/// Contains all shared hub methods; subclasses provide the concrete daemon service
/// and platform-specific authorization checks.
/// Browser clients connect via session cookies; the [Authorize] attribute provides
/// the first authentication gate. OnConnectedAsync still validates admin/prefill access
/// for fine-grained authorization and group assignment.
/// </summary>
[Authorize]
public abstract class PrefillDaemonHubBase<TDaemon> : Hub where TDaemon : PrefillDaemonServiceBase
{
    protected readonly TDaemon _daemonService;
    protected readonly SessionService _sessionService;
    private readonly GuestBanCookie _guestBanCookie;
    protected readonly ILogger _logger;

    protected PrefillDaemonHubBase(
        TDaemon daemonService,
        SessionService sessionService,
        GuestBanCookie guestBanCookie,
        ILogger logger)
    {
        _daemonService = daemonService;
        _sessionService = sessionService;
        _guestBanCookie = guestBanCookie;
        _logger = logger;
    }

    /// <summary>
    /// Display name for log messages (e.g., "Steam daemon", "Epic prefill").
    /// </summary>
    protected abstract string HubDisplayName { get; }

    /// <summary>
    /// Returns the platform-specific prefill expiry date from the user session,
    /// e.g. session.SteamPrefillExpiresAtUtc or session.EpicPrefillExpiresAtUtc.
    /// </summary>
    protected abstract DateTime? GetPrefillExpiry(UserSession session);

    public override async Task OnConnectedAsync()
    {
        // The request handler already resolved this handshake's session. With authentication off that may be
        // the shared session it handed a browser whose cookie was replaced, so the cookie is not read again here.
        var session = Context.GetHttpContext()?.GetUserSession();
        var isAccountHolder = session is not null && _sessionService.CanManage(session);
        var hasPrefillAccess = session != null && GetPrefillExpiry(session) != null && GetPrefillExpiry(session) > DateTime.UtcNow;
        if (session == null || (!isAccountHolder && !hasPrefillAccess))
        {
            _logger.LogWarning("{Hub} hub connection rejected - no prefill access: {ConnectionId}",
                HubDisplayName, Context.ConnectionId);
            Context.Abort();
            return;
        }

        Context.Items["SessionId"] = session.Id;
        Context.Items["IsAdmin"] = isAccountHolder && session.SessionType == SessionType.Admin;

        _logger.LogDebug("{Hub} hub connected: {ConnectionId}, SessionId: {SessionId}",
            HubDisplayName, Context.ConnectionId, session.Id);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        _daemonService.RemoveSubscriber(Context.ConnectionId);

        if (exception != null)
        {
            _logger.LogWarning(exception, "{Hub} hub disconnected with error: {ConnectionId}",
                HubDisplayName, Context.ConnectionId);
        }
        else
        {
            _logger.LogDebug("{Hub} hub disconnected: {ConnectionId}",
                HubDisplayName, Context.ConnectionId);
        }

        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// Creates a new daemon session and returns session info. A page still open from the previous version calls
    /// this and stores the answer as its session, so it keeps that answer and refuses with a hub error; current
    /// pages call <see cref="OpenSessionAsync"/>.
    /// </summary>
    public async Task<DaemonSessionDto> CreateSessionAsync()
    {
        var authSessionId = GetSessionId() ?? throw new HubException("Session required");
        try
        {
            return await CreateSubscribedSessionAsync(authSessionId);
        }
        catch (Exception ex) when (ex is ApiException or InvalidOperationException or DockerTimeoutException)
        {
            _logger.LogWarning("Failed to create {Hub} session for auth session {SessionId}: {Message}",
                HubDisplayName, authSessionId, ex.Message);
            throw new HubException(ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating {Hub} session for auth session {SessionId}",
                HubDisplayName, authSessionId);
            throw new HubException($"Failed to create {HubDisplayName} daemon session");
        }
    }

    /// <summary>
    /// Creates a new daemon session and answers it, or the key and values of the refusal.
    /// </summary>
    public async Task<CreateSessionResult> OpenSessionAsync()
    {
        var authSessionId = GetSessionId() ?? throw new HubException("Session required");
        try
        {
            return new CreateSessionResult { Session = await CreateSubscribedSessionAsync(authSessionId) };
        }
        // A hub error carries only a sentence, so a keyed failure, a keyed refusal such as a ban among them, is
        // answered with its key and values for the guest's own language.
        catch (ApiException ex) when (ex.StageKey is not null)
        {
            _logger.LogWarning("Failed to create {Hub} session for auth session {SessionId}: {Message}",
                HubDisplayName, authSessionId, ex.Message);
            return new CreateSessionResult { StageKey = ex.StageKey, Context = ex.Context };
        }
        // The HTTP routes answer the same timeout with this key.
        catch (DockerTimeoutException ex)
        {
            _logger.LogWarning("Failed to create {Hub} session for auth session {SessionId}: {Message}",
                HubDisplayName, authSessionId, ex.Message);
            return new CreateSessionResult { StageKey = "errors.prefill.dockerUnavailable" };
        }
        // A failure with no key of its own is answered with the key the HTTP routes give the same failure.
        catch (Exception ex) when (ex is InvalidOperationException or ServiceUnavailableException)
        {
            _logger.LogWarning("Failed to create {Hub} session for auth session {SessionId}: {Message}",
                HubDisplayName, authSessionId, ex.Message);
            return new CreateSessionResult { StageKey = "errors.http.unexpected" };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating {Hub} session for auth session {SessionId}",
                HubDisplayName, authSessionId);
            return new CreateSessionResult { StageKey = "errors.http.unexpected" };
        }
    }

    // Creates the session, checks the caller's access again once it is up, and subscribes the caller to it.
    private async Task<DaemonSessionDto> CreateSubscribedSessionAsync(Guid authSessionId)
    {
        SessionStart start = _daemonService.BeginStart(authSessionId);
        try
        {
            var httpContext = Context.GetHttpContext();
            var ipAddress = httpContext?.Connection.RemoteIpAddress?.ToString();
            var userAgent = httpContext?.Request.Headers["User-Agent"].FirstOrDefault();

            var userSession = await _sessionService.GetLiveSessionAsync(authSessionId);
            if (userSession == null || !HasPrefillAccess(userSession))
                throw new ForbiddenException("Session access is no longer valid.") { StageKey = "errors.prefill.accessEnded" };
            var sessionType = userSession.SessionType;
            // For a guest only: a person who signs in on a browser that held a banned guest is not that guest.
            Guid[] earlierGuestSessionIds = sessionType == SessionType.Guest && httpContext is not null
                ? _guestBanCookie.Read(httpContext)
                : [];

            _logger.LogInformation("Creating {Hub} session for auth session {SessionId} (type {SessionType})",
                HubDisplayName, authSessionId, sessionType);
            DaemonSession session = await _daemonService.CreateSessionAsync(
                authSessionId, ipAddress, userAgent, sessionType, earlierGuestSessionIds: earlierGuestSessionIds);

            var current = await _sessionService.GetLiveSessionAsync(authSessionId);
            if (current == null || current.SessionType != sessionType
                || !HasPrefillAccess(current)
                || !ReferenceEquals(_daemonService.GetSession(session.Id), session))
            {
                try
                {
                    await _daemonService.TerminateSessionAsync(session.Id, "Session access is no longer valid", force: true,
                        reasonKey: PrefillDaemonServiceBase.AccessEndedReasonKey);
                }
                catch (Exception ex)
                {
                    // The refusal below is the reason the guest sees; the unfinished removal stays registered for a retry.
                    _logger.LogWarning(ex, "Could not remove the {Hub} session {SessionId} of an ended access", HubDisplayName, session.Id);
                }
                throw new ForbiddenException("Session access is no longer valid.") { StageKey = "errors.prefill.accessEnded" };
            }

            _daemonService.AddSubscriber(session.Id, Context.ConnectionId);

            return DaemonSessionDto.FromSession(session);
        }
        finally
        {
            _daemonService.EndStart(start);
        }
    }

    // An account holder may always prefill, a guest while the right for this service lasts.
    private bool HasPrefillAccess(UserSession session) =>
        _sessionService.CanManage(session) || GetPrefillExpiry(session) > DateTime.UtcNow;

    /// <summary>
    /// Subscribes to an existing session's events.
    /// </summary>
    public async Task SubscribeToSessionAsync(string sessionId)
    {
        DaemonSession session = await ValidateSessionAccessAsync(sessionId, allowPersistentAdmin: true);

        _daemonService.AddSubscriber(sessionId, Context.ConnectionId);

        await session.SessionUpdateSend.WaitAsync();
        try
        {
            DaemonSessionDto snapshot;
            lock (session.PrefillLock)
            {
                snapshot = DaemonSessionDto.FromSession(session);
            }
            await Clients.Caller.SendAsync(SignalREvents.SessionSubscribed, snapshot);
        }
        finally
        {
            session.SessionUpdateSend.Release();
        }

        // Re-hydration: if a prefill is in flight, replay the retained live progress snapshot to
        // THIS caller only (reuses the existing PrefillProgress event; no new event; no
        // double-broadcast to other subscribers) so the bar binds without waiting for the next tick.
        await _daemonService.ReplayProgressAsync(sessionId, Context.ConnectionId);
    }

    /// <summary>
    /// Clears the temporary cache.
    /// </summary>
    public async Task<ClearCacheResult> ClearCacheAsync(string sessionId)
    {
        await ValidateSessionAccessAsync(sessionId);

        _logger.LogInformation("Clearing cache for {Hub} session {SessionId}", HubDisplayName, sessionId);

        try
        {
            return await _daemonService.ClearCacheAsync(sessionId);
        }
        catch (DaemonCommandException ex)
        {
            return new ClearCacheResult { Success = false, StageKey = ex.StageKey };
        }
    }

    /// <summary>
    /// Gets selected apps status with download sizes.
    /// </summary>
    public async Task<SelectedAppsStatus> GetSelectedAppsStatusAsync(string sessionId, List<string>? operatingSystems = null)
    {
        await ValidateSessionAccessAsync(sessionId);

        return await _daemonService.GetSelectedAppsStatusAsync(sessionId, operatingSystems);
    }

    private async Task<UserSession?> GetPrefillCallerAsync()
    {
        Guid? authSessionId = GetSessionId();
        if (!authSessionId.HasValue
            || await _sessionService.GetLiveSessionAsync(authSessionId.Value) is not { } userSession
            || !HasPrefillAccess(userSession))
        {
            return null;
        }

        return userSession;
    }

    /// <summary>
    /// Gets all sessions for the current user, and none once the user's right for this service is over.
    /// </summary>
    [HubMethodName("GetMySessions")]
    public async Task<IEnumerable<DaemonSessionDto>> GetMySessionsAsync()
    {
        UserSession? userSession = await GetPrefillCallerAsync();
        if (userSession is null)
        {
            return Enumerable.Empty<DaemonSessionDto>();
        }

        return _daemonService.GetUserSessions(userSession.Id)
            .Select(DaemonSessionDto.FromSession);
    }

    /// <summary>
    /// Reports the caller's running start and download progress, or their active session once no start runs.
    /// </summary>
    [HubMethodName("GetStart")]
    public async Task<SessionStartResponse> GetStartAsync()
    {
        UserSession? userSession = await GetPrefillCallerAsync();
        if (userSession is null)
        {
            return new SessionStartResponse();
        }

        (SessionStartStep? step, long? downloadedBytes) = _daemonService.GetStart(userSession.Id);
        DaemonSessionDto? session = null;
        if (step is null)
        {
            DaemonSession? active = _daemonService.GetUserSessions(userSession.Id)
                .FirstOrDefault(entry => entry.Status == DaemonSessionStatus.Active);
            if (active is not null)
            {
                lock (active.PrefillLock)
                {
                    session = DaemonSessionDto.FromSession(active);
                }
            }
        }

        return new SessionStartResponse
        {
            Step = step,
            DownloadedBytes = downloadedBytes,
            Session = session
        };
    }

    /// <summary>
    /// Returns the authenticated UserSession.Id stored in Context.Items during OnConnectedAsync.
    /// This is the Guid user-auth session id (not the 16-char daemon-local session id).
    /// </summary>
    protected Guid? GetSessionId()
    {
        return Context.Items.TryGetValue("SessionId", out var id) && id is Guid g ? g : null;
    }

    // The right is read again for each call: it can end while the page stays connected.
    private async Task<DaemonSession> ValidateSessionAccessAsync(string sessionId, bool allowPersistentAdmin = false)
    {
        var authSessionId = GetSessionId();

        var s = _daemonService.GetSession(sessionId);
        if (s == null)
        {
            throw new HubException("Session not found");
        }

        // A subscriber of a persistent session gets its sign-in challenges, so the role "user" may not subscribe.
        bool isAdmin = Context.Items.TryGetValue("IsAdmin", out object? value)
            && value is true;
        var hasAccess = s.IsPersistent
            ? allowPersistentAdmin && isAdmin
            : authSessionId.HasValue && s.UserId == authSessionId.Value;
        if (!hasAccess || !authSessionId.HasValue
            || await _sessionService.GetLiveSessionAsync(authSessionId.Value) is not { } userSession
            || !HasPrefillAccess(userSession))
        {
            throw new HubException("Access denied");
        }

        return s;
    }
}
