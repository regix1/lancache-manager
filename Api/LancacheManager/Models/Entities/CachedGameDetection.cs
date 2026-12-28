// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.ComponentModel.DataAnnotations;

namespace LancacheManager.Models;

/// <summary>
/// Database-persisted cache of game detection results
/// Stores results from game cache detection to survive backend restarts
/// </summary>
public class CachedGameDetection
{
    [Key]
    public long Id { get; set; }

    public long SteamAppId { get; set; }

    public string GameName { get; set; } = string.Empty;

    public int CacheFilesFound { get; set; }

    public ulong TotalSizeBytes { get; set; }

    /// <summary>
    /// JSON-serialized list of depot IDs
    /// </summary>
    public string DepotIdsJson { get; set; } = "[]";

    /// <summary>
    /// JSON-serialized list of sample URLs
    /// </summary>
    public string SampleUrlsJson { get; set; } = "[]";

    /// <summary>
    /// JSON-serialized list of datasource names where this game was found
    /// </summary>
    public string DatasourcesJson { get; set; } = "[]";

    /// <summary>
    /// The service/platform this game belongs to (e.g. "steam", "epicgames").
    /// Null defaults to "steam" for backward compatibility.
    /// </summary>
    public string? Service { get; set; }

    /// <summary>
    /// The Epic Games store App ID (string). Only populated for Epic games.
    /// </summary>
    public string? EpicAppId { get; set; }

    /// <summary>
    /// The Battle.net product code of a Blizzard game; null for other stores.
    /// </summary>
    public string? BattleNetAppId { get; set; }

    /// <summary>
    /// The Riot patchline of a Riot game; null for other stores.
    /// </summary>
    public string? RiotAppId { get; set; }

    /// <summary>
    /// The Xbox Store product id of an Xbox game; null for other stores.
    /// </summary>
    public string? XboxAppId { get; set; }

    /// <summary>
    /// When this game was last detected in cache
    /// </summary>
    public DateTime LastDetectedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When this record was created
    /// </summary>
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Persisted. True when ALL associated downloads for this game are evicted.
    /// Games with no matching downloads are NOT considered evicted.
    /// Backfilled on migration: set to true where CacheFilesFound = 0.
    /// </summary>
    public bool IsEvicted { get; set; } = false;

    /// <summary>
    /// True when this row stands for a Steam depot no game could be matched to.
    /// </summary>
    public bool IsUnresolvedDepot { get; set; }

    /// <summary>
    /// Cache slice sizes detected for this game, in bytes, comma-separated ascending
    /// (for example "1048576" or "1048576,8388608").
    /// </summary>
    public string? SliceSizes { get; set; }
}
