using System.Diagnostics;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;

namespace LancacheManager.Tests;

/// <summary>
/// A request that ends before the log mount answers (a closed tab, a navigation, a client timeout) leaves its read
/// running on the mount. A later ask of the same path starts no read of its own beside it, or every canceled request
/// on a stalled mount holds one more thread on it. It waits for that read and then reads itself; when the read stays
/// silent for its whole limit, the ask answers the 503 and every ask after it is refused at once.
/// </summary>
public sealed class LogMountCanceledAskTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    // What a busy computer may add to a wait, well below the limit of a second ask.
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan PastAnswerLimit = LogMount.AnswerLimit + TimeSpan.FromSeconds(20);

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
            }, path, CancellationToken.None).WaitAsync(PastAnswerLimit));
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

    [Theory]
    [InlineData("", "")]
    [InlineData("", "/http")]
    [InlineData("/http", "")]
    public async Task AnAskAfterACanceledOneGetsItsOwnAnswerOnceTheEarlierReadsEndAsync(string canceledChild, string askedChild)
    {
        string folder = $"/logs/slow-{Guid.NewGuid():N}";
        using var request = new CancellationTokenSource();
        var first = new HeldRead();
        var second = new HeldRead();
        Task<int>[] canceledAsks =
        [
            LogMount.AwaitAsync(first.ReadAsync, folder + canceledChild, request.Token),
            LogMount.AwaitAsync(second.ReadAsync, folder + canceledChild, request.Token)
        ];
        await Task.WhenAll(first.Started, second.Started).WaitAsync(Soon);
        await request.CancelAsync();
        foreach (Task<int> canceledAsk in canceledAsks)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledAsk.WaitAsync(Soon));
        }

        var own = new HeldRead();
        Task<int> later = LogMount.AwaitAsync(own.ReadAsync, folder + askedChild, CancellationToken.None);
        first.Answer(1);
        // The second canceled read still holds the folder, so a read that starts now is one too many.
        Task ended = await Task.WhenAny(own.Started, later, Task.Delay(TimeSpan.FromMilliseconds(300)));
        Assert.True(ended != own.Started, "a read started while a canceled one still ran");
        Assert.True(ended != later, $"the ask ended while a canceled read still ran: {later.Exception?.InnerException?.Message}");

        second.Answer(1);
        await own.Started.WaitAsync(Soon);
        own.Answer(7);

        Assert.Equal(7, await later.WaitAsync(Soon));
    }

    [Fact]
    public async Task ASilentCanceledReadEndsTheWaitingAskInTimeAndTheNextOneAtOnceAsync()
    {
        string path = $"/logs/silent-{Guid.NewGuid():N}";
        HeldRead silent = await CanceledReadAsync(path);
        var own = new HeldRead();

        Stopwatch clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => LogMount.AwaitAsync(own.ReadAsync, path, CancellationToken.None).WaitAsync(PastAnswerLimit));
        TimeSpan waited = clock.Elapsed;
        clock.Restart();
        await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => LogMount.AwaitAsync(own.ReadAsync, path, CancellationToken.None).WaitAsync(PastAnswerLimit));
        TimeSpan refused = clock.Elapsed;
        silent.Answer(1);

        Assert.True(waited < LogMount.AnswerLimit + Slack, $"the waiting ask took {waited.TotalSeconds:0.0} s");
        Assert.True(refused < Slack, $"the ask after the read had timed out took {refused.TotalSeconds:0.0} s");
        Assert.False(own.Started.IsCompleted, "a read started while the canceled one still held the folder");
    }

    [Fact]
    public async Task TheWaitForACanceledReadCountsAgainstTheAsksOwnLimitAsync()
    {
        string path = $"/logs/slow-{Guid.NewGuid():N}";
        HeldRead canceled = await CanceledReadAsync(path);
        var own = new HeldRead();
        Stopwatch clock = Stopwatch.StartNew();
        Task<int> later = LogMount.AwaitAsync(own.ReadAsync, path, CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(5));
        canceled.Answer(1);
        await own.Started.WaitAsync(Soon);

        await Assert.ThrowsAsync<ServiceUnavailableException>(() => later.WaitAsync(PastAnswerLimit));
        Assert.True(clock.Elapsed < LogMount.AnswerLimit + Slack, $"the ask took {clock.Elapsed.TotalSeconds:0.0} s with its wait");

        // That ask gave its read only half the limit, so the read has not timed out and the next ask waits for it.
        Task<int> next = LogMount.AwaitAsync(() => Task.FromResult(7), path, CancellationToken.None);
        Assert.False(next.IsCompleted, "the next ask ended while the read still had time left");
        own.Answer(1);
        Assert.Equal(7, await next.WaitAsync(Soon));
    }

    [Fact]
    public async Task AWaitingAskThatIsCanceledEndsAtOnceAndLeavesNothingBehindAsync()
    {
        string path = $"/logs/slow-{Guid.NewGuid():N}";
        HeldRead canceled = await CanceledReadAsync(path);
        var own = new HeldRead();
        using var request = new CancellationTokenSource();
        Task<int> waiting = LogMount.AwaitAsync(own.ReadAsync, path, request.Token);
        Assert.False(waiting.IsCompleted, "the ask ended while the canceled read still ran");

        await request.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Slack));

        canceled.Answer(1);
        Assert.Equal(7, await LogMount.AwaitAsync(() => Task.FromResult(7), path, CancellationToken.None).WaitAsync(Soon));
        Assert.False(own.Started.IsCompleted, "the canceled ask started a read");
    }

    // Leaves a read of the path that still runs after its request was canceled.
    internal static async Task<HeldRead> CanceledReadAsync(string path)
    {
        var read = new HeldRead();
        using var request = new CancellationTokenSource();
        Task<int> ask = LogMount.AwaitAsync(read.ReadAsync, path, request.Token);
        await read.Started.WaitAsync(Soon);
        await request.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ask.WaitAsync(Soon));
        return read;
    }

    /// <summary>A read of the mount that says when it started and answers when the test tells it to.</summary>
    internal sealed class HeldRead
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public Task<int> ReadAsync()
        {
            _started.TrySetResult();
            return _answer.Task;
        }

        public void Answer(int value) => _answer.TrySetResult(value);
    }
}
