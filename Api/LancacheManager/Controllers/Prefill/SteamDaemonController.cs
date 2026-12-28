// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;
using LancacheManager.Core.Services;
using LancacheManager.Controllers.Base;
using LancacheManager.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Controllers;

/// <summary>
/// REST API endpoints for Steam daemon sessions.
/// Uses secure encrypted credential exchange for authentication.
/// </summary>
[Route("api/steam-daemon")]
[Authorize(Policy = "SteamPrefillAccess")]
public class SteamDaemonController : DaemonControllerBase<SteamDaemonService>
{
    public SteamDaemonController(
        SteamDaemonService daemonService,
        ILogger<SteamDaemonController> logger,
        StateService stateService,
        UserPreferencesService userPreferencesService)
        : base(daemonService, logger, stateService, userPreferencesService, "Steam")
    {
    }

    protected override int? ResolveThreadLimit(UserSession session) =>
        GuestThreadLimit.Resolve(PrefillPlatform.Steam, session, _userPreferencesService, _stateService);
}
