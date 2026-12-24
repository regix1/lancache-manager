using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Services.Scheduling;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A schedule setting that did not reach disk is answered 503, which tells the person the change did not take. The
/// running service must then keep the value it had, on both schedule loops, or it runs with a setting that the next
/// restart takes back.
/// </summary>
public sealed class FailedSaveKeepsRunningScheduleTests
{
    private const string Detection = "gameDetection";
    private const string DepotMapping = "depotMapping";

    private sealed record Setter(string Name, Action<ServiceScheduleRegistry, string, Running> Change);

    private sealed record Running(double IntervalHours, bool RunOnStartup, NotificationMode Mode, string? Expression);

    private static readonly CustomSchedule Nightly = new() { Expression = "0 2 * * *", TimeZoneId = "UTC" };

    private static readonly Setter[] Setters =
    [
        new("SetInterval", (schedules, key, _) => schedules.SetInterval(key, 5)),
        new("SetRunOnStartup", (schedules, key, before) => schedules.SetRunOnStartup(key, !before.RunOnStartup)),
        new("SetNotificationMode", (schedules, key, _) => schedules.SetNotificationMode(key, NotificationMode.Silent)),
        new("SetCustomSchedule", (schedules, key, _) => schedules.SetCustomSchedule(key, Nightly))
    ];

    [Fact]
    public void ASettingWhoseSaveFails_LeavesTheRunningServiceAsItWas()
    {
        var changed = new List<string>();
        foreach (Setter setter in Setters)
        {
            foreach (string key in new[] { Detection, DepotMapping })
            {
                using var scene = new Scene();
                Running before = scene.RunningValues(key);

                scene.State.FailWrites = true;
                Assert.Throws<ServiceUnavailableException>(() => setter.Change(scene.Schedules, key, before));
                Running afterFailure = scene.RunningValues(key);
                if (afterFailure != before)
                {
                    changed.Add($"{setter.Name}({key}): {before} became {afterFailure}");
                }

                scene.State.FailWrites = false;
                setter.Change(scene.Schedules, key, before);
                Assert.NotEqual(before, scene.RunningValues(key));
            }
        }

        Assert.True(changed.Count == 0,
            "the save failed with 503, but the running service already has the change: " + string.Join("; ", changed));
    }

    [Fact]
    public void ClearingACustomScheduleWhoseSaveFails_KeepsTheScheduleRunning()
    {
        foreach (string key in new[] { Detection, DepotMapping })
        {
            using var scene = new Scene();
            scene.Schedules.SetCustomSchedule(key, Nightly);

            scene.State.FailWrites = true;
            Assert.Throws<ServiceUnavailableException>(() => scene.Schedules.SetCustomSchedule(key, null));

            Assert.Equal(Nightly.Expression, scene.RunningValues(key).Expression);
        }
    }

