using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// Changing cache delete mode, Status Check resolver mode, a datasource cache size override,
/// metrics interval, metrics game limit, or deleting a saved corruption scan must broadcast a
/// registered SignalR event referenced by the frontend so other open pages refresh.
/// </summary>
public sealed class SettingsChangeBroadcastTests : IDisposable
{
    private readonly string _root;

    public SettingsChangeBroadcastTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"lm-settings-broadcast-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task EverySettingChangeBroadcastsARegisteredAndHandledEventAsync()
    {
        HashSet<string> serverEvents = AdminChangeBroadcastTests.ReadServerEventNames();
        HashSet<string> clientEvents = AdminChangeBroadcastTests.ReadClientEventNames();
        string webSrcRoot = Path.Combine(EndpointAuthorizationHost.FindRepositoryRoot(), "Web", "src");
        string typesFilePath = Path.GetFullPath(Path.Combine(webSrcRoot, "contexts", "SignalRContext", "types.ts"));
        string testDirPrefix = Path.GetFullPath(Path.Combine(webSrcRoot, "test")) + Path.DirectorySeparatorChar;
        List<string> frontendSources = Directory.EnumerateFiles(webSrcRoot, "*.*", SearchOption.AllDirectories)
            .Where(path =>
                (path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase))
                && !path.EndsWith(".test.ts", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".test.tsx", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Path.GetFullPath(path), typesFilePath, StringComparison.OrdinalIgnoreCase)
                && !Path.GetFullPath(path).StartsWith(testDirPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(File.ReadAllText)
            .ToList();

        List<string> failures = new();
        int membersChecked = 0;

        string cachePath = Path.Combine(_root, "alpha", "cache");
        string logPath = Path.Combine(_root, "alpha", "logs");
        Directory.CreateDirectory(cachePath);
        Directory.CreateDirectory(logPath);

        AuthCredentialFormatTests.TempDirPathResolver paths = new(_root);
        StateService stateService = StateTestMethods.CreateStateService(_root);
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = cachePath,
                ["LanCache:DataSources:0:LogPath"] = logPath,
                ["LanCache:DataSources:0:Enabled"] = "true"
            })
            .Build();
        DatasourceService datasourceService = new(
            configuration,
            paths,
            NullLogger<DatasourceService>.Instance);
        DatasourceCapabilityService capabilityService = new(datasourceService);

        // 1. Cache delete mode (PATCH api/system/cache-delete-mode)
        ISignalRNotificationService deleteModeNotifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        RecordingNotificationProxy deleteModeRecorder = (RecordingNotificationProxy)(object)deleteModeNotifications;
        CacheClearingService clearingService = new(
            NullLogger<CacheClearingService>.Instance,
            deleteModeNotifications,
            configuration,
            paths,
            stateService,
            rustProcessHelper: null!,
            datasourceService,
            operationTracker: null!,
            capabilityService,
            operationStateService: null!,
            conflictChecker: null!);
        SystemController systemController = new(
            stateService,
            configuration,
            NullLogger<SystemController>.Instance,
            paths,
            clearingService,
            steamKit2Service: null!,
            datasourceService,
            deleteModeNotifications,
            userPreferencesService: null!,
            capabilityService,
            nginxLogRotationService: null!,
            cacheManagementService: null!,
            dbContextFactory: null!,
            claimWindow: null!);

        membersChecked++;
        IActionResult? deleteModeResult = await InvokeRouteAsync<HttpPatchAttribute>(
            systemController,
            "cache-delete-mode",
            new SetCacheDeleteModeRequest { DeleteMode = CacheDeleteMode.Full });
        OkObjectResult deleteModeOk = Assert.IsType<OkObjectResult>(deleteModeResult);
        Assert.Equal(CacheDeleteMode.Full, Assert.IsType<CacheDeleteModeResponse>(deleteModeOk.Value).DeleteMode);
        Assert.Equal(CacheDeleteMode.Full, stateService.GetCacheDeleteMode());
        Assert.Equal(CacheDeleteMode.Full, clearingService.GetDeleteMode());
        CheckBroadcastAndFrontend(
            "SystemController.SetCacheDeleteMode",
            deleteModeRecorder,
            serverEvents,
            clientEvents,
            frontendSources,
            failures);

