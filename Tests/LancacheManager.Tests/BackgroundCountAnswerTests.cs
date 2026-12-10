using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies when reopening Remove shows a backgrounded count's finished number: kept through the
/// poll that was in flight when the count went to the background, dropped when a removal of the same
/// service ends after the number was counted, and dropped once the number's lifetime has passed.
/// </summary>
public sealed class BackgroundCountAnswerTests
{
    private const int CountedFiles = 7;

    private static readonly CacheFileCountAliasAndWaiterTests.CountedGame Valorant = new("riot", "Valorant", "valorant");

    /// <summary>One step of a count's life the test runs in a chosen order.</summary>
    private enum CountStep
    {
        /// <summary>The "Count in background" request reaches the server while the count runs.</summary>
        Background,

        /// <summary>The count's walk ends and it publishes its number; its operation is still running.</summary>
        Publish,

        /// <summary>The closing dialog's status poll reaches the server; the browser throws its reply away.</summary>
        Poll,

        /// <summary>A removal of the count's service ends.</summary>
        WriterEnds,

        /// <summary>The count's operation completes.</summary>
        Complete
    }

    [Fact]
    public async Task BackgroundedCount_ReadByThePollInFlightAtTheClick_IsShownOnReopenInEveryOrderAsync()
    {
        CountStep[][] orders =
        [
            [CountStep.Background, CountStep.Publish, CountStep.Poll],
            [CountStep.Background, CountStep.Poll, CountStep.Publish],
            [CountStep.Publish, CountStep.Background, CountStep.Poll],
            [CountStep.Publish, CountStep.Poll, CountStep.Background],
            [CountStep.Poll, CountStep.Background, CountStep.Publish],
            [CountStep.Poll, CountStep.Publish, CountStep.Background]
        ];

        var wrong = new List<string>();
        foreach (var order in orders)
        {
            if (await ReopenAfterLostPollAsync(order) is { } result)
            {
                wrong.Add($"{string.Join(", ", order)}: {result}");
            }
        }

        Assert.True(
            wrong.Count == 0,
            "After 'Count in background' the dialog closed and threw away the reply of the poll it had in flight; " +
            "reopening Remove did not show the finished number once: " + string.Join("; ", wrong));
    }

    [Fact]
    public async Task BackgroundedCount_SameServiceRemovalEndingAfterItsNumber_IsNotShownInEveryOrderAsync()
    {
        (CountStep[] Order, bool Shown)[] cases =
        [
            ([CountStep.Publish, CountStep.WriterEnds, CountStep.Complete], false),
            ([CountStep.Publish, CountStep.Complete, CountStep.WriterEnds], false),
            ([CountStep.WriterEnds, CountStep.Publish, CountStep.Complete], true)
        ];

        var wrong = new List<string>();
        foreach (var (order, shown) in cases)
        {
            await using var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();
            var countId = RegisterRunningCount(harness);
            await RunStepAsync(harness, countId, CountStep.Background);
            foreach (var step in order)
            {
                await RunStepAsync(harness, countId, step);
            }

            var joined = await CacheFileCountAliasAndWaiterTests.ReopenJoinsAsync(harness, () => CacheFileCountAliasAndWaiterTests.StartCountAsync(harness, Valorant), countId);
            if (joined != shown)
            {
                wrong.Add(shown
                    ? $"{string.Join(", ", order)}: reopening counted again though the number was counted after the removal ended"
                    : $"{string.Join(", ", order)}: reopening showed the number counted before the Riot removal deleted files");
            }
        }

        Assert.True(
            wrong.Count == 0,
            "Reopening Remove for a backgrounded Valorant count did not follow when a Riot removal ended: " +
            string.Join("; ", wrong));
    }

    [Fact]
    public async Task FinishedBackgroundCount_PastItsAnswerLifetime_IsNotShownAndItsCardClosesAsync()
    {
        await using var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();
        var lifetime = typeof(CacheManagementService).GetField(
            "_backgroundAnswerLifetime",
            BindingFlags.Instance | BindingFlags.NonPublic);
        lifetime?.SetValue(harness.Service, TimeSpan.FromMilliseconds(1));

        var countId = await harness.FinishBackgroundCountAsync(() => CacheFileCountAliasAndWaiterTests.StartCountAsync(harness, Valorant), CountedFiles);
        var finishedAt = DateTime.UtcNow;
        while (DateTime.UtcNow <= finishedAt.AddMilliseconds(5))
        {
            await Task.Delay(5);
        }

        var joined = await CacheFileCountAliasAndWaiterTests.ReopenJoinsAsync(harness, () => CacheFileCountAliasAndWaiterTests.StartCountAsync(harness, Valorant), countId);
        Assert.False(
            joined,
            "Reopening Remove showed a finished background number older than its lifetime " +
            (lifetime == null
                ? "(the service keeps no answer lifetime, so a number counted hours ago is still shown)"
                : "(lifetime set to 1 ms)"));
        Assert.DoesNotContain(harness.Tracker.GetRuns().Runs, run => run.OperationId == countId && !run.Closed);
    }

    [Fact]
    public async Task CompletedCount_ReadByInFlightPollBeforeBackground_KeepsAnswerForReopenAndRespectsWriterInvalidationAsync()
    {
        // Sub-case B: Publish -> Complete -> Poll -> (optional empty concurrent Poll) -> Background(204) ->
        // keeps the restored answer for both a follow-up poll and a reopen, without raising a card for the ended run.
        await using (var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync())
        {
            var countId = RegisterRunningCount(harness);
            await RunStepAsync(harness, countId, CountStep.Publish);
            await RunStepAsync(harness, countId, CountStep.Complete);

            var firstPoll = CacheFileCountContractTests.Status(harness.Controller, countId);
            Assert.Equal(CountedFiles, firstPoll.CacheFilesFound);

            // An empty concurrent poll before the background click must not clear the short-TTL restore slot.
            var emptyConcurrentPoll = CacheFileCountContractTests.Status(harness.Controller, countId);
            Assert.Null(emptyConcurrentPoll.CacheFilesFound);

            Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));
            Assert.True(harness.HasBackgroundEntry("named", "riot:valorant"));
            var row = Assert.Single(harness.Tracker.GetRuns().Runs, run => run.OperationId == countId);
            Assert.Equal(RunVisibility.Hidden, row.Visibility);

