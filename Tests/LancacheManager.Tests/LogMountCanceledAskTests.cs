using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;

namespace LancacheManager.Tests;

/// <summary>
/// A request that ends before the log mount answers (a closed tab, a navigation, a client timeout) leaves its read
/// blocked on the stalled mount just as a request that outwaits the limit does. Until that read ends, a later ask of
/// the same path must answer the same 503 at once and start no read of its own, or every canceled request on a
/// stalled mount holds one more thread on it.
/// </summary>
public sealed class LogMountCanceledAskTests
{
    private enum CancelTime
    {
        WhileTheReadBlocks
    }

    [Fact]
    public async Task ALaterAskStartsNoReadWhileACanceledAsksReadStillBlocksAsync()
    {
        var wrong = new List<string>();
        foreach (var time in Enum.GetValues<CancelTime>())
        {
            var path = $"/logs/stalled-{Guid.NewGuid():N}";
            var mount = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var request = new CancellationTokenSource();
            var canceledAsk = LogMount.AwaitAsync(() =>
            {
                blocked.TrySetResult();
                return mount.Task;
            }, path, request.Token);
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (time == CancelTime.WhileTheReadBlocks)
            {
                request.Cancel();
            }

            await Record.ExceptionAsync(() => canceledAsk.WaitAsync(TimeSpan.FromSeconds(10)));

            var readsStarted = 0;
            var later = await Record.ExceptionAsync(() => LogMount.AwaitAsync(() =>
            {
                Interlocked.Increment(ref readsStarted);
                return Task.FromResult(1);
            }, path, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
            mount.SetResult(1);

            if (later is not ServiceUnavailableException || readsStarted != 0)
            {
                wrong.Add($"request canceled {time}: while its read still blocked on the mount, the next ask of the path "
                    + $"started {readsStarted} new read(s) and answered "
                    + (later is null ? "with the read's value instead of the 503" : later.GetType().Name));
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }
}
