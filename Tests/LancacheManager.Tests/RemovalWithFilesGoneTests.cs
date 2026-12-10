using System.Reflection;
using System.Runtime.Versioning;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A game or service removal whose cache steps deleted the files has done what the person asked: the entity is no
/// longer on disk, so it must leave the Games or Services list and the run must not read as a failed removal that a
/// person would retry. A failure after the files went (a log step on every datasource, or the detection row delete
/// at the end) is named on the card as a warning instead. Each removal is asked for through its shipped route.
/// </summary>
public sealed class RemovalWithFilesGoneTests
{
    private const long SteamAppId = 570;
    private const string NamedService = "xbox";
    private const string NamedGame = "Halo";
    private const string NamedGameKey = "9N1";
    private const string EpicAppId = "A1";

    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.ServiceRemoval)]
    public async Task ARemovalWhoseLogStepFailedOnEveryDatasourceAfterTheFilesWentEndsCompletedAndDropsTheRowAsync(
        OperationType type)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), type);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            RemovalLogStepTests.AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            RemovalLogStepTests.AddRow(seed, "beta", "steam", SteamAppId, depotId: 2, "/depot/2/beta");
            AddDetectionRow(seed, type);
            await seed.SaveChangesAsync();
        }
        // The log step of each datasource meets a database fault after its cache step deleted the files; the repair
        // after the run reads the logs again.
        var reads = 0;
        harness.Importer.OnRead = _ => Interlocked.Increment(ref reads) <= 2
            ? Task.FromException<bool>(new InvalidOperationException("Injected database fault in the log step."))
            : Task.FromResult(true);

        var (refused, terminal) = await RunThroughRouteAsync(harness, type);
        Assert.True(refused is null, refused);
        bool rowLeft;
        await using (var check = rust.Contexts.CreateDbContext())
        {
            rowLeft = await DetectionRowLeftAsync(check, type);
        }

        Assert.True(
            terminal!.Status == OperationStatus.Completed,
            $"a {type} whose cache steps deleted the files on alpha and beta, and whose log steps then failed on both, "
            + $"ended {terminal.Status} ({terminal.Message}) instead of Completed with the datasources named");
        Assert.Equal(
            "alpha, beta",
            Assert.Single(terminal.Warnings, warning => warning.StageKey == "common.notifications.warnings.datasourcesFailed")
                .Context["datasources"]);
        Assert.False(rowLeft, $"the {type} deleted the files on every datasource, yet its detection row is still listed");
    }

    /// <summary>
    /// Every removal flavor deletes its detection row once its files and download history are gone. A database fault
    /// in that last delete leaves the row for the next detection; it must not end the run as a failed removal.
    /// Each flavor's public removal on the cache manager is a member; Epic's runs through its route on its own
    /// controller, as its stand-in remover is a shell script and the shipped image is Linux.
    /// </summary>
    [LinuxFact]
    [SupportedOSPlatform("linux")]
    public async Task EveryRemovalWhoseDetectionRowDeleteFaultsAfterTheFilesWentEndsCompletedAsync()
    {
        var members = new Dictionary<string, Func<Task<string?>>>
        {
            [nameof(CacheManagementService.RemoveGameFromCacheAsync)] = () => HarnessRemovalAsync(
                OperationType.GameRemoval,
                named: false,
                check => check.Downloads.AnyAsync(download => download.SteamAppId == SteamAppId)),
            [nameof(CacheManagementService.RemoveNamedGameFromCacheAsync)] = () => HarnessRemovalAsync(
                OperationType.GameRemoval,
                named: true,
                check => check.Downloads.AnyAsync(download => download.XboxAppId == NamedGameKey)),
            [nameof(CacheManagementService.RemoveServiceFromCacheAsync)] = () => HarnessRemovalAsync(
                OperationType.ServiceRemoval,
                named: false,
                check => check.Downloads.AnyAsync(download => download.Service == "steam")),
            [nameof(CacheManagementService.RemoveEpicGameFromCacheAsync)] = EpicRemovalAsync
        };
        var removals = typeof(CacheManagementService)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Where(method => method.Name.StartsWith("Remove", StringComparison.Ordinal)
                && method.Name.EndsWith("FromCacheAsync", StringComparison.Ordinal))
            .Select(method => method.Name)
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(removals);
        Assert.True(
            removals.SetEquals(members.Keys),
            $"the cache manager's removals are {string.Join(", ", removals.Order())}; each needs its case here");

        var wrong = new List<string>();
        foreach (var (member, run) in members)
        {
            if (await run() is { } problem)
            {
                wrong.Add($"{member}: {problem}");
            }
        }

        Assert.True(
            wrong.Count == 0,
            "a removal whose files and download history were gone, and whose detection row delete then met a "
            + "database fault, did not end Completed:\n" + string.Join("\n", wrong));
    }

    private static async Task<string?> HarnessRemovalAsync(
        OperationType type,
        bool named,
        Func<AppDbContext, Task<bool>> historyLeft)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), type);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        if (named)
        {
            rust.NamedGame = (NamedService, NamedGame, NamedGameKey);
        }
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            foreach (var datasource in new[] { "alpha", "beta" })
            {
                if (named)
                {
                    NamedGameRemovalArgumentTests.AddRow(seed, datasource, NamedGame, NamedGameKey, "/target/" + datasource);
                }
                else
                {
                    RemovalLogStepTests.AddRow(seed, datasource, "steam", SteamAppId, depotId: 2, "/depot/2/" + datasource);
                }
            }
            if (named)
            {
                seed.CachedGameDetections.Add(new CachedGameDetection { GameName = NamedGame, Service = NamedService, XboxAppId = NamedGameKey });
            }
            else
            {
                AddDetectionRow(seed, type);
            }
            await seed.SaveChangesAsync();
        }
        await TestDatabase.RefuseDeletesAsync(
            rust.Contexts,
            type == OperationType.ServiceRemoval ? "CachedServiceDetections" : "CachedGameDetections");

        var (refused, terminal) = await RunThroughRouteAsync(harness, type);
        if (refused is not null)
        {
            return refused;
        }
        await using var check = rust.Contexts.CreateDbContext();
        return Problem(
            terminal!.Status == OperationStatus.Completed,
            $"{terminal.Status} ({terminal.Message})",
            await historyLeft(check),
            named
                ? await check.CachedGameDetections.AnyAsync(detection => detection.XboxAppId == NamedGameKey)
                : await DetectionRowLeftAsync(check, type));
    }

    [SupportedOSPlatform("linux")]
    private static async Task<string?> EpicRemovalAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.Add(EpicDetectionRemovalTests.EpicDownload(EpicAppId));
            seed.CachedGameDetections.Add(EpicDetectionRemovalTests.EpicDetectionRow(EpicAppId));
            await seed.SaveChangesAsync();
        }
        await TestDatabase.RefuseDeletesAsync(database.Factory, "CachedGameDetections");
        var root = Root();
        Directory.CreateDirectory(root);
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        try
        {
            var notifications = (NamedRemovalCountAgreementTests.RemovalEndRecorder)(object)
                DispatchProxy.Create<ISignalRNotificationService, NamedRemovalCountAgreementTests.RemovalEndRecorder>();
            var (_, controller, operationState) = EpicDetectionRemovalTests.Removal(
                database, root, processManager, (ISignalRNotificationService)(object)notifications);
            await operationState.StartAsync(CancellationToken.None);
            try
            {
                await File.WriteAllTextAsync(Path.Combine(root, "cache", EpicAppId + "-a"), EpicAppId);
                // DELETE /api/games/epic/Fortnite?scope=cacheFiles&epicAppId=A1
                var answer = await controller.RemoveEpicGameFromCacheAsync(
                    "Fortnite", CancellationToken.None, CacheRemovalScope.CacheFiles, EpicAppId);
                Assert.Equal(StatusCodes.Status202Accepted, Assert.IsAssignableFrom<ObjectResult>(answer).StatusCode);
                var ended = await notifications.Ended.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await using var check = database.Factory.CreateDbContext();
                return Problem(
                    ended.Success,
                    ended.Success ? "Completed" : $"Failed ({ended.StageKey})",
                    await check.Downloads.AnyAsync(download => download.EpicAppId == EpicAppId),
                    await check.CachedGameDetections.AnyAsync(detection => detection.EpicAppId == EpicAppId));
            }
            finally
            {
                await NamedRemovalCountAgreementTests.StopStoreAsync(operationState);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Asks for the removal through its shipped route (the named route when the harness removes a named game) and
    /// waits for the run's end. The repair that follows is not waited for: with the detection table refusing deletes
    /// it can keep retrying. Returns why the case proves nothing when the route started no run.
    /// </summary>
    private static async Task<(string? Refused, OperationInfo? Terminal)> RunThroughRouteAsync(
        RemovalRepairHarness harness,
        OperationType type)
    {
        IActionResult answer;
        RunFixture? prefill = null;
        try
        {
            if (type == OperationType.ServiceRemoval)
            {
                answer = await harness.CreateCacheController()
                    .ClearServiceCacheAsync("steam", CancellationToken.None, CacheRemovalScope.CacheFiles);
            }
            else
            {
                prefill = await RunFixture.CreateAsync();
                RemovalBesideSteamPrefillRunTests.WireDaemon(prefill, harness);
                var queue = RemovalBesideSteamPrefillRunTests.ShippedQueue(harness);
                var games = harness.CreateGamesController(queue.Queue, queue.Checker, prefill.Daemon);
                answer = harness.Rust.NamedGame is null
                    ? await games.RemoveGameFromCacheAsync(SteamAppId, CancellationToken.None, CacheRemovalScope.CacheFiles)
                    : await games.RemoveNamedGameFromCacheAsync(
                        NamedService, NamedGame, CancellationToken.None, CacheRemovalScope.CacheFiles, NamedGameKey);
            }

            Guid? started = answer switch
            {
                AcceptedResult { Value: CacheOperationResponse { OperationId: { } serviceRemoval } } => serviceRemoval,
                AcceptedResult { Value: GameRemovalStartResponse { OperationId: var gameRemoval } } => gameRemoval,
                _ => null
            };
            if (started is null)
            {
                return ($"the route answered {answer.GetType().Name}, so this case proves nothing", null);
            }

            return (null, await harness.WaitForTerminalAsync(started.Value));
        }
        finally
        {
            if (prefill is not null)
            {
                await prefill.DisposeAsync();
            }
        }
    }

    private static string? Problem(bool completed, string ending, bool historyLeft, bool detectionLeft) =>
        historyLeft
            ? "the download history of the target was still there, so this case proves nothing"
            : !detectionLeft
                ? "the detection row was gone, so its delete was never refused and this case proves nothing"
                : completed
                    ? null
                    : $"the files and download history were gone and only the detection row delete faulted, yet the run ended {ending}";

    private static void AddDetectionRow(AppDbContext seed, OperationType type)
    {
        if (type == OperationType.ServiceRemoval)
        {
            seed.CachedServiceDetections.Add(new CachedServiceDetection { ServiceName = "steam" });
            return;
        }
        seed.CachedGameDetections.Add(new CachedGameDetection { SteamAppId = SteamAppId, GameName = "Dota 2" });
    }

    private static Task<bool> DetectionRowLeftAsync(AppDbContext check, OperationType type) =>
        type == OperationType.ServiceRemoval
            ? check.CachedServiceDetections.AnyAsync(detection => detection.ServiceName == "steam")
            : check.CachedGameDetections.AnyAsync(detection => detection.SteamAppId == SteamAppId);

    private static string Root() => CanceledClearCacheScanTests.NewRoot("removal-files-gone");
}
