using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A depot mapping writes game names onto download rows of any age, and it can fail or be canceled after
/// it saved them. The page refetches its dashboard when the mapping's end event arrives, so by then no
/// range may still hold a batch cached before the names changed.
/// </summary>
public sealed class DepotMappingDashboardExpiryTests
{
    [Fact]
    public async Task EveryDepotMappingEndingExpiresTheRangedDashboardBatchBeforeItsEventIsSentAsync()
    {
        Guid run = Guid.NewGuid();
        var endings = new (string Name, SignalRNotifications.DepotMappingComplete Ended)[]
        {
            ("a finished depot mapping", new(run, Success: true, OperationStatus.Completed, DownloadsUpdated: 3)),
            ("a canceled depot mapping", new(run, Success: false, OperationStatus.Canceled, Canceled: true)),
            ("a failed depot mapping", new(run, Success: false, OperationStatus.Failed))
        };

        var wrong = new List<string>();
        foreach (var (name, ended) in endings)
        {
            var contexts = new BlockingDbContexts(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"depot-mapping-ending-batch-{Guid.NewGuid():N}")
                .Options);
            using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 500 * 1024 * 1024 });
            DashboardBatchService batches = DashboardBatchCacheContractTests.BatchServiceWith(contexts, cache);
            if (await CacheDashboardRefreshTests.CacheRangedBatchAsync(contexts, cache, batches) is { } notProving)
            {
                wrong.Add($"{name}: {notProving}");
                continue;
            }

            // The dashboard's refetch, asked for as the event goes out. The event is sent twice, in full to account
            // holders and shortened to guests; one refetch answers the question, so the guests' send starts none.
            string? problem = "its event was never sent, so this case proves nothing";
            using var services = new ServiceCollection()
                .AddSingleton<IDashboardBatchService>(batches)
                .BuildServiceProvider();
            var notifications = new SignalRNotificationService(
                CacheDashboardRefreshTests.HubSending(async (target, _, _) =>
                {
                    if (target.Names.Contains(DownloadHub.GuestGroup))
                    {
                        return;
                    }

                    problem = await CacheDashboardRefreshTests.RangedRefetchProblemAsync(
                        contexts,
                        batches,
                        "as its event went out, a 24h dashboard was handed the batch cached before the mapping ended, "
                            + "so it kept showing the old game names");
                }),
                null!, null!, null!, null!, null!,
                NullLogger<SignalRNotificationService>.Instance,
                services);

            await notifications.NotifyAllAsync(SignalREvents.DepotMappingComplete, ended);

            if (problem is not null)
            {
                wrong.Add($"{name}: {problem}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }
}
