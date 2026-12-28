// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json.Serialization;

namespace LancacheManager.Models;

[JsonConverter(typeof(JsonStringEnumConverter<EpicMappingStatus>))]
public enum EpicMappingStatus
{
    Idle,
    Authenticating,
    RefreshingCatalog,
    Completed,
    Unknown
}
