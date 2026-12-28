using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The evicted mark on a game or a service follows the downloads behind it: it goes when they are reset, the row goes
/// with the last download that proves cached files, and a cache clear sets it also when the app stops before the end.
/// </summary>
public sealed partial class CacheScanDetectionPhaseTests
{
    [Fact]
    public async Task ResetEvictionsTakesEveryGameAndServiceOutOfTheEvictedItemsAsync()
    {
        await using RepairRun run = await RepairRun.CreateAsync(("alpha", ["access.log"], false));
        EvictionScope[] scopes = Enum.GetValues<EvictionScope>();
        foreach (EvictionScope scope in scopes)
        {
            await SeedEvictedTargetAsync(run.Database, scope, cachedDownloadLeft: false);
        }
        // The page has the list open, so the app holds an answer from before the reset.
        Assert.Equal(scopes.Length, (await EvictedItemsAsync(run)).Count);
        await using var request = new AppDbContext(run.Database.Options);
        var queue = new OperationWaitlistService(
            run.Tracker,
            OperationConflictTestServices.Create(run.Tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        StatsController controller =
            CacheScanGateTests.NewStatsController(request, run.Tracker, queue, run.Repairs, run.Scan);

        ActionResult<EvictionResetResponse> answer = await controller.ResetEvictionsAsync();

        EvictionResetResponse reset =
            Assert.IsType<EvictionResetResponse>(Assert.IsType<OkObjectResult>(answer.Result).Value);
        Assert.Equal(scopes.Length, reset.Reset);
        List<string> left = await EvictedItemsAsync(run);
        Assert.True(left.Count == 0,
            $"the reset said that {reset.Reset} downloads are back to normal, and the Evicted Items still list: "
            + string.Join(", ", left));
    }

    /// <summary>
    /// A download that moved no bytes never put a file in the cache, so it does not bring back the game or service
    /// whose evicted records were removed.
    /// </summary>
    [Fact]
    public async Task ARemovedGameOrServiceStaysGoneBesideADownloadWithoutBytesAsync()
    {
        List<string> wrong = [];
        foreach (EvictionScope scope in Enum.GetValues<EvictionScope>())
        {
            foreach (bool endedByTheRepair in new[] { false, true })
            {
                await using RepairRun run = await RepairRun.CreateAsync(("alpha", ["access.log"], false));
                await SeedEvictedTargetAsync(run.Database, scope, cachedDownloadLeft: true, cachedBytes: 0);
                if (endedByTheRepair)
                {
                    // The stop arrives once the child has rewritten the log, and the repair finishes the removal.
                    run.Rust.OnRun = (index, operationId) =>
                    {
                        if (index == 1)
                        {
                            run.Tracker.CancelOperation(operationId);
                        }
                        return Task.CompletedTask;
                    };
                }

                Guid removalId = await StartTargetRemovalAsync(run.Scan, scope);
                OperationInfo ended = await WaitForTerminalAsync(run.Tracker, removalId);
                await run.WaitForCompletedRepairAsync(removalId);

                Assert.Equal(endedByTheRepair ? OperationStatus.Canceled : OperationStatus.Completed, ended.Status);
                await using var verify = new AppDbContext(run.Database.Options);
                Assert.False(await verify.Downloads.AnyAsync(download => download.IsEvicted));
                List<bool> rows = await DetectionRowsAsync(verify);
                if (rows.Count > 0)
                {
                    wrong.Add($"{scope}, removal ended by {(endedByTheRepair ? "its repair" : "the job")}: "
                        + $"its entry is still stored, marked evicted = {rows[0]}");
                }
            }
        }

        Assert.True(wrong.Count == 0,
            "a download without bytes brought the removed entry back as cached:\n" + string.Join("\n", wrong));
    }

    /// <summary>
    /// The clear commits the evicted marks of the downloads and then follows them up in further steps. A database that
    /// refuses one of these steps ends the first pass there, as the end of the app would, and the repair runs again.
    /// </summary>
    [Fact]
    public async Task ACacheClearStoppedInItsLastStepsIsFinishedByItsRepairAsync()
    {
        (string Step, string Table, string Writes)[] stops =
        [
            ("the marks of the games", "CachedGameDetections", "UPDATE"),
            ("the marks of the services", "CachedServiceDetections", "UPDATE"),
            ("the entry of a game that had none", "CachedGameDetections", "INSERT"),
            ("the entry of a service that had none", "CachedServiceDetections", "INSERT"),
            ("the corruption results", "CachedCorruptionDetections", "UPDATE"),
            ("the totals", "CachedDetectionSummaries", "INSERT OR UPDATE")
        ];
        List<string> wrong = [];
        foreach ((string step, string table, string writes) in stops)
        {
            await using TestDatabase database = await TestDatabase.CreateAsync();
            using var harness = new DatabaseReconciliation(database, database.Options);
            DateTime clearStartedAt = DateTime.UtcNow.AddMinutes(-10);
            await SeedClearedCacheAsync(database, clearStartedAt);
            OperationRepairSource source = ClearSource("default", keyScheme: null, receiptPath: null);
            source.NativeCompletionAccepted = true;
            OperationRepair repair = ClearRepair(clearStartedAt, OperationStatus.Completed, source);
            await TestDatabase.RefuseWritesAsync(database.Factory, table, writes);
            await Assert.ThrowsAnyAsync<Exception>(() =>
                harness.Scan.EvictClearedSourcesAsync(repair, skipsCacheScan: true, CancellationToken.None));
            await TestDatabase.AllowWritesAsync(database.Factory);
            await using (var between = new AppDbContext(database.Options))
            {
                Assert.True(await between.Downloads.AllAsync(download => download.IsEvicted),
                    $"the pass stopped at {step} before it marked the downloads, so the case proves nothing");
            }

            await harness.Scan.EvictClearedSourcesAsync(repair, skipsCacheScan: true, CancellationToken.None);

            await using var verify = new AppDbContext(database.Options);
            List<string> unfinished =
            [
                .. await verify.CachedGameDetections
                    .Where(game => !game.IsEvicted)
                    .Select(game => $"{game.GameName} shows as cached with {game.TotalSizeBytes} bytes")
                    .ToListAsync(),
                .. await verify.CachedServiceDetections
                    .Where(service => !service.IsEvicted)
                    .Select(service => $"{service.ServiceName} shows as cached with {service.TotalSizeBytes} bytes")
                    .ToListAsync()
            ];
            if (!await verify.CachedGameDetections.AnyAsync(game => game.SteamAppId == 20))
            {
                unfinished.Add("Game 20 is missing from the Evicted Items");
            }
            if (!await verify.CachedServiceDetections.AnyAsync(service => service.ServiceName == "xboxlive"))
            {
                unfinished.Add("xboxlive is missing from the Evicted Items");
            }
            if (await verify.CachedCorruptionDetections.AnyAsync(row => row.ServiceName == "steam" && row.RemovalAllowed))
            {
                unfinished.Add("the corruption results still offer files that are gone");
            }
            ulong total = (await verify.CachedDetectionSummaries.SingleAsync()).IdentifiedCacheBytes;
            if (total != 0)
            {
                unfinished.Add($"the total still counts {total} bytes");
            }
            if (unfinished.Count > 0)
            {
                wrong.Add($"stopped at {step}: {string.Join("; ", unfinished)}");
            }
        }

        Assert.True(wrong.Count == 0,
            "the repair of a cleared cache left its last steps undone:\n" + string.Join("\n", wrong));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADetectionThatStartedTheDetectorNotifiesPrefillPagesOnceAsync(bool incremental)
    {
        await using GameDetectionVisibilityRaceTests.DetectionRun run = await GameDetectionVisibilityRaceTests.DetectionRun.CreateAsync();

        (OperationInfo terminal, int prefillChanges) = await RunAndCountPrefillChangesAsync(run, incremental);

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        Assert.Equal(1, prefillChanges);
    }

    [Fact]
    public async Task ACanceledDetectionAfterTheDetectorStartedNotifiesPrefillPagesOnceAsync()
    {
        await using GameDetectionVisibilityRaceTests.DetectionRun run = await GameDetectionVisibilityRaceTests.DetectionRun.CreateAsync();
        run.CancelAtStage = "signalr.gameDetect.writing";

        (OperationInfo terminal, int prefillChanges) = await RunAndCountPrefillChangesAsync(run, incremental: false);

        Assert.Equal(OperationStatus.Canceled, terminal.Status);
        Assert.Equal(1, prefillChanges);
    }

    [Fact]
    public async Task AFailedDetectionAfterTheDetectorStartedNotifiesPrefillPagesOnceAsync()
    {
        await using GameDetectionVisibilityRaceTests.DetectionRun run = await GameDetectionVisibilityRaceTests.DetectionRun.CreateAsync();
        run.Measure = (_, _) => throw new InvalidOperationException("detector failed after launch");

        (OperationInfo terminal, int prefillChanges) = await RunAndCountPrefillChangesAsync(run, incremental: false);

        Assert.Equal(OperationStatus.Failed, terminal.Status);
        Assert.Equal(1, prefillChanges);
    }

    [Fact]
    public async Task ADetectionThatEndedBeforeTheDetectorStartedDoesNotNotifyPrefillPagesAsync()
    {
        await using GameDetectionVisibilityRaceTests.DetectionRun run = await GameDetectionVisibilityRaceTests.DetectionRun.CreateAsync();
        run.CancelAtStage = "signalr.gameDetect.starting.full";

        (OperationInfo terminal, int prefillChanges) = await RunAndCountPrefillChangesAsync(run, incremental: false);

        Assert.Equal(OperationStatus.Canceled, terminal.Status);
        Assert.Equal(0, prefillChanges);
    }

    private static async Task<(OperationInfo Terminal, int PrefillChanges)> RunAndCountPrefillChangesAsync(
        GameDetectionVisibilityRaceTests.DetectionRun run,
        bool incremental)
    {
        Func<string, object?, Task>? inner = run.Notifications.OnSend;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int prefillChanges = 0;
        run.Notifications.OnSend = (eventName, value) =>
        {
            if (eventName == SignalREvents.PrefillCacheChanged)
            {
                Interlocked.Increment(ref prefillChanges);
            }
            if (eventName == SignalREvents.GameDetectionComplete)
            {
                completed.TrySetResult();
            }
            return inner is null ? Task.CompletedTask : inner(eventName, value);
        };

        Guid id = (await run.Detection.StartDetectionAsync(
            new RunNotice(NotificationMode.All, RunTrigger.Manual),
            incremental))!.Value;
        OperationInfo terminal = await run.WaitForTerminalAsync(id).WaitAsync(TimeSpan.FromSeconds(10));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await run.WaitForCompletedRepairAsync(id);
        await Task.Delay(100);
        return (terminal, Volatile.Read(ref prefillChanges));
    }

    /// <summary>What the page lists under Evicted Items.</summary>
    private static async Task<List<string>> EvictedItemsAsync(RepairRun run)
    {
        GameCacheDetectionService.DetectionOperationResponse page = (await run.Detection.GetCachedDetectionAsync())!;
        return
        [
            .. page.Games!.Where(game => game.IsEvicted).Select(game => $"{game.GameName} ({game.Service})"),
            .. page.Services!.Where(service => service.IsEvicted).Select(service => service.ServiceName)
        ];
    }

    /// <summary>
    /// Downloads of two games and two services that all ended before the clear, a detection row for one of each, the
    /// totals of these rows and a corruption result.
    /// </summary>
    private static async Task SeedClearedCacheAsync(TestDatabase database, DateTime clearStartedAt)
    {
        DateTime ended = clearStartedAt.AddMinutes(-1);
        Guid corruptionScanId = Guid.NewGuid();
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.Downloads.AddRange(
                ClearedDownload("game", "default", ended, steamAppId: 10),
                ClearedDownload("game-without-a-row", "default", ended, steamAppId: 20),
                ClearedDownload("service", "default", ended, service: "wsus"),
                ClearedDownload("service-without-a-row", "default", ended, service: "xboxlive"));
            seed.CachedGameDetections.Add(CachedGame(10, totalSizeBytes: 1024));
            seed.CachedServiceDetections.Add(CachedService("wsus"));
            seed.CachedCorruptionScans.Add(new CachedCorruptionScan
            {
                ScanId = corruptionScanId,
                DetectionMode = CorruptionDetectionMode.RepeatedMiss,
                IsCurrent = true,
                Threshold = 3,
                LookbackDays = 30,
                ContractVersion = CorruptionReport.SupportedContractVersion,
                Status = "completed",
                StartedAtUtc = ended,
                CompletedAtUtc = ended
            });
            seed.CachedCorruptionDetections.AddRange(
                new CachedCorruptionDetection
                {
                    ScanId = corruptionScanId,
                    ServiceName = "steam",
                    DatasourceName = "default",
                    CorruptedChunkCount = 1,
                    CandidatesJson = "[]",
                    RemovalAllowed = true,
                    LastDetectedUtc = ended
                },
                new CachedCorruptionDetection
                {
                    ScanId = corruptionScanId,
                    ServiceName = "__scan_projection__",
                    DatasourceName = "__aggregate__",
                    CandidatesJson = JsonSerializer.Serialize(
                        new CachedCorruptionProjection
                        {
                            Settings = new CorruptionScanSettings { Threshold = 3, LookbackDays = 30 },
                            DetectionCounts = []
                        },
                        JsonSerializerOptions.Web),
                    LastDetectedUtc = ended
                });
            await seed.SaveChangesAsync();
        }
        await new GameCacheDetectionDataService(database.Factory, NullLogger<GameCacheDetectionDataService>.Instance)
            .RefreshDiskSummaryAsync();
    }
}
