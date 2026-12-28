// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Security.Cryptography;
using System.Text;

namespace LancacheManager.Infrastructure.Utilities;

public static class CryptoUtils
{
    public static string ComputeAnonymousHash(string userId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userId));
        return Convert.ToBase64String(hash)[..12];
    }
}
