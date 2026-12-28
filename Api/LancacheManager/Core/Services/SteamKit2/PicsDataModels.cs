// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Core.Services.SteamKit2;

/// <summary>
/// Root structure for PICS JSON data
/// </summary>
public class PicsJsonData
{
    public PicsMetadata? Metadata { get; set; }
    public Dictionary<string, PicsDepotMapping>? DepotMappings { get; set; }
}

/// <summary>
/// Metadata for PICS JSON file
/// </summary>
public class PicsMetadata
{
    public DateTime LastUpdated { get; set; }
    public int TotalMappings { get; set; }
    public string Version { get; set; } = "1.0";
    public DateTime NextUpdateDue { get; set; }
    public uint LastChangeNumber { get; set; }   // PICS changelist position used for incremental updates
    // Apps this file lacks because a scan or the lancache-pics collector could not read them; the next scan asks for them again.
    public List<uint> PendingAppIds { get; set; } = [];
    public List<UndecidedDepot> UndecidedDepots { get; set; } = [];
}

/// <summary>
/// A depot that one game lists and whose owner a scan could not read. When that owner turns out to be a tool, the depot
/// goes to the game; until a scan has read the owner, the owner keeps it.
/// </summary>
public sealed record UndecidedDepot(uint DepotId, uint OwnerAppId, uint GameAppId);

/// <summary>
/// Depot mapping data in JSON format
/// </summary>
public class PicsDepotMapping
{
    public uint? OwnerId { get; set; }  // The app that owns this depot (from depotfromapp PICS field)
    public string? DepotName { get; set; }  // Name of the depot from PICS (e.g., "Ubisoft Connect PC Client Content")
    public List<uint>? AppIds { get; set; }
    public List<string?>? AppNames { get; set; }
    public string Source { get; set; } = "SteamKit2-PICS";
    public DateTime DiscoveredAt { get; set; }
}
