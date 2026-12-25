using System.Collections.Concurrent;
using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Scheduling;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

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

        await test.TickAsync();
        await test.EndDetachedRunsAsync();
        Assert.Equal(0, test.Prefill.Client.StartCount);
        Assert.Equal(test.Basis, test.LastRun(PrefillPlatform.Steam));
        Assert.True(test.Row(PrefillPlatform.Steam).Queued);
        // The schedule of a service that nothing is removed from ran at its own time.
        Assert.NotEqual(test.Basis, test.LastRun(PrefillPlatform.Riot));
        Assert.False(test.Row(PrefillPlatform.Riot).Queued);

        // A second removal starts before the first repair gives up.
        Guid second = test.BeginRepair();
        test.Tracker.EndRepair(first, "errors.operations.repairFailed");
        await test.TickAsync();
        Assert.Equal(0, test.Prefill.Client.StartCount);
        Assert.True(test.Row(PrefillPlatform.Steam).Queued);

        test.Tracker.EndRepair(second, "errors.operations.repairFailed");
        await test.TickAsync();
        await test.WaitForStartAsync();
        Assert.False(test.Row(PrefillPlatform.Steam).Queued);
        await test.TickAsync();
        Assert.Equal(1, test.Prefill.Client.StartCount);
    }

    [Fact]
    public async Task ARunNowRefusedDuringTheRepairLeavesTheDueScheduleWaitingAsync()
    {
        await using Harness test = await Harness.CreateAsync("daily");
        Guid removal = test.BeginRepair();
        await test.TickAsync();

        Guid? runNow = test.Scheduler.TriggerServiceRun(PrefillPlatform.Steam, test.ScheduleId(PrefillPlatform.Steam));
        await test.EndDetachedRunsAsync();

        OperationRun row = test.Tracker.GetRuns().Runs.Single(run => run.OperationId == runNow);
        Assert.Equal("signalr.scheduledPrefill.skippedCacheRemoval", row.Error);
        Assert.Equal(0, test.Prefill.Client.StartCount);
        Assert.Equal(test.Basis, test.LastRun(PrefillPlatform.Steam));

        test.Tracker.EndRepair(removal, error: null);
        await test.TickAsync();
        await test.WaitForStartAsync();
    }

    [Fact]
    public async Task AWaitingScheduleSurvivesARestartAndEndsWhenItIsTurnedOffAsync()
    {
        await using Harness test = await Harness.CreateAsync("daily");
        Guid removal = test.BeginRepair();
        await test.TickAsync();

        test.RestartScheduler();
        await test.TickAsync();
        Assert.True(test.Row(PrefillPlatform.Steam).Queued);

        // A paused schedule is not due, so its row stops saying Queued at once and not only after the next tick.
        test.ChangeSteam("paused", enabled: true);
        Assert.False(test.Row(PrefillPlatform.Steam).Queued);
        test.ChangeSteam("daily", enabled: true);
        Assert.True(test.Row(PrefillPlatform.Steam).Queued);

        test.ChangeSteam("daily", enabled: false);
        Assert.False(test.Row(PrefillPlatform.Steam).Queued);
        test.Tracker.EndRepair(removal, error: null);
        await test.TickAsync();
        await test.EndDetachedRunsAsync();
        Assert.Equal(0, test.Prefill.Client.StartCount);
    }

    private sealed class Harness : IAsyncDisposable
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
                _state.StateService.SetScheduledPrefillServiceLastRun(ScheduleId(platform).ToString("N"), Basis);
            Scheduler = NewScheduler();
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

        public Guid ScheduleId(PrefillPlatform platform) => _state.StateService.GetScheduledPrefillConfig()
            .GetSchedulesInRunOrder().Single(schedule => schedule.ServiceId == platform).ScheduleId;

        public DateTime? LastRun(PrefillPlatform platform) =>
            _state.StateService.GetScheduledPrefillServiceLastRun(ScheduleId(platform).ToString("N"));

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

        public Task TickAsync() => ((Task)typeof(ScheduledPrefillService)
            .GetMethod("ExecuteWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Scheduler, [CancellationToken.None])!).WaitAsync(Bound);

        // A tick's runs go on after it; the Riot run ends at once, because no Riot daemon is registered here.
        public Task EndDetachedRunsAsync() => Task.WhenAll(((ConcurrentDictionary<Guid, Task>)typeof(ScheduledPrefillService)
            .GetField("_detachedRuns", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Scheduler)!).Values).WaitAsync(Bound);

        public Task WaitForStartAsync() => OperationRepairTests.WaitForAsync(() => Prefill.Client.StartCount == 1);

        public ScheduledPrefillServiceScheduleDto Row(PrefillPlatform platform)
        {
            var controller = new ScheduledPrefillConfigController(_state.StateService,
                DispatchProxy.Create<IServiceScheduleRegistry, NullReturningProxy>(), Tracker, Scheduler,
                ScheduleExecutionTestService.Create());
            ScheduledPrefillServiceScheduleDto[] rows = Assert.IsType<ScheduledPrefillServiceScheduleDto[]>(
                Assert.IsType<OkObjectResult>(controller.GetSchedule().Result).Value);
            return rows.Single(row => row.ServiceId == platform);
        }

        public void RestartScheduler()
        {
            Scheduler.Dispose();
            Scheduler = NewScheduler();
        }

        private ScheduledPrefillService NewScheduler() => new(NullLogger<ScheduledPrefillService>.Instance,
            _services.GetRequiredService<IServiceScopeFactory>(), _state.StateService);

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
