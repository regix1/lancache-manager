using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A Steam removal deletes the Steam prefill "Cached" records of what it removed. A Steam prefill run that downloads
/// beside it saves a record afterwards for a game whose earlier files the removal deleted, so the game reads "Cached"
/// and the next prefill skips it. Two cases of that rule:
/// a service removal the person queued behind other work must keep waiting, not end red, when it is promoted
/// while a Steam prefill run runs, and run once that run ends; and a removal of one Steam game asked for while a
/// prefill run of that game runs must never leave a Cached record for files it deleted.
/// The removals run on RemovalRepairHarness (GamesControllerGameRemovalWaitlistTests.cs) through the shipped
/// endpoints, with the app's real conflict check and wait-queue; the prefill run is RunFixture's (PrefillRunTests.cs),
/// whose daemon sees the removals' operation tracker and saves its records into the removals' database.
/// </summary>
public sealed class RemovalBesideSteamPrefillRunTests
{
    private enum PromotionOrder
    {
        PrefillStartsThenBlockerEndsThenPrefillEnds,
        PrefillStartsAndEndsThenBlockerEnds,
        BlockerEndsThenPrefillStarts
    }

    private enum GameRemovalOrder
    {
        RemovalWhileThePrefillRuns,
        RemovalAfterThePrefillEnds,
        PrefillStartWhileTheRemovalRuns
    }

    private const long SteamAppId = 570;

