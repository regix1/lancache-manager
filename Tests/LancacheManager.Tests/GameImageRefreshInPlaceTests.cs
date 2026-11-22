using System.Net;
using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Pins the two halves of refreshing banners in place rather than deleting them first.
///
/// Clearing the cache used to empty the GameImages table, so /available reported only what had been
/// re-stored so far and every banner past the first batch dropped to a placeholder for the length of
/// the pass. Rows are now backdated into the stale-refresh phase instead, which overwrites each one
/// where it stands, so no banner leaves the screen. The second half is what keeps that affordable:
/// re-fetching art that came back byte-identical must not move the version the banner URL carries,
/// or every client would re-download every banner on every pass.
///
/// On the serialized collection for the same reason as the other image tests: they drive the static
/// execution lock inside GameImageFetchService, which is process-wide.
/// </summary>
[Collection(nameof(GameImageExecutionLockCollection))]
public sealed class GameImageRefreshInPlaceTests
{
    private static readonly TimeSpan PassTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StaleCutoff = TimeSpan.FromDays(7);

    // ImageCacheService.ClearCacheAsync marks every row for re-fetch with a single ExecuteUpdate
    // statement, and that half has NO test here. The InMemory provider rejects ExecuteUpdate and
    // ExecuteDelete outright, and the only provider in reach that runs them, SQLite, pulls
    // SQLitePCLRaw.lib.e_sqlite3, which carries a known high-severity advisory that this solution's
    // NuGet audit turns into a build error. Loading the rows instead of a set-based statement would
    // pull every banner's bytes into memory on a real install, which is not a trade worth making for
    // testability. The tests below cover the half that is reachable: what the stale phase does with
    // the rows once they are marked.

    [Fact]
    public async Task ArtThatCameBackUnchangedDoesNotMoveItsVersionOrAnnounceAsync()
    {
        // Seeded bytes and served bytes are both 6000 zeros, so the refresh stores art identical to
        // what was already there.
        var (emits, images) = await RunStalePassAsync(
            seededImage: new byte[6000], servedImage: new byte[6000], imageCount: 1);
        var image = images.Single();

        // The banner URL is versioned by UpdatedAtUtc ?? FetchedAtUtc. It must stay back where it was,
        // or every client re-downloads a banner whose bytes are identical.
        Assert.NotNull(image.UpdatedAtUtc);
        Assert.True(image.UpdatedAtUtc < DateTime.UtcNow - StaleCutoff,
            $"the version moved to {image.UpdatedAtUtc:o} for art that did not change");

        // FetchedAtUtc still has to move, or this row is re-fetched on every pass forever.
        Assert.True(image.FetchedAtUtc > DateTime.UtcNow - StaleCutoff,
            "the staleness clock did not move, so this row would be re-fetched every pass");

        // Only the one ungated emit that every pass ends with. No mid-pass announcement, because
        // there is nothing new to put on screen.
        Assert.Equal(1, emits);
    }

    [Fact]
    public async Task ArtThatActuallyChangedMovesItsVersionAndAnnouncesAsync()
    {
        var seeded = Enumerable.Repeat((byte)1, 6000).ToArray();
        var (emits, images) = await RunStalePassAsync(
            seededImage: seeded, servedImage: new byte[6000], imageCount: 1);
        var image = images.Single();

        Assert.NotNull(image.UpdatedAtUtc);
        Assert.Equal(new byte[6000], image.ImageData);

        // The mid-pass announcement plus the terminal one: this is what puts new art on screen while
        // the pass is still running instead of only at the end.
        Assert.Equal(2, emits);
    }

    /// <summary>
    /// The stale phase works through its rows fifty at a time and clears the change tracker after
    /// every save, so rows read before their own batch are detached by the time they are edited and
    /// their new bytes are dropped on the floor. With more rows than fit in one batch, this is what
    /// says every one of them actually reached the database.
    /// </summary>
    [Fact]
    public async Task EveryStaleImagePastTheFirstBatchIsWrittenBackAsync()
    {
        var seeded = Enumerable.Repeat((byte)1, 6000).ToArray();
        var (_, images) = await RunStalePassAsync(
            seededImage: seeded, servedImage: new byte[6000], imageCount: 120);

        Assert.Equal(120, images.Count);
        foreach (var image in images)
        {
            Assert.Equal(new byte[6000], image.ImageData);
            Assert.True(image.FetchedAtUtc > DateTime.UtcNow - StaleCutoff,
                $"image {image.AppId} was never re-fetched");
        }
    }

