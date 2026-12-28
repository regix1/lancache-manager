// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Security;

public sealed record ExternalSignInResult(
    Guid AccountId,
    Guid SessionId,
    string RawToken,
    DateTime ExpiresAtUtc,
    bool AccountMissing);
