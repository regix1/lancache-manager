using LancacheManager.Infrastructure.Services;

namespace LancacheManager.Tests;

/// <summary>
/// <c>StateService.RunWithCacheGenerationAsync</c> lets concurrent readers (such as Steam prefill Starts) overlap on
/// the same cache generation without serializing behind one another's daemon acknowledgment, while
/// <c>BumpCacheGenerationAsync</c> waits for active readers to finish before updating the generation and holds back
/// new readers until the bump completes.
/// </summary>
public sealed class CacheGenerationSharedReadTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-cache-gen-shared-" + Guid.NewGuid().ToString("N"));

    public CacheGenerationSharedReadTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentReadersShareTheCurrentCacheGeneration_WhileBumpWaitsForReadersAndExcludesNewOnesAsync()
    {
        var failures = new List<string>();
        await CheckConcurrentReadersOverlapAsync(failures);
        await CheckBumpWaitsForActiveReadersAndExcludesLaterReaderAsync(failures);

        Assert.True(failures.Count == 0,
            "RunWithCacheGenerationAsync serialized concurrent readers or failed to coordinate with BumpCacheGenerationAsync: "
            + string.Join("; ", failures));
    }

    private async Task CheckConcurrentReadersOverlapAsync(List<string> failures)
    {
        var state = NewStateService("overlap");
        await state.BumpCacheGenerationAsync();
        var initial = state.GetCacheGeneration();
        Assert.NotNull(initial);

        var firstEntered = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstReader = state.RunWithCacheGenerationAsync(async generation =>
        {
            firstEntered.TrySetResult(generation);
            await releaseFirst.Task;
            return generation;
        });
        var firstSeen = await firstEntered.Task.WaitAsync(Bound);

        var secondReader = state.RunWithCacheGenerationAsync(async generation =>
        {
            secondEntered.TrySetResult(generation);
            await releaseSecond.Task;
            return generation;
        });

        var overlapped = await Task.WhenAny(secondEntered.Task, Task.Delay(300)) == secondEntered.Task;
        if (!overlapped)
        {
            failures.Add("second RunWithCacheGenerationAsync call waited behind the first reader instead of sharing the active generation");
        }

        releaseFirst.TrySetResult();
        var secondSeen = await secondEntered.Task.WaitAsync(Bound);
        releaseSecond.TrySetResult();

        await Task.WhenAll(firstReader, secondReader).WaitAsync(Bound);
        if (firstSeen != initial || secondSeen != initial)
        {
            failures.Add($"readers observed generations ({firstSeen}, {secondSeen}) instead of {initial}");
        }
    }

    private async Task CheckBumpWaitsForActiveReadersAndExcludesLaterReaderAsync(List<string> failures)
    {
        var state = NewStateService("bump-exclusion");
        await state.BumpCacheGenerationAsync();
        var beforeBump = state.GetCacheGeneration();
        Assert.NotNull(beforeBump);

        var readerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeReader = state.RunWithCacheGenerationAsync(async generation =>
        {
            readerEntered.TrySetResult();
            await releaseReader.Task;
            return generation;
        });
        await readerEntered.Task.WaitAsync(Bound);

        var bumpTask = Task.Run(() => state.BumpCacheGenerationAsync());
        var bumpFinishedWhileReaderActive = await Task.WhenAny(bumpTask, Task.Delay(200)) == bumpTask;
        if (bumpFinishedWhileReaderActive || state.GetCacheGeneration() != beforeBump)
        {
            failures.Add("BumpCacheGenerationAsync updated the generation while an active reader still held the previous generation");
        }

        var laterEntered = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var laterReader = Task.Run(() => state.RunWithCacheGenerationAsync(generation =>
        {
            laterEntered.TrySetResult(generation);
            return Task.FromResult(generation);
        }));

        // The later reader gets time to reach the bump's wait before the active reader lets go, so a reader that
        // is not held back runs here on the old generation instead of slipping in after the bump on its own.
        var laterRanBeforeBump = await Task.WhenAny(laterEntered.Task, Task.Delay(200)) == laterEntered.Task;
        if (laterRanBeforeBump)
        {
            failures.Add("a reader that arrived while BumpCacheGenerationAsync waited ran before the bump finished");
        }

        releaseReader.TrySetResult();
        await activeReader.WaitAsync(Bound);
        await bumpTask.WaitAsync(Bound);

        var afterBump = state.GetCacheGeneration();
        var laterSeen = await laterEntered.Task.WaitAsync(Bound);
        await laterReader.WaitAsync(Bound);

        if (afterBump == beforeBump)
        {
            failures.Add("BumpCacheGenerationAsync did not replace the cache generation");
        }
        if (laterSeen != afterBump)
        {
            failures.Add($"reader queued behind BumpCacheGenerationAsync saw {laterSeen} instead of {afterBump}");
        }
    }

    private StateService NewStateService(string name)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        return StateTestMethods.CreateStateService(folder);
    }
}
