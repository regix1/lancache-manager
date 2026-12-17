using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A game or service removal's log step that a Cancel or Force stop reaches after the purge child published its
/// rewrite has already removed the game's lines from the access log. The stop lets that child finish, and the step's
/// history delete then runs to its end too, so the removal never leaves rows whose log lines and cache files are gone.
/// </summary>
public sealed class StopAfterRemovalPurgePublishedTests
{
    private const long SteamAppId = 570;

    private enum Stop
    {
        Cancel,
        ForceStop
    }

    [Fact]
    public async Task AStopAfterTheRemovalPurgePublishedStillDeletesTheHistoryAsync()
    {
        var wrong = new List<string>();
        var members = 0;
        foreach (var type in new[] { OperationType.GameRemoval, OperationType.ServiceRemoval })
        {
            foreach (var stop in Enum.GetValues<Stop>())
            {
                var root = Path.Combine(Path.GetTempPath(), "lm-stop-after-purge-" + Guid.NewGuid().ToString("N"));
                await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, type);
                var rust = harness.Rust;
                rust.BetaSucceeds = true;
                rust.ReportUrls.Add("/report/url");
                if (type == OperationType.GameRemoval)
                {
                    rust.ReportDepotIds.Add(1);
                }
                await using (var seed = rust.Contexts.CreateDbContext())
                {
                    foreach (var datasource in new[] { "alpha", "beta" })
                    {
                        RemovalLogStepTests.AddRow(seed, datasource, "steam", SteamAppId, depotId: 1, "/depot/1/" + datasource);
                    }
                    await seed.SaveChangesAsync();
                }
                var cancellation = new OperationCancellationService(
                    harness.Tracker,
                    new ProcessManager(NullLogger<ProcessManager>.Instance),
                    harness.Owner,
                    NullLogger<OperationCancellationService>.Instance);

                // The stop lands once alpha's purge has published its rewrite and before the child exits.
                Task<bool>? stopped = null;
                var stoppedWhileRunning = false;
                rust.OnLinePurged = (datasource, _) =>
                {
                    if (datasource != "alpha" || stopped is not null)
                    {
                        return;
                    }
                    var removal = Assert.Single(harness.Tracker.GetActiveOperations(type));
                    stoppedWhileRunning = !removal.Status.IsTerminal();
                    stopped = stop == Stop.Cancel
                        ? Task.FromResult(cancellation.Cancel(removal.Id) == OperationCancelResult.Requested)
                        : cancellation.ForceKillAsync(removal.Id);
                };

                var config = harness.CreateConfig(type, RemovalLogStepTests.Metrics(type), async (operationId, cancellationToken, report) =>
                {
                    if (type == OperationType.GameRemoval)
                    {
                        var game = await harness.Manager.RemoveGameFromCacheAsync(
                            SteamAppId,
                            RemovalLogStepTests.Progress(report),
                            operationId,
                            cancellationToken);
                        return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
                    }

                    var service = await harness.Manager.RemoveServiceFromCacheAsync(
                        "steam",
                        RemovalLogStepTests.Progress(report),
                        operationId,
                        removalMode: null,
                        cancellationToken);
                    return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
                });
                var operationId = await TrackedRemovalOperationRunner.StartAsync(
                    harness.Tracker,
                    harness.NotificationService,
                    config);

                var ended = await RemovalBesideSteamPrefillRunTests.WaitForTerminalAsync(harness, operationId);
                int alphaRowsAtEnd;
                await using (var check = rust.Contexts.CreateDbContext())
                {
                    alphaRowsAtEnd = await check.Downloads.CountAsync(
                        download => download.Datasource == "alpha" && download.Service == "steam");
                }

                Assert.True(stopped is not null && stoppedWhileRunning,
                    $"{type}, {stop}: the stop never landed while alpha's published purge ran, so this case proves nothing");
                Assert.True(await stopped!, $"{type}, {stop}: the stop was not accepted, so this case proves nothing");
                if (ended is null || alphaRowsAtEnd != 0)
                {
                    wrong.Add($"{type}, {stop}: the removal ended {ended?.Status.ToString() ?? "never"} with "
                        + $"{alphaRowsAtEnd} history row(s) of alpha left, whose log lines its purge had already removed");
                }
                members++;
            }
        }

        Assert.True(members > 0, "no removal was run, so the rule checked nothing");
        Assert.True(wrong.Count == 0,
            "a removal stopped after its purge published kept the history of what it removed:\n" + string.Join("\n", wrong));
    }
}
