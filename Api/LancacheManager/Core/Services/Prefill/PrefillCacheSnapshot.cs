// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Core.Services;

public sealed class PrefillCacheSnapshot
{
    public required IReadOnlyList<CachedDepotInput> Depots { get; init; }
    public required IReadOnlyList<CacheAppScope> Scope { get; init; }
}
