using LancacheManager.Infrastructure.Services;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public class LogRemovalProgressTests
{
    [Theory]
    [InlineData(0, 2, 0, 0)]
    [InlineData(0, 2, 100, 47.5)]
    [InlineData(1, 2, 0, 47.5)]
    [InlineData(1, 2, 100, 95)]
    public void MultiDatasourcePercentUsesMonotonicBands(
        int index,
        int count,
        double inner,
        double expected)
    {
        Assert.Equal(expected, RustLogRemovalService.ScaleIntoBand(inner, index, count, 95), 6);
    }

    [Fact]
    public void CountersAreCumulativeAcrossDatasources()
    {
        var cumulative = RustLogRemovalService.AddCumulativeCounters(
            completedFiles: 10,
            completedLines: 1_000,
            completedRemoved: 250,
            currentFiles: 3,
            currentLines: 400,
            currentRemoved: 100);

        Assert.Equal(13, cumulative.Files);
        Assert.Equal(1_400, cumulative.Lines);
        Assert.Equal(350, cumulative.Removed);
    }

    [Fact]
    public async Task ExternalCompletion_RejectsOldProgressAndPreservesTheNextRemoval()
    {
        var root = Path.Combine(Path.GetTempPath(), "log-removal-terminal-" + Guid.NewGuid().ToString("N"));
        ServiceProvider? services = null;
        OperationStateService? repairOwner = null;
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "logs"));
        Directory.CreateDirectory(Path.Combine(root, "cache"));
        Directory.CreateDirectory(Path.Combine(root, "GetOperationsDirectory"));
        try
        {
            var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "default",
                ["LanCache:DataSources:0:CachePath"] = Path.Combine(root, "cache"),
                ["LanCache:DataSources:0:LogPath"] = Path.Combine(root, "logs"),
                ["LanCache:DataSources:0:Enabled"] = "true"
            }).Build();
            var tracker = new UnifiedOperationTracker(new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            var notifications = DispatchProxy.Create<ISignalRNotificationService, RemovalMessages>();
            var messages = (RemovalMessages)(object)notifications;
            var retainedState = StateTestMethods.CreateStateService(root);
            retainedState.SetSetupCompleted(true);
            var datasourceService = new DatasourceService(
                configuration,
                paths,
                NullLogger<DatasourceService>.Instance);
            var logProcessor = (RustLogProcessorService)RuntimeHelpers.GetUninitializedObject(
                typeof(RustLogProcessorService));
            typeof(RustLogProcessorService)
                .GetField("_stateService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(logProcessor, retainedState);
            typeof(RustLogProcessorService)
                .GetField("_pathResolver", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(logProcessor, paths);
            var cacheManager = (CacheManagementService)RuntimeHelpers.GetUninitializedObject(
                typeof(CacheManagementService));
            typeof(CacheManagementService)
                .GetField("_pathResolver", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(cacheManager, paths);
            typeof(CacheManagementService)
                .GetField("_notifications", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(cacheManager, notifications);
            // The removal sends its started event while it holds the cache lock.
            typeof(CacheManagementService)
                .GetField("_cacheLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(cacheManager, new SemaphoreSlim(1, 1));
            RustLogRemovalService? removal = null;
            services = new ServiceCollection()
                .AddSingleton(datasourceService)
                .AddSingleton(new DatasourceCapabilityService(datasourceService))
                .AddSingleton(notifications)
                .AddSingleton(logProcessor)
                .AddSingleton(cacheManager)
                .AddSingleton<RustLogRemovalService>(_ => removal!)
                .BuildServiceProvider();
            repairOwner = new OperationStateService(
                NullLogger<OperationStateService>.Instance,
                configuration,
                retainedState,
                services.GetRequiredService<IServiceScopeFactory>(),
                DispatchProxy.Create<IHostApplicationLifetime, NullReturningProxy>(),
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                tracker);
            await repairOwner.StartAsync(CancellationToken.None);
            removal = new RustLogRemovalService(NullLogger<RustLogRemovalService>.Instance,
                paths, notifications, cacheManager,
                new RustProcessHelper(NullLogger<RustProcessHelper>.Instance,
                    new ProcessManager(NullLogger<ProcessManager>.Instance), paths, tracker),
                null!, null!, datasourceService,
                tracker, null!, repairOwner,
                new OperationConflictChecker(tracker, repairOwner, NullLogger<OperationConflictChecker>.Instance));
            var sourceField = typeof(RustLogRemovalService).GetField("_cancellationTokenSource", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var start = typeof(RustLogRemovalService).GetMethod("StartRemovalForDatasourceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var firstTask = (Task<bool>)start.Invoke(removal, ["steam", "default"])!;
            var first = await messages.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            var firstRegisteredSource = tracker.GetOperation(first)!.CancellationTokenSource!;
            using var firstCleanupSource = new DisposeTrackingCancellationTokenSource();
            sourceField.SetValue(removal, firstCleanupSource);
            firstRegisteredSource.Cancel();
            tracker.ForceKillOperation(first);
            tracker.CompleteOperation(first, false, canceled: true);
            Assert.Throws<ObjectDisposedException>(() => _ = firstRegisteredSource.Token);
            Assert.Equal(0, firstCleanupSource.DisposeCalls);
            // The stopped removal's code still runs, so it keeps the removal busy until that code ends: a second
            // removal started now is refused, and the queue's check for a removal of the same service sees the
            // stopped one, so a request through the queue waits on a card instead of starting beside it.
            var checker = (IOperationConflictChecker)typeof(RustLogRemovalService)
                .GetField("_conflictChecker", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(removal)!;
            Assert.NotNull(await checker.CheckAsync(
                OperationType.LogRemoval, ConflictScope.Service("steam"), CancellationToken.None));
            Assert.False(await ((Task<bool>)start.Invoke(removal, ["epicgames", "default"])!)
                .WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(first, removal.CurrentOperationId);
            Assert.True(removal.IsProcessing);
            Assert.Same(firstCleanupSource, sourceField.GetValue(removal));

            messages.Release[first].TrySetResult();
            Assert.False(await firstTask.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(removal.IsProcessing);
            Assert.Null(sourceField.GetValue(removal));
            Assert.Equal(0, firstCleanupSource.DisposeCalls);
            Assert.Null(await checker.CheckAsync(
                OperationType.LogRemoval, ConflictScope.Service("steam"), CancellationToken.None));

            // Once the stopped removal's code has ended, the next removal starts.
            var nextTask = (Task<bool>)start.Invoke(removal, ["epicgames", "default"])!;
            Assert.Equal(await messages.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)),
                removal.CurrentOperationId);
            var next = removal.CurrentOperationId!.Value;
            Assert.NotEqual(first, next);
            var nextRegisteredSource = tracker.GetOperation(next)!.CancellationTokenSource!;
            using var nextCleanupSource = new DisposeTrackingCancellationTokenSource();
            sourceField.SetValue(removal, nextCleanupSource);

            Assert.Equal(next, removal.CurrentOperationId);
            Assert.True(removal.IsProcessing);
            Assert.Equal("epicgames", removal.CurrentService);
            Assert.Equal(0, removal.GetRemovalStatus().LinesRemoved);
            var complete = Assert.Single(messages.Completions);
            Assert.Equal(first, complete.OperationId);
            Assert.Equal("steam", complete.Service);
            Assert.True(complete.Canceled);
            Assert.DoesNotContain(messages.Progress, id => id == first);

            nextRegisteredSource.Cancel();
            tracker.ForceKillOperation(next);
            tracker.CompleteOperation(next, false, canceled: true);
            Assert.Throws<ObjectDisposedException>(() => _ = nextRegisteredSource.Token);
            Assert.Equal(0, nextCleanupSource.DisposeCalls);
            messages.Release[next].TrySetResult();
            Assert.False(await nextTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            if (repairOwner is not null)
            {
                await repairOwner.StopAsync(CancellationToken.None);
            }
            services?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    // A second start that overlaps the first, here one made while the first registers, must not take the
    // first start's answer: the first gets its own id, the refused second gets none.
    [Fact]
    public async Task OverlappingStartsEachGetTheirOwnAnswer()
    {
        var root = Path.Combine(Path.GetTempPath(), "log-removal-overlap-" + Guid.NewGuid().ToString("N"));
        ServiceProvider? services = null;
        OperationStateService? repairOwner = null;
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "logs"));
        Directory.CreateDirectory(Path.Combine(root, "cache"));
        Directory.CreateDirectory(Path.Combine(root, "GetOperationsDirectory"));
        var tracker = new UnifiedOperationTracker(new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RemovalMessages>();
        var messages = (RemovalMessages)(object)notifications;
        Guid? firstRegistered = null;
        try
        {
            var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "default",
                ["LanCache:DataSources:0:CachePath"] = Path.Combine(root, "cache"),
                ["LanCache:DataSources:0:LogPath"] = Path.Combine(root, "logs"),
                ["LanCache:DataSources:0:Enabled"] = "true"
            }).Build();
            var retainedState = StateTestMethods.CreateStateService(root);
            retainedState.SetSetupCompleted(true);
            var datasourceService = new DatasourceService(
                configuration,
                paths,
                NullLogger<DatasourceService>.Instance);
            var logProcessor = (RustLogProcessorService)RuntimeHelpers.GetUninitializedObject(
                typeof(RustLogProcessorService));
            typeof(RustLogProcessorService)
                .GetField("_stateService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(logProcessor, retainedState);
            typeof(RustLogProcessorService)
                .GetField("_pathResolver", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(logProcessor, paths);
            var cacheManager = (CacheManagementService)RuntimeHelpers.GetUninitializedObject(
                typeof(CacheManagementService));
            typeof(CacheManagementService)
                .GetField("_pathResolver", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(cacheManager, paths);
            typeof(CacheManagementService)
                .GetField("_notifications", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(cacheManager, notifications);
            typeof(CacheManagementService)
                .GetField("_cacheLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(cacheManager, new SemaphoreSlim(1, 1));
            RustLogRemovalService? removal = null;
            services = new ServiceCollection()
                .AddSingleton(datasourceService)
                .AddSingleton(new DatasourceCapabilityService(datasourceService))
                .AddSingleton(notifications)
                .AddSingleton(logProcessor)
                .AddSingleton(cacheManager)
                .AddSingleton<RustLogRemovalService>(_ => removal!)
                .BuildServiceProvider();
            repairOwner = new OperationStateService(
                NullLogger<OperationStateService>.Instance,
                configuration,
                retainedState,
                services.GetRequiredService<IServiceScopeFactory>(),
                DispatchProxy.Create<IHostApplicationLifetime, NullReturningProxy>(),
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                tracker);
            await repairOwner.StartAsync(CancellationToken.None);
            // The second start is made inside the first one's registration, before the first signals it.
            var secondMade = 0;
            Task<Guid?>? second = null;
            var forwarding = CacheScanGateHarness.CreateProxy<IUnifiedOperationTracker>((method, args) =>
            {
                var result = method.Invoke(tracker, args);
                if (method.Name == nameof(IUnifiedOperationTracker.RegisterOperation)
                    && Interlocked.Exchange(ref secondMade, 1) == 0)
                {
                    firstRegistered = (Guid)result!;
                    second = removal!.StartRemovalForDatasourceInBackgroundAsync("epicgames", "default");
                }
                return result;
            });
            removal = new RustLogRemovalService(NullLogger<RustLogRemovalService>.Instance,
                paths, notifications, cacheManager,
                new RustProcessHelper(NullLogger<RustProcessHelper>.Instance,
                    new ProcessManager(NullLogger<ProcessManager>.Instance), paths, tracker),
                null!, null!, datasourceService,
                forwarding, null!, repairOwner,
                new OperationConflictChecker(forwarding, repairOwner, NullLogger<OperationConflictChecker>.Instance));

            var first = await removal.StartRemovalForDatasourceInBackgroundAsync("steam", "default")
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.NotNull(firstRegistered);
            Assert.Equal(firstRegistered, first);
            Assert.Null(await second!.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            if (firstRegistered is { } runningId)
            {
                // The first run waits at its started event; stopped before it gets there, it would never
                // send it. It ends its repair last, so its files are written before the folder below is deleted.
                var started = await messages.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                tracker.ForceKillOperation(runningId);
                tracker.CompleteOperation(runningId, false, canceled: true);
                messages.Release[started].TrySetResult();
                for (var attempt = 0; attempt < 400 && repairOwner!.GetPendingRepairs().Any(repair => repair.Id == runningId); attempt++)
                {
                    await Task.Delay(25);
                }
            }
            if (repairOwner is not null)
            {
                await repairOwner.StopAsync(CancellationToken.None);
            }
            services?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    // A logs folder that is gone after the request was accepted refuses the start at once with its key
    // and the datasource, so the card says why instead of waiting and ending skipped.
    [Fact]
    public async Task ARemovalOverAMissingLogsFolderIsRefusedWithItsKeyAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "log-removal-refused-" + Guid.NewGuid().ToString("N"));
        // No logs folder: the datasource reads it as missing.
        Directory.CreateDirectory(Path.Combine(root, "cache"));
        try
        {
            var removal = CreateRefusingRemoval(root);

            var refusal = await Assert.ThrowsAsync<LancacheManager.Middleware.ValidationException>(
                () => removal.StartRemovalForDatasourceInBackgroundAsync("steam", "default")
                    .WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Equal("errors.logs.directoryMissing", refusal.StageKey);
            Assert.Equal("default", refusal.Context!["datasource"]);
            Assert.False(removal.IsProcessing);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A datasource that is gone refuses the start at once with its key.
    [Fact]
    public async Task ARemovalForAMissingDatasourceIsRefusedWithItsKeyAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "log-removal-refused-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "cache"));
        try
        {
            var removal = CreateRefusingRemoval(root);

            var refusal = await Assert.ThrowsAsync<LancacheManager.Middleware.NotFoundException>(
                () => removal.StartRemovalForDatasourceInBackgroundAsync("steam", "other")
                    .WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Equal("errors.datasources.notFound", refusal.StageKey);
            Assert.False(removal.IsProcessing);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A removal over one datasource named "default" whose logs folder does not exist. The start refuses
    /// before it touches anything but the datasource list, so every other service is left out.
    /// </summary>
    private static RustLogRemovalService CreateRefusingRemoval(string root)
    {
        var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)paths).Root = root;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LanCache:DataSources:0:Name"] = "default",
            ["LanCache:DataSources:0:CachePath"] = Path.Combine(root, "cache"),
            ["LanCache:DataSources:0:LogPath"] = Path.Combine(root, "logs"),
            ["LanCache:DataSources:0:Enabled"] = "true"
        }).Build();
        var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
        Assert.False(datasources.GetDatasource("default")!.LogsWritable);
        return new RustLogRemovalService(NullLogger<RustLogRemovalService>.Instance,
            paths, null!, null!, null!, null!, null!, datasources, null!, null!, null!, null!);
    }

    /// <summary>Writes the log result of a child that left every log it was asked about as it was.</summary>
    internal static async Task WriteUnchangedLogResultAsync(ProcessStartInfo start, CancellationToken cancellationToken)
    {
        NginxPublicationCheckFile check = JsonSerializer.Deserialize<NginxPublicationCheckFile>(
            await File.ReadAllTextAsync(start.Environment["LANCACHE_LOG_CHECK"]!, cancellationToken),
            JsonSerializerOptions.Web)!;
        var unchanged = new NginxPublicationResult(
            true,
            check.Files.Select(file => new NginxPublicationRecord(
                file.TargetPath, file.OriginalIdentity, null, file.OriginalIdentity, Changed: false, Deleted: false)).ToList());
        await File.WriteAllTextAsync(
            start.Environment["LANCACHE_LOG_RESULT"]!,
            JsonSerializer.Serialize(unchanged, JsonSerializerOptions.Web),
            cancellationToken);
    }

    [Fact]
    public async Task LogStep_HoldsTheLogLockAndMarksItsSourceAroundTheChildAsync()
    {
        await using var harness = await LogStepHarness.CreateAsync();

        Assert.True(await harness.RunRemovalAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(harness.Rust.LockHeldAtLaunch);
        Assert.True(harness.Rust.SourceAtLaunch!.LogRewriteStarted);
        Assert.False(harness.Rust.SourceAtLaunch.LogPositionsKept);
        var source = Assert.Single(harness.ReadRepair(harness.Removal.CurrentOperationId!.Value).Sources);
        Assert.True(source.LogPositionsKept);
        await harness.Owner.WaitForLogStepAsync(active: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task LogRemoval_TheEndingEventNamesItsKeyNotASentenceAsync()
    {
        await using var harness = await LogStepHarness.CreateAsync();

        Assert.True(await harness.RunRemovalAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        var ended = await harness.WaitForCompletionEventAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(ended.Success);
        Assert.False(string.IsNullOrEmpty(ended.StageKey));
        Assert.Equal(ended.StageKey, ended.Message);
    }

    [Fact]
    public async Task LogStep_SendsServiceCountsChangedAfterTheRewriteAsync()
    {
        await using var harness = await LogStepHarness.CreateAsync();

        Assert.True(await harness.RunRemovalAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        var sent = Assert.Single(
            harness.CountsNotifications.Invocations,
            call => call.Method == nameof(ISignalRNotificationService.NotifyAllAsync));
        Assert.Equal(SignalREvents.ServiceCountsChanged, sent.Args[0]);
    }

    [Fact]
    public async Task LogStep_CancelWhileWaitingForTheLogLockIsRecordedAsACancelAsync()
    {
        await using var harness = await LogStepHarness.CreateAsync();
        var terminal = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Tracker.OperationTerminal += operation => terminal.TrySetResult(operation);
        var holderId = harness.Tracker.RegisterOperation(
            OperationType.DatabaseReset,
            "Database Reset",
            new CancellationTokenSource());
        Guid operationId;
        await using (await harness.Owner.LockLogFilesAsync(
            holderId,
            OperationType.DatabaseReset,
            LogFileLockKind.Rows,
            CancellationToken.None))
        {
            var run = harness.RunRemovalAsync();
            operationId = harness.Removal.CurrentOperationId!.Value;
            for (var attempt = 0; harness.Tracker.GetOperation(operationId)?.BlockedByName != "Database Reset"; attempt++)
            {
                Assert.True(attempt < 400, "The removal never waited for the log lock.");
                await Task.Delay(25);
            }

            Assert.Equal(OperationCancelResult.Requested, harness.Tracker.CancelOperation(operationId));
            Assert.False(await run.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Equal(OperationStatus.Canceled, (await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.Empty(harness.Rust.Launches);
        var repair = await harness.WaitForOutcomeAsync(operationId);
        Assert.Equal(OperationStatus.Canceled, repair.Outcome);
        Assert.Null(repair.Error);
        Assert.False(Assert.Single(repair.Sources).LogRewriteStarted);
    }

    [Fact]
    public async Task CancelDuringTheRewriteIsStoredAsACancelAsync()
    {
        await using var harness = await LogStepHarness.CreateAsync();
        harness.Rust.HeldLaunches = 1;
        var run = harness.RunRemovalAsync();
        var operationId = harness.Removal.CurrentOperationId!.Value;
        for (var attempt = 0; harness.Rust.Launches.IsEmpty; attempt++)
        {
            Assert.True(attempt < 400, "The removal never launched its child.");
            await Task.Delay(25);
        }

        Assert.Equal(OperationCancelResult.Requested, harness.Tracker.CancelOperation(operationId));
        Assert.False(await run.WaitAsync(TimeSpan.FromSeconds(10)));

        var repair = await harness.WaitForOutcomeAsync(operationId);
        Assert.Equal(OperationStatus.Canceled, repair.Outcome);
        Assert.Null(repair.Error);
        var source = Assert.Single(repair.Sources);
        Assert.True(source.LogRewriteStarted);
        Assert.False(source.LogPositionsKept);
    }

    [Fact]
    public async Task Repair_RunsAnUnfinishedLogStepAgainWithoutTheCacheLockAsync()
    {
        await using var harness = await LogStepHarness.CreateAsync();
        var repairId = Guid.NewGuid();
        await harness.Owner.PrepareRepairAsync(
            new OperationRepair
            {
                Id = repairId,
                Type = OperationType.LogRemoval,
                Name = "Log Removal",
                StartedAt = DateTime.UtcNow,
                LogRemoval = new LogRemovalRepair { Service = "steam", Datasource = "default" },
                Sources =
                [
                    new OperationRepairSource
                    {
                        Datasource = "default",
                        LogRoot = harness.LogPath,
                        ResetLogPositions = true,
                        RefreshDownloads = true
                    }
                ]
            },
            CancellationToken.None);
        await harness.Owner.StartWorkAsync(repairId, "default", CancellationToken.None);
        // A force stop inside the rewrite leaves the source started with its positions not kept.
        await harness.Owner.MarkLogRewriteStartedAsync(repairId, "default");
        var repair = Assert.Single(harness.Owner.GetPendingRepairs(), pending => pending.Id == repairId);

        var cacheHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCache = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cacheHolder = harness.Cache.ExecuteWithLockAsync(async () =>
        {
            cacheHeld.TrySetResult();
            await releaseCache.Task;
            return true;
        });
        await cacheHeld.Task;
        try
        {
            await harness.Removal.ResumeRepairAsync(repair, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseCache.TrySetResult();
            await cacheHolder;
        }

        var launch = Assert.Single(harness.Rust.Launches);
        Assert.Equal(["--", "remove", harness.LogPath, "steam"], launch[^5..^1]);
        // The removal reads the importer's resume record to take the logs logrotate deleted off the position.
        Assert.Matches("rust_resume_[^/\\\\]+\\.json$", launch[Array.IndexOf(launch, "--resume") + 1]);
        Assert.True(Assert.Single(harness.ReadRepair(repairId).Sources).LogPositionsKept);
    }

    [Fact]
    public async Task LogRemoval_FailedOutcomeSaveStillEndsTheRunAndLandsLaterAsync()
    {
        await using var harness = await LogStepHarness.CreateAsync();
        harness.State.FailRepairStarts = 1;
        var terminal = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Tracker.OperationTerminal += operation => terminal.TrySetResult(operation);

        Assert.True(await harness.RunRemovalAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        var ended = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(OperationStatus.Completed, ended.Status);
        Assert.Equal(0, harness.State.FailRepairStarts);
        var repair = await harness.WaitForOutcomeAsync(ended.Id);
        Assert.Equal(OperationStatus.Completed, repair.Outcome);
        Assert.Equal((1, 3L), (repair.LogRemoval!.FilesProcessed, repair.LogRemoval.LinesProcessed));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(137, false)]
    public async Task LogRemoval_AFailedChildNamesTheServiceAndDatasourceAsync(int exitCode, bool wroteReason)
    {
        // log_service_manager's reason for a log file it could not modify (remove_service_from_logs), behind
        // the context its run adds.
        const string reason = "Service removal failed: FAILED: 1 log file(s) could not be modified due to permission errors. This is likely caused by incorrect PUID/PGID settings. The lancache container is configured to run as UID/GID 1000:1000. Please check your docker-compose.yml and ensure PUID and PGID match the cache file ownership.";
        await using var harness = await LogStepHarness.CreateAsync();
        // Exit 1 after a permission failure, or 137 for a child the kernel killed before it wrote anything.
        harness.Rust.ExitCode = exitCode;
        harness.Rust.FailureMessage = wroteReason ? reason : null;
        var terminal = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Tracker.OperationTerminal += operation => terminal.TrySetResult(operation);

        Assert.False(await harness.RunRemovalAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        var ended = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(OperationStatus.Failed, ended.Status);
        // The card's sentence is a key with its values: the child's own reason, or the service, datasource and exit code.
        var expectedKey = wroteReason ? "signalr.logRemoval.error.fatal" : "signalr.logRemoval.error.exitCode";
        Assert.Equal(expectedKey, ended.Message);
        Assert.Equal(expectedKey, ended.FailureReason!.StageKey);
        if (wroteReason)
        {
            Assert.Equal(reason, ended.FailureReason.Context["errorDetail"]);
        }
        else
        {
            Assert.Equal("steam", ended.FailureReason.Context["service"]);
            Assert.Equal("default", ended.FailureReason.Context["datasource"]);
            Assert.Equal(exitCode, ended.FailureReason.Context["exitCode"]);
        }
        // The repair record keeps the same key, so a run a restart restores words its failure as the live card did.
        var repair = await harness.WaitForOutcomeAsync(ended.Id);
        Assert.Equal(expectedKey, repair.Error);
        Assert.Equal(expectedKey, repair.FailureReason!.StageKey);
        Assert.Equal(
            wroteReason ? reason : "default",
            repair.FailureReason.Context.GetValueOrDefault(wroteReason ? "errorDetail" : "datasource")?.ToString());
    }

    [Fact]
    public async Task LogRemoval_ADatasourceWithNoLogFileEndsCleanlyAsync()
    {
        await using var harness = await LogStepHarness.CreateAsync();
        File.Delete(Path.Combine(harness.LogPath, "access.log"));
        var terminal = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Tracker.OperationTerminal += operation => terminal.TrySetResult(operation);

        Assert.True(await harness.RunRemovalAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        var ended = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(OperationStatus.Completed, ended.Status);
        var repair = await harness.WaitForOutcomeAsync(ended.Id);
        Assert.Equal(OperationStatus.Completed, repair.Outcome);
        Assert.True(Assert.Single(repair.Sources).LogPositionsKept);
        // The child still gets a check, one that binds no file, so it would refuse a log file that appeared.
        Assert.Equal(0, harness.Rust.CheckedFilesAtLaunch);
    }

    [Fact]
    public async Task LogRemoval_AnotherServiceLogDeletedOutsideTheAppEndsAsAWarningAndIsReadAgainAsync()
    {
        await using var harness = await LogStepHarness.CreateAsync();
        // A bare-metal folder: the removed service, the service whose log disappears, and one left alone.
        File.Delete(Path.Combine(harness.LogPath, "access.log"));
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "steam-access.log"), "s1\n");
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "blizzard-access.log"), "b1\n");
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "epicgames-access.log"), "e1\ne2\n");
        harness.State.SetLogSourcePositions("default", new Dictionary<string, long>
        {
            ["steam-access.log"] = 1,
            ["blizzard-access.log"] = 1,
            ["epicgames-access.log"] = 2
        });
        harness.Rust.GoneAtLaunch = "blizzard-access.log";
        var terminal = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Tracker.OperationTerminal += operation => terminal.TrySetResult(operation);

        Assert.True(await harness.RunRemovalAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        var ended = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(OperationStatus.Completed, ended.Status);
        // The amber card names the other log and stays until someone closes it.
        var row = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == ended.Id);
        var warning = Assert.Single(row.Warnings);
        Assert.Equal("signalr.logRemoval.otherLogsGone", warning.StageKey);
        Assert.Equal("blizzard-access.log", warning.Context["fileNames"]);
        Assert.True(row.Retained);
        // The removed series and the vanished one start again at line 1; the untouched one keeps its place.
        Assert.Equal(
            new Dictionary<string, long> { ["epicgames-access.log"] = 2 },
            harness.State.GetLogSourcePositions("default"));
        var repair = await harness.WaitForOutcomeAsync(ended.Id);
        Assert.Equal(OperationStatus.Completed, repair.Outcome);
        Assert.Equal("signalr.logRemoval.otherLogsGone", Assert.Single(repair.Warnings!).StageKey);
        Assert.True(Assert.Single(repair.Sources).LogPositionsKept);
    }

    [Fact]
    public async Task LogRemoval_AMonolithicLogTheRemovalDeletedIsNotNamedAndKeepsItsReducedPositionAsync()
    {
        await using var harness = await LogStepHarness.CreateAsync();
        // access.log held only steam lines, so the child deletes it; access.log.1 holds three other lines.
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "access.log"), "steam1\nsteam2\n");
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "access.log.1"), "o1\no2\no3\n");
        harness.State.SetLogSourcePositions("default", new Dictionary<string, long> { ["access.log"] = 5 });
        harness.Rust.DeletesWholeAccessLog = true;
        var terminal = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Tracker.OperationTerminal += operation => terminal.TrySetResult(operation);

        Assert.True(await harness.RunRemovalAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        var ended = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(OperationStatus.Completed, ended.Status);
        var row = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == ended.Id);
        Assert.Empty(row.Warnings);
        Assert.False(row.Retained);
        // The two removed lines were already read, so the saved position drops from 5 to 3.
        Assert.Equal(
            new Dictionary<string, long> { ["access.log"] = 3 },
            harness.State.GetLogSourcePositions("default"));
    }

    [Fact]
    public async Task LogRemoval_AMonolithicLogNginxRecreatesAfterTheRemovalEndsGreenAsync()
    {
        await using var harness = await LogStepHarness.CreateAsync(recreatedByReopen: ["access.log"]);
        // access.log held only steam lines, so the child deletes it; nginx then recreates it on the reopen.
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "access.log"), "steam1\nsteam2\n");
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "access.log.1"), "o1\no2\no3\n");
        harness.State.SetLogSourcePositions("default", new Dictionary<string, long> { ["access.log"] = 5 });
        harness.Rust.DeletesWholeAccessLog = true;
        var terminal = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Tracker.OperationTerminal += operation => terminal.TrySetResult(operation);

        Assert.True(await harness.RunRemovalAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        var ended = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(OperationStatus.Completed, ended.Status);
        var row = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == ended.Id);
        Assert.Empty(row.Warnings);
        Assert.Equal(
            new Dictionary<string, long> { ["access.log"] = 3 },
            harness.State.GetLogSourcePositions("default"));
    }

    [Fact]
    public async Task LogRemoval_AServiceLogNginxRecreatesAfterTheRemovalEndsGreenAsync()
    {
        await using var harness = await LogStepHarness.CreateAsync(
            recreatedByReopen: ["steam-access.log", "epicgames-access.log"]);
        File.Delete(Path.Combine(harness.LogPath, "access.log"));
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "steam-access.log"), "s1\n");
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "epicgames-access.log"), "e1\ne2\n");
        harness.State.SetLogSourcePositions("default", new Dictionary<string, long>
        {
            ["steam-access.log"] = 1,
            ["epicgames-access.log"] = 2
        });
        var terminal = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Tracker.OperationTerminal += operation => terminal.TrySetResult(operation);

        Assert.True(await harness.RunRemovalAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        var ended = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(OperationStatus.Completed, ended.Status);
        var row = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == ended.Id);
        Assert.Empty(row.Warnings);
        Assert.Equal(
            new Dictionary<string, long> { ["epicgames-access.log"] = 2 },
            harness.State.GetLogSourcePositions("default"));
        var repair = await harness.WaitForOutcomeAsync(ended.Id);
        Assert.Equal(OperationStatus.Completed, repair.Outcome);
        Assert.True(Assert.Single(repair.Sources).LogPositionsKept);
    }

    [Fact]
    public async Task Repair_AServiceLogNginxRecreatesIsRemovedInOneAttemptAsync()
    {
        await using var harness = await LogStepHarness.CreateAsync(recreatedByReopen: ["steam-access.log"]);
        File.Delete(Path.Combine(harness.LogPath, "access.log"));
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "steam-access.log"), "s1\n");
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "epicgames-access.log"), "e1\ne2\n");
        var repairId = Guid.NewGuid();
        await harness.Owner.PrepareRepairAsync(
            new OperationRepair
            {
                Id = repairId,
                Type = OperationType.LogRemoval,
                Name = "Log Removal",
                StartedAt = DateTime.UtcNow,
                LogRemoval = new LogRemovalRepair { Service = "steam", Datasource = "default" },
                Sources =
                [
                    new OperationRepairSource
                    {
                        Datasource = "default",
                        LogRoot = harness.LogPath,
                        ResetLogPositions = true,
                        RefreshDownloads = true
                    }
                ]
            },
            CancellationToken.None);
        await harness.Owner.StartWorkAsync(repairId, "default", CancellationToken.None);
        await harness.Owner.MarkLogRewriteStartedAsync(repairId, "default");
        var repair = Assert.Single(harness.Owner.GetPendingRepairs(), pending => pending.Id == repairId);

        await harness.Removal.ResumeRepairAsync(repair, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Single(harness.Rust.Launches);
        Assert.True(Assert.Single(harness.ReadRepair(repairId).Sources).LogPositionsKept);
    }

    [Fact]
    public async Task LogRemoval_AnotherServiceLogRecreatedByTheReopenIsStillNamedAndReadAgainAsync()
    {
        // Real nginx recreates every log it writes, the removed service's series included.
        await using var harness = await LogStepHarness.CreateAsync(
            recreatedByReopen: ["blizzard-access.log", "steam-access.log"]);
        File.Delete(Path.Combine(harness.LogPath, "access.log"));
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "steam-access.log"), "s1\n");
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "blizzard-access.log"), "b1\n");
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "epicgames-access.log"), "e1\ne2\n");
        harness.State.SetLogSourcePositions("default", new Dictionary<string, long>
        {
            ["steam-access.log"] = 1,
            ["blizzard-access.log"] = 1,
            ["epicgames-access.log"] = 2
        });
        harness.Rust.GoneAtLaunch = "blizzard-access.log";
        var terminal = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Tracker.OperationTerminal += operation => terminal.TrySetResult(operation);

        Assert.True(await harness.RunRemovalAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        // nginx put the deleted log back, empty, when it reopened its files.
        Assert.True(File.Exists(Path.Combine(harness.LogPath, "blizzard-access.log")));
        var ended = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(OperationStatus.Completed, ended.Status);
        var row = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == ended.Id);
        var warning = Assert.Single(row.Warnings);
        Assert.Equal("signalr.logRemoval.otherLogsGone", warning.StageKey);
        Assert.Equal("blizzard-access.log", warning.Context["fileNames"]);
        Assert.True(row.Retained);
        Assert.Equal(
            new Dictionary<string, long> { ["epicgames-access.log"] = 2 },
            harness.State.GetLogSourcePositions("default"));
        var repair = await harness.WaitForOutcomeAsync(ended.Id);
        Assert.Equal(OperationStatus.Completed, repair.Outcome);
        Assert.True(Assert.Single(repair.Sources).LogPositionsKept);
    }

    [Fact]
    public async Task LogRemoval_ARemovalWhoseReopenFailedEndsAmberNamingTheErrorAsync()
    {
        await using var harness = await LogStepHarness.CreateAsync(reopenFails: true);
        // The child removes lines and exits 0; only the nginx signal afterwards fails.
        harness.Rust.DeletesWholeAccessLog = true;
        var terminal = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Tracker.OperationTerminal += operation => terminal.TrySetResult(operation);

        Assert.False(await harness.RunRemovalAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        var ended = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(OperationStatus.Completed, ended.Status);
        var row = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == ended.Id);
        var warning = Assert.Single(row.Warnings);
        Assert.Equal("common.notifications.warnings.nginxReopenFailed", warning.StageKey);
        Assert.Equal("Failed to reopen nginx writer 'host' with exit code 1", warning.Context["error"]);
        Assert.True(row.Retained);
        // The repair still holds the failed outcome, so it reopens nginx again.
        var repair = await harness.WaitForOutcomeAsync(ended.Id);
        Assert.Equal(OperationStatus.Failed, repair.Outcome);
        Assert.True(repair.RunCompleted);
        Assert.Equal("common.notifications.warnings.nginxReopenFailed", Assert.Single(repair.Warnings!).StageKey);
    }

    // Every start checks and takes the busy flag under the start lock, so an ending that frees its state
    // without that lock can clear what the next removal has set by then.
    [Fact]
    public async Task ARemovalThatStartsWhileAnotherOneEndsKeepsItsOwnRunAsync()
    {
        TimeSpan limit = TimeSpan.FromSeconds(10);
        await using LogStepHarness harness = await LogStepHarness.CreateAsync();
        RustLogRemovalService removal = harness.Removal;
        var firstChild = new LogRemovalQuietStretchTests.QuietAfterReports(harness.Rust, [], TimeSpan.Zero);
        var secondChild = new LogRemovalQuietStretchTests.QuietAfterReports(
            harness.Rust,
            [
                new LogRemovalProgress
                {
                    PercentComplete = 10, Status = "running", StageKey = "signalr.logRemoval.removing",
                    FilesProcessed = 1, LinesProcessed = 7
                }
            ],
            TimeSpan.Zero);
        var startLock = (SemaphoreSlim)CacheScanGateHarness.GetField(removal, "_startLock")!;
        bool lockHeld = false;
        Task<bool>? second = null;

        CacheScanGateHarness.SetField(removal, "_rustProcessHelper", firstChild);
        Task<bool> first = harness.RunRemovalAsync();
        try
        {
            await firstChild.QuietStretchEntered.WaitAsync(limit);
            Guid firstId = removal.CurrentOperationId!.Value;
            lockHeld = await startLock.WaitAsync(limit);
            Assert.True(lockHeld);
            firstChild.Release();
            await CacheScanDetectionPhaseTests.WaitUntilAsync(
                () => harness.Tracker.GetOperation(firstId)!.Status.IsTerminal());

            // The first removal's last lines follow its terminal status at once; a second is ample for them.
            await Task.WhenAny(first, Task.Delay(TimeSpan.FromSeconds(1)));
            Assert.False(first.IsCompleted, "the removal freed its state without the lock every start takes");
            Assert.True(removal.IsProcessing);
            Assert.Equal(firstId, removal.GetRemovalStatus().OperationId);

            CacheScanGateHarness.SetField(removal, "_rustProcessHelper", secondChild);
            second = harness.RunRemovalAsync();
            startLock.Release();
            lockHeld = false;
            Assert.True(await first.WaitAsync(limit));
            await secondChild.QuietStretchEntered.WaitAsync(limit);

            LogRemovalStatusResponse status = removal.GetRemovalStatus();
            Guid secondId = removal.CurrentOperationId!.Value;
            Assert.NotEqual(firstId, secondId);
            Assert.True(status.IsProcessing);
            Assert.Equal(secondId, status.OperationId);
            Assert.Equal("steam", status.Service);
            Assert.Equal(7, status.LinesProcessed);

            Assert.Equal(OperationCancelResult.Requested, harness.Tracker.CancelOperation(secondId));
            Assert.False(await second.WaitAsync(limit));
            Assert.Equal(OperationStatus.Canceled, harness.Tracker.GetOperation(secondId)!.Status);
            Assert.False(removal.IsProcessing);
            Assert.Null(removal.GetRemovalStatus().OperationId);
        }
        finally
        {
            if (lockHeld)
            {
                startLock.Release();
            }
            firstChild.Release();
            secondChild.Release();
            await first.WaitAsync(limit);
            if (second is not null)
            {
                await second.WaitAsync(limit);
            }
        }
    }

    /// <summary>
    /// A per-datasource log removal against a real repair owner, log lock and nginx reopen check,
    /// with a recording child in place of log_service_manager.
    /// </summary>
    internal sealed class LogStepHarness : IAsyncDisposable
    {
        private readonly string _root;
        private readonly OperationRepairTests.RepairHarness _repairs;

        private LogStepHarness(
            string root,
            string logPath,
            OperationRepairTests.RepairHarness repairs,
            OperationRepairTests.FailingStateService state,
            StepRustProcessHelper rust,
            CacheManagementService cache,
            RecordingNotificationProxy countsNotifications,
            RecordingNotificationProxy removalNotifications,
            RustLogRemovalService removal)
        {
            _root = root;
            LogPath = logPath;
            _repairs = repairs;
            State = state;
            Rust = rust;
            Cache = cache;
            CountsNotifications = countsNotifications;
            RemovalNotifications = removalNotifications;
            Removal = removal;
        }

        public string LogPath { get; }
        public OperationStateService Owner => _repairs.Owner;
        public UnifiedOperationTracker Tracker => _repairs.Tracker;
        public OperationRepairTests.FailingStateService State { get; }
        public StepRustProcessHelper Rust { get; }
        public CacheManagementService Cache { get; }
        public RecordingNotificationProxy CountsNotifications { get; }
        public RecordingNotificationProxy RemovalNotifications { get; }
        public RustLogRemovalService Removal { get; }

        public static async Task<LogStepHarness> CreateAsync(IReadOnlyList<string>? recreatedByReopen = null, bool reopenFails = false)
        {
            var root = Path.Combine(Path.GetTempPath(), "log-removal-step-" + Guid.NewGuid().ToString("N"));
            var logs = Path.Combine(root, "logs");
            Directory.CreateDirectory(logs);
            Directory.CreateDirectory(Path.Combine(root, "cache"));
            await File.WriteAllTextAsync(Path.Combine(logs, "access.log"), "line\n");

            var state = OperationRepairTests.CreateFailingStateService(Path.Combine(root, "state"));
            // Outcome retries run at once instead of a minute later.
            var repairs = await OperationRepairTests.RepairHarness.CreateAsync(
                Path.Combine(root, "repair"),
                stateService: state,
                waitUntil: (_, _) => Task.CompletedTask);

            var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "default",
                ["LanCache:DataSources:0:CachePath"] = Path.Combine(root, "cache"),
                ["LanCache:DataSources:0:LogPath"] = logs,
                ["LanCache:DataSources:0:Enabled"] = "true"
            }).Build();
            var datasources = new DatasourceService(
                configuration,
                paths,
                NullLogger<DatasourceService>.Instance);
            var rust = new StepRustProcessHelper(paths, repairs.Tracker, repairs.Owner);
            var cache = (CacheManagementService)RuntimeHelpers.GetUninitializedObject(
                typeof(CacheManagementService));
            typeof(CacheManagementService)
                .GetField("_cacheLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(cache, new SemaphoreSlim(1, 1));
            // The step refreshes the service counts, which reads the paths and sends one notification.
            typeof(CacheManagementService)
                .GetField("_pathResolver", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(cache, paths);
            var countsNotifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            typeof(CacheManagementService)
                .GetField("_notifications", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(cache, countsNotifications);
            var removalNotifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            var removal = new RustLogRemovalService(
                NullLogger<RustLogRemovalService>.Instance,
                paths,
                removalNotifications,
                cache,
                rust,
                reopenFails
                    ? new RefusingNginx(configuration, paths)
                    : recreatedByReopen is null
                        ? new NginxLogRotationService(
                            NullLogger<NginxLogRotationService>.Instance,
                            configuration,
                            new ProcessManager(NullLogger<ProcessManager>.Instance),
                            paths)
                        : new RecreatingNginx(configuration, paths, logs, recreatedByReopen),
                null!,
                datasources,
                repairs.Tracker,
                state,
                repairs.Owner,
                new OperationConflictChecker(repairs.Tracker, repairs.Owner, NullLogger<OperationConflictChecker>.Instance));
            return new LogStepHarness(
                root,
                datasources.GetDatasource("default")!.LogPath,
                repairs,
                state,
                rust,
                cache,
                (RecordingNotificationProxy)(object)countsNotifications,
                (RecordingNotificationProxy)(object)removalNotifications,
                removal);
        }

        /// <summary>The removal's ending event, which is sent off the completing thread.</summary>
        public async Task<SignalRNotifications.LogRemovalComplete> WaitForCompletionEventAsync()
        {
            for (var attempt = 0; attempt < 400; attempt++)
            {
                // Read by index: the recorder appends from the sending thread, which an enumerator would refuse.
                var calls = RemovalNotifications.Invocations;
                for (var index = 0; index < calls.Count; index++)
                {
                    if (calls[index].Args is [_, SignalRNotifications.LogRemovalComplete sent, ..]) return sent;
                }
                await Task.Delay(25);
            }
            throw new TimeoutException("The log removal never sent its ending event.");
        }

        public Task<bool> RunRemovalAsync() => (Task<bool>)typeof(RustLogRemovalService)
            .GetMethod("StartRemovalForDatasourceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Removal, ["steam", "default"])!;

        public OperationRepair ReadRepair(Guid operationId) =>
            State.LoadOperationRepairs().Single(repair => repair.Id == operationId);

        public async Task<OperationRepair> WaitForOutcomeAsync(Guid operationId)
        {
            for (var attempt = 0; attempt < 400; attempt++)
            {
                var repair = ReadRepair(operationId);
                if (repair.Outcome.HasValue)
                {
                    return repair;
                }
                await Task.Delay(25);
            }
            throw new TimeoutException($"Log removal repair {operationId} never stored its outcome.");
        }

        public async ValueTask DisposeAsync()
        {
            await _repairs.DisposeAsync();
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>
    /// One host nginx writer over the test logs. Its reopen opens every log it writes by a fixed path with
    /// create, so each named log that is gone is back, empty.
    /// </summary>
    private sealed class RecreatingNginx(IConfiguration configuration, IPathResolver paths, string logPath, IReadOnlyList<string> recreatedNames)
        : NginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            paths)
    {
        protected override bool CanProbeHostWriters => true;

        protected override Task<ProcessCommandResult> RunProcessAsync(
            ProcessStartInfo start,
            string label,
            CancellationToken cancellationToken = default)
        {
            switch (label)
            {
                case "host nginx writer identity":
                    return Task.FromResult(new ProcessCommandResult { ExitCode = 0, Output = "4242|reopen\n" });
                case "host nginx verified reopen":
                    foreach (var recreatedName in recreatedNames)
                    {
                        File.WriteAllBytes(Path.Combine(logPath, recreatedName), []);
                    }
                    return Task.FromResult(new ProcessCommandResult { ExitCode = 0 });
                default:
                    throw new InvalidOperationException($"Unexpected nginx command: {label}");
            }
        }
    }

    /// <summary>
    /// One host nginx writer whose signal fails. NginxLogRotationService.SignalWriterAsync runs
    /// `test "$start" = '...' && kill -USR1 pid` through sh, which exits 1 with no output when the
    /// writer is gone.
    /// </summary>
    private sealed class RefusingNginx(IConfiguration configuration, IPathResolver paths)
        : NginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            paths)
    {
        protected override bool CanProbeHostWriters => true;

        protected override Task<ProcessCommandResult> RunProcessAsync(
            ProcessStartInfo start,
            string label,
            CancellationToken cancellationToken = default)
        {
            switch (label)
            {
                case "host nginx writer identity":
                    return Task.FromResult(new ProcessCommandResult { ExitCode = 0, Output = "4242|reopen\n" });
                case "host nginx verified reopen":
                    return Task.FromResult(new ProcessCommandResult { ExitCode = 1 });
                default:
                    throw new InvalidOperationException($"Unexpected nginx command: {label}");
            }
        }
    }

    /// <summary>
    /// Stands in for log_service_manager: records what the step holds at launch and writes a
    /// finished progress file.
    /// </summary>
    internal sealed class StepRustProcessHelper(
        IPathResolver paths,
        IUnifiedOperationTracker tracker,
        OperationStateService owner)
        : RustProcessHelper(
            NullLogger<RustProcessHelper>.Instance,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            paths,
            tracker)
    {
        public ConcurrentQueue<string[]> Launches { get; } = new();
        public bool LockHeldAtLaunch { get; private set; }
        public OperationRepairSource? SourceAtLaunch { get; private set; }

        /// <summary>The first this many launches run until the cancel and write nothing, as a killed child does.</summary>
        public int HeldLaunches { get; set; }

        /// <summary>The exit code each launch returns.</summary>
        public int ExitCode { get; set; }

        /// <summary>
        /// The reason a failing launch writes into its progress file before it exits, as log_service_manager
        /// does; null for a child killed before it wrote anything.
        /// </summary>
        public string? FailureMessage { get; set; }

        /// <summary>How many log files the publication check attached at launch binds; null when none is attached.</summary>
        public int? CheckedFilesAtLaunch { get; private set; }

        /// <summary>
        /// A log of another service that something outside the app deletes while the child runs; null
        /// when nothing outside the app touches the folder.
        /// </summary>
        public string? GoneAtLaunch { get; set; }

        /// <summary>
        /// The child deletes the monolithic access.log itself because every line of it matched the removed
        /// service, as remove_all_log_entries_for_service does.
        /// </summary>
        public bool DeletesWholeAccessLog { get; set; }

        public override async Task<ProcessExecutionResult> ExecuteTrackedProcessWithProgressEventsAsync(
            ProcessStartInfo start,
            Guid? operationId,
            Func<RustProgressEvent, Task>? onProgressEvent,
            string processLabel = "rust",
            CancellationToken cancellationToken = default)
        {
            Launches.Enqueue([.. start.ArgumentList]);
            LockHeldAtLaunch = await RemovalRepairHarness.StepHeldAsync(owner);
            SourceAtLaunch = owner.GetPendingRepairs()
                .Single(repair => repair.Id == operationId)
                .Sources
                .Single();
            var check = start.Environment.TryGetValue("LANCACHE_LOG_CHECK", out var checkPath) && checkPath is not null
                ? JsonSerializer.Deserialize<NginxPublicationCheckFile>(
                    await File.ReadAllTextAsync(checkPath, cancellationToken),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))
                : null;
            CheckedFilesAtLaunch = check?.Files.Count;
            if (Launches.Count <= HeldLaunches)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            // After `--` come the command, the log directory, the service and the progress file.
            var arguments = start.ArgumentList.SkipWhile(entry => entry != "--").Skip(1).ToArray();
            var progressPath = arguments[3];
            // The real path resolver creates the operations directory each time it returns it; this one does not.
            Directory.CreateDirectory(Path.GetDirectoryName(progressPath)!);
            if (ExitCode == 0 && DeletesWholeAccessLog)
            {
                // remove_all_log_entries_for_service on a monolithic access.log whose every line matched
                // (log_purge.rs rewrite_matching_log_entries_outcome) deletes the file; publish_deleted_files (log_purge.rs) records
                // it deleted, with no temporary or published identity, and every other checked file unchanged.
                // The final progress carries the removed lines by stem.
                File.Delete(Path.Combine(arguments[1], "access.log"));
                await File.WriteAllTextAsync(
                    start.Environment["LANCACHE_LOG_RESULT"]!,
                    JsonSerializer.Serialize(
                        new NginxPublicationResult(
                            true,
                            check!.Files.Select(file => Path.GetFileName(file.TargetPath) == "access.log"
                                ? new NginxPublicationRecord(
                                    file.TargetPath,
                                    file.OriginalIdentity,
                                    null,
                                    null,
                                    Changed: true,
                                    Deleted: true)
                                : new NginxPublicationRecord(
                                    file.TargetPath,
                                    file.OriginalIdentity,
                                    null,
                                    file.OriginalIdentity,
                                    Changed: false,
                                    Deleted: false)).ToList()),
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    cancellationToken);
                await File.WriteAllTextAsync(
                    progressPath,
                    JsonSerializer.Serialize(new LogRemovalProgress
                    {
                        PercentComplete = 100,
                        Status = "completed",
                        StageKey = "signalr.logRemoval.complete",
                        FilesProcessed = 2,
                        LinesProcessed = 5,
                        LinesRemoved = 2,
                        LinesRemovedByStem = new Dictionary<string, long> { ["access.log"] = 2 },
                        LinesRemovedBeforePositionByStem = new Dictionary<string, long> { ["access.log"] = 2 }
                    }),
                    cancellationToken);
            }
            else if (ExitCode == 0 && File.Exists(Path.Combine(arguments[1], "steam-access.log")))
            {
                // remove_service_from_logs on a folder holding steam-access.log deletes the service's series
                // whenever its files exist (its delete_sources in log_service_manager.rs), and
                // publish_deleted_files records it deleted and every other checked file unchanged, one
                // deleted outside the app included, without failing the publication. Then the final progress.
                if (GoneAtLaunch is not null)
                {
                    File.Delete(Path.Combine(arguments[1], GoneAtLaunch));
                }
                File.Delete(Path.Combine(arguments[1], "steam-access.log"));
                await File.WriteAllTextAsync(
                    start.Environment["LANCACHE_LOG_RESULT"]!,
                    JsonSerializer.Serialize(
                        new NginxPublicationResult(
                            true,
                            check!.Files.Select(file => Path.GetFileName(file.TargetPath) == "steam-access.log"
                                ? new NginxPublicationRecord(
                                    file.TargetPath,
                                    file.OriginalIdentity,
                                    null,
                                    null,
                                    Changed: true,
                                    Deleted: true)
                                : new NginxPublicationRecord(
                                    file.TargetPath,
                                    file.OriginalIdentity,
                                    null,
                                    file.OriginalIdentity,
                                    Changed: false,
                                    Deleted: false)).ToList()),
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    cancellationToken);
                await File.WriteAllTextAsync(
                    progressPath,
                    JsonSerializer.Serialize(new LogRemovalProgress
                    {
                        PercentComplete = 100,
                        Status = "completed",
                        StageKey = "signalr.logRemoval.complete",
                        Message = "Removed 1 steam entries from 1 total lines across 1 files in 0.00s",
                        FilesProcessed = 1,
                        LinesProcessed = 1,
                        LinesRemoved = 1
                    }),
                    cancellationToken);
            }
            else if (ExitCode == 0)
            {
                // With no log file the child reports that and changes nothing (log_service_manager.rs remove_service_from_logs).
                var noLogFile = !Directory.EnumerateFiles(arguments[1]).Any();
                await File.WriteAllTextAsync(
                    progressPath,
                    JsonSerializer.Serialize(noLogFile
                        ? new LogRemovalProgress
                        {
                            PercentComplete = 100,
                            Status = "completed",
                            StageKey = "signalr.logRemoval.completeNoFiles",
                            Message = "No log files found"
                        }
                        : new LogRemovalProgress
                        {
                            PercentComplete = 100,
                            Status = "completed",
                            StageKey = "signalr.logRemoval.complete",
                            FilesProcessed = 1,
                            LinesProcessed = 3
                        }),
                    cancellationToken);
            }
            else if (FailureMessage is not null)
            {
                // A log file it could not modify: remove_all_log_entries_for_service publishes success false
                // with no record for that file, publish_deleted_files adds an unchanged record for every checked
                // file still missing one, and run replaces the progress with the reason (write_error_progress)
                // before the child exits 1.
                await File.WriteAllTextAsync(
                    start.Environment["LANCACHE_LOG_RESULT"]!,
                    JsonSerializer.Serialize(
                        new NginxPublicationResult(
                            false,
                            check!.Files.Select(file => new NginxPublicationRecord(
                                file.TargetPath,
                                file.OriginalIdentity,
                                null,
                                file.OriginalIdentity,
                                Changed: false,
                                Deleted: false)).ToList()),
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    cancellationToken);
                await File.WriteAllTextAsync(
                    progressPath,
                    JsonSerializer.Serialize(new LogRemovalProgress { Status = "error", Message = FailureMessage }),
                    cancellationToken);
            }

            return new ProcessExecutionResult { ExitCode = ExitCode };
        }
    }

    public class RemovalMessages : DispatchProxy
    {
        public System.Threading.Channels.Channel<Guid> Started { get; } = System.Threading.Channels.Channel.CreateUnbounded<Guid>();
        public ConcurrentDictionary<Guid, TaskCompletionSource> Release { get; } = new();
        public ConcurrentQueue<SignalRNotifications.LogRemovalComplete> Completions { get; } = new();
        public ConcurrentQueue<Guid> Progress { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(ISignalRNotificationService.NotifyAllAsync))
            {
                var eventName = (string)args![0]!;
                var value = args[1]!;
                if (value is SignalRNotifications.LogRemovalComplete completion)
                    Completions.Enqueue(completion);
                if (eventName == "LogRemovalStarted")
                {
                    var id = (Guid)value.GetType().GetProperty("OperationId")!.GetValue(value)!;
                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Release[id] = release;
                    Started.Writer.TryWrite(id);
                    return release.Task;
                }
                if (eventName == "LogRemovalProgress")
                    Progress.Enqueue((Guid)value.GetType().GetProperty("OperationId")!.GetValue(value)!);
                return Task.CompletedTask;
            }
            return targetMethod.ReturnType == typeof(Task) ? Task.CompletedTask : null;
        }
    }

    private sealed class DisposeTrackingCancellationTokenSource : CancellationTokenSource
    {
        public int DisposeCalls { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeCalls++;
            }

            base.Dispose(disposing);
        }
    }
}
