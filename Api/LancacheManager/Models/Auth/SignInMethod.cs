// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// How an account session signed in: with the account's password, or through an external sign-in
/// (single sign-on). A sign-in mode change ends the sessions whose method the new mode refuses.
/// </summary>
public enum SignInMethod
{
    Password,
    External
}
