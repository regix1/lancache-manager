// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Models;

public class ClientGroupMember : IUtcMarkable
{
    public long Id { get; set; }
    public long ClientGroupId { get; set; }
    public string ClientIp { get; set; } = string.Empty;
    public DateTime AddedAtUtc { get; set; }

    // Navigation property
    public ClientGroup ClientGroup { get; set; } = null!;

    public void MarkDateTimesAsUtc()
    {
        AddedAtUtc = AddedAtUtc.AsUtc();
    }
}
