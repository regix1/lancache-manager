// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LancacheManager.Models;

/// <summary>
/// Records individual game prefill operations within a session.
/// Provides a history log of what was prefilled, when, and the result.
/// </summary>
public class PrefillHistoryEntry
{
    [Key]
    public long Id { get; set; }

    public Guid? RunId { get; set; }
    public long Sequence { get; set; }
    [MaxLength(500)]
    public string? Reason { get; set; }
    public PrefillRun? Run { get; set; }

    /// <summary>
    /// The session ID this entry belongs to (FK to PrefillSession.SessionId; varchar(50) column).
    /// </summary>
    [Required]
    [MaxLength(50)]
    public string SessionId { get; set; } = string.Empty;

    /// <summary>
    /// App ID of the game (numeric for Steam, string for Epic)
    /// </summary>
    [MaxLength(100)]
    public string AppId { get; set; } = string.Empty;

    /// <summary>
    /// Name of the game
    /// </summary>
    [MaxLength(200)]
    public string? AppName { get; set; }

    /// <summary>
    /// When the prefill for this game started
    /// </summary>
    public DateTime StartedAtUtc { get; set; }

    /// <summary>
    /// When the prefill for this game completed (null if still in progress)
    /// </summary>
    public DateTime? CompletedAtUtc { get; set; }

    /// <summary>
    /// Total bytes downloaded for this game
    /// </summary>
    public long BytesDownloaded { get; set; }

    /// <summary>
    /// Total bytes expected for this game
    /// </summary>
    public long TotalBytes { get; set; }

    /// <summary>
    /// Result status: InProgress, Completed, Cached, Failed, Canceled
    /// </summary>
    [Required]
    public PrefillHistoryEntryStatus Status { get; set; } = PrefillHistoryEntryStatus.Running;

    /// <summary>
    /// Error message if the prefill failed
    /// </summary>
    [MaxLength(500)]
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Navigation property to the parent session
    /// </summary>
    [ForeignKey("SessionId")]
    public PrefillSession? Session { get; set; }
}
