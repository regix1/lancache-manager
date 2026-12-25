using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A service or game removal whose log step did not finish ends its operation, and a repair then finishes the step and
/// deletes the prefill "Cached" records of what was removed. A Steam prefill run that is going on by then has
/// downloaded its games after the files were deleted, so those games must still read as cached once the repair ended,
/// or the action that would bring the two together (a prefill Start, a Retry, the repair a restart resumes) is refused
/// with its reason. The repair is OperationRepairTests.DispatchHarness's, held or failed in its read of the log, and
/// the prefill run is RunFixture's (PrefillRunTests.cs), which saves its records where the repair deletes them.
/// CacheClearRepairBesidePrefillStartTests.cs and PrefillRemovalGateTests.cs hold the same rule for a cache clear.
/// </summary>
public sealed class RemovalRepairBesideSteamPrefillRunTests
{
    private enum StartOrder
    {
        WhileTheRepairRuns,
        AfterTheRepairEnds
    }

    private enum GameOrder
    {
        FinishesBeforeTheRepairBegins,
        FinishesWhileTheRepairRuns
    }

    /// <summary>What the repair of a removal on datasource "alpha" finds at its start.</summary>
    private enum LogFolder
    {
        Answers,
        DoesNotAnswer,
        DatasourceRemoved,
        DatasourceMoved
    }

