using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A client group write changes how the client rows of every dashboard range are built. The page refetches its
/// dashboard as soon as the write is answered, so by then no range may still hold a batch cached before the write,
/// even while an earlier group write's push is still held by a window that stopped reading.
/// </summary>
public sealed class ClientGroupWriteDashboardExpiryTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task EveryGroupWriteLeavesNoRangedDashboardBatchCachedBeforeItOnceAnsweredAsync()
    {
        var writes = new (string Name, Func<ClientGroupsController, long, Task<IActionResult>> Run)[]
        {
            ("a create", (controller, _) => controller.CreateAsync(new CreateClientGroupRequest
            {
                Nickname = "Workshop",
                InitialIps = ["10.0.0.3"]
            })),
            ("a nickname edit", (controller, groupId) => controller.UpdateAsync(groupId, new UpdateClientGroupRequest
            {
                Nickname = "Workshop",
                SeparateMemberRows = false
            })),
            ("a delete", (controller, groupId) => controller.DeleteAsync(groupId)),
            ("a member save", (controller, groupId) => controller.SetMembersAsync(groupId, new SetMembersRequest
            {
                ClientIps = ["10.0.0.3"]
            }))
        };
        Assert.NotEmpty(writes);

        var wrong = new List<string>();
        foreach (var (name, run) in writes)
        {
            foreach (var earlierPushHeld in new[] { true, false })
            {
                if (await StaleBatchProblemAsync(run, earlierPushHeld) is { } problem)
                {
                    var order = earlierPushHeld
                        ? "while an earlier group write's push was held"
                        : "with no earlier group push waiting";
                    wrong.Add($"{name} {order}: {problem}");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    // Returns what was wrong, or null. The earlier write goes through its own notifier, whose hub holds the send the
    // way a window that stopped reading does; the write under test goes through a second notifier on the dashboard
    // whose 24h batch is cached, so only that write can expire it.
    private static async Task<string?> StaleBatchProblemAsync(
        Func<ClientGroupsController, long, Task<IActionResult>> write,
        bool earlierPushHeld)
    {
        await using var database = await TestDatabase.CreateAsync();
        long earlierGroupId;
        long groupId;
        await using (var seed = new AppDbContext(database.Options))
        {
            var earlierGroup = new ClientGroup { Nickname = "Lab", UpdatedAtUtc = DateTime.UtcNow };
            var group = new ClientGroup { Nickname = "Studio", UpdatedAtUtc = DateTime.UtcNow };
            seed.ClientGroups.AddRange(earlierGroup, group);
            await seed.SaveChangesAsync();
            earlierGroupId = earlierGroup.Id;
            groupId = group.Id;
        }

        var stalledWindow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var earlierPushSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pushSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var earlierApp = new ServiceCollection()
            .AddSingleton(DispatchProxy.Create<IDashboardBatchService, NullReturningProxy>())
            .BuildServiceProvider();
        var earlierNotifier = new SignalRNotificationService(
            CacheDashboardRefreshTests.HubSending(() =>
            {
                earlierPushSent.TrySetResult();
                return stalledWindow.Task;
            }),
            null!, null!, null!, null!, null!,
            NullLogger<SignalRNotificationService>.Instance,
            earlierApp);

        var contexts = new BlockingDbContexts(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"group-write-expiry-{Guid.NewGuid():N}")
            .Options);
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 500 * 1024 * 1024 });
        var batches = DashboardBatchCacheContractTests.BatchServiceWith(contexts, cache);
        await using var app = new ServiceCollection().AddSingleton<IDashboardBatchService>(batches).BuildServiceProvider();
        var notifier = new SignalRNotificationService(
            CacheDashboardRefreshTests.HubSending(() =>
            {
                pushSent.TrySetResult();
                return Task.CompletedTask;
            }),
            null!, null!, null!, null!, null!,
            NullLogger<SignalRNotificationService>.Instance,
            app);

        await using var earlierContext = new AppDbContext(database.Options);
        await using var context = new AppDbContext(database.Options);
        try
        {
            if (earlierPushHeld)
            {
                var earlier = await ClientGroupWriteBesideAStalledPushTests
                    .Controller(earlierContext, earlierNotifier)
                    .SetMembersAsync(earlierGroupId, new SetMembersRequest { ClientIps = ["10.0.0.1"] })
                    .WaitAsync(Bound);
                if (!Succeeded(earlier))
                {
                    return $"the earlier member save was answered {Status(earlier)}, so this order proves nothing";
                }

                // A write may answer before its push leaves, so the wait is on the push alone.
                await Record.ExceptionAsync(() => earlierPushSent.Task.WaitAsync(Bound));
                if (!earlierPushSent.Task.IsCompleted)
                {
                    return "the earlier member save sent no push, so nothing was held";
                }
            }

            if (await CacheDashboardRefreshTests.CacheRangedBatchAsync(contexts, cache, batches) is { } notProving)
            {
                return notProving;
            }

            var answer = await write(ClientGroupWriteBesideAStalledPushTests.Controller(context, notifier, batches), groupId)
                .WaitAsync(Bound);
            if (!Succeeded(answer))
            {
                return $"the write was answered {Status(answer)}, so this case proves nothing";
            }

            // The page's refetch, sent on the answer.
            return await CacheDashboardRefreshTests.RangedRefetchProblemAsync(
                contexts,
                batches,
                "the 24h dashboard request sent on the write's answer was handed the batch cached before the write, "
                    + "so it kept showing the client rows as they were before it");
        }
        finally
        {
            stalledWindow.TrySetResult();
            // The write's own push waits behind the earlier one; it leaves before the dashboard it expires is disposed.
            await Record.ExceptionAsync(() => pushSent.Task.WaitAsync(Bound));
        }
    }

    internal static bool Succeeded(IActionResult answer)
        => answer is not IStatusCodeActionResult { StatusCode: >= 400 };

    private static string Status(IActionResult answer) => answer.GetType().Name;
}
