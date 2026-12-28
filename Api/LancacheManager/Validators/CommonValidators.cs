// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using FluentValidation;
using System.Net;

namespace LancacheManager.Validators;

/// <summary>
/// Common validation extension methods for reuse across validators
/// </summary>
public static class CommonValidators
{
    /// <summary>
    /// Validates that a string is a valid IP address format
    /// </summary>
    public static IRuleBuilderOptions<T, string?> ValidIpAddress<T>(this IRuleBuilder<T, string?> ruleBuilder)
    {
        return ruleBuilder
            .Must(ip => string.IsNullOrEmpty(ip) || IPAddress.TryParse(ip, out _))
            .WithMessage("Invalid IP address format");
    }
}
