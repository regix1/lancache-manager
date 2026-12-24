using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// Switching the evicted-data mode away from "remove" while the queued bulk removal still waits
/// behind another job must prevent that queued removal from starting once the blocker finishes.
/// </summary>
public sealed class EvictedModeRemovalCancelTests
{
    [Theory]
    [InlineData("show")]
    [InlineData("showClean")]
    [InlineData("hide")]
    public async Task SwitchingAwayFromRemoveStopsQueuedBulkRemovalAsync(string replacementMode)
    {
        await using ForceStoppedOwnerHost host = await ForceStoppedOwnerHost.CreateAsync();
        IStateService state = host.Services.GetRequiredService<IStateService>();
        DatasourceCapabilityService capabilities = host.Services.GetRequiredService<DatasourceCapabilityService>();

        TaskCompletionSource evictionStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource sentinelStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        RecordingNotificationProxy recorder = (RecordingNotificationProxy)(object)notifications;
        recorder.OnInvoked = (method, args) =>
        {
            if (method.Name == nameof(ISignalRNotificationService.NotifyAllAsync)
                && args is { Length: >= 1 }
                && args[0] is string eventName
                && eventName == SignalREvents.EvictionRemovalStarted)
            {
                evictionStarted.TrySetResult();
            }
        };

        CacheReconciliationService reconciliation =
            (CacheReconciliationService)RuntimeHelpers.GetUninitializedObject(typeof(CacheReconciliationService));
        CacheScanGateHarness.SetField(reconciliation, "_operationTracker", host.Tracker);
        CacheScanGateHarness.SetField(reconciliation, "_notifications", notifications);
        CacheScanGateHarness.SetField(reconciliation, "_capabilityService", capabilities);
        CacheScanGateHarness.SetField(reconciliation, "_serviceProvider", host.Services);
        CacheScanGateHarness.SetField(reconciliation, "_logger", NullLogger<CacheReconciliationService>.Instance);
        CacheScanGateHarness.SetEmptyInstance(reconciliation, "_evictionRemovalTerminalStates");

        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"evicted_mode_cancel_{Guid.NewGuid():N}")
            .Options;
        await using AppDbContext dbContext = new(dbOptions);

        ServiceCollection collection = new();
        collection.AddSingleton(dbContext);
        collection.AddSingleton(DispatchProxy.Create<IClientGroupsService, NullReturningProxy>());
        collection.AddSingleton(state);
        collection.AddSingleton(Options.Create(new ApiOptions()));
        collection.AddSingleton(notifications);
        collection.AddSingleton(reconciliation);
        collection.AddSingleton<IUnifiedOperationTracker>(host.Tracker);
        collection.AddSingleton<IOperationWaitlist>(host.Queue);
        collection.AddSingleton(capabilities);
        collection.AddSingleton(DispatchProxy.Create<IClientHostnameService, NullReturningProxy>());
        collection.AddSingleton(DispatchProxy.Create<IEventsService, NullReturningProxy>());
        collection.AddSingleton(CacheScanGateHarness.TrackerWith(new DownloadSpeedSnapshot(), []));
        collection.AddSingleton(host.Services.GetRequiredService<OperationStateService>());
        using ServiceProvider services = collection.BuildServiceProvider();

        StatsController controller = ActivatorUtilities.CreateInstance<StatsController>(services);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        using CancellationTokenSource blockerCts = new();
        Guid blockerId = host.Tracker.RegisterOperation(
            OperationType.GameDetection,
            "Game Detection",
            blockerCts);

        ActionResult<EvictionSettingsResponse> removeResult = await controller.UpdateEvictionSettingsAsync(
            new UpdateEvictionSettingsRequest { EvictedDataMode = EvictedDataMode.Remove.ToWireString() });
        Assert.IsType<AcceptedResult>(removeResult.Result);
        Assert.Contains(
            host.Tracker.GetRuns().Runs,
            run => run.OperationType == OperationType.EvictionRemoval.ToWireString() && run.Status == "queued");

        ActionResult<EvictionSettingsResponse> switchBackResult = await controller.UpdateEvictionSettingsAsync(
            new UpdateEvictionSettingsRequest { EvictedDataMode = replacementMode });
        Assert.IsType<OkObjectResult>(switchBackResult.Result);
        Assert.Equal(replacementMode, state.GetEvictedDataMode());

        OperationStartResponse sentinel = await host.Queue.EnqueueAsync(
            OperationType.GameRemoval,
            ConflictScope.Bulk(),
            "Sentinel Game Removal",
            () =>
            {
                sentinelStarted.TrySetResult();
                return Task.FromResult<Guid?>(null);
            },
            OperationRequestKey.Plain);
        Assert.Equal(OperationStartStatus.Queued, sentinel.Status);

        host.Tracker.CompleteOperation(blockerId, success: true);

        await Task.WhenAny(evictionStarted.Task, sentinelStarted.Task).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(
            evictionStarted.Task.IsCompleted,
            $"Switching back to '{replacementMode}' left the queued eviction removal waiting, and it started after the blocker ended.");
        Assert.True(
            sentinelStarted.Task.IsCompleted,
            $"Expected the sentinel waiter to promote after switching back to '{replacementMode}'.");
    }
}
