using System.Reflection;
using System.Text.Json;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheScanGateHarness;
using static LancacheManager.Tests.StalledLogMountBackgroundReadsTests;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// Covers parallel mount checks in <see cref="SystemController.GetConfigAsync"/> and
/// <see cref="SystemController.GetPermissions"/> when both mounts are slow or stalled.
/// </summary>
public sealed class SystemControllerParallelMountStallTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SlowCacheDelay = TimeSpan.FromSeconds(8);

    [Fact]
    public async Task GetConfigAsync_StartsCacheAndLogFallbackAsksTogetherWhenNoDatasourceIsEnabledAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "lm-config-parallel-mounts-" + Guid.NewGuid().ToString("N"));
        IPathResolver folders = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)folders).Root = root;
        Directory.CreateDirectory(folders.GetCacheDirectory());
        Directory.CreateDirectory(folders.GetLogsDirectory());

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:Enabled"] = "false",
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = folders.GetCacheDirectory(),
                ["LanCache:DataSources:0:LogPath"] = folders.GetLogsDirectory(),
                ["LanCache:DataSources:0:Enabled"] = "false"
            })
            .Build();

        using var mountAnswers = new ManualResetEventSlim();
        using var cacheRelease = new ManualResetEventSlim();
        var logsEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IPathResolver paths = CreateProxy<IPathResolver>((method, args) =>
        {
            if (method.Name == nameof(IPathResolver.IsCacheWritable))
            {
                cacheRelease.Wait(SlowCacheDelay);
                return true;
            }

            if (method.Name == nameof(IPathResolver.IsLogsWritable))
            {
                logsEntered.TrySetResult();
                mountAnswers.Wait();
                return true;
            }

            return method.Invoke(folders, args);
        });

        StateService state = CreateStateService(Path.Combine(root, "state"));
        var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
        var capabilities = new DatasourceCapabilityService(datasources);
        var nginx = new NginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            paths);
        var clearing = new CacheClearingService(
            NullLogger<CacheClearingService>.Instance,
            notifications: null!,
            configuration,
            paths,
            state,
            rustProcessHelper: null!,
            datasources,
            operationTracker: null!,
            capabilities,
            operationStateService: null!,
            conflictChecker: null!);
        var cacheManagement = new CacheManagementService(
            configuration,
            NullLogger<CacheManagementService>.Instance,
            paths,
            rustProcessHelper: null!,
            nginx,
            datasources,
            state,
            dbContextFactory: null!,
            gameCacheDetectionService: null!,
            operationTracker: null!,
            notifications: null!,
            envFileReader: null!,
            conflictChecker: null!,
            capabilities,
            Idle(),
            operationStateService: null!,
            logProcessor: null!);
        var controller = new SystemController(
            state,
            configuration,
            NullLogger<SystemController>.Instance,
            paths,
            clearing,
            steamKit2Service: null!,
            datasources,
            notifications: null!,
            userPreferencesService: null!,
            capabilities,
            nginx,
            cacheManagement,
            dbContextFactory: null!,
            claimWindow: null!)
        {
            ControllerContext = InstallSettingPushOrderTests.Caller(InstallSettingPushOrderTests.Admin(), services: null)
        };

        Task<ActionResult<SystemConfigResponse>> request = Task.Run(() => controller.GetConfigAsync(CancellationToken.None));
        try
        {
            Exception? outcome = await Record.ExceptionAsync(() => request.WaitAsync(AnswerWindow));
            ServiceUnavailableException mountError = Assert.IsType<ServiceUnavailableException>(outcome);
            Assert.Equal("errors.logs.mountNotAnswering", mountError.StageKey);
            Assert.True(logsEntered.Task.IsCompleted, "expected the logs write check to start while the cache write check was running");
        }
        finally
        {
            cacheRelease.Set();
            mountAnswers.Set();
            await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(20)));
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GetConfigAsync_GuestCallerSkipsFallbackMountAsksWhenBothMountsAreStalledAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "lm-config-guest-mounts-" + Guid.NewGuid().ToString("N"));
        IPathResolver folders = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)folders).Root = root;
        Directory.CreateDirectory(folders.GetCacheDirectory());
        Directory.CreateDirectory(folders.GetLogsDirectory());

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:Enabled"] = "false",
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = folders.GetCacheDirectory(),
                ["LanCache:DataSources:0:LogPath"] = folders.GetLogsDirectory(),
                ["LanCache:DataSources:0:Enabled"] = "false"
            })
            .Build();

        using var mountAnswers = new ManualResetEventSlim();
        int mountWriteChecks = 0;
        IPathResolver paths = CreateProxy<IPathResolver>((method, args) =>
        {
            if (method.Name is nameof(IPathResolver.IsCacheWritable) or nameof(IPathResolver.IsLogsWritable))
            {
                Interlocked.Increment(ref mountWriteChecks);
                mountAnswers.Wait();
                return true;
            }

            return method.Invoke(folders, args);
        });

        StateService state = CreateStateService(Path.Combine(root, "state"));
        var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
        var capabilities = new DatasourceCapabilityService(datasources);
        var nginx = new NginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            paths);
        var clearing = new CacheClearingService(
            NullLogger<CacheClearingService>.Instance,
            notifications: null!,
            configuration,
            paths,
            state,
            rustProcessHelper: null!,
            datasources,
            operationTracker: null!,
            capabilities,
            operationStateService: null!,
            conflictChecker: null!);
        var cacheManagement = new CacheManagementService(
            configuration,
            NullLogger<CacheManagementService>.Instance,
            paths,
            rustProcessHelper: null!,
            nginx,
            datasources,
            state,
            dbContextFactory: null!,
            gameCacheDetectionService: null!,
            operationTracker: null!,
            notifications: null!,
            envFileReader: null!,
            conflictChecker: null!,
            capabilities,
            Idle(),
            operationStateService: null!,
            logProcessor: null!);
        var controller = new SystemController(
            state,
            configuration,
            NullLogger<SystemController>.Instance,
            paths,
            clearing,
            steamKit2Service: null!,
            datasources,
            notifications: null!,
            userPreferencesService: null!,
            capabilities,
            nginx,
            cacheManagement,
            dbContextFactory: null!,
            claimWindow: null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    Items =
                    {
                        ["Session"] = new UserSession
                        {
                            Id = Guid.NewGuid(),
                            SessionTokenHash = Guid.NewGuid().ToString("N"),
                            SessionType = SessionType.Guest,
                            CreatedAtUtc = DateTime.UtcNow,
                            ExpiresAtUtc = DateTime.UtcNow.AddHours(6),
                            LastSeenAtUtc = DateTime.UtcNow
                        }
                    }
                }
            }
        };

        try
        {
            ActionResult<SystemConfigResponse> reply = await controller
                .GetConfigAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            SystemConfigResponse config = Assert.IsType<SystemConfigResponse>(
                Assert.IsType<OkObjectResult>(reply.Result).Value);
            Assert.False(config.CacheWritable);
            Assert.False(config.LogsWritable);
            Assert.Equal(0, Volatile.Read(ref mountWriteChecks));
        }
        finally
        {
            mountAnswers.Set();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GetPermissions_PropagatesCancellationWhileOtherMountIsAlreadyStalledAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "lm-permissions-cancel-stalled-" + Guid.NewGuid().ToString("N"));
        IPathResolver folders = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)folders).Root = root;
        Directory.CreateDirectory(folders.GetCacheDirectory());
        Directory.CreateDirectory(folders.GetLogsDirectory());

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = folders.GetCacheDirectory(),
                ["LanCache:DataSources:0:LogPath"] = folders.GetLogsDirectory(),
                ["LanCache:DataSources:0:Enabled"] = "false"
            })
            .Build();

        using var cacheAnswers = new ManualResetEventSlim();
        var cacheEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IPathResolver paths = CreateProxy<IPathResolver>((method, args) =>
        {
            if (method.Name == nameof(IPathResolver.IsCacheWritable))
            {
                cacheEntered.TrySetResult();
                cacheAnswers.Wait();
                return true;
            }

            return method.Invoke(folders, args);
        });

        var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
        var controller = new SystemController(
            CreateStateService(Path.Combine(root, "state")),
            configuration,
            NullLogger<SystemController>.Instance,
            paths,
            cacheClearingService: null!,
            steamKit2Service: null!,
            datasources,
            notifications: null!,
            userPreferencesService: null!,
            new DatasourceCapabilityService(datasources),
            nginxLogRotationService: null!,
            cacheManagementService: null!,
            dbContextFactory: null!,
            claimWindow: null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        // Mark the log path as already stalled so logsRead faults immediately with ServiceUnavailableException
        // while cacheRead blocks until the caller cancels.
        var stalledLogMount = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalledLogEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var priorLogRequest = new CancellationTokenSource();
        Task<bool> stalledLog = LogMount.AwaitAsync(() =>
        {
            stalledLogEntered.TrySetResult();
            return stalledLogMount.Task;
        }, folders.GetLogsDirectory(), priorLogRequest.Token);
        await stalledLogEntered.Task.WaitAsync(AnswerWindow);
        await priorLogRequest.CancelAsync();
        await Record.ExceptionAsync(() => stalledLog.WaitAsync(AnswerWindow));

        using var callerCancel = new CancellationTokenSource();
        Task<ActionResult<SystemPermissionsResponse>> request = controller.GetPermissions(callerCancel.Token);
        try
        {
            await cacheEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await callerCancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => request.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            stalledLogMount.TrySetResult(true);
            cacheAnswers.Set();
            await Task.WhenAny(request, Task.Delay(AnswerWindow));
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GetConfigAsync_WithOneStalledAndOneHealthyDatasource_Returns200AndMarksOnlyStalledRowAsync()
    {
        using var scene = new MountScene("alpha", "beta");
        var capabilities = new DatasourceCapabilityService(scene.Datasources);
        var nginx = new NginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            scene.Configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            scene.Paths);
        var clearing = new CacheClearingService(
            NullLogger<CacheClearingService>.Instance,
            notifications: null!,
            scene.Configuration,
            scene.Paths,
            scene.State,
            rustProcessHelper: null!,
            scene.Datasources,
            operationTracker: null!,
            capabilities,
            operationStateService: null!,
            conflictChecker: null!);
        var cacheManagement = new CacheManagementService(
            scene.Configuration,
            NullLogger<CacheManagementService>.Instance,
            scene.Paths,
            rustProcessHelper: null!,
            nginx,
            scene.Datasources,
            scene.State,
            dbContextFactory: null!,
            gameCacheDetectionService: null!,
            operationTracker: null!,
            notifications: null!,
            envFileReader: null!,
            conflictChecker: null!,
            capabilities,
            Idle(),
            operationStateService: null!,
            logProcessor: null!);
        var controller = new SystemController(
            scene.State,
            scene.Configuration,
            NullLogger<SystemController>.Instance,
            scene.Paths,
            clearing,
            steamKit2Service: null!,
            scene.Datasources,
            notifications: null!,
            userPreferencesService: null!,
            capabilities,
            nginx,
            cacheManagement,
            dbContextFactory: null!,
            claimWindow: null!)
        {
            ControllerContext = InstallSettingPushOrderTests.Caller(InstallSettingPushOrderTests.Admin(), services: null)
        };

        scene.HoldListing("alpha");
        try
        {
            ActionResult<SystemConfigResponse> reply = await controller
                .GetConfigAsync(CancellationToken.None)
                .WaitAsync(AnswerWindow);
            OkObjectResult ok = Assert.IsType<OkObjectResult>(reply.Result);
            SystemConfigResponse config = Assert.IsType<SystemConfigResponse>(ok.Value);
            Assert.Equal(2, config.DataSources.Count);

            DatasourceInfoDto stalled = config.DataSources[0];
            DatasourceInfoDto healthy = config.DataSources[1];
            Assert.Equal("alpha", stalled.Name);
            Assert.Equal("beta", healthy.Name);

            Assert.False(stalled.CanMapLogicalObjects);
            Assert.True(stalled.CanClearWholeCacheRoot);
            Assert.Equal("unknown", stalled.CacheKeyScheme);
            Assert.Null(stalled.CapabilityDenialReason);
            Assert.False(stalled.NginxReopenAvailable);
            Assert.Equal(NginxReopenRequirement.Unknown, stalled.NginxReopenRequirement);
            Assert.False(stalled.NginxReopenCheckOnAction);
            Assert.Null(stalled.NginxReopenHint);

            Assert.True(healthy.CanMapLogicalObjects);
            Assert.True(healthy.CanClearWholeCacheRoot);
            Assert.Equal("monolithic", healthy.CacheKeyScheme);
            Assert.Null(healthy.CapabilityDenialReason);

            var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            JsonElement wire = JsonSerializer.SerializeToElement(config, jsonOptions);
            JsonElement rows = wire.GetProperty("dataSources");
            Assert.True(
                rows[0].TryGetProperty("logsNotAnswering", out JsonElement stalledFlag) && stalledFlag.GetBoolean(),
                "expected stalled datasource row to serialize logsNotAnswering=true");
            Assert.True(
                rows[1].TryGetProperty("logsNotAnswering", out JsonElement healthyFlag) && !healthyFlag.GetBoolean(),
                "expected healthy datasource row to serialize logsNotAnswering=false");
        }
        finally
        {
            scene.MountAnswers();
            await scene.UnansweredReadsEndAsync().WaitAsync(AnswerWindow);
        }
    }
}