    private static async Task<(int Emits, List<GameImage> Images)> RunPassAsync(
        HttpMessageHandler handler,
        Action<AppDbContext> seed)
    {
        var databaseName = $"image-refresh-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options => options.UseInMemoryDatabase(databaseName));
        services.AddSingleton<IHttpClientFactory>(new SingleHandlerHttpClients(handler));
        await using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            seed(db);
            await db.SaveChangesAsync();
        }

        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();

        var service = new GameImageFetchService(
            provider,
            NullLogger<GameImageFetchService>.Instance,
            new ConfigurationBuilder().Build(),
            DispatchProxy.Create<IStateService, NullReturningProxy>(),
            notifications,
            DispatchProxy.Create<IImageCacheService, NullReturningProxy>(),
            tracker);

        Assert.NotNull(await service.StartFetchInBackgroundAsync(refreshEpicImageUrls: false, RunTrigger.Scheduled));

        var deadline = DateTime.UtcNow + PassTimeout;
        while (tracker.GetActiveOperations(OperationType.GameImageFetch).Any())
        {
            Assert.True(DateTime.UtcNow < deadline, "a fetch pass never finished");
            await Task.Delay(10);
        }

        var recorder = (RecordingNotifications)(object)notifications;
        var emits = recorder.Events.Count(e => e.EventName == SignalREvents.GameImagesUpdated);

        using var readScope = provider.CreateScope();
        var readDb = readScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var images = await readDb.GameImages.AsNoTracking().ToListAsync();

