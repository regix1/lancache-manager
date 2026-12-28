// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Core.Services;

internal readonly record struct CachedGameUnevictTargets(
    IReadOnlyList<long> SteamGameAppIds,
    IReadOnlyList<string> EpicAppIds,
    IReadOnlyList<NamedGameKey> NamedGameKeys);

/// <summary>
/// Identity of a named (Blizzard, Riot or Xbox) game in the detection and eviction layer, used where
/// neither SteamAppId nor EpicAppId exists: the lowercased Service plus the game's key (product code,
/// patchline or product id). The identity holds no name, so a renamed game stays one game and two
/// editions sharing a title stay two. A row without a key has no identity and is left out where it
/// is read.
/// </summary>
internal readonly record struct NamedGameKey(string Service, string GameKey)
{
    internal static NamedGameKey For(string service, string gameKey) => new(service.ToLowerInvariant(), gameKey);
}