        // 2. Status Check resolver mode (POST api/status-check/resolver-mode)
        ISignalRNotificationService resolverNotifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        RecordingNotificationProxy resolverRecorder = (RecordingNotificationProxy)(object)resolverNotifications;
        ICacheDomainsService domainsService = DispatchProxy.Create<ICacheDomainsService, NullReturningProxy>();
        ILancacheServerLocator locator = DispatchProxy.Create<ILancacheServerLocator, NullReturningProxy>();
        ILancacheEnvironmentSource environment = DispatchProxy.Create<ILancacheEnvironmentSource, NullReturningProxy>();
        IContentPathCheckService contentPathCheck = DispatchProxy.Create<IContentPathCheckService, NullReturningProxy>();
        IOptionsMonitor<PrefillNetworkOptions> networkOptions =
            CacheScanGateHarness.CreateProxy<IOptionsMonitor<PrefillNetworkOptions>>((method, _) =>
                method.Name == "get_CurrentValue" ? new PrefillNetworkOptions() : null);
        StatusCheckService statusCheckService = new(
            NullLogger<StatusCheckService>.Instance,
            domainsService,
            locator,
            environment,
            contentPathCheck,
            new UnifiedOperationTracker(new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance),
            resolverNotifications,
            stateService,
            networkOptions);
        await using ServiceProvider statusCheckServices = new ServiceCollection()
            .AddSingleton<IStatusCheckService>(statusCheckService)
            .AddSingleton(domainsService)
            .AddSingleton(resolverNotifications)
            .AddSingleton<ILogger<StatusCheckController>>(NullLogger<StatusCheckController>.Instance)
            .BuildServiceProvider();
        StatusCheckController statusCheckController =
            ActivatorUtilities.CreateInstance<StatusCheckController>(statusCheckServices);

        membersChecked++;
        IActionResult? resolverResult = await InvokeRouteAsync<HttpPostAttribute>(
            statusCheckController,
            "resolver-mode",
            new SetResolverModeRequest { Mode = StatusCheckResolverModes.Bridge });
        OkObjectResult resolverOk = Assert.IsType<OkObjectResult>(resolverResult);
        Assert.Equal(StatusCheckResolverModes.Bridge, Assert.IsType<SetResolverModeResponse>(resolverOk.Value).ResolverMode);
        Assert.Equal(StatusCheckResolverModes.Bridge, statusCheckService.GetResolverMode());
        CheckBroadcastAndFrontend(
            "StatusCheckController.SetResolverMode",
            resolverRecorder,
            serverEvents,
            clientEvents,
            frontendSources,
            failures);

        // 3. Datasource cache size override (PUT api/system/datasources/{datasourceName}/cache-size)
        ISignalRNotificationService cacheSizeNotifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        RecordingNotificationProxy cacheSizeRecorder = (RecordingNotificationProxy)(object)cacheSizeNotifications;
        CacheManagementService cacheManagementService = CacheFileCountContractTests.NewServiceForCountState(
            notifications: cacheSizeNotifications,
            pathResolver: paths,
            stateService: stateService,
            datasourceService: datasourceService);
        IDashboardBatchService batchService = DispatchProxy.Create<IDashboardBatchService, NullReturningProxy>();
        await using ServiceProvider datasourceServices = new ServiceCollection()
            .AddSingleton<IStateService>(stateService)
            .AddSingleton(stateService)
            .AddSingleton(datasourceService)
            .AddSingleton(cacheManagementService)
            .AddSingleton(batchService)
            .AddSingleton(cacheSizeNotifications)
            .AddSingleton<ILogger<DatasourceConfigurationController>>(NullLogger<DatasourceConfigurationController>.Instance)
            .BuildServiceProvider();
        DatasourceConfigurationController datasourceController =
            ActivatorUtilities.CreateInstance<DatasourceConfigurationController>(datasourceServices);

        membersChecked++;
        IActionResult? cacheSizeResult = await InvokeRouteAsync<HttpPutAttribute>(
            datasourceController,
            "{datasourceName}/cache-size",
            "alpha",
            new SetDatasourceCacheSizeRequest { Size = "500g" });
        OkObjectResult cacheSizeOk = Assert.IsType<OkObjectResult>(cacheSizeResult);
        Assert.Equal(536_870_912_000L, Assert.IsType<DatasourceCacheSizeResponse>(cacheSizeOk.Value).CacheSizeOverrideBytes);
        Assert.Equal(536_870_912_000L, stateService.GetDatasourceCacheSizeOverrides()["alpha"]);
        CheckBroadcastAndFrontend(
            "DatasourceConfigurationController.SetCacheSizeAsync",
            cacheSizeRecorder,
            serverEvents,
            clientEvents,
            frontendSources,
            failures);

