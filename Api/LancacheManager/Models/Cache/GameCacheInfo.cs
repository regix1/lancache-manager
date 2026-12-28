// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

public class GameCacheInfo
{
    [System.Text.Json.Serialization.JsonPropertyName("steam_app_id")]
    public long SteamAppId { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("game_name")]
    public string GameName { get; set; } = string.Empty;

    /// <summary>
    /// True when this entry stands for a Steam depot no game could be matched to, so
    /// GameName is a placeholder.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("is_unresolved_depot")]
    public bool IsUnresolvedDepot { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("cache_files_found")]
    public int CacheFilesFound { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("total_size_bytes")]
    public ulong TotalSizeBytes { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("depot_ids")]
    public List<uint> DepotIds { get; set; } = new List<uint>();

    [System.Text.Json.Serialization.JsonPropertyName("sample_urls")]
    public List<string> SampleUrls { get; set; } = new List<string>();

    /// <summary>
    /// List of datasource names where this game's cache files were found.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("datasources")]
    public List<string> Datasources { get; set; } = new List<string>();

    /// <summary>
    /// The service/platform this game belongs to (e.g. "steam", "epicgames").
    /// Defaults to "steam" for backward compatibility with Rust-detected games.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("service")]
    public string? Service { get; set; }

    /// <summary>
    /// Banner URL from Downloads.GameImageUrl (and EpicGameMappings when needed), set when serving cached detection.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("image_url")]
    public string? ImageUrl { get; set; }

    /// <summary>
    /// The Epic Games store App ID, used by the frontend GameImage component to proxy
    /// image requests through /api/game-images/epic/{epicAppId}/header.
    /// Only populated for Epic games (Service == "epicgames").
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("epic_app_id")]
    public string? EpicAppId { get; set; }

    /// <summary>
    /// The Battle.net product code of a Blizzard game; null for other stores. Two editions sharing a
    /// title are two games, and a renamed game keeps one key.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("battle_net_app_id")]
    public string? BattleNetAppId { get; set; }

    /// <summary>
    /// The Riot patchline of a Riot game; null for other stores.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("riot_app_id")]
    public string? RiotAppId { get; set; }

    /// <summary>
    /// The Xbox Store product id of an Xbox game; null for other stores.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("xbox_app_id")]
    public string? XboxAppId { get; set; }

    /// <summary>
    /// True when ALL associated downloads for this game are evicted.
    /// Games with no matching downloads are NOT considered evicted.
    /// Computed at query time - not persisted to the database.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("is_evicted")]
    public bool IsEvicted { get; set; } = false;

    /// <summary>
    /// Slice sizes of the game's ranged cache files in bytes, ascending and comma separated
    /// ("1048576" or "1048576,8388608"); null when detection resolved none of its files.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("slice_sizes")]
    public string? SliceSizes { get; set; }

    /// <summary>
    /// Number of Downloads rows with IsEvicted = true for this game.
    /// Non-zero even when the game still has active cache files (partial eviction).
    /// Populated in GetCachedDetectionAsync via GROUP BY query.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("evicted_downloads_count")]
    public int EvictedDownloadsCount { get; set; } = 0;

    /// <summary>
    /// Sum of (CacheHitBytes + CacheMissBytes) for all evicted Downloads rows for this game.
    /// Represents the data volume of the evicted portion.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("evicted_bytes")]
    public ulong EvictedBytes { get; set; } = 0;

    /// <summary>
    /// Sample URLs from LogEntries associated with evicted Downloads for this game.
    /// Populated in GetCachedDetectionAsync. Empty when no evicted downloads exist.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("evicted_sample_urls")]
    public List<string> EvictedSampleUrls { get; set; } = new List<string>();

    /// <summary>
    /// Distinct depot IDs from evicted Downloads rows for this game (Steam only).
    /// Populated in GetCachedDetectionAsync. Empty for Epic games.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("evicted_depot_ids")]
    public List<uint> EvictedDepotIds { get; set; } = new List<uint>();
}
