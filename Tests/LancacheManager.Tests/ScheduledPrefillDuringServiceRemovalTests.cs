using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A Steam prefill start is refused while a Steam service removal runs (PrefillDaemonServiceBase.Prefill.cs). A
/// scheduled Steam prefill whose tick lands during that removal did not fail: it was put off, the way a tick refused
/// for a full daemon or an outdated image is, so its card reads "skipped" with a reason that says a scheduled
/// run that is due starts when the removal has ended. The tick runs
/// through the scheduler's per-platform run (RunAndStampServiceAsync), as ScheduledPrefillRecoveryTests.cs runs it;
/// the Steam daemon is RunFixture's (PrefillRunTests.cs) and sees the removal through its operation tracker.
/// </summary>
public sealed class ScheduledPrefillDuringServiceRemovalTests
{
    [Fact]
    public async Task AScheduledSteamPrefillDuringASteamServiceRemovalIsSkippedNotFailedAsync()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var removals = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        removals.RegisterOperation(OperationType.ServiceRemoval, "steam", new CancellationTokenSource(),
            new RemovalMetrics { EntityKey = "steam", EntityName = "steam", EntityKind = "service" });
        PrefillRunTests.SetField(fixture.Daemon, "_operationTracker", removals);
        fixture.Client.Status = RunClient.Capabilities(fixture.Client.InstanceId);
        fixture.Client.Status.Status = "logged-in";
        using var services = new ServiceCollection().AddSingleton(fixture.Daemon).BuildServiceProvider();
        using var scheduler = new ScheduledPrefillService(NullLogger<ScheduledPrefillService>.Instance,
            services.GetRequiredService<IServiceScopeFactory>(), DispatchProxy.Create<IStateService, ScheduleState>());
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var scheduleId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var run = new ScheduledPrefillServiceRun(
            new ScheduledPrefillServiceConfigDto
            {
                ServiceId = PrefillPlatform.Steam,
                ScheduleId = scheduleId,
                ScheduleName = "Nightly",
                Enabled = true,
                NotificationMode = NotificationMode.All,
                IntervalHours = 24,
                Preset = ScheduledPrefillPreset.All,
                TopCount = null,
                SelectedAppIds = ["20"],
                OperatingSystems = [],
                Force = false,
                MaxConcurrency = new ScheduledPrefillMaxConcurrencyDto { Mode = ScheduledPrefillMaxConcurrencyMode.Auto }
            },
            operationId, operationId.ToString(), operationId.ToString(),
            new ScheduledPrefillServiceRunState(PrefillPlatform.Steam, scheduleId, "Nightly",
                new RunNotice(NotificationMode.All, RunTrigger.Manual)))
            { Token = CancellationToken.None };
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        Assert.True(tracker.TryRestoreOperation(run.OperationId, OperationType.ScheduledPrefill, run.State.Name,
            new CancellationTokenSource(), run.State));

        var result = await (Task<ScheduledPrefillServiceRunResult>)typeof(ScheduledPrefillService)
            .GetMethod("RunAndStampServiceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(scheduler, [run, tracker, services, notifications, ScheduledPrefillConfigFactory.CreateDefault(),
                true, null, CancellationToken.None])!;

        Assert.True(fixture.Client.StartCount == 0,
            $"the prefill start was sent to the daemon ({fixture.Client.StartCount}), so the removal gate never refused it and this case proves nothing");
        var lines = ((RecordingNotificationProxy)(object)notifications).Invocations
            .Where(call => call.Args.Length > 1 && Equals(call.Args[0], SignalREvents.ScheduledPrefillProgress))
            .Select(call => (Stage: Read(call.Args[1], "stage"), Key: Read(call.Args[1], "stageKey")))
            .ToList();
        var wrong = new List<string>();
        if (result == ScheduledPrefillServiceRunResult.Failed)
            wrong.Add("the tick ended Failed");
        if (lines.Any(line => line.Stage == "failed"))
            wrong.Add("the card was shown \"failed\" ("
                + string.Join(", ", lines.Where(line => line.Stage == "failed").Select(line => line.Key)) + ")");
        // This attempt does not wait for the removal: its reason says that it was skipped and that a scheduled run that
        // is due starts when the removal has ended, not the manual Start's "wait for it to finish".
        if (!lines.Any(line => line.Stage == "skipped" && line.Key == "signalr.scheduledPrefill.skippedCacheRemoval"))
            wrong.Add("no \"skipped\" line with signalr.scheduledPrefill.skippedCacheRemoval reached the card (lines: "
                + string.Join(", ", lines.Select(line => $"{line.Stage}/{line.Key}")) + ")");
        // A card drawn from the run row after a reload words the same reason.
        var row = tracker.GetRuns().Runs.Single(candidate => candidate.OperationId == run.OperationId);
        if (row.Error != "signalr.scheduledPrefill.skippedCacheRemoval")
            wrong.Add($"the run row ended with reason {row.Error}");

        Assert.True(wrong.Count == 0,
            "a scheduled Steam prefill refused because a Steam service removal runs was not reported as a skip whose "
            + "reason says that a scheduled run that is due starts when the removal has ended: "
            + string.Join("; ", wrong));
    }

    private static string? Read(object? sent, string property)
        => sent?.GetType().GetProperty(property)?.GetValue(sent)?.ToString();
}
