// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// Records an account whose delete committed so its sign-in links and allowed-list entries are
/// removed even if the delete answer is lost or the follow-up state write fails.
/// </summary>
public sealed class DeletedAccount
{
    public long Id { get; set; }
    public Guid AccountId { get; set; }
}
