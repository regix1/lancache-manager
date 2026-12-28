// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// Real-time download speed information for a single game/depot
/// </summary>
public class GameSpeedInfo
{
    /// <summary>
    /// Stable client-qualified traffic identity used by current-activity consumers.
    /// </summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// Steam depot ID (or equivalent identifier for other services)
    /// </summary>
    public long DepotId { get; set; }

    /// <summary>
    /// Game name (if resolved from depot mapping)
    /// </summary>
    public string? GameName { get; set; }

    /// <summary>
    /// True when GameName is a title the lookup found; false when it is the service's own label
    /// standing in for a failed lookup
    /// </summary>
    public bool GameNameResolved { get; set; }

    /// <summary>
    /// Game app ID (if resolved from depot mapping)
    /// </summary>
    public long? SteamAppId { get; set; }

    /// <summary>
    /// Epic app ID (if resolved from the Epic CDN patterns)
    /// </summary>
    public string? EpicAppId { get; set; }

    /// <summary>
    /// Battle.net product code (if resolved from the TACT product)
    /// </summary>
    public string? BattleNetAppId { get; set; }

    /// <summary>
    /// Riot patchline (if resolved from the CDN host)
    /// </summary>
    public string? RiotAppId { get; set; }

    /// <summary>
    /// Xbox product ID (if resolved from the Xbox CDN patterns)
    /// </summary>
    public string? XboxAppId { get; set; }

    /// <summary>
    /// Service name (steam, origin, epic, etc.)
    /// </summary>
    public string Service { get; set; } = string.Empty;

    /// <summary>
    /// Client IP address for this speed entry
    /// </summary>
    public string ClientIp { get; set; } = string.Empty;

    /// <summary>
    /// Current download speed in bytes per second
    /// </summary>
    public double BytesPerSecond { get; set; }

    /// <summary>
    /// Total bytes downloaded in the current window
    /// </summary>
    public long TotalBytes { get; set; }

    /// <summary>
    /// Number of requests in the current window
    /// </summary>
    public int RequestCount { get; set; }

    /// <summary>
    /// Cache hit bytes in the current window
    /// </summary>
    public long CacheHitBytes { get; set; }

    /// <summary>
    /// Cache miss bytes in the current window
    /// </summary>
    public long CacheMissBytes { get; set; }

    /// <summary>
    /// Cache hit percentage in the current window
    /// </summary>
    public double CacheHitPercent => TotalBytes > 0 ? (double)CacheHitBytes / TotalBytes * 100 : 0;

    /// <summary>
    /// Whether this game's cache data has been evicted by nginx
    /// </summary>
    public bool IsEvicted { get; set; }

    /// <summary>
    /// First completion retained for the inferred download session.
    /// </summary>
    public DateTime FirstSeenUtc { get; set; }

    /// <summary>
    /// Newest completion retained for the inferred download session.
    /// </summary>
    public DateTime LastSeenUtc { get; set; }

    /// <summary>
    /// Absolute boundary at which this row stops representing current activity.
    /// </summary>
    public DateTime ActiveUntilUtc { get; set; }

    /// <summary>
    /// Source-scoped evidence that contributes to this merged row.
    /// </summary>
    public List<DownloadSource> Sources { get; set; } = new();

}

/// <summary>
/// Current download evidence from one physical log source and its logical datasource aliases.
/// </summary>
public class DownloadSource
{
    public List<string> Datasources { get; set; } = new();
    public List<long> DepotIds { get; set; } = new();
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public DateTime ActiveUntilUtc { get; set; }
    public DateTime MeasuredUntilUtc { get; set; }
    public double BytesPerSecond { get; set; }
    public long TotalBytes { get; set; }
    public int RequestCount { get; set; }
    public long CacheHitBytes { get; set; }
    public long CacheMissBytes { get; set; }
}

/// <summary>
/// Real-time download speed information for a single client
/// </summary>
public class ClientSpeedInfo
{
    /// <summary>
    /// Client IP address
    /// </summary>
    public string ClientIp { get; set; } = string.Empty;

    /// <summary>
    /// Current download speed in bytes per second
    /// </summary>
    public double BytesPerSecond { get; set; }

    /// <summary>
    /// Total bytes downloaded in the current window
    /// </summary>
    public long TotalBytes { get; set; }

    /// <summary>
    /// Number of active game downloads
    /// </summary>
    public int ActiveGames { get; set; }

    /// <summary>
    /// Cache hit bytes in the current window
    /// </summary>
    public long CacheHitBytes { get; set; }

    /// <summary>
    /// Cache miss bytes in the current window
    /// </summary>
    public long CacheMissBytes { get; set; }

    /// <summary>
    /// Latest activity boundary among this client's retained game rows.
    /// </summary>
    public DateTime ActiveUntilUtc { get; set; }

}

/// <summary>
/// Complete snapshot of current download speeds
/// </summary>
public class DownloadSpeedSnapshot
{
    /// <summary>
    /// Current snapshot wire contract version.
    /// </summary>
    public int Version { get; set; } = 2;

    /// <summary>
    /// Manager-process identity for revision ordering.
    /// </summary>
    public string StreamId { get; set; } = string.Empty;

    /// <summary>
    /// Strictly increasing revision within <see cref="StreamId"/>.
    /// </summary>
    public long Revision { get; set; }

    /// <summary>
    /// Timestamp when this snapshot was taken (UTC)
    /// </summary>
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Whether the current native child has supplied a valid snapshot and is still running.
    /// </summary>
    public bool IsAvailable { get; set; }

    /// <summary>
    /// Total download speed across all games/clients in bytes per second
    /// </summary>
    public double TotalBytesPerSecond { get; set; }

    /// <summary>
    /// Per-game speed breakdown
    /// </summary>
    public List<GameSpeedInfo> GameSpeeds { get; set; } = new();

    /// <summary>
    /// Per-client speed breakdown
    /// </summary>
    public List<ClientSpeedInfo> ClientSpeeds { get; set; } = new();

    /// <summary>
    /// Size of the rolling window in seconds
    /// </summary>
    public int WindowSeconds { get; set; }

    /// <summary>
    /// Number of log entries in the current window
    /// </summary>
    public int EntriesInWindow { get; set; }

    /// <summary>
    /// Whether active downloads are detected
    /// </summary>
    public bool HasActiveDownloads => GameSpeeds.Count > 0;
}

/// <summary>
/// Historical speed snapshot for a time period
/// </summary>
public class SpeedHistorySnapshot
{
    /// <summary>
    /// Start of the query period (UTC)
    /// </summary>
    public DateTime PeriodStartUtc { get; set; }

    /// <summary>
    /// End of the query period (UTC)
    /// </summary>
    public DateTime PeriodEndUtc { get; set; }

    /// <summary>
    /// Duration of the period in minutes
    /// </summary>
    public int PeriodMinutes { get; set; }

    /// <summary>
    /// Total bytes downloaded across all games
    /// </summary>
    public long TotalBytes { get; set; }

    /// <summary>
    /// Average speed across the entire period
    /// </summary>
    public double AverageBytesPerSecond { get; set; }

    /// <summary>
    /// Total number of download sessions in the period
    /// </summary>
    public int TotalSessions { get; set; }
}
