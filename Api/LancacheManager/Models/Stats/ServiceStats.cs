// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json.Serialization;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Models;

public class ServiceStats : IUtcMarkable
{
    public string Service { get; set; } = string.Empty;
    public long TotalCacheHitBytes { get; set; }
    public long TotalCacheMissBytes { get; set; }
    [JsonInclude]
    public long TotalBytes => TotalCacheHitBytes + TotalCacheMissBytes;

    [JsonInclude]
    public double CacheHitPercent => TotalBytes > 0 ? (TotalCacheHitBytes * 100.0) / TotalBytes : 0;
    public int TotalDownloads { get; set; }

    // UTC timestamps - always stored in UTC for consistent querying
    public DateTime LastActivityUtc { get; set; }

    public void MarkDateTimesAsUtc()
    {
        LastActivityUtc = LastActivityUtc.AsUtc();
    }
}
