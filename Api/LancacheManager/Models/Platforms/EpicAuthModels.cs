// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// Epic Games authentication data (decrypted in memory)
/// </summary>
public class EpicAuthData
{
    public Guid? OwnerAccountId { get; set; }
    public string? RefreshToken { get; set; }      // Decrypted in memory, encrypted in storage
    public string? DisplayName { get; set; }        // Epic account display name
    public string? AccountId { get; set; }          // Epic account ID
    public DateTime? LastAuthenticated { get; set; }
    public int GamesDiscovered { get; set; }        // Last known count
}

/// <summary>
/// Internal class for JSON serialization with encrypted fields
/// </summary>
public class PersistedEpicAuthData
{
    public Guid? OwnerAccountId { get; set; }
    public string? RefreshToken { get; set; }      // Encrypted with ENC2: prefix
    public string? DisplayName { get; set; }
    public string? AccountId { get; set; }
    public DateTime? LastAuthenticated { get; set; }
    public int GamesDiscovered { get; set; }
}
