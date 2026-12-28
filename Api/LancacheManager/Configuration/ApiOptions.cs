// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Configuration;

/// <summary>
/// Configuration options for API behavior
/// </summary>
public class ApiOptions
{
    /// <summary>
    /// Maximum number of clients that can be requested in a single API call.
    /// Requests exceeding this limit will be capped to this value.
    /// </summary>
    public int MaxClientsPerRequest { get; set; } = 1000;

    /// <summary>
    /// Default number of clients to return when no limit is specified.
    /// </summary>
    public int DefaultClientsLimit { get; set; } = 100;
}
