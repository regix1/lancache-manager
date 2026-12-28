// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Infrastructure.Services.Base;

/// <summary>
/// Base class for background services that need a scoped service provider
/// (e.g., for database context access).
/// </summary>
public abstract class ScopedScheduledBackgroundService : ScheduledBackgroundService
{
    protected readonly IServiceProvider _serviceProvider;

    protected ScopedScheduledBackgroundService(
        IServiceProvider serviceProvider,
        ILogger logger,
        IConfiguration configuration)
        : base(logger, configuration)
    {
        _serviceProvider = serviceProvider;
    }

    protected override async Task ExecuteWorkAsync(CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        await ExecuteWorkAsync(scope.ServiceProvider, cancellationToken);
    }

    /// <summary>
    /// Execute work with access to scoped services.
    /// </summary>
    protected abstract Task ExecuteWorkAsync(
        IServiceProvider scopedServices,
        CancellationToken cancellationToken);
}
