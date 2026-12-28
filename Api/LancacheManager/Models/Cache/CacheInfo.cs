// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

public class CacheInfo
{
    /// <summary>
    /// The effective cache size limit (ConfiguredCacheSize if set, otherwise DriveCapacity)
    /// </summary>
    public long TotalCacheSize { get; set; }
    
    /// <summary>
    /// The configured cache size from CACHE_DISK_SIZE in .env file (0 if not configured)
    /// </summary>
    public long ConfiguredCacheSize { get; set; }
    
    /// <summary>
    /// The actual physical drive capacity
    /// </summary>
    public long DriveCapacity { get; set; }
    
    public long UsedCacheSize { get; set; }
    public long FreeCacheSize { get; set; }

    /// <summary>
    /// The enabled datasources whose cache disk did not answer this read, or whose cache folder or its mount point is
    /// missing. When any is listed, the sizes above leave its disk out, so they are shown with its name and never
    /// stored or exported as the cache's sizes.
    /// </summary>
    public List<string> DatasourcesNotAnswering { get; set; } = new();

    public double UsagePercent => TotalCacheSize > 0 ? (UsedCacheSize * 100.0) / TotalCacheSize : 0;
    public long TotalFiles { get; set; }
    public Dictionary<string, long> ServiceSizes { get; set; } = new();

    /// <summary>
    /// True after a scheduled or manual cache-file scan has produced a persisted result.
    /// False distinguishes the pre-first-scan state from a completed scan that found zero files.
    /// </summary>
    public bool HasCacheScan { get; set; }

    /// <summary>
    /// UTC timestamp of the last Rust cache-size scan used for <see cref="TotalFiles"/>.
    /// </summary>
    public DateTime? CacheScanTimestampUtc { get; set; }

    /// <summary>
    /// Total bytes in the cache directory from the last Rust cache-size scan.
    /// </summary>
    public long CacheScanTotalBytes { get; set; }

    /// <summary>
    /// True when the last cache file scan no longer matches the disk: mount used space has changed
    /// past the drift tolerance, a cache root could not be read, or a removal deleted cache files
    /// since the scan.
    /// </summary>
    public bool ScanStale { get; set; }
}