        // 4 & 5. Metrics update interval and game limit (POST api/metrics/interval, POST api/metrics/game-limit)
        ISignalRNotificationService metricsNotifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        RecordingNotificationProxy metricsRecorder = (RecordingNotificationProxy)(object)metricsNotifications;
        await using ServiceProvider metricsServices = new ServiceCollection()
            .AddSingleton<IStateService>(stateService)
            .AddSingleton(stateService)
            .AddSingleton(metricsNotifications)
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<ILogger<LancacheMetricsService>>(NullLogger<LancacheMetricsService>.Instance)
            .AddSingleton<ILogger<MetricsController>>(NullLogger<MetricsController>.Instance)
            .BuildServiceProvider();
        using LancacheMetricsService metricsService = new(
            metricsServices,
            NullLogger<LancacheMetricsService>.Instance,
            configuration,
            Stopwatch.GetTimestamp,
            () => new DownloadSpeedSnapshot());
        await using ServiceProvider metricsControllerServices = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton(metricsService)
            .AddSingleton<IStateService>(stateService)
            .AddSingleton(stateService)
            .AddSingleton(metricsNotifications)
            .AddSingleton<ILogger<MetricsController>>(NullLogger<MetricsController>.Instance)
            .BuildServiceProvider();
        MetricsController metricsController =
            ActivatorUtilities.CreateInstance<MetricsController>(metricsControllerServices);

        int nextInterval = metricsService.GetUpdateInterval() == 30 ? 15 : 30;
        membersChecked++;
        IActionResult? intervalResult = await InvokeRouteAsync<HttpPostAttribute>(
            metricsController,
            "interval",
            new SetIntervalRequest { Interval = nextInterval });
        OkObjectResult intervalOk = Assert.IsType<OkObjectResult>(intervalResult);
        Assert.Equal(nextInterval, Assert.IsType<MetricsIntervalResponse>(intervalOk.Value).Interval);
        Assert.Equal(nextInterval, metricsService.GetUpdateInterval());
        Assert.Equal(nextInterval, stateService.GetMetricsUpdateInterval());
        CheckBroadcastAndFrontend(
            "MetricsController.SetInterval",
            metricsRecorder,
            serverEvents,
            clientEvents,
            frontendSources,
            failures);

        int nextLimit = stateService.GetTopGameCount() == 200 ? 100 : 200;
        membersChecked++;
        metricsRecorder.Invocations.Clear();
        IActionResult? gameLimitResult = await InvokeRouteAsync<HttpPostAttribute>(
            metricsController,
            "game-limit",
            new SetGameLimitRequest { GameLimit = nextLimit });
        OkObjectResult gameLimitOk = Assert.IsType<OkObjectResult>(gameLimitResult);
        Assert.Equal(nextLimit, Assert.IsType<MetricsGameLimitResponse>(gameLimitOk.Value).GameLimit);
        Assert.Equal(nextLimit, stateService.GetTopGameCount());
        CheckBroadcastAndFrontend(
            "MetricsController.SetGameLimit",
            metricsRecorder,
            serverEvents,
            clientEvents,
            frontendSources,
            failures);

        // 6 & 7. Deleting a historical and a current corruption scan (DELETE api/cache/corruption/history/{scanId:guid})
        await using TestDatabase corruptionDatabase = await TestDatabase.CreateAsync();
        ISignalRNotificationService corruptionNotifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        RecordingNotificationProxy corruptionRecorder = (RecordingNotificationProxy)(object)corruptionNotifications;
        await using CorruptionRemovalContractTests.RemovalRun corruptionFixture = new(
            CorruptionDetectionMethod.Structural,
            notificationService: corruptionNotifications,
            databaseContexts: corruptionDatabase.Factory);
        Guid historicalScanId = Guid.NewGuid();
        corruptionFixture.AddScan(
            historicalScanId,
            CorruptionDetectionMethod.RepeatedMiss,
            DateTime.Parse("2026-07-11T00:00:00Z", null, System.Globalization.DateTimeStyles.AdjustToUniversal));
        await using (LancacheManager.Infrastructure.Data.AppDbContext db = corruptionFixture.Contexts.CreateDbContext())
        {
            db.CachedCorruptionScans.Single(scan => scan.ScanId == historicalScanId).IsCurrent = false;
            await db.SaveChangesAsync();
        }

