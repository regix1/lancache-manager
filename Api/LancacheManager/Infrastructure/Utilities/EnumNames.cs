// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Infrastructure.Utilities;

/// <summary>
/// Reads a wire or query string as an enum member only when it names exactly one declared member.
/// </summary>
public static class EnumNames
{
    /// <summary>
    /// Finds the declared member named by <paramref name="value"/>, in any casing, surrounding spaces ignored.
    /// A number or a comma list names no single member and fails, where <see cref="Enum.TryParse{TEnum}(string?, bool, out TEnum)"/>
    /// would answer an undeclared value or the members' combined value.
    /// </summary>
    public static bool TryParse<TEnum>(string? value, out TEnum parsed) where TEnum : struct, Enum
    {
        string? trimmed = value?.Trim();
        string? name = Enum.GetNames<TEnum>()
            .FirstOrDefault(declared => string.Equals(declared, trimmed, StringComparison.OrdinalIgnoreCase));
        if (name is null)
        {
            parsed = default;
            return false;
        }

        parsed = Enum.Parse<TEnum>(name);
        return true;
    }
}
