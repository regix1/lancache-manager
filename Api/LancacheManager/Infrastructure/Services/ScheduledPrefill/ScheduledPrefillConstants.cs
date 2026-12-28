// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Security.Cryptography;
using System.Text;

namespace LancacheManager.Infrastructure.Services.ScheduledPrefill;

/// <summary>
/// Shared constants for the scheduled prefill orchestrator (Lane B).
/// </summary>
public static class ScheduledPrefillConstants
{
    /// <summary>
    /// Fixed pseudo-user id used for daemon sessions created by the scheduler.
    /// </summary>
    public const string SystemUserId = "scheduled-prefill-system";

    /// <summary>
    /// Default per-service maximum runtime guard.
    /// </summary>
    public static readonly TimeSpan DefaultMaxServiceRuntime = TimeSpan.FromHours(12);

    /// <summary>
    /// Default stall timeout (no progress) guard.
    /// </summary>
    public static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Derives a stable Guid from <see cref="SystemUserId"/> so every scheduler-owned session
    /// shares one identity, distinguishable from real users.
    /// </summary>
    public static Guid DeriveSystemUserId()
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(SystemUserId));
        var bytes = new byte[16];
        Array.Copy(hash, bytes, 16);
        return new Guid(bytes);
    }
}
