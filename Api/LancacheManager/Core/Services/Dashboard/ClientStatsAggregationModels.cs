// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Core.Services;

/// <summary>
/// One client IP's traffic totals, as produced by the SQL <c>GROUP BY ClientIp</c> over Downloads.
/// </summary>
public readonly record struct ClientIpAggregate(
    string ClientIp,
    long TotalCacheHitBytes,
    long TotalCacheMissBytes,
    int TotalDownloads,
    double TotalDurationSeconds,
    DateTime LastActivityUtc);
