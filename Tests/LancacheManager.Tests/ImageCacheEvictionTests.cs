using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class ImageCacheEvictionTests
{
    private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task EvictMemoryCache_DuringInFlightRead_NextReadHitsDatabaseAsync()
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"image-cache-eviction-{Guid.NewGuid():N}")
            .Options;

        await using (AppDbContext seedDb = new TestDbContextFactory(options).CreateDbContext())
        {
            seedDb.GameImages.Add(new GameImage
            {
                AppId = "570",
                Service = "steam",
                ImageData = new byte[6000],
                ContentType = "image/jpeg",
                SourceUrl = "https://example.com/570.jpg",
                FetchedAtUtc = DateTime.UtcNow
            });
            await seedDb.SaveChangesAsync(CancellationToken.None);
        }

        BlockingDbContexts contexts = new BlockingDbContexts(options);
        using MemoryCache memoryCache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 50 * 1024 * 1024 });
        ImageCacheService service = new ImageCacheService(contexts, NullLogger<ImageCacheService>.Instance, memoryCache);

        Task<(byte[] imageBytes, string contentType, DateTime storedAtUtc)?> firstRead =
            service.GetImageAsync("570", "steam", CancellationToken.None);

        // TaskCompletionSource.Task takes no token
        await contexts.FirstCreateStarted.Task.WaitAsync(WaitBound);
        service.EvictMemoryCache();
        contexts.ReleaseFirstCreate.TrySetResult(true);

        (byte[] imageBytes, string contentType, DateTime storedAtUtc)? first = await firstRead.WaitAsync(WaitBound);
        Assert.NotNull(first);

        (byte[] imageBytes, string contentType, DateTime storedAtUtc)? second =
            await service.GetImageAsync("570", "steam", CancellationToken.None).WaitAsync(WaitBound);
        Assert.NotNull(second);
        Assert.Equal(2, contexts.AsyncCreateCount);
    }
}
