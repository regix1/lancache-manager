// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Infrastructure.Utilities;

/// <summary>
/// Identifies which host mount a bounded check is reading, so a stall reports the matching folder and stage key.
/// </summary>
public enum MountKind
{
    Logs,
    Cache
}
