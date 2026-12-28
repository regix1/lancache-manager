// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// Response for the metrics update interval get/set endpoints.
/// </summary>
public class MetricsIntervalResponse
{
    public int Interval { get; set; }
}

/// <summary>
/// Response for the per-game metrics limit get/set endpoints.
/// </summary>
public class MetricsGameLimitResponse
{
    public int GameLimit { get; set; }
}
