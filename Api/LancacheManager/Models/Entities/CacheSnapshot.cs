// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// Periodic snapshot of cache size for historical tracking.
/// Allows showing estimated used space for past time periods.
/// </summary>
public class CacheSnapshot
{
    public long Id { get; set; }

    /// <summary>
    /// Timestamp when this snapshot was recorded (UTC)
    /// </summary>
    public DateTime TimestampUtc { get; set; }

    /// <summary>
    /// Used cache size in bytes at the time of snapshot
    /// </summary>
    public long UsedCacheSize { get; set; }

    /// <summary>
    /// Total cache capacity in bytes at the time of snapshot
    /// </summary>
    public long TotalCacheSize { get; set; }
}
