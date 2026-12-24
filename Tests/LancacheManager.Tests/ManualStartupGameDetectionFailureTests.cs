using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// When a person clicks Run Now before GameDetectionService starts and the startup pass claims that queued Manual run,
/// a missing detector binary or an exception inside OnStartupAsync must fail the Manual run instead of reporting it as
/// a succeeded run.
/// </summary>
[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class ManualStartupGameDetectionFailureTests
{
    private enum StartupFailureCase
    {
        MissingDetectorBinary,
        StartupScanThrows
    }

    [Fact]
    public async Task ManualRunNowTakenAtStartupReportsFailureInsteadOfSuccessAsync()
    {
        var wrong = new List<string>();

        foreach (var failureCase in Enum.GetValues<StartupFailureCase>())
        {
            var root = Path.Combine(Path.GetTempPath(), "lm-manual-startup-detect-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var previousGate = ScheduledServiceBase.ScheduleRunGate;
            var previousWait = ScheduledServiceBase.WaitForDownloadAnswer;
            try
            {
                var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
                ((PathResolverProxy)(object)paths).Root = root;
                if (failureCase == StartupFailureCase.StartupScanThrows)
                {
                    var detectorBinary = paths.GetRustGameDetectorPath();
                    Directory.CreateDirectory(Path.GetDirectoryName(detectorBinary)!);
                    await File.WriteAllTextAsync(detectorBinary, string.Empty);
                }

                var state = StateTestMethods.CreateStateService(Path.Combine(root, "state"));
                state.SetSetupCompleted(true);
                state.SetHasProcessedLogs(true);
                state.SetServiceRunOnStartup("gameDetection", true);

                var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
                    .UseInMemoryDatabase("manual-startup-detect-" + Guid.NewGuid().ToString("N"))
                    .Options;
                var services = new ServiceCollection();
                services.AddScoped<AppDbContext>(_ =>
                    failureCase == StartupFailureCase.StartupScanThrows
                        ? throw new InvalidOperationException("Database unavailable during manual startup detection")
                        : new AppDbContext(dbOptions));
                await using var container = services.BuildServiceProvider();

                var reconciliation = (CacheReconciliationService)System.Runtime.CompilerServices.RuntimeHelpers
                    .GetUninitializedObject(typeof(CacheReconciliationService));
                var firstScanComplete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                firstScanComplete.TrySetResult(true);
                typeof(CacheReconciliationService)
                    .GetField("_firstStartupScanComplete", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(reconciliation, firstScanComplete);

                var tracker = new UnifiedOperationTracker(
                    new ProcessManager(NullLogger<ProcessManager>.Instance),
                    NullLogger<UnifiedOperationTracker>.Instance);
                var queue = new OperationWaitlistService(
                    tracker,
                    OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
                    NullLogger<OperationWaitlistService>.Instance);

                using var detectionService = new GameDetectionService(
                    detectionService: null!,
                    state,
                    paths,
                    container.GetRequiredService<IServiceScopeFactory>(),
                    reconciliation,
                    queue,
                    NullLogger<GameDetectionService>.Instance,
                    new ConfigurationBuilder().Build());

                ScheduledRunCompleteEvent? completed = null;
                var notifications = DispatchProxy.Create<ISignalRNotificationService, CacheScanDetectionPhaseTests.RecordingNotifications>();
                ((CacheScanDetectionPhaseTests.RecordingNotifications)(object)notifications).OnSent = (_, value) =>
                {
                    if (value is ScheduledRunCompleteEvent runComplete && runComplete.ServiceKey == "gameDetection")
                    {
                        completed = runComplete;
                    }
                };

                var startupPassEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var sawStartupStart = false;
                void OnStateChanged(string key)
                {
                    if (key != "gameDetection")
                    {
                        return;
                    }
                    if (detectionService.IsCurrentlyExecuting)
                    {
                        sawStartupStart = true;
                    }
                    else if (sawStartupStart)
                    {
                        startupPassEnded.TrySetResult();
                    }
                }

                ScheduledBackgroundService.ServiceExecutionStateChanged += OnStateChanged;
                try
                {
                    var schedule = new ServiceScheduleRegistry(
                        [detectionService],
                        CacheScanGateHarness.VisibleClientsStateService(),
                        notifications,
                        ScheduleExecutionTestService.Create(),
                        tracker,
                        activityRegistry: null,
                        cacheScanGate: CacheScanGateHarness.Idle());
                    ScheduledServiceBase.WaitForDownloadAnswer = null;

                    var triggered = await schedule.TriggerRunAsync(detectionService.ServiceKey);
                    Assert.False(triggered.Status.IsRunning);

                    await detectionService.StartAsync(CancellationToken.None);
                    try
                    {
                        await startupPassEnded.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    }
                    finally
                    {
                        await detectionService.StopAsync(CancellationToken.None);
                    }
                }
                finally
                {
                    ScheduledBackgroundService.ServiceExecutionStateChanged -= OnStateChanged;
                }

                if (completed is null || completed.Success || string.IsNullOrEmpty(completed.Error) || detectionService.LastRunUtc is not null)
                {
                    var lastRun = detectionService.LastRunUtc is { } stamp ? stamp.ToString("O") : "null";
                    var notificationSummary = completed is null
                        ? "none (treated as succeeded)"
                        : $"Success={completed.Success}, Error='{completed.Error}'";
                    wrong.Add($"{failureCase}: Manual Run Now taken at startup recorded LastRunUtc={lastRun}, failure event={notificationSummary}");
                }
            }
            finally
            {
                ScheduledServiceBase.ScheduleRunGate = previousGate;
                ScheduledServiceBase.WaitForDownloadAnswer = previousWait;
                try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            }
        }

        Assert.True(
            wrong.Count == 0,
            "a Manual Run Now claimed as GameDetectionService's startup run reported success when OnStartupAsync refused or threw:\n"
            + string.Join("\n", wrong));
    }

    [Fact]
    public async Task AStartupDetectionRefusedByAStalledLogMountReportsFailureWithTheMountKeyAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "lm-auto-startup-detect-" + Guid.NewGuid().ToString("N"));
        string logPath = Path.Combine(root, "logs");
        Directory.CreateDirectory(logPath);
        TaskCompletionSource<bool> stalledLog = await StalledCacheMountReasonTests.StallAsync(logPath);
        try
        {
            IPathResolver paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            string detectorBinary = paths.GetRustGameDetectorPath();
            Directory.CreateDirectory(Path.GetDirectoryName(detectorBinary)!);
            await File.WriteAllTextAsync(detectorBinary, string.Empty);

            StateService state = StateTestMethods.CreateStateService(Path.Combine(root, "state"));
            state.SetSetupCompleted(true);
            state.SetHasProcessedLogs(true);
            state.SetServiceRunOnStartup("gameDetection", true);

            var services = new ServiceCollection();
            services.AddScoped<AppDbContext>(_ =>
            {
                StalledCacheMountReasonTests.RefuseCacheMountAsync(logPath, MountKind.Logs).GetAwaiter().GetResult();
                throw new InvalidOperationException("Expected stalled log mount refusal");
            });
            await using ServiceProvider container = services.BuildServiceProvider();

            var reconciliation = (CacheReconciliationService)System.Runtime.CompilerServices.RuntimeHelpers
                .GetUninitializedObject(typeof(CacheReconciliationService));
            var firstScanComplete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            firstScanComplete.TrySetResult(true);
            typeof(CacheReconciliationService)
                .GetField("_firstStartupScanComplete", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(reconciliation, firstScanComplete);

            var tracker = new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            var queue = new OperationWaitlistService(
                tracker,
                OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
                NullLogger<OperationWaitlistService>.Instance);

            using var detectionService = new GameDetectionService(
                detectionService: null!,
                state,
                paths,
                container.GetRequiredService<IServiceScopeFactory>(),
                reconciliation,
                queue,
                NullLogger<GameDetectionService>.Instance,
                new ConfigurationBuilder().Build());

            ScheduledRunLoop.ScheduledRunEnd run = await ScheduledRunLoop.RunToEndAsync(
                detectionService,
                tracker,
                CacheScanGateHarness.Idle(),
                RunTrigger.Startup);

            Assert.NotNull(run.Card);
            Assert.False(run.Card!.Success);
            Assert.Equal(OperationStatus.Failed, run.Card.Status);
            Assert.Equal("errors.logs.mountNotAnswering", run.Card.StageKey);
            Assert.Equal(logPath, run.Card.Context?["path"] as string);
            Assert.Null(run.LastRunUtc);
        }
        finally
        {
            stalledLog.TrySetResult(true);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
