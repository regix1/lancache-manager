// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Services;
using LancacheManager.Models;
using LancacheManager.Security;

namespace LancacheManager.Hubs;

/// <summary>
/// SignalR hub for Steam daemon sessions.
/// Only admin sessions can connect.
/// </summary>
public class SteamDaemonHub : PrefillDaemonHubBase<SteamDaemonService>
{
    public SteamDaemonHub(
        SteamDaemonService daemonService,
        SessionService sessionService,
        GuestBanCookie guestBanCookie,
        ILogger<SteamDaemonHub> logger)
        : base(daemonService, sessionService, guestBanCookie, logger)
    {
    }

    protected override string HubDisplayName => "Steam daemon";

    protected override DateTime? GetPrefillExpiry(UserSession session)
        => session.SteamPrefillExpiresAtUtc;
}
