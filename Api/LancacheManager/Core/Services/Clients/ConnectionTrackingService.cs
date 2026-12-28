// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Core.Services;

/// <summary>
/// Singleton service to track SignalR connections by session ID.
/// Enables targeted messaging to specific connected clients.
/// The session id here refers to <c>UserSession.Id</c> (a <see cref="Guid"/>),
/// not the 16-char daemon-local id used by the prefill daemon sessions.
/// </summary>
public class ConnectionTrackingService
{
    public const string AuthSequenceItemKey = "SessionAuthSequence";

    // Bounds the gap between capturing the abort sequence before ValidateSessionAsync
    // (SessionAuthenticationHandler) and hub registration: SignalR's 30 s HandshakeTimeout
    // plus the account lookup and up to two retried database writes under EnableRetryOnFailure
    // (SessionService.ValidateSessionAsync).
    private static readonly TimeSpan _abortMarkRetention = TimeSpan.FromMinutes(10);

    private readonly object _sync = new();
    private readonly Dictionary<Guid, Dictionary<string, Action>> _sessionToConnection = [];
    private readonly Dictionary<string, Guid> _connectionToSession = [];
    private readonly HashSet<Guid> _disconnectedSessions = [];
    private readonly Dictionary<Guid, (long Sequence, DateTimeOffset ExpiresAtUtc)> _sessionAbortedAt = [];
    private long _abortSequence;
    private readonly ILogger<ConnectionTrackingService> _logger;
    private readonly TimeProvider _clock;

