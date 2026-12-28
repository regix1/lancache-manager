// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Security;

/// <summary>
/// Decides which accounts, sessions and prefill sessions a caller may read or name by id.
/// The owner and a caller with no account row see everybody; an administrator sees every account
/// but the owner's; a user-role account sees only its own rows (plus always-on prefill rows with
/// no owning account).
/// </summary>
internal static class MainAdminVisibility
{
    /// <summary>
    /// Whether the caller may see the account that owns the installation: the owner themselves,
    /// and a caller with no account row (API key only, or authentication off).
    /// </summary>
    public static async Task<bool> MaySeeMainAdminAsync(
        AppDbContext context,
        UserSession? caller,
        CancellationToken cancellationToken = default)
    {
        if (caller?.AccountId is not { } callerAccountId)
        {
            return true;
        }

        return await OwnsInstallationAsync(context, callerAccountId, cancellationToken);
    }

    /// <summary>
    /// Which account ids the caller may see: only its own account when its role is
    /// <see cref="SessionType.User"/>, every account but the owner's for any other non-owner
    /// account holder, and everybody for the owner or a caller with no account row.
    /// </summary>
    public static async Task<VisibleAccounts> VisibleAccountsAsync(
        AppDbContext context,
        UserSession? caller,
        CancellationToken cancellationToken = default)
    {
        if (caller?.AccountId is not { } callerAccountId)
        {
            return default;
        }

        var callerAccount = await context.UserAccounts
            .AsNoTracking()
            .Where(a => a.Id == callerAccountId)
            .Select(a => new { a.IsMainAdmin, a.Role })
            .FirstOrDefaultAsync(cancellationToken);

        if (callerAccount is { IsMainAdmin: true })
        {
            return default;
        }

        if (callerAccount is { Role: SessionType.User })
        {
            return new VisibleAccounts(OwnAccountId: callerAccountId, HiddenAccountId: null);
        }

        Guid? hiddenAccountId = await context.UserAccounts
            .AsNoTracking()
            .Where(a => a.IsMainAdmin)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return new VisibleAccounts(OwnAccountId: null, HiddenAccountId: hiddenAccountId);
    }

    /// <summary>
    /// Whether an account row is the one that owns the installation. Read from the row, not the
    /// caller's claims, which say "admin" for every administrator and are a copy taken at sign-in.
    /// </summary>
    public static async Task<bool> OwnsInstallationAsync(
        AppDbContext context,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        return await context.UserAccounts
            .AsNoTracking()
            .Where(a => a.Id == accountId)
            .Select(a => a.IsMainAdmin)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The accounts a caller may see and name. The owner and a caller with no account row get every
    /// account, an administrator gets every account but the owner's, and a user-role account gets
    /// only its own.
    /// </summary>
    /// <remarks>
    /// Every account action loads its target through this, which is what makes the rule a
    /// permission rather than a display filter: hiding a row from the list while still answering a
    /// request that names it by id hides nothing. A caller with no account row is an API-key
    /// request or the shared authentication-disabled session, and both retain their established
    /// compatibility behavior.
    /// </remarks>
    public static IQueryable<UserAccount> AccountsVisibleTo(AppDbContext context, UserAccount? caller)
    {
        if (caller is { IsMainAdmin: false, Role: SessionType.User })
        {
            return context.UserAccounts.Where(a => a.Id == caller.Id);
        }

        if (caller is { IsMainAdmin: false })
        {
            return context.UserAccounts.Where(a => !a.IsMainAdmin);
        }

        return context.UserAccounts;
    }

    public static IQueryable<UserSession> SessionsVisibleTo(
        IQueryable<UserSession> sessions,
        VisibleAccounts visible)
    {
        if (visible.OwnAccountId is { } ownId)
        {
            return sessions.Where(s => s.AccountId == ownId);
        }

        // AccountId is null on guest and API-key sessions. SQL treats NULL != id as unknown, so
        // a bare inequality would hide those rows along with the owner's.
        return visible.HiddenAccountId is { } id
            ? sessions.Where(s => s.AccountId == null || s.AccountId != id)
            : sessions;
    }

    public static IQueryable<PrefillSession> PrefillSessionsVisibleTo(
        IQueryable<PrefillSession> sessions,
        VisibleAccounts visible)
    {
        if (visible.OwnAccountId is { } ownId)
        {
            return sessions.Where(s =>
                s.CreatedByAccountId == ownId
                || (s.IsPersistent && s.CreatedByAccountId == null));
        }

        // CreatedByAccountId is null on API-key and authentication-off sessions, and SQL treats
        // NULL != id as unknown, so those rows are named rather than left to the inequality.
        return visible.HiddenAccountId is { } id
            ? sessions.Where(s => s.CreatedByAccountId == null || s.CreatedByAccountId != id)
            : sessions;
    }
}
