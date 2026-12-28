// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Core.Services;

internal sealed class SessionTermination
{
    public required DaemonSession Session { get; init; }
    public required string Reason { get; init; }
    public required string ReasonKey { get; init; }
    public string? TerminatedBy { get; set; }
    public PersistentImageChange? ImageChange { get; init; }
    public bool KeepLogin { get; set; }
    public Task? Work { get; set; }
    public Task? Removal { get; set; }
    public bool Removed { get; set; }
    public bool RunsReleased { get; set; }
    public bool ActivityRetired { get; set; }
    public bool Persisted { get; set; }
    public bool GlobalSent { get; set; }
    public bool OwnerSent { get; set; }
    public HashSet<string> SentConnections { get; } = new();
    public bool Disposed { get; set; }
    public bool Complete { get; set; }
}
