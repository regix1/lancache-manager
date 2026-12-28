// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Core.Interfaces;

/// <summary>
/// Ends a pending integration sign-in started by a session that has ended, without touching saved logins.
/// </summary>
public interface ISessionLoginCanceler
{
    void CancelLoginOfSession(Guid sessionId);
}
