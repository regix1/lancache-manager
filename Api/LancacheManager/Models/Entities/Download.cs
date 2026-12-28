// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json.Serialization;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Models;

public class Download : IUtcMarkable, IGameNameRow
{
    public long Id { get; set; }
    public string Service { get; set; } = string.Empty;
    public string ClientIp { get; set; } = string.Empty;

    // UTC timestamps - always stored in UTC for consistent querying
    public DateTime StartTimeUtc { get; set; }

    public DateTime EndTimeUtc { get; set; }

    public long CacheHitBytes { get; set; }
    public long CacheMissBytes { get; set; }
    public bool IsActive { get; set; }
    public bool IsEvicted { get; set; } = false;

    /// <summary>
    /// When the cache last evicted this download's files. Null for rows evicted before this
    /// version; read only while <see cref="IsEvicted"/> is true.
    /// </summary>
    public DateTime? EvictedAtUtc { get; set; }

    /// <summary>
    /// True when the row came from a prefill run's container. Written only by the manager's
    /// prefill marking pass, never by log ingest.
    /// </summary>
    public bool IsPrefill { get; set; }

    // New fields for game information
    public long? SteamAppId { get; set; }
    public string? GameName { get; set; }
    public string? GameImageUrl { get; set; }
    /// <summary>
    /// The last request URL, read server-side to extract game info. Never serialized: a CDN
    /// request URL can carry an account token, and every session that lists downloads would get it.
    /// </summary>
    [JsonIgnore]
    public string? LastUrl { get; set; }
    public long? DepotId { get; set; } // Steam depot ID extracted from URLs
    public string? EpicAppId { get; set; } // Epic Games app ID (string, unlike Steam's uint)

    /// <summary>
    /// Xbox / Microsoft Store ProductId (e.g. "9N..."). METADATA ONLY - carried for the
    /// DisplayCatalog art fetch and the GUID-to-name mapping. It is NOT the detection identity:
    /// a matched Xbox download canonicalizes to Service='xbox' + GameName=&lt;title&gt; with
    /// SteamAppId=NULL and EpicAppId=NULL (named-style, like Blizzard/Riot). No synthetic appId.
    /// </summary>
    public string? XboxAppId { get; set; }

    /// <summary>
    /// The Battle.net daemon's key for the game (the product code, e.g. "wow"). Null for rows
    /// written before this version.
    /// </summary>
    public string? BattleNetAppId { get; set; }

    /// <summary>
    /// The Riot daemon's key for the game (the patchline slug, e.g. "league_of_legends"). Null
    /// for rows written before this version.
    /// </summary>
    public string? RiotAppId { get; set; }

    /// <summary>
    /// The datasource this download belongs to (for multi-datasource support).
    /// Defaults to "default" for backward compatibility.
    /// </summary>
    public string Datasource { get; set; } = "default";

    /// <summary>
    /// Duration in seconds calculated from LogEntries (more accurate than EndTime - StartTime).
    /// This is populated by the repository when fetching downloads.
    /// Not stored in the database - marked with NotMapped.
    /// </summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public double? DurationSeconds { get; set; }

    // Computed properties need [JsonInclude] to be serialized
    [JsonInclude]
    public long TotalBytes => CacheHitBytes + CacheMissBytes;

    [JsonInclude]
    public double CacheHitPercent => TotalBytes > 0 ? (CacheHitBytes * 100.0) / TotalBytes : 0;

    /// <summary>
    /// Average download speed in bytes per second, calculated from total bytes and duration.
    /// Uses DurationSeconds from LogEntries if available, otherwise falls back to EndTime - StartTime.
    /// Returns 0 if duration is zero or negative.
    /// </summary>
    [JsonInclude]
    public double AverageBytesPerSecond
    {
        get
        {
            // Prefer duration calculated from LogEntries (more accurate)
            var duration = DurationSeconds ?? (EndTimeUtc - StartTimeUtc).TotalSeconds;
            return duration > 0 ? TotalBytes / duration : 0;
        }
    }

    public void MarkDateTimesAsUtc()
    {
        StartTimeUtc = StartTimeUtc.AsUtc();
        if (EndTimeUtc != default)
        {
            EndTimeUtc = EndTimeUtc.AsUtc();
        }
    }
}
