// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// Metadata for removal operations (game, service, corruption) stored in OperationInfo.Metadata.
/// Extends UnifiedOperationTracker with removal-specific metrics.
/// </summary>
public class RemovalMetrics
{
    /// <summary>
    /// Entity key for composite lookups - appId.ToString() for games, serviceName.ToLowerInvariant() for services/corruption.
    /// </summary>
    public string EntityKey { get; set; } = string.Empty;

    /// <summary>
    /// Display name - game name or service name.
    /// </summary>
    public string? EntityName { get; set; }

    /// <summary>
    /// Scope discriminator for game removals - "steam", "epic" or "named".
    /// Null for non-game removal types (service, corruption).
    /// Mirrors the convention used by EvictionRemovalMetadata.Scope.
    /// </summary>
    public string? EntityKind { get; set; }

    /// <summary>
    /// True when a service-scoped count walks the full unmapped cache tree instead of probing logged URLs.
    /// </summary>
    public bool FullScan { get; set; }

    /// <summary>
    /// Cache service of a game removal - the named route's service, "epicgames" for Epic.
    /// Null for Steam and for non-game removal types.
    /// </summary>
    public string? Service { get; set; }

    /// <summary>
    /// Epic identifier (game name / slug) for Epic game removals.
    /// Null for Steam removals and non-game removal types.
    /// </summary>
    public string? EpicAppId { get; set; }

    /// <summary>
    /// Typed key of a named game removal (product code, patchline or product id).
    /// Null for Steam, Epic, keyless games and non-game removal types.
    /// </summary>
    public string? GameKey { get; set; }

    /// <summary>
    /// Number of cache files deleted so far.
    /// </summary>
    public int FilesDeleted { get; set; }

    /// <summary>
    /// Total bytes freed by deletion.
    /// </summary>
    public long BytesFreed { get; set; }

    /// <summary>
    /// Files processed so far (used by corruption removal).
    /// </summary>
    public int FilesProcessed { get; set; }

    /// <summary>
    /// Total files to process (used by corruption removal).
    /// </summary>
    public int TotalFiles { get; set; }

    /// <summary>Corruption method for method-aware removal restore; null for other removal types.</summary>
    public CorruptionDetectionMethod? DetectionMethod { get; set; }

    /// <summary>
    /// Exact persisted corruption scan used by a corruption-removal operation.
    /// Null for game/service removals. Snapshot deletion uses this identity to avoid
    /// deleting evidence while the matching removal can still mutate cache files.
    /// </summary>
    public Guid? CorruptionScanId { get; set; }
}
