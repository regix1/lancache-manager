// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Core.Services;

internal sealed class PersistentImageChange
{
    public required DaemonSession Session { get; init; }
    public required string ContainerId { get; init; }
    public required string ConfiguredImage { get; init; }
    public required string DesiredImageId { get; init; }
    public required DateTime ExpiresAt { get; set; }
    public required DateTime LastLoginAt { get; init; }
    public required bool Authenticated { get; init; }

    /// <summary>The old session was retrying its saved login after a dropped sign-in.</summary>
    public required bool SigningInAgain { get; init; }
    public required bool NeedsRelogin { get; init; }

    /// <summary>The image did not change; the container is recreated to pick up settings the manager now passes.</summary>
    public required bool SettingsOnly { get; init; }
    public string? CreatedSessionId { get; set; }
    public string? CreatedContainerId { get; set; }
    public bool ContainerRemoved { get; set; }
    public bool OldSessionRetired { get; set; }
    public bool Canceled { get; set; }
}
