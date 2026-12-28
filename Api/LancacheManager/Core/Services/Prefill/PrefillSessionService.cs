// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Net;
using System.Text.Json;

namespace LancacheManager.Core.Services;

/// <summary>
/// Service for managing prefill sessions and prefill user bans.
/// Handles session persistence, ban checking, and orphan container detection.
/// </summary>
public class PrefillSessionService
{
    private readonly IDbContextFactory<AppDbContext> _contextFactory;
    private readonly ILogger<PrefillSessionService> _logger;
    // Held by a marking pass for its whole run and by the measured-address read and commit, so a
    // commit never lands between a pass's read of the runs and its marking.
    private readonly SemaphoreSlim _markingGate = new(1, 1);
    // Held from a ban's look for an active one to its save, so two bans of one person at the same moment store one row.
    private readonly SemaphoreSlim _banGate = new(1, 1);
    // Bounds the catch-up over completed runs in one marking pass, so a pass after an update or a
    // reset never holds the live ingest for long; open and measured runs are marked outside it.
    private static readonly TimeSpan _markingPassBudget = TimeSpan.FromSeconds(2);
    // The rows one statement marks. Each statement commits by itself, so a run the budget stops keeps the marks it
    // has; the size keeps a statement well inside a run's share of the budget on a slow disk.
    private const int MarkingStepRows = 500;
    // Raised by a log reprocess, a LogEntries clear and the old-run rewrite, which also clear every
    // stored marking cursor. The pass clears them again when it moved, for a cursor a pass stored
    // while the reset ran, and never stores a cursor from a pass a reset overlapped.
    private long _markingResetGeneration;
    // Taken by a reset and by a pass's cursor write, so a pass that compared the generation before a reset never
    // stores its cursor after that reset cleared the cursors.
    private readonly object _markingResetLock = new();

    public PrefillSessionService(
        IDbContextFactory<AppDbContext> contextFactory,
        ILogger<PrefillSessionService> logger)
    {
        _contextFactory = contextFactory;
        _logger = logger;
    }

