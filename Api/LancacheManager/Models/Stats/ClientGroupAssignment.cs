// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// The client group one IP belongs to, plus how that group reports its members in the client
/// stats surfaces. Carried together so the stats fold needs no second lookup per IP.
/// </summary>
public readonly record struct ClientGroupAssignment(
    long GroupId,
    string Nickname,
    bool SeparateMemberRows);
