using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class EpicPictureOfAFirstDownloadTests
{
    /// <summary>
    /// The picture list leaves out an Epic game nobody downloaded here. A page that is open when such a game gets its
    /// first download is told to read the list again, once, and only when a picture of that game is stored. The stored
    /// picture may spell the id in another case than the download.
    /// </summary>
    [Fact]
    public async Task AnOpenPageReadsThePictureListAgainOnlyAtTheFirstDownloadAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using (AppDbContext seed = database.Factory.CreateDbContext())
        {
            seed.EpicCdnPatterns.Add(ResolverUnmatchedScanTests.NewEpicPattern("/Builds/pictured/", "Pictured Game"));
            seed.EpicCdnPatterns.Add(ResolverUnmatchedScanTests.NewEpicPattern("/Builds/plain/", "Plain Game"));
            seed.GameImages.Add(new GameImage
            {
                AppId = "picturedgame",
                Service = "epicgames",
                ImageData = [1, 2, 3],
                FetchedAtUtc = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        ISignalRNotificationService notifications =
            DispatchProxy.Create<ISignalRNotificationService, CacheScanDetectionPhaseTests.RecordingNotifications>();
        var sent = (CacheScanDetectionPhaseTests.RecordingNotifications)(object)notifications;
        EpicMappingService service = ResolverUnmatchedScanTests.NewEpicService(
            database.Options, NullLogger<EpicMappingService>.Instance, notifications: notifications);

        await DownloadAsync(database, service, "plain");
        Assert.Equal(0, sent.Count(SignalREvents.GameImagesUpdated));

        await DownloadAsync(database, service, "pictured");
        Assert.Equal(1, sent.Count(SignalREvents.GameImagesUpdated));

        await DownloadAsync(database, service, "pictured");
        Assert.Equal(1, sent.Count(SignalREvents.GameImagesUpdated));
        Assert.Equal(3, sent.Count(SignalREvents.DownloadsRefresh));
    }

    private static async Task DownloadAsync(TestDatabase database, EpicMappingService service, string build)
    {
        await using (AppDbContext context = database.Factory.CreateDbContext())
        {
            Download download = ResolverUnmatchedScanTests.NewDownload(
                "epicgames", ResolverUnmatchedScanTests.EpicUrl(build), active: false);
            // One row per client, service, start and address: a second download starts later.
            download.StartTimeUtc = DateTime.UtcNow;
            context.Downloads.Add(download);
            await context.SaveChangesAsync();
        }

        Assert.Equal(1, await service.ResolveDownloadsAsync());
    }
}