        return (emits, images);
    }

    private static Task<(int Emits, List<GameImage> Images)> RunStalePassAsync(
        byte[] seededImage,
        byte[] servedImage,
        int imageCount)
        => RunPassAsync(new FixedBytesHandler(servedImage), db =>
        {
            // With only this download, the stale phase is the only one that does any work.
            db.Downloads.Add(OriginDownload());
            for (var i = 0; i < imageCount; i++)
            {
                var appId = (570 + i).ToString();
                db.GameImages.Add(new GameImage
                {
                    AppId = appId,
                    Service = "steam",
                    ImageData = seededImage,
                    SourceUrl = $"https://example.com/{appId}.jpg",
                    FetchedAtUtc = DateTime.UtcNow.AddDays(-10)
                });
            }
        });

    /// <summary>
    /// The refresh pass keeps the banner order the first fetch uses: a game the Steam list names
    /// refreshes from Steam's header, and any other game from its mapping's own art.
    /// </summary>
    [Fact]
    public async Task AStaleEpicBannerRefreshesFromSteamWhenTheListNamesItsAppIdAsync()
    {
        const string listedUrl = "https://cdn1.epicgames.com/offer/ginger.jpg?w=640&h=360&resize=1";
        const string unlistedUrl = "https://cdn1.epicgames.com/offer/fortnite.jpg?w=640&h=360&resize=1";
        var (_, images) = await RunPassAsync(new FixedBytesHandler(new byte[6000]), db =>
        {
            db.Downloads.Add(OriginDownload());
            db.EpicGameMappings.AddRange(
                new EpicGameMapping { AppId = ListedEpicAppId, Name = "Cyberpunk 2077", ImageUrl = listedUrl },
                new EpicGameMapping { AppId = "Fortnite", Name = "Fortnite", ImageUrl = unlistedUrl });
            db.GameImages.AddRange(
                new GameImage
                {
                    AppId = ListedEpicAppId, Service = "epicgames", ImageData = new byte[6000],
                    SourceUrl = listedUrl, FetchedAtUtc = DateTime.UtcNow.AddDays(-8)
                },
                new GameImage
                {
                    AppId = "Fortnite", Service = "epicgames", ImageData = new byte[6000],
                    SourceUrl = unlistedUrl, FetchedAtUtc = DateTime.UtcNow.AddDays(-8)
                });
        });

        Assert.Equal(
            GameImageFetchService.GetSteamHeaderImageUrl(ListedEpicSteamAppId),
            images.Single(image => image.AppId == ListedEpicAppId).SourceUrl);
        Assert.Equal(unlistedUrl, images.Single(image => image.AppId == "Fortnite").SourceUrl);
    }

    [Fact]
    public async Task AListedEpicGameWhoseSteamBannerFailsStoresItsOwnEpicArtAsync()
    {
        const string imageUrl = "https://cdn1.epicgames.com/offer/ginger.jpg";
        var epicUrl = EpicApiDirectClient.EnsureResizeParams(imageUrl);
        var epicBytes = Enumerable.Repeat((byte)0x45, 6000).ToArray();
        var (_, images) = await RunPassAsync(new UrlBytesHandler(new() { [epicUrl] = epicBytes }), db =>
        {
            db.Downloads.Add(OriginDownload());
            db.EpicGameMappings.Add(new EpicGameMapping
            {
                AppId = ListedEpicAppId, Name = "Cyberpunk 2077", ImageUrl = imageUrl
            });
        });

        var stored = Assert.Single(images);
        Assert.Equal(("epicgames", ListedEpicAppId), (stored.Service, stored.AppId));
        Assert.Equal(epicBytes, stored.ImageData);
        Assert.Equal(epicUrl, stored.SourceUrl);
    }

    [Fact]
    public async Task AListedXboxGameWhoseSteamBannerFailsStoresItsOwnXboxArtAsync()
    {
        const string imageUrl = "https://store-images.s-microsoft.com/image/halo-infinite";
        var xboxBytes = Enumerable.Repeat((byte)0x58, 6000).ToArray();
        var (_, images) = await RunPassAsync(new UrlBytesHandler(new() { [imageUrl] = xboxBytes }), db =>
        {
            db.Downloads.Add(XboxDownload("Halo Infinite", ListedXboxProductId));
            db.XboxGameMappings.Add(new XboxGameMapping
            {
                ProductId = ListedXboxProductId, Title = "Halo Infinite", ImageUrl = imageUrl
            });
        });

        var stored = Assert.Single(images);
        Assert.Equal(("xbox", ListedXboxProductId), (stored.Service, stored.AppId));
        Assert.Equal(xboxBytes, stored.ImageData);

        await using var context = EmbeddedBannerVersionTests.CreateContext();
        context.GameImages.Add(stored);
        await context.SaveChangesAsync();
        var served = Assert.IsType<FileContentResult>(
            await EmbeddedBannerVersionTests.CreateController(context)
                .GetKeyedHeaderImageAsync("xbox", ListedXboxProductId, null, CancellationToken.None));
        Assert.Equal(xboxBytes, served.FileContents);
    }

    [Fact]
    public async Task TwoXboxEditionsWithOneTitleEachStoreTheirOwnBannerAsync()
    {
        const string firstUrl = "https://store-images.s-microsoft.com/image/halo-first";
        const string secondUrl = "https://store-images.s-microsoft.com/image/halo-second";
        var firstBytes = Enumerable.Repeat((byte)0x31, 6000).ToArray();
        var secondBytes = Enumerable.Repeat((byte)0x32, 6000).ToArray();
        var (_, images) = await RunPassAsync(
            new UrlBytesHandler(new() { [firstUrl] = firstBytes, [secondUrl] = secondBytes }), db =>
            {
                db.Downloads.AddRange(XboxDownload("Halo", "9N1"), XboxDownload("Halo", "9N2"));
                db.XboxGameMappings.AddRange(
                    new XboxGameMapping { ProductId = "9N1", Title = "Halo", ImageUrl = firstUrl },
                    new XboxGameMapping { ProductId = "9N2", Title = "Halo", ImageUrl = secondUrl });
            });

        Assert.Equal(
            new[] { ("9N1", firstUrl), ("9N2", secondUrl) },
            images.Where(image => image.Service == "xbox")
                .OrderBy(image => image.AppId)
                .Select(image => (image.AppId, image.SourceUrl!)));
        Assert.Equal(firstBytes, images.Single(image => image.AppId == "9N1").ImageData);
        Assert.Equal(secondBytes, images.Single(image => image.AppId == "9N2").ImageData);
    }

    // Cyberpunk 2077's Epic app id and Halo Infinite's Store product id, both in steam_fallback_appids.json.
    private const string ListedEpicAppId = "Ginger";
    private const long ListedEpicSteamAppId = 1091500;
    private const string ListedXboxProductId = "9NP1P1WFS0LB";

    // Clears the totalDownloads==0 exit without handing the Steam, Epic or keyed phases a
    // candidate.
    private static Download OriginDownload() => new()
    {
        Service = "origin",
        ClientIp = "10.0.0.1",
        GameName = "Some Origin Game"
    };

    private static Download XboxDownload(string gameName, string productId) => new()
    {
        Service = "xbox",
        ClientIp = "10.0.0.1",
        GameName = gameName,
        XboxAppId = productId
    };

    /// <summary>Answers every request with the same payload, so a refresh always succeeds.</summary>
    private sealed class FixedBytesHandler : HttpMessageHandler
    {
        private readonly byte[] _payload;

        public FixedBytesHandler(byte[] payload)
        {
            _payload = payload;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_payload)
            });
    }

    /// <summary>Answers each listed URL with its bytes and every other URL, Steam's included, with 404.</summary>
    private sealed class UrlBytesHandler(Dictionary<string, byte[]> bytesByUrl) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(bytesByUrl.TryGetValue(request.RequestUri!.ToString(), out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
