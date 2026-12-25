using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;

namespace LancacheManager.Tests;

/// <summary>
/// A browser that aborts a request before its ask of the log mount starts asked nothing of the mount. It must start no
/// read and leave the path open, so the next request for the same log folder reads it on a healthy mount instead of
/// getting the "log directory did not answer" 503. A request canceled while its read still runs leaves that read
/// holding a thread on the mount, so the next ask of the path waits for it and answers the 503 when it stays silent.
/// </summary>
public sealed class LogMountCancelOrderTests
{
    private enum CancelPoint
    {
        BeforeTheAsk,
        WhileTheReadRuns
    }

    [Fact]
    public async Task ARequestCanceledBeforeItsAskStartsNoReadAndLeavesThePathOpenAsync()
    {
        var wrong = new List<string>();
        foreach (var point in Enum.GetValues<CancelPoint>())
        {
            var path = $"/logs/healthy-{Guid.NewGuid():N}";
            var mount = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var canceledAskReads = 0;
            using var request = new CancellationTokenSource();
            if (point == CancelPoint.BeforeTheAsk)
            {
                request.Cancel();
            }

            var canceledAsk = LogMount.AwaitAsync(() =>
            {
                Interlocked.Increment(ref canceledAskReads);
                readStarted.TrySetResult();
                return mount.Task;
            }, path, request.Token);
            if (point == CancelPoint.WhileTheReadRuns)
            {
                await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                request.Cancel();
            }

            var canceled = await Record.ExceptionAsync(() => canceledAsk.WaitAsync(TimeSpan.FromSeconds(10)));
            var answer = 0;
            var later = await Record.ExceptionAsync(async () => answer = await LogMount.AwaitAsync(
                () => Task.FromResult(7), path, CancellationToken.None).WaitAsync(LogMount.AnswerLimit + TimeSpan.FromSeconds(20)));
            mount.SetResult(1);

            if (canceled is not OperationCanceledException)
            {
                wrong.Add($"request canceled {point}: the canceled ask ended with "
                    + (canceled is null ? "the read's value" : canceled.GetType().Name) + " instead of a cancel");
            }

            if (point == CancelPoint.BeforeTheAsk && (later is not null || answer != 7 || canceledAskReads != 0))
            {
                wrong.Add($"request canceled {point}: the canceled ask started {canceledAskReads} read(s) on the mount, "
                    + "and the next request for the same log folder on a healthy mount answered "
                    + (later is null ? $"{answer}" : later is ServiceUnavailableException ? "the \"log directory did not answer\" 503" : later.GetType().Name)
                    + " instead of its read's value 7");
            }

            if (point == CancelPoint.WhileTheReadRuns && later is not ServiceUnavailableException)
            {
                wrong.Add($"request canceled {point}: while its read still held the mount, the next ask of the path answered "
                    + (later is null ? $"{answer}" : later.GetType().Name) + " instead of the 503");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }
}
