// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Services;
using LancacheManager.Models;
using LancacheManager.Security;

namespace LancacheManager.Hubs;

/// <summary>
/// SignalR hub for Epic Games Prefill daemon sessions.
/// Only admin sessions can connect.
/// </summary>
public class EpicPrefillDaemonHub : PrefillDaemonHubBase<EpicPrefillDaemonService>
{
    public EpicPrefillDaemonHub(
        EpicPrefillDaemonService daemonService,
        SessionService sessionService,
        GuestBanCookie guestBanCookie,
        ILogger<EpicPrefillDaemonHub> logger)
        : base(daemonService, sessionService, guestBanCookie, logger)
    {
    }

    protected override string HubDisplayName => "Epic prefill";

    protected override DateTime? GetPrefillExpiry(UserSession session)
        => session.EpicPrefillExpiresAtUtc;
}