        membersChecked++;
        corruptionRecorder.Invocations.Clear();
        IActionResult? historicalDeleteResult = await InvokeRouteAsync<HttpDeleteAttribute>(
            corruptionFixture.Controller,
            "corruption/history/{scanId:guid}",
            historicalScanId);
        Assert.IsType<NoContentResult>(historicalDeleteResult);
        await using (LancacheManager.Infrastructure.Data.AppDbContext db = corruptionFixture.Contexts.CreateDbContext())
        {
            Assert.False(db.CachedCorruptionScans.Any(scan => scan.ScanId == historicalScanId));
        }
        CheckBroadcastAndFrontend(
            "CacheController.DeleteCorruptionHistoryAsync (historical)",
            corruptionRecorder,
            serverEvents,
            clientEvents,
            frontendSources,
            failures);

        membersChecked++;
        corruptionRecorder.Invocations.Clear();
        IActionResult? currentDeleteResult = await InvokeRouteAsync<HttpDeleteAttribute>(
            corruptionFixture.Controller,
            "corruption/history/{scanId:guid}",
            corruptionFixture.ScanId);
        Assert.IsType<NoContentResult>(currentDeleteResult);
        await using (LancacheManager.Infrastructure.Data.AppDbContext db = corruptionFixture.Contexts.CreateDbContext())
        {
            Assert.False(db.CachedCorruptionScans.Any(scan => scan.ScanId == corruptionFixture.ScanId));
        }
        CheckBroadcastAndFrontend(
            "CacheController.DeleteCorruptionHistoryAsync (current)",
            corruptionRecorder,
            serverEvents,
            clientEvents,
            frontendSources,
            failures);

        Assert.Equal(7, membersChecked);
        Assert.True(failures.Count == 0, string.Join(" | ", failures));
    }

    private static void CheckBroadcastAndFrontend(
        string actionName,
        RecordingNotificationProxy recorder,
        HashSet<string> serverEvents,
        HashSet<string> clientEvents,
        List<string> frontendSources,
        List<string> failures)
    {
        int failuresBefore = failures.Count;
        AdminChangeBroadcastTests.CheckBroadcast(actionName, recorder, serverEvents, clientEvents, failures);
        if (failures.Count != failuresBefore)
        {
            return;
        }

        foreach (string eventName in recorder.Invocations
            .Select(AdminChangeBroadcastTests.ExtractEventName)
            .OfType<string>())
        {
            string singleQuoted = $"'{eventName}'";
            string doubleQuoted = $"\"{eventName}\"";
            bool referencedInWeb = frontendSources.Any(source =>
                source.Contains(singleQuoted, StringComparison.Ordinal)
                || source.Contains(doubleQuoted, StringComparison.Ordinal));
            if (!referencedInWeb)
            {
                failures.Add(
                    $"{actionName} sent event '{eventName}' with no reference in Web/src outside SignalRContext/types.ts");
            }
        }
    }

    private static async Task<IActionResult?> InvokeRouteAsync<TAttribute>(
        ControllerBase controller,
        string template,
        params object?[] routeAndBodyArgs)
        where TAttribute : HttpMethodAttribute
    {
        MethodInfo method = controller.GetType()
            .GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Single(candidate =>
                candidate.GetCustomAttributes<TAttribute>()
                    .Any(attribute => string.Equals(attribute.Template, template, StringComparison.Ordinal)));

        ParameterInfo[] parameters = method.GetParameters();
        object?[] invokeArgs = new object?[parameters.Length];
        int providedIndex = 0;
        for (int index = 0; index < parameters.Length; index++)
        {
            if (parameters[index].ParameterType == typeof(CancellationToken))
            {
                invokeArgs[index] = default(CancellationToken);
            }
            else
            {
                invokeArgs[index] = routeAndBodyArgs[providedIndex++];
            }
        }

        Assert.Equal(routeAndBodyArgs.Length, providedIndex);

        object? returned;
        try
        {
            returned = method.Invoke(controller, invokeArgs);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }

        if (returned is Task task)
        {
            await task;
            PropertyInfo? resultProperty = task.GetType().GetProperty("Result");
            returned = resultProperty is not null ? resultProperty.GetValue(task) : null;
        }

        if (returned is IActionResult directResult)
        {
            return directResult;
        }

        if (returned is not null
            && returned.GetType().IsGenericType
            && returned.GetType().GetGenericTypeDefinition() == typeof(ActionResult<>))
        {
            return (IActionResult?)returned.GetType().GetProperty("Result")?.GetValue(returned);
        }

        return null;
    }
}