    /// <summary>
    /// True when a container name matches the deterministic persistent-container naming convention
    /// (<c>{ContainerPrefix}persistent</c>, e.g. <c>steam-daemon-persistent</c> - see
    /// <c>PrefillDaemonServiceBase.CreateSessionCoreAsync</c>, ~line 1089). Guest/temporary
    /// containers carry a random session-id suffix instead and never match. Legacy containers created
    /// before this naming convention shipped also never match, which is intentional: their history rows
    /// are left IsPersistent=false rather than backfilled, since a random-suffix name cannot be told
    /// apart from a guest container after the fact.
    /// </summary>
    private static bool IsPersistentContainerName(string? containerName)
        => containerName != null && containerName.EndsWith("persistent", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for a live daemon session that admin "terminate" endpoints (single-session terminate,
    /// terminate-all) are allowed to tear down. Persistent (system-owned) sessions are excluded - they
    /// are stopped only via the dedicated <c>PersistentPrefillController.StopAsync</c> path, so a guest
    /// "end all sessions" sweep or a stray per-session terminate call can never take one down. Extracted
    /// as a pure predicate so <c>PrefillAdminController.TerminateAllAsync</c>/<c>TerminateAsync</c> stay
    /// unit-testable without constructing the controller's five concrete daemon-service dependencies.
    /// Also checks the container-name convention directly (defense-in-depth): guards against a session
    /// whose <c>IsPersistent</c> flag wasn't set correctly but whose container name still matches the
    /// deterministic persistent-container convention.
    /// </summary>
    public static bool IsTerminatableByAdmin(DaemonSession session) =>
        !session.IsPersistent && !IsPersistentContainerName(session.ContainerName);

    internal static bool IsTerminatableByAdmin(PrefillSession session) =>
        !session.IsPersistent && !IsPersistentContainerName(session.ContainerName);

    internal async Task<UserSession?> GetGuestSessionAsync(Guid userId)
    {
        await using var context = await _contextFactory.CreateDbContextAsync();
        return await context.UserSessions.AsNoTracking()
            .FirstOrDefaultAsync(session => session.Id == userId && session.SessionType == SessionType.Guest);
    }

    #region Ban Management

    /// <summary>
    /// The bans that keep a user out now: a ban lasts until someone lifts it.
    /// </summary>
    private static IQueryable<BannedPrefillUser> ActiveBans(AppDbContext context) =>
        context.BannedPrefillUsers.Where(b => !b.IsLifted);

    /// <summary>
    /// The sign-in sessions this account started prefills with. Release 1.10.7 stored a ban of an account holder
    /// under one of them instead of the account id. Empty for the session id of a guest.
    /// </summary>
    private static async Task<List<Guid>> AccountSignInIdsAsync(AppDbContext context, Guid accountId) =>
        await context.PrefillSessions
            .AsNoTracking()
            .Where(row => row.CreatedByAccountId == accountId)
            .Select(row => row.CreatedBySessionId)
            .Distinct()
            .ToListAsync();

    /// <summary>
    /// Checks if a prefill account username is banned.
    /// Returns true if the user is banned and the ban is active.
    /// Comparison is case-insensitive.
    /// </summary>
    public async Task<bool> IsUsernameBannedAsync(string username)
    {
        if (string.IsNullOrEmpty(username))
            return false;

        var normalizedUsername = username.Trim().ToLowerInvariant();
        await using var context = await _contextFactory.CreateDbContextAsync();

        BannedPrefillUser? ban = await ActiveBans(context)
            .AsNoTracking()
            .Where(b => b.Username == normalizedUsername)
            .FirstOrDefaultAsync();

        return ban != null;
    }

    /// <summary>
    /// Checks if the person behind an auth-session id (DaemonSession.UserId GUID) is banned: the session
    /// itself, which is how a guest is banned, or the account that signed in with it.
    /// </summary>
    /// <param name="earlierGuestSessionIds">The guest sessions the same browser had before, for a guest. A ban on one of them counts too.</param>
    public async Task<bool> IsUserIdBannedAsync(Guid userId, params IReadOnlyCollection<Guid> earlierGuestSessionIds)
    {
        if (userId == Guid.Empty)
            return false;

        await using var context = await _contextFactory.CreateDbContextAsync();

        Guid? accountId = await CreatedByAccountIdAsync(context, userId);
        List<Guid> accountSignInIds = [];
        if (accountId is { } id)
        {
            // An earlier ban of the main administrator's prefill must not lock the owner out of the installation.
            if (await MainAdminVisibility.OwnsInstallationAsync(context, id))
                return false;
            accountSignInIds = await AccountSignInIdsAsync(context, id);
        }
        return await ActiveBans(context)
            .AnyAsync(b => b.BannedUserId == userId || (accountId != null && b.BannedUserId == accountId)
                || (b.BannedUserId != null && (earlierGuestSessionIds.Contains(b.BannedUserId.Value)
                    || accountSignInIds.Contains(b.BannedUserId.Value))));
    }

    /// <summary>
    /// Bans a prefill user by their username and, when <paramref name="bannedUserId"/> names one, the person
    /// who used it.
    /// </summary>
    public async Task<BannedPrefillUser> BanUserAsync(
        string username,
        string? reason = null,
        string? bannedBySessionId = null,
        string? bannedBy = null,
        Guid? bannedUserId = null)
    {
        if (string.IsNullOrWhiteSpace(username))
            throw new ArgumentException("Username is required", nameof(username));

        var normalizedUsername = username.Trim().ToLowerInvariant();
        BannedPrefillUser ban;
        await _banGate.WaitAsync();
        try
        {
            await using AppDbContext context = await _contextFactory.CreateDbContextAsync();

            // Check if already banned. A ban of the same name for another person stays, and this person gets an entry
            // of their own, so lifting one never frees both.
            BannedPrefillUser? existingBan = await ActiveBans(context)
                .Where(b => b.Username == normalizedUsername
                    && (bannedUserId == null || b.BannedUserId == null || b.BannedUserId == bannedUserId))
                .FirstOrDefaultAsync();

            if (existingBan != null)
            {
                _logger.LogInformation("User {Username} is already banned", username);
                existingBan.BannedUserId ??= bannedUserId;
                await context.SaveChangesAsync();
                return existingBan;
            }

            ban = new BannedPrefillUser
            {
                Username = normalizedUsername,
                BannedUserId = bannedUserId,
                BanReason = reason,
                BannedBySessionId = bannedBySessionId,
                BannedBy = bannedBy ?? "admin",
                BannedAtUtc = DateTime.UtcNow
            };

            context.BannedPrefillUsers.Add(ban);
            await context.SaveChangesAsync();
        }
        finally
        {
            _banGate.Release();
        }

        _logger.LogWarning("Banned prefill user {Username} by session {BannedBySessionId}. Reason: {Reason}",
            username, bannedBySessionId ?? "admin", reason ?? "No reason provided");

        return ban;
    }

    /// <summary>
    /// Bans a person by account id or, for a guest, by auth-session id.
    /// Used for anonymous services (e.g. Battle.net) that have no game username to ban.
    /// </summary>
    public async Task<BannedPrefillUser> BanByUserIdAsync(
        Guid bannedUserId,
        string? reason = null,
        string? bannedBySessionId = null,
        string? bannedBy = null)
    {
        if (bannedUserId == Guid.Empty)
            throw new ArgumentException("BannedUserId is required", nameof(bannedUserId));

        BannedPrefillUser ban;
        await _banGate.WaitAsync();
        try
        {
            await using AppDbContext context = await _contextFactory.CreateDbContextAsync();

            // Check if already banned, also by an earlier ban stored under one of the account's sign-in sessions
            List<Guid> accountSignInIds = await AccountSignInIdsAsync(context, bannedUserId);
            BannedPrefillUser? existingBan = await ActiveBans(context)
                .Where(b => b.BannedUserId == bannedUserId
                    || (b.BannedUserId != null && accountSignInIds.Contains(b.BannedUserId.Value)))
                .FirstOrDefaultAsync();

            if (existingBan != null)
            {
                _logger.LogInformation("User id {BannedUserId} is already banned", bannedUserId);
                return existingBan;
            }

            ban = new BannedPrefillUser
            {
                Username = null,
                BannedUserId = bannedUserId,
                BanReason = reason,
                BannedBySessionId = bannedBySessionId,
                BannedBy = bannedBy ?? "admin",
                BannedAtUtc = DateTime.UtcNow
            };

            context.BannedPrefillUsers.Add(ban);
            await context.SaveChangesAsync();
        }
        finally
        {
            _banGate.Release();
        }

        _logger.LogWarning("Banned prefill user id {BannedUserId} by session {BannedBySessionId}. Reason: {Reason}",
            bannedUserId, bannedBySessionId ?? "admin", reason ?? "No reason provided");

        return ban;
    }

    /// <summary>
    /// The ones of these guest sessions that hold an active ban.
    /// </summary>
    internal async Task<List<Guid>> GetBannedIdsAsync(IReadOnlyCollection<Guid> guestSessionIds)
    {
        await using AppDbContext context = await _contextFactory.CreateDbContextAsync();
        return await ActiveBans(context)
            .Where(b => b.BannedUserId != null && guestSessionIds.Contains(b.BannedUserId.Value))
            .Select(b => b.BannedUserId!.Value)
            .Distinct()
            .ToListAsync();
    }

    /// <summary>
    /// Lifts a ban for a prefill user.
    /// </summary>
    public async Task<BannedPrefillUser?> LiftBanAsync(long banId, string? liftedBy = null)
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        var ban = await context.BannedPrefillUsers.FindAsync(banId);
        if (ban == null || ban.IsLifted)
            return null;

        ban.IsLifted = true;
        ban.LiftedAtUtc = DateTime.UtcNow;
        ban.LiftedBy = liftedBy ?? "admin";

        await context.SaveChangesAsync();

        _logger.LogInformation("Lifted ban {BanId} for user {Username}",
            banId, ban.Username);

        return ban;
    }

    /// <summary>
    /// Gets all active bans.
    /// </summary>
    public async Task<List<BannedPrefillUser>> GetActiveBansAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await ActiveBans(context)
            .AsNoTracking()
            .OrderByDescending(b => b.BannedAtUtc)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Gets all bans (including lifted).
    /// </summary>
    public async Task<List<BannedPrefillUser>> GetAllBansAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await context.BannedPrefillUsers
            .AsNoTracking()
            .OrderByDescending(b => b.BannedAtUtc)
            .ToListAsync(cancellationToken);
    }

    #endregion

    #region Session Persistence

    /// <summary>
    /// The account behind an auth session id, read once at insert so
    /// <see cref="PrefillSession.CreatedByAccountId"/> survives that session row being deleted.
    /// </summary>
    private static async Task<Guid?> CreatedByAccountIdAsync(AppDbContext context, Guid createdBySessionId)
    {
        return await context.UserSessions
            .AsNoTracking()
            .Where(s => s.Id == createdBySessionId)
            .Select(s => s.AccountId)
            .FirstOrDefaultAsync();
    }

    /// <summary>
    /// Creates a new prefill session record in the database.
    /// </summary>
    public async Task<PrefillSession> CreateSessionAsync(
        string sessionId,
        Guid createdBySessionId,
        string? containerId,
        string? containerName,
        DateTime expiresAt,
        DateTime lastLoginAt,
        string platform = "Steam")
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        var session = new PrefillSession
        {
            SessionId = sessionId,
            CreatedBySessionId = createdBySessionId,
            CreatedByAccountId = await CreatedByAccountIdAsync(context, createdBySessionId),
            ContainerId = containerId,
            ContainerName = containerName,
            Platform = EnumNames.TryParse<PrefillPlatform>(platform, out var parsedPlatform)
                ? parsedPlatform
                : PrefillPlatform.Steam,
            Status = PrefillSessionStatus.Active,
            IsPersistent = IsPersistentContainerName(containerName),
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = expiresAt,
            LastLoginAtUtc = lastLoginAt
        };

        context.PrefillSessions.Add(session);
        await context.SaveChangesAsync();

        _logger.LogInformation("Created prefill session record {SessionId} for session {CreatedBySessionId}",
            sessionId, createdBySessionId);

