using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

[Collection(nameof(DatabaseResetCollection))]
public sealed class EpicBlankPatternNameAfterResetTests
{
    [Fact]
    public async Task ResettingEpicMappings_DoesNotLeaveADownloadWithoutANameAsync()
    {
        const string appId = "epic-delisted";
        const string chunkBaseUrl = "/Builds/delisted/";
        await using TestDatabase database = await TestDatabase.CreateAsync();
        Download download = new()
        {
            Service = "epicgames",
            ClientIp = "127.0.0.1",
            StartTimeUtc = DateTime.UtcNow.AddMinutes(-10),
            EndTimeUtc = DateTime.UtcNow.AddMinutes(-5),
            EpicAppId = appId,
            GameName = appId,
            LastUrl = "http://fastly-download.epicgames.com/Builds/delisted/CloudDir/00.chunk",
            IsActive = false,
            CacheHitBytes = 1024
        };
        await using (AppDbContext seed = database.Factory.CreateDbContext())
        {
            seed.EpicGameMappings.Add(new EpicGameMapping
            {
                AppId = appId,
                Name = appId,
                DiscoveredAtUtc = DateTime.UtcNow,
                LastSeenAtUtc = DateTime.UtcNow,
                DiscoveredByHash = string.Empty,
                Source = "prefill-login"
            });
            seed.Downloads.Add(download);
            await seed.SaveChangesAsync();
        }

        EpicMappingService epicService = EpicEmptyAppIdIdentityTests.NewMappingService(database.Options);
        await epicService.MergeCdnPatternsAsync(
        [
            new CdnInfo
            {
                AppId = appId,
                Name = string.Empty,
                CdnHost = "fastly-download.epicgames.com",
                ChunkBaseUrl = chunkBaseUrl
            }
        ]);

        await using AppDbContext serviceContext = await database.Factory.CreateDbContextAsync();
        await using ServiceProvider app = DatabaseResetSessionsClearedTests.NewApp();
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        (DatabaseService resetService, UnifiedOperationTracker tracker, Guid operationId) =
            DatabaseResetSessionsClearedTests.NewReset(database, serviceContext, app, notifications);

        await DatabaseResetSessionsClearedTests.RunResetAsync(
            resetService,
            operationId,
            ["EpicGameMappings"],
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);

        int resolvedCount = await epicService.ResolveDownloadsAsync();
        Assert.Equal(1, resolvedCount);

        await using AppDbContext db = database.Factory.CreateDbContext();
        Download resolved = await db.Downloads.SingleAsync(row => row.Id == download.Id);
        Assert.Equal(appId, resolved.EpicAppId);
        Assert.Equal(appId, resolved.GameName);
    }
}
