// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Infrastructure.Utilities;

/// <summary>
/// Utility class for parsing time periods and intervals.
/// Centralizes time parsing logic used across controllers and repositories.
/// </summary>
public static class TimeUtils
{
    /// <summary>
    /// Parses a time period string and returns a cutoff DateTime.
    /// Supports formats like "15m", "1h", "24h", "7d", "30d", "1w", "1m", "1y", etc.
    /// </summary>
    /// <param name="period">The time period string (e.g., "24h", "7d", "1w")</param>
    /// <returns>The cutoff DateTime, or null if period is null/empty/"all"</returns>
    public static DateTime? ParseTimePeriod(string? period)
    {
        DateTime referenceTime = DateTime.UtcNow;

        return period?.ToLower() switch
        {
            null or "" or "all" => null,
            "15m" => referenceTime.AddMinutes(-15),
            "30m" => referenceTime.AddMinutes(-30),
            "1h" => referenceTime.AddHours(-1),
            "6h" => referenceTime.AddHours(-6),
            "12h" => referenceTime.AddHours(-12),
            "24h" or "1d" => referenceTime.AddDays(-1),
            "48h" or "2d" => referenceTime.AddDays(-2),
            "7d" or "1w" => referenceTime.AddDays(-7),
            "14d" or "2w" => referenceTime.AddDays(-14),
            "30d" or "1m" => referenceTime.AddDays(-30),
            "90d" or "3m" => referenceTime.AddDays(-90),
            "365d" or "1y" => referenceTime.AddDays(-365),
            _ => null
        };
    }
}
