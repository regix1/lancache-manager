using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;

namespace LancacheManager.Tests;

/// <summary>
/// Two asks of one log path that both outwait the mount each leave a blocked read behind. Until the last of those
/// reads ends, a later ask of the path answers the same 503 at once and starts no read of its own.
/// </summary>
public sealed class LogMountOverlappingStallTests
{
    // Each ask's own wait is the mount's answer limit; the pumped catch comes after it ends.
    private static readonly TimeSpan PastAnswerLimit = LogMount.AnswerLimit + TimeSpan.FromSeconds(20);

    [Fact]
    public async Task ALaterAskStartsNoReadWhileAnyEarlierReadOfThePathStillBlocksAsync()
    {
        var orders = new[] { "A", "B" }
            .SelectMany(recordedFirst => new[] { "A", "B" }.Select(releasedFirst => (recordedFirst, releasedFirst)))
            .ToArray();

        var failures = await Task.WhenAll(orders.Select(order => RunOrderAsync(order.recordedFirst, order.releasedFirst)));

        Assert.True(failures.All(failure => failure is null), string.Join("\n", failures.Where(failure => failure is not null)));
    }

    private static async Task<string?> RunOrderAsync(string recordedFirst, string releasedFirst)
    {
        var path = $"/logs/stalled-{Guid.NewGuid():N}";
        var reads = new Dictionary<string, TaskCompletionSource<int>> { ["A"] = new(), ["B"] = new() };
        var contexts = new Dictionary<string, LogFileLockTests.PumpedContext> { ["A"] = new(), ["B"] = new() };
        var asks = reads.Keys.ToDictionary(name => name,
            name => contexts[name].Run(() => LogMount.AwaitAsync(() => reads[name].Task, path, CancellationToken.None)));

        // Both asks outwait the mount; the test decides which of them records its blocked read last.
        var recordedSecond = recordedFirst == "A" ? "B" : "A";
        await contexts[recordedFirst].RunNextAsync(PastAnswerLimit);
        await contexts[recordedSecond].RunNextAsync(PastAnswerLimit);
        await Assert.ThrowsAsync<ServiceUnavailableException>(() => asks["A"]);
        await Assert.ThrowsAsync<ServiceUnavailableException>(() => asks["B"]);

        // One blocked read ends; the other still holds its thread on the mount.
        var releasedSecond = releasedFirst == "A" ? "B" : "A";
        reads[releasedFirst].SetResult(1);
        var readsStarted = 0;
        var later = await Record.ExceptionAsync(() => LogMount.AwaitAsync(() =>
        {
            Interlocked.Increment(ref readsStarted);
            return Task.FromResult(1);
        }, path, CancellationToken.None));
        reads[releasedSecond].SetResult(1);

        return later is ServiceUnavailableException && readsStarted == 0
            ? null
            : $"recorded {recordedFirst} then {recordedSecond}, read {releasedFirst} ended first: while read {releasedSecond} "
                + $"still blocked, the next ask started {readsStarted} new read(s) of the path and answered "
                + (later is null ? "with the read's value instead of the 503" : later.GetType().Name);
    }
}
