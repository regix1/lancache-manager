using System.Data.Common;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class GameCacheDetectionDataServiceCancelTests
{
    [Fact]
    public async Task LoadDetectionAsync_CancelsSteamImageUrlQueryAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.CachedGameDetections.Add(new CachedGameDetection
            {
                SteamAppId = 730,
                Service = "steam",
                GameName = "Counter-Strike 2",
                CacheFilesFound = 1,
                TotalSizeBytes = 1024,
                IsEvicted = false,
                LastDetectedUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow
            });
            seed.CachedDetectionSummaries.Add(new CachedDetectionSummary
            {
                Id = CachedDetectionSummary.SingletonId,
                GamesOnDiskBytes = 1024,
                GamesOnDiskCount = 1,
                IdentifiedCacheBytes = 1024,
                ComputedAtUtc = DateTime.UtcNow
            });
            seed.Downloads.Add(new Download
            {
                Service = "steam",
                ClientIp = "10.0.0.1",
                StartTimeUtc = DateTime.UtcNow,
                EndTimeUtc = DateTime.UtcNow,
                CacheHitBytes = 1024,
                CacheMissBytes = 0,
                IsActive = false,
                IsEvicted = false,
                SteamAppId = 730,
                GameName = "Counter-Strike 2",
                GameImageUrl = "https://cdn.example/730.jpg",
                Datasource = "default"
            });
            await seed.SaveChangesAsync();
        }

        bool imageUrlQueryReached = false;
        bool imageUrlQueryFinished = false;
        using var cancellation = new CancellationTokenSource();
        var gate = new CleanupCommandGate
        {
            ReaderStarting = (DbCommand command, CancellationToken _) =>
            {
                if (command.CommandText.Contains("GameImageUrl", StringComparison.Ordinal))
                {
                    imageUrlQueryReached = true;
                    cancellation.Cancel();
                }

                return Task.CompletedTask;
            },
            ReaderFinished = (DbCommand command, CancellationToken _) =>
            {
                if (command.CommandText.Contains("GameImageUrl", StringComparison.Ordinal))
                {
                    imageUrlQueryFinished = true;
                }

                return Task.CompletedTask;
            }
        };

        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(database.ConnectionString)
            .AddInterceptors(gate)
            .Options;

        var service = new GameCacheDetectionDataService(
            new TestDbContextFactory(options),
            NullLogger<GameCacheDetectionDataService>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.LoadDetectionAsync(cancellation.Token));

        Assert.True(imageUrlQueryReached);
        Assert.False(imageUrlQueryFinished);
    }
}
