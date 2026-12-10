using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A game, service or corruption removal and a cache clear save their outcome, then update the Cache Size scan, which
/// changes the cache generation in state.json. When state.json cannot be written (a full disk, a read-only data folder)
/// that save throws after the outcome is saved, and every one of these runs must still end: a card left on its
/// finalizing stage has no ending, Stop cannot end it, and every later removal or clear waits on it until a restart.
/// A force stop that records the outcome for a run whose work is still going applies the same scan update, so it is held
/// to the same rule.
///
/// Each member runs on the fixture its own tests use (RemovalRepairHarness, the Cache controller's clear route on
/// OperationRepairTests.DispatchHarness, and RemovalRun in CorruptionRemovalContractTests.cs), with state.json writes
/// refused from the end of the run's work on.
/// </summary>
public sealed class RunEndingWhenStateFileUnwritableTests
{
    private enum Member
    {
        GameRemoval,
        CacheClear,
        CorruptionRemoval,
        ForceStopOfARemoval
    }

    [Fact]
    public async Task EveryRemovalAndClearEndsWhenStateJsonCannotBeWrittenAtItsEndAsync()
    {
        var members = Enum.GetValues<Member>();
        Assert.NotEmpty(members);
        var wrong = new List<string>();
        foreach (var member in members)
        {
            var (problem, status) = member switch
            {
                Member.GameRemoval => await GameRemovalAsync(),
                Member.CacheClear => await CacheClearAsync(),
                Member.CorruptionRemoval => await CorruptionRemovalAsync(),
                _ => await ForceStopOfARemovalAsync()
            };
            if (problem is not null)
                wrong.Add($"{member}: {problem}");
            else if (status?.IsTerminal() != true)
                wrong.Add($"{member}: state.json could not be written as the run ended, and its card stayed {status?.ToString() ?? "unregistered"} "
                    + "with no ending, so Stop cannot end it and later removals and clears wait on it until a restart");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    // A Steam game removal through the shipped runner and the shipped FinishRemovalRepairAsync; its work deletes files on
    // both datasources, and state.json refuses writes once the work returns.
    private static async Task<(string? Problem, OperationStatus? Status)> GameRemovalAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateAsync(CanceledClearCacheScanTests.NewRoot("game"));
        var metrics = new RemovalMetrics { EntityKey = "570", EntityName = "Dota 2", EntityKind = "steam" };
        var workReturned = false;
        var config = harness.CreateConfig(
            OperationType.GameRemoval,
            metrics,
            async (operationId, cancellationToken, report) =>
            {
                await harness.Owner.StartWorkAsync(operationId, "alpha", cancellationToken);
                await harness.SaveSourceAsync(operationId, "alpha", 9, 200);
                await harness.Owner.StartWorkAsync(operationId, "beta", cancellationToken);
                await harness.SaveSourceAsync(operationId, "beta", 11, 230);
                await report(new RemovalProgressUpdate(100, "beta-complete", FilesDeleted: 11, BytesFreed: 230));
                harness.State.FailStateWrites = true;
                workReturned = true;
                return (11, 230L);
            });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(harness.Tracker, harness.NotificationService, config);
        var status = await WaitForEndingAsync(() => harness.Tracker.GetOperation(operationId)?.Status);
        harness.State.FailStateWrites = false;
        return workReturned
            ? (null, status)
            : ($"the removal ended {status} before its work returned, so this case proves nothing", null);
    }

    // A clear of one datasource through the shipped Cache controller route; state.json refuses writes once the cleaner
    // has deleted the files and reported them.
    private static async Task<(string? Problem, OperationStatus? Status)> CacheClearAsync()
    {
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(CanceledClearCacheScanTests.NewRoot("clear"), unmappedDatasource: true);
        var route = await CanceledClearCacheScanTests.ClearRoute.CreateAsync(harness);
        route.Cleaner.FilesDeleted = 4;
        route.Cleaner.HeldUntilCanceled = false;
        route.Cleaner.OnTicked = () => harness.State.FailStateWrites = true;

        var operationId = await route.StartAsync(CanceledClearCacheScanTests.ClearedDatasource);
        if (operationId is null)
        {
            return ("the clear route did not start a clear, so this case proves nothing", null);
        }
        route.Notifications.ReleaseBlockedSend();
        var status = await WaitForEndingAsync(() => harness.Repairs.Tracker.GetOperation(operationId.Value)?.Status);
        var reached = harness.State.FailStateWrites;
        harness.State.FailStateWrites = false;
        return reached
            ? (null, status)
            : ($"the clear ended {status} before its cleaner reported a delete, so this case proves nothing", null);
    }

    // A corrupted-chunk removal of one service through the shipped Cache controller route; state.json refuses writes from
    // its Started event on, after its repair record and its start mark are saved.
    private static async Task<(string? Problem, OperationStatus? Status)> CorruptionRemovalAsync()
    {
        await using var run = new CorruptionRemovalContractTests.RemovalRun(CorruptionDetectionMethod.RepeatedMiss);
        run.Messages.Resume.TrySetResult();
        run.Messages.OnStarted = _ => run.State.FailStateWrites = true;

        _ = await run.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, run.ScanId);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        Guid operationId;
        while (!run.Messages.Started.TryPeek(out operationId))
        {
            if (DateTime.UtcNow > deadline)
            {
                return ("the removal never sent its Started event, so this case proves nothing", null);
            }
            await Task.Delay(10);
        }
        var status = await WaitForEndingAsync(() => run.Tracker.GetOperation(operationId)?.Status);
        run.State.FailStateWrites = false;
        return (null, status);
    }

    // A Steam game removal whose work is still going when the person force stops it; state.json refuses writes from just
    // before the stop.
    private static async Task<(string? Problem, OperationStatus? Status)> ForceStopOfARemovalAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateAsync(CanceledClearCacheScanTests.NewRoot("force-stop"));
        var metrics = new RemovalMetrics { EntityKey = "570", EntityName = "Dota 2", EntityKind = "steam" };
        var working = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var config = harness.CreateConfig(
            OperationType.GameRemoval,
            metrics,
            async (operationId, cancellationToken, _) =>
            {
                await harness.Owner.StartWorkAsync(operationId, "alpha", cancellationToken);
                working.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return (0, 0L);
            });

        // The force stop ends the card before the removal's own canceled ending saves its outcome and its Cache Size
        // mark into the state folder, so the harness folder is deleted only once that ending is done.
        var runnerEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        config = config with { LogCanceled = _ => runnerEnded.TrySetResult() };

        var operationId = await TrackedRemovalOperationRunner.StartAsync(harness.Tracker, harness.NotificationService, config);
        await working.Task.WaitAsync(TimeSpan.FromSeconds(10));
        harness.State.FailStateWrites = true;
        var cancellation = new OperationCancellationService(
            harness.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            harness.Owner,
            NullLogger<OperationCancellationService>.Instance);
        _ = await Record.ExceptionAsync(() => cancellation.ForceKillAsync(operationId));
        var status = await WaitForEndingAsync(() => harness.Tracker.GetOperation(operationId)?.Status);
        harness.State.FailStateWrites = false;
        await runnerEnded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return (null, status);
    }

    // Waits up to ten seconds for the run to end, and returns the status it shows then.
    private static async Task<OperationStatus?> WaitForEndingAsync(Func<OperationStatus?> read)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        OperationStatus? status;
        while ((status = read()) is not { } current || !current.IsTerminal())
        {
            if (DateTime.UtcNow > deadline)
            {
                break;
            }
            await Task.Delay(25);
        }

        return status;
    }
}
