// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json.Serialization;

namespace LancacheManager.Models;

/// <summary>
/// Status values for a persisted <see cref="PrefillSession"/> record.
/// Serialized as PascalCase strings on the wire to preserve the existing JSON contract.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PrefillSessionStatus
{
    Active,
    Orphaned,
    Cleaned,
    Canceled
}

/// <summary>
/// Status values for a <see cref="PrefillHistoryEntry"/> record.
/// Serialized as PascalCase strings on the wire to preserve the existing JSON contract.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PrefillHistoryEntryStatus
{
    Running,
    Completed,
    Cached,
    Failed,
    Canceled,
    Skipped
}
