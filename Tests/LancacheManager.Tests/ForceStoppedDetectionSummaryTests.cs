using System.Collections.Concurrent;
using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using DetectionPage = LancacheManager.Core.Services.GameCacheDetectionService.DetectionOperationResponse;
using DetectionRun = LancacheManager.Tests.GameDetectionVisibilityRaceTests.DetectionRun;

namespace LancacheManager.Tests;

/// <summary>
/// A force-stopped quick scan completes its tracker operation before its cancellation path refreshes
/// the disk summary after naming stored depots. Reading detection in that window caches the old
/// summary totals, so the refresh must clear the detection cache afterwards.
/// </summary>
public sealed class ForceStoppedDetectionSummaryTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ForceStoppedQuickScan_RefreshesAndClearsCachedDiskSummaryAsync()
    {
        await using DetectionRun run = await DetectionRun.CreateAsync();
        await using (AppDbContext seed = run.CreateContext())
        {
            foreach (long depotId in new long[] { 9101, 9102 })
            {
                seed.CachedGameDetections.Add(new CachedGameDetection
                {
                    SteamAppId = depotId,
                    GameName = $"Unknown Game (Depot {depotId})",
                    IsUnresolvedDepot = true,
                    Service = "steam",
                    CacheFilesFound = 1,
                    TotalSizeBytes = 100
                });
                seed.SteamDepotMappings.Add(new SteamDepotMapping
                {
                    DepotId = depotId,
                    AppId = 4100,
                    AppName = "Portal",
                    IsOwner = true
                });
            }
            await seed.SaveChangesAsync();
        }
        await new GameCacheDetectionDataService(run.Database.Factory, NullLogger<GameCacheDetectionDataService>.Instance)
            .RefreshDiskSummaryAsync();

        OperationCancellationService cancellation = new(
            run.Repairs.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            run.Repairs.Owner,
            NullLogger<OperationCancellationService>.Instance);

        ConcurrentQueue<(string EventName, object? Value)> sent = new();
        TaskCompletionSource<SignalRNotifications.GameDetectionComplete> completedEvent =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool intercepted = false;
        bool forceKilled = false;
        OperationStatus? statusAfterForceKill = null;
        int? activeGamesDuringWindow = null;

        run.Notifications.OnSend = async (eventName, value) =>
        {
            sent.Enqueue((eventName, value));
            if (eventName == SignalREvents.GameDetectionComplete
                && value is SignalRNotifications.GameDetectionComplete complete)
            {
                completedEvent.TrySetResult(complete);
                return;
            }

            if (intercepted
                || value?.GetType().GetProperty("StageKey")?.GetValue(value) is not string stage
                || stage != "signalr.gameDetect.rescanningWithMappings"
                || value.GetType().GetProperty("OperationId")?.GetValue(value) is not Guid operationId)
            {
                return;
            }

            intercepted = true;
            forceKilled = await cancellation.ForceKillAsync(operationId).WaitAsync(Bound);
            statusAfterForceKill = run.Repairs.Tracker.GetOperation(operationId)?.Status;
            await completedEvent.Task.WaitAsync(Bound);

            // The force stop emitted completion and cleared the cache before the worker reached its
            // cancellation summary refresh, so this read caches the pre-refresh summary totals.
            DetectionPage duringWindow = Assert.IsType<DetectionPage>(
                await run.Detection.GetCachedDetectionAsync().WaitAsync(Bound));
            activeGamesDuringWindow = duringWindow.DiskSummary?.ActiveGameCount;
        };

        Guid id = (await run.Detection.StartDetectionAsync(
            new RunNotice(NotificationMode.All, RunTrigger.Manual),
            incremental: true))!.Value;

        (Guid OperationId, Task Worker)? detectionTask = ((Guid, Task)?)typeof(GameCacheDetectionService)
            .GetField("_currentDetectionTask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(run.Detection);
        Assert.NotNull(detectionTask);
        Assert.Equal(id, detectionTask.Value.OperationId);
        await detectionTask.Value.Worker.WaitAsync(Bound);

        Assert.True(intercepted);
        Assert.True(forceKilled);
        Assert.Equal(OperationStatus.Canceled, statusAfterForceKill);
        SignalRNotifications.GameDetectionComplete complete = await completedEvent.Task.WaitAsync(Bound);
        Assert.Equal(id, complete.OperationId);
        Assert.True(complete.Canceled);
        Assert.Equal(2, activeGamesDuringWindow);

        List<(string EventName, object? Value)> sentList = sent.ToList();
        int completeIndex = sentList.FindIndex(entry => entry.EventName == SignalREvents.GameDetectionComplete);
        (string EventName, object? Value) refresh = Assert.Single(sentList, entry => entry.EventName == SignalREvents.DownloadsRefresh);
        Assert.IsType<SignalRNotifications.HistoryRefresh>(refresh.Value);
        int refreshIndex = sentList.FindIndex(entry => entry.EventName == SignalREvents.DownloadsRefresh);
        Assert.True(refreshIndex > completeIndex, "DownloadsRefresh must follow GameDetectionComplete.");

        ulong refreshedBytes;
        await using (AppDbContext context = run.CreateContext())
        {
            Assert.Equal(4100, Assert.Single(await context.CachedGameDetections.ToListAsync()).SteamAppId);
            CachedDetectionSummary summary = await context.CachedDetectionSummaries.SingleAsync();
            Assert.Equal(1, summary.GamesOnDiskCount);
            refreshedBytes = summary.GamesOnDiskBytes;
        }

        DetectionPage afterWorker = Assert.IsType<DetectionPage>(
            await run.Detection.GetCachedDetectionAsync().WaitAsync(Bound));
        Assert.Equal(1, afterWorker.DiskSummary?.ActiveGameCount);
        Assert.Equal(refreshedBytes, afterWorker.DiskSummary?.GameBytes);
    }

    [Fact]
    public async Task NormallyCanceledQuickScan_RefreshesSummaryWithoutSendingDownloadsRefreshAsync()
    {
        await using DetectionRun run = await DetectionRun.CreateAsync();
        await using (AppDbContext seed = run.CreateContext())
        {
            foreach (long depotId in new long[] { 9101, 9102 })
            {
                seed.CachedGameDetections.Add(new CachedGameDetection
                {
                    SteamAppId = depotId,
                    GameName = $"Unknown Game (Depot {depotId})",
                    IsUnresolvedDepot = true,
                    Service = "steam",
                    CacheFilesFound = 1,
                    TotalSizeBytes = 100
                });
                seed.SteamDepotMappings.Add(new SteamDepotMapping
                {
                    DepotId = depotId,
                    AppId = 4100,
                    AppName = "Portal",
                    IsOwner = true
                });
            }
            await seed.SaveChangesAsync();
        }
        await new GameCacheDetectionDataService(run.Database.Factory, NullLogger<GameCacheDetectionDataService>.Instance)
            .RefreshDiskSummaryAsync();

        ConcurrentQueue<(string EventName, object? Value)> sent = new();
        TaskCompletionSource<SignalRNotifications.GameDetectionComplete> completedEvent =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool canceled = false;

        run.Notifications.OnSend = (eventName, value) =>
        {
            sent.Enqueue((eventName, value));
            if (eventName == SignalREvents.GameDetectionComplete
                && value is SignalRNotifications.GameDetectionComplete complete)
            {
                completedEvent.TrySetResult(complete);
                return Task.CompletedTask;
            }

            if (!canceled
                && value?.GetType().GetProperty("StageKey")?.GetValue(value) is string stage
                && stage == "signalr.gameDetect.rescanningWithMappings"
                && value.GetType().GetProperty("OperationId")?.GetValue(value) is Guid operationId)
            {
                canceled = true;
                run.Repairs.Tracker.CancelOperation(operationId);
            }

            return Task.CompletedTask;
        };

        Guid id = (await run.Detection.StartDetectionAsync(
            new RunNotice(NotificationMode.All, RunTrigger.Manual),
            incremental: true))!.Value;

        (Guid OperationId, Task Worker)? detectionTask = ((Guid, Task)?)typeof(GameCacheDetectionService)
            .GetField("_currentDetectionTask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(run.Detection);
        Assert.NotNull(detectionTask);
        Assert.Equal(id, detectionTask.Value.OperationId);
        await detectionTask.Value.Worker.WaitAsync(Bound);

        SignalRNotifications.GameDetectionComplete complete = await completedEvent.Task.WaitAsync(Bound);
        Assert.True(canceled);
        Assert.True(complete.Canceled);
        Assert.DoesNotContain(sent, entry => entry.EventName == SignalREvents.DownloadsRefresh);

        await using (AppDbContext context = run.CreateContext())
        {
            Assert.Equal(4100, Assert.Single(await context.CachedGameDetections.ToListAsync()).SteamAppId);
            Assert.Equal(1, (await context.CachedDetectionSummaries.SingleAsync()).GamesOnDiskCount);
        }
    }
}
