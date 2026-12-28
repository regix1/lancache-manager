// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

public sealed class EvictionScanCheckpoint
{
    public Guid OperationId { get; set; }
    public int Processed { get; set; }
    public int Evicted { get; set; }
    public int UnEvicted { get; set; }
    public DateTime StartedAtUtc { get; set; }
    public DateTime? FinalizedAtUtc { get; set; }
}
