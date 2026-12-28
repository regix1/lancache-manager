// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace LancacheManager.Models;

/// <summary>
/// Which removal path a whole-service count or removal takes under the active removal mode.
/// Serialized as camelCase strings on the wire to match the frontend union.
/// </summary>
[JsonConverter(typeof(ServiceRemovalPathJsonConverter))]
public enum ServiceRemovalPath
{
    /// <summary>Removes cache files via the service's logged URLs.</summary>
    Logged,

    /// <summary>Removes cache files for a service with no logged URLs via the unmapped list.</summary>
    NoLog
}

/// <summary>
/// Serializes <see cref="ServiceRemovalPath"/> as camelCase strings ("logged", "noLog").
/// </summary>
internal sealed class ServiceRemovalPathJsonConverter : JsonStringEnumConverter<ServiceRemovalPath>
{
    public ServiceRemovalPathJsonConverter()
        : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    {
    }
}
