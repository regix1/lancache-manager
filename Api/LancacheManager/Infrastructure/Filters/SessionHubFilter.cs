// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.SignalR;

namespace LancacheManager.Infrastructure.Filters;

/// <summary>
/// Tracks every browser hub connection by its authenticated session and rechecks the special shared
/// management session before each invocation. A saved secure mode can therefore close all browsers
/// that shared anonymous management access without disturbing account-backed connections. A guest whose
/// time is over is refused the same way.
/// </summary>
public sealed class SessionHubFilter : IHubFilter
{
    private const string SessionKey = "TrackedSession";
    private readonly ConnectionTrackingService _connections;
    private readonly SessionService _sessions;
    private readonly ILogger<SessionHubFilter> _logger;

    public SessionHubFilter(
        ConnectionTrackingService connections,
        SessionService sessions,
        ILogger<SessionHubFilter> logger)
    {
        _connections = connections;
        _sessions = sessions;
        _logger = logger;
    }

    public async Task OnConnectedAsync(
        HubLifetimeContext context,
        Func<HubLifetimeContext, Task> next)
    {
        var httpContext = context.Context.GetHttpContext();
        var session = httpContext?.Items["Session"] as UserSession;
        if (session is null)
        {
            await next(context);
            return;
        }

        if (session is { SessionType: SessionType.Admin, AccountId: null }
            && !_sessions.CanManage(session))
        {
            context.Context.Abort();
            return;
        }

        var authenticatedAt = ConnectionTrackingService.GetAuthSequence(httpContext?.Items);
        context.Context.Items[SessionKey] = session;
        if (authenticatedAt is { } sequence)
        {
            context.Context.Items[ConnectionTrackingService.AuthSequenceItemKey] = sequence;
        }

        // Branch on the synchronous return rather than ConnectionAborted.IsCancellationRequested:
        // HubConnectionContext.Abort queues cancellation on the thread pool, so the token can still
        // read false right after a refused registration.
        if (!_connections.RegisterConnection(session.Id, context.Context.ConnectionId, context.Context.Abort, authenticatedAt))
        {
            return;
        }

        try
        {
            await next(context);
        }
        catch
        {
            _connections.UnregisterConnection(context.Context.ConnectionId);
            throw;
        }

        if (context.Context.ConnectionAborted.IsCancellationRequested)
        {
            _connections.UnregisterConnection(context.Context.ConnectionId);
        }
    }

    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocationContext,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (invocationContext.Context.Items.TryGetValue(SessionKey, out var value)
            && value is UserSession session
            && (_connections.IsDisconnected(
                    session.Id,
                    ConnectionTrackingService.GetAuthSequence(invocationContext.Context.Items))
                || session is { SessionType: SessionType.Admin, AccountId: null }
                    && !_sessions.CanManage(session)
                // The session is the one of the handshake. Once a guest's time in it is over, the stored one answers.
                || session.SessionType == SessionType.Guest
                    && session.ExpiresAtUtc <= DateTime.UtcNow
                    && await _sessions.GetLiveSessionAsync(session.Id) is null))
        {
            _logger.LogWarning(
                "SignalR invocation rejected after its session ended: ConnectionId={ConnectionId}",
                invocationContext.Context.ConnectionId);
            invocationContext.Context.Abort();
            throw new HubException("Authentication required");
        }

        return await next(invocationContext);
    }

    public async Task OnDisconnectedAsync(
        HubLifetimeContext context,
        Exception? exception,
        Func<HubLifetimeContext, Exception?, Task> next)
    {
        _connections.UnregisterConnection(context.Context.ConnectionId);
        await next(context, exception);
    }
}
