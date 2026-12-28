// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.ComponentModel.DataAnnotations;

namespace LancacheManager.Models;

public class SteamDepotMapping
{
    [Key]
    public long Id { get; set; }

    public long DepotId { get; set; }

    /// <summary>
    /// The name of the depot from PICS data (e.g., "Ubisoft Connect PC Client Content")
    /// Used as fallback display name for redistributable depots
    /// </summary>
    public string? DepotName { get; set; }

    public long AppId { get; set; }

    public string? AppName { get; set; }

    /// <summary>
    /// True if this app owns the depot (from depotfromapp PICS field)
    /// False if this app just references/uses the depot
    /// </summary>
    public bool IsOwner { get; set; } = false;

    public DateTime DiscoveredAt { get; set; } = DateTime.UtcNow;

    public string Source { get; set; } = "observed";

    public static SteamDepotMapping SelectOwner(IEnumerable<SteamDepotMapping> mappings) =>
        mappings
            .OrderBy(mapping => mapping.Source == "Prefill")
            .ThenBy(mapping => mapping.AppId)
            .First();
}
