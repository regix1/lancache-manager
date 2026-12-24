using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A full Steam scan and the mapping reset arm cleared GameName on every Downloads row, Epic rows
/// included. Such a row keeps its EpicAppId, so the old candidate test (empty id only) never offered
/// it again, and cache detection needs both columns filled before the row reaches a bucket. This test
/// runs EpicMappingService.ResolveDownloadsAsync on a seeded database, so it pins the candidate rule
/// the service ships, in the SQL the service sends.
/// </summary>
public class EpicNameRecoveryTests
{
    [Fact]
    public async Task ResolveDownloads_NamesRowsMissingAnAppIdOrAName()
    {
        await using var database = await TestDatabase.CreateAsync();
        // The row this recovers: id kept, name wiped.
        var kept = NewDownload("Fortnite", null);
        // Never named in the first place.
        var never = NewDownload(null, null);
        var empty = NewDownload("", null);
        // Fully mapped rows stay out, so a resolve run does not reload the whole table.
        var mapped = NewDownload("Fortnite", "Fortnite Before Rename");
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.EpicCdnPatterns.Add(new EpicCdnPattern
            {
                AppId = "Fortnite",
                Name = "Fortnite",
                ChunkBaseUrl = "/Builds/fortnite/",
                LastSeenAtUtc = DateTime.UtcNow
            });
            seed.Downloads.AddRange(kept, never, empty, mapped);
            await seed.SaveChangesAsync();
        }

        var service = new EpicMappingService(
            NullLogger<EpicMappingService>.Instance,
            new EpicApiDirectClient(new HttpClient(), NullLogger<EpicApiDirectClient>.Instance),
            (EpicAuthStorageService)RuntimeHelpers.GetUninitializedObject(typeof(EpicAuthStorageService)),
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            database.Factory,
            DispatchProxy.Create<IUnifiedOperationTracker, NullReturningProxy>(),
            DispatchProxy.Create<IServiceScopeFactory, NullReturningProxy>(),
            DispatchProxy.Create<IStateService, NullReturningProxy>());

        Assert.Equal(3, await service.ResolveDownloadsAsync());

        await using var db = database.Factory.CreateDbContext();
        var names = await db.Downloads.ToDictionaryAsync(download => download.Id, download => download.GameName);
        Assert.Equal("Fortnite", names[kept.Id]);
        Assert.Equal("Fortnite", names[never.Id]);
        Assert.Equal("Fortnite", names[empty.Id]);
        Assert.Equal("Fortnite Before Rename", names[mapped.Id]);
    }

    private static Download NewDownload(string? epicAppId, string? gameName) =>
        new()
        {
            Service = "epicgames",
            ClientIp = "127.0.0.1",
            StartTimeUtc = DateTime.UtcNow.AddMinutes(-10),
            EndTimeUtc = DateTime.UtcNow.AddMinutes(-5),
            EpicAppId = epicAppId,
            GameName = gameName,
            LastUrl = "http://epicgames-download1.akamaized.net/Builds/fortnite/CloudDir/ChunksV4/00.chunk",
            IsActive = false,
            CacheHitBytes = 1024
        };
}
