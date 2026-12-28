// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Configuration;

/// <summary>
/// Optional cache-key scheme selection for a datasource. Auto preserves log-topology
/// inference; explicit values are used when a non-stock log layout cannot be inferred.
/// </summary>
public enum DatasourceSchemeOverride
{
    Auto,
    Monolithic,
    BareMetal
}
