// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;

namespace LancacheManager.Infrastructure.Services.ScheduledPrefill;

/// <summary>
/// Pure gate logic for the persistent/non-persistent prefill session expiry reaper — extracted for
/// unit testing, mirroring <see cref="ScheduledPrefillRunGates"/>'s convention. Consumed by
/// <c>PrefillDaemonServiceBase.ProcessSessionExpiryAsync</c> (called once a minute, across all 5
/// platforms, by <c>PersistentSessionExpiryService</c>). "Now" is always passed in rather than read
/// from <see cref="DateTime.UtcNow"/> internally, so every branch is independently testable.
/// </summary>
public static class PrefillSessionExpiryGates
{
    /// <summary>
    /// True once <paramref name="nowUtc"/> has passed <paramref name="expiresAt"/>.
    /// </summary>
    public static bool IsExpired(DateTime expiresAt, DateTime nowUtc) => nowUtc > expiresAt;

    /// <summary>
    /// True for an active, persistent session that has passed its expiry and has not already been
    /// flagged. Persistent sessions are never torn down by the reaper (see <see cref="ShouldTerminate"/>);
    /// this is the one-time, idempotent flip that asks the admin to re-login in place. The
    /// <c>!session.NeedsRelogin</c> guard matches the prior <c>CleanupExpiredSessions</c> behavior so an
    /// already-flagged session does not keep re-firing the SignalR push on every tick. A Battle.net or
    /// Riot session has no login to renew, so it is never flagged.
    /// </summary>
    public static bool ShouldFlagNeedsRelogin(DaemonSession session, DateTime nowUtc) =>
        session.IsPersistent &&
        session.Status == DaemonSessionStatus.Active &&
        IsExpired(session.ExpiresAt, nowUtc) &&
        !session.NeedsRelogin &&
        session.Platform.ToPrefillPlatform()!.Value.RequiresLogin();

    /// <summary>
    /// True for an active, non-persistent session that has passed its expiry — it should be
    /// terminated exactly as before. Guest/temporary sessions are never left running past expiry.
    /// </summary>
    public static bool ShouldTerminate(DaemonSession session, DateTime nowUtc) =>
        !session.IsPersistent &&
        session.Status == DaemonSessionStatus.Active &&
        IsExpired(session.ExpiresAt, nowUtc);

    /// <summary>
    /// True for an active session whose tracked login has been left unanswered past its deadline -
    /// the person opened the sign-in, never finished it, and closed the tab. Both existing login
    /// deadlines run in the browser, so nothing else ends that attempt: the session stays in
    /// <see cref="DaemonAuthState.LoggingIn"/>, or at the prompt the daemon last sent, and its card
    /// stays on the bar.
    ///
    /// The deadline is stored once on <see cref="DaemonSession.LoginExpiresAtUtc"/>. The daemon's
    /// challenge expiry replaces the initial manager deadline when present, so every downstream
    /// consumer reads the same absolute value.
    ///
    /// An untracked login (no <see cref="DaemonSession.LoginExpiresAtUtc"/>) is left alone: the headless
    /// self-auth path raises no card and ends its own attempt.
    /// </summary>
    public static bool ShouldCancelAbandonedLogin(DaemonSession session, DateTime nowUtc)
    {
        if (session.Status != DaemonSessionStatus.Active ||
            session.AuthState is DaemonAuthState.NotAuthenticated or DaemonAuthState.Authenticated ||
            session.LoginExpiresAtUtc is not { } deadline)
        {
            return false;
        }

        return IsExpired(deadline, nowUtc);
    }
}
