using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A database reset of prefill cache tables that is canceled or fails before commit restores the
/// unwritten records it dropped from memory, without overwriting a newer run's record.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class DatabaseResetKeepsUnwrittenRecordsTests
{
    [Theory]
    [InlineData("PrefillCachedApps", true, false)]
    [InlineData("PrefillCachedApps", false, false)]
    [InlineData("PrefillCachedDepots", true, false)]
    [InlineData("PrefillCachedDepots", false, false)]
    [InlineData("PrefillCachedApps", true, true)]
    public async Task AnUncommittedResetRestoresDroppedUnwrittenRecordsAsync(
        string table, bool cancelBeforeCommit, bool newerRecordKeptDuringReset)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        using var resetCancel = new CancellationTokenSource();
        var fault = cancelBeforeCommit
            ? null
            : new ResetCommitFault(transactionNumber: 2, after: false);
        PrefillCacheService records = DepotOwnerLockTests.NewService(database.Options);

        DateTime runStarted = DateTime.UtcNow.AddMinutes(-5);
        var droppedSteam = new PrefillCacheService.UnwrittenRecord(
            PrefillPlatform.Steam, "10", "First", 100, null, null,
            [DepotOwnerLockTests.Depot(1001)], runStarted, runStarted.AddMinutes(1), null);
        PrefillCacheService.UnwrittenRecord newerSteam = droppedSteam with
        {
            AppName = "First Newer",
            TotalBytes = 250,
            RunStartedAtUtc = runStarted.AddMinutes(2),
            CachedAtUtc = runStarted.AddMinutes(3)
        };
        PrefillCacheService.UnwrittenRecord epic = droppedSteam with
        {
            Platform = PrefillPlatform.Epic,
            AppId = "epic-1",
            AppName = "Epic",
            Depots = null
        };

        records.KeepUnwritten(droppedSteam);
        records.KeepUnwritten(epic);

        await using ServiceProvider app = new ServiceCollection()
            .AddSingleton(records)
            .AddSingleton(new ConnectionTrackingService(Microsoft.Extensions.Logging.Abstractions.NullLogger<ConnectionTrackingService>.Instance))
            .BuildServiceProvider();
        await using var serviceContext = new AppDbContext(database.Options);
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        (DatabaseService service, UnifiedOperationTracker tracker, Guid operationId) =
            DatabaseResetSessionsClearedTests.NewReset(database, serviceContext, app, notifications, fault);

        if (cancelBeforeCommit || newerRecordKeptDuringReset)
        {
            var sent = (RecordingNotificationProxy)(object)notifications;
            sent.OnInvoked = (_, args) =>
            {
                if (args.Length > 1
                    && args[1] is DatabaseResetProgress { StageKey: "signalr.dbReset.clearedTable" } progress
                    && progress.Context.TryGetValue("tableName", out object? tableName)
                    && Equals(tableName, table))
                {
                    if (newerRecordKeptDuringReset)
                    {
                        records.KeepUnwritten(newerSteam);
                    }
                    if (cancelBeforeCommit)
                    {
                        resetCancel.Cancel();
                    }
                }
            };
        }

        await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, [table], resetCancel.Token);

        Assert.Equal(
            cancelBeforeCommit ? OperationStatus.Canceled : OperationStatus.Failed,
            tracker.GetOperation(operationId)!.Status);

        var writtenSteam = new List<PrefillCacheService.UnwrittenRecord>();
        bool wroteSteam = await records.WriteKeptRecordsAsync(PrefillPlatform.Steam, () => null, record =>
        {
            writtenSteam.Add(record);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.True(wroteSteam);
        Assert.Equal([newerRecordKeptDuringReset ? newerSteam : droppedSteam], writtenSteam);

        var writtenEpic = new List<PrefillCacheService.UnwrittenRecord>();
        bool wroteEpic = await records.WriteKeptRecordsAsync(PrefillPlatform.Epic, () => null, record =>
        {
            writtenEpic.Add(record);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.True(wroteEpic);
        Assert.Equal([epic], writtenEpic);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClearDuringCanceledResetDoesNotBringBackClearedGameAsync(bool everyGame)
    {
        TimeSpan bound = TimeSpan.FromSeconds(10);
        await using TestDatabase database = await TestDatabase.CreateAsync();
        DateTime runStarted = DateTime.UtcNow.AddMinutes(-5);
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.PrefillCachedApps.AddRange(
                new PrefillCachedApp
                {
                    Platform = PrefillPlatform.Steam,
                    AppId = "10",
                    AppName = "First",
                    TotalBytes = 100,
                    CacheRevision = PrefillCacheService.SteamCacheReceipt,
                    CachedAtUtc = runStarted.AddMinutes(1)
                },
                new PrefillCachedApp
                {
                    Platform = PrefillPlatform.Epic,
                    AppId = "epic-1",
                    AppName = "Epic",
                    TotalBytes = 100,
                    CachedAtUtc = runStarted.AddMinutes(1)
                });
            await seed.SaveChangesAsync();
        }

        var clearReachedDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new CleanupCommandGate
        {
            NonQueryStarting = (command, _) =>
            {
                if (command.CommandText.Contains("DELETE", StringComparison.OrdinalIgnoreCase)
                    && command.CommandText.Contains("\"PrefillCachedApps\"", StringComparison.Ordinal))
                {
                    clearReachedDelete.TrySetResult();
                }
                return Task.CompletedTask;
            }
        };
        PrefillCacheService records = DepotOwnerLockTests.NewService(DepotOwnerLockTests.RetryOptions(database, gate));

        var droppedSteam = new PrefillCacheService.UnwrittenRecord(
            PrefillPlatform.Steam, "10", "First", 100, null, null,
            [DepotOwnerLockTests.Depot(1001)], runStarted, runStarted.AddMinutes(1), null);
        PrefillCacheService.UnwrittenRecord epic = droppedSteam with
        {
            Platform = PrefillPlatform.Epic,
            AppId = "epic-1",
            AppName = "Epic",
            Depots = null
        };

        records.KeepUnwritten(droppedSteam);
        records.KeepUnwritten(epic);

        using var resetCancel = new CancellationTokenSource();
        var clearedTableReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using ServiceProvider app = new ServiceCollection()
            .AddSingleton(records)
            .AddSingleton(new ConnectionTrackingService(Microsoft.Extensions.Logging.Abstractions.NullLogger<ConnectionTrackingService>.Instance))
            .BuildServiceProvider();
        await using var serviceContext = new AppDbContext(database.Options);
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var sent = (RecordingNotificationProxy)(object)notifications;
        sent.OnInvoked = (_, args) =>
        {
            if (args.Length > 1
                && args[1] is DatabaseResetProgress { StageKey: "signalr.dbReset.clearedTable" } progress
                && progress.Context.TryGetValue("tableName", out object? tableName)
                && Equals(tableName, "PrefillCachedApps"))
            {
                clearedTableReached.TrySetResult();
                Assert.True(releaseReset.Task.Wait(bound));
            }
        };

        (DatabaseService service, UnifiedOperationTracker tracker, Guid operationId) =
            DatabaseResetSessionsClearedTests.NewReset(database, serviceContext, app, notifications);

        Task resetTask = DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, ["PrefillCachedApps"], resetCancel.Token);
        await clearedTableReached.Task.WaitAsync(bound);

        Task<(int RemovedApps, int RemovedDepots)> clearTask = everyGame
            ? records.ClearAllCacheAsync(PrefillPlatform.Steam)
            : records.ClearAppCacheAsync(PrefillPlatform.Steam, "10");
        await clearReachedDelete.Task.WaitAsync(bound);

        await resetCancel.CancelAsync();
        releaseReset.TrySetResult();
        await resetTask.WaitAsync(bound);
        (int removedApps, int removedDepots) = await clearTask.WaitAsync(bound);

        Assert.Equal(OperationStatus.Canceled, tracker.GetOperation(operationId)!.Status);
        Assert.Equal((1, 0), (removedApps, removedDepots));

        var writtenSteam = new List<PrefillCacheService.UnwrittenRecord>();
        bool wroteSteam = await records.WriteKeptRecordsAsync(PrefillPlatform.Steam, () => null, record =>
        {
            writtenSteam.Add(record);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.False(wroteSteam);
        Assert.Empty(writtenSteam);

        var writtenEpic = new List<PrefillCacheService.UnwrittenRecord>();
        bool wroteEpic = await records.WriteKeptRecordsAsync(PrefillPlatform.Epic, () => null, record =>
        {
            writtenEpic.Add(record);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.True(wroteEpic);
        Assert.Equal([epic], writtenEpic);
    }
}
