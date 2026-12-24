using System.Runtime.CompilerServices;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CanceledClearCacheScanTests;
using static LancacheManager.Tests.StalledLogMountBackgroundReadsTests;

namespace LancacheManager.Tests;

/// <summary>
/// A background cache clear holds the Bulk conflict hold until its code ends. A stalled cache mount
/// must end the clear through <see cref="LogMount"/> with a cache-mount failure and release the Bulk
/// hold, instead of walking into bare cache-folder calls that block forever.
/// </summary>
public sealed class CacheClearingStalledCacheMountTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task StartCacheClear_FailsAndReleasesBulkHoldWhenCacheMountStopsAnsweringAsync()
    {
        await using ForceStoppedOwnerHost host = await ForceStoppedOwnerHost.CreateAsync();
        DatasourceService datasources = host.Services.GetRequiredService<DatasourceService>();
        string cachePath = Assert.Single(datasources.GetDatasources()).CachePath;
        CacheClearingService clearing = host.Create<CacheClearingService>();

        var mount = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var priorRequest = new CancellationTokenSource();
        Task<bool> stalledAsk = LogMount.AwaitAsync(() =>
        {
            blocked.TrySetResult();
            return mount.Task;
        }, cachePath, priorRequest.Token);
        await blocked.Task.WaitAsync(AnswerWindow);
        await priorRequest.CancelAsync();
        await Record.ExceptionAsync(() => stalledAsk.WaitAsync(AnswerWindow));

        try
        {
            Guid operationId = Assert.IsType<Guid>(await clearing.StartCacheClearAsync());
            DateTime deadline = DateTime.UtcNow + AnswerWindow;
            OperationInfo? operation = null;
            while (DateTime.UtcNow < deadline)
            {
                operation = host.Tracker.GetOperation(operationId);
                if (operation?.Status.IsTerminal() == true)
                {
                    break;
                }
                await Task.Delay(25);
            }

            Assert.NotNull(operation);
            Assert.Equal(OperationStatus.Failed, operation.Status);
            Assert.Equal("errors.cache.mountNotAnswering", operation.Message);
            Assert.NotNull(operation.FailureReason);
            Assert.Equal("errors.cache.mountNotAnswering", operation.FailureReason.StageKey);
            string stalledPath = Assert.IsType<string>(operation.FailureReason.Context["path"]);
            Assert.Equal(cachePath, stalledPath);

            OperationConflictResponse? conflictAfter = null;
            while (DateTime.UtcNow < deadline)
            {
                conflictAfter = await host.Checker.CheckAsync(
                    OperationType.CacheClearing,
                    ConflictScope.Bulk(),
                    CancellationToken.None);
                if (conflictAfter is null)
                {
                    break;
                }
                await Task.Delay(25);
            }

            Assert.Null(conflictAfter);
        }
        finally
        {
            mount.TrySetResult(true);
        }
    }

    [Fact]
    public async Task CanceledClearWithBlockedLogFolder_RepairRequeriesSchemeAndEvictsDownloadAsync()
    {
        string root = NewRoot("requery");
        Directory.CreateDirectory(root);
        try
        {
            await using OperationRepairTests.DispatchHarness harness = await CreateClearHarnessAsync(root);
            await SeedDownloadAsync(harness);
            ResolvedDatasource unmapped = harness.Datasources.GetDatasource(ClearedDatasource)!;
            await File.WriteAllTextAsync(Path.Combine(unmapped.LogPath, "access.log"), "GET /file HTTP/1.1\n");
            ClearRoute route = await ClearRoute.CreateAsync(harness);
            var releaseCleaner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            route.Cleaner.HeldPastCancel = releaseCleaner;
            TaskCompletionSource<bool> mount = await StalledCacheMountReasonTests.StallAsync(unmapped.LogPath);
            try
            {
                Guid operationId = Assert.IsType<Guid>(await route.StartAsync(ClearedDatasource));
                route.Notifications.ReleaseBlockedSend();
                await route.Cleaner.Running.Task.WaitAsync(TimeSpan.FromSeconds(10));

                await route.CancelAsync(operationId);
                mount.TrySetResult(true);
                await MountScene.UnansweredReadsEndAsync(unmapped.LogPath).WaitAsync(AnswerWindow);
                releaseCleaner.TrySetResult();

                OperationInfo? ended = await StalledCacheMountReasonTests.EndedAsync(
                    harness.Repairs.Tracker,
                    operationId,
                    TimeSpan.FromSeconds(10));
                Assert.Equal(OperationStatus.Canceled, ended?.Status);

                await harness.WaitForCompletedAsync(operationId);
                await using AppDbContext check = harness.CreateContext();
                Assert.True((await check.Downloads.SingleAsync()).IsEvicted);
            }
            finally
            {
                releaseCleaner.TrySetResult();
                mount.TrySetResult(true);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CanceledClearWithLogFolderBlockedUntilFailure_FailsWithMountKeyAndRetryEvictsDownloadAsync()
    {
        string root = NewRoot("retry-key");
        Directory.CreateDirectory(root);
        try
        {
            await using OperationRepairTests.DispatchHarness harness = await CreateClearHarnessAsync(root);
            await SeedDownloadAsync(harness);
            ResolvedDatasource unmapped = harness.Datasources.GetDatasource(ClearedDatasource)!;
            await File.WriteAllTextAsync(Path.Combine(unmapped.LogPath, "access.log"), "GET /file HTTP/1.1\n");
            ClearRoute route = await ClearRoute.CreateAsync(harness);
            route.Cleaner.HeldUntilCanceled = true;
            TaskCompletionSource<bool> mount = await StalledCacheMountReasonTests.StallAsync(unmapped.LogPath);
            try
            {
                Guid operationId = Assert.IsType<Guid>(await route.StartAsync(ClearedDatasource));
                route.Notifications.ReleaseBlockedSend();
                await route.Cleaner.Running.Task.WaitAsync(TimeSpan.FromSeconds(10));

                await route.CancelAsync(operationId);
                await OperationRepairTests.WaitForAsync(
                    () => harness.Repairs.Tracker.GetOperation(operationId)?.RepairError is not null);
                Assert.Equal(
                    "errors.logs.mountNotAnswering",
                    harness.Repairs.Tracker.GetOperation(operationId)!.RepairError);

                mount.TrySetResult(true);
                await MountScene.UnansweredReadsEndAsync(unmapped.LogPath).WaitAsync(AnswerWindow);

                Assert.True(await harness.Owner.RetryRepairAsync(operationId));
                await harness.WaitForCompletedAsync(operationId);
                await using AppDbContext check = harness.CreateContext();
                Assert.True((await check.Downloads.SingleAsync()).IsEvicted);
            }
            finally
            {
                mount.TrySetResult(true);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CompletedClearWithBlockedLogFolder_CompletesAndEvictsDownloadAsync()
    {
        string root = NewRoot("completed-blocked");
        Directory.CreateDirectory(root);
        try
        {
            await using OperationRepairTests.DispatchHarness harness = await CreateClearHarnessAsync(root);
            await SeedDownloadAsync(harness);
            ResolvedDatasource unmapped = harness.Datasources.GetDatasource(ClearedDatasource)!;
            await File.WriteAllTextAsync(Path.Combine(unmapped.LogPath, "access.log"), "GET /file HTTP/1.1\n");
            ClearRoute route = await ClearRoute.CreateAsync(harness);
            TaskCompletionSource<bool> mount = await StalledCacheMountReasonTests.StallAsync(unmapped.LogPath);
            try
            {
                Guid operationId = Assert.IsType<Guid>(await route.StartAsync(ClearedDatasource));
                route.Notifications.ReleaseBlockedSend();
                OperationStatus ended = await route.WaitForEndAsync(operationId);
                Assert.Equal(OperationStatus.Completed, ended);
                await using AppDbContext check = harness.CreateContext();
                Assert.True((await check.Downloads.SingleAsync()).IsEvicted);
            }
            finally
            {
                mount.TrySetResult(true);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ClearAllAndClearOne_StartAndEndWellWhileLogFolderHangsAsync()
    {
        string root = NewRoot("log-hangs");
        Directory.CreateDirectory(root);
        try
        {
            await using OperationRepairTests.DispatchHarness harness = await CreateClearHarnessAsync(root);
            ResolvedDatasource unmapped = harness.Datasources.GetDatasource(ClearedDatasource)!;
            ClearRoute route = await ClearRoute.CreateAsync(harness);
            TaskCompletionSource<bool> mount = await StalledCacheMountReasonTests.StallAsync(unmapped.LogPath);
            try
            {
                Guid clearOneId = Assert.IsType<Guid>(await route.StartAsync(ClearedDatasource));
                route.Notifications.ReleaseBlockedSend();
                Assert.Equal(OperationStatus.Completed, await route.WaitForEndAsync(clearOneId));

                Guid clearAllId = Assert.IsType<Guid>(await route.StartAsync(datasource: null));
                route.Notifications.ReleaseBlockedSend();
                Assert.Equal(OperationStatus.Completed, await route.WaitForEndAsync(clearAllId));
            }
            finally
            {
                mount.TrySetResult(true);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ClearAll_StartsWhileDisabledDatasourceCacheFolderHangsAsync()
    {
        await using ForceStoppedOwnerHost host = await ForceStoppedOwnerHost.CreateAsync();
        using var scene = new MountScene("alpha", "disabled");
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = scene.Datasource("alpha").CachePath,
                ["LanCache:DataSources:0:LogPath"] = scene.Datasource("alpha").LogPath,
                ["LanCache:DataSources:0:Enabled"] = "true",
                ["LanCache:DataSources:0:SchemeOverride"] = DatasourceSchemeOverrideValues.Monolithic,
                ["LanCache:DataSources:1:Name"] = "disabled",
                ["LanCache:DataSources:1:CachePath"] = scene.Datasource("disabled").CachePath,
                ["LanCache:DataSources:1:LogPath"] = scene.Datasource("disabled").LogPath,
                ["LanCache:DataSources:1:Enabled"] = "false",
                ["LanCache:DataSources:1:SchemeOverride"] = DatasourceSchemeOverrideValues.Monolithic
            })
            .Build();
        var datasources = new DatasourceService(configuration, scene.Paths, NullLogger<DatasourceService>.Instance);
        CacheController controller = CreateController(host, scene, datasources);
        TaskCompletionSource<bool> mount = await StalledCacheMountReasonTests.StallAsync(scene.Datasource("disabled").CachePath);
        try
        {
            IActionResult answer = await controller.ClearAllCacheAsync();
            Assert.IsType<AcceptedResult>(answer);
            CacheOperationResponse body = Assert.IsType<CacheOperationResponse>(((AcceptedResult)answer).Value);
            OperationInfo? ended = await StalledCacheMountReasonTests.EndedAsync(
                host.Tracker,
                Assert.IsType<Guid>(body.OperationId),
                AnswerWindow);
            Assert.NotNull(ended);
            Assert.True(ended.Status.IsTerminal());
        }
        finally
        {
            mount.TrySetResult(true);
        }
    }

    [Fact]
    public async Task ClearAllAndClearOne_RefuseWith503NamingFolderWhenEnabledCacheFolderHangsAsync()
    {
        await using ForceStoppedOwnerHost host = await ForceStoppedOwnerHost.CreateAsync();
        using var scene = new MountScene("alpha");
        CacheController controller = CreateController(host, scene, scene.Datasources);
        string cachePath = scene.Datasource("alpha").CachePath;
        TaskCompletionSource<bool> mount = await StalledCacheMountReasonTests.StallAsync(cachePath);
        try
        {
            ServiceUnavailableException allError = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => controller.ClearAllCacheAsync());
            Assert.Equal("errors.cache.mountNotAnswering", allError.StageKey);
            Assert.Equal(cachePath, allError.Context?["path"]);

            ServiceUnavailableException oneError = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => controller.ClearDatasourceCacheAsync("alpha"));
            Assert.Equal("errors.cache.mountNotAnswering", oneError.StageKey);
            Assert.Equal(cachePath, oneError.Context?["path"]);

            Assert.Empty(host.Tracker.GetActiveOperations());
            Assert.Empty(host.Tracker.GetWaitingOperations());
        }
        finally
        {
            mount.TrySetResult(true);
        }
    }

    [Fact]
    public async Task StartCacheClear_CanceledWhileWaitingAtFirstFolderCheck_EndsCanceledAsync()
    {
        await using ForceStoppedOwnerHost host = await ForceStoppedOwnerHost.CreateAsync();
        using var scene = new MountScene("alpha");
        CacheClearingService clearing = host.Create<CacheClearingService>(scene.Paths, scene.Datasources);
        scene.HoldWriteChecks(scene.Datasource("alpha").CachePath);
        try
        {
            Guid operationId = Assert.IsType<Guid>(await clearing.StartCacheClearAsync("alpha"));
            await scene.WaitingWriteChecks.ReadAsync().AsTask().WaitAsync(AnswerWindow);

            host.Tracker.CancelOperation(operationId);

            OperationInfo? ended = await StalledCacheMountReasonTests.EndedAsync(host.Tracker, operationId, AnswerWindow);
            Assert.Equal(OperationStatus.Canceled, ended?.Status);
        }
        finally
        {
            scene.MountAnswers();
        }
    }

    [Fact]
    public async Task StartCacheClear_CanceledWhileSecondFolderWaitsAndFirstRefuses_EndsCanceledAsync()
    {
        await using ForceStoppedOwnerHost host = await ForceStoppedOwnerHost.CreateAsync();
        using var scene = new MountScene("alpha", "beta");
        CacheClearingService clearing = host.Create<CacheClearingService>(scene.Paths, scene.Datasources);
        scene.HoldWriteChecks(scene.Datasource("beta").CachePath);
        TaskCompletionSource<bool> mount = await StalledCacheMountReasonTests.StallAsync(scene.Datasource("alpha").CachePath);
        try
        {
            Guid operationId = Assert.IsType<Guid>(await clearing.StartCacheClearAsync());
            await scene.WaitingWriteChecks.ReadAsync().AsTask().WaitAsync(AnswerWindow);

            host.Tracker.CancelOperation(operationId);

            OperationInfo? ended = await StalledCacheMountReasonTests.EndedAsync(host.Tracker, operationId, AnswerWindow);
            Assert.Equal(OperationStatus.Canceled, ended?.Status);
        }
        finally
        {
            scene.MountAnswers();
            mount.TrySetResult(true);
        }
    }

    [Fact]
    public async Task StartCacheClear_CanceledAfterFirstDatasourceDirectoryCheck_AsksNoFurtherDatasourceAsync()
    {
        await using ForceStoppedOwnerHost host = await ForceStoppedOwnerHost.CreateAsync();
        using var scene = new MountScene("alpha", "beta");
        var logger = new CapturingLogger<CacheClearingService>();
        logger.OnLogged = entry =>
        {
            if (entry.Message.Contains("Datasource alpha:", StringComparison.Ordinal))
            {
                OperationInfo running = host.Tracker.GetActiveOperations(OperationType.CacheClearing).Single();
                host.Tracker.CancelOperation(running.Id);
            }
        };
        CacheClearingService clearing = host.Create<CacheClearingService>(scene.Paths, scene.Datasources, logger);

        Guid operationId = Assert.IsType<Guid>(await clearing.StartCacheClearAsync());

        OperationInfo? ended = await StalledCacheMountReasonTests.EndedAsync(
            host.Tracker,
            operationId,
            TimeSpan.FromSeconds(10));
        Assert.Equal(OperationStatus.Canceled, ended?.Status);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("Datasource alpha:", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("Datasource beta:", StringComparison.Ordinal));
    }

    private static async Task<OperationRepairTests.DispatchHarness> CreateClearHarnessAsync(string root)
    {
        OperationRepairTests.DispatchHarness? created = null;
        created = await OperationRepairTests.DispatchHarness.CreateAsync(
            root,
            unmappedDatasource: true,
            registrations: services =>
                services.AddSingleton<CacheReconciliationService>(resolver =>
                    new CacheClearReconciliation(
                        resolver,
                        created!.Configuration,
                        created.Datasources,
                        created.State,
                        created.Notifications,
                        tracker: null!,
                        rust: null!,
                        created.Paths,
                        resolver.GetRequiredService<GameCacheDetectionService>(),
                        created.Repairs.Lifetime,
                        created.Capabilities)));
        return created;
    }

    private static async Task SeedDownloadAsync(OperationRepairTests.DispatchHarness harness)
    {
        await using AppDbContext seed = harness.CreateContext();
        seed.Downloads.Add(OperationRepairTests.ClearDownload(
            ClearedDatasource,
            DateTime.UtcNow.AddMinutes(-4),
            1024));
        await seed.SaveChangesAsync();
    }

    private static CacheController CreateController(
        ForceStoppedOwnerHost host,
        MountScene scene,
        DatasourceService datasources)
    {
        OperationStateService owner = host.Services.GetRequiredService<OperationStateService>();
        var management = (CacheManagementService)RuntimeHelpers.GetUninitializedObject(typeof(CacheManagementService));
        CacheScanGateHarness.SetField(management, "_operationStateService", owner);
        CacheScanGateHarness.SetField(management, "_logger", NullLogger<CacheManagementService>.Instance);
        return new CacheController(
            cacheService: management,
            cacheClearingService: host.Create<CacheClearingService>(scene.Paths, datasources),
            corruptionDetectionService: null!,
            logger: NullLogger<CacheController>.Instance,
            pathResolver: scene.Paths,
            notifications: (ISignalRNotificationService)host.Notifications,
            rustProcessHelper: null!,
            nginxLogRotationService: null!,
            operationTracker: host.Tracker,
            datasourceService: datasources,
            dbContextFactory: null!,
            reconciliationService: null!,
            conflictChecker: host.Checker,
            operationQueue: host.Queue,
            capabilityService: new DatasourceCapabilityService(datasources),
            cacheScanGate: CacheScanGateHarness.Idle(),
            cacheSizeScan: null!,
            operationStateService: owner,
            stateService: host.Services.GetRequiredService<IStateService>(),
            services: host.Services)
        {
            ControllerContext = InstallSettingPushOrderTests.Caller(InstallSettingPushOrderTests.Admin(), host.Services)
        };
    }
}
