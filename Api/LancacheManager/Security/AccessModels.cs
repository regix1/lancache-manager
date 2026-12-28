// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;

namespace LancacheManager.Security;

public sealed record AccessModeState(AccountMode Mode, bool SetupRequired, bool ModeFromEnvironment);

/// <summary>What deleting every account did: how many accounts went, and whether some sessions could not be ended.</summary>
public sealed record AccountWipeResult(int Deleted, bool SessionsKept);
