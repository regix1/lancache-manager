// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json.Serialization;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Mirror of the Rust log remover's polled progress JSON.
/// </summary>
public class LogRemovalProgress : RustProgressBase
{
    [JsonPropertyName("files_processed")]
    public int FilesProcessed { get; set; }

    [JsonPropertyName("lines_processed")]
    public long LinesProcessed { get; set; }

    [JsonPropertyName("lines_removed")]
    public long LinesRemoved { get; set; }

    /// <summary>
    /// The child's own sentence; on a failed run it is the reason, such as the PUID/PGID hint for a log
    /// file it could not modify.
    /// </summary>
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    /// <summary>
    /// Removed-line counts per stem for the REWRITTEN (monolithic) sources. Deleted
    /// per-service series report nothing here; their stems are cleared outright.
    /// </summary>
    [JsonPropertyName("lines_removed_by_stem")]
    public Dictionary<string, long>? LinesRemovedByStem { get; set; }

    /// <summary>
    /// The already-read subset of <see cref="LinesRemovedByStem"/>; the amount each
    /// stem's saved position comes back by.
    /// </summary>
    [JsonPropertyName("lines_removed_before_position_by_stem")]
    public Dictionary<string, long>? LinesRemovedBeforePositionByStem { get; set; }

    /// <summary>
    /// The names of the logs that can hold the service and whose status could not be read; the child then
    /// changed no log. It leaves an empty list out of its file.
    /// </summary>
    [JsonPropertyName("unreadable_sources")]
    public List<string>? UnreadableSources { get; set; }
}
