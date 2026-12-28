// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.ComponentModel.DataAnnotations;

namespace LancacheManager.Models;

/// <summary>
/// Database-persisted cache of service detection results
/// Stores results from service cache detection to survive backend restarts
/// </summary>
public class CachedServiceDetection
{
    [Key]
    public long Id { get; set; }

    [Required]
    [MaxLength(100)]
    public string ServiceName { get; set; } = string.Empty;

    public int CacheFilesFound { get; set; }

    public ulong TotalSizeBytes { get; set; }

    /// <summary>
    /// JSON-serialized list of sample URLs
    /// </summary>
    public string SampleUrlsJson { get; set; } = "[]";

    /// <summary>
    /// JSON-serialized list of datasource names where this service was found
    /// </summary>
    public string DatasourcesJson { get; set; } = "[]";

    /// <summary>
    /// When this service was last detected in cache
    /// </summary>
    public DateTime LastDetectedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When this record was created
    /// </summary>
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Persisted. True when the service's cache files have been evicted (first removal step completed).
    /// The DB row is retained until the user finalizes the removal (second step).
    /// </summary>
    public bool IsEvicted { get; set; } = false;
}
