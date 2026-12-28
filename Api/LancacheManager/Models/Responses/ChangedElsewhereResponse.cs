// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// 409 Conflict response body returned when a save targets a row that changed after the caller read it.
/// </summary>
public sealed class ChangedElsewhereResponse<T>
{
    /// <summary>Machine-readable, stable constant. Always <c>"changed-elsewhere"</c>.</summary>
    public string Error { get; init; } = "changed-elsewhere";

    /// <summary>The stored version as it now stands, so the caller starts again from it without a second request.</summary>
    public required T Current { get; init; }
}
