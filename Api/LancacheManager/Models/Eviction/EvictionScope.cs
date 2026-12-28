// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// Discriminates the entity type for partial-eviction removal operations.
/// </summary>
public enum EvictionScope
{
    /// <summary>Steam game - keyed by SteamAppId (long).</summary>
    Steam,

    /// <summary>Epic Games game - keyed by EpicAppId (string).</summary>
    Epic,

    /// <summary>
    /// Named (Blizzard/Riot/Xbox) game - no SteamAppId/EpicAppId; identified by
    /// the service plus the game's typed key. The eviction <c>key</c> carries the
    /// lowercased service name and the game key travels alongside as a separate
    /// argument, with the game name beside it.
    /// </summary>
    Named,

    /// <summary>Non-game service - keyed by service name (lowercased).</summary>
    Service
}
