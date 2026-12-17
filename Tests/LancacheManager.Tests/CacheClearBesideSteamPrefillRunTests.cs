using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// A full cache clear deletes every cache folder and then every prefill "Cached" record. A Steam prefill run that
/// downloads beside it records a game afterwards whose earlier files the clear deleted, so the game reads "Cached" and
/// the next prefill skips it. Neither order may overlap: a clear asked for while a prefill run runs waits for the run
/// to end, and a prefill start asked for while a clear runs is not sent to the daemon.
/// The clear runs on RemovalRepairHarness (GamesControllerGameRemovalWaitlistTests.cs) through the shipped Clear All
/// Cache endpoint, with the app's real conflict check and wait-queue; the prefill run is RunFixture's
/// (PrefillRunTests.cs), whose daemon sees the clear's operation tracker. RemovalBesideSteamPrefillRunTests.cs wires
/// the same two pieces for removals.
/// </summary>
public sealed class CacheClearBesideSteamPrefillRunTests
{
    private enum ClearOrder
    {
        ClearAskedWhileThePrefillRuns,
        PrefillStartAskedWhileTheClearRuns
    }

    [Fact]
    public async Task AFullCacheClearAndASteamPrefillRunNeverOverlapAsync()
    {
        var wrong = new List<string>();
        foreach (var order in Enum.GetValues<ClearOrder>())
        {
            var root = Path.Combine(Path.GetTempPath(), "lm-clear-beside-prefill-" + Guid.NewGuid().ToString("N"));
            await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.ServiceRemoval);
            await using var prefill = await RunFixture.CreateAsync();
            RemovalBesideSteamPrefillRunTests.WireDaemon(prefill, harness);
            await using var requestServices = new ServiceCollection().AddSingleton(prefill.Daemon).BuildServiceProvider();

            // The clear holds right after it starts, until the test lets it go on.
            var clearGoesOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var controller = ClearController(harness, root, requestServices, clearGoesOn);

            switch (order)
            {
                case ClearOrder.ClearAskedWhileThePrefillRuns:
                {
                    clearGoesOn.TrySetResult();
                    var run = await prefill.StartAsync("10");
                    var answer = await controller.ClearAllCacheAsync();
                    if (answer is not AcceptedResult { Value: OperationStartResponse { Status: OperationStartStatus.Queued, OperationId: var waitingId } })
                    {
                        wrong.Add($"{order}: Clear All Cache asked for while a Steam prefill run ran answered {Describe(answer)} "
                            + "instead of waiting, so the clear deletes the files the run already downloaded and the run then "
                            + "records the game Cached");
                        break;
                    }

                    prefill.Client.Set(run, "completed", 100, "completed");
                    await prefill.RefreshAsync();
                    var promoted = await WaitToLeaveWaitingAsync(harness, waitingId);
                    if (promoted is null || promoted.Status == OperationStatus.Queued)
                        wrong.Add($"{order}: the clear that waited for the Steam prefill run was still waiting after the run ended");
                    OperationInfo? ended = await RemovalBesideSteamPrefillRunTests.WaitForTerminalAsync(harness, waitingId);
                    // The clear's paths hold no cache_cleaner binary, so a clear that ran stops at that check; a
                    // Canceled or any other ending means the promoted clear never ran.
                    if (ended?.Status != OperationStatus.Failed || ended.Message != "signalr.cacheClear.cleanerMissing")
                        wrong.Add($"{order}: the clear that waited for the Steam prefill run ended {Ending(ended)} "
                            + $"({ended?.Message}) instead of running to the missing cleaner");
                    break;
                }
                default:
                {
                    var answer = await controller.ClearAllCacheAsync();
                    if (answer is not AcceptedResult { Value: CacheOperationResponse { OperationId: Guid clearId } })
                    {
                        wrong.Add($"{order}: Clear All Cache with nothing else running answered {Describe(answer)}, so this case proves nothing");
                        clearGoesOn.TrySetResult();
                        break;
                    }

                    try
                    {
                        await prefill.StartAsync("10");
                    }
                    catch (ConflictException)
                    {
                        // The app answers this refusal as a 409; the daemon is called directly here, so it arrives thrown.
                    }

                    if (prefill.Client.StartCount > 0)
                        wrong.Add($"{order}: a Steam prefill start asked for while a full cache clear ran was sent to the daemon "
                            + $"(clear {Ending(harness.Tracker.GetOperation(clearId, followHandoff: true))}), so the run records "
                            + "games Cached whose files the clear deletes");
                    clearGoesOn.TrySetResult();
                    await RemovalBesideSteamPrefillRunTests.WaitForTerminalAsync(harness, clearId);
                    break;
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>
    /// The prefill "Cached" records carry no datasource, so clearing one datasource deletes all of them too: a clear of
    /// one datasource asked for while a Steam prefill run runs waits for the run to end, as Clear All Cache does.
    /// </summary>
    [Fact]
    public async Task ADatasourceCacheClearWaitsForASteamPrefillRunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-datasource-clear-beside-prefill-" + Guid.NewGuid().ToString("N"));
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.ServiceRemoval);
        await using var prefill = await RunFixture.CreateAsync();
        RemovalBesideSteamPrefillRunTests.WireDaemon(prefill, harness);
        await using var requestServices = new ServiceCollection().AddSingleton(prefill.Daemon).BuildServiceProvider();
        var clearGoesOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clearGoesOn.TrySetResult();
        var controller = ClearController(harness, root, requestServices, clearGoesOn);

        var run = await prefill.StartAsync("10");
        var answer = await controller.ClearDatasourceCacheAsync("alpha");
        Assert.True(
            answer is AcceptedResult { Value: OperationStartResponse { Status: OperationStartStatus.Queued } },
            $"Clearing datasource alpha while a Steam prefill run ran answered {Describe(answer)} instead of waiting, so "
            + "the clear deletes the run's Cached records and files while the run still records games");
        var waitingId = ((OperationStartResponse)((AcceptedResult)answer).Value!).OperationId;
        var parked = harness.Tracker.GetOperation(waitingId, followHandoff: true);
        Assert.True(parked?.Status == OperationStatus.Queued,
            $"the datasource clear answered Queued but shows no queued card (operation {Ending(parked)})");

        prefill.Client.Set(run, "completed", 100, "completed");
        await prefill.RefreshAsync();
        var promoted = await WaitToLeaveWaitingAsync(harness, waitingId);
        Assert.True(promoted is not null && promoted.Status != OperationStatus.Queued,
            "the datasource clear that waited for the Steam prefill run did not start after the run ended "
            + $"(operation {Ending(promoted)})");
        // The clear writes under the harness's folder until it ends, so the test waits for that before the folder goes.
        OperationInfo? ended = await RemovalBesideSteamPrefillRunTests.WaitForTerminalAsync(harness, waitingId);
        // The clear's paths hold no cache_cleaner binary, so a clear that ran stops at that check; a Canceled or any
        // other ending means the promoted clear never ran.
        Assert.True(ended?.Status == OperationStatus.Failed && ended.Message == "signalr.cacheClear.cleanerMissing",
            $"the datasource clear that waited for the Steam prefill run ended {Ending(ended)} ({ended?.Message}) "
            + "instead of running to the missing cleaner");
    }

    /// <summary>
    /// The shipped cache clear endpoints over the harness's datasources, tracker and repair owner, with a real
    /// clearing service, the app's conflict check and wait-queue, and the prefill daemon resolvable from the request.
    /// The cleaner binary is absent, so a clear that goes on past its hold ends without touching a file.
    /// </summary>
    private static CacheController ClearController(RemovalRepairHarness harness, string root,
        IServiceProvider requestServices, TaskCompletionSource clearGoesOn)
    {
        var queue = RemovalBesideSteamPrefillRunTests.ShippedQueue(harness);
        var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)paths).Root = Path.Combine(root, "clear");
        Directory.CreateDirectory(Path.Combine(root, "clear"));

