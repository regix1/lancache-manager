using System.Collections;
using System.Diagnostics;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>Runs alone: the check tells its own proof open apart from others by the threads that appear while it runs.</summary>
[CollectionDefinition(nameof(LogLeaseThreadCollection), DisableParallelization = true)]
public sealed class LogLeaseThreadCollection;

/// <summary>
/// A log step's reopen check opens the log files to prove that nothing writes them. On a stalled log mount that
/// open blocks its thread until the mount answers. Whether the request ends before the open starts, ends while it
/// blocks, or finds the folder already held by another request's read, an open left blocked on the folder must keep
/// the folder closed until it ends: a later ask of the folder answers the 503 and starts no read of its own.
/// </summary>
[Collection(nameof(LogLeaseThreadCollection))]
public sealed class WriterProofOnStalledLogMountTests
{
    private enum Order
    {
        CanceledBeforeTheProofOpens,
        CanceledWhileTheProofBlocks,
        AnotherReadHoldsTheFolder
    }

    /// <summary>The name <see cref="NginxWriterProbe"/> gives the thread that opens a log for its proof.</summary>
    private const string ProofThreadName = "nginx-log-lease";

    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    /// <summary>How long a proof open queued before the request ended takes to reach the stalled mount.</summary>
    private static readonly TimeSpan ProofStartWindow = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AProofOpenLeftOnAStalledLogMountKeepsTheFolderRefusedInEveryOrderAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var wrong = new List<string>();
        foreach (var order in Enum.GetValues<Order>())
        {
            if (await RunOrderAsync(order) is { } failure)
            {
                wrong.Add(failure);
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public void TryAcquire_WhenFirstProofReleaseThrows_ReleasesRemainingProofsAndKeepsBothErrors()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), "lm-proof-try-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        HashSet<string> earlierProofThreads = ProofThreads();
        try
        {
            string first = Path.Combine(root, "first.log");
            string second = Path.Combine(root, "second.log");
            File.WriteAllText(first, "first");
            File.WriteAllText(second, "second");
            var paths = new InterruptAfterSecondPath(first, second);
            var firstMayEnd = new ManualResetEventSlim();
            AsyncLocal<bool> holdsFirst = HoldFirstProofThread(firstMayEnd);

            holdsFirst.Value = true;
            bool acquired = NginxWriterProbe.TryAcquire(paths, out IReadOnlyList<NginxHeldProof> proofs, out string? error);
            holdsFirst.Value = false;
            firstMayEnd.Set();

            Assert.False(acquired);
            Assert.Empty(proofs);
            Assert.NotNull(error);
            Assert.StartsWith("stop after two leases", error, StringComparison.Ordinal);
            Assert.Contains(new ThreadInterruptedException().Message, error, StringComparison.Ordinal);
            Assert.True(
                SpinWait.SpinUntil(() => !ProofThreads().Except(earlierProofThreads).Any(), AnswerWindow),
                "Not every proof lease was released after the first release threw");
        }
        finally
        {
            ClearPendingInterrupt();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LateProofRelease_WhenFirstProofReleaseThrows_ReleasesRemainingProofsAndLogsErrorAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), "lm-proof-late-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        HashSet<string> earlierProofThreads = ProofThreads();
        var requestEnded = new ManualResetEventSlim();
        // The late release is not the only work that carries the mark: LogMount's record of the abandoned read ends
        // on another thread at the same time. So each marked piece of work starts with an interrupt pending, and
        // each clears its own when it ends, before its thread goes back to the pool and runs another test.
        var marker = new AsyncLocal<int>(args =>
        {
            if (!args.ThreadContextChanged)
            {
                return;
            }

            if (Thread.CurrentThread.Name == ProofThreadName)
            {
                // No proof is taken until the request has ended, so every proof is a late one.
                requestEnded.Wait(AnswerWindow);
            }
            else if (args.CurrentValue == 0)
            {
                ClearPendingInterrupt();
            }
            else if (requestEnded.IsSet)
            {
                Thread.CurrentThread.Interrupt();
            }
        });
        var logger = new CapturingLogger<NginxLogRotationService>();
        IPathResolver resolver = CreatePathResolverProxy(() => Path.Combine(root, "ops"));
        var service = new NginxLogRotationServiceTests.TestNginxLogRotationService(
            logger,
            new ConfigurationBuilder().Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            resolver,
            TimeProvider.System)
        {
            ProbeHostWriters = false
        };
        using var request = new CancellationTokenSource();
        try
        {
            var logFiles = new List<string>(250);
            for (int index = 0; index < 250; index++)
            {
                string logFile = Path.Combine(logs, $"access-{index:D3}.log");
                await File.WriteAllTextAsync(logFile, "line");
                logFiles.Add(logFile);
            }
            var datasource = new ResolvedDatasource
            {
                Name = "alpha",
                CachePath = root,
                ConfiguredLogPath = logs,
                LogPath = logs,
                LogFilePath = logFiles[0],
                Enabled = true
            };

            Task<NginxReopenCheck> check;
            marker.Value = 1;
            try
            {
                check = service.PrepareReopenCheckAsync([datasource], logFiles, expectsPublication: false, request.Token);
            }
            finally
            {
                marker.Value = 0;
            }

            Assert.True(
                SpinWait.SpinUntil(() => ProofThreads().Except(earlierProofThreads).Any(), AnswerWindow),
                "The reopen check never opened a log for its proof");
            request.Cancel();
            Exception? ended = await Record.ExceptionAsync(() => check.WaitAsync(AnswerWindow));
            requestEnded.Set();

            Assert.IsAssignableFrom<OperationCanceledException>(ended);
            Assert.True(
                SpinWait.SpinUntil(() => !ProofThreads().Except(earlierProofThreads).Any(), AnswerWindow),
                "Not every late proof lease was released after the first release threw");
            Assert.Contains(
                logger.Entries,
                entry => entry.Level == LogLevel.Warning && entry.Exception is ThreadInterruptedException);
        }
        finally
        {
            requestEnded.Set();
            await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(root);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_WhenFirstProofReleaseThrows_ReleasesRemainingProofsAndKeepsOriginalErrorAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), "lm-proof-prepare-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        HashSet<string> earlierProofThreads = ProofThreads();
        var logger = new CapturingLogger<NginxLogRotationService>();
        IPathResolver resolver = CreatePathResolverProxy(() =>
        {
            Thread.CurrentThread.Interrupt();
            throw new InvalidOperationException("operations unavailable");
        });
        var service = new NginxLogRotationServiceTests.TestNginxLogRotationService(
            logger,
            new ConfigurationBuilder().Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            resolver,
            TimeProvider.System)
        {
            ProbeHostWriters = false
        };
        try
        {
            string first = Path.Combine(logs, "first.log");
            string second = Path.Combine(logs, "second.log");
            await File.WriteAllTextAsync(first, "first");
            await File.WriteAllTextAsync(second, "second");
            var datasource = new ResolvedDatasource
            {
                Name = "alpha",
                CachePath = root,
                ConfiguredLogPath = logs,
                LogPath = logs,
                LogFilePath = first,
                Enabled = true
            };

            var firstMayEnd = new ManualResetEventSlim();
            AsyncLocal<bool> holdsFirst = HoldFirstProofThread(firstMayEnd);

            holdsFirst.Value = true;
            Exception? thrown = await Record.ExceptionAsync(() =>
                service.PrepareReopenCheckAsync([datasource], [first, second], expectsPublication: false));
            holdsFirst.Value = false;
            firstMayEnd.Set();

            InvalidOperationException original = Assert.IsType<InvalidOperationException>(thrown);
            Assert.Equal("operations unavailable", original.Message);
            Assert.True(
                SpinWait.SpinUntil(() => !ProofThreads().Except(earlierProofThreads).Any(), AnswerWindow),
                "Not every proof lease was released after the first release threw");
            Assert.Contains(
                logger.Entries,
                entry => entry.Level == LogLevel.Warning && entry.Exception is ThreadInterruptedException);
        }
        finally
        {
            ClearPendingInterrupt();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Keeps the first proof's thread from ending until <paramref name="mayEnd"/> is set. A join of a thread that has
    /// ended returns at once and leaves a pending interrupt for the next wait, so the first release would not throw.
    /// </summary>
    private static AsyncLocal<bool> HoldFirstProofThread(ManualResetEventSlim mayEnd)
    {
        Thread? first = null;
        return new AsyncLocal<bool>(args =>
        {
            if (Thread.CurrentThread.Name != ProofThreadName)
            {
                return;
            }

            if (args.CurrentValue)
            {
                Interlocked.CompareExchange(ref first, Thread.CurrentThread, null);
            }
            else if (Thread.CurrentThread == first)
            {
                mayEnd.Wait(AnswerWindow);
            }
        });
    }

    private static void ClearPendingInterrupt()
    {
        try
        {
            Thread.Sleep(1);
        }
        catch (ThreadInterruptedException)
        {
        }
    }

    internal static IPathResolver CreatePathResolverProxy(Func<string> getOperationsDirectory) =>
        CacheScanGateHarness.CreateProxy<IPathResolver>((method, _) => method.Name switch
        {
            nameof(IPathResolver.IsDockerSocketAvailable) => false,
            nameof(IPathResolver.GetOperationsDirectory) => getOperationsDirectory(),
            _ => null
        });

    private sealed class InterruptAfterSecondPath(string first, string second) : IReadOnlyList<string>
    {
        private readonly string[] _paths = [first, second];

        public string this[int index] => _paths[index];
        public int Count => _paths.Length;

        public IEnumerator<string> GetEnumerator()
        {
            yield return _paths[0];
            yield return _paths[1];
            Thread.CurrentThread.Interrupt();
            throw new InvalidOperationException("stop after two leases");
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static async Task<string?> RunOrderAsync(Order order)
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-proof-stall-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        // A named pipe stands in for a log on a stalled mount: opening it blocks until the test opens its other end.
        var log = Path.Combine(logs, "access.log");
        MakeNamedPipe(log);
        var earlierProofThreads = ProofThreads();
        using var request = new CancellationTokenSource();
        using var otherRequest = new CancellationTokenSource();
        // Its continuations run inline, so the other read's hold on the folder is gone when SetResult returns.
        var otherRead = new TaskCompletionSource<int>();
        var service = new NginxLogRotationServiceTests.TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new NginxLogRotationServiceTests.TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = false,
            // The Docker list is the last writer read: no container runs, so the log has no writer and needs the proof.
            OnCommand = _ =>
            {
                if (order == Order.CanceledBeforeTheProofOpens)
                {
                    request.Cancel();
                }
                else if (order == Order.AnotherReadHoldsTheFolder)
                {
                    HoldFolderWithAnotherRead(logs, otherRead, otherRequest);
                }

                return new ProcessCommandResult { ExitCode = 0 };
            }
        };
        var datasource = new ResolvedDatasource
        {
            Name = "alpha",
            CachePath = root,
            ConfiguredLogPath = logs,
            LogPath = logs,
            LogFilePath = log,
            Enabled = true
        };

        try
        {
            var check = service.PrepareReopenCheckAsync([datasource], [log], expectsPublication: false, request.Token);
            if (order == Order.CanceledWhileTheProofBlocks)
            {
                if (!SpinWait.SpinUntil(() => ProofThreads().Except(earlierProofThreads).Any(), AnswerWindow))
                {
                    return $"{order}: the reopen check never opened the log for its proof";
                }

                request.Cancel();
            }

            var ended = await Record.ExceptionAsync(() => check.WaitAsync(AnswerWindow));
            if (ended is TimeoutException)
            {
                return $"{order}: the reopen check was still waiting 15 s after its request ended";
            }

            // An open that never started leaves nothing on the mount, and the folder is free again.
            var proofBlocks = SpinWait.SpinUntil(() => ProofThreads().Except(earlierProofThreads).Any(), ProofStartWindow);
            otherRead.TrySetResult(1);
            if (!proofBlocks)
            {
                return null;
            }

            var readsStarted = 0;
            var later = await Record.ExceptionAsync(() => LogMount.AwaitAsync(() =>
            {
                Interlocked.Increment(ref readsStarted);
                return Task.FromResult(1);
            }, logs, CancellationToken.None).WaitAsync(AnswerWindow));

            return later is ServiceUnavailableException && readsStarted == 0
                ? null
                : $"{order}: while the reopen check's proof open still blocked on the stalled log mount, the next ask of the "
                    + $"log folder started {readsStarted} new read(s) and answered "
                    + (later is null ? "with the read's value instead of the 503" : later.GetType().Name);
        }
        finally
        {
            otherRead.TrySetResult(1);
            // A writer on the pipe lets every open waiting on it return; the proof then fails and its thread ends.
            using (new FileStream(log, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                SpinWait.SpinUntil(() => !ProofThreads().Except(earlierProofThreads).Any(), AnswerWindow);
            }

            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Leaves a canceled ask's read blocked on <paramref name="folder"/>, as a request that ended while the mount
    /// stalled does, so no other read of the folder starts until <paramref name="read"/> ends.
    /// </summary>
    private static void HoldFolderWithAnotherRead(
        string folder,
        TaskCompletionSource<int> read,
        CancellationTokenSource otherRequest)
    {
        var reading = new ManualResetEventSlim();
        var ask = LogMount.AwaitAsync(() =>
        {
            reading.Set();
            return read.Task;
        }, folder, otherRequest.Token);
        reading.Wait(AnswerWindow);
        otherRequest.Cancel();
        Record.Exception(() => ask.Wait(AnswerWindow));
    }

    private static HashSet<string> ProofThreads() =>
        Directory.EnumerateDirectories("/proc/self/task")
            .Where(task => ThreadName(task) == ProofThreadName)
            .Select(task => Path.GetFileName(task))
            .ToHashSet(StringComparer.Ordinal);

    private static string? ThreadName(string task)
    {
        try
        {
            return File.ReadAllText(Path.Combine(task, "comm")).Trim();
        }
        catch (IOException)
        {
            // The thread ended between the listing and the read.
            return null;
        }
    }

    private static void MakeNamedPipe(string path)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "mkfifo",
            UseShellExecute = false,
            ArgumentList = { path }
        })!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"mkfifo {path} exited with {process.ExitCode}");
    }
}
