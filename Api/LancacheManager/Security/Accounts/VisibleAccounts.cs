// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;

namespace LancacheManager.Security;

/// <summary>
/// Which account rows and account-owned records a caller may read or name by id.
/// <see cref="OwnAccountId"/> is set for the role "user"; <see cref="HiddenAccountId"/> for any
/// other account holder that is not the owner. Neither is set for the owner and for a caller with
/// no account row, who see everybody.
/// </summary>
public readonly record struct VisibleAccounts(Guid? OwnAccountId, Guid? HiddenAccountId)
{
    public bool Includes(Guid? accountId)
    {
        if (OwnAccountId is { } ownId)
        {
            return accountId == ownId;
        }

        return HiddenAccountId is not { } hiddenId || accountId != hiddenId;
    }

    public bool Includes(SessionAudience audience)
    {
        if (OwnAccountId is { } ownId)
        {
            return audience.UserAccountId == ownId;
        }

        return HiddenAccountId is null || !audience.MainAdminOnly;
    }
}
