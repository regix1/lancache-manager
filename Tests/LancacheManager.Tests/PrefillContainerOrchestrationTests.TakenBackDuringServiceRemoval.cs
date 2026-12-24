using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    private enum TakeBackStep
    {
        GameFinishes,
        ContainerIsTakenBack,
        RemovalEnds
    }

    // A container that did not answer at the start holds a prefill run the manager does not see, so a removal of its
    // service starts beside it. In every order of the run's game finishing, the container being taken back and the
    // removal ending, no "Cached" record is saved while the removal runs, a game that finished meanwhile is not called
    // cached afterwards (its files may be gone), and the run is listed with its end once the container is taken back.
    [Theory]
    [InlineData(PersistenceMode.KillOnRestart)]
    [InlineData(PersistenceMode.KeepAcrossRestart)]
    [InlineData(PersistenceMode.FullPersistence)]
    public async Task AContainerTakenBackBesideItsServiceRemovalSavesNoCachedRecordAsync(PersistenceMode mode)
    {
        TakeBackStep[] steps = Enum.GetValues<TakeBackStep>();
        var wrong = new List<string>();
        foreach (TakeBackStep[] order in
            from first in steps
            from second in steps.Where(step => step != first)
            select new[] { first, second, steps.Single(step => step != first && step != second) })
        {
            string? problem = await RunTakeBackAsync(mode, order);
            if (problem is not null)
            {
                wrong.Add($"{string.Join(", ", order)}: {problem}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private async Task<string?> RunTakeBackAsync(PersistenceMode mode, TakeBackStep[] order)
    {
        string root = Path.Combine(Path.GetTempPath(), "lm-take-back-during-removal-" + Guid.NewGuid().ToString("N"));
        await using RemovalRepairHarness harness =
            await RemovalRepairHarness.CreateProducerAsync(root, OperationType.ServiceRemoval);
        TestDbContextFactory database = harness.Rust.Contexts;
        await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(database);
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        string sessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        FakeContainer container = RunningPersistentContainer(sessionId);
        IDaemonClient client = DispatchProxy.Create<IDaemonClient, RunClient>();
        var steam = (RunClient)(object)client;

        // The daemon reads the state the removal writes, so it sees the cache generation the removal raises.
        ScheduledPrefillConfigDto config = Config(mode, steamEnabled: true);
        harness.State.SetScheduledPrefillConfig(config);
        DaemonDeps deps = MakeDeps(database, sessions, config, operationTracker: harness.Tracker) with { StateService = harness.State };
        var firstGateway = new RecordingContainerGateway();
        firstGateway.AddContainer(container);
        DaemonRun run;
        using (var first = new TestSteamDaemon(deps, firstGateway, () => client))
        {
            await first.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
            if (first.LastHeadlessSelfAuthAttempt is { } attempt) await attempt.WaitAsync(TestTimeout);
            PrefillResult started = await first.PrefillAsync(sessionId, appIds: ["20"], notificationMode: "silent")
                .WaitAsync(TestTimeout);
            run = first.GetRun(sessionId, started.RunId!.Value)!;
        }

        var gateway = new RecordingContainerGateway { HoldListContainers = true };
        gateway.AddContainer(container);
        using var daemon = new TestSteamDaemon(deps, gateway, () => client);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        gateway.HoldListContainers = false;
        Assert.Null(daemon.GetActivePersistentSession());
        Assert.False(daemon.HasActiveRun(), "the manager sees the silent container's run, so this case proves nothing");

        var inCacheStep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.BetaSucceeds = true;
        harness.Rust.OnRemoverRun = async remover =>
        {
            if (remover == 1)
            {
                inCacheStep.TrySetResult();
                await release.Task;
            }
        };
        string? generationBefore = harness.State.GetCacheGeneration();
        Guid removalId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            harness.CreateConfig(
                OperationType.ServiceRemoval,
                new RemovalMetrics { EntityKey = "steam", EntityName = "steam", EntityKind = "service" },
                async (operationId, cancellationToken, report) =>
                {
                    CacheManagementService.ServiceCacheRemovalReport service = await harness.Manager.RemoveServiceFromCacheAsync(
                        "steam",
                        (percent, stage, context, files, bytes) =>
                            report(new RemovalProgressUpdate(percent, stage, context, files, bytes)),
                        operationId,
                        removalMode: null,
                        cancellationToken);
                    return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
                }));
        await inCacheStep.Task.WaitAsync(TimeSpan.FromSeconds(30));
        string? generationAtStart = harness.State.GetCacheGeneration();
        Assert.NotEqual(generationBefore, generationAtStart);

        Task<DaemonSession?>? takeBack = null;
        bool removalRuns = true;
        bool savedBesideTheRemoval = false;
        foreach (TakeBackStep step in order)
        {
            switch (step)
            {
                case TakeBackStep.GameFinishes:
                    steam.Set(run, "completed", 100, "completed");
                    DaemonOperationPage page = steam.Pages[run.PrefillRunId];
                    steam.Pages[run.PrefillRunId] = page with
                    {
                        Items = [page.Items[0] with { Depots = [new DepotManifestProgressInfo { DepotId = 11, ManifestId = 12, TotalBytes = 100 }] }]
                    };
                    break;
                case TakeBackStep.ContainerIsTakenBack:
                    takeBack = daemon.AdoptRunningPersistentSessionAsync(CancellationToken.None);
                    // A take-back the removal holds answers once the removal ended, so the wait for it is bounded.
                    await Task.WhenAny(takeBack, Task.Delay(TimeSpan.FromSeconds(3)));
                    break;
                default:
                    release.TrySetResult();
                    OperationInfo ended = await harness.WaitForTerminalAsync(removalId);
                    Assert.Equal(OperationStatus.Completed, ended.Status);
                    Assert.NotEqual(generationAtStart, harness.State.GetCacheGeneration());
                    removalRuns = false;
                    break;
            }

            await ReadRunsAsync(daemon);
            savedBesideTheRemoval |= removalRuns && await CachedRecordExistsAsync(database);
        }

        if (takeBack is not null) await Record.ExceptionAsync(() => takeBack.WaitAsync(TestTimeout));
        await daemon.AdoptRunningPersistentSessionAsync(CancellationToken.None).WaitAsync(TestTimeout);
        await ReadRunsAsync(daemon);
        DateTime deadline = DateTime.UtcNow + TestTimeout;
        while (daemon.GetRun(sessionId, run.PrefillRunId) is not { IsActive: false } && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        await ReadRunsAsync(daemon);

        var problems = new List<string>();
        if (savedBesideTheRemoval)
        {
            problems.Add("a Cached record was saved while the removal of its service ran");
        }
        if (Array.IndexOf(order, TakeBackStep.GameFinishes) < Array.IndexOf(order, TakeBackStep.RemovalEnds)
            && await CachedRecordExistsAsync(database))
        {
            problems.Add("a game that finished while the removal ran reads as cached after it");
        }
        if (daemon.GetRun(sessionId, run.PrefillRunId) is not { IsActive: false })
        {
            problems.Add("the run is not listed with its end after the container was taken back");
        }

        return problems.Count == 0 ? null : string.Join(" and ", problems);
    }

    // Waits for the recovery pass a take-back starts, then reads the daemon's runs once more.
    private static async Task ReadRunsAsync(TestSteamDaemon daemon)
    {
        if (daemon.GetActivePersistentSession() is not { } session) return;
        await session.RecoveryWork.WaitAsync(TestTimeout);
        session.RecoveryWork.Release();
        await daemon.RefreshRunsAsync(session.Id).WaitAsync(TestTimeout);
        await session.RecoveryWork.WaitAsync(TestTimeout);
        session.RecoveryWork.Release();
    }

    private static async Task<bool> CachedRecordExistsAsync(TestDbContextFactory database)
    {
        await using AppDbContext context = database.CreateDbContext();
        return await context.PrefillCachedApps.AnyAsync(app => app.Platform == PrefillPlatform.Steam && app.AppId == "20");
    }
}
