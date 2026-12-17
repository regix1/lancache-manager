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

    private static readonly HashSet<string> _stalledPaths = new(StringComparer.Ordinal);

    private static readonly object _unansweredLock = new();

    private static long _stallTransitionCount;

    /// <summary>
    /// Count of mount stall entries and exits across the process lifetime, read by background monitors to
    /// announce when a stalled mount begins answering again.
    /// </summary>
    public static long StallTransitionCount
    {
        get
        {
            lock (_unansweredLock)
            {
                return _stallTransitionCount;
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="read"/> on another thread and waits at most <see cref="AnswerLimit"/>
    /// for it, or until <paramref name="cancellationToken"/> ends the request. A mount that does not
    /// answer in time ends the request with a 503 naming <paramref name="path"/>; the blocked thread
    /// is left to finish on its own, and until it does every later ask of that path ends with the
    /// same 503 at once. A canceled request leaves its read behind the same way.
    /// </summary>
    public static Task<T> AskAsync<T>(Func<T> read, string path, CancellationToken cancellationToken) =>
        AskAsync(read, path, MountKind.Logs, cancellationToken);

    /// <summary>
    /// Runs <paramref name="read"/> on another thread with the <see cref="AnswerLimit"/> wait,
    /// reporting a stall under <paramref name="kind"/>'s folder label and stage key.
    /// </summary>
    public static Task<T> AskAsync<T>(Func<T> read, string path, MountKind kind, CancellationToken cancellationToken) =>
        AwaitAsync(() => Task.FromResult(read()), path, kind, cancellationToken);

    /// <summary>
    /// <see cref="AskAsync{T}(Func{T}, string, CancellationToken)"/> for a caller that cannot await: it blocks the
    /// calling thread for at most <see cref="AnswerLimit"/>.
    /// </summary>
    public static T Ask<T>(Func<T> read, string path) =>
        Ask(read, path, MountKind.Logs);

    /// <summary>
    /// <see cref="AskAsync{T}(Func{T}, string, MountKind, CancellationToken)"/> for a caller that cannot await: it
    /// blocks the calling thread for at most <see cref="AnswerLimit"/>.
    /// </summary>
    public static T Ask<T>(Func<T> read, string path, MountKind kind) =>
        AskAsync(read, path, kind, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>
    /// The wait <see cref="AskAsync{T}(Func{T}, string, CancellationToken)"/> gives, for a read that is itself
    /// asynchronous. It starts on another thread, so a mount call it makes before its first await cannot hold the
    /// caller either.
    /// </summary>
    public static Task<T> AwaitAsync<T>(Func<Task<T>> read, string path, CancellationToken cancellationToken) =>
        AwaitAsync(read, path, MountKind.Logs, cancellationToken);

    /// <summary>
    /// The wait <see cref="AskAsync{T}(Func{T}, string, MountKind, CancellationToken)"/> gives, for a read that is
    /// itself asynchronous, reporting a stall under <paramref name="kind"/>'s folder label and stage key.
    /// </summary>
    public static async Task<T> AwaitAsync<T>(Func<Task<T>> read, string path, MountKind kind, CancellationToken cancellationToken)
    {
        // A path no resolver named has no record to keep: its read is only bounded.
        if (path is not null)
        {
            lock (_unansweredLock)
            {
                foreach (KeyValuePair<string, HashSet<Task>> entry in _unanswered)
                {
                    if (IsSameOrHttpChildPath(entry.Key, path) && entry.Value.Any(blocked => !blocked.IsCompleted))
                    {
                        if (_stalledPaths.Add(entry.Key))
                        {
                            _stallTransitionCount++;
                        }

                        throw NotAnswering(path, kind);
                    }
                }
            }
        }

        // A request that already ended starts no read, so it leaves nothing behind to hold the path.
        cancellationToken.ThrowIfCancellationRequested();

        var answer = Task.Run(read);
        try
        {
            // The read delegate runs on the mount and takes no token.
            return await answer.WaitAsync(AnswerLimit, cancellationToken);
        }
        catch (TimeoutException) when (path is null)
        {
            throw NotAnswering(path, kind);
        }
        catch (TimeoutException) when (path is not null)
        {
            RecordUnanswered(path, answer, stalled: true);
            throw NotAnswering(path, kind);
        }
        catch (OperationCanceledException) when (path is not null)
        {
            // The request ended first, but its read still holds a thread on the mount until it answers.
            RecordUnanswered(path, answer, stalled: false);
            throw;
        }
    }

    /// <summary>
    /// Keeps <paramref name="path"/> refused while <paramref name="answer"/> runs. The path is released only when its
    /// last recorded read ends, whatever order the reads end in. A read that already ended is removed at once by its
    /// continuation. Only a timed-out read or a path that refused a later caller advances
    /// <see cref="StallTransitionCount"/>.
    /// </summary>
    private static void RecordUnanswered(string path, Task answer, bool stalled)
    {
        if (!stalled && answer.IsCompleted)
        {
            return;
        }

        lock (_unansweredLock)
        {
            if (!_unanswered.TryGetValue(path, out HashSet<Task>? reads))
            {
                reads = [];
                _unanswered[path] = reads;
            }

            if (stalled && _stalledPaths.Add(path))
            {
                _stallTransitionCount++;
            }

            reads.Add(answer);
        }

        _ = answer.ContinueWith(
            ended =>
            {
                lock (_unansweredLock)
                {
                    if (_unanswered.TryGetValue(path, out HashSet<Task>? stillBlocked) && stillBlocked.Remove(ended) && stillBlocked.Count == 0)
                    {
                        _unanswered.Remove(path);
                        if (_stalledPaths.Remove(path))
                        {
                            _stallTransitionCount++;
                        }
                    }
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Matches equal mount paths (ignoring trailing separators) or a bare-metal <c>http</c> child moved by
    /// <c>RefreshLogSources</c>, while never matching empty strings, bare roots, or unrelated nested paths.
    /// </summary>
    private static bool IsSameOrHttpChildPath(string left, string right)
    {
        string trimmedLeft = left.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string trimmedRight = right.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmedLeft.Length == 0 || (trimmedLeft.Length == 2 && trimmedLeft[1] == ':')
            || trimmedRight.Length == 0 || (trimmedRight.Length == 2 && trimmedRight[1] == ':'))
        {
            return false;
        }

        if (string.Equals(trimmedLeft, trimmedRight, StringComparison.Ordinal))
        {
            return true;
        }

        return string.Equals(trimmedRight, Path.Combine(trimmedLeft, "http"), StringComparison.Ordinal)
            || string.Equals(trimmedRight, trimmedLeft + Path.AltDirectorySeparatorChar + "http", StringComparison.Ordinal)
            || string.Equals(trimmedLeft, Path.Combine(trimmedRight, "http"), StringComparison.Ordinal)
            || string.Equals(trimmedLeft, trimmedRight + Path.AltDirectorySeparatorChar + "http", StringComparison.Ordinal);
    }

    private static ServiceUnavailableException NotAnswering(string? path, MountKind kind) =>
        kind == MountKind.Cache
            ? new($"The cache directory {path} did not answer within {AnswerLimit.TotalSeconds:0} s. Check the cache mount, then try again.")
            {
                StageKey = "errors.cache.mountNotAnswering",
                Context = new Dictionary<string, object?> { ["path"] = path }
            }
            : new($"The log directory {path} did not answer within {AnswerLimit.TotalSeconds:0} s. Check the log mount, then try again.")
            {
                StageKey = "errors.logs.mountNotAnswering",
                Context = new Dictionary<string, object?> { ["path"] = path }
            };
}
