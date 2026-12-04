using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies what a count or removal's cleanup leaves for the jobs after it: a count that saved its
/// sweep while another job held the cache lock keeps that sweep for the next removal, and every
/// removal gives the cache lock back even when its cleanup cannot reach the operations folder.
/// </summary>
public sealed class RemovalCleanupTests
{
    /// <summary>The job holding the cache lock while a count of the same target starts.</summary>
    private enum LockHolder
    {
        Removal,
        FinishingCount,
        FailingCount
    }

    /// <summary>A target whose count saves a sweep that its removal reuses.</summary>
    private sealed record SweepTarget(
        string SweepKey,
        Func<CacheFileCountBackgroundTests.CountRunHarness, Task> CountAsync,
        Func<CacheFileCountBackgroundTests.CountRunHarness, Task> RemoveAsync);

    private static readonly SweepTarget[] SweepTargets =
    [
        new(
            "service:riot",
            harness => harness.Service.CountServiceCacheFilesAsync(
                "riot", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None),
            harness => harness.Service.RemoveServiceFromCacheAsync("riot")),
        new(
            "named:riot:valorant",
            harness => harness.Service.CountNamedGameCacheFilesAsync(
                "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None),
            harness => harness.Service.RemoveNamedGameFromCacheAsync("riot", "Valorant", "valorant"))
    ];

    /// <summary>Every removal entry point that takes the cache lock, keyed by its method name.</summary>
    private static readonly Dictionary<string, Func<CacheFileCountBackgroundTests.CountRunHarness, Task>> Removals = new()
    {
        [nameof(CacheManagementService.RemoveServiceFromCacheAsync)] =
            harness => harness.Service.RemoveServiceFromCacheAsync("riot"),
        [nameof(CacheManagementService.RemoveNamedGameFromCacheAsync)] =
            harness => harness.Service.RemoveNamedGameFromCacheAsync("riot", "Valorant", "valorant"),
        [nameof(CacheManagementService.RemoveGameFromCacheAsync)] =
            harness => harness.Service.RemoveGameFromCacheAsync(570),
        [nameof(CacheManagementService.RemoveEpicGameFromCacheAsync)] =
            harness => harness.Service.RemoveEpicGameFromCacheAsync("Fortnite", "fn-app")
    };

    [Fact]
    public async Task CountSavingItsSweepWhileAnotherJobHoldsTheCacheLock_KeepsItForTheNextRemovalAsync()
    {
        var wrong = new List<string>();
        foreach (var target in SweepTargets)
        {
            foreach (var holder in Enum.GetValues<LockHolder>())
            {
                foreach (var startsDuringHold in new[] { true, false })
                {
                    if (!await NextRemovalReusesTheCountsSweepAsync(target, holder, startsDuringHold))
                    {
                        wrong.Add($"{target.SweepKey} count started {(startsDuringHold ? "while" : "after")} a {holder} held the lock");
                    }
                }
            }
        }

        Assert.True(
            wrong.Count == 0,
            "The cleanup of the job holding the cache lock removed the saved sweep of a later count of the same target, " +
            "so the next removal swept the whole cache again without --sweep-file: " + string.Join("; ", wrong));
    }

    [Fact]
    public async Task EveryRemoval_GivesTheCacheLockBackWhenItsCleanupCannotReachTheOperationsFolderAsync()
    {
        var found = typeof(CacheManagementService)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(method => method.Name.StartsWith("Remove", StringComparison.Ordinal)
                && method.Name.EndsWith("FromCacheAsync", StringComparison.Ordinal))
            .Select(method => method.Name)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(found);
        Assert.Equal(Removals.Keys.Order(StringComparer.Ordinal).ToList(), found);

        var held = new List<string>();
        foreach (var (name, removeAsync) in Removals)
        {
            if (!await LaterCountRunsAfterFailedCleanupAsync(removeAsync))
            {
                held.Add(name);
            }
        }

        Assert.True(
            held.Count == 0,
            "A removal whose cleanup could not reach the operations folder kept the cache lock, so a count started " +
            "afterwards never ran and every later count and removal waits until a restart: " + string.Join(", ", held));
    }

    private static async Task<bool> NextRemovalReusesTheCountsSweepAsync(
        SweepTarget target,
        LockHolder holder,
        bool startsDuringHold)
    {
        await using var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync(reportingTracker: true);
        SavedSweepStaleWatchTests.ConfigureCountAndRemovalStandIn(harness);
        var standIn = harness.Rust.OnLaunch!;
        var holderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHolder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, onProgressEvent, token) =>
        {
            // The cache lock runs one launch at a time, so the first launch is the holder's.
            if (harness.Rust.Launches.Count == 1)
            {
                holderEntered.TrySetResult();
                await releaseHolder.Task.WaitAsync(token);
                if (holder == LockHolder.FailingCount)
                {
                    throw new InvalidOperationException("count failed");
                }
            }

            return await standIn(launch, onProgressEvent, token);
        };

        var holderRun = holder == LockHolder.Removal ? target.RemoveAsync(harness) : target.CountAsync(harness);
        await holderEntered.Task.WaitAsync(CacheFileCountAliasAndWaiterTests.StepLimit);

        Task laterCount;
        if (startsDuringHold)
        {
            var before = SavedSweepStaleWatchTests.ReadArmedSweep(harness.Service, target.SweepKey);
            laterCount = target.CountAsync(harness);
            await CacheScanDetectionPhaseTests.WaitUntilAsync(
                () => SavedSweepStaleWatchTests.ReadArmedSweep(harness.Service, target.SweepKey) is { } armed
                    && !ReferenceEquals(armed, before));
            releaseHolder.TrySetResult();
            await EndHolderAsync(holderRun, holder);
        }
        else
        {
            releaseHolder.TrySetResult();
            await EndHolderAsync(holderRun, holder);
            laterCount = target.CountAsync(harness);
        }

        await laterCount.WaitAsync(CacheFileCountAliasAndWaiterTests.StepLimit);
        await target.RemoveAsync(harness);
        return harness.Rust.Launches[^1].ArgumentList.Contains("--sweep-file");
    }

