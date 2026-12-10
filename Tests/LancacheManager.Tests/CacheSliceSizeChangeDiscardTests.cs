using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// A new slice size changes which cache files every count and removal reaches, so saving one drops
/// the count answers and key index files measured with the old size.
/// </summary>
public sealed class CacheSliceSizeChangeDiscardTests
{
    [Fact]
    public async Task SavingANewSliceSize_DiscardsKeptCountAnswersAndKeyIndexFilesAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: true);
        harness.ConfigureCountAndRemovalStandIn();

        // A logged row sends the service count down the logged-URL branch.
        await using (var db = await harness.Contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Service = "riot",
                Url = "/channels/public/riot.bundle",
                ClientIp = "10.0.0.10",
                Timestamp = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var countId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: riot",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "service", EntityKey = "riot", EntityName = "riot" },
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "riot");
        Assert.True(harness.Service.TryKeepCountInBackground(countId, countId, "service", "riot"));
        await harness.Service.CountServiceCacheFilesAsync("riot", countId, (_, _) => Task.CompletedTask, CancellationToken.None);
        harness.Tracker.CompleteOperation(countId, success: true);

        Assert.Equal(countId, await harness.Service.FindBackgroundCountAsync("service", "riot"));
        var indexFile = Path.Combine(harness.Paths.GetOperationsDirectory(), "cache-key-index-0123456789ABCDEF.txt");
        await File.WriteAllTextAsync(indexFile, "v1\nend\n");

        var controller = new SystemController(
            (LancacheManager.Infrastructure.Services.StateService)harness.StateService,
            new ConfigurationBuilder().Build(),
            NullLogger<SystemController>.Instance,
            pathResolver: harness.Paths,
            cacheClearingService: null!,
            steamKit2Service: null!,
            datasourceService: null!,
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>(),
            userPreferencesService: null!,
            capabilityService: null!,
            nginxLogRotationService: null!,
            cacheManagementService: harness.Service,
            dbContextFactory: null!,
            claimWindow: null!);

        var response = await controller.SetCacheSliceSizeAsync(new CacheSliceSizeRequest { SliceSizeBytes = 8_388_608 });

        Assert.IsType<NoContentResult>(response);
        Assert.Equal(8_388_608, harness.StateService.GetCacheSliceSizeBytes());
        Assert.Null(await harness.Service.FindBackgroundCountAsync("service", "riot"));
        Assert.False(File.Exists(indexFile));
    }

    [Fact]
    public async Task OverlappingOppositeSaves_DoNotSkipDiscardingKeptCountsAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: true);
        var stateRoot = Path.Combine(Path.GetTempPath(), "lm-state-atomic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateRoot);
        try
        {
            var blockingState = new BlockingWriteStateService(stateRoot);
            blockingState.SetCacheRemovalMode(CacheRemovalMode.Thorough);
            blockingState.SetCacheSliceSizeBytes(null);

            var controller = new SystemController(
                blockingState,
                new ConfigurationBuilder().Build(),
                NullLogger<SystemController>.Instance,
                pathResolver: harness.Paths,
                cacheClearingService: null!,
                steamKit2Service: null!,
                datasourceService: null!,
                DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>(),
                userPreferencesService: null!,
                capabilityService: null!,
                nginxLogRotationService: null!,
                cacheManagementService: harness.Service,
                dbContextFactory: null!,
                claimWindow: null!);

            // Mode: save A changes Thorough -> Fast and holds inside WriteState while save B queues behind it.
            // Hold save B in its own WriteState after save A finishes, register a kept count, then release B
            // so only save B's discard can clear it.
            var modeHoldA = blockingState.ArmNextWriteHold();
            var saveModeA = Task.Run(() => controller.SetCacheRemovalModeAsync(new CacheRemovalModeRequest { Mode = CacheRemovalMode.Fast }));
            await modeHoldA.EnteredWrite.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var modeHoldB = blockingState.ArmNextWriteHold();
            var saveModeB = Task.Run(() => controller.SetCacheRemovalModeAsync(new CacheRemovalModeRequest { Mode = CacheRemovalMode.Thorough }));
            modeHoldA.ReleaseWrite.SetResult();
            await saveModeA.WaitAsync(TimeSpan.FromSeconds(10));

            await modeHoldB.EnteredWrite.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var modeCountId = RegisterFinishedBackgroundCount(harness, "service", "riot");
            modeHoldB.ReleaseWrite.SetResult();
            await saveModeB.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(CacheRemovalMode.Thorough, blockingState.GetCacheRemovalMode());
            Assert.Null(await harness.Service.FindBackgroundCountAsync("service", "riot"));

            // Slice size: same sequence for null -> 8 MiB -> null.
            var sliceHoldA = blockingState.ArmNextWriteHold();
            var saveSliceA = Task.Run(() => controller.SetCacheSliceSizeAsync(new CacheSliceSizeRequest { SliceSizeBytes = 8_388_608 }));
            await sliceHoldA.EnteredWrite.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var sliceHoldB = blockingState.ArmNextWriteHold();
            var saveSliceB = Task.Run(() => controller.SetCacheSliceSizeAsync(new CacheSliceSizeRequest { SliceSizeBytes = null }));
            sliceHoldA.ReleaseWrite.SetResult();
            await saveSliceA.WaitAsync(TimeSpan.FromSeconds(10));

            await sliceHoldB.EnteredWrite.Task.WaitAsync(TimeSpan.FromSeconds(10));
            _ = RegisterFinishedBackgroundCount(harness, "service", "steam");
            sliceHoldB.ReleaseWrite.SetResult();
            await saveSliceB.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Null(blockingState.GetCacheSliceSizeBytes());
            Assert.Null(await harness.Service.FindBackgroundCountAsync("service", "steam"));
            Assert.NotEqual(Guid.Empty, modeCountId);
        }
        finally
        {
            if (Directory.Exists(stateRoot))
            {
                Directory.Delete(stateRoot, recursive: true);
            }
        }
    }

    private static Guid RegisterFinishedBackgroundCount(CountRunHarness harness, string kind, string key)
    {
        var countId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            $"Cache file count: {key}",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = kind, EntityKey = key, EntityName = key },
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: key);
        harness.Service.PublishCount(new LancacheManager.Core.Services.CacheManagementService.CacheFileCountState(
            countId, null, 3, 3072, null, ExpiresAt: DateTime.UtcNow.AddHours(1)));
        Assert.True(harness.Service.TryKeepCountInBackground(countId, countId, kind, key));
        harness.Tracker.CompleteOperation(countId, success: true);
        return countId;
    }

    private sealed class BlockingWriteStateService(string root)
        : LancacheManager.Infrastructure.Services.StateService(
            NullLogger<LancacheManager.Infrastructure.Services.StateService>.Instance,
            new AuthCredentialFormatTests.TempDirPathResolver(root),
            null!,
            null!)
    {
        private WriteHold? _pendingHold;

        public WriteHold ArmNextWriteHold()
        {
            var hold = new WriteHold();
            _pendingHold = hold;
            return hold;
        }

        protected override void WriteState(string contents)
        {
            var hold = Interlocked.Exchange(ref _pendingHold, null);
            if (hold != null)
            {
                hold.EnteredWrite.TrySetResult();
                hold.ReleaseWrite.Task.GetAwaiter().GetResult();
            }

            base.WriteState(contents);
        }
    }

    private sealed class WriteHold
    {
        public TaskCompletionSource EnteredWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