    private const string SteamAppId = "570";
    private const string OverlapKey = "errors.conflict.overlappingEntity";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    [Theory]
    [InlineData(OperationType.ServiceRemoval)]
    [InlineData(OperationType.GameRemoval)]
    public async Task AGamePrefilledDuringARemovalsRepairStillReadsAsCachedAsync(OperationType type)
    {
        var wrong = new List<string>();
        foreach (StartOrder order in Enum.GetValues<StartOrder>())
        {
            await using RunFixture prefill = await RunFixture.CreateAsync();
            await using OperationRepairTests.DispatchHarness harness = await CreateHarnessAsync(NewRoot(), prefill);
            var log = new LogRead(harness);
            await harness.Owner.StartAsync(CancellationToken.None);
            Guid removalId = await EndWithUnfinishedLogStepAsync(harness, type);
            await log.Reached.Task.WaitAsync(Bound);
            if (order == StartOrder.AfterTheRepairEnds)
            {
                log.GoOn.TrySetResult();
                await WaitForRepairEndAsync(harness, removalId);
            }

            DaemonRun? run = null;
            string? refusal = null;
            try
            {
                run = await prefill.StartAsync(SteamAppId).WaitAsync(Bound);
            }
            catch (ConflictException exception)
            {
                // The app answers this refusal as a 409; the daemon is called directly here, so it arrives thrown.
                refusal = exception.StageKey;
            }

            if (run is not null)
            {
                await FinishGameAsync(harness, prefill, run);
            }
            log.GoOn.TrySetResult();
            await WaitForRepairEndAsync(harness, removalId);

            if (run is not null && !await ReadsAsCachedAsync(harness))
            {
                wrong.Add($"{order}: a Steam prefill was started, its game finished, and the game reads as not cached "
                    + "once the removal's repair ended, so the next prefill downloads it again");
            }
            if (run is null && (order == StartOrder.AfterTheRepairEnds || refusal != OverlapKey))
            {
                wrong.Add($"{order}: the Steam prefill Start was refused with {refusal}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Theory]
    [InlineData(OperationType.ServiceRemoval)]
    [InlineData(OperationType.GameRemoval)]
    public async Task ARetriedRemovalRepairKeepsTheGamesOfARunningPrefillCachedAsync(OperationType type)
    {
        var wrong = new List<string>();
        foreach (GameOrder order in Enum.GetValues<GameOrder>())
        {
            await using RunFixture prefill = await RunFixture.CreateAsync();
            await using OperationRepairTests.DispatchHarness harness = await CreateHarnessAsync(NewRoot(), prefill);
            // Every read of the log stops short, so the repair fails three times and its card offers Retry.
            harness.Importer.OnRead = _ => Task.FromResult(false);
            await harness.Owner.StartAsync(CancellationToken.None);
            Guid removalId = await EndWithUnfinishedLogStepAsync(harness, type);
            await OperationRepairTests.WaitForAsync(() => RepairError(harness, removalId) is not null);

            var log = new LogRead(harness);
            DaemonRun run = await prefill.StartAsync(SteamAppId).WaitAsync(Bound);
            if (order == GameOrder.FinishesBeforeTheRepairBegins)
            {
                await FinishGameAsync(harness, prefill, run);
            }

            string? refusal = null;
            try
            {
                Assert.True(await harness.Owner.RetryRepairAsync(removalId).WaitAsync(Bound),
                    $"{order}: the Retry found nothing to repair, so this case proves nothing");
                await log.Reached.Task.WaitAsync(Bound);
            }
            catch (ConflictException exception)
            {
                refusal = exception.StageKey;
            }

            if (order == GameOrder.FinishesWhileTheRepairRuns)
            {
                await FinishGameAsync(harness, prefill, run);
            }
            log.GoOn.TrySetResult();
            if (refusal is null)
            {
                await WaitForRepairEndAsync(harness, removalId);
            }

            if (!await ReadsAsCachedAsync(harness))
            {
                wrong.Add($"{order}: Retry of the failed removal ran beside a Steam prefill, and the game that prefill "
                    + "finished reads as not cached, so the next prefill downloads it again");
            }
            if (refusal is not null)
            {
                await ExpectRetryAfterTheRunAsync(harness, prefill, run, removalId, refusal, $"{order}", wrong);
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Theory]
    [InlineData(OperationType.ServiceRemoval)]
    [InlineData(OperationType.GameRemoval)]
    public async Task ARemovalResumedAfterARestartKeepsTheGamesOfARunningPrefillCachedAsync(OperationType type)
    {
        var wrong = new List<string>();
        foreach (GameOrder order in Enum.GetValues<GameOrder>())
        {
            // The app stops after the removal deleted its files and before its log step ended.
            string root = NewRoot();
            Guid removalId;
            await using (OperationRepairTests.DispatchHarness stopped = await OperationRepairTests.DispatchHarness.CreateAsync(root))
            {
                OperationRepair removal = NewSteamRemoval(stopped, type);
                removalId = removal.Id;
                await RunToTheLogStepAsync(stopped, removal);
            }

            // After the restart the prefill container is back with its run before the removal is resumed.
            await using RunFixture prefill = await RunFixture.CreateAsync(persistent: true);
            await using OperationRepairTests.DispatchHarness harness = await CreateHarnessAsync(root, prefill);
            var log = new LogRead(harness);
            DaemonRun run = await prefill.StartAsync(SteamAppId).WaitAsync(Bound);
            if (order == GameOrder.FinishesBeforeTheRepairBegins)
            {
                await FinishGameAsync(harness, prefill, run);
            }

            await harness.Owner.StartAsync(CancellationToken.None);
            await OperationRepairTests.WaitForAsync(
                () => log.Reached.Task.IsCompleted || RepairError(harness, removalId) is not null);
            if (order == GameOrder.FinishesWhileTheRepairRuns)
            {
                await FinishGameAsync(harness, prefill, run);
            }
            string? refusal = RepairError(harness, removalId);
            log.GoOn.TrySetResult();
            if (refusal is null)
            {
                await WaitForRepairEndAsync(harness, removalId);
            }

            if (!await ReadsAsCachedAsync(harness))
            {
                wrong.Add($"{order}: the removal resumed after the restart ran beside a Steam prefill, and the game that "
                    + "prefill finished reads as not cached, so the next prefill downloads it again");
            }
            if (refusal is not null)
            {
                await ExpectRetryAfterTheRunAsync(harness, prefill, run, removalId, refusal, $"{order}", wrong);
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>
    /// The unfinished log step can have shortened the log below the saved position, which would skip the lines written
    /// since. A refused repair waits for a Retry, so the refusal itself sets the position back.
    /// </summary>
    [Theory]
    [InlineData(OperationType.ServiceRemoval)]
    [InlineData(OperationType.GameRemoval)]
    public async Task ARepairRefusedAtTheStartImportsItsLogAgainBeforeARetryAsync(OperationType type)
    {
        var wrong = new List<string>();
        foreach (LogFolder folder in Enum.GetValues<LogFolder>())
        {
            string root = NewRoot();
            Guid removalId;
            await using (OperationRepairTests.DispatchHarness stopped = await OperationRepairTests.DispatchHarness.CreateAsync(root))
            {
                stopped.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 10 });
                OperationRepair removal = NewSteamRemoval(stopped, type);
                OperationRepairSource source = removal.Sources.Single();
                if (folder == LogFolder.DatasourceRemoved)
                {
                    source.Datasource = "removed";
                }
                if (folder == LogFolder.DatasourceMoved)
                {
                    source.LogRoot = Path.Combine(root, "former-logs");
                }
                removalId = removal.Id;
                await RunToTheLogStepAsync(stopped, removal);
            }

            await using RunFixture prefill = await RunFixture.CreateAsync(persistent: true);
            await using OperationRepairTests.DispatchHarness harness = await CreateHarnessAsync(root, prefill);
            DaemonRun run = await prefill.StartAsync(SteamAppId).WaitAsync(Bound);
            string alphaLogs = harness.Datasources.GetDatasource("alpha")!.LogPath;
            TaskCompletionSource<bool>? mount = folder == LogFolder.DoesNotAnswer
                ? await StalledCacheMountReasonTests.StallAsync(alphaLogs)
                : null;
            try
            {
                await harness.Owner.StartAsync(CancellationToken.None);
                await OperationRepairTests.WaitForAsync(() => RepairError(harness, removalId) is not null);
            }
            finally
            {
                mount?.TrySetResult(true);
            }
            // The Retry reads the folder again, and the mount refuses that while the unanswered read still runs.
            await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(alphaLogs).WaitAsync(Bound);

            string refusal = RepairError(harness, removalId)!;
            long position = harness.State.GetLogSourcePositions("alpha")["access.log"];
            long expected = folder == LogFolder.Answers ? 0 : 10;
            if (position != expected)
            {
                wrong.Add($"{folder}: the refused repair left the start line at {position} instead of {expected}");
            }
            if (folder == LogFolder.Answers
                && !harness.Notifications.Events.Any(sent => sent.EventName == SignalREvents.ServiceCountsChanged))
            {
                wrong.Add($"{folder}: the reset held the log and did not tell the count pages when it ended");
            }
            await ExpectRetryAfterTheRunAsync(harness, prefill, run, removalId, refusal, $"{folder}", wrong);
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>The repair's read of the log: <see cref="Reached"/> once it began, held until <see cref="GoOn"/>.</summary>
    private sealed class LogRead
    {
        internal LogRead(OperationRepairTests.DispatchHarness harness)
        {
            harness.Importer.OnRead = async _ =>
            {
                Reached.TrySetResult();
                await GoOn.Task;
                return true;
            };
        }

        internal TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource GoOn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static string NewRoot() =>
        Path.Combine(Path.GetTempPath(), "lm-removal-repair-beside-prefill-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// A repair owner that is not started yet, with the prefill daemon resolvable from its services. The daemon reads
    /// the owner's tracker, shares its wait queue and saves its Cached records into its database.
    /// </summary>
    internal static async Task<OperationRepairTests.DispatchHarness> CreateHarnessAsync(string root, RunFixture prefill)
    {
        IOperationWaitlist? queue = null;
        OperationRepairTests.DispatchHarness harness = await OperationRepairTests.DispatchHarness.CreateAsync(
            root,
            start: false,
            registrations: services => services
                .AddSingleton(prefill.Daemon)
                .AddSingleton<IOperationWaitlist>(_ => queue!));
        queue = new OperationWaitlistService(
            harness.Repairs.Tracker,
            DispatchProxy.Create<IOperationConflictChecker, NullReturningProxy>(),
            NullLogger<OperationWaitlistService>.Instance);
        ServiceProvider daemonServices = new ServiceCollection()
            .AddSingleton(prefill.Daemon)
            .AddSingleton(queue)
            .BuildServiceProvider();
        PrefillRunTests.SetField(prefill.Daemon, "_operationTracker", harness.Repairs.Tracker);
        PrefillRunTests.SetField(prefill.Daemon, "_services", daemonServices);
        PrefillRunTests.SetField(prefill.Daemon, "_cacheService", CacheRecords(harness));
        return harness;
    }

    internal static PrefillCacheService CacheRecords(OperationRepairTests.DispatchHarness harness) =>
        new(harness.RemovalRust.Contexts, NullLogger<PrefillCacheService>.Instance);

    /// <summary>A removal of the Steam service, or of the prefilled game, with the names its controller gives it.</summary>
    private static OperationRepair NewSteamRemoval(OperationRepairTests.DispatchHarness harness, OperationType type)
    {
        OperationRepair removal = harness.NewRemoval(type);
        RemovalMetrics names = type == OperationType.ServiceRemoval
            ? CacheController.CreateServiceRemovalMetrics("steam")
            : new RemovalMetrics { EntityKey = SteamAppId, EntityName = "Dota 2", EntityKind = "steam" };
        removal.Removal = new RemovalRepair
        {
            EntityKey = names.EntityKey,
            EntityName = names.EntityName,
            EntityKind = names.EntityKind
        };
        return removal;
    }

    /// <summary>The removal deletes its files, and its log step begins.</summary>
    private static async Task RunToTheLogStepAsync(OperationRepairTests.DispatchHarness harness, OperationRepair removal)
    {
        string datasource = removal.Sources.Single().Datasource;
        await harness.Owner.PrepareRepairAsync(removal, CancellationToken.None);
        await harness.Owner.StartWorkAsync(removal.Id, datasource, CancellationToken.None);
        await OperationRepairTests.AcceptSourceAsync(harness, removal.Id);
        await harness.Owner.MarkLogRewriteStartedAsync(removal.Id, datasource);
    }

    /// <summary>A removal whose log step failed ends, which starts its repair in the background.</summary>
    internal static async Task<Guid> EndWithUnfinishedLogStepAsync(
        OperationRepairTests.DispatchHarness harness, OperationType type, OperationRepair? removal = null)
    {
        removal ??= NewSteamRemoval(harness, type);
        using CancellationTokenSource removalStop = new();
        removal.Id = harness.Repairs.Tracker.RegisterOperation(
            type,
            removal.Name,
            removalStop,
            metadata: removal.Removal,
            ownerCompletes: true);
        await RunToTheLogStepAsync(harness, removal);
        await harness.Owner.FinishRepairAsync(removal.Id, false, false, "The log step failed.");
        harness.Repairs.Tracker.CompleteOperation(removal.Id, success: false, error: "The log step failed.");
        return removal.Id;
    }

    /// <summary>The run's game finishes with its depot while the run itself goes on, and the daemon saves it.</summary>
    private static async Task FinishGameAsync(
        OperationRepairTests.DispatchHarness harness, RunFixture prefill, DaemonRun run)
    {
        prefill.Client.Set(run, "downloading", 100, "completed");
        DaemonOperationPage page = prefill.Client.Pages[run.PrefillRunId];
        prefill.Client.Pages[run.PrefillRunId] = page with
        {
            Items =
            [
                page.Items[0] with
                {
                    Depots = [new DepotManifestProgressInfo { DepotId = 571, ManifestId = 5710, TotalBytes = 100 }]
                }
            ]
        };
        await prefill.RefreshAsync();
        Assert.True(prefill.Daemon.HasActiveRun(), "the prefill run ended with its game, so this case proves nothing");
        Assert.True(await ReadsAsCachedAsync(harness), "the finished game was never saved as cached, so this case proves nothing");
    }

    /// <summary>What the prefill game list reads.</summary>
    private static async Task<bool> ReadsAsCachedAsync(OperationRepairTests.DispatchHarness harness)
    {
        List<CachedAppInfo> cached = await CacheRecords(harness).GetCachedAppsAsync(PrefillPlatform.Steam);
        return cached.Any(app => app.AppId == SteamAppId);
    }

    internal static string? RepairError(OperationRepairTests.DispatchHarness harness, Guid removalId) =>
        harness.Repairs.Tracker.GetOperation(removalId)?.RepairError;

    internal static async Task WaitForRepairEndAsync(OperationRepairTests.DispatchHarness harness, Guid removalId)
    {
        await harness.WaitForCompletedAsync(removalId);
        await OperationRepairTests.WaitForAsync(
            () => harness.Repairs.Tracker.GetOperation(removalId) is not { Repairing: true });
    }

    /// <summary>A refused repair names its reason, and a Retry after the prefill run ended finishes the removal.</summary>
    private static async Task ExpectRetryAfterTheRunAsync(
        OperationRepairTests.DispatchHarness harness,
        RunFixture prefill,
        DaemonRun run,
        Guid removalId,
        string refusal,
        string order,
        List<string> wrong)
    {
        if (refusal != OverlapKey)
        {
            wrong.Add($"{order}: the repair was refused with {refusal} instead of naming the running prefill");
        }
        prefill.Client.Set(run, "completed", 100, "completed");
        await prefill.RefreshAsync();
        Assert.True(await harness.Owner.RetryRepairAsync(removalId).WaitAsync(Bound),
            $"{order}: a Retry after the prefill run ended was refused");
        await WaitForRepairEndAsync(harness, removalId);
    }
}