        var notifications = DispatchProxy.Create<ISignalRNotificationService, CacheScanDetectionPhaseTests.RecordingNotifications>();
        ((CacheScanDetectionPhaseTests.RecordingNotifications)(object)notifications).OnSent = (eventName, _) =>
        {
            if (eventName == SignalREvents.CacheClearingStarted)
                clearGoesOn.Task.Wait();
        };
        var clearing = harness.CreateClearingService(
            notifications, paths, CreateStateService(Path.Combine(root, "clear-state")), queue.Checker);

        var controller = harness.CreateCacheController(requestServices, clearing);
        RemovalBesideSteamPrefillRunTests.UseQueue(controller, queue);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestServices = requestServices }
        };
        return controller;
    }

    /// <summary>The operation once it has left the waiting state, following a waiting card into its run.</summary>
    private static async Task<OperationInfo?> WaitToLeaveWaitingAsync(RemovalRepairHarness harness, Guid operationId)
    {
        OperationInfo? operation = null;
        for (var attempt = 0; attempt < 400; attempt++)
        {
            operation = harness.Tracker.GetOperation(operationId, followHandoff: true);
            if (operation is not null && operation.Status != OperationStatus.Queued)
                return operation;
            await Task.Delay(25);
        }
        return operation;
    }

    private static string Describe(IActionResult? answer) => answer switch
    {
        ObjectResult { Value: OperationStartResponse start } => $"{answer.GetType().Name} {start.Status}",
        ObjectResult { Value: { } value } => $"{answer.GetType().Name} {value.GetType().Name}",
        null => "no answer",
        _ => answer.GetType().Name
    };

    private static string Ending(OperationInfo? operation) => operation switch
    {
        null => "with no recorded state",
        _ => operation.Status.ToString()
    };
}
