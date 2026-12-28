// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Core.Services;

internal enum RemovalKind
{
    Steam,
    Epic,
    Named,
    Service
}

/// <summary>
/// What a removal deletes from the history. NewestLogEntryIdBefore is the newest LogEntries id when
/// the datasource's cache step began: a download with a newer row was logged during the removal
/// and its files may be on disk again, so the log step keeps it. A named game selects by its GameKey.
/// </summary>
internal sealed record RemovalSelection(
    IReadOnlyList<string> DatasourceNames,
    RemovalKind Kind,
    long? SteamAppId = null,
    string? GameName = null,
    string? Service = null,
    long? NewestLogEntryIdBefore = null,
    string? GameKey = null);

internal sealed record RemovalCleanupResult(int DownloadsDeleted, int LogEntriesDeleted);
