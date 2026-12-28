// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Collections.Concurrent;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;

namespace LancacheManager.Hubs;

/// <summary>
/// Sends every download hub broadcast without waiting for any one browser. The default manager
/// returns a task that completes only when the slowest connection has flushed, so a browser that
/// stops reading would hold each later update back from every other browser.
/// </summary>
public sealed class DownloadHubLifetimeManager : DefaultHubLifetimeManager<DownloadHub>
{
    // Writes queue here only once a connection's 64 KB transport buffer is full, that is, once its
    // browser has stopped reading or reads slower than updates arrive. The largest burst one action
    // sends is Run All: one run for each of the 14 schedules, a few rows each, under 200 messages;
    // steady traffic is a few messages a second: game, service and corruption removals, like the
    // eviction scan, send their per-file progress on a stage change or at most every 250 ms. A
    // connection this many writes behind is minutes behind, so it is asked to close and reload, and
    // the server never holds more unsent messages than this for one browser.
    internal const int MaxPendingWrites = 1024;

    private readonly ConcurrentDictionary<string, ConnectionQueue> _connections = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ConnectionQueue>> _groups = new();
    private readonly ILogger<DownloadHubLifetimeManager> _logger;

    public DownloadHubLifetimeManager(
        ILogger<DefaultHubLifetimeManager<DownloadHub>> baseLogger,
        ILogger<DownloadHubLifetimeManager> logger)
        : base(baseLogger)
    {
        _logger = logger;
    }

    public override async Task OnConnectedAsync(HubConnectionContext connection)
    {
        await base.OnConnectedAsync(connection);
        _connections[connection.ConnectionId] = new ConnectionQueue(connection, _logger);
    }

    public override async Task OnDisconnectedAsync(HubConnectionContext connection)
    {
        _connections.TryRemove(connection.ConnectionId, out _);
        LeaveGroups(connection.ConnectionId);

        await base.OnDisconnectedAsync(connection);
    }

    public override async Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
    {
        await base.AddToGroupAsync(connectionId, groupName, cancellationToken);

        // A hub method can still add a connection whose disconnect already removed it.
        if (!_connections.TryGetValue(connectionId, out var entry))
        {
            return;
        }

        lock (_groups)
        {
            var members = _groups.GetOrAdd(groupName, static _ => new ConcurrentDictionary<string, ConnectionQueue>());
            members[connectionId] = entry;
        }

        // The base class's rule: a disconnect that raced this add has already cleared the groups.
        if (entry.Connection.ConnectionAborted.IsCancellationRequested)
        {
            LeaveGroups(connectionId);
        }
    }

    // Every session has a group of its own, so a group without a connection is dropped, as the base class does.
    // The lock keeps an add from putting its connection into a group that is dropped at that moment.
    private void LeaveGroups(string connectionId)
    {
        lock (_groups)
        {
            foreach ((string groupName, ConcurrentDictionary<string, ConnectionQueue> members) in _groups)
            {
                if (members.TryRemove(connectionId, out _) && members.IsEmpty)
                {
                    _groups.TryRemove(groupName, out _);
                }
            }
        }
    }

    // A removal racing an add would leave this class's group map and the base class's apart.
    public override Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The download hub never removes a connection from a group; it leaves them when it disconnects.");

    public override Task SendAllAsync(string methodName, object?[] args, CancellationToken cancellationToken = default)
    {
        Send(_connections.Values, methodName, args);
        return Task.CompletedTask;
    }

    public override Task SendGroupAsync(string groupName, string methodName, object?[] args, CancellationToken cancellationToken = default)
    {
        if (_groups.TryGetValue(groupName, out var members))
        {
            Send(members.Values, methodName, args);
        }

        return Task.CompletedTask;
    }

    // Each connection receives messages in the order Send reaches it: a send that returns before another
    // starts is ahead of it on every connection. Two sends from different threads at once have no set
    // order between them, as with the default manager; run rows keep their revision order because the
    // tracker sends them from one drain loop.
    private static void Send(IEnumerable<ConnectionQueue> targets, string methodName, object?[] args)
    {
        var message = new SerializedHubMessage(new InvocationMessage(methodName, args));
        foreach (var target in targets)
        {
            target.Write(message);
        }
    }

    private sealed class ConnectionQueue(HubConnectionContext connection, ILogger logger)
    {
        private int _pendingWrites;
        private int _closeRequested;

        public HubConnectionContext Connection { get; } = connection;

        public void Write(SerializedHubMessage message)
        {
            if (Volatile.Read(ref _closeRequested) == 1)
            {
                return;
            }

            // Serialize before taking a slot: a message the protocol cannot write throws here holding
            // none, and a write that waits behind a full buffer still sends the update as it was when
            // it was sent.
            message.GetSerializedMessage(Connection.Protocol);
            if (Interlocked.Increment(ref _pendingWrites) > MaxPendingWrites)
            {
                Interlocked.Decrement(ref _pendingWrites);
                if (Interlocked.Exchange(ref _closeRequested, 1) == 0)
                {
                    logger.LogWarning("SignalR connection closed - more than {Limit} updates pending: ConnectionId={ConnectionId}",
                        MaxPendingWrites, Connection.ConnectionId);
                    // This close lets the browser reconnect and reload its runs; Abort() would send a
                    // Close that forbids reconnecting.
                    Connection.Features.Get<IConnectionLifetimeNotificationFeature>()!.RequestClose();
                }

                return;
            }

            var write = Connection.WriteAsync(message);
            if (write.IsCompletedSuccessfully)
            {
                // Tells a pooled ValueTask its result was read, as the base class does.
                write.GetAwaiter().GetResult();
                Interlocked.Decrement(ref _pendingWrites);
            }
            else
            {
                _ = CompleteAsync(write);
            }
        }

        private async Task CompleteAsync(ValueTask write)
        {
            try
            {
                await write;
            }
            finally
            {
                Interlocked.Decrement(ref _pendingWrites);
            }
        }
    }
}
