// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// Whose browsers an event about one session reaches. A user-role account's windows are not in the
/// administrators' group, so <paramref name="UserAccountId"/> names the account whose open windows also hear
/// the event; <paramref name="OwnGroup"/> is set when the session's own windows also have to be told.
/// </summary>
/// <param name="SessionId">The session the event is about.</param>
/// <param name="MainAdminOnly">True when only the main administrator may see the session.</param>
/// <param name="OwnGroup">True when the session's own windows have to be told besides the administrators.</param>
/// <param name="UserAccountId">The account of a user-role session, or null for an administrator's or guest's session.</param>
public readonly record struct SessionAudience(
    Guid SessionId,
    bool MainAdminOnly,
    bool OwnGroup,
    Guid? UserAccountId = null);
