// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.ComponentModel.DataAnnotations;

namespace LancacheManager.Models;

/// <summary>
/// Persisted record of prefill daemon sessions.
/// Allows tracking sessions across app restarts and provides admin visibility.
/// </summary>
public class PrefillSession
{
    [Key]
    public long Id { get; set; }

    /// <summary>
    /// The daemon session ID (16-char hex daemon-local id; varchar(50) column).
    /// </summary>
    [Required]
    [MaxLength(50)]
    public string SessionId { get; set; } = string.Empty;

    /// <summary>
    /// SessionId of the auth session that created this prefill session (UserSession.Id, native uuid column).
    /// </summary>
    [Required]
    public Guid CreatedBySessionId { get; set; }

    /// <summary>
    /// The account behind <see cref="CreatedBySessionId"/>, copied in at insert so the row still
    /// names its owner once that auth session row is gone. Resolving it through <c>UserSessions</c>
    /// instead exposes every prefill row whose session has been deleted. Null for API-key requests,
    /// for authentication turned off, and for rows written before this column existed.
    /// </summary>
    public Guid? CreatedByAccountId { get; set; }

    /// <summary>
    /// Docker container ID (if still running)
    /// </summary>
    [MaxLength(100)]
    public string? ContainerId { get; set; }

    /// <summary>
    /// Docker container name
    /// </summary>
    [MaxLength(100)]
    public string? ContainerName { get; set; }

    /// <summary>
    /// The prefill account username used for login (stored lowercase for ban identification)
    /// </summary>
    [MaxLength(100)]
    public string? AccountUsername { get; set; }

    /// <summary>
    /// Platform identifier (Steam or Epic). Defaults to Steam for backward compatibility.
    /// </summary>
    [Required]
    public PrefillPlatform Platform { get; set; } = PrefillPlatform.Steam;

    /// <summary>
    /// Session status: Active, Orphaned, Cleaned, Canceled
    /// </summary>
    [Required]
    public PrefillSessionStatus Status { get; set; } = PrefillSessionStatus.Active;

    /// <summary>
    /// Whether the user is currently authenticated with Steam
    /// </summary>
    public bool IsAuthenticated { get; set; }

    /// <summary>
    /// Whether a prefill operation is currently running
    /// </summary>
    public bool IsPrefilling { get; set; }

    /// <summary>
    /// Whether this row represents a persistent (system-owned, deterministically-named) daemon
    /// container rather than a guest/temporary session. Derived at insert/reactivate time from the
    /// container naming convention (see <c>PrefillSessionService.IsPersistentContainerName</c>);
    /// pre-existing rows default to false since legacy container names used a random suffix and cannot
    /// be reliably backfilled.
    /// </summary>
    public bool IsPersistent { get; set; }

    /// <summary>
    /// A person canceled this container's last sign-in, so the daemon's drop code for that cancel starts no
    /// automatic sign-in, also after a manager restart or a recreate. Cleared by the next applied sign-in or
    /// the next sign-in a person starts.
    /// </summary>
    public bool LoginCanceledByPerson { get; set; }

    /// <summary>
    /// The daemon reached logged-in while <see cref="LoginCanceledByPerson"/> still held. The cancel's own
    /// auth-lost leaves this clear and does not sign in. A later connection drop clears the mark and signs in
    /// once, including after a manager restart. Cleared with the mark.
    /// </summary>
    public bool LoggedInWhilePersonCanceled { get; set; }

    /// <summary>
    /// The daemon reported this signed-in container signed out without the drop code, as Steam, Epic and Xbox do
    /// when the account is logged off, or a person's Log out of it landed, so a manager restart or a recreate does not
    /// sign it in again with the saved login. Cleared by the next sign-in a person starts. Written with the cancel
    /// mark, its witness, the last sign-in time and the re-login date in one write.
    /// </summary>
    public bool SignedOut { get; set; }

    /// <summary>
    /// When the session was created
    /// </summary>
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>
    /// When the container's login was last signed in: a fresh create's time, or the time a person's Log in
    /// finished. An image update and a recreate carry it from the life they replace. <see cref="ExpiresAtUtc"/>
    /// is this time plus the admin-configured validity days.
    /// </summary>
    public DateTime LastLoginAtUtc { get; set; }

    /// <summary>
    /// When the session ended (terminated, expired, or orphaned)
    /// </summary>
    public DateTime? EndedAtUtc { get; set; }

    /// <summary>
    /// When the session was scheduled to expire
    /// </summary>
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>
    /// Reason for session termination (if applicable)
    /// </summary>
    [MaxLength(200)]
    public string? TerminationReason { get; set; }

    /// <summary>
    /// Who terminated the session (if manually terminated)
    /// </summary>
    [MaxLength(100)]
    public string? TerminatedBy { get; set; }

    /// <summary>
    /// History of games prefilled during this session
    /// </summary>
    public ICollection<PrefillHistoryEntry> PrefillHistory { get; set; } = new List<PrefillHistoryEntry>();
}
