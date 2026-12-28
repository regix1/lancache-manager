// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Services;
using LancacheManager.Models;
using LancacheManager.Security;

namespace LancacheManager.Hubs;

/// <summary>
/// SignalR hub for Riot Prefill daemon sessions.
/// Only admin sessions can connect.
/// </summary>
public class RiotDaemonHub : PrefillDaemonHubBase<RiotDaemonService>
{
    public RiotDaemonHub(
        RiotDaemonService daemonService,
        SessionService sessionService,
        GuestBanCookie guestBanCookie,
        ILogger<RiotDaemonHub> logger)
        : base(daemonService, sessionService, guestBanCookie, logger)
    {
    }

    protected override string HubDisplayName => "Riot Prefill";

    protected override DateTime? GetPrefillExpiry(UserSession session)
        => session.RiotPrefillExpiresAtUtc;
}
