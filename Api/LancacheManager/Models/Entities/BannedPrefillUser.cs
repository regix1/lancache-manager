// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.ComponentModel.DataAnnotations;

namespace LancacheManager.Models;

/// <summary>
/// Tracks banned prefill users. A ban holds the game <see cref="Username"/>, the person
/// (<see cref="BannedUserId"/>), or both; whichever matches first refuses the prefill.
/// </summary>
public class BannedPrefillUser
{
    [Key]
    public long Id { get; set; }

    /// <summary>
    /// The game username that was banned (stored lowercase for case-insensitive matching).
    /// Null when the banned session had none (anonymous services like Battle.net have no username).
    /// </summary>
    [MaxLength(100)]
    public string? Username { get; set; }

    /// <summary>
    /// The banned person: the account id (UserAccount.Id), or for a guest the auth-session id
    /// (UserSession.Id / DaemonSession.UserId GUID). It stays on that session; the browser's ban cookie names the
    /// guest's earlier sessions. Null for a ban of a username alone.
    /// </summary>
    public Guid? BannedUserId { get; set; }

    /// <summary>
    /// Reason for the ban (optional, for admin reference)
    /// </summary>
    [MaxLength(500)]
    public string? BanReason { get; set; }

    /// <summary>
    /// SessionId of the auth session that was banned (for reference)
    /// </summary>
    [MaxLength(100)]
    public string? BannedBySessionId { get; set; }

    /// <summary>
    /// When the ban was created
    /// </summary>
    public DateTime BannedAtUtc { get; set; }

    /// <summary>
    /// Who issued the ban (admin SessionId or "system")
    /// </summary>
    [MaxLength(100)]
    public string? BannedBy { get; set; }

    /// <summary>
    /// Whether the ban has been lifted
    /// </summary>
    public bool IsLifted { get; set; }

    /// <summary>
    /// When the ban was lifted (if applicable)
    /// </summary>
    public DateTime? LiftedAtUtc { get; set; }

    /// <summary>
    /// Who lifted the ban (if applicable)
    /// </summary>
    [MaxLength(100)]
    public string? LiftedBy { get; set; }
}
