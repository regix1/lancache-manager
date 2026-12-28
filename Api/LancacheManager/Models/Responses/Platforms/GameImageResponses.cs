// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// Response for the current game-image cache generation number
/// </summary>
public class GameImageCacheVersionResponse
{
    public long Version { get; set; }
}

/// <summary>
/// Response listing every game image the server can serve, grouped by service ("steam",
/// "epicgames", "blizzard", "riot", "xbox") and keyed inside each service by the id the frontend
/// looks up, with the version each image's bytes were stored at. An id only names a game together
/// with its service. The frontend puts that version in the banner URL, so one game's new artwork
/// changes one URL instead of all of them.
/// </summary>
public class AvailableGameImagesResponse
{
    public Dictionary<string, Dictionary<string, long>> Images { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Response for clearing the game image cache
/// </summary>
public class ImageCacheClearResponse
{
    public string Message { get; set; } = string.Empty;
    public long CacheGeneration { get; set; }
}