            // A follow-up poll from the closing dialog before reopen still sees the restored answer without dropping it.
            var followUpPoll = CacheFileCountContractTests.Status(harness.Controller, countId);
            Assert.False(followUpPoll.IsProcessing);
            Assert.Equal(CountedFiles, followUpPoll.CacheFilesFound);

            // Reopening joins the kept answer and its poll consumes the stored entry.
            Assert.True(await CacheFileCountAliasAndWaiterTests.ReopenJoinsAsync(
                harness, () => CacheFileCountAliasAndWaiterTests.StartCountAsync(harness, Valorant), countId));
            var reopenedPoll = CacheFileCountContractTests.Status(harness.Controller, countId);
            Assert.False(reopenedPoll.IsProcessing);
            Assert.Equal(CountedFiles, reopenedPoll.CacheFilesFound);
            Assert.Null(harness.Service.GetCacheFileCount(countId));
            Assert.False(harness.HasBackgroundEntry("named", "riot:valorant"));
        }

        // A same-service writer completing after the poll prevents restoring the stale number and keeps 409.
        await using (var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync())
        {
            var countId = RegisterRunningCount(harness);
            await RunStepAsync(harness, countId, CountStep.Publish);
            await RunStepAsync(harness, countId, CountStep.Complete);
            Assert.Equal(CountedFiles, CacheFileCountContractTests.Status(harness.Controller, countId).CacheFilesFound);

            await RunStepAsync(harness, countId, CountStep.WriterEnds);

            var conflict = Assert.Throws<ConflictException>(() =>
                harness.Controller.KeepCacheFileCountInBackground(countId));
            Assert.Equal("errors.cache.countNotRunning", conflict.StageKey);
            Assert.False(harness.HasBackgroundEntry("named", "riot:valorant"));

            var followUpPoll = CacheFileCountContractTests.Status(harness.Controller, countId);
            Assert.Null(followUpPoll.CacheFilesFound);
        }
    }

    private static async Task<string?> ReopenAfterLostPollAsync(CountStep[] order)
    {
        await using var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();
        var countId = RegisterRunningCount(harness);
        foreach (var step in order)
        {
            await RunStepAsync(harness, countId, step);
        }

        await RunStepAsync(harness, countId, CountStep.Complete);

        if (!await CacheFileCountAliasAndWaiterTests.ReopenJoinsAsync(harness, () => CacheFileCountAliasAndWaiterTests.StartCountAsync(harness, Valorant), countId))
        {
            return "reopening counted again";
        }

        var shown = CacheFileCountContractTests.Status(harness.Controller, countId);
        if (shown.CacheFilesFound != CountedFiles)
        {
            return $"the reopened dialog's first poll showed {shown.CacheFilesFound?.ToString() ?? "no number"}";
        }

        return await CacheFileCountAliasAndWaiterTests.ReopenJoinsAsync(harness, () => CacheFileCountAliasAndWaiterTests.StartCountAsync(harness, Valorant), countId)
            ? "the number was still shown after the reopened dialog read it"
            : null;
    }

    /// <summary>
    /// Registers a running Valorant count the way the start route does, so the test chooses when the
    /// count publishes its number and when its operation completes.
    /// </summary>
    private static Guid RegisterRunningCount(CacheFileCountBackgroundTests.CountRunHarness harness)
    {
        var countId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKey = "riot:valorant", EntityName = "Valorant", EntityKind = "named" },
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "Valorant");
        harness.Tracker.UpdateProgress(countId, 0, "signalr.cacheFileCount.running");
        harness.Service.PublishCount(new CacheManagementService.CacheFileCountState(
            countId, null, null, null, null, StageKey: "signalr.gameRemove.cache.sweeping"));
        return countId;
    }

    private static async Task RunStepAsync(
        CacheFileCountBackgroundTests.CountRunHarness harness,
        Guid countId,
        CountStep step)
    {
        switch (step)
        {
            case CountStep.Background:
                Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));
                break;
            case CountStep.Publish:
                harness.Rust.OnLaunch = (launch, _, _) =>
                {
                    CacheFileCountBackgroundTests.WriteCountOutput(launch, CountedFiles);
                    return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
                };
                await harness.Service.CountNamedGameCacheFilesAsync(
                    "riot", "Valorant", "valorant", countId, (_, _) => Task.CompletedTask, CancellationToken.None);
                break;
            case CountStep.Poll:
                CacheFileCountContractTests.Status(harness.Controller, countId);
                break;
            case CountStep.WriterEnds:
                var removal = harness.Tracker.RegisterOperation(
                    OperationType.GameRemoval,
                    "Game Removal (League)",
                    new CancellationTokenSource(),
                    new RemovalMetrics { EntityKind = "named", EntityKey = "riot:league", EntityName = "League", Service = "riot" });
                await harness.CompleteAndAwaitHandlersAsync(removal);
                break;
            case CountStep.Complete:
                harness.Tracker.UpdateProgress(countId, 100, "signalr.cacheFileCount.ready");
                harness.Tracker.CompleteOperation(countId, success: true);
                break;
        }
    }
}
