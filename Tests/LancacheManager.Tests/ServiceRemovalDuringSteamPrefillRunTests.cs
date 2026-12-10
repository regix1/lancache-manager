using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A Steam service removal deletes every Steam prefill "Cached" record when it ends. A Steam prefill run that is
/// already running when the removal starts would save a record after that delete for an app whose earlier files the
/// removal deleted, so the app would show "Cached" and never prefill again. So a Steam service removal asked for while
/// a Steam prefill run is running is parked on a waiting card: no remover runs and no record is deleted while the run
/// goes on. One asked for after the run ended starts as usual. The removal is asked for through the shipped endpoint
/// (CacheController.ClearServiceCacheAsync, built by RemovalRepairHarness), and the request's services hold the Steam
/// daemon the way the app's do (PrefillDaemonServiceBase.ResolveAllDaemons). The prefill run is RunFixture's
/// (PrefillRunTests.cs), ended the way its tests end a run.
/// </summary>
public sealed class ServiceRemovalDuringSteamPrefillRunTests
{
    private enum RemovalOrder
    {
        WhileThePrefillRuns,
        AfterThePrefillEnds
    }

    [Fact]
    public async Task ASteamServiceRemovalWaitsWhileASteamPrefillRunsAsync()
    {
        var wrong = new List<string>();
        foreach (var order in Enum.GetValues<RemovalOrder>())
        {
            var root = Path.Combine(Path.GetTempPath(), "lm-removal-during-prefill-" + Guid.NewGuid().ToString("N"));
            await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.ServiceRemoval);
            var rust = harness.Rust;
            rust.BetaSucceeds = true;
            await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(rust.Contexts);
            await using (var seed = rust.Contexts.CreateDbContext())
            {
                seed.PrefillCachedApps.Add(new PrefillCachedApp
                {
                    Platform = PrefillPlatform.Steam,
                    AppId = "570",
                    AppName = "Dota 2",
                    TotalBytes = 100,
                    CachedAtUtc = DateTime.UtcNow.AddDays(-1)
                });
                await seed.SaveChangesAsync();
            }
            await using var prefill = await RunFixture.CreateAsync();
            var run = await prefill.StartAsync("10");
            if (order == RemovalOrder.AfterThePrefillEnds)
            {
                prefill.Client.Set(run, "completed", 100, "completed");
                await prefill.RefreshAsync();
                Assert.True(run.Completion.Task.IsCompleted, $"{order}: the prefill run did not end, so this case proves nothing");
            }
            else
            {
                Assert.False(run.Completion.Task.IsCompleted, $"{order}: the prefill run is not running, so this case proves nothing");
            }
            await using var requestServices = new ServiceCollection()
                .AddSingleton((SteamDaemonService)prefill.Daemon)
                .BuildServiceProvider();
            // The app also hands the controller its root service provider when it takes one, for a removal the
            // wait-queue starts after the request has ended; it is the provider that holds the daemon here too.
            var controller = harness.CreateCacheController(requestServices);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = requestServices }
            };

            var answer = await controller.ClearServiceCacheAsync("steam", CancellationToken.None, CacheRemovalScope.CacheFiles);
            OperationInfo? terminal = null;
            if (answer is AcceptedResult { Value: CacheOperationResponse { OperationId: { } operationId } })
                terminal = await harness.WaitForTerminalAsync(operationId);
            await using var check = rust.Contexts.CreateDbContext();
            var cachedKept = await check.PrefillCachedApps.AnyAsync(app => app.Platform == PrefillPlatform.Steam);
            var ended = terminal is null ? "not started" : terminal.Status.ToString();

            if (order == RemovalOrder.WhileThePrefillRuns)
            {
                if (answer is not AcceptedResult { Value: OperationStartResponse { Status: OperationStartStatus.Queued } })
                    wrong.Add($"{order}: a Steam service removal asked for while a Steam prefill run was running was "
                        + $"not parked on a waiting card (answer {answer.GetType().Name}, removal ended {ended})");
                if (rust.Runs > 0 || !cachedKept)
                    wrong.Add($"{order}: a Steam service removal started while a Steam prefill run was running "
                        + $"(remover runs {rust.Runs}, removal ended {ended}, "
                        + $"Steam prefill Cached records kept {cachedKept}), so the run can save a Cached record after "
                        + "the removal's delete for an app whose files the removal deleted");
            }
            else if (terminal?.Status != OperationStatus.Completed || rust.Runs == 0 || cachedKept)
            {
                wrong.Add($"{order}: a Steam service removal asked for after the prefill run ended did not run "
                    + $"(answer {answer.GetType().Name}, removal ended {ended}, "
                    + $"remover runs {rust.Runs}, Steam prefill Cached records kept {cachedKept})");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }
}
