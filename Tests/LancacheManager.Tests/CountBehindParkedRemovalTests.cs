using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A removal parked behind another job keeps its place: a cache file count asked for later, for files
/// the removal will delete, never starts ahead of it, so the count's number is never taken before the
/// removal ran and the removal never ends up waiting behind the count.
/// </summary>
public sealed class CountBehindParkedRemovalTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ACountAskedWhileAServiceRemovalWaitsBehindADetection_DoesNotStartAheadOfTheRemovalAsync()
    {
        var (tracker, queue) = OperationWaitlistRequestKeyTests.CreateQueue();
        var started = new List<string>();
        tracker.RegisterOperation(OperationType.GameDetection, "Game Detection", new CancellationTokenSource());

        var removal = await queue.EnqueueAsync(
            OperationType.ServiceRemoval, ConflictScope.Service("steam"), "Service Removal (steam)",
            Start(tracker, started, "removal", OperationType.ServiceRemoval, "service", "steam"),
            CancellationToken.None, OperationRequestKey.Plain, target: "steam");
        Assert.Equal(OperationStartStatus.Queued, removal.Status);

        var count = await queue.EnqueueAsync(
            OperationType.CacheFileCount, ConflictScope.Service("steam"), "Cache File Count (steam)",
            Start(tracker, started, "count", OperationType.CacheFileCount, "service", "steam"),
            CancellationToken.None, OperationRequestKey.Plain, target: "steam");

        Assert.True(count.Status != OperationStartStatus.Started,
            "A Steam count asked while the Steam service removal waits behind a game detection started beside the " +
            "detection, so the removal, parked first, now waits behind the count");
        CancelWaiting(tracker);
    }

    [Theory]
    [InlineData("before the blocker ends")]
    [InlineData("after the blocker ends and before the parked removal is promoted")]
    [InlineData("after the parked removal is promoted")]
    public async Task ACountAskedAroundTheEndOfAParkedRemovalsBlocker_DoesNotStartAheadOfTheRemovalAsync(string askedWhen)
    {
        var (tracker, queue) = OperationWaitlistRequestKeyTests.CreateQueue();
        var started = new List<string>();
        var removalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = tracker.RegisterOperation(
            OperationType.ServiceRemoval, "Service Removal (steam)", new CancellationTokenSource(), Metrics("service", "steam"));

        var removal = await queue.EnqueueAsync(
            OperationType.GameRemoval, ConflictScope.SteamGame(570), "Game Removal (570)",
            Start(tracker, started, "removal", OperationType.GameRemoval, "steam", "570", removalStarted),
            CancellationToken.None, OperationRequestKey.Plain, target: "570");
        Assert.Equal(OperationStartStatus.Queued, removal.Status);

        Task<OperationStartResponse> AskCountAsync() => queue.EnqueueAsync(
            OperationType.CacheFileCount, ConflictScope.SteamGame(570), "Cache File Count (570)",
            Start(tracker, started, "count", OperationType.CacheFileCount, "steam", "570"),
            CancellationToken.None, OperationRequestKey.Plain, target: "570");

        OperationStartResponse count;
        if (askedWhen == "before the blocker ends")
        {
            count = await AskCountAsync();
            tracker.CompleteOperation(blocker, success: true);
            await removalStarted.Task.WaitAsync(Bound);
        }
        else if (askedWhen == "after the parked removal is promoted")
        {
            tracker.CompleteOperation(blocker, success: true);
            await removalStarted.Task.WaitAsync(Bound);
            count = await AskCountAsync();
        }
        else
        {
            // The test holds the queue's decision lock (OperationWaitlistService._gate, which every request and every
            // promotion pass waits on, first come first served), so the count's request is first in line when the
            // blocker ends and the promotion pass lines up behind it.
            var gate = (SemaphoreSlim)CacheScanGateHarness.GetField(queue, "_gate")!;
            await gate.WaitAsync(Bound);
            var asked = AskCountAsync();
            Assert.False(asked.IsCompleted, "The count's request did not wait on the held queue lock, so this case proves nothing");
            tracker.CompleteOperation(blocker, success: true);
            gate.Release();
            count = await asked.WaitAsync(Bound);
        }

        Assert.True(count.Status != OperationStartStatus.Started,
            $"A count asked {askedWhen} started ahead of the game removal parked before it (starts: " +
            $"{string.Join(", ", started)}), so its number is taken before the removal ran");
        CancelWaiting(tracker);
    }

    private static RemovalMetrics Metrics(string kind, string key) =>
        new() { EntityKind = kind, EntityKey = key, EntityName = key };

    private static Func<Task<Guid?>> Start(
        UnifiedOperationTracker tracker,
        List<string> started,
        string name,
        OperationType type,
        string kind,
        string key,
        TaskCompletionSource? reached = null) => () =>
    {
        lock (started)
        {
            started.Add(name);
        }

        var id = tracker.RegisterOperation(type, $"{name}: {key}", new CancellationTokenSource(), Metrics(kind, key));
        reached?.TrySetResult();
        return Task.FromResult<Guid?>(id);
    };

    internal static void CancelWaiting(UnifiedOperationTracker tracker)
    {
        foreach (var waiting in tracker.GetWaitingOperations().ToList())
            tracker.CancelOperation(waiting.Id);
    }
}
