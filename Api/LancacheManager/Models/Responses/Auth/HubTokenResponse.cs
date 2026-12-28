// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// The token a page sends with each live connection it opens.
/// </summary>
public class HubTokenResponse
{
    /// <summary>
    /// Sent as the X-Hub-Token header, or as access_token in the address where no header can be set.
    /// </summary>
    public string Token { get; set; } = string.Empty;
}
