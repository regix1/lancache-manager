using System.Collections.Concurrent;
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
    /// Reads that did not answer within <see cref="AnswerLimit"/> and still run, by the path they were asked for.
    /// Each one holds a thread on the mount, so no new read of that path starts until it ends.
    /// </summary>
    private static readonly ConcurrentDictionary<string, Task> _unanswered = new(StringComparer.Ordinal);

    /// <summary>
    /// Runs <paramref name="read"/> on another thread and waits at most <see cref="AnswerLimit"/>
    /// for it, or until <paramref name="cancellationToken"/> ends the request. A mount that does not
    /// answer in time ends the request with a 503 naming <paramref name="path"/>; the blocked thread
    /// is left to finish on its own, and until it does every later ask of that path ends with the
    /// same 503 at once.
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
        if (path is not null && _unanswered.TryGetValue(path, out var earlier) && !earlier.IsCompleted)
        {
            throw NotAnswering(path);
        }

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
            _unanswered[path] = answer;
            _ = answer.ContinueWith(
                ended => _unanswered.TryRemove(new KeyValuePair<string, Task>(path, ended)),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw NotAnswering(path);
        }
    }

    private static ServiceUnavailableException NotAnswering(string? path) =>
        new($"The log directory {path} did not answer within {AnswerLimit.TotalSeconds:0} s. Check the log mount, then try again.")
        {
            StageKey = "errors.logs.mountNotAnswering",
            Context = new Dictionary<string, object?> { ["path"] = path }
        };
}
