using System.Collections.Concurrent;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies that a finished background count is never handed back after a writer of a service
/// sharing its game's cache files, and that a removal waiting behind a count starts when every
/// count it waited for ends, whatever counts were opened after it parked.
/// </summary>
public sealed class CacheFileCountAliasAndWaiterTests
{
    internal static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task FinishedBackgroundCount_IsNotJoinedAfterWriterOfServiceSharingItsCacheFilesAsync()
    {
        // Every service whose log rows and cache files a game's own service shares: the Xbox names
        // the log-boundary rule already folds, and the Blizzard and Riot names their removers treat
        // as one family.
        var members = new List<SharedService>();
        foreach (var raw in (string[])[.. ServiceBreakdownMerger.XboxRawServiceNames, "wsus"])
        {
            members.Add(new SharedService(new CountedGame("xbox", "Halo", "9N1"), raw));
        }
        members.Add(new SharedService(new CountedGame("blizzard", "Diablo IV", "fenris"), "battlenet"));
        members.Add(new SharedService(new CountedGame("riot", "Valorant", "valorant"), "riotgames"));
        Assert.NotEmpty(members);

        var broken = new List<string>();
        foreach (var member in members)
        {
            foreach (var writerType in new[] { OperationType.ServiceRemoval, OperationType.LogRemoval })
            {
                if (await GameCountJoinedAfterServiceWriterEndsAsync(member, writerType))
                {
                    broken.Add($"{member.Game.Service} game count joined after a '{member.Service}' {writerType} ended");
                }
            }

            if (await ServiceCountJoinedAfterGameRemovalEndsAsync(member))
            {
                broken.Add($"'{member.Service}' service count joined after a {member.Game.Service} game removal ended");
            }

            if (await GameCountJoinedWhileServiceRemovalRunsAsync(member))
            {
                broken.Add($"{member.Game.Service} game count joined while a '{member.Service}' service removal ran");
            }
        }

        Assert.True(
            broken.Count == 0,
            "Reopening Remove showed a finished count for files a writer of a service sharing them had changed: "
            + string.Join("; ", broken));
    }

    [Fact]
    public async Task WaitingRemoval_StartsWhenEveryCountRunningAtItsParkingEnds_InEitherOrderOfLaterCountAsync()
    {
        // The removals a running per-entity count holds back: game, service and log removals, and
        // the unmapped removal that any count holds back.
        var removals = new[]
        {
            new HeldRemoval(
                OperationType.GameRemoval,
                ConflictScope.SteamGame(570),
                "Dota 2",
                OperationRequestKey.Plain,
                new RemovalMetrics { EntityKind = "steam", EntityKey = "570", EntityName = "Dota 2", Service = "steam" }),
            new HeldRemoval(
                OperationType.ServiceRemoval,
                ConflictScope.Service("steam"),
                "steam",
                OperationRequestKey.Plain,
                new RemovalMetrics { EntityKind = "service", EntityKey = "steam", EntityName = "steam" }),
            new HeldRemoval(
                OperationType.LogRemoval,
                ConflictScope.Service("steam"),
                "steam",
                new LogRemovalRequestKey("default"),
                new RemovalMetrics { EntityKind = "service", EntityKey = "steam", EntityName = "steam" }),
            new HeldRemoval(
                OperationType.UnmappedFileRemoval,
                ConflictScope.Bulk(),
                "unmapped files",
                new UnmappedFileRemovalRequestKey(new UnmappedFilesLimits(MaxFiles: 1000, MaxBytes: 0)),
                null)
        };
        Assert.NotEmpty(removals);

        var runningCount = new CountedGame("riot", "Valorant", "valorant");
        var laterCount = new CountedGame("blizzard", "Diablo IV", "fenris");
        var broken = new List<string>();
        foreach (var removal in removals)
        {
            foreach (var laterCountFirst in new[] { true, false })
            {
                if (!await RemovalStartsWhenItsCountsEndAsync(
                        runningCount,
                        laterCount,
                        (harness, removalStarted) => EnqueueRecordingStartAsync(harness, removal, removalStarted),
                        laterCountFirst))
                {
                    broken.Add(laterCountFirst
                        ? $"{removal.Type} parked after a second count started"
                        : $"{removal.Type} parked before a second count started");
                }
            }
        }

        Assert.True(
            broken.Count == 0,
            "A removal waiting behind a cache file count did not start when the counts running at its parking ended; "
            + "a count opened after it parked held it back: " + string.Join("; ", broken));
    }

