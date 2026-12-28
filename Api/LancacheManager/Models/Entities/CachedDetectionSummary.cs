// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.ComponentModel.DataAnnotations;

namespace LancacheManager.Models;

/// <summary>
/// Singleton row storing deduplicated on-disk cache totals computed after each detection scan.
/// Dashboard reads these values instead of re-statting files on every request.
/// </summary>
public class CachedDetectionSummary
{
    public const int SingletonId = 1;

    [Key]
    public int Id { get; set; } = SingletonId;

    public ulong GamesOnDiskBytes { get; set; }

    public int GamesOnDiskCount { get; set; }

    public ulong IdentifiedCacheBytes { get; set; }

    public ulong IdentifiedServiceBytes { get; set; }

    public int IdentifiedServiceCount { get; set; }

    /// <summary>
    /// Per-service totals for cache files no detection row claims, serialized from the last full
    /// detection scan. Null after an incremental scan, which has no cache index to measure.
    /// </summary>
    public string? UnmappedServicesJson { get; set; }

    public DateTime ComputedAtUtc { get; set; } = DateTime.UtcNow;
}
