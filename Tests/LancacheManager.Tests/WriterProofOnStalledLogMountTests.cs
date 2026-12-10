using System.Diagnostics;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>Runs alone: the check tells its own proof open apart from others by the threads that appear while it runs.</summary>
[CollectionDefinition(nameof(LogLeaseThreadCollection), DisableParallelization = true)]
public sealed class LogLeaseThreadCollection;

/// <summary>
/// A log step's reopen check opens the log files to prove that nothing writes them. On a stalled log mount that
/// open blocks its thread until the mount answers. Whether the request ends before the open starts, ends while it
/// blocks, or finds the folder already held by another request's read, an open left blocked on the folder must keep
/// the folder refused until it ends: a later ask of the folder answers the 503 at once and starts no read of its own.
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
    /// stalled does, so the folder is refused until <paramref name="read"/> ends.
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
