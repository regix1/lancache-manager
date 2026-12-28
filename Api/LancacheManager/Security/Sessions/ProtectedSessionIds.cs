// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace LancacheManager.Security;

/// <summary>
/// Hands session ids to a browser in a form that only this app can make and read. A value made for one
/// purpose is not accepted for another.
/// </summary>
public sealed class ProtectedSessionIds
{
    private readonly IDataProtectionProvider _protection;

    public ProtectedSessionIds(IDataProtectionProvider protection)
    {
        _protection = protection;
    }

    public string Protect(string purpose, params Guid[] sessionIds) =>
        CreateProtector(purpose).Protect(string.Join(',', sessionIds));

    /// <summary>
    /// The ids in a value the browser sent back, and none when the value is missing, was changed or was
    /// made for something else.
    /// </summary>
    public Guid[] Read(string purpose, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return [];

        try
        {
            return [.. CreateProtector(purpose).Unprotect(value).Split(',').Select(Guid.Parse)];
        }
        catch (CryptographicException)
        {
            return [];
        }
    }

    private IDataProtector CreateProtector(string purpose) =>
        _protection.CreateProtector("LancacheManager.SessionIds", purpose);
}
