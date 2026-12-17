using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The banner schedule's missing-art fetch stops when its caller cancels. The test cancels only while
/// the run waits inside the call that takes the token, because every earlier await in the member
/// already stops on it.
/// </summary>
public sealed class GameImageFetchServiceCancelTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task StartFetchForMissingArtAsync_StopsTheQueuedStartWhenTheCallerCancelsAsync()
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"missing_art_cancel_{Guid.NewGuid():N}")
            .Options;
        await using (AppDbContext seed = new(options))
        {
            DateTime now = DateTime.UtcNow;
            seed.Downloads.Add(new Download
            {
                Service = "steam",
                ClientIp = "10.0.0.1",
                StartTimeUtc = now.AddMinutes(-2),
                EndTimeUtc = now.AddMinutes(-1),
                SteamAppId = 730,
                GameName = "Counter-Strike 2"
            });
            await seed.SaveChangesAsync();
        }

        TaskCompletionSource startWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<OperationConflictResponse?> StartUnlessBusyAsync(object?[] args)
        {
            startWaiting.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, args.OfType<CancellationToken>().Single());
            return null;
        }

        IOperationWaitlist queue = CacheScanGateHarness.CreateProxy<IOperationWaitlist>((method, args) =>
            method.Name == nameof(IOperationWaitlist.StartUnlessBusyAsync)
                ? StartUnlessBusyAsync(args!)
                : throw new InvalidOperationException($"Unexpected queue call {method.Name}."));
        using ServiceProvider services = new ServiceCollection()
            .AddScoped(_ => new AppDbContext(options))
            .AddSingleton(queue)
            .BuildServiceProvider();
        using GameImageFetchService images = new(
            services,
            NullLogger<GameImageFetchService>.Instance,
            new ConfigurationBuilder().Build(),
            DispatchProxy.Create<IStateService, NullReturningProxy>(),
            notifications: null!,
            imageCacheService: null!,
            operationTracker: null!);

        using CancellationTokenSource caller = new();
        Task fetch = images.StartFetchForMissingArtAsync(gameNamesChanged: true, caller.Token);
        await startWaiting.Task.WaitAsync(Timeout);
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch.WaitAsync(Timeout));
    }
}
