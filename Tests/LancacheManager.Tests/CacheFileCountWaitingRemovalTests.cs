using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using CountedGame = LancacheManager.Tests.CacheFileCountAliasAndWaiterTests.CountedGame;
using HeldRemoval = LancacheManager.Tests.CacheFileCountAliasAndWaiterTests.HeldRemoval;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies how a Remove dialog's count and a removal waiting in the queue take turns: a "Remove
/// all" corruption removal starts when the count it parked behind ends, whichever of its services
/// a later count reads; a count opened before a conflicting removal parks starts at once, while a
/// count opened after an earlier conflicting removal is already parked waits behind that removal.
/// </summary>
public sealed class CacheFileCountWaitingRemovalTests
{
    /// <summary>The services of one "Remove all", in the order its start checks them, with a game of each.</summary>
    private static readonly CountedGame[] RemoveAllGames =
    [
        new("riot", "Valorant", "valorant"),
        new("blizzard", "Diablo IV", "fenris"),
        new("xbox", "Halo", "9N1")
    ];

    [Fact]
    public async Task WaitingRemoveAll_StartsWhenTheCountItParkedBehindEnds_WhicheverOfItsServicesALaterCountReadsAsync()
    {
        // The count running when the removal parks reads a game of the second service. The later
        // count reads a game of the service the removal was queued on, or of the third service.
        var runningCount = RemoveAllGames[1];
        var laterCounts = new[] { RemoveAllGames[0], RemoveAllGames[2] };
        Assert.NotEmpty(laterCounts);

        var broken = new List<string>();
        foreach (var laterCount in laterCounts)
        {
            foreach (var laterCountFirst in new[] { true, false })
            {
                if (!await CacheFileCountAliasAndWaiterTests.RemovalStartsWhenItsCountsEndAsync(
                        runningCount, laterCount, EnqueueRemoveAllAsync, laterCountFirst))
                {
                    broken.Add(laterCountFirst
                        ? $"count on {laterCount.Service} opened before the removal parked"
                        : $"count on {laterCount.Service} opened after the removal parked");
                }
            }
        }

        Assert.True(
            broken.Count == 0,
            "A waiting Remove all corruption removal did not start when the count running at its parking ended; "
            + "a count on another of its services, opened after it parked, held it back: " + string.Join("; ", broken));
    }

    [Fact]
    public async Task Count_StartsBesideWaitingRemovalThatWaitsOnAnotherJob_InEitherOrderAsync()
    {
        var dota = new HeldRemoval(
            OperationType.GameRemoval,
            ConflictScope.SteamGame(570),
            "Dota 2",
            OperationRequestKey.Plain,
            new RemovalMetrics { EntityKind = "steam", EntityKey = "570", EntityName = "Dota 2", Service = "steam" });
        var steamLogs = new HeldRemoval(
            OperationType.LogRemoval,
            ConflictScope.Service("steam"),
            "steam",
            OperationRequestKey.Plain,
            new RemovalMetrics { EntityKind = "service", EntityKey = "steam", EntityName = "steam" });
        var teamFortress = new RemovalMetrics
        {
            EntityKind = "steam", EntityKey = "440", EntityName = "Team Fortress 2", Service = "steam"
        };

        // Each job a removal can wait on that does not hold a Remove dialog's count back by itself,
        // with the waiting removal it holds and the count opened beside it: the game counts are
        // light, and the unmapped count is heavy, so a waiting log removal would block it once
        // active.
        var cases = new[]
        {
            new WaitBesideJob(OperationType.GameDetection, null, dota, CountOn.Game),
            new WaitBesideJob(OperationType.CacheSizeScan, null, dota, CountOn.Game),
            new WaitBesideJob(OperationType.CorruptionDetection, null, dota, CountOn.Game),
            new WaitBesideJob(OperationType.GameRemoval, teamFortress, steamLogs, CountOn.Unmapped)
        };
        Assert.NotEmpty(cases);

        var broken = new List<string>();
        foreach (var waitCase in cases)
        {
            foreach (var countFirst in new[] { true, false })
            {
                var startedAtOnce = await CountStartsAtOnceAsync(waitCase, countFirst);
                if (countFirst && !startedAtOnce)
                {
                    broken.Add(
                        $"{waitCase.Count} count opened before a {waitCase.Removal.Type} "
                        + $"parked behind a running {waitCase.JobType} did not start at once");
                }
                else if (!countFirst && startedAtOnce)
                {
                    broken.Add(
                        $"{waitCase.Count} count opened after a {waitCase.Removal.Type} "
                        + $"parked behind a running {waitCase.JobType} cut ahead of the queued removal");
                }
            }

            // A count queued after an earlier parked conflicting removal stays behind that removal
            // when its own blocker ends, rather than cutting ahead of the removal queued first.
            if (waitCase.Count == CountOn.Game && await ParkedCountStartsWhenItsBlockerEndsAsync(waitCase))
            {
                broken.Add(
                    $"{waitCase.Count} count that waited behind a removal of its own game cut ahead of an earlier "
                    + $"{waitCase.Removal.Type} parked behind a running {waitCase.JobType}");
            }
        }

        Assert.True(
            broken.Count == 0,
            "FIFO waiter-conflict precedence broke between a Remove dialog's count and a queued removal parked behind another job: "
            + string.Join("; ", broken));
    }

