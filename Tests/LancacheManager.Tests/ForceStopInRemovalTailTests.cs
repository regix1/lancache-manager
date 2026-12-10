using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Once a game or service removal has deleted every datasource's files, log lines and history rows, a Force stop
/// that lands while the removal still clears the game's detection row and prefill records stops nothing that can be
/// undone: the card and the stored repair end Completed, not Canceled. The removal is the shipped one (Games and Cache
/// controllers, runner, CacheManagementService), held at its detection-row write after the last datasource committed.
/// </summary>
[Collection(nameof(DetectionRowLockCollection))]
public sealed class ForceStopInRemovalTailTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task AGameOrServiceRemovalForceStoppedAfterItsLastDatasourceCommittedEndsCompletedAsync()
    {
        var wrong = new List<string>();
        var members = 0;

        foreach (var type in new[] { OperationType.GameRemoval, OperationType.ServiceRemoval })
        {
            var root = Path.Combine(Path.GetTempPath(), "lm-force-stop-tail-" + Guid.NewGuid().ToString("N"));
            await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, type);
            harness.Rust.BetaSucceeds = true;
            harness.ReleaseRust();
            await using var prefill = await RunFixture.CreateAsync();
            RemovalBesideSteamPrefillRunTests.WireDaemon(prefill, harness);
            await using var requestServices = new ServiceCollection().AddSingleton(prefill.Daemon).BuildServiceProvider();
            var queue = RemovalBesideSteamPrefillRunTests.ShippedQueue(harness);
            var cancellation = new OperationCancellationService(
                harness.Tracker,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                harness.Owner,
                NullLogger<OperationCancellationService>.Instance);

            Guid removalId;
            var committedBeforeStop = false;
            var runningAtStop = false;
            // Held so the removal's tail waits after the last datasource's commit, before its detection-row delete.
            await GameCacheDetectionDataService.DetectionRowWriteLock.WaitAsync(Bound);
            try
            {
                if (type == OperationType.GameRemoval)
                {
                    var games = harness.CreateGamesController(queue.Queue, queue.Checker, prefill.Daemon);
                    await games.RemoveGameFromCacheAsync(570, CancellationToken.None, CacheRemovalScope.CacheFiles);
                }
                else
                {
                    await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(harness.Rust.Contexts);
                    var cache = harness.CreateCacheController(requestServices);
                    RemovalBesideSteamPrefillRunTests.UseQueue(cache, queue);
                    cache.ControllerContext = new ControllerContext
                    {
                        HttpContext = new DefaultHttpContext { RequestServices = requestServices }
                    };
                    await cache.ClearServiceCacheAsync("steam", CancellationToken.None, CacheRemovalScope.CacheFiles);
                }

                removalId = Assert.Single(harness.Tracker.GetActiveOperations(type)).Id;
                for (var attempt = 0; attempt < 800 && !committedBeforeStop; attempt++)
                {
                    // The repair is saved once the run starts its work, so an early read finds none.
                    var sources = harness.Rust.State.LoadOperationRepairs()
                        .FirstOrDefault(repair => repair.Id == removalId)?.Sources ?? [];
                    committedBeforeStop = sources.Count > 0 && sources.All(source => source.LogRewriteStarted);
                    if (!committedBeforeStop)
                    {
                        await Task.Delay(25);
                    }
                }
                runningAtStop = harness.Tracker.GetOperation(removalId) is { } operation && !operation.Status.IsTerminal();
                await cancellation.ForceKillAsync(removalId);
            }
            finally
            {
                GameCacheDetectionDataService.DetectionRowWriteLock.Release();
            }

            Assert.True(committedBeforeStop && runningAtStop,
                $"{type}: the removal never reached its tail with every datasource committed (committed "
                + $"{committedBeforeStop}, running {runningAtStop}), so this case proves nothing");

            var ended = await RemovalBesideSteamPrefillRunTests.WaitForTerminalAsync(harness, removalId);
            OperationStatus? outcome = null;
            for (var attempt = 0; attempt < 400 && outcome is null; attempt++)
            {
                outcome = harness.Rust.State.LoadOperationRepairs()
                    .FirstOrDefault(repair => repair.Id == removalId)?.Outcome;
                if (outcome is null)
                {
                    await Task.Delay(25);
                }
            }

            if (ended?.Status != OperationStatus.Completed || outcome != OperationStatus.Completed)
            {
                wrong.Add($"{type}: force stopped after its files, log lines and history rows were deleted, it ended "
                    + $"{ended?.Status.ToString() ?? "missing"} with stored repair {outcome?.ToString() ?? "none"}");
            }
            members++;
        }

        Assert.True(members > 0, "no removal was run, so the rule checked nothing");
        Assert.True(wrong.Count == 0,
            "a removal that had already deleted the game was reported canceled:\n" + string.Join("\n", wrong));
    }
}
