// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Core.Services;

/// <summary>
/// The address-probe hits one marking pass read: every token it read, and the address the cache
/// logged for each run whose stored address differs from it.
/// </summary>
public sealed record MeasuredAddresses(IReadOnlyList<Guid> Tokens, IReadOnlyDictionary<Guid, string> Addresses);
