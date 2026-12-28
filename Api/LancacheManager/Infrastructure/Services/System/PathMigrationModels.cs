// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Infrastructure.Services;

public class PathMigrationResult
{
    public int FilesMoved { get; set; }
    public int DirectoriesMoved { get; set; }
}
