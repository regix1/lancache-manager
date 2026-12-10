using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// When stopping a temporary prefill session fails to save a run's end in FinishRunAsync, the session's container has
/// already stopped and NotifyBlockerCleared fires. HasActiveRun must stop counting that session's unsaved run so
/// parked game removals, service removals, and cache clears leave Waiting and execute.
/// </summary>
public sealed class ParkedOperationUnblocksAfterFailedSessionRunSaveTests
{
    private enum ParkedOperationKind
    {
        GameRemoval,
        ServiceRemoval,
        CacheClear
    }

    [Fact]
    public async Task ParkedRemovalsAndCacheClearsRunAfterStoppingASessionWhoseRunSaveFailedAsync()
    {
        var wrong = new List<string>();

        foreach (var kind in Enum.GetValues<ParkedOperationKind>())
        {
            var root = Path.Combine(Path.GetTempPath(), "lm-parked-stop-fail-" + Guid.NewGuid().ToString("N"));
            var producerType = kind == ParkedOperationKind.GameRemoval
                ? OperationType.GameRemoval
                : OperationType.ServiceRemoval;
            await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, producerType);
            harness.Rust.BetaSucceeds = true;
            harness.ReleaseRust();

            await using var prefill = await RunFixture.CreateAsync(persistent: false);
            RemovalBesideSteamPrefillRunTests.WireDaemon(prefill, harness);
            await using var requestServices = new ServiceCollection().AddSingleton(prefill.Daemon).BuildServiceProvider();
            var queue = RemovalBesideSteamPrefillRunTests.ShippedQueue(harness);

            await prefill.StartAsync("570");

            IActionResult answer;
            if (kind == ParkedOperationKind.GameRemoval)
            {
                var gamesController = harness.CreateGamesController(queue.Queue, queue.Checker, prefill.Daemon);
                answer = await gamesController.RemoveGameFromCacheAsync(570, CancellationToken.None, CacheRemovalScope.CacheFiles);
            }
            else if (kind == ParkedOperationKind.ServiceRemoval)
            {
                await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(harness.Rust.Contexts);
                var cacheController = harness.CreateCacheController(requestServices);
                RemovalBesideSteamPrefillRunTests.UseQueue(cacheController, queue);
                cacheController.ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { RequestServices = requestServices }
                };
                answer = await cacheController.ClearServiceCacheAsync("steam", CancellationToken.None, CacheRemovalScope.CacheFiles);
            }
            else
            {
                var clearPaths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
                ((PathResolverProxy)(object)clearPaths).Root = Path.Combine(root, "clear");
                Directory.CreateDirectory(Path.Combine(root, "clear"));
                var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
                var clearing = harness.CreateClearingService(
                    notifications,
                    clearPaths,
                    CreateStateService(Path.Combine(root, "clear-state")),
                    queue.Checker);
                var cacheController = harness.CreateCacheController(requestServices, clearing);
                RemovalBesideSteamPrefillRunTests.UseQueue(cacheController, queue);
                cacheController.ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { RequestServices = requestServices }
                };
                answer = await cacheController.ClearAllCacheAsync(CancellationToken.None);
            }

            var accepted = Assert.IsType<AcceptedResult>(answer);
            var start = Assert.IsType<OperationStartResponse>(accepted.Value);
            Assert.Equal(OperationStartStatus.Queued, start.Status);
            var waitingId = start.OperationId;

            var sessionService = (PrefillSessionService)typeof(PrefillDaemonServiceBase)
                .GetField("_sessionService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(prefill.Daemon)!;
            typeof(PrefillSessionService)
                .GetField("_contextFactory", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(sessionService, new FaultingSessionContexts());

            await Assert.ThrowsAnyAsync<Exception>(() => prefill.Daemon.TerminateSessionAsync(prefill.Session.Id));

            OperationInfo? observed = null;
            for (var attempt = 0; attempt < 80; attempt++)
            {
                observed = harness.Tracker.GetOperation(waitingId, followHandoff: true);
                if (observed is null || observed.Status != OperationStatus.Queued)
                {
                    break;
                }
                await Task.Delay(25);
            }

            if (observed is null || observed.Status == OperationStatus.Queued)
            {
                var currentStatus = observed is null ? "missing" : observed.Status.ToString();
                wrong.Add($"{kind}: remained {currentStatus} (HasActiveRun={prefill.Daemon.HasActiveRun()}) after stopping temporary session whose FinishRunAsync save failed");
            }
            else
            {
                var ended = await RemovalBesideSteamPrefillRunTests.WaitForTerminalAsync(harness, waitingId);
                if (kind is ParkedOperationKind.GameRemoval or ParkedOperationKind.ServiceRemoval
                    && ended?.Status != OperationStatus.Completed)
                {
                    var endedStatus = ended is null ? "missing" : ended.Status.ToString();
                    wrong.Add($"{kind}: promoted after session stop but ended {endedStatus}");
                }
                // The clear's paths hold no cache_cleaner binary, so a clear that ran stops at that check; a
                // Canceled or any other ending means the promoted clear never ran.
                else if (kind == ParkedOperationKind.CacheClear
                    && (ended?.Status != OperationStatus.Failed || ended.Message != "signalr.cacheClear.cleanerMissing"))
                {
                    var endedStatus = ended is null ? "missing" : $"{ended.Status} ({ended.Message})";
                    wrong.Add($"{kind}: promoted after session stop but ended {endedStatus} instead of running to the missing cleaner");
                }
            }
        }

        Assert.True(
            wrong.Count == 0,
            "stopping a temporary prefill session whose FinishRunAsync save failed left parked operations stuck Waiting:\n"
            + string.Join("\n", wrong));
    }

    private sealed class FaultingSessionContexts : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() =>
            throw new InvalidOperationException("Simulated database failure during session teardown run save");

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<AppDbContext>(new InvalidOperationException("Simulated database failure during session teardown run save"));
    }
}
