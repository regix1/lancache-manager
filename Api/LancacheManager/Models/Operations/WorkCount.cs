// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// What a loop over many items did: how many it finished and how many it skipped after a failure, so the
/// run that called it can report the skipped ones instead of reading as a clean pass.
/// </summary>
public sealed record WorkCount(int Done, int Failed);
