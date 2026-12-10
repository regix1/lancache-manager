using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Security;

/// <summary>
/// The account that owns the installation is hidden from every caller that is not that account.
/// Every other account holder sees the same set of ordinary accounts, regardless of its legacy role.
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
    /// The owner's account id when the caller must not see that account, or null when nothing is
    /// hidden: the owner themselves, and a caller with no account row (API key only, or
    /// authentication off).
    /// </summary>
    public static async Task<Guid?> HiddenAccountIdAsync(
        AppDbContext context,
        UserSession? caller,
        CancellationToken cancellationToken = default)
    {
        if (await MaySeeMainAdminAsync(context, caller, cancellationToken))
        {
            return null;
        }

        return await context.UserAccounts
            .AsNoTracking()
            .Where(a => a.IsMainAdmin)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(cancellationToken);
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
    /// The accounts a caller may see and name. Every account holder that is not the owner is
    /// answered without the owner; the owner and a caller with no account row are answered with
    /// everybody.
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
        if (caller is { IsMainAdmin: false })
        {
            return context.UserAccounts.Where(a => !a.IsMainAdmin);
        }

        return context.UserAccounts;
    }

    public static IQueryable<UserSession> SessionsVisibleTo(
        IQueryable<UserSession> sessions,
        Guid? hiddenAccountId)
    {
        // AccountId is null on guest and API-key sessions. SQL treats NULL != id as unknown, so
        // a bare inequality would hide those rows along with the owner's.
        return hiddenAccountId is { } id
            ? sessions.Where(s => s.AccountId == null || s.AccountId != id)
            : sessions;
    }
}