    /// <summary>
    /// Starts a count on <paramref name="runningCount"/>, queues a removal through
    /// <paramref name="enqueueRemoval"/> before or after a count on <paramref name="laterCount"/>,
    /// ends every count running when the removal parked, and answers whether the removal then
    /// started. <paramref name="enqueueRemoval"/> completes the source it is given with the id of
    /// the removal it starts.
    /// </summary>
    internal static async Task<bool> RemovalStartsWhenItsCountsEndAsync(
        CountedGame runningCount,
        CountedGame laterCount,
        Func<CacheFileCountBackgroundTests.CountRunHarness, TaskCompletionSource<Guid>, Task<OperationStartResponse>> enqueueRemoval,
        bool laterCountFirst)
    {
        await using var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();
        var gates = HoldEveryCount(harness);

        var firstCountId = StartedId(await StartCountAsync(harness, runningCount));
        await GateFor(gates.Entered, runningCount.GameKey).Task.WaitAsync(StepLimit);

        var removalStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid laterCountId;
        OperationStartResponse parked;
        if (laterCountFirst)
        {
            laterCountId = StartedId(await StartCountAsync(harness, laterCount));
            parked = await enqueueRemoval(harness, removalStarted);
        }
        else
        {
            parked = await enqueueRemoval(harness, removalStarted);
            laterCountId = StartedId(await StartCountAsync(harness, laterCount));
        }
        Assert.Equal(OperationStartStatus.Queued, parked.Status);

        // Every count that was running when the removal parked ends; a count opened after it does not.
        GateFor(gates.Released, runningCount.GameKey).TrySetResult();
        await harness.WaitForEndAsync(firstCountId);
        if (laterCountFirst)
        {
            await GateFor(gates.Entered, laterCount.GameKey).Task.WaitAsync(StepLimit);
            GateFor(gates.Released, laterCount.GameKey).TrySetResult();
            await harness.WaitForEndAsync(laterCountId);
        }

        // The queue's answer to that ending: the removal starts, or its waiting card now names the
        // count opened after it parked.
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() =>
            removalStarted.Task.IsCompleted
            || (!laterCountFirst && harness.Tracker.GetOperation(parked.OperationId)?.BlockedByTarget == laterCount.GameName));
        var started = removalStarted.Task.IsCompleted;

        if (started)
        {
            harness.Tracker.CompleteOperation(await removalStarted.Task, success: true);
        }
        else
        {
            harness.Tracker.CancelParkedOperation(parked.OperationId);
        }
        GateFor(gates.Released, laterCount.GameKey).TrySetResult();
        await harness.WaitForEndAsync(laterCountId);

