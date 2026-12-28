// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// Metadata for eviction removal operations stored in OperationInfo.Metadata.
/// Captures scope/key so the active-removals endpoint can reconstruct the notification
/// context on page refresh (recovery path).
/// </summary>
public class EvictionRemovalMetadata
{
    /// <summary>
    /// The eviction scope: "steam", "epic", "service", or "named".
    /// Null means a bulk (all-evicted) removal triggered by the reconciliation scan.
    /// </summary>
    public string? Scope { get; set; }

    /// <summary>
    /// The entity key within the scope:
    /// - steam: steamAppId as string (e.g. "480")
    /// - epic:  epicAppId (e.g. "fn")
    /// - service: service name (e.g. "steam")
    /// - named: service name (the game is <see cref="GameName"/>, its typed key <see cref="GameKey"/>)
    /// - null: bulk removal (no specific entity)
    /// </summary>
    public string? Key { get; set; }

    /// <summary>
    /// Optional resolved game name for display in the frontend notification bar.
    /// Populated for steam/epic scopes when a CachedGameDetection row exists, and for the named scope.
    /// </summary>
    public string? GameName { get; set; }

    /// <summary>
    /// The game's typed key (product code, patchline or product id): set for a Named scope whose
    /// request carried a key; null otherwise.
    /// </summary>
    public string? GameKey { get; set; }
}
