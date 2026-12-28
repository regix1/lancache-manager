// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Security;

/// <summary>A sign-in that was sent to an outside service and has not come back yet.</summary>
/// <param name="ShownKeyHash">
/// <see cref="ApiKeyService.HashOf"/> of the API key the sign-in showed, or null when it had to show none.
/// </param>
public sealed record OidcChallenge(
    string LoginId,
    long Revision,
    bool Setup,
    bool Owner,
    DateTimeOffset ExpiresAtUtc,
    string? ShownKeyHash);
