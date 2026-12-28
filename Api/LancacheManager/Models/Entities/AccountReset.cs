// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

public sealed class AccountReset
{
    public int Id { get; set; }
    public Guid? PrimaryAccountId { get; set; }
    public Guid[] AccountIds { get; set; } = [];
    public DateTime StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
}
