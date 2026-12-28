// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace LancacheManager.Hubs;

[Authorize]
public class DownloadHub : Hub
{
    private readonly ConnectionTrackingService _connectionTrackingService;
    private readonly SessionService _sessionService;
    private readonly IActivityRegistry _activityRegistry;
    private readonly ILogger<DownloadHub> _logger;

    // SignalR groups for role-based messaging
    public const string AuthenticatedUsersGroup = "AuthenticatedUsers";
    public const string AdminGroup = "AdminUsers";
    public const string MainAdminGroup = "MainAdminUsers";
    public const string OtherAdminGroup = "OtherAdminUsers";
    public const string GuestGroup = "GuestUsers";
    // AdminGroup holds the role "user" too; this one holds only the role Admin.
    public const string AdminRoleGroup = "AdminRoleUsers";
    // Holds only the role "user", for always-on container updates sent without account names.
    public const string UserRoleGroup = "UserRoleUsers";

    /// <summary>The windows of one session, for the events that session itself has to hear.</summary>
    public static string SessionGroup(Guid sessionId) => $"Session-{sessionId}";

    /// <summary>The windows of one user-role account, for events about that account's sessions.</summary>
    public static string AccountGroup(Guid accountId) => $"Account-{accountId}";

    public DownloadHub(
        ConnectionTrackingService connectionTrackingService,
        SessionService sessionService,
        IActivityRegistry activityRegistry,
        ILogger<DownloadHub> logger)
    {
        _connectionTrackingService = connectionTrackingService;
        _sessionService = sessionService;
        _activityRegistry = activityRegistry;
        _logger = logger;
    }

    /// <summary>
    /// Called by account-holder clients to explicitly join the AdminGroup.
    /// Validates that the caller's session is backed by an account before allowing join.
    /// </summary>
    public async Task JoinAuthenticatedGroupAsync()
    {
        // The handshake cookie is fixed for the connection's life and goes stale once the token is renewed,
        // so the session recorded at connect is checked by id. Ending a session or changing its password
        // aborts its connections.
        if (!Context.Items.TryGetValue("SessionId", out var id) || id is not Guid sessionId)
        {
            _logger.LogWarning("SignalR JoinAuthenticatedGroupAsync rejected - no session: ConnectionId={ConnectionId}", Context.ConnectionId);
            return;
        }

        var session = await _sessionService.GetLiveSessionAsync(sessionId);
        if (session == null || !_sessionService.CanManage(session))
        {
            _logger.LogWarning("SignalR JoinAuthenticatedGroupAsync rejected - no management access: ConnectionId={ConnectionId}, SessionType={SessionType}",
                Context.ConnectionId, session?.SessionType.ToString() ?? "none");
            return;
        }

        await JoinAccountHolderGroupsAsync(session, await _sessionService.MaySeeMainAdminAsync(session));
        _logger.LogDebug("SignalR client joined AdminGroup: ConnectionId={ConnectionId}", Context.ConnectionId);
    }

    private async Task JoinAccountHolderGroupsAsync(UserSession session, bool maySeeMainAdmin)
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, AdminGroup);
        if (session.SessionType == SessionType.Admin)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, maySeeMainAdmin ? MainAdminGroup : OtherAdminGroup);
            await Groups.AddToGroupAsync(Context.ConnectionId, AdminRoleGroup);
        }
        else if (session.SessionType == SessionType.User)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, UserRoleGroup);
            if (session.AccountId is Guid accountId)
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, AccountGroup(accountId));
            }
        }
    }

    public override async Task OnConnectedAsync()
    {
        // The request handler already resolved this handshake's session. With authentication off that may be
        // the shared session it handed a browser whose cookie was replaced, so the cookie is not read again here.
        var httpContext = Context.GetHttpContext();
        var session = httpContext?.GetUserSession();
        if (session != null)
        {
            Context.Items["SessionId"] = session.Id;

            // Register connection with session ID; stop before joining groups or seeding activity if
            // the session ended or its connections were aborted after this handshake authenticated.
            var authenticatedAt = ConnectionTrackingService.GetAuthSequence(httpContext?.Items);
            if (!_connectionTrackingService.RegisterConnection(session.Id, Context.ConnectionId, Context.Abort, authenticatedAt))
            {
                return;
            }

            // Add to appropriate groups
            await Groups.AddToGroupAsync(Context.ConnectionId, SessionGroup(session.Id));
            await Groups.AddToGroupAsync(Context.ConnectionId, AuthenticatedUsersGroup);

            var canManage = _sessionService.CanManage(session);
            var maySeeMainAdmin = canManage && await _sessionService.MaySeeMainAdminAsync(session);
            if (canManage)
            {
                await JoinAccountHolderGroupsAsync(session, maySeeMainAdmin);
            }
            else
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, GuestGroup);
            }

            _logger.LogDebug("SignalR client connected: ConnectionId={ConnectionId}, SessionType={SessionType}",
                Context.ConnectionId, session.SessionType);

            // Seed the newly-connected client with the current activity/presence snapshot so its
            // status dots are correct immediately - SignalR cannot replay broadcasts sent before the
            // client connected.
            try
            {
                VisibleAccounts visible = canManage ? await _sessionService.VisibleAccountsAsync(session) : default;
                ActivitySnapshot activity = await _activityRegistry.GetSnapshotAsync(visible);
                var visibleActivity = canManage
                    ? activity
                    : ActivityRegistry.ToGuestVisibleSnapshot(activity);
                await Clients.Caller.SendAsync(SignalREvents.ActivityUpdated, visibleActivity);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to seed activity snapshot: ConnectionId={ConnectionId}", Context.ConnectionId);
            }

            await base.OnConnectedAsync();
            return;
        }

        // No valid session - abort connection
        _logger.LogWarning("SignalR connection rejected - no valid session: ConnectionId={ConnectionId}", Context.ConnectionId);
        Context.Abort();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        _connectionTrackingService.UnregisterConnection(Context.ConnectionId);

        if (exception != null)
        {
            _logger.LogWarning(exception, "SignalR client disconnected with error: ConnectionId={ConnectionId}",
                Context.ConnectionId);
        }
        else
        {
            _logger.LogDebug("SignalR client disconnected: ConnectionId={ConnectionId}", Context.ConnectionId);
        }

        await base.OnDisconnectedAsync(exception);
    }
}
