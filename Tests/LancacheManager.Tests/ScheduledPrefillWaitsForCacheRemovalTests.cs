using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Scheduling;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.ScheduledPrefillServiceTests;

namespace LancacheManager.Tests;

/// <summary>
/// A scheduled Steam prefill whose time falls into a removal of Steam files, or into the repair after it, waits: the
/// schedule stays due, the schedule list says Queued, and the first tick after the repair starts it once. A schedule of
/// another service runs at its own time meanwhile. The ticks run through ExecuteWorkAsync, as the one-minute loop runs
/// them, on RunFixture's Steam daemon and one operation tracker shared by the daemon, the scheduler and the list.
/// </summary>
public sealed class ScheduledPrefillWaitsForCacheRemovalTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("daily")]
    [InlineData("interval")]
    [InlineData("custom")]
    [InlineData("startup")]
    public async Task ADueScheduleStartsOnceWhenTheLastRepairHasEndedAsync(string kind)
    {
        await using Harness test = await Harness.CreateAsync(kind);
        Guid first = test.BeginRepair();

        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
        Assert.Equal(0, test.Prefill.Client.StartCount);
        Assert.Equal(test.Basis, test.LastRun(PrefillPlatform.Steam));
        Assert.True(test.Row(PrefillPlatform.Steam).Queued);
        // The schedule of a service that nothing is removed from ran at its own time.
        Assert.NotEqual(test.Basis, test.LastRun(PrefillPlatform.Riot));
        Assert.False(test.Row(PrefillPlatform.Riot).Queued);

        // A second removal starts before the first repair gives up.
        Guid second = test.BeginRepair();
        test.Tracker.EndRepair(first, "errors.operations.repairFailed");
        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
        Assert.Equal(0, test.Prefill.Client.StartCount);
        Assert.True(test.Row(PrefillPlatform.Steam).Queued);

        test.Tracker.EndRepair(second, "errors.operations.repairFailed");
        // The started run stays open, so this tick ends only when the scheduler stops.
        Task running = InvokeExecuteWorkAsync(test.Scheduler);
        await test.WaitForStartAsync();
        Assert.False(test.Row(PrefillPlatform.Steam).Queued);
        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
        Assert.Equal(1, test.Prefill.Client.StartCount);
        await test.Scheduler.StopAsync(CancellationToken.None);
        await running.WaitAsync(Bound);
    }

    [Fact]
    public async Task ARunNowRefusedDuringTheRepairLeavesTheDueScheduleWaitingAsync()
    {
        await using Harness test = await Harness.CreateAsync("daily");
        Guid removal = test.BeginRepair();
        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);

        Guid? runNow = test.Scheduler.TriggerServiceRun(
            PrefillPlatform.Steam, ScheduledPrefillConfigFactory.GetDefaultScheduleId(PrefillPlatform.Steam));
        await test.EndDetachedRunsAsync();

        OperationRun row = test.Tracker.GetRuns().Runs.Single(run => run.OperationId == runNow);
        Assert.Equal("signalr.scheduledPrefill.skippedCacheRemoval", row.Error);
        Assert.Equal(0, test.Prefill.Client.StartCount);
        Assert.Equal(test.Basis, test.LastRun(PrefillPlatform.Steam));

        test.Tracker.EndRepair(removal, error: null);
        Task running = InvokeExecuteWorkAsync(test.Scheduler);
        await test.WaitForStartAsync();
        await test.Scheduler.StopAsync(CancellationToken.None);
        await running.WaitAsync(Bound);
    }

    [Fact]
    public async Task AWaitingScheduleSurvivesARestartAndEndsWhenItIsTurnedOffAsync()
    {
        await using Harness test = await Harness.CreateAsync("daily");
        Guid removal = test.BeginRepair();
        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);

        test.RestartScheduler();
        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
        Assert.True(test.Row(PrefillPlatform.Steam).Queued);

        // A paused schedule is not due, so its row stops saying Queued at once and not only after the next tick.
        test.ChangeSteam("paused", enabled: true);
        Assert.False(test.Row(PrefillPlatform.Steam).Queued);
        // Resuming from paused starts the interval again from the save, so Steam is not Queued until it is due again.
        test.ChangeSteam("daily", enabled: true);
        Assert.False(test.Row(PrefillPlatform.Steam).Queued);
        test.SetLastRun(PrefillPlatform.Steam, test.Basis);
        Assert.True(test.Row(PrefillPlatform.Steam).Queued);

        test.ChangeSteam("daily", enabled: false);
        Assert.False(test.Row(PrefillPlatform.Steam).Queued);
        test.Tracker.EndRepair(removal, error: null);
        await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
        Assert.Equal(0, test.Prefill.Client.StartCount);
    }

    internal sealed class Harness : IAsyncDisposable
    {
        private readonly ScheduledPrefillServiceTests.TempStateServiceContext _state = new();
        private readonly ServiceProvider _services;

        public RunFixture Prefill { get; }
        public UnifiedOperationTracker Tracker { get; } = new(null!, NullLogger<UnifiedOperationTracker>.Instance);
        public DateTime Basis { get; } = DateTime.UtcNow.AddHours(-25);
        public ScheduledPrefillService Scheduler { get; private set; }

        private Harness(RunFixture prefill, string kind)
        {
            Prefill = prefill;
            prefill.Client.Status = RunClient.Capabilities(prefill.Client.InstanceId);
            PrefillRunTests.SetField(prefill.Daemon, "_operationTracker", Tracker);
            _services = new ServiceCollection()
                .AddSingleton(prefill.Daemon)
                .AddSingleton<IUnifiedOperationTracker>(Tracker)
                .AddSingleton(DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>())
                .BuildServiceProvider();

            ScheduledPrefillConfigDto config = ScheduledPrefillConfigFactory.CreateDefault();
            foreach (ScheduledPrefillServiceConfigDto service in config.GetServicesInRunOrder())
            {
                Guid id = service.Schedules[0].Id;
                service.Schedules.Clear();
                service.Schedules.Add(Schedule(service.ServiceId, id, service.ServiceId == PrefillPlatform.Steam ? kind : "daily",
                    service.ServiceId is PrefillPlatform.Steam or PrefillPlatform.Riot));
            }
            _state.StateService.SetScheduledPrefillConfig(config);
            foreach (PrefillPlatform platform in new[] { PrefillPlatform.Steam, PrefillPlatform.Riot })
                SetLastRun(platform, Basis);
            Scheduler = ScheduledPrefillRecoveryTests.CreateScheduler(_services, _state.StateService);
        }

        public static async Task<Harness> CreateAsync(string kind) =>
            new(await RunFixture.CreateAsync(persistent: true), kind);

        public static ScheduledPrefillSchedule Schedule(PrefillPlatform platform, Guid id, string kind, bool enabled) => new()
        {
            Id = id,
            Name = "Nightly",
            Enabled = enabled,
            IntervalHours = kind switch { "interval" => 6, "startup" => -1, "paused" => 0, _ => 24 },
            CustomSchedule = kind == "custom" ? new CustomSchedule { Expression = "0 * * * *", TimeZoneId = "UTC" } : null,
            NotificationMode = NotificationMode.Silent,
            SelectedAppIds = ["20"],
            OperatingSystems = ScheduledPrefillConfigFactory.SupportsOperatingSystemSelection(platform)
                ? [ScheduledPrefillOperatingSystem.Windows] : [],
            MaxConcurrency = new ScheduledPrefillMaxConcurrencyDto { Mode = ScheduledPrefillMaxConcurrencyMode.Auto }
        };

        public DateTime? LastRun(PrefillPlatform platform) =>
            _state.StateService.GetScheduledPrefillServiceLastRun(
                ScheduledPrefillConfigFactory.GetDefaultScheduleId(platform).ToString("N"));

        public void SetLastRun(PrefillPlatform platform, DateTime lastRun) =>
            _state.StateService.SetScheduledPrefillServiceLastRun(
                ScheduledPrefillConfigFactory.GetDefaultScheduleId(platform).ToString("N"), lastRun);

        /// <summary>The Steam schedule's runs in the run list, each of which has a card.</summary>
        public OperationRun[] SteamRuns()
        {
            Guid scheduleId = ScheduledPrefillConfigFactory.GetDefaultScheduleId(PrefillPlatform.Steam);
            return Tracker.GetRuns().Runs.Where(run => run.ScheduleId == scheduleId).ToArray();
        }

        public void ChangeSteam(string kind, bool enabled) => Scheduler.UpdateConfig(config =>
        {
            config.Steam.Schedules[0] = Schedule(PrefillPlatform.Steam, config.Steam.Schedules.Single().Id, kind, enabled);
            return config;
        });

        /// <summary>A Steam service removal that ended and whose repair runs until the test ends it.</summary>
        public Guid BeginRepair()
        {
            using var source = new CancellationTokenSource();
            Guid id = Tracker.RegisterOperation(OperationType.ServiceRemoval, "steam", source,
                metadata: new RemovalMetrics { EntityKey = "steam", EntityName = "steam", EntityKind = "service" });
            Tracker.BeginRepair(id);
            Tracker.CompleteOperation(id, success: true);
            return id;
        }

        public Task EndDetachedRunsAsync() => Task.WhenAll(DetachedRuns(Scheduler).Values).WaitAsync(Bound);

        public Task WaitForStartAsync() => OperationRepairTests.WaitForAsync(() => Prefill.Client.StartCount == 1);

        public ScheduledPrefillConfigController Controller => new(_state.StateService,
            DispatchProxy.Create<IServiceScheduleRegistry, NullReturningProxy>(), Tracker, Scheduler,
            ScheduleExecutionTestService.Create())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        public ScheduledPrefillServiceScheduleDto Row(PrefillPlatform platform) =>
            Rows().Single(row => row.ServiceId == platform);

        public ScheduledPrefillServiceScheduleDto[] Rows() => Assert.IsType<ScheduledPrefillServiceScheduleDto[]>(
            Assert.IsType<OkObjectResult>(Controller.GetSchedule().Result).Value);

        public void RestartScheduler()
        {
            Scheduler.Dispose();
            Scheduler = ScheduledPrefillRecoveryTests.CreateScheduler(_services, _state.StateService);
        }

        public async ValueTask DisposeAsync()
        {
            using CancellationTokenSource limit = new();
            limit.CancelAfter(Bound);
            await Scheduler.StopAsync(limit.Token);
            Scheduler.Dispose();
            await _services.DisposeAsync();
            await Prefill.DisposeAsync();
            _state.Dispose();
        }
    }
}
