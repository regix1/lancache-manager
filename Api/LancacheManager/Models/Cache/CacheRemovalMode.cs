// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace LancacheManager.Models;

/// <summary>
/// Controls how game and service removals locate cache slices on disk.
/// Serialized as camelCase strings on the wire to match the frontend union.
/// </summary>
[JsonConverter(typeof(CacheRemovalModeJsonConverter))]
public enum CacheRemovalMode
{
    /// <summary>
    /// Walks cache key headers (with the per-datasource key index) so files behind eviction gaps
    /// or non-standard slice sizes are found, and removes no-log services from the unmapped list.
    /// First member, so an absent stored value deserializes to Thorough.
    /// </summary>
    Thorough,

    /// <summary>
    /// Probes logged addresses and ranges directly without walking cache headers.
    /// </summary>
    Fast
}

/// <summary>
/// Serializes <see cref="CacheRemovalMode"/> as camelCase strings ("thorough", "fast").
/// Mirrors <see cref="GameDetectionScanModeJsonConverter"/> so System.Text.Json always emits
/// camelCase member names and rejects integer values.
/// </summary>
internal sealed class CacheRemovalModeJsonConverter : JsonStringEnumConverter<CacheRemovalMode>
{
    public CacheRemovalModeJsonConverter()
        : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    {
    }
}

/// <summary>
/// Request body for updating the cache removal mode setting.
/// </summary>
public class CacheRemovalModeRequest
{
    public CacheRemovalMode Mode { get; set; } = CacheRemovalMode.Thorough;
}

/// <summary>
/// Response body for reading the cache removal mode setting.
/// </summary>
public class CacheRemovalModeResponse
{
    public CacheRemovalMode Mode { get; set; } = CacheRemovalMode.Thorough;
}