    [Fact]
    public async Task AQueuedSteamServiceRemovalPromotedDuringASteamPrefillRunWaitsAndThenRunsAsync()
    {
        var wrong = new List<string>();
        foreach (var order in Enum.GetValues<PromotionOrder>())
        {
            var root = Path.Combine(Path.GetTempPath(), "lm-queued-removal-beside-prefill-" + Guid.NewGuid().ToString("N"));
            await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.ServiceRemoval);
            harness.Rust.BetaSucceeds = true;
            await using var prefill = await RunFixture.CreateAsync();
            WireDaemon(prefill, harness);
            await using var requestServices = new ServiceCollection().AddSingleton(prefill.Daemon).BuildServiceProvider();
            var queue = ShippedQueue(harness);
            var controller = harness.CreateCacheController(requestServices);
            UseQueue(controller, queue);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = requestServices }
            };

            // The person removes the Steam service while a game detection scan runs, so the service removal waits
            // behind it (OperationConflictChecker.cs, "a removal that deletes a detection row while one runs"). A
            // detection scan does not hold back a prefill start, so the prefill run below can start while it waits.
            var blocker = harness.Tracker.RegisterOperation(OperationType.GameDetection, "Game Detection",
                new CancellationTokenSource());
            var answer = await controller.ClearServiceCacheAsync("steam", CancellationToken.None, CacheRemovalScope.CacheFiles);
            if (answer is not AcceptedResult { Value: OperationStartResponse { Status: OperationStartStatus.Waiting, OperationId: var waitingId } })
            {
                wrong.Add($"{order}: the service removal did not wait behind the detection scan ({Describe(answer)}), so this case proves nothing");
                continue;
            }

            switch (order)
            {
                case PromotionOrder.PrefillStartsThenBlockerEndsThenPrefillEnds:
                {
                    var run = await prefill.StartAsync("10");
                    harness.Tracker.CompleteOperation(blocker, success: true);
                    await PromoteAsync(queue.Queue);
                    var promoted = harness.Tracker.GetOperation(waitingId, followHandoff: true);
                    if (promoted is null || promoted.Status.IsTerminal() || harness.Rust.Runs > 0)
                        wrong.Add($"{order}: when the detection scan ended while the Steam prefill run ran, the queued service "
                            + $"removal ended {Ending(promoted)} ({promoted?.Message}; remover runs "
                            + $"{harness.Rust.Runs}) instead of waiting for the prefill run");
                    prefill.Client.Set(run, "completed", 100, "success");
                    await prefill.RefreshAsync();
                    if (promoted is { Status: OperationStatus.Waiting })
                        await ExpectCompletedAsync(harness, waitingId, order.ToString(), wrong);
                    break;
                }
                case PromotionOrder.PrefillStartsAndEndsThenBlockerEnds:
                {
                    var run = await prefill.StartAsync("10");
                    prefill.Client.Set(run, "completed", 100, "success");
                    await prefill.RefreshAsync();
                    harness.Tracker.CompleteOperation(blocker, success: true);
                    await ExpectCompletedAsync(harness, waitingId, order.ToString(), wrong);
                    break;
                }
                default:
                {
                    harness.Tracker.CompleteOperation(blocker, success: true);
                    await ExpectCompletedAsync(harness, waitingId, order.ToString(), wrong);
                    await prefill.StartAsync("10");
                    break;
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task ASteamGameRemovalBesideAPrefillRunOfThatGameLeavesNoCachedRecordForDeletedFilesAsync()
    {
        var wrong = new List<string>();
        foreach (var order in Enum.GetValues<GameRemovalOrder>())
        {
            var root = Path.Combine(Path.GetTempPath(), "lm-game-removal-beside-prefill-" + Guid.NewGuid().ToString("N"));
            await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.GameRemoval);
            var rust = harness.Rust;
            rust.BetaSucceeds = true;
            harness.ReleaseRust();
            await using var prefill = await RunFixture.CreateAsync();
            WireDaemon(prefill, harness);

            // A remover run counts as overlapping when a prefill run of the game was sent to the daemon and had not
            // ended: files that run already downloaded are deleted under it.
            var runEnded = false;
            var overlapped = false;
            var inCacheStep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (order != GameRemovalOrder.PrefillStartWhileTheRemovalRuns)
                release.TrySetResult();
            rust.OnRemoverRun = async remover =>
            {
                if (prefill.Client.StartCount > 0 && !Volatile.Read(ref runEnded))
                    overlapped = true;
                if (remover == 1)
                {
                    inCacheStep.TrySetResult();
                    await release.Task;
                }
            };
            var controller = CreateGamesController(harness, prefill);

            DaemonRun? run = null;
            Guid? removalId = null;
            switch (order)
            {
                case GameRemovalOrder.RemovalWhileThePrefillRuns:
                    run = await prefill.StartAsync(SteamAppId.ToString());
                    removalId = await RemoveGameAsync(controller, order.ToString(), wrong);
                    if (removalId is { } running && harness.Tracker.GetOperation(running, followHandoff: true)?.Status != OperationStatus.Waiting)
                        await WaitForTerminalAsync(harness, running);
                    await EndRunAsync(prefill, run, () => Volatile.Write(ref runEnded, true));
                    break;
                case GameRemovalOrder.RemovalAfterThePrefillEnds:
                    run = await prefill.StartAsync(SteamAppId.ToString());
                    await EndRunAsync(prefill, run, () => Volatile.Write(ref runEnded, true));
                    removalId = await RemoveGameAsync(controller, order.ToString(), wrong);
                    break;
                default:
                    removalId = await RemoveGameAsync(controller, order.ToString(), wrong);
                    await inCacheStep.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    var start = prefill.StartAsync(SteamAppId.ToString());
                    // A start the removal holds is not answered until the removal ends; the bounded wait lets the
                    // test end the removal and see that start go out afterwards.
                    await Task.WhenAny(start, Task.Delay(TimeSpan.FromSeconds(10)));
                    release.TrySetResult();
                    if (removalId is { } held)
                        await WaitForTerminalAsync(harness, held);
                    try
                    {
                        run = await start.WaitAsync(TimeSpan.FromSeconds(30));
                    }
                    catch (ConflictException)
                    {
                        // A start refused while the removal runs downloads nothing.
                    }
                    if (run is not null)
                        await EndRunAsync(prefill, run, () => Volatile.Write(ref runEnded, true));
                    break;
            }

            OperationInfo? removal = null;
            if (removalId is { } id)
                removal = await WaitForTerminalAsync(harness, id);
            await using var check = rust.Contexts.CreateDbContext();
            var cached = await check.PrefillCachedDepots.AnyAsync(depot => depot.AppId == SteamAppId)
                || await check.PrefillCachedApps.AnyAsync(app => app.Platform == PrefillPlatform.Steam && app.AppId == "570");

            if (overlapped && cached)
                wrong.Add($"{order}: the game's files were deleted while a prefill run of it ran (remover runs {rust.Runs}, "
                    + $"removal ended {Ending(removal)}), and that run then saved a Cached record, "
                    + "so the next prefill skips a game whose files are gone");
            if (removalId is not null && removal?.Status != OperationStatus.Completed)
                wrong.Add($"{order}: the accepted game removal ended {Ending(removal)}");
            if (order == GameRemovalOrder.RemovalAfterThePrefillEnds && (rust.Runs == 0 || cached))
                wrong.Add($"{order}: a game removal after the prefill run ended did not remove the game "
                    + $"(remover runs {rust.Runs}, Cached record kept {cached})");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>
    /// A game removal asked for while a Steam prefill Start waits in admission waits on a card. When that Start ends
    /// before its run was saved, the run leaves the list and nothing else ends, so the removal must start then.
    /// </summary>
    [Fact]
    public async Task AGameRemovalParkedBehindAStartThatEndsUnsavedRunsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-removal-behind-unsaved-start-" + Guid.NewGuid().ToString("N"));
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.GameRemoval);
        harness.Rust.BetaSucceeds = true;
        harness.ReleaseRust();
        await using var prefill = await RunFixture.CreateAsync(persistent: true);
        WireDaemon(prefill, harness);
        var controller = CreateGamesController(harness, prefill);

        // The Start lists its run, then waits for the persistent session's change gate this test holds.
        Task<PrefillResult> start;
        Guid removalId;
        await using (await prefill.Daemon.PersistentChangeGate.EnterChangeAsync(CancellationToken.None))
        {
            start = prefill.Daemon.PrefillAsync(prefill.Session.Id, appIds: [SteamAppId.ToString()], notificationMode: "silent");
            for (var attempt = 0; attempt < 400 && prefill.Session.Runs.IsEmpty; attempt++)
                await Task.Delay(25);
            Assert.False(prefill.Session.Runs.IsEmpty, "the Start never listed its run, so this case proves nothing");

            var wrong = new List<string>();
            var asked = await RemoveGameAsync(controller, "UnsavedStart", wrong);
            Assert.True(wrong.Count == 0 && asked is not null, string.Join("; ", wrong));
            removalId = asked!.Value;
            Assert.Equal(OperationStatus.Waiting, harness.Tracker.GetOperation(removalId, followHandoff: true)?.Status);

            // The daemon instance changed while the Start waited, so admission ends it before the run is saved.
            prefill.Session.Capabilities = RunClient.Capabilities("another instance");
        }

        await Assert.ThrowsAsync<DaemonCommandException>(() => start.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(prefill.Session.Runs.IsEmpty);
        Assert.Equal(0, prefill.Client.StartCount);

        var removal = await WaitForTerminalAsync(harness, removalId);
        Assert.True(removal?.Status == OperationStatus.Completed && harness.Rust.Runs > 0,
            $"the game removal parked behind the unsaved Start ended {Ending(removal)} (remover runs {harness.Rust.Runs}) "
            + "instead of running once the Start's run left the list");
    }

    /// <summary>The daemon sees the removals' tracker, and saves its Cached records where the removals delete them.</summary>
    internal static void WireDaemon(RunFixture prefill, RemovalRepairHarness harness)
    {
        PrefillRunTests.SetField(prefill.Daemon, "_operationTracker", harness.Tracker);
        PrefillRunTests.SetField(prefill.Daemon, "_cacheService",
            new PrefillCacheService(harness.Rust.Contexts, NullLogger<PrefillCacheService>.Instance));
    }

    /// <summary>The app's conflict check and wait-queue over the harness's tracker.</summary>
    internal static (OperationWaitlistService Queue, IOperationConflictChecker Checker) ShippedQueue(RemovalRepairHarness harness)
    {
        var checker = new OperationConflictChecker(harness.Tracker, harness.Owner, NullLogger<OperationConflictChecker>.Instance);
        return (new OperationWaitlistService(harness.Tracker, checker, NullLogger<OperationWaitlistService>.Instance), checker);
    }

    internal static void UseQueue(object controller, (OperationWaitlistService Queue, IOperationConflictChecker Checker) queue)
    {
        foreach (var field in controller.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
        {
            if (field.FieldType == typeof(IOperationWaitlist))
                field.SetValue(controller, queue.Queue);
            else if (field.FieldType == typeof(IOperationConflictChecker))
                field.SetValue(controller, queue.Checker);
        }
    }

    /// <summary>The shipped Games controller over the harness, with the app's conflict check and wait-queue.</summary>
    private static GamesController CreateGamesController(RemovalRepairHarness harness, RunFixture prefill)
    {
        var queue = ShippedQueue(harness);
        return harness.CreateGamesController(queue.Queue, queue.Checker, prefill.Daemon);
    }

    /// <summary>Asks for the game's removal; null when it was refused.</summary>
    private static async Task<Guid?> RemoveGameAsync(GamesController controller, string order, List<string> wrong)
    {
        try
        {
            var answer = await controller.RemoveGameFromCacheAsync(SteamAppId, CancellationToken.None, CacheRemovalScope.CacheFiles);
            switch (answer)
            {
                case AcceptedResult { Value: OperationStartResponse waiting }:
                    return waiting.OperationId;
                case AcceptedResult { Value: GameRemovalStartResponse { OperationId: var started } }:
                    return started;
                default:
                    wrong.Add($"{order}: the game removal answered {Describe(answer)}");
                    return null;
            }
        }
        catch (ConflictException)
        {
            // The app answers this refusal as a 409; the action is called directly here, so it arrives thrown.
            return null;
        }
    }

    /// <summary>The run's game finishes, with the depot it downloaded, and the daemon reads that ending.</summary>
    private static async Task EndRunAsync(RunFixture prefill, DaemonRun run, Action ended)
    {
        prefill.Client.Set(run, "completed", 100, "success");
        var page = prefill.Client.Pages[run.PrefillRunId];
        var item = page.Items[0] with
        {
            Name = "Dota 2",
            Depots = [new DepotManifestProgressInfo { DepotId = 571, ManifestId = 5710, TotalBytes = 100 }]
        };
        prefill.Client.Pages[run.PrefillRunId] = page with
        {
            Operation = page.Operation with { CurrentItem = item },
            Items = [item]
        };
        ended();
        await prefill.RefreshAsync();
    }

    private static Task PromoteAsync(OperationWaitlistService queue)
        => (Task)typeof(OperationWaitlistService)
            .GetMethod("PromoteEligibleAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(queue, null)!;

    private static async Task ExpectCompletedAsync(RemovalRepairHarness harness, Guid waitingId, string order, List<string> wrong)
    {
        var terminal = await WaitForTerminalAsync(harness, waitingId);
        if (terminal?.Status != OperationStatus.Completed || harness.Rust.Runs == 0)
            wrong.Add($"{order}: the queued service removal ended {Ending(terminal)} "
                + $"({terminal?.Message}; remover runs {harness.Rust.Runs}) instead of running once nothing blocked it");
    }

    /// <summary>The removal's own ending, following a waiting card into the operation it was promoted to.</summary>
    internal static async Task<OperationInfo?> WaitForTerminalAsync(RemovalRepairHarness harness, Guid operationId)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var operation = harness.Tracker.GetOperation(operationId, followHandoff: true);
            if (operation?.Status.IsTerminal() == true)
                return operation;
            await Task.Delay(25);
        }
        return null;
    }

    private static string Describe(IActionResult? answer) => answer switch
    {
        ObjectResult { Value: { } value } => $"{answer.GetType().Name} {value.GetType().Name}",
        null => "no answer",
        _ => answer.GetType().Name
    };

    /// <summary>How a removal ended, for the failure text: its status, or that no ending was recorded.</summary>
    private static string Ending(OperationInfo? removal) => removal switch
    {
        null => "with no recorded ending",
        _ => removal.Status.ToString()
    };
}
