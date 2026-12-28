// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Models;

public class Event : IUtcMarkable
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    // UTC timestamps for storage/queries
    public DateTime StartTimeUtc { get; set; }
    public DateTime EndTimeUtc { get; set; }

    // UI customization - index (1-8) referencing theme event colors
    public int ColorIndex { get; set; } = 1;

    // Audit fields
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    public void MarkDateTimesAsUtc()
    {
        StartTimeUtc = StartTimeUtc.AsUtc();
        EndTimeUtc = EndTimeUtc.AsUtc();
        CreatedAtUtc = CreatedAtUtc.AsUtc();
        UpdatedAtUtc = UpdatedAtUtc.AsUtc();
    }
}
