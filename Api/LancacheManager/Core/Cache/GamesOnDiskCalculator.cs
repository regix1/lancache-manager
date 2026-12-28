// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;

namespace LancacheManager.Core;

/// <summary>
/// Identity keys for cache-on-disk aggregates. Per-row byte totals are measured once by the
/// detection scan and persisted in <see cref="CachedDetectionSummary"/> for fast dashboard reads.
/// </summary>
public static class GamesOnDiskCalculator
{
    /// <summary>
    /// Stable per-game attribution key. Mirrors <c>GameCacheDetectionService.BuildGameIdentityKey</c>
    /// and the persistence buckets in <c>GameCacheDetectionDataService.SaveGamesAsync</c> exactly.
    /// Named (Blizzard/Riot) games ALL have <see cref="GameCacheInfo.SteamAppId"/> == 0, so keying them
    /// on <c>steam:0</c> collapsed every named game into a single bucket — each one overwrote the same
    /// entry and they all read back the last-written game's size. Named games must therefore key on
    /// <c>(Service, GameKey)</c>, or <c>(Service, GameName)</c> when they have no key, using the Rust
    /// composite-key separator (<c>\x01</c>, which cannot appear in a service or game name) so each
    /// resolves its OWN on-disk size.
    /// Forwards to <see cref="GetDownloadGameKey"/>, which applies these same branches to the
    /// <see cref="Download"/> column shape. Two hand-maintained copies of one rule cannot be kept
    /// identical by inspection, and they must return byte-identical keys for the same game or the
    /// per-game download figures stop joining against the on-disk figures.
    /// </summary>
    public static string GetGameKey(GameCacheInfo game) =>
        GetDownloadGameKey(game.SteamAppId, game.EpicAppId, game.Service, game.GameName, game.BattleNetAppId ?? game.RiotAppId ?? game.XboxAppId);

    /// <summary>
    /// Stable per-game attribution key, taken column by column so it serves both a
    /// <see cref="Download"/> row and the <see cref="GameCacheInfo"/> shape behind
    /// <see cref="GetGameKey"/>. A named game carries <c>SteamAppId</c> 0 in
    /// <see cref="GameCacheInfo"/> and NULL in a <see cref="Download"/> row
    /// (<see cref="Download.SteamAppId"/> is <c>long?</c>), so the named branches accept 0 as well as
    /// NULL. A named game with a <paramref name="gameKey"/> (product code, patchline or product id)
    /// keys on <c>namedkey:</c> plus that key; one without keys on <c>named:</c> plus its name, so a
    /// key and a name never collide. The empty-name test is <c>!= ""</c> rather than
    /// <c>IsNullOrEmpty</c>, so a row with no recorded name still keys on its service instead of
    /// dropping into the Steam bucket.
    /// </summary>
    public static string GetDownloadGameKey(long? steamAppId, string? epicAppId, string? service, string? gameName, string? gameKey)
    {
        if (!string.IsNullOrEmpty(epicAppId))
        {
            return $"epic:{epicAppId}";
        }

        // Two editions sharing a title are two games, and a renamed game stays one, so a named game
        // with a key keys on the key and never on its name.
        if ((steamAppId is null || steamAppId == 0) && service != null && gameKey != null)
        {
            return $"namedkey:{service.ToLowerInvariant()}\x01{gameKey}";
        }

        if ((steamAppId is null || steamAppId == 0) && service != null && gameName != "")
        {
            return $"named:{service.ToLowerInvariant()}\x01{gameName}";
        }

        return $"steam:{steamAppId ?? 0}";
    }

    public static string GetServiceKey(ServiceCacheInfo service) =>
        service.ServiceName.ToLowerInvariant();
}
