// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Core.Services;

public sealed record GeoIpLookup(
    string? CountryCode,
    string? CountryName,
    string? RegionName,
    string? City,
    string? Timezone,
    string? IspName);
