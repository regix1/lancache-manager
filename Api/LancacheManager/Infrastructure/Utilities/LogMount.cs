using LancacheManager.Middleware;

namespace LancacheManager.Infrastructure.Utilities;

/// <summary>
/// Reads on the log mount made while a request waits. A healthy mount answers a directory or file
/// check at once; a stalled one blocks the calling thread for as long as it stays stalled.
/// </summary>
public static class LogMount
{
    /// <summary>How long a request waits for the log mount to answer one read.</summary>
    public static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Reads whose request stopped waiting (past <see cref="AnswerLimit"/>, or canceled) and that still run, by the
    /// path they were asked for. Each one holds a thread on the mount, so no new read of that path starts until the
    /// last of them ends. Read and changed only under <see cref="_unansweredLock"/>.
    /// </summary>
    private static readonly Dictionary<string, HashSet<Task>> _unanswered = new(StringComparer.Ordinal);

    private static readonly object _unansweredLock = new();

    /// <summary>
    /// Runs <paramref name="read"/> on another thread and waits at most <see cref="AnswerLimit"/>
    /// for it, or until <paramref name="cancellationToken"/> ends the request. A mount that does not
    /// answer in time ends the request with a 503 naming <paramref name="path"/>; the blocked thread
    /// is left to finish on its own, and until it does every later ask of that path ends with the
    /// same 503 at once. A canceled request leaves its read behind the same way.
    /// </summary>
    public static Task<T> AskAsync<T>(Func<T> read, string path, CancellationToken cancellationToken) =>
        AwaitAsync(() => Task.FromResult(read()), path, cancellationToken);

    /// <summary>
    /// <see cref="AskAsync{T}(Func{T}, string, CancellationToken)"/> for a caller that cannot await: it blocks the
    /// calling thread for at most <see cref="AnswerLimit"/>.
    /// </summary>
    public static T Ask<T>(Func<T> read, string path) =>
        AskAsync(read, path, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>
    /// The wait <see cref="AskAsync{T}(Func{T}, string, CancellationToken)"/> gives, for a read that is itself
    /// asynchronous. It starts on another thread, so a mount call it makes before its first await cannot hold the
    /// caller either.
    /// </summary>
    public static async Task<T> AwaitAsync<T>(Func<Task<T>> read, string path, CancellationToken cancellationToken)
    {
        // A path no resolver named has no record to keep: its read is only bounded.
        if (path is not null)
        {
            lock (_unansweredLock)
            {
                if (_unanswered.TryGetValue(path, out var earlier) && earlier.Any(blocked => !blocked.IsCompleted))
                {
                    throw NotAnswering(path);
                }
            }
        }

        // A request that already ended starts no read, so it leaves nothing behind to hold the path.
        cancellationToken.ThrowIfCancellationRequested();

        var answer = Task.Run(read);
        try
        {
            return await answer.WaitAsync(AnswerLimit, cancellationToken);
        }
        catch (TimeoutException) when (path is null)
        {
            throw NotAnswering(path);
        }
        catch (TimeoutException) when (path is not null)
        {
            RecordUnanswered(path, answer);
            throw NotAnswering(path);
        }
        catch (OperationCanceledException) when (path is not null)
        {
            // The request ended first, but its read still holds a thread on the mount until it answers.
            RecordUnanswered(path, answer);
            throw;
        }
    }

    /// <summary>
    /// Keeps <paramref name="path"/> refused while <paramref name="answer"/> runs. The path is released only when its
    /// last recorded read ends, whatever order the reads end in. A read that already ended is removed at once by its
    /// continuation.
    /// </summary>
    private static void RecordUnanswered(string path, Task answer)
    {
        lock (_unansweredLock)
        {
            if (!_unanswered.TryGetValue(path, out var reads))
            {
                reads = [];
                _unanswered[path] = reads;
            }
            reads.Add(answer);
        }

        _ = answer.ContinueWith(
            ended =>
            {
                lock (_unansweredLock)
                {
                    if (_unanswered.TryGetValue(path, out var stillBlocked) && stillBlocked.Remove(ended) && stillBlocked.Count == 0)
                    {
                        _unanswered.Remove(path);
                    }
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static ServiceUnavailableException NotAnswering(string? path) =>
        new($"The log directory {path} did not answer within {AnswerLimit.TotalSeconds:0} s. Check the log mount, then try again.")
        {
            StageKey = "errors.logs.mountNotAnswering",
            Context = new Dictionary<string, object?> { ["path"] = path }
        };
}