    public ConnectionTrackingService(ILogger<ConnectionTrackingService> logger, TimeProvider? clock = null)
    {
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Returns the current abort sequence number. Callers authenticating a connection capture this
    /// before validating the session token so a later <see cref="AbortConnections"/> can reject
    /// handshakes that authenticated before the token reissue.
    /// </summary>
    public long CurrentAbortSequence()
    {
        lock (_sync)
        {
            return _abortSequence;
        }
    }

    /// <summary>
    /// Reads the authentication abort sequence previously stored on an HTTP or hub context dictionary.
    /// </summary>
    public static long? GetAuthSequence(IDictionary<object, object?>? items)
    {
        return items is not null
            && items.TryGetValue(AuthSequenceItemKey, out var value)
            && value is long sequence
                ? sequence
                : null;
    }

    /// <summary>
    /// Register a SignalR connection for a session. A shared unauthenticated session can belong to
    /// several browsers, so every connection is retained until it disconnects. Returns false when
    /// the connection was refused and aborted (for example because the session ended or its
    /// connections were aborted after <paramref name="authenticatedAt"/>).
    /// </summary>
    public bool RegisterConnection(
        Guid sessionId,
        string connectionId,
        Action? abort = null,
        long? authenticatedAt = null)
    {
        if (sessionId == Guid.Empty || string.IsNullOrEmpty(connectionId))
            return false;

        var abortConnection = false;
        lock (_sync)
        {
            if (IsDisconnectedLocked(sessionId, authenticatedAt))
            {
                abortConnection = true;
            }
            else
            {
                if (_connectionToSession.TryGetValue(connectionId, out var oldSessionId)
                    && oldSessionId != sessionId
                    && _sessionToConnection.TryGetValue(oldSessionId, out var oldConnections))
                {
                    oldConnections.Remove(connectionId);
                    if (oldConnections.Count == 0)
                    {
                        _sessionToConnection.Remove(oldSessionId);
                    }
                }

                if (!_sessionToConnection.TryGetValue(sessionId, out var connections))
                {
                    connections = [];
                    _sessionToConnection.Add(sessionId, connections);
                }
                connections[connectionId] = abort ?? (static () => { });
                _connectionToSession[connectionId] = sessionId;
            }
        }

        if (abortConnection)
        {
            Abort(connectionId, abort);
            return false;
        }

        _logger.LogDebug("Registered SignalR connection {ConnectionId} for session {SessionId}",
            connectionId, sessionId);
        return true;
    }

    /// <summary>
    /// Unregister a SignalR connection when it disconnects.
    /// </summary>
    public void UnregisterConnection(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
            return;

        Guid? sessionId = null;
        lock (_sync)
        {
            if (_connectionToSession.Remove(connectionId, out var removedSessionId))
            {
                sessionId = removedSessionId;
                if (_sessionToConnection.TryGetValue(removedSessionId, out var connections))
                {
                    connections.Remove(connectionId);
                    if (connections.Count == 0)
                    {
                        _sessionToConnection.Remove(removedSessionId);
                    }
                }
            }
        }

        if (sessionId is not null)
        {
            _logger.LogDebug("Unregistered SignalR connection {ConnectionId} for session {SessionId}",
                connectionId, sessionId);
        }
    }

    /// <summary>
    /// Abort every live connection authenticated by one session and record the session as ended, so its
    /// later connections and calls are refused. Entries are removed first so a disconnect callback racing
    /// this method cannot remove a later registration.
    /// </summary>
    public int DisconnectSession(Guid sessionId)
    {
        lock (_sync)
        {
            _disconnectedSessions.Add(sessionId);
            _sessionAbortedAt.Remove(sessionId);
        }

        return AbortConnections(sessionId);
    }

    /// <summary>
    /// Abort every live connection authenticated by one session without ending the session: a later
    /// connection authenticated after this call is still accepted, while any connection authenticated
    /// before this call (such as a WebSocket whose SignalR handshake was withheld) is refused on
    /// registration. Entries are removed first so a disconnect callback racing this method cannot
    /// remove a later registration.
    /// </summary>
    public int AbortConnections(Guid sessionId)
    {
        List<KeyValuePair<string, Action>> connections;
        lock (_sync)
        {
            var now = _clock.GetUtcNow();
            PruneExpiredAbortMarksLocked(now);
            if (!_disconnectedSessions.Contains(sessionId))
            {
                _sessionAbortedAt[sessionId] = (++_abortSequence, now + _abortMarkRetention);
            }

            if (!_sessionToConnection.Remove(sessionId, out var registered))
            {
                return 0;
            }

            connections = [.. registered];
            foreach (var connection in connections)
            {
                _connectionToSession.Remove(connection.Key);
            }
        }

        foreach (var (connectionId, abort) in connections)
        {
            Abort(connectionId, abort);
        }

        _logger.LogInformation(
            "Disconnected {Count} SignalR connections for session {SessionId}",
            connections.Count,
            sessionId);
        return connections.Count;
    }

    /// <summary>
    /// The sessions that hold at least one live connection now.
    /// </summary>
    internal Guid[] GetSessionIds()
    {
        lock (_sync)
        {
            return [.. _sessionToConnection.Keys];
        }
    }

    public bool IsDisconnected(Guid sessionId, long? authenticatedAt = null)
    {
        lock (_sync)
        {
            return IsDisconnectedLocked(sessionId, authenticatedAt);
        }
    }

    private bool IsDisconnectedLocked(Guid sessionId, long? authenticatedAt)
    {
        if (_disconnectedSessions.Contains(sessionId))
        {
            return true;
        }

        if (!_sessionAbortedAt.TryGetValue(sessionId, out var abortMark))
        {
            return false;
        }

        if (abortMark.ExpiresAtUtc <= _clock.GetUtcNow())
        {
            _sessionAbortedAt.Remove(sessionId);
            return false;
        }

        return authenticatedAt is { } sequence && sequence < abortMark.Sequence;
    }

    private void PruneExpiredAbortMarksLocked(DateTimeOffset now)
    {
        if (_sessionAbortedAt.Count == 0)
        {
            return;
        }

        List<Guid>? expired = null;
        foreach (var entry in _sessionAbortedAt)
        {
            if (entry.Value.ExpiresAtUtc <= now)
            {
                expired ??= [];
                expired.Add(entry.Key);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (var sessionId in expired)
        {
            _sessionAbortedAt.Remove(sessionId);
        }
    }

    private void Abort(string connectionId, Action? abort)
    {
        try
        {
            abort?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not abort SignalR connection {ConnectionId}", connectionId);
        }
    }

}
