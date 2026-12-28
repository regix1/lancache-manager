// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Security;

/// <summary>
/// A sign-in failure whose cause the callback already knows, carrying the failure code the sign-in page
/// shows instead of leaving the redirect to guess from the exception.
/// </summary>
public sealed class SignInFailureException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
