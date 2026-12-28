// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services;

/// <summary>
/// Decides whether a whole-service count or removal takes the logged-URL path, the scoped
/// unmapped-files path, or is refused because the service's files cannot be distinguished without logs.
/// </summary>
public sealed class ServiceRemovalPathService
{
    private readonly IDbContextFactory<AppDbContext> _dbContexts;
    private readonly IStateService _stateService;

    public ServiceRemovalPathService(
        IDbContextFactory<AppDbContext> dbContexts,
        IStateService stateService)
    {
        _dbContexts = dbContexts;
        _stateService = stateService;
    }

    /// <summary>
    /// Chooses the removal path for <paramref name="serviceName"/> under <paramref name="mode"/>.
    /// Throws <see cref="ConflictException"/> with <c>signalr.serviceRemove.noLogRefused</c> when
    /// Thorough mode has no logged URLs for a name whose unmapped files cannot be told apart.
    /// </summary>
    public async Task<ServiceRemovalPath> DecideAsync(
        string serviceName,
        CacheRemovalMode mode,
        CancellationToken cancellationToken = default)
    {
        if (mode == CacheRemovalMode.Fast)
        {
            return ServiceRemovalPath.Logged;
        }

        if (await HasLoggedServiceUrlsAsync(serviceName, cancellationToken))
        {
            return ServiceRemovalPath.Logged;
        }

        var lower = serviceName.ToLowerInvariant();
        if (lower is "unknown" or "ip-address" or "localhost" or "windows-update"
            || lower.Contains('.', StringComparison.Ordinal)
            || BannerSource.CacheServiceFamily(serviceName) == BannerSource.XboxService)
        {
            throw new ConflictException(
                $"Service '{serviceName}' has no logged URLs and cannot be removed from unmapped files.")
            {
                StageKey = "signalr.serviceRemove.noLogRefused"
            };
        }

        return ServiceRemovalPath.NoLog;
    }

    /// <summary>
    /// Reads the stored removal mode once, decides the path for <paramref name="serviceName"/>,
    /// and throws a keyed <see cref="ConflictException"/> if the path does not match
    /// <paramref name="expected"/>. Returns the mode the decision ran under.
    /// </summary>
    public async Task<CacheRemovalMode> RequirePathAsync(
        string serviceName,
        ServiceRemovalPath expected,
        CancellationToken cancellationToken = default)
    {
        var mode = _stateService.GetCacheRemovalMode();
        var actual = await DecideAsync(serviceName, mode, cancellationToken);
        if (actual != expected)
        {
            throw expected == ServiceRemovalPath.Logged
                ? new ConflictException(
                    $"Service '{serviceName}' has no logged URLs and requires a confirmed unmapped count before removal.")
                {
                    StageKey = "signalr.serviceRemove.noLogNeedsCount"
                }
                : new ConflictException(
                    $"Removal path for service '{serviceName}' changed since the count finished.")
                {
                    StageKey = "signalr.serviceRemove.countChanged"
                };
        }

        return mode;
    }

    /// <summary>
    /// Returns true when at least one <c>LogEntries</c> row matches <paramref name="serviceName"/>
    /// (case-insensitive) with a non-empty <c>Url</c>.
    /// </summary>
    public async Task<bool> HasLoggedServiceUrlsAsync(
        string serviceName,
        CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContexts.CreateDbContextAsync(cancellationToken);
        return await HasLoggedServiceUrlsAsync(dbContext, serviceName, cancellationToken);
    }

    internal static Task<bool> HasLoggedServiceUrlsAsync(
        AppDbContext dbContext,
        string serviceName,
        CancellationToken cancellationToken = default)
    {
        var normalized = serviceName.ToLowerInvariant();
        return dbContext.LogEntries
            .AsNoTracking()
            .AnyAsync(
                entry => entry.Service.ToLower() == normalized && !string.IsNullOrEmpty(entry.Url),
                cancellationToken);
    }
}
