// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Models;

namespace LancacheManager.Infrastructure.Services;

public sealed class PersistentContainerImageService : ScheduledBackgroundService
{
    private readonly IServiceScopeFactory _scopes;

    public PersistentContainerImageService(
        ILogger<PersistentContainerImageService> logger,
        IConfiguration configuration,
        IServiceScopeFactory scopes)
        : base(logger, configuration)
    {
        _scopes = scopes;
    }

    protected override string ServiceName => "PersistentContainerImage";

    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

    public override bool DefaultRunOnStartup => true;

    public override string ServiceKey => "persistentContainerImage";

    protected override Task OnStartupAsync(CancellationToken cancellationToken)
        => RunOnceAsync(cancellationToken);

    protected override Task ExecuteWorkAsync(CancellationToken cancellationToken)
        => RunOnceAsync(cancellationToken);

    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        using IServiceScope scope = _scopes.CreateScope();
        IServiceProvider services = scope.ServiceProvider;
        foreach (PrefillPlatform platform in Enum.GetValues<PrefillPlatform>())
        {
            await ProcessPlatformAsync(services, platform, cancellationToken);
        }
    }

    private async Task ProcessPlatformAsync(
        IServiceProvider services,
        PrefillPlatform platform,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var daemon = PrefillDaemonServiceBase.ResolveDaemon(services, platform);
            if (daemon is not null)
            {
                await daemon.ReconcilePersistentImageAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Persistent container image reconciliation failed for platform {Platform}",
                platform);
        }
    }
}
