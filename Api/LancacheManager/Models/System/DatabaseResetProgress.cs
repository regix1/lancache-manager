// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>Shared typed SignalR payload for both full and selected-table database resets.</summary>
public sealed record DatabaseResetProgress(
    Guid? OperationId,
    bool IsProcessing,
    double PercentComplete,
    OperationStatus Status,
    string StageKey,
    string? Message,
    int? TablesCleared,
    int? TotalTables,
    int? FilesDeleted,
    DateTime Timestamp,
    IReadOnlyDictionary<string, object?> Context,
    // Set on a failed ending once the tables are known: a failure can follow the commit, and the pages
    // holding rows of these tables read them again instead of waiting for a Cleared event that never comes.
    IReadOnlyList<string>? ResetTables = null);
