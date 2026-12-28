// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Infrastructure.Utilities;

/// <summary>
/// Starts a push without waiting for it to end. A caller starts it while it still holds the lock its store took,
/// so the pushes that lock orders start in store order, and the route answers only after its push has started.
/// Each window receives them in that order: the download hub hands the message to every connection's write queue
/// before the send returns (<c>DownloadHubLifetimeManager.SendAllAsync</c>), and a connection writes its queue in
/// the order the messages reached it. The send must reach the hub with no await before it, as
/// <c>NotifyAllAsync</c> and <c>NotifySessionAsync</c> do for every event sent this way.
/// </summary>
internal static class PushOrder
{
    public static void Send(Func<Task> send) => _ = send();
}
