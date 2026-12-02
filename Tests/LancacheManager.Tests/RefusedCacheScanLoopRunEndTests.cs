using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A cache file scan refused because every datasource is disabled, run by the schedule's own loop: the startup run
/// ends on the refusal's reason key the way a scheduled run does, and a refused scheduled run that is not retried
/// ends with its next run ahead, so the Schedules row does not read "Soon" for a whole interval.
/// </summary>
// The tests reset the process-wide schedule gate and listen to the schedules' shared state event, so this class
// shares the collection of the other tests that touch those.
[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class RefusedCacheScanLoopRunEndTests
{
    private const string NoActiveDatasources = "management.datasources.noActiveDatasources";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task AStartupScanRefusedForNoEnabledDatasourceEndsWithTheRefusalKeyAsync()
    {
        await using var setup = await RefusedScanSetup.CreateAsync();
        var schedule = setup.Schedule;
        schedule.SetRunOnStartup(true);
        var ended = new TaskCompletionSource<(string? Error, RunWarning? Reason)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduleHook = schedule.RunCompleted;
        schedule.RunCompleted = (notice, serviceKey, error, reason, canceled, kept) =>
        {
            if (notice.Trigger == RunTrigger.Startup)
            {
                ended.TrySetResult((error, reason));
            }
            scheduleHook?.Invoke(notice, serviceKey, error, reason, canceled, kept);
        };

        await schedule.StartAsync(CancellationToken.None);
        (string? Error, RunWarning? Reason) end;
        try
        {
            end = await ended.Task.WaitAsync(Timeout);
        }
        finally
        {
            await schedule.StopAsync(CancellationToken.None);
        }

        Assert.True(
            end.Reason?.StageKey == NoActiveDatasources,
            "the cache file scan's startup run, refused because every datasource is disabled, ended with error "
            + $"'{end.Error ?? "none"}' and reason {end.Reason?.StageKey ?? "none"}, where its end names {NoActiveDatasources}");
    }

    [Fact]
    public async Task AScheduledScanRefusedForNoEnabledDatasourceEndsWithItsNextRunAheadAsync()
    {
        await using var setup = await RefusedScanSetup.CreateAsync();
        var schedule = setup.Schedule;
        schedule.SetInterval(TimeSpan.FromSeconds(2));
        RunWarning? refusal = null;
        var scheduleHook = schedule.RunCompleted;
        schedule.RunCompleted = (notice, serviceKey, error, reason, canceled, kept) =>
        {
            if (notice.Trigger == RunTrigger.Scheduled)
            {
                refusal = reason;
            }
            scheduleHook?.Invoke(notice, serviceKey, error, reason, canceled, kept);
        };

        // The run-END broadcast is the state event fired once the run no longer counts as executing; the
        // Schedules row reads the next run from the schedule at that moment.
        var runEnd = new TaskCompletionSource<(DateTime? NextRun, DateTime EndedAt)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawRunStart = false;
        void OnStateChanged(string key)
        {
            if (key != schedule.ServiceKey)
            {
                return;
            }
            if (schedule.IsCurrentlyExecuting)
            {
                sawRunStart = true;
            }
            else if (sawRunStart)
            {
                runEnd.TrySetResult((schedule.NextRunUtc, DateTime.UtcNow));
            }
        }

        ScheduledBackgroundService.ServiceExecutionStateChanged += OnStateChanged;
        (DateTime? NextRun, DateTime EndedAt) end;
        try
        {
            await schedule.StartAsync(CancellationToken.None);
            try
            {
                end = await runEnd.Task.WaitAsync(Timeout);
            }
            finally
            {
                await schedule.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            ScheduledBackgroundService.ServiceExecutionStateChanged -= OnStateChanged;
        }

        Assert.True(
            refusal?.StageKey == NoActiveDatasources,
            $"the scheduled run ended with reason {refusal?.StageKey ?? "none"}, so it was not the refusal under test");
        Assert.True(
            end.NextRun is { } nextRun && nextRun > end.EndedAt,
            "a scheduled cache file scan refused because every datasource is disabled ended with its next run at "
            + (end.NextRun is { } shown ? shown.ToString("O") : "none")
            + $", at or before the end at {end.EndedAt:O}, so the Schedules row reads Soon until the next interval");
    }

    internal sealed class RefusedScanSetup : IAsyncDisposable
    {
        private readonly string _root;
        private readonly Func<string, RunTrigger, Task<string?>>? _previousGate;
        private readonly Func<string, CancellationToken, Task>? _previousWait;

        private RefusedScanSetup(
            string root,
            CacheSizeScanNotificationFlagTests.ScanProbe schedule,
            Func<string, RunTrigger, Task<string?>>? previousGate,
            Func<string, CancellationToken, Task>? previousWait)
        {
            _root = root;
            Schedule = schedule;
            _previousGate = previousGate;
            _previousWait = previousWait;
        }

        public CacheSizeScanNotificationFlagTests.ScanProbe Schedule { get; }

        public static async Task<RefusedScanSetup> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "lm-refused-scan-loop-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["LanCache:DataSources:0:Name"] = "alpha",
                    ["LanCache:DataSources:0:CachePath"] = "cache",
                    ["LanCache:DataSources:0:LogPath"] = "logs",
                    ["LanCache:DataSources:0:Enabled"] = "false"
                })
                .Build();
            var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            // The scan tool is installed; the path resolver stand-in names it after the method that resolves it.
            await File.WriteAllTextAsync(paths.GetRustCacheSizePath(), string.Empty);
            var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
            var tracker = new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            var queue = new OperationWaitlistService(
                tracker,
                OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
                NullLogger<OperationWaitlistService>.Instance);
            var schedule = new CacheSizeScanNotificationFlagTests.ScanProbe(
                CacheFileCountContractTests.NewServiceForCountState(
                    tracker: tracker,
                    pathResolver: paths,
                    datasourceService: datasources),
                paths,
                queue,
                tracker);
            var setup = new RefusedScanSetup(
                root, schedule, ScheduledServiceBase.ScheduleRunGate, ScheduledServiceBase.WaitForDownloadAnswer);
            // No download gate: the run under test reaches the scan's start and its refusal.
            ScheduledServiceBase.ScheduleRunGate = null;
            ScheduledServiceBase.WaitForDownloadAnswer = null;
            return setup;
        }

        public ValueTask DisposeAsync()
        {
            Schedule.Dispose();
            ScheduledServiceBase.ScheduleRunGate = _previousGate;
            ScheduledServiceBase.WaitForDownloadAnswer = _previousWait;
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // A scan tool stand-in still held open leaves the folder for the temp sweep.
            }
            return ValueTask.CompletedTask;
        }
    }
}
