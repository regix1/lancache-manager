using System.Reflection;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// Switching the evicted-data mode while an eviction scan is running must use the saved mode at
/// cleanup time: switching away from "remove" prevents deletion, and switching into "remove" does
/// not make a scan started in another mode delete records itself.
/// </summary>
[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class EvictionScanModeSwitchTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task SwitchingAwayFromRemoveStopsEvictionScanDeletionAsync()
    {
        List<string> failures = [];

        foreach (string replacementMode in new[] { "show", "showClean", "hide" })
        {
            string beforeStart = await RunSwitchOrderAsync(
                startMode: EvictedDataMode.Remove.ToWireString(),
                nextMode: replacementMode,
                switchDuringScan: false);
            if (beforeStart.Length > 0)
            {
                failures.Add($"remove->{replacementMode} before scan start: {beforeStart}");
            }

            string duringScan = await RunSwitchOrderAsync(
                startMode: EvictedDataMode.Remove.ToWireString(),
                nextMode: replacementMode,
                switchDuringScan: true);
            if (duringScan.Length > 0)
            {
                failures.Add($"remove->{replacementMode} during scan: {duringScan}");
            }
        }

        string intoRemoveDuringScan = await RunSwitchOrderAsync(
            startMode: EvictedDataMode.Show.ToWireString(),
            nextMode: EvictedDataMode.Remove.ToWireString(),
            switchDuringScan: true);
        if (intoRemoveDuringScan.Length > 0)
        {
            failures.Add($"show->remove during scan: {intoRemoveDuringScan}");
        }

        Assert.True(
            failures.Count == 0,
            "Eviction scan did not honor the saved evicted-data mode at cleanup time:\n"
            + string.Join("\n", failures));
    }

    private static async Task<string> RunSwitchOrderAsync(
        string startMode,
        string nextMode,
        bool switchDuringScan)
    {
        using CacheScanDetectionPhaseTests.PhaseContext ctx = new();
        await using AppDbContext context = ctx.CreateContext();
        context.Downloads.Add(new Download
        {
            Service = PrefillPlatform.Steam.ToService(),
            ClientIp = "127.0.0.1",
            Datasource = "Default",
            SteamAppId = 123,
            GameName = "Evicted",
            IsEvicted = true,
            StartTimeUtc = DateTime.UtcNow,
            EndTimeUtc = DateTime.UtcNow,
            EvictedAtUtc = DateTime.UtcNow.AddHours(1)
        });
        await context.SaveChangesAsync(CancellationToken.None);

        UnifiedOperationTracker tracker = new(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        OperationWaitlistService queue = new(
            tracker,
            new OperationConflictChecker(
                tracker,
                ctx._operationStateService,
                NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        DatasourceCapabilityService capabilities = new(ctx.Datasources);

        ctx.State.SetEvictedDataMode(startMode);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_operationTracker", tracker);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_stateService", ctx.State);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_datasourceService", ctx.Datasources);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_cacheScanGate", CacheScanGateHarness.Idle());

        ServiceCollection registrations = new();
        registrations.AddSingleton(context);
        registrations.AddSingleton(DispatchProxy.Create<IClientGroupsService, NullReturningProxy>());
        registrations.AddSingleton<IStateService>(ctx.State);
        registrations.AddSingleton(Options.Create(new ApiOptions()));
        registrations.AddSingleton<ISignalRNotificationService>((ISignalRNotificationService)(object)ctx.Notifications);
        registrations.AddSingleton(ctx.Scan);
        registrations.AddSingleton<IUnifiedOperationTracker>(tracker);
        registrations.AddSingleton<IOperationWaitlist>(queue);
        registrations.AddSingleton(capabilities);
        registrations.AddSingleton(DispatchProxy.Create<IClientHostnameService, NullReturningProxy>());
        registrations.AddSingleton(DispatchProxy.Create<IEventsService, NullReturningProxy>());
        registrations.AddSingleton(CacheScanGateHarness.TrackerWith(new DownloadSpeedSnapshot(), []));
        registrations.AddSingleton(ctx._operationStateService);
        using ServiceProvider services = registrations.BuildServiceProvider();

        StatsController controller = ActivatorUtilities.CreateInstance<StatsController>(services);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        if (!switchDuringScan)
        {
            ActionResult<EvictionSettingsResponse> earlySwitch = await controller.UpdateEvictionSettingsAsync(
                new UpdateEvictionSettingsRequest { EvictedDataMode = nextMode });
            if (earlySwitch.Result is not OkObjectResult)
            {
                return $"expected 200 OK switching to '{nextMode}', got {earlySwitch.Result?.GetType().Name ?? "null"}";
            }
        }

        TaskCompletionSource scanEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseScan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(
            ctx.Scan,
            "_rustProcessHelper",
            new CacheScanDetectionPhaseTests.ScanResultRustProcessHelper(
                async (operationId, cancellationToken) =>
                {
                    EvictionScanCheckpoint checkpoint = await context.EvictionScanCheckpoints
                        .SingleAsync(item => item.OperationId == operationId, cancellationToken);
                    checkpoint.FinalizedAtUtc = DateTime.UtcNow;
                    await context.SaveChangesAsync(cancellationToken);
                    scanEntered.TrySetResult();
                    // TaskCompletionSource.Task takes no token; WaitAsync bounds the wait with the scan token.
                    await releaseScan.Task.WaitAsync(WaitLimit, cancellationToken);
                }));

        RunNotice scanNotice = new(NotificationMode.All, RunTrigger.Manual);
        Guid scanId = ctx.RegisterScan(scanNotice);
        Task scan = (Task)typeof(CacheReconciliationService)
            .GetMethod("ReconcileCacheFilesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(ctx.Scan, [context, scanId, scanNotice, CancellationToken.None])!;

        OperationInfo detection = await ctx.Tracker.WaitForOperationAsync(OperationType.GameDetection);
        await ctx.CompleteDetectionAsync(detection.Id);
        // TaskCompletionSource.Task takes no token; WaitAsync bounds the wait.
        await scanEntered.Task.WaitAsync(WaitLimit, CancellationToken.None);

        if (switchDuringScan)
        {
            ActionResult<EvictionSettingsResponse> switchReply = await controller.UpdateEvictionSettingsAsync(
                new UpdateEvictionSettingsRequest { EvictedDataMode = nextMode });
            if (nextMode == EvictedDataMode.Remove.ToWireString())
            {
                if (switchReply.Result is not AcceptedResult)
                {
                    releaseScan.TrySetResult();
                    await ctx.WaitForRepairAsync(scan, WaitLimit);
                    return $"expected 202 Accepted queuing removal for '{nextMode}', got {switchReply.Result?.GetType().Name ?? "null"}";
                }
            }
            else if (switchReply.Result is not OkObjectResult)
            {
                releaseScan.TrySetResult();
                await ctx.WaitForRepairAsync(scan, WaitLimit);
                return $"expected 200 OK switching to '{nextMode}', got {switchReply.Result?.GetType().Name ?? "null"}";
            }

            if (ctx.State.GetEvictedDataMode() != nextMode)
            {
                releaseScan.TrySetResult();
                await ctx.WaitForRepairAsync(scan, WaitLimit);
                return $"stored mode was '{ctx.State.GetEvictedDataMode()}' instead of '{nextMode}'";
            }
        }

        releaseScan.TrySetResult();
        await ctx.WaitForRepairAsync(scan, WaitLimit);

        int removalStarts = ctx.Notifications.Count(SignalREvents.EvictionRemovalStarted);
        bool evictedStillPresent = await context.Downloads.AnyAsync(download => download.IsEvicted, CancellationToken.None);
        if (removalStarts > 0 || !evictedStillPresent)
        {
            return $"started {removalStarts} eviction removal(s) and evictedStillPresent={evictedStillPresent}";
        }

        return string.Empty;
    }
}