    private static async Task EndHolderAsync(Task holderRun, LockHolder holder)
    {
        if (holder == LockHolder.FailingCount)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => holderRun.WaitAsync(CacheFileCountAliasAndWaiterTests.StepLimit));
        }
        else
        {
            await holderRun.WaitAsync(CacheFileCountAliasAndWaiterTests.StepLimit);
        }
    }

    private static async Task<bool> LaterCountRunsAfterFailedCleanupAsync(
        Func<CacheFileCountBackgroundTests.CountRunHarness, Task> removeAsync)
    {
        await using var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();
        var operations = harness.Paths.GetOperationsDirectory();
        harness.Rust.OnLaunch = (_, _, _) =>
        {
            // The operations folder is deleted while the removal runs and a file takes its name, so
            // every later attempt to create it again fails.
            Directory.Delete(operations, recursive: true);
            File.WriteAllText(operations, string.Empty);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };
        await Record.ExceptionAsync(() => removeAsync(harness).WaitAsync(CacheFileCountAliasAndWaiterTests.StepLimit));

        File.Delete(operations);
        Directory.CreateDirectory(operations);
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            CacheFileCountBackgroundTests.WriteCountOutput(launch, 2);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        using var stopCount = new CancellationTokenSource();
        var laterCount = harness.Service.CountServiceCacheFilesAsync(
            "blizzard", Guid.NewGuid(), (_, _) => Task.CompletedTask, stopCount.Token);
        var ran = await Record.ExceptionAsync(() => laterCount.WaitAsync(CacheFileCountAliasAndWaiterTests.StepLimit)) is null;
        await stopCount.CancelAsync();
        await Record.ExceptionAsync(() => laterCount);
        return ran;
    }
}