    /// <summary>
    /// Queues the "Remove all" removal the way its route does: on the first service, with a start
    /// that checks every service before it runs and parks again on whichever one is busy.
    /// </summary>
    private static Task<OperationStartResponse> EnqueueRemoveAllAsync(
        CacheFileCountBackgroundTests.CountRunHarness harness,
        TaskCompletionSource<Guid> removalStarted)
    {
        async Task<Guid?> StartRemoveAll()
        {
            foreach (var game in RemoveAllGames)
            {
                var scope = ConflictScope.Service(game.Service);
                if (await harness.ConflictChecker.CheckAsync(OperationType.CorruptionRemoval, scope, CancellationToken.None)
                    is { } conflict)
                {
                    throw new OperationBlockedException(scope, conflict);
                }
            }

            var removalId = harness.Tracker.RegisterOperation(
                OperationType.CorruptionRemoval,
                "Corruption Removal (all services)",
                new CancellationTokenSource(),
                new RemovalMetrics
                {
                    EntityKind = "service", EntityKey = RemoveAllGames[0].Service, EntityName = RemoveAllGames[0].Service
                });
            removalStarted.TrySetResult(removalId);
            return removalId;
        }

        return harness.Queue.EnqueueAsync(
            OperationType.CorruptionRemoval,
            ConflictScope.Service(RemoveAllGames[0].Service),
            "Corruption Removal (all services)",
            StartRemoveAll,
            CancellationToken.None,
            new CorruptionRemovalRequestKey(CorruptionDetectionMethod.RepeatedMiss));
    }

    private static async Task<bool> CountStartsAtOnceAsync(WaitBesideJob waitCase, bool countFirst)
    {
        await using var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();
        var gates = CacheFileCountAliasAndWaiterTests.HoldEveryCount(harness);
        var jobId = RegisterJob(harness, waitCase);

        IActionResult countStart;
        OperationStartResponse parked;
        if (countFirst)
        {
            countStart = await StartCaseCountAsync(harness, waitCase);
            parked = await EnqueueRemovalAsync(harness, waitCase.Removal);
        }
        else
        {
            parked = await EnqueueRemovalAsync(harness, waitCase.Removal);
            countStart = await StartCaseCountAsync(harness, waitCase);
        }
        Assert.Equal(OperationStartStatus.Queued, parked.Status);

        // What the dialog sees: a count that started, or one the server parked (the dialog shows
        // Counting with Remove disabled and no way to send it to the background).
        var startedAtOnce = countStart is AcceptedResult { Value: CacheOperationResponse };

        harness.Tracker.CancelParkedOperation(parked.OperationId);
        harness.Tracker.CompleteOperation(jobId, success: true);
        var countGameKey = waitCase.Count == CountOn.Unmapped ? string.Empty : RemoveAllGames[0].GameKey;
        foreach (var gate in gates.Released.Keys.Append(countGameKey))
        {
            CacheFileCountAliasAndWaiterTests.GateFor(gates.Released, gate).TrySetResult();
        }
        await harness.WaitForEndAsync(CacheFileCountAliasAndWaiterTests.StartedId(countStart));

        return startedAtOnce;
    }

