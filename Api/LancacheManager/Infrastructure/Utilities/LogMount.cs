// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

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
    /// last of them ends. The value is the <see cref="Environment.TickCount64"/> at which the read has run for
    /// <see cref="AnswerLimit"/>: before it a later ask waits for the read, from then on the read has timed out and
    /// every ask is refused at once. Read and changed only under <see cref="_unansweredLock"/>.
    /// </summary>
    private static readonly Dictionary<string, Dictionary<Task, long>> _unanswered = new(StringComparer.Ordinal);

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
    /// same 503 at once. A canceled request leaves its read behind too: a later ask waits for that
    /// read, which counts against its own limit, and then starts one of its own.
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
        long askEndsAt = Environment.TickCount64 + (long)AnswerLimit.TotalMilliseconds;
        long readTimesOutAt;
        TimeSpan timeLeft;
        Task<T> answer;
        while (true)
        {
            var blocking = new List<Task>();
            lock (_unansweredLock)
            {
                long now = Environment.TickCount64;
                long waitEndsAt = askEndsAt;
                var blockedPaths = new List<string>();
                // A path no resolver named has no record to keep: its read is only bounded.
                if (path is not null)
                {
                    foreach (KeyValuePair<string, Dictionary<Task, long>> entry in _unanswered)
                    {
                        if (!IsSameOrHttpChildPath(entry.Key, path))
                        {
                            continue;
                        }

                        foreach ((Task blocked, long timesOutAt) in entry.Value.Where(unanswered => !unanswered.Key.IsCompleted))
                        {
                            blocking.Add(blocked);
                            blockedPaths.Add(entry.Key);
                            waitEndsAt = Math.Min(waitEndsAt, timesOutAt);
                        }
                    }
                }

                if (waitEndsAt <= now)
                {
                    foreach (string blockedPath in blockedPaths)
                    {
                        MarkStalled(blockedPath);
                    }

                    throw NotAnswering(path, kind);
                }

                // A request that already ended starts no read, so it leaves nothing behind to hold the path.
                cancellationToken.ThrowIfCancellationRequested();

                timeLeft = TimeSpan.FromMilliseconds(waitEndsAt - now);
                if (blocking.Count == 0)
                {
                    // Started under the lock, so no read recorded meanwhile can still hold the path.
                    readTimesOutAt = now + (long)AnswerLimit.TotalMilliseconds;
                    answer = Task.Run(read);
                    break;
                }
            }

            try
            {
                // The reads run on the mount and take no token. WhenAny passes on no exception of theirs.
                await Task.WhenAny(blocking).WaitAsync(timeLeft, cancellationToken);
            }
            catch (TimeoutException)
            {
                // The next pass refuses, unless the read ended in the same moment.
            }
        }

        try
        {
            // The read delegate runs on the mount and takes no token.
            return await answer.WaitAsync(timeLeft, cancellationToken);
        }
        catch (TimeoutException) when (path is null)
        {
            throw NotAnswering(path, kind);
        }
        catch (TimeoutException) when (path is not null)
        {
            RecordUnanswered(path, answer, readTimesOutAt, stalled: true);
            throw NotAnswering(path, kind);
        }
        catch (OperationCanceledException) when (path is not null)
        {
            // The request ended first, but its read still holds a thread on the mount until it answers.
            RecordUnanswered(path, answer, readTimesOutAt, stalled: false);
            throw;
        }
    }

    /// <summary>Counts <paramref name="path"/> as stalled from its first 503 on. Called under <see cref="_unansweredLock"/>.</summary>
    private static void MarkStalled(string path)
    {
        if (_stalledPaths.Add(path))
        {
            _stallTransitionCount++;
        }
    }

    /// <summary>
    /// Keeps new reads off <paramref name="path"/> while <paramref name="answer"/> runs, and refuses it from
    /// <paramref name="timesOutAt"/> on. The path is released only when its last recorded read ends, whatever order
    /// the reads end in. A read that already ended is removed at once by its continuation. Only a request that
    /// ended with the 503 advances <see cref="StallTransitionCount"/>.
    /// </summary>
    private static void RecordUnanswered(string path, Task answer, long timesOutAt, bool stalled)
    {
        if (!stalled && answer.IsCompleted)
        {
            return;
        }

        lock (_unansweredLock)
        {
            if (!_unanswered.TryGetValue(path, out Dictionary<Task, long>? reads))
            {
                reads = [];
                _unanswered[path] = reads;
            }

            if (stalled)
            {
                MarkStalled(path);
            }

            reads.Add(answer, timesOutAt);
        }

        _ = answer.ContinueWith(
            ended =>
            {
                lock (_unansweredLock)
                {
                    if (_unanswered.TryGetValue(path, out Dictionary<Task, long>? stillBlocked) && stillBlocked.Remove(ended) && stillBlocked.Count == 0)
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
