// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services;

/// <summary>
/// Periodically republishes every currently valid (non-revoked, non-expired) user session into the
/// unified activity registry as a full <see cref="IActivityRegistry.ReplaceAsync"/> snapshot - the same
/// "poller recomputes the full active set" pattern RustSpeedTrackerService uses for downloads.
/// SessionService's create/revoke/delete calls already report individual transitions the instant they
/// happen; this reconciler is the self-healing pass that covers what those can't reach: a session that
/// already existed in the database before this process started (e.g. one that survived a restart) never
/// gets an individual create-time report, so without this pass the registry would never learn it exists
/// and every "is this session present" consumer would treat it as permanently absent.
///
/// Each pass also closes the live connections of sessions that are over. A guest's time runs out without
/// any call that could close them.
///
/// A plain <see cref="BackgroundService"/> on purpose, not ScheduledBackgroundService or
/// ConfigurableScheduledService: ServiceScheduleRegistry auto-registers any IHostedService of either of
/// those types as a user-facing card on the Schedules page, which is wrong for an internal reconciliation
/// detail that has nothing for a user to configure.
/// </summary>
public class UserSessionActivityReconciler : BackgroundService
{
    private static readonly TimeSpan _startupDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(60);

    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly IActivityRegistry _activityRegistry;
    private readonly ConnectionTrackingService _connections;
    private readonly ILogger<UserSessionActivityReconciler> _logger;

    public UserSessionActivityReconciler(
        IDbContextFactory<AppDbContext> dbContextFactory,
        IActivityRegistry activityRegistry,
        ConnectionTrackingService connections,
        ILogger<UserSessionActivityReconciler> logger)
    {
        _dbContextFactory = dbContextFactory;
        _activityRegistry = activityRegistry;
        _connections = connections;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(_startupDelay, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CloseEndedConnectionsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to close the live connections of ended sessions");
            }

            try
            {
                await ReconcileOnceAsync(_dbContextFactory, _activityRegistry, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutdown mid-query - not a real failure, don't log it as one.
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to reconcile user session presence");
            }

            try
            {
                await Task.Delay(_interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task CloseEndedConnectionsAsync(CancellationToken cancellationToken)
    {
        // Read before the database, so a session that starts in between is not taken for an ended one.
        Guid[] connected = _connections.GetSessionIds();
        if (connected.Length == 0)
            return;

        DateTime now = DateTime.UtcNow;
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        List<Guid> live = await context.UserSessions
            .Where(s => connected.Contains(s.Id) && !s.IsRevoked && s.ExpiresAtUtc > now)
            .Select(s => s.Id)
            .ToListAsync(cancellationToken);
        foreach (Guid ended in connected.Except(live))
            _connections.AbortConnections(ended);
    }

    /// <summary>
    /// One reconciliation pass: replaces the entire UserSession/Present active set with exactly the
    /// sessions that are currently valid in the database. Extracted as an internal seam so the query and
    /// the ReplaceAsync call can be unit tested without running the BackgroundService loop.
    /// </summary>
    internal static async Task ReconcileOnceAsync(
        IDbContextFactory<AppDbContext> dbContextFactory,
        IActivityRegistry activityRegistry,
        CancellationToken cancellationToken)
    {
        // Read before the sessions: a sign-in, sign-out or delete reported after this point is newer than what the
        // query below returns, and the replace leaves the set to it.
        long scopeVersion = activityRegistry.GetScopeVersion(ActivityDomains.UserSession, ActivityAspects.Present);
        DateTime now = DateTime.UtcNow;
        using AppDbContext context = dbContextFactory.CreateDbContext();
        List<Guid> activeIds = await context.UserSessions
            .AsNoTracking()
            .Where(s => !s.IsRevoked && s.ExpiresAtUtc > now)
            .Select(s => s.Id)
            .ToListAsync(cancellationToken);

        var active = new Dictionary<string, int>(StringComparer.Ordinal);
        Dictionary<string, SessionAudience>? audiences = null;
        if (activeIds.Count > 0)
        {
            List<SessionAudience> stored = await SessionService.StoredAudiences(context, activeIds).ToListAsync(cancellationToken);
            audiences = new Dictionary<string, SessionAudience>(stored.Count, StringComparer.Ordinal);
            foreach (SessionAudience audience in stored)
            {
                string key = audience.SessionId.ToString();
                active[key] = 1;
                audiences[key] = audience;
            }
        }

        await activityRegistry.ReplaceAsync(
            ActivityDomains.UserSession, ActivityAspects.Present, active, audiences, ifUnchangedSince: scopeVersion);
    }
}