    private static async Task<bool> ParkedCountStartsWhenItsBlockerEndsAsync(WaitBesideJob waitCase)
    {
        await using var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();
        var gates = CacheFileCountAliasAndWaiterTests.HoldEveryCount(harness);
        var jobId = RegisterJob(harness, waitCase);
        var parked = await EnqueueRemovalAsync(harness, waitCase.Removal);
        Assert.Equal(OperationStartStatus.Queued, parked.Status);

        // A removal of the counted game itself runs, so the count waits on it.
        var countedGame = RemoveAllGames[0];
        var gameScope = ConflictScope.NamedGame(countedGame.Service, countedGame.GameKey);
        var ownRemovalId = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            $"Game Removal ({countedGame.GameName})",
            new CancellationTokenSource(),
            new RemovalMetrics
            {
                EntityKind = gameScope.Kind,
                EntityKey = gameScope.Key,
                EntityName = countedGame.GameName,
                Service = countedGame.Service
            },
            target: countedGame.GameName);
        var countStart = await CacheFileCountAliasAndWaiterTests.StartCountAsync(harness, countedGame);
        var countId = CacheFileCountAliasAndWaiterTests.StartedId(countStart);
        Assert.Equal(
            OperationStartStatus.Queued,
            Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(countStart).Value).Status);

        harness.Tracker.CompleteOperation(ownRemovalId, success: true);

        // The queue's answer to that ending: the count starts, or its waiting card now names the
        // waiting removal.
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() =>
            harness.Tracker.GetOperation(countId) is not { Status: OperationStatus.Queued } waiting
            || waiting.BlockedByTarget == waitCase.Removal.Target);
        var started = harness.Tracker.GetOperation(countId) is not { Status: OperationStatus.Queued };

        harness.Tracker.CancelParkedOperation(parked.OperationId);
        harness.Tracker.CompleteOperation(jobId, success: true);
        CacheFileCountAliasAndWaiterTests.GateFor(gates.Released, countedGame.GameKey).TrySetResult();
        await harness.WaitForEndAsync(countId);

        return started;
    }

    private static Guid RegisterJob(CacheFileCountBackgroundTests.CountRunHarness harness, WaitBesideJob waitCase) =>
        harness.Tracker.RegisterOperation(
            waitCase.JobType,
            waitCase.JobType.ToString(),
            new CancellationTokenSource(),
            waitCase.JobMetrics,
            target: waitCase.JobMetrics?.EntityName);

    private static Task<OperationStartResponse> EnqueueRemovalAsync(
        CacheFileCountBackgroundTests.CountRunHarness harness,
        HeldRemoval removal) =>
        harness.Queue.EnqueueAsync(
            removal.Type,
            removal.Scope,
            $"{removal.Type} ({removal.Target})",
            () => Task.FromResult<Guid?>(harness.Tracker.RegisterOperation(
                removal.Type,
                $"{removal.Type} ({removal.Target})",
                new CancellationTokenSource(),
                removal.Metrics,
                target: removal.Target)),
            CancellationToken.None,
            removal.RequestKey,
            target: removal.Target);

    private static Task<IActionResult> StartCaseCountAsync(
        CacheFileCountBackgroundTests.CountRunHarness harness,
        WaitBesideJob waitCase) =>
        waitCase.Count == CountOn.Unmapped
            ? harness.Controller.StartUnmappedCacheFileCountAsync(CancellationToken.None)
            : CacheFileCountAliasAndWaiterTests.StartCountAsync(harness, RemoveAllGames[0]);

    private sealed record WaitBesideJob(
        OperationType JobType,
        RemovalMetrics? JobMetrics,
        HeldRemoval Removal,
        CountOn Count);

    private enum CountOn
    {
        Game,
        Unmapped
    }
}