        return started;
    }

    /// <summary>
    /// Holds every count's cache walk until the test releases its game key (the unmapped count has
    /// none and is held under the empty key).
    /// </summary>
    internal static CountGates HoldEveryCount(CacheFileCountBackgroundTests.CountRunHarness harness)
    {
        var gates = new CountGates(
            new ConcurrentDictionary<string, TaskCompletionSource>(StringComparer.OrdinalIgnoreCase),
            new ConcurrentDictionary<string, TaskCompletionSource>(StringComparer.OrdinalIgnoreCase));
        harness.Rust.OnLaunch = async (launch, _, cancellationToken) =>
        {
            var gameKey = launch.ArgumentList
                .SingleOrDefault(argument => argument.StartsWith("--game-key=", StringComparison.Ordinal))?["--game-key=".Length..]
                ?? string.Empty;
            GateFor(gates.Entered, gameKey).TrySetResult();
            // TaskCompletionSource.Task takes no token
            await GateFor(gates.Released, gameKey).Task.WaitAsync(cancellationToken);
            CacheFileCountBackgroundTests.WriteCountOutput(launch, 1);
            return new ProcessExecutionResult { ExitCode = 0 };
        };
        return gates;
    }

    internal static Task<IActionResult> StartCountAsync(
        CacheFileCountBackgroundTests.CountRunHarness harness,
        CountedGame game) =>
        harness.Controller.StartNamedGameCacheFileCountAsync(
            game.Service, game.GameName, game.GameKey);

    internal static Guid StartedId(IActionResult started) =>
        Assert.IsType<AcceptedResult>(started).Value switch
        {
            CacheOperationResponse running => running.OperationId!.Value,
            OperationStartResponse queued => queued.OperationId,
            var other => throw new InvalidOperationException($"Unexpected count start answer {other?.GetType().Name}")
        };

    internal static TaskCompletionSource GateFor(ConcurrentDictionary<string, TaskCompletionSource> gates, string gameKey) =>
        gates.GetOrAdd(gameKey, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    private static Task<OperationStartResponse> EnqueueRecordingStartAsync(
        CacheFileCountBackgroundTests.CountRunHarness harness,
        HeldRemoval removal,
        TaskCompletionSource<Guid> removalStarted) =>
        harness.Queue.EnqueueAsync(
            removal.Type,
            removal.Scope,
            $"{removal.Type} ({removal.Target})",
            () =>
            {
                var removalId = harness.Tracker.RegisterOperation(
                    removal.Type,
                    $"{removal.Type} ({removal.Target})",
                    new CancellationTokenSource(),
                    removal.Metrics,
                    target: removal.Target);
                removalStarted.TrySetResult(removalId);
                return Task.FromResult<Guid?>(removalId);
            },
            removal.RequestKey,
            target: removal.Target);

    private static async Task<bool> GameCountJoinedAfterServiceWriterEndsAsync(SharedService member, OperationType writerType)
    {
        await using var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();
        var countId = await harness.FinishBackgroundCountAsync(() => StartCountAsync(harness, member.Game), 5);

        var writer = harness.Tracker.RegisterOperation(
            writerType,
            $"{writerType} ({member.Service})",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "service", EntityKey = member.Service, EntityName = member.Service });
        await harness.CompleteAndAwaitHandlersAsync(writer);

        return await ReopenJoinsAsync(harness, () => StartCountAsync(harness, member.Game), countId);
    }

    private static async Task<bool> ServiceCountJoinedAfterGameRemovalEndsAsync(SharedService member)
    {
        await using var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();
        await using (var db = await harness.Contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Service = member.Service,
                Url = "/test/service-count",
                ClientIp = "10.0.0.1",
                Timestamp = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var countId = await harness.FinishBackgroundCountAsync(() => StartServiceCountAsync(harness, member), 5);

        var gameScope = ConflictScope.NamedGame(member.Game.Service, member.Game.GameKey);
        var removal = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            $"Game Removal ({member.Game.GameName})",
            new CancellationTokenSource(),
            new RemovalMetrics
            {
                EntityKind = gameScope.Kind,
                EntityKey = gameScope.Key,
                EntityName = member.Game.GameName,
                Service = member.Game.Service
            });
        await harness.CompleteAndAwaitHandlersAsync(removal);

        return await ReopenJoinsAsync(harness, () => StartServiceCountAsync(harness, member), countId);
    }

    private static async Task<bool> GameCountJoinedWhileServiceRemovalRunsAsync(SharedService member)
    {
        await using var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();
        var countId = await harness.FinishBackgroundCountAsync(() => StartCountAsync(harness, member.Game), 5);

        var running = harness.Tracker.RegisterOperation(
            OperationType.ServiceRemoval,
            $"Service Removal ({member.Service})",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "service", EntityKey = member.Service, EntityName = member.Service });

        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            CacheFileCountBackgroundTests.WriteCountOutput(launch, 2);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };
        var reopened = await StartCountAsync(harness, member.Game);
        var joined = IsJoinOf(reopened, countId);

        harness.Tracker.CompleteOperation(running, success: true);
        if (!joined)
        {
            await harness.WaitForEndAsync(StartedId(reopened));
        }

        return joined;
    }

    internal static async Task<bool> ReopenJoinsAsync(
        CacheFileCountBackgroundTests.CountRunHarness harness,
        Func<Task<IActionResult>> startCount,
        Guid finishedCountId)
    {
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            CacheFileCountBackgroundTests.WriteCountOutput(launch, 2);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };
        var reopened = await startCount();
        var joined = IsJoinOf(reopened, finishedCountId);
        if (!joined)
        {
            await harness.WaitForEndAsync(StartedId(reopened));
        }

        return joined;
    }

    private static Task<IActionResult> StartServiceCountAsync(
        CacheFileCountBackgroundTests.CountRunHarness harness,
        SharedService member) =>
        harness.Controller.StartServiceCacheFileCountAsync(member.Service);

    private static bool IsJoinOf(IActionResult reopened, Guid finishedCountId) =>
        reopened is AcceptedResult { Value: CacheOperationResponse { Background: true } joined }
        && joined.OperationId == finishedCountId;

    /// <summary>A game a count reads: its service, its display name and its game key.</summary>
    internal sealed record CountedGame(string Service, string GameName, string GameKey);

    /// <summary>
    /// Per game key, the gate a held count's walk opens when it starts and the gate the test opens
    /// to let it finish.
    /// </summary>
    internal sealed record CountGates(
        ConcurrentDictionary<string, TaskCompletionSource> Entered,
        ConcurrentDictionary<string, TaskCompletionSource> Released);

    private sealed record SharedService(CountedGame Game, string Service);

    internal sealed record HeldRemoval(
        OperationType Type,
        ConflictScope Scope,
        string Target,
        OperationRequestKey RequestKey,
        RemovalMetrics? Metrics);
}
