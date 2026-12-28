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
/// REST API endpoints for Epic daemon sessions.
/// Uses secure encrypted credential exchange for authentication.
/// </summary>
[Route("api/epic-daemon")]
[Authorize(Policy = "EpicPrefillAccess")]
public class EpicDaemonController : DaemonControllerBase<EpicPrefillDaemonService>
{
    public EpicDaemonController(
        EpicPrefillDaemonService daemonService,
        ILogger<EpicDaemonController> logger,
        StateService stateService,
        UserPreferencesService userPreferencesService)
        : base(daemonService, logger, stateService, userPreferencesService, "Epic")
    {
    }

    protected override int? ResolveThreadLimit(UserSession session) =>
        GuestThreadLimit.Resolve(PrefillPlatform.Epic, session, _userPreferencesService, _stateService);
}
