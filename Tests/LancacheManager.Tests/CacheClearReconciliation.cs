using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

internal sealed class CacheClearReconciliation : CacheReconciliationService
{
    private readonly IServiceProvider _scopedServices;

    public CacheClearReconciliation(
        IServiceProvider services,
        IConfiguration configuration,
        DatasourceService datasources,
        IStateService state,
        ISignalRNotificationService notifications,
        IUnifiedOperationTracker tracker,
        RustProcessHelper rust,
        IPathResolver paths,
        GameCacheDetectionService gameCacheDetectionService,
        IHostApplicationLifetime lifetime,
        DatasourceCapabilityService capability)
        : base(
            services,
            NullLogger<CacheReconciliationService>.Instance,
            configuration,
            datasources,
            state,
            notifications,
            tracker,
            rust,
            nginxLogRotationService: null!,
            paths,
            gameCacheDetectionDataService: null!,
            gameCacheDetectionService,
            evictedDetectionPreservationService: null!,
            operationQueue: null!,
            lifetime,
            capability,
            CacheScanGateHarness.Idle())
    {
        _scopedServices = services;
    }

    public override async Task ReconcileRepairAsync(
        OperationRepair repair,
        CancellationToken cancellationToken)
    {
        using IServiceScope scope = _scopedServices.CreateScope();
        AppDbContext context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (OperationRepairSource source in repair.Sources.Where(source =>
                     source.NativeLaunchAuthorized
                     && source.ReconcileCache
                     && !string.IsNullOrWhiteSpace(source.KeyScheme)))
        {
            bool cacheFilesRemain = source.CacheRoot is { } root
                && Directory.Exists(root)
                && Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                    .Any(path => !Path.GetFileName(path).StartsWith(
                        ".lancache-repair-",
                        StringComparison.OrdinalIgnoreCase));
            if (cacheFilesRemain)
            {
                continue;
            }

            await context.Downloads
                .Where(download => download.Datasource.ToLower() == source.Datasource.ToLower())
                .ExecuteUpdateAsync(
                    updates => updates.SetProperty(download => download.IsEvicted, true),
                    cancellationToken);
        }
    }
}
