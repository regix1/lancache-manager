using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The startup recovery of evicted games reads the Downloads history, then saves the detection rows it found
/// missing. A named-game removal that deletes the game's history and its detection row while that save is
/// still to come must not have its game come back as an evicted row.
/// </summary>
[Collection(nameof(DetectionRowLockCollection))]
public sealed class NamedRemovalBesideEvictedRecoveryTests
{
    [Fact]
    public async Task ANamedGameRemovedWhileRecoveryIsSavingDoesNotComeBackAsync()
    {
        var hold = new HoldFirstDetectionInsert();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"named_removal_recovery_{Guid.NewGuid():N}")
            .AddInterceptors(hold)
            .Options;
        await using (var seed = new AppDbContext(options))
        {
            seed.Downloads.Add(new Download
            {
                Service = "riot",
                ClientIp = "10.0.0.8",
                StartTimeUtc = DateTime.UtcNow.AddHours(-1),
                EndTimeUtc = DateTime.UtcNow.AddHours(-1),
                CacheHitBytes = 1024,
                GameName = "Valorant",
                RiotAppId = "valorant",
                IsEvicted = true
            });
            await seed.SaveChangesAsync();
        }

        var detection = new GameCacheDetectionDataService(
            new TestDbContextFactory(options),
            NullLogger<GameCacheDetectionDataService>.Instance);

        var recovery = detection.RecoverEvictedGamesAsync();
        await hold.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        Task removal;
        try
        {
            // The removal deletes the game's history, then its detection row, while recovery's save is held.
            await using (var cleanup = new AppDbContext(options))
            {
                cleanup.Downloads.RemoveRange(cleanup.Downloads);
                await cleanup.SaveChangesAsync();
            }
            removal = detection.RemoveNamedGameFromCacheAsync("riot", "valorant");
            await Task.WhenAny(removal, Task.Delay(TimeSpan.FromMilliseconds(500)));
        }
        finally
        {
            hold.Release();
        }

        await recovery.WaitAsync(TimeSpan.FromSeconds(10));
        await removal.WaitAsync(TimeSpan.FromSeconds(10));

        await using var check = new AppDbContext(options);
        Assert.False(await check.CachedGameDetections.AnyAsync(row => row.RiotAppId == "valorant"),
            "a Riot game removed while the startup recovery was saving came back as an evicted game");
    }

    /// <summary>Holds the first save that adds a detection row until <see cref="Release"/>.</summary>
    private sealed class HoldFirstDetectionInsert : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _held;

        public Task Reached => _reached.Task;

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saving,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var addsDetection = saving.Context!.ChangeTracker.Entries<CachedGameDetection>()
                .Any(entry => entry.State == EntityState.Added);
            if (addsDetection && Interlocked.Exchange(ref _held, 1) == 0)
            {
                _reached.TrySetResult();
                await _released.Task;
            }

            return result;
        }
    }
}