        return session;
    }

    /// <summary>
    /// Re-activates a previously orphaned prefill session record in place. Used when a PERSISTENT
    /// daemon container survived a manager restart and is re-adopted: the prior record was just flipped
    /// to <see cref="PrefillSessionStatus.Orphaned"/> by <see cref="MarkOrphansAsync"/>, so this flips it
    /// back to <see cref="PrefillSessionStatus.Active"/> and refreshes its container id/name and expiry.
    /// Because <c>SessionId</c> is uniquely indexed, this must update in place rather than insert. Falls
    /// back to creating a fresh Active record only when no prior record exists (e.g. the DB was reset
    /// while the container kept running).
    /// </summary>
    public async Task<PrefillSession> ReactivateSessionAsync(
        string sessionId,
        Guid createdBySessionId,
        string? containerId,
        string? containerName,
        DateTime expiresAt,
        string platform = "Steam")
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        var session = await context.PrefillSessions
            .FirstOrDefaultAsync(s => s.SessionId == sessionId);

        if (session == null)
        {
            // A container with no record has no earlier sign-in to carry, so its window starts now, as its adopt does.
            var now = DateTime.UtcNow;
            session = new PrefillSession
            {
                SessionId = sessionId,
                CreatedBySessionId = createdBySessionId,
                CreatedByAccountId = await CreatedByAccountIdAsync(context, createdBySessionId),
                ContainerId = containerId,
                ContainerName = containerName,
                Platform = EnumNames.TryParse<PrefillPlatform>(platform, out var parsedPlatform)
                    ? parsedPlatform
                    : PrefillPlatform.Steam,
                Status = PrefillSessionStatus.Active,
                IsPersistent = IsPersistentContainerName(containerName),
                CreatedAtUtc = now,
                ExpiresAtUtc = expiresAt,
                LastLoginAtUtc = now
            };
            context.PrefillSessions.Add(session);
        }
        else
        {
            session.Status = PrefillSessionStatus.Active;
            session.ContainerId = containerId;
            session.ContainerName = containerName;
            session.IsPersistent = IsPersistentContainerName(containerName);
            session.ExpiresAtUtc = expiresAt;
            session.EndedAtUtc = null;
            session.TerminationReason = null;
            session.TerminatedBy = null;
        }

        await context.SaveChangesAsync();

        _logger.LogInformation(
            "Reactivated prefill session record {SessionId} after re-adopting its running container", sessionId);

        return session;
    }

    /// <summary>
    /// Updates the prefill account username for a session.
    /// Called when the user provides a username credential or the daemon reports an authenticated account name.
    /// </summary>
    public async Task SetUsernameAsync(string sessionId, string username)
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        var session = await context.PrefillSessions
            .FirstOrDefaultAsync(s => s.SessionId == sessionId);

        if (session != null)
        {
            session.AccountUsername = username.Trim();
            await context.SaveChangesAsync();

            _logger.LogDebug("Set username for session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// Stores the session's login state in one write: whether a person canceled its last sign-in
    /// (<see cref="PrefillSession.LoginCanceledByPerson"/>), whether the daemon reached logged-in while that
    /// mark held (<see cref="PrefillSession.LoggedInWhilePersonCanceled"/>), whether the container was signed
    /// out (<see cref="PrefillSession.SignedOut"/>), the last sign-in time
    /// (<see cref="PrefillSession.LastLoginAtUtc"/>) and the re-login date (<see cref="PrefillSession.ExpiresAtUtc"/>).
    /// </summary>
    public async Task SetLoginStateAsync(string sessionId, bool canceled, bool loggedInWhileCanceled, bool signedOut,
        DateTime lastLoginAt, DateTime expiresAt, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var session = await context.PrefillSessions
            .FirstOrDefaultAsync(s => s.SessionId == sessionId, cancellationToken);

        if (session != null)
        {
            session.LoginCanceledByPerson = canceled;
            session.LoggedInWhilePersonCanceled = loggedInWhileCanceled;
            session.SignedOut = signedOut;
            session.LastLoginAtUtc = lastLoginAt;
            session.ExpiresAtUtc = expiresAt;
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Sets the persisted re-login date (<see cref="PrefillSession.ExpiresAtUtc"/>) of every persistent row of
    /// <paramref name="platform"/> to its <see cref="PrefillSession.LastLoginAtUtc"/> plus
    /// <paramref name="validityDays"/>, in one write, when the admin saves the persistent login validity. A
    /// restart's re-adopt and a recreate read this date. Every row except a Canceled one is updated: an
    /// Orphaned row's container can still be adopted, and a Cleaned row is what a FullPersistence recreate
    /// reads. A canceled record keeps its historical expiry, so it never looks live.
    /// </summary>
    public async Task UpdateExpiryAsync(PrefillPlatform platform, int validityDays)
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        var sessions = await context.PrefillSessions
            .Where(s => s.IsPersistent && s.Platform == platform && s.Status != PrefillSessionStatus.Canceled)
            .ToListAsync();

        foreach (var session in sessions)
        {
            session.ExpiresAtUtc = session.LastLoginAtUtc.AddDays(validityDays);
        }
        await context.SaveChangesAsync();

        _logger.LogDebug("Updated persisted expiry for {Count} {Platform} sessions to their last login plus {Days} days",
            sessions.Count, platform, validityDays);
    }

    /// <summary>
    /// Marks a session as canceled.
    /// </summary>
    /// <param name="replaceOrphaned">
    /// True for a persistent teardown that erases the login (a person's Stop, Clear stored logins' hard
    /// removal, a KillOnRestart shutdown, a banned user's removal), which also ends a row an errored
    /// replacement marked Orphaned, and for a finished image update, whose earlier failed pass marked the old
    /// row Orphaned. Every other caller leaves an Orphaned row alone, so a detached container
    /// still recreates.
    /// </param>
    public async Task TerminateSessionAsync(
        string sessionId,
        string reason,
        string? terminatedBy = null,
        bool replaceOrphaned = false)
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        var session = await context.PrefillSessions
            .FirstOrDefaultAsync(s => s.SessionId == sessionId);

        if (session != null && (session.Status == PrefillSessionStatus.Active
            || (replaceOrphaned && session.Status == PrefillSessionStatus.Orphaned)))
        {
            session.Status = PrefillSessionStatus.Canceled;
            session.EndedAtUtc = DateTime.UtcNow;
            session.TerminationReason = reason;
            session.TerminatedBy = terminatedBy;
            await context.SaveChangesAsync();

            _logger.LogInformation("Terminated session {SessionId}: {Reason}", sessionId, reason);
        }
    }

    /// <summary>
    /// Records a terminated persistent session as orphaned: its life ended without a person's stop, so
    /// the fresh-login guard keeps the saved volume login on a later Start.
    /// </summary>
    public async Task MarkOrphanedAsync(string sessionId)
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        var session = await context.PrefillSessions
            .FirstOrDefaultAsync(s => s.SessionId == sessionId);

        if (session != null)
        {
            session.Status = PrefillSessionStatus.Orphaned;
            await context.SaveChangesAsync();
        }
    }

    /// <summary>
    /// Gets all active sessions from the database.
    /// </summary>
    public async Task<List<PrefillSession>> GetActiveSessionsAsync()
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        return await context.PrefillSessions
            .AsNoTracking()
            .Where(s => s.Status == PrefillSessionStatus.Active)
            .OrderByDescending(s => s.CreatedAtUtc)
            .ToListAsync();
    }

    /// <summary>
    /// Gets all sessions (paginated), less the ones started by an account the caller may not see.
    /// </summary>
    /// <remarks>
    /// Every row carries <see cref="PrefillSession.CreatedBySessionId"/>, the auth session id the
    /// session list already withholds, so answering unfiltered hands it back. The filter runs
    /// before the count and the page, so a withheld row leaves no gap and no unreachable total.
    /// </remarks>
    public async Task<(List<PrefillSession> Sessions, int TotalCount)> GetSessionsAsync(
        UserSession? caller,
        int page = 1,
        int pageSize = 20,
        string? statusFilter = null,
        string? platformFilter = null,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var query = context.PrefillSessions.AsNoTracking().AsQueryable();

        VisibleAccounts visible = await MainAdminVisibility.VisibleAccountsAsync(context, caller, cancellationToken);
        query = MainAdminVisibility.PrefillSessionsVisibleTo(query, visible);

        if (!string.IsNullOrEmpty(statusFilter)
            && EnumNames.TryParse<PrefillSessionStatus>(statusFilter, out var parsedStatus))
        {
            query = query.Where(s => s.Status == parsedStatus);
        }

        if (!string.IsNullOrEmpty(platformFilter)
            && EnumNames.TryParse<PrefillPlatform>(platformFilter, out var parsedPlatformFilter))
        {
            query = query.Where(s => s.Platform == parsedPlatformFilter);
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var sessions = await query
            .OrderByDescending(s => s.CreatedAtUtc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return (sessions, totalCount);
    }

    /// <summary>
    /// Which account ids the caller may see, resolved through <see cref="MainAdminVisibility"/>.
    /// </summary>
    public async Task<VisibleAccounts> VisibleAccountsAsync(UserSession? caller, CancellationToken cancellationToken = default)
    {
        await using AppDbContext context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await MainAdminVisibility.VisibleAccountsAsync(context, caller, cancellationToken);
    }

    /// <summary>
    /// The auth session ids of an account the caller may not see, empty when nothing is hidden from
    /// this caller.
    /// </summary>
    /// <remarks>
    /// A ban row records the acting administrator's <see cref="UserSession.Id"/>, the id the
    /// session list withholds. Read as a set rather than joined: the ban column stores text.
    /// </remarks>
    public async Task<HashSet<Guid>> HiddenSessionIdsAsync(UserSession? caller, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        VisibleAccounts visible = await MainAdminVisibility.VisibleAccountsAsync(context, caller, cancellationToken);
        if (visible.HiddenAccountId is not { } accountId)
        {
            return [];
        }

        return (await context.UserSessions
            .AsNoTracking()
            .Where(s => s.AccountId == accountId)
            .Select(s => s.Id)
            .ToListAsync(cancellationToken))
            .ToHashSet();
    }

    /// <summary>
    /// Whose browsers an event about the prefill session started by <paramref name="userSessionId"/> reaches.
    /// Matches <see cref="SessionService.StoredAudiences"/>; an empty or missing id is not the main
    /// administrator's and carries no user account.
    /// </summary>
    public async Task<SessionAudience> GetAudienceAsync(Guid userSessionId)
    {
        if (userSessionId == Guid.Empty)
        {
            return new SessionAudience(userSessionId, MainAdminOnly: false, OwnGroup: false);
        }

        await using AppDbContext context = await _contextFactory.CreateDbContextAsync();
        List<SessionAudience> stored = await SessionService.StoredAudiences(context, [userSessionId]).ToListAsync();
        return stored.Count == 1
            ? stored[0]
            : new SessionAudience(userSessionId, MainAdminOnly: false, OwnGroup: false);
    }

    /// <summary>
    /// Whether the caller may be answered about one daemon session, so a row hidden from the
    /// session list cannot be reached by naming its id.
    /// </summary>
    /// <remarks>
    /// A daemon session id with no stored row stays visible to the owner, non-owner administrators,
    /// and accountless callers (a live session whose row has not been written yet). For a user-role
    /// caller, an id with no stored row answers false.
    /// </remarks>
    public async Task<bool> CallerMaySeeSessionAsync(UserSession? caller, string sessionId, CancellationToken cancellationToken = default)
    {
        await using AppDbContext context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        VisibleAccounts visible = await MainAdminVisibility.VisibleAccountsAsync(context, caller, cancellationToken);
        if (visible is { OwnAccountId: null, HiddenAccountId: null })
        {
            return true;
        }

        IQueryable<PrefillSession> matching = context.PrefillSessions
            .AsNoTracking()
            .Where(s => s.SessionId == sessionId);

        if (visible.OwnAccountId is not null)
        {
            return await MainAdminVisibility.PrefillSessionsVisibleTo(matching, visible)
                .AnyAsync(cancellationToken);
        }

        return !await matching.AnyAsync(s => s.CreatedByAccountId == visible.HiddenAccountId, cancellationToken);
    }

    /// <summary>
    /// Gets a session by its session ID.
    /// </summary>
    public async Task<PrefillSession?> GetSessionAsync(string sessionId)
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        return await context.PrefillSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.SessionId == sessionId);
    }

    /// <summary>
    /// True when this install's database has a session row referencing <paramref name="containerId"/>.
    /// Used to verify ownership of older unlabeled prefill containers before adopting, stopping, or removing them.
    /// </summary>
    public async Task<bool> HasContainerAsync(string containerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(containerId))
        {
            return false;
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await context.PrefillSessions
            .AsNoTracking()
            .AnyAsync(s => s.ContainerId == containerId, cancellationToken);
    }

    /// <summary>
    /// The most recent PERSISTENT session row for <paramref name="platform"/> (ordered by
    /// <see cref="PrefillSession.CreatedAtUtc"/>), or null if the service has never had one. Used by the
    /// FullPersistence lifecycle to tell an involuntary container death (row not
    /// <see cref="PrefillSessionStatus.Canceled"/> -> preserve the volume login and allow a recreate)
    /// apart from an explicit admin stop (row Canceled -> run the fresh-login erase backstop and never
    /// auto-recreate), and to anchor a recreated session's expiry to the prior life's validity window.
    /// </summary>
    public async Task<PrefillSession?> GetLatestPersistentSessionAsync(PrefillPlatform platform)
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        return await context.PrefillSessions
            .AsNoTracking()
            .Where(s => s.IsPersistent && s.Platform == platform)
            .OrderByDescending(s => s.CreatedAtUtc)
            .FirstOrDefaultAsync();
    }

    /// <summary>
    /// Whether any persistent session row for <paramref name="platform"/> recorded a finished sign-in
    /// after <paramref name="orderedAtUtc"/>. Checks every row because an image update creates a newer
    /// row carrying the earlier sign-in time, and requires <see cref="PrefillSession.LastLoginAtUtc"/>
    /// to be later than <see cref="PrefillSession.CreatedAtUtc"/> because a fresh row starts with both equal.
    /// </summary>
    public async Task<bool> HasPersistentLoginAfterAsync(
        PrefillPlatform platform, DateTime orderedAtUtc, CancellationToken cancellationToken)
    {
        await using AppDbContext context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await context.PrefillSessions
            .AsNoTracking()
            .AnyAsync(
                session => session.IsPersistent
                    && session.Platform == platform
                    && session.LastLoginAtUtc > orderedAtUtc
                    && session.LastLoginAtUtc > session.CreatedAtUtc,
                cancellationToken);
    }

    /// <summary>
    /// Whether the account row for <paramref name="accountId"/> still exists.
    /// </summary>
    public async Task<bool> AccountExistsAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using AppDbContext context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await context.UserAccounts
            .AsNoTracking()
            .AnyAsync(account => account.Id == accountId, cancellationToken);
    }

    /// <summary>
    /// Marks orphaned sessions (sessions marked as Active in DB but not in memory).
    /// Called on startup to detect containers that may still be running, and again before a later use of a
    /// container when Docker was not ready then. The rows of <paramref name="liveSessionIds"/>, the sessions
    /// this run of the app already has, are left alone; the set is empty at startup.
    /// </summary>
    public async Task<List<PrefillSession>> MarkOrphansAsync(PrefillPlatform platform, IReadOnlySet<string> liveSessionIds)
    {
        List<string> live = liveSessionIds.ToList();
        await using var context = await _contextFactory.CreateDbContextAsync();

        // Platform-scoped: each of the five hosted daemon services calls this from its own StartAsync.
        // A global sweep would let a later service re-orphan the rows an earlier service just reactivated
        // (Active -> Orphaned -> Active), leaving persisted state disagreeing with the live sessions.
        var activeSessions = await context.PrefillSessions
            .Where(s => s.Status == PrefillSessionStatus.Active && s.Platform == platform && !live.Contains(s.SessionId))
            .ToListAsync();

        foreach (var session in activeSessions)
        {
            session.Status = PrefillSessionStatus.Orphaned;
            session.EndedAtUtc = DateTime.UtcNow;
            session.TerminationReason = "App restarted - session orphaned";
        }

        if (activeSessions.Count > 0)
        {
            await context.SaveChangesAsync();
            _logger.LogWarning("Marked {Count} {Platform} sessions as orphaned after app restart", activeSessions.Count, platform);
        }

        return activeSessions;
    }

    /// <summary>
    /// Marks an orphaned session as cleaned up.
    /// </summary>
    public async Task MarkOrphanCleanedAsync(string containerId)
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        var session = await context.PrefillSessions
            .FirstOrDefaultAsync(s => s.ContainerId == containerId && s.Status == PrefillSessionStatus.Orphaned);

        if (session != null)
        {
            session.Status = PrefillSessionStatus.Cleaned;
            session.TerminationReason = "Orphaned container terminated on startup";
            await context.SaveChangesAsync();
            await InterruptRunsAsync(session.SessionId, "instance-changed", CancellationToken.None);
        }
    }

    #endregion

    #region Prefill History

    internal async Task CreateRunAsync(DaemonRun run, string source, CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        context.PrefillRuns.Add(new PrefillRun
        {
            Id = run.PrefillRunId,
            SessionId = run.SessionId,
            DaemonInstanceId = run.DaemonInstanceId,
            Source = source,
            ScheduleId = run.PrefillScheduleId,
            ScheduleName = run.ScheduleName,
            NotificationMode = run.NotificationMode,
            ParentOperationId = run.ParentOperationId,
            OptionsJson = JsonSerializer.Serialize(run.Options),
            SnapshotJson = JsonSerializer.Serialize(run.Snapshot),
            ClientAddressesJson = JsonSerializer.Serialize(run.PrefillAddresses),
            AutoConcurrencyCap = run.AutoConcurrencyCap,
            StartedAtUtc = run.Snapshot.StartedAt.UtcDateTime,
            State = run.Snapshot.State
        });
        await context.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Marks the downloads of <paramref name="datasourceName"/> that came from prefill runs: rows on
    /// the run's own service, from one of its stored addresses, active inside the run's window (to
    /// now for a run still going). It runs whether or not a prefill rule exists, and only sets
    /// <see cref="Download.IsPrefill"/>, a column log ingest never writes, so it never contends with
    /// the live ingest for the same values. A run with no stored address column is skipped.
    /// <para>
    /// The runs read are the open ones, the ones that ended at or after
    /// <paramref name="storedCursorUtc"/> (every run when it is null), and the ones in
    /// <paramref name="measuredAddresses"/>, which are marked on that address over their whole window.
    /// Open and measured runs go first on the caller's token; completed runs follow oldest first
    /// until <see cref="_markingPassBudget"/> runs out. Each of them may use half of the time left and the
    /// last one all of it, so a run too large for one pass leaves the runs behind it their turn. It keeps
    /// the rows it marked, and the next pass goes on with the others.
    /// </para>
    /// Returns the cursor the caller stores: null when <paramref name="ingestStartedUtc"/> is null (an
    /// ingest pass that did not read to the end of its logs); the end time of the first run not marked to
    /// its end when the budget stopped one, or <paramref name="ingestStartedUtc"/> if that is
    /// earlier; else <paramref name="ingestStartedUtc"/>.
    /// </summary>
    internal async Task<DateTime?> MarkPrefillRowsAsync(string datasourceName, DateTime? ingestStartedUtc,
        DateTime? storedCursorUtc, IReadOnlyDictionary<Guid, string> measuredAddresses, CancellationToken cancellationToken)
    {
        await _markingGate.WaitAsync(cancellationToken);
        try
        {
            var measuredRunIds = measuredAddresses.Keys.ToList();
            await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var runs = await context.PrefillRuns
                .AsNoTracking()
                .Where(run => run.ClientAddressesJson != null
                    && (storedCursorUtc == null || run.CompletedAtUtc == null || run.CompletedAtUtc >= storedCursorUtc
                        || measuredRunIds.Contains(run.Id)))
                .Select(run => new { run.Id, run.StartedAtUtc, run.CompletedAtUtc, run.ClientAddressesJson, run.Session!.Platform })
                .ToListAsync(cancellationToken);

            var now = DateTime.UtcNow;
            var marks = runs.Select(run => (
                run.CompletedAtUtc,
                Unbudgeted: run.CompletedAtUtc == null || measuredAddresses.ContainsKey(run.Id),
                Addresses: measuredAddresses.TryGetValue(run.Id, out var measured)
                    ? new List<string> { measured }
                    : JsonSerializer.Deserialize<List<string>>(run.ClientAddressesJson!)
                        ?? throw new JsonException("Persisted run addresses are null."),
                Services: run.Platform.ToRawServices(),
                Start: run.StartedAtUtc,
                End: run.CompletedAtUtc ?? now)).ToList();

            foreach (var mark in marks.Where(mark => mark.Unbudgeted))
            {
                await MarkAsync(context, datasourceName, mark.Addresses, mark.Services, mark.Start, mark.End, cancellationToken);
            }

            DateTime? firstUnmarkedUtc = null;
            long passEnds = Environment.TickCount64 + (long)_markingPassBudget.TotalMilliseconds;
            int runsAhead = marks.Count(mark => !mark.Unbudgeted);
            foreach (var mark in marks.Where(mark => !mark.Unbudgeted).OrderBy(mark => mark.CompletedAtUtc))
            {
                long timeLeft = passEnds - Environment.TickCount64;
                if (timeLeft <= 0)
                {
                    firstUnmarkedUtc ??= mark.CompletedAtUtc;
                    break;
                }
                runsAhead--;
                using CancellationTokenSource share = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                share.CancelAfter(TimeSpan.FromMilliseconds(runsAhead == 0 ? timeLeft : timeLeft / 2));
                try
                {
                    await MarkAsync(context, datasourceName, mark.Addresses, mark.Services, mark.Start, mark.End, share.Token);
                }
                catch (OperationCanceledException) when (share.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    // The first run stopped before its last row is the one the next pass starts at.
                    firstUnmarkedUtc ??= mark.CompletedAtUtc;
                }
            }

            return ingestStartedUtc is { } readToEndFrom && firstUnmarkedUtc < readToEndFrom
                ? firstUnmarkedUtc
                : ingestStartedUtc;
        }
        finally
        {
            _markingGate.Release();
        }
    }

    private static async Task MarkAsync(AppDbContext context, string datasourceName, List<string> addresses,
        IReadOnlyList<string> services, DateTime start, DateTime end, CancellationToken cancellationToken)
    {
        // The rows are searched once; each step then finds its own by key.
        List<long> unmarked = await context.Downloads
            .Where(d => !d.IsPrefill
                && d.Datasource == datasourceName
                && services.Contains(d.Service)
                && addresses.Contains(d.ClientIp)
                && d.StartTimeUtc <= end
                && d.EndTimeUtc >= start)
            .Select(d => d.Id)
            .ToListAsync(cancellationToken);
        foreach (long[] step in unmarked.Chunk(MarkingStepRows))
        {
            await context.Downloads
                .Where(d => step.Contains(d.Id))
                .ExecuteUpdateAsync(setters => setters.SetProperty(d => d.IsPrefill, true), cancellationToken);
        }
    }

    /// <summary>
    /// The addresses the cache logged for the tagged start request of new prefill runs, read from
    /// <see cref="AppDbContext.PrefillAddressProbes"/> for one datasource. Writes nothing: the caller
    /// marks with <see cref="MeasuredAddresses.Addresses"/>, then passes the result to
    /// <see cref="CommitMeasuredAddressesAsync"/>.
    /// </summary>
    internal async Task<MeasuredAddresses> ReadMeasuredAddressesAsync(string datasourceName, CancellationToken cancellationToken)
    {
        await _markingGate.WaitAsync(cancellationToken);
        try
        {
            await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var hits = await context.PrefillAddressProbes
                .AsNoTracking()
                .Where(probe => probe.Datasource == datasourceName)
                .ToListAsync(cancellationToken);
            if (hits.Count == 0)
            {
                return new MeasuredAddresses([], new Dictionary<Guid, string>());
            }

            var tokens = hits.Select(hit => hit.Token).ToList();
            var stored = await context.PrefillRuns
                .AsNoTracking()
                .Where(run => tokens.Contains(run.Id))
                .ToDictionaryAsync(run => run.Id, run => run.ClientAddressesJson, cancellationToken);
            // A hit re-read after a log reprocess or a LogEntries clear finds its address stored and
            // stays out of the unbudgeted marking; the reset that re-read it cleared every cursor, so
            // the budgeted catch-up marks that run.
            var addresses = hits
                .Where(hit => stored.TryGetValue(hit.Token, out var json)
                    && json != JsonSerializer.Serialize(new[] { hit.ClientIp }))
                .ToDictionary(hit => hit.Token, hit => hit.ClientIp);
            return new MeasuredAddresses(tokens, addresses);
        }
        finally
        {
            _markingGate.Release();
        }
    }

    /// <summary>
    /// Stores each measured address as its run's only address and deletes the hits that were read.
    /// Called only after the marking returned, so a throw or a stop before this commit leaves the
    /// hits and the next pass marks those runs again. A token that matches no run (a run deleted by
    /// a history clear after its tagged request, or a line re-read after a reprocess) is deleted too.
    /// </summary>
    internal async Task CommitMeasuredAddressesAsync(MeasuredAddresses measured, CancellationToken cancellationToken)
    {
        if (measured.Tokens.Count == 0)
        {
            return;
        }

        await _markingGate.WaitAsync(cancellationToken);
        try
        {
            await using var executionContext = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var execution = executionContext.Database.CreateExecutionStrategy();
            // ExecuteUpdateAsync skips the run's Revision check, so a progress save of the same run
            // between the read and this commit never makes it throw.
            await execution.ExecuteAsync(async _ =>
            {
                await using AppDbContext context = await _contextFactory.CreateDbContextAsync(cancellationToken);
                await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                foreach (var (runId, address) in measured.Addresses)
                {
                    var addressesJson = JsonSerializer.Serialize(new[] { address });
                    await context.PrefillRuns
                        .Where(run => run.Id == runId)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(run => run.ClientAddressesJson, addressesJson), cancellationToken);
                }
                await context.PrefillAddressProbes
                    .Where(probe => measured.Tokens.Contains(probe.Token))
                    .ExecuteDeleteAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }, cancellationToken);
        }
        finally
        {
            _markingGate.Release();
        }
    }

    internal long MarkingResetGeneration => Interlocked.Read(ref _markingResetGeneration);

    public void ResetMarkingPass(IStateService stateService)
    {
        lock (_markingResetLock)
        {
            Interlocked.Increment(ref _markingResetGeneration);
            // Cleared here and not only by the next pass, so a restart before that pass still reads every run.
            stateService.ClearPrefillMarkingCursors();
        }
    }

    /// <summary>
    /// Stores a marking pass's cursor unless a reset ran since the pass read <paramref name="generation"/>.
    /// </summary>
    internal void SetMarkingCursorUnlessReset(IStateService stateService, string datasourceName, DateTime cursor, long generation)
    {
        lock (_markingResetLock)
        {
            if (MarkingResetGeneration == generation)
            {
                stateService.SetPrefillMarkingCursorUtc(datasourceName, cursor);
            }
        }
    }

    internal async Task InterruptRunsAsync(string sessionId, string reason, CancellationToken cancellationToken)
    {
        var saved = await GetRunsAsync(sessionId, cancellationToken);
        foreach (var row in saved.Where(row => row.CompletedAtUtc is null))
        {
            var snapshot = JsonSerializer.Deserialize<DaemonRunSnapshot>(row.SnapshotJson)
                ?? throw new JsonException("Persisted run snapshot is null.");
            var run = new DaemonRun
            {
                PrefillRunId = row.Id,
                SessionId = sessionId,
                DaemonInstanceId = row.DaemonInstanceId,
                Snapshot = snapshot,
                HistoryIncomplete = true,
                Options = JsonSerializer.Deserialize<DaemonRunOptions>(row.OptionsJson)
                    ?? throw new JsonException("Persisted run options are null.")
            };
            await SaveRunAsync(run, snapshot with
            {
                State = "failed",
                Reason = reason,
                Sequence = snapshot.Sequence + 1,
                UpdatedAt = DateTimeOffset.UtcNow
            }, [], true, cancellationToken);
        }
    }

    /// <summary>
    /// Closes with <c>instance-changed</c> the open runs of this platform's sessions that are not
    /// Active and whose id is not in <paramref name="listedSessionIds"/>, the sessions whose
    /// persistent container the startup re-adopt listed and did not remove.
    /// </summary>
    internal async Task InterruptRunsOfEndedSessionsAsync(PrefillPlatform platform, IReadOnlySet<string> listedSessionIds,
        CancellationToken cancellationToken)
    {
        var listed = listedSessionIds.ToList();
        List<string> ended;
        await using (var context = await _contextFactory.CreateDbContextAsync(cancellationToken))
        {
            ended = await context.PrefillRuns
                .AsNoTracking()
                .Where(run => run.CompletedAtUtc == null
                    && run.Session!.Platform == platform
                    && run.Session.Status != PrefillSessionStatus.Active
                    && !listed.Contains(run.SessionId))
                .Select(run => run.SessionId)
                .Distinct()
                .ToListAsync(cancellationToken);
        }

        foreach (var sessionId in ended)
        {
            await InterruptRunsAsync(sessionId, "instance-changed", cancellationToken);
        }
    }

    /// <summary>
    /// Adds the cache network gateways to old bridge-mode runs of <paramref name="platform"/>: a run
    /// with a stored address inside a Docker bridge subnet and none inside a cache network's subnet
    /// gets each cache network's gateway it lacks. The cache's current networks are taken to be the
    /// ones it had during the old run. Host-mode runs (an alias outside every Docker subnet) and runs
    /// with no stored address are left as they are, so a second call changes nothing. Returns the
    /// number of runs changed.
    /// </summary>
    internal async Task<int> AddRunGatewaysAsync(PrefillPlatform platform, IReadOnlyList<IPNetwork> bridgeSubnets,
        IReadOnlyList<(IPNetwork Subnet, string Gateway)> cacheNetworks, CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var runs = await context.PrefillRuns
            .AsNoTracking()
            .Where(run => run.ClientAddressesJson != null && run.Session!.Platform == platform)
            .Select(run => new { run.Id, run.ClientAddressesJson })
            .ToListAsync(cancellationToken);

        var changed = 0;
        foreach (var run in runs)
        {
            var addresses = JsonSerializer.Deserialize<List<string>>(run.ClientAddressesJson!)
                ?? throw new JsonException("Persisted run addresses are null.");
            // A host-mode run stores the container's LANCACHE_IP env value as written; one that is not an
            // address lies in no subnet.
            var parsed = addresses
                .Select(address => IPAddress.TryParse(address, out var ip) ? ip : null)
                .OfType<IPAddress>()
                .ToList();
            if (!parsed.Any(ip => bridgeSubnets.Any(subnet => subnet.Contains(ip)))
                || parsed.Any(ip => cacheNetworks.Any(network => network.Subnet.Contains(ip))))
            {
                continue;
            }

            var addressesJson = JsonSerializer.Serialize(addresses
                .Concat(cacheNetworks.Select(network => network.Gateway))
                .Distinct(StringComparer.Ordinal)
                .ToList());
            await context.PrefillRuns
                .Where(saved => saved.Id == run.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(saved => saved.ClientAddressesJson, addressesJson), cancellationToken);
            changed++;
        }

        return changed;
    }

    internal async Task<List<PrefillRun>> GetRunsAsync(string sessionId, CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var cutoff = DateTime.UtcNow.AddHours(-24);
        var active = await context.PrefillRuns.AsNoTracking().Where(r => r.SessionId == sessionId && r.CompletedAtUtc == null)
            .ToListAsync(cancellationToken);
        var recent = await context.PrefillRuns.AsNoTracking().Where(r => r.SessionId == sessionId && r.CompletedAtUtc > cutoff)
            .OrderByDescending(r => r.CompletedAtUtc).Take(256).ToListAsync(cancellationToken);
        return [.. active, .. recent];
    }

    internal async Task<List<PrefillRunFailedGame>?> GetFailedGamesAsync(Guid runId, PrefillPlatform platform,
        CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var run = await context.PrefillRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId && r.Session != null
            && r.Session.IsPersistent && r.Session.Platform == platform, cancellationToken);
        if (run is null) return null;
        // When a run fails, the daemon leaves every game without a result Canceled (the server canceled a
        // stalled, signed-out or over-time run) or Skipped (the daemon failed the run itself). Only the games that
        // were downloading failed with the run, and they carry the run's reason; games still waiting never started.
        var runFailed = run.State == "failed";
        var currentAppId = runFailed
            ? (JsonSerializer.Deserialize<DaemonRunSnapshot>(run.SnapshotJson)
                ?? throw new JsonException("Persisted run snapshot is null.")).CurrentItem?.AppId
            : null;
        // No cap: the read covers one run and is bounded by that run's game count.
        var failed = await context.PrefillHistoryEntries.AsNoTracking()
            .Where(e => e.RunId == runId && (e.Status == PrefillHistoryEntryStatus.Failed || (runFailed
                && (e.Status == PrefillHistoryEntryStatus.Canceled || e.Status == PrefillHistoryEntryStatus.Skipped)
                && (e.AppId == currentAppId || e.BytesDownloaded > 0))))
            .OrderBy(e => e.Sequence).ToListAsync(cancellationToken);
        return [.. failed.Select(e =>
        {
            var reason = e.Status == PrefillHistoryEntryStatus.Failed ? e.Reason : run.Reason;
            return new PrefillRunFailedGame
            {
                AppId = e.AppId,
                Name = e.AppName,
                ReasonKey = reason switch
                {
                    // Only a Steam container signs in again by itself with its saved login
                    "auth-lost" => platform == PrefillPlatform.Steam
                        ? "errors.prefill.signInLost" : "errors.prefill.loginRequired",
                    "game-details-unavailable" => "errors.prefill.gameDetailsUnavailable",
                    // The Xbox daemon's reason for a game the LANCache gave back no data for
                    "cache-domain-missing" => "errors.prefill.cacheDomainMissing",
                    "stalled" => "signalr.scheduledPrefill.failedStalled",
                    "runtime-exceeded" => "signalr.scheduledPrefill.failedMaxRuntime",
                    _ => DaemonCommandException.StageKeyForCode(reason) switch
                    {
                        { } key => key,
                        null => "errors.prefill.gameDownloadFailed"
                    }
                }
            };
        })];
    }

    // Every caller holds the run's PrefillWork, and the history reset deletes only finished rows, so no other writer
    // can change this unfinished row between the read and the save.
    internal async Task SetRunCancellationAsync(Guid runId, CancellationToken cancellationToken, string? reason = null)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var saved = await context.PrefillRuns.SingleOrDefaultAsync(r => r.Id == runId && r.CompletedAtUtc == null,
            cancellationToken);
        if (saved is null) return;
        saved.CancelRequested = true;
        saved.Reason = reason ?? saved.Reason;
        saved.Revision++;
        await context.SaveChangesAsync(cancellationToken);
    }

    internal async Task<(bool Applied, List<DaemonRunItem> Items)> SaveRunAsync(
        DaemonRun run, DaemonRunSnapshot snapshot, IReadOnlyList<DaemonRunItem> items,
        bool terminal, CancellationToken cancellationToken)
    {
        await using var executionContext = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var execution = executionContext.Database.CreateExecutionStrategy();
        // A pass that lost a write conflict answers null, after its transaction is gone, and the next pass reads
        // the run and its games again.
        Func<CancellationToken, Task<(bool Applied, List<DaemonRunItem> Items)?>> save = async _ =>
        {
            await using AppDbContext context = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            PrefillRun? saved = await context.PrefillRuns.SingleOrDefaultAsync(r => r.Id == run.PrefillRunId, cancellationToken);
            // A Prefill Sessions reset deleted the run with its session row. Nothing is left to write, so the save
            // counts as done and the run's progress and end still apply in memory.
            if (saved is null)
                return (true, []);
            // A retried terminal save whose first commit landed but whose answer was lost finds its own completed
            // row. The games that commit ended carry its end time, so they stand in for the lost answer and the run
            // still ends in memory and records its prefilled apps; games an earlier save ended are not published again.
            if (terminal && saved.CompletedAtUtc.HasValue && saved.Sequence == snapshot.Sequence
                && saved.State == snapshot.State && saved.DaemonInstanceId == snapshot.DaemonInstanceId)
            {
                var endedByThisSave = await context.PrefillHistoryEntries
                    .Where(entry => entry.RunId == run.PrefillRunId && entry.CompletedAtUtc == saved.CompletedAtUtc)
                    .Select(entry => entry.AppId)
                    .ToListAsync(cancellationToken);
                return (true, items.Where(item => endedByThisSave.Contains(item.AppId)).ToList());
            }
            if (saved.CompletedAtUtc.HasValue || saved.DaemonInstanceId != snapshot.DaemonInstanceId
                || snapshot.Sequence < saved.Sequence)
                return (false, []);

            var changed = new List<DaemonRunItem>();
            var history = await context.PrefillHistoryEntries.Where(e => e.RunId == run.PrefillRunId)
                .ToDictionaryAsync(e => e.AppId, StringComparer.Ordinal, cancellationToken);
            foreach (var item in items)
            {
                var completed = false;
                if (history.TryGetValue(item.AppId, out var entry))
                {
                    if (entry.Sequence >= item.Sequence)
                        continue;
                    completed = entry.CompletedAtUtc.HasValue;
                }
                else
                {
                    entry = new PrefillHistoryEntry
                    {
                        RunId = run.PrefillRunId,
                        SessionId = run.SessionId,
                        AppId = item.AppId,
                        StartedAtUtc = run.Snapshot.StartedAt.UtcDateTime
                    };
                    context.PrefillHistoryEntries.Add(entry);
                    history.Add(item.AppId, entry);
                }
                entry.Sequence = item.Sequence;
                entry.AppName = item.Name is { Length: > 200 } ? item.Name[..200] : item.Name;
                entry.BytesDownloaded = Math.Max(entry.BytesDownloaded, item.BytesTransferred);
                entry.TotalBytes = Math.Max(entry.TotalBytes, item.TotalBytes ?? 0);
                entry.Reason = item.Reason is { Length: > 500 } ? item.Reason[..500] : item.Reason;
                if (!completed) entry.Status = (item.Result ?? item.State) switch
                {
                    "completed" => PrefillHistoryEntryStatus.Completed,
                    "already_cached" => PrefillHistoryEntryStatus.Cached,
                    "failed" => PrefillHistoryEntryStatus.Failed,
                    "canceled" => PrefillHistoryEntryStatus.Canceled,
                    "skipped" => PrefillHistoryEntryStatus.Skipped,
                    _ => PrefillHistoryEntryStatus.Running
                };
                if (!completed && entry.Status != PrefillHistoryEntryStatus.Running)
                    entry.CompletedAtUtc = snapshot.UpdatedAt.UtcDateTime;
                if (!completed) changed.Add(item);
            }
            if (terminal)
            {
                foreach (var entry in history.Values.Where(e => e.Status == PrefillHistoryEntryStatus.Running))
                {
                    entry.Status = snapshot.State == "canceled" ? PrefillHistoryEntryStatus.Canceled : PrefillHistoryEntryStatus.Failed;
                    entry.CompletedAtUtc = snapshot.UpdatedAt.UtcDateTime;
                    entry.Reason = snapshot.Reason ?? "outcome-unknown";
                }
                saved.CompletedAtUtc = snapshot.UpdatedAt.UtcDateTime;
            }
            saved.Revision++;
            saved.Sequence = snapshot.Sequence;
            saved.State = snapshot.State;
            saved.Reason = snapshot.Reason is { Length: > 500 } ? snapshot.Reason[..500] : snapshot.Reason ?? run.CancelReason;
            saved.SnapshotJson = JsonSerializer.Serialize(snapshot);
            saved.HistoryIncomplete = run.HistoryIncomplete;
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Another owner saved this run first, or a Prefill History reset deleted games this save
                // changes. The next pass returns above for a run another owner advanced or ended, and writes
                // the deleted games again otherwise.
                return null;
            }
            return (true, changed);
        };
        while (true)
        {
            if (await execution.ExecuteAsync(save, cancellationToken) is { } stored)
                return stored;
        }
    }

    /// <summary>
    /// Gets prefill history for a session.
    /// </summary>
    public async Task<List<PrefillHistoryEntry>> GetHistoryAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await context.PrefillHistoryEntries
            .AsNoTracking()
            .Where(e => e.SessionId == sessionId)
            .OrderByDescending(e => e.StartedAtUtc)
            .ToListAsync(cancellationToken);
    }

    #endregion

    #region Admin Operations

    /// <summary>
    /// Bans the person who started a prefill session and, when the session captured a game username
    /// (Steam/Epic/Xbox), that username with it.
    /// Returns null when the session cannot be found, or when it has no username and nobody to ban.
    /// </summary>
    public async Task<BannedPrefillUser?> BanUserBySessionAsync(
        string sessionId,
        string? reason = null,
        string? bannedBy = null)
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        var session = await context.PrefillSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.SessionId == sessionId);

        if (session == null)
        {
            _logger.LogWarning("Cannot ban user for session {SessionId} - session not found", sessionId);
            return null;
        }

        var bannedBySessionId = session.CreatedBySessionId == Guid.Empty
            ? null
            : session.CreatedBySessionId.ToString();

        Guid? person = await FindBannablePersonAsync(context, session);
        if (!string.IsNullOrEmpty(session.AccountUsername))
        {
            return await BanUserAsync(
                session.AccountUsername,
                reason,
                bannedBySessionId,
                bannedBy,
                person);
        }

        if (person == null)
        {
            _logger.LogWarning("Cannot ban user for session {SessionId} - no username and nobody to ban", sessionId);
            return null;
        }

        return await BanByUserIdAsync(
            person.Value,
            reason,
            bannedBySessionId,
            bannedBy);
    }

    /// <summary>
    /// The id a ban of this prefill keeps out: the account that started it, which has a new session after each
    /// sign-in, or the guest's own session. Null for the main administrator, whom a ban would lock out of the
    /// installation, and for the session every browser shares while sign-in is off.
    /// </summary>
    private static async Task<Guid?> FindBannablePersonAsync(AppDbContext context, PrefillSession session)
    {
        UserSession? signIn = await context.UserSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == session.CreatedBySessionId);
        if ((session.CreatedByAccountId ?? signIn?.AccountId) is { } accountId)
        {
            return await context.UserAccounts.AnyAsync(account => account.Id == accountId && account.IsMainAdmin)
                ? null
                : accountId;
        }

        return session.CreatedBySessionId == Guid.Empty || signIn?.SessionType == SessionType.Admin
            ? null
            : session.CreatedBySessionId;
    }

    #endregion
}