    [Fact]
    public void AResetWhoseSaveFails_LeavesEachSettingRunningWithItsStoredValue()
    {
        var wrong = new List<string>();
        for (int landedWrites = 0; landedWrites < 10; landedWrites++)
        {
            using var scene = new Scene();
            Running detectionDefaults = scene.RunningValues(Detection);
            Running mappingDefaults = scene.RunningValues(DepotMapping);
            foreach ((string key, Running defaults) in new[] { (Detection, detectionDefaults), (DepotMapping, mappingDefaults) })
            {
                foreach (Setter setter in Setters)
                {
                    setter.Change(scene.Schedules, key, defaults);
                }
            }

            int writes = 0;
            scene.State.BeforeWrite = () => scene.State.FailWrites = ++writes > landedWrites;
            Assert.Throws<ServiceUnavailableException>(() => scene.Schedules.ResetToDefaults());

            foreach ((string key, Running defaults) in new[] { (Detection, detectionDefaults), (DepotMapping, mappingDefaults) })
            {
                Running running = scene.RunningValues(key);
                Running stored = new(
                    scene.State.GetServiceInterval(key) ?? defaults.IntervalHours,
                    scene.State.GetServiceRunOnStartup(key) ?? defaults.RunOnStartup,
                    scene.State.GetServiceNotificationMode(key) ?? defaults.Mode,
                    scene.State.GetServiceCustomSchedule(key)?.Expression);
                if (running != stored)
                {
                    wrong.Add($"after {landedWrites} saved write(s) {key} runs with {running}, stored is {stored}");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public void AScanModeWhoseSaveFails_LeavesTheRunningModeAsItWas()
    {
        using var scene = new Scene();
        scene.Mapping.CrawlIncrementalMode = "hybrid";

        scene.State.FailWrites = true;
        Assert.Throws<ServiceUnavailableException>(() => scene.Mapping.CrawlIncrementalMode = true);

        Assert.Equal("hybrid", scene.Mapping.CrawlIncrementalMode);
        Assert.Equal("hybrid", scene.State.GetCrawlIncrementalMode().ToString());
    }

    [Fact]
    public void AnIntervalTooLargeForATimeSpan_ThrowsAndStoresNothing()
    {
        using var scene = new Scene();
        double before = scene.RunningValues(Detection).IntervalHours;

        ValidationException refusal = Assert.Throws<ValidationException>(() => scene.Schedules.SetInterval(Detection, 1e300));
        Assert.Contains("8760", refusal.Message, StringComparison.Ordinal);

        Assert.Null(scene.State.GetServiceInterval(Detection));
        Assert.Equal(before, scene.RunningValues(Detection).IntervalHours);
    }

    [Fact]
    public async Task EpicIntervalRoute_PersistsAcrossRestartAndReturnsNotFoundWhenUnregisteredAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "epic-interval-restart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            AuthCredentialFormatTests.TempDirPathResolver paths = new(root);
            ApiKeyService keys = new(NullLogger<ApiKeyService>.Instance, new ConfigurationBuilder().Build(), paths);
            SecureStateEncryptionService encryption = new(
                DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "keys"))),
                keys,
                NullLogger<SecureStateEncryptionService>.Instance);
            EpicAuthStorageService storage = new(NullLogger<EpicAuthStorageService>.Instance, paths, encryption);
            ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
            UnifiedOperationTracker tracker = new(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            using ServiceProvider scopeServices = new ServiceCollection().BuildServiceProvider();
            using HttpClient http = new();
            EpicApiDirectClient client = new(http, NullLogger<EpicApiDirectClient>.Instance);
            StateService firstState = StateTestMethods.CreateStateService(root);
            using EpicMappingService firstEpic = new(
                NullLogger<EpicMappingService>.Instance,
                client,
                storage,
                notifications,
                new ThrowingDbContextFactory(),
                tracker,
                scopeServices.GetRequiredService<IServiceScopeFactory>(),
                firstState);
            ServiceScheduleRegistry unregistered = new(
                [],
                firstState,
                notifications,
                ScheduleExecutionTestService.Create());
            ServiceScheduleRegistry registered = new(
                [firstEpic],
                firstState,
                notifications,
                ScheduleExecutionTestService.Create());

            MethodInfo action = typeof(EpicGameMappingController).GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .Single(method => method.GetCustomAttribute<HttpPutAttribute>()?.Template == "schedule/interval");

            static async Task<ActionResult<EpicScheduleIntervalResponse>> CallAsync(
                MethodInfo action,
                EpicMappingService epic,
                IServiceScheduleRegistry schedules,
                double hours)
            {
                using ServiceProvider di = new ServiceCollection()
                    .AddSingleton(epic)
                    .AddSingleton(schedules)
                    .AddSingleton<ILogger<EpicGameMappingController>>(NullLogger<EpicGameMappingController>.Instance)
                    .BuildServiceProvider();
                EpicGameMappingController controller = ActivatorUtilities.CreateInstance<EpicGameMappingController>(di);
                object? returned = action.Invoke(controller, [hours]);
                if (returned is Task<ActionResult<EpicScheduleIntervalResponse>> pending)
                {
                    return await pending;
                }
                return Assert.IsType<ActionResult<EpicScheduleIntervalResponse>>(returned);
            }

            ActionResult<EpicScheduleIntervalResponse> missing = await CallAsync(action, firstEpic, unregistered, 6d);
            Assert.IsType<NotFoundObjectResult>(missing.Result);

            ActionResult<EpicScheduleIntervalResponse> saved = await CallAsync(action, firstEpic, registered, 6d);
            OkObjectResult ok = Assert.IsType<OkObjectResult>(saved.Result);
            Assert.Equal(6d, Assert.IsType<EpicScheduleIntervalResponse>(ok.Value).IntervalHours);

            StateService restartedState = StateTestMethods.CreateStateService(root);
            using EpicMappingService restartedEpic = new(
                NullLogger<EpicMappingService>.Instance,
                client,
                storage,
                notifications,
                new ThrowingDbContextFactory(),
                tracker,
                scopeServices.GetRequiredService<IServiceScopeFactory>(),
                restartedState);

            Assert.Equal(6d, restartedEpic.GetScheduleStatus().RefreshIntervalHours);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class Scene : IDisposable
    {
        private readonly IntegrationFixture _fixture = new();
        private readonly GameDetectionService _detection;

        public Scene()
        {
            _detection = new GameDetectionService(
                detectionService: null!,
                State,
                pathResolver: null!,
                scopeFactory: null!,
                cacheReconciliationService: null!,
                operationQueue: null!,
                NullLogger<GameDetectionService>.Instance,
                new ConfigurationBuilder().Build());
            Mapping = new SteamKit2Service(
                NullLogger<SteamKit2Service>.Instance,
                scopeFactory: null!,
                steamService: null!,
                picsDataService: null!,
                State,
                httpClientFactory: null!,
                notifications: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                steamWebApiService: null!,
                _fixture.Storage,
                operationTracker: null!,
                prefillCache: null!);
            Schedules = new ServiceScheduleRegistry(
                [_detection, Mapping],
                State,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                ScheduleExecutionTestService.Create());
        }

        public ScheduledPrefillServiceTests.TestStateService State => _fixture.State;
        public SteamKit2Service Mapping { get; }
        public ServiceScheduleRegistry Schedules { get; }

        public Running RunningValues(string key)
        {
            ServiceScheduleInfo row = Schedules.Get(key)!;
            return new Running(row.IntervalHours, row.RunOnStartup, row.NotificationMode, row.CustomSchedule?.Expression);
        }

        public void Dispose()
        {
            State.BeforeWrite = null;
            _detection.Dispose();
            Mapping.Dispose();
            _fixture.Dispose();
        }
    }
}
