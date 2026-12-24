using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Middleware;

namespace LancacheManager.Infrastructure.Utilities;

/// <summary>
/// Helper class for common Rust process operations to eliminate code duplication
/// </summary>
public partial class RustProcessHelper
{
    private readonly ILogger<RustProcessHelper> _logger;
    private readonly ProcessManager _processManager;
    private readonly IPathResolver _pathResolver;
    private readonly IUnifiedOperationTracker _operationTracker;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Default interval (ms) between progress-file polls. Shared so the several callers that poll a
    /// Rust progress JSON file (db reset, log removal, cache clear, corruption removal, eviction scan)
    /// stay consistent instead of scattering 250/500 literals.
    /// </summary>
    public const int DefaultProgressPollMs = 500;

    /// <summary>
    /// Minimum interval (ms) between SignalR progress broadcasts for stdout-tick-driven Rust
    /// operations (game detection, cache size scan, eviction scan, cache clearing). Rust can tick
    /// many times per second and every broadcast is a re-render on every connected client (mobile
    /// browsers crash under the flood), so emitters gate on this unless the stage key changed.
    /// Terminal state always travels on the operation's *Complete event, never a gated progress tick.
    /// </summary>
    public const int ProgressEmitMinIntervalMs = 250;

    public RustProcessHelper(
        ILogger<RustProcessHelper> logger,
        ProcessManager processManager,
        IPathResolver pathResolver,
        IUnifiedOperationTracker operationTracker)
    {
        _logger = logger;
        _processManager = processManager;
        _pathResolver = pathResolver;
        _operationTracker = operationTracker;
    }

    /// <summary>
    /// The Rust binaries' <c>--slice-size</c> flag, with its leading space, for a stored manual
    /// slice size. Null is Auto, which the binaries read from the flag's absence.
    /// </summary>
    public static string SliceSizeFlag(long? sliceSizeBytes) =>
        sliceSizeBytes is long bytes ? $" --slice-size {bytes.ToString(CultureInfo.InvariantCulture)}" : string.Empty;

    /// <summary>
    /// <see cref="SliceSizeFlag"/> as argument-list entries: none for Auto.
    /// </summary>
    public static IReadOnlyList<string> SliceSizeArguments(long? sliceSizeBytes) =>
        sliceSizeBytes is long bytes ? ["--slice-size", bytes.ToString(CultureInfo.InvariantCulture)] : [];

    /// <summary>
    /// Creates a standard ProcessStartInfo for Rust executables
    /// </summary>
    public ProcessStartInfo CreateProcessStartInfo(string executablePath, string arguments, string? workingDirectory = null)
    {
        return new ProcessStartInfo
        {
            FileName = executablePath,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // Enables ProcessManager.GracefulCancelAsync to write the cooperative "CANCEL" line to
            // the child's stdin so Rust binaries can stop cleanly before being force-killed.
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(executablePath)
        };
    }

    /// <summary>
    /// Creates a standard Rust process without shell-style argument parsing. Each value is added
    /// as one operating-system argument, preserving spaces and special characters verbatim.
    /// </summary>
    public ProcessStartInfo CreateProcessStartInfo(
        string executablePath,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null)
    {
        var startInfo = CreateProcessStartInfo(executablePath, string.Empty, workingDirectory);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    /// <summary>
    /// Reads a JSON progress file with proper file sharing settings
    /// </summary>
    public async Task<T?> ReadProgressFileAsync<T>(string progressPath) where T : class
    {
        try
        {
            if (!File.Exists(progressPath))
            {
                return null;
            }

            string json;
            using (var fileStream = new FileStream(progressPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(fileStream))
            {
                json = await reader.ReadToEndAsync();
            }

            // An existing-but-empty file means the Rust side hasn't written its first checkpoint
            // yet (C# pre-creates progress temps via GetTempFileName, and a stdout "started" event
            // can wake an event-driven reader before that first write lands). Same semantics as a
            // missing file - not a parse failure.
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            };

            return JsonSerializer.Deserialize<T>(json, options);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read progress file: {FilePath}", progressPath);
            return null;
        }
    }

    /// <summary>
    /// Safely deletes a temporary file with error handling
    /// </summary>
    public async Task DeleteTempFileAsync(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                await Task.Run(() => File.Delete(filePath));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete temporary file: {FilePath}", filePath);
        }
    }

    /// <summary>
    /// Executes a Rust process and returns output/error streams with proper handling
    /// </summary>
    public virtual Task<ProcessExecutionResult> ExecuteProcessAsync(
        ProcessStartInfo startInfo,
        CancellationToken cancellationToken) =>
        ExecuteTrackedProcessAsync(startInfo, operationId: null, cancellationToken);

    /// <summary>
    /// Executes a Rust process with optional operation-tracker association so universal cancel /
    /// force-kill can terminate the process tree immediately (same pattern as cache clearing).
    /// </summary>
    public Task<ProcessExecutionResult> ExecuteTrackedProcessAsync(
        ProcessStartInfo startInfo,
        Guid? operationId,
        CancellationToken cancellationToken,
        string processLabel = "rust") =>
        ExecuteTrackedProcessWithProgressAsync<object>(
            startInfo,
            operationId,
            progressFilePath: null,
            onProgress: null,
            processLabel,
            cancellationToken: cancellationToken);

    /// <summary>
    /// Core tracked-process runner: associate → execute → disassociate → dispose.
    /// Process kill on cancel is handled by <see cref="IUnifiedOperationTracker"/> when
    /// operationId is set; only untracked runs register a token callback to kill locally.
    /// </summary>
    public async Task<T> RunTrackedProcessAsync<T>(
        ProcessStartInfo startInfo,
        Guid? operationId,
        Func<Process, Task<T>> executeAsync,
        string processLabel = "rust",
        CancellationToken cancellationToken = default)
    {
        var process = Process.Start(startInfo);
        if (process == null)
        {
            throw new Exception($"Failed to start process: {startInfo.FileName}");
        }

        _processManager.Track(process);

        // The scan and every other tracked child share this container memory limit with the
        // manager, so ask the kernel to take the child first when the limit is hit. The
        // child can already have exited here, and /proc can refuse the write; either way the
        // run continues and the failure is visible in the log.
        if (OperatingSystem.IsLinux())
        {
            AllowOneProcessToBeKilled();
            try
            {
                File.WriteAllText($"/proc/{process.Id}/oom_score_adj", "1000");
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                _logger.LogDebug("Process {ProcessId} exited before its out-of-memory score was set", process.Id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "Could not raise the out-of-memory score for {ProcessLabel} process {ProcessId}", processLabel, process.Id);
            }
        }

        // Associate after the Linux oom_score_adj write above so a concurrent tracker
        // cancel/force-kill can find the process; then close the race by killing right away if
        // cancellation already fired before/while we wired everything up.
        if (operationId.HasValue)
        {
            _operationTracker.AssociateProcess(operationId.Value, process);
        }

        // Always register a token-cancel kill callback, even when an operationId is set.
        // A linked/host-shutdown token can cancel outside tracker.CancelOperation; without this the
        // finally would Untrack+Dispose the wrapper while leaving the OS child running. The tracker
        // kills as well, so a normal cancel kills twice, and HasExited does not make the second kill
        // a no-op: the OS has not reaped the child in the instant after Kill, and once the finally
        // below disposes the process every read of it throws instead. KillProcessTree absorbs both.
        var cancelRegistration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(() =>
                _processManager.KillProcessTree(process, $"{processLabel} token-cancel"))
            : default(CancellationTokenRegistration);

        // If the token was already canceled by the time we started, kill now so we don't
        // run the child to completion past a cancel that landed during startup.
        if (cancellationToken.IsCancellationRequested)
        {
            _processManager.KillProcessTree(process, $"{processLabel} already-canceled at start");
        }

        try
        {
            return await executeAsync(process);
        }
        finally
        {
            cancelRegistration.Dispose();

            // The card must not read Canceled while the killed child can still write to the cache,
            // the logs or the database. 5 s is the post-kill wait GracefulCancelAsync already uses.
            if (cancellationToken.IsCancellationRequested)
            {
                await _processManager.WaitAfterKillAsync(process, TimeSpan.FromSeconds(5));
            }

            if (operationId.HasValue)
            {
                _operationTracker.DisassociateProcess(operationId.Value, process);
            }

            _processManager.Untrack(process);
            process.Dispose();
        }
    }

    /// <summary>
    /// Runs a tracked Rust process, optionally polling a JSON progress file until exit.
    /// Centralizes associate → cancel-kill → disassociate so callers don't duplicate that wiring.
    /// </summary>
    public Task<ProcessExecutionResult> ExecuteTrackedProcessWithProgressAsync<TProgress>(
        ProcessStartInfo startInfo,
        Guid? operationId,
        string? progressFilePath,
        Func<TProgress, Task>? onProgress,
        string processLabel = "rust",
        int pollIntervalMs = DefaultProgressPollMs,
        Action<string>? onStderrLine = null,
        int? maxRetainedStderrChars = null,
        CancellationToken cancellationToken = default) where TProgress : class =>
        RunTrackedProcessAsync(
            startInfo,
            operationId,
            process => ExecuteWithProgressPollingAsync(
                process,
                progressFilePath,
                onProgress,
                pollIntervalMs,
                onStderrLine,
                maxRetainedStderrChars,
                cancellationToken),
            processLabel: processLabel,
            cancellationToken: cancellationToken);

    private async Task<ProcessExecutionResult> ExecuteWithProgressPollingAsync<TProgress>(
        Process process,
        string? progressFilePath,
        Func<TProgress, Task>? onProgress,
        int pollIntervalMs,
        Action<string>? onStderrLine,
        int? maxRetainedStderrChars,
        CancellationToken cancellationToken) where TProgress : class
    {
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? pollTask = null;
        if (!string.IsNullOrEmpty(progressFilePath) && onProgress != null)
        {
            pollTask = Task.Run(
                () => PollProgressFileLoopAsync<TProgress>(
                    progressFilePath,
                    onProgress,
                    () => !process.HasExited,
                    pollIntervalMs,
                    pollCts.Token),
                pollCts.Token);
        }

        // Stream reads deliberately do not use the operation token. Cancellation kills the child;
        // EOF then drains diagnostics without abandoning a pipe or deadlocking process shutdown.
        Task<string> outputTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errorTask = PumpStderrLinesAsync(
            process.StandardError,
            onStderrLine,
            maxRetainedStderrChars,
            ex => _logger.LogWarning(ex, "Rust stderr observer threw; continuing to drain the child pipe"));

        try
        {
            await _processManager.WaitForExitAsync(process, cancellationToken);

            // The child atomically writes its terminal checkpoint immediately before exit. A
            // periodic poll can already hold an older snapshot when process exit wins the race.
            // Drain that poll first, then deliver the terminal checkpoint last so stale progress
            // can never overwrite the completed state.
            await StopProgressPollingAndDeliverTerminalProgressAsync(
                pollCts,
                pollTask,
                progressFilePath,
                onProgress);

            return new ProcessExecutionResult
            {
                ExitCode = process.ExitCode,
                Output = await outputTask,
                Error = await errorTask
            };
        }
        finally
        {
            await StopProgressPollingAsync(pollCts, pollTask);

            // A killed child normally closes both pipes immediately. Bound only the exceptional
            // platform case so cancellation cannot strand the worker forever.
            await Task.WhenAll(
                ObserveReaderTaskAsync(outputTask, "stdout"),
                ObserveReaderTaskAsync(errorTask, "stderr"));
        }
    }

    internal async Task StopProgressPollingAndDeliverTerminalProgressAsync<TProgress>(
        CancellationTokenSource pollCts,
        Task? pollTask,
        string? progressFilePath,
        Func<TProgress, Task>? onProgress) where TProgress : class
    {
        await StopProgressPollingAsync(pollCts, pollTask);
        if (string.IsNullOrEmpty(progressFilePath) || onProgress == null)
        {
            return;
        }

        var terminalProgress = await ReadProgressFileAsync<TProgress>(progressFilePath);
        if (terminalProgress != null)
        {
            await onProgress(terminalProgress);
        }
    }

    internal static async Task StopProgressPollingAsync(
        CancellationTokenSource pollCts,
        Task? pollTask)
    {
        pollCts.Cancel();
        if (pollTask != null)
        {
            try
            {
                await pollTask;
            }
            catch (OperationCanceledException) when (pollCts.IsCancellationRequested)
            {
                // Expected when the polling delay observes cancellation.
            }
        }
    }

    private async Task ObserveReaderTaskAsync(Task<string> task, string streamName)
    {
        try
        {
            var content = await task.WaitAsync(TimeSpan.FromSeconds(2));
            if (streamName == "stderr" && !string.IsNullOrWhiteSpace(content))
            {
                _logger.LogDebug("Canceled/exited process stderr: {Stderr}", content);
            }
        }
        catch (TimeoutException)
        {
            _logger.LogDebug("Timed out draining canceled/exited process {Stream}", streamName);
            _ = task.ContinueWith(
                completed => _logger.LogDebug(
                    completed.Exception,
                    "Late canceled/exited process {Stream} drain faulted",
                    streamName),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Canceled/exited process {Stream} drain faulted", streamName);
        }
    }

    internal static async Task<string> PumpStderrLinesAsync(
        TextReader reader,
        Action<string>? onStderrLine,
        int? maxRetainedChars,
        Action<Exception>? onCallbackError = null)
    {
        if (maxRetainedChars is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRetainedChars));
        }

        var tail = new BoundedTextTail(maxRetainedChars);
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
        {
            tail.AppendLine(line);
            if (onStderrLine == null)
            {
                continue;
            }

            try
            {
                onStderrLine(line);
            }
            catch (Exception ex)
            {
                onCallbackError?.Invoke(ex);
            }
        }

        return tail.ToString();
    }

    private async Task PollProgressFileLoopAsync<T>(
        string progressFilePath,
        Func<T, Task> onProgress,
        Func<bool> shouldContinue,
        int pollIntervalMs,
        CancellationToken cancellationToken) where T : class
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && shouldContinue())
            {
                await Task.Delay(pollIntervalMs, cancellationToken);

                var progressData = await ReadProgressFileAsync<T>(progressFilePath);
                if (progressData != null)
                {
                    await onProgress(progressData);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when cancellation is requested
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error monitoring progress file: {FilePath}", progressFilePath);
        }
    }

    /// <summary>
    /// Set by a repair attempt for its own async flow. A child started in that flow that prints no
    /// progress event and uses no CPU time for this long is killed, and its run throws
    /// <see cref="ServiceUnavailableException"/> with <see cref="SilenceStopStageKey"/>.
    /// </summary>
    internal static readonly AsyncLocal<TimeSpan?> ChildSilenceLimit = new();

    /// <summary>
    /// A log count child that prints nothing and uses no CPU time for this long is stopped,
    /// as one blocked on a stalled log mount does; a long count of a healthy log keeps going.
    /// </summary>
    internal static readonly TimeSpan LogCountSilenceLimit = TimeSpan.FromMinutes(1);

    /// <summary>The ending of a child stopped by <see cref="ChildSilenceLimit"/>.</summary>
    internal const string SilenceStopStageKey = "signalr.generic.stoppedWithoutProgress";

    /// <summary>
    /// Runs a tracked Rust process, consuming LIVE structured progress events from its stdout
    /// (progress_events.rs's started/progress/complete NDJSON protocol) instead of polling a
    /// progress file. Only a binary that actually emits this protocol (every migrated binary now
    /// does: cache_clear, cache_game_detect, log_processor, cache_size, cache_eviction_scan,
    /// corruption_manager, log_manager, and cache-removal binaries) should use
    /// this; a binary that only writes a progress file without emitting events must keep using
    /// <see cref="ExecuteTrackedProcessWithProgressAsync{TProgress}"/>.
    /// The Rust side keeps writing its progress file unchanged (crash-recovery checkpoint); this
    /// only changes what C# reads live, replacing the up-to-<see cref="DefaultProgressPollMs"/>ms
    /// poll delay with an event-driven reaction to each line Rust actually emits.
    /// </summary>
    public virtual async Task<ProcessExecutionResult> ExecuteTrackedProcessWithProgressEventsAsync(
        ProcessStartInfo startInfo,
        Guid? operationId,
        Func<RustProgressEvent, Task>? onProgressEvent,
        string processLabel = "rust",
        CancellationToken cancellationToken = default)
    {
        if (ChildSilenceLimit.Value is not { } limit)
        {
            return await RunTrackedProcessAsync(
                startInfo,
                operationId,
                process => ExecuteWithProgressEventsAsync(process, onProgressEvent, processLabel, cancellationToken),
                processLabel: processLabel,
                cancellationToken: cancellationToken);
        }

        // Linked to the caller's token, so the token-cancel kill stops a silent child and the
        // post-kill wait in RunTrackedProcessAsync sees it exit before this throws.
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        long progressEvents = 0;
        try
        {
            return await RunTrackedProcessAsync(
                startInfo,
                operationId,
                async process =>
                {
                    using var watchStop = new CancellationTokenSource();
                    Task watch = CancelWhenSilentAsync();
                    try
                    {
                        return await ExecuteWithProgressEventsAsync(
                            process,
                            async (RustProgressEvent progressEvent) =>
                            {
                                Interlocked.Increment(ref progressEvents);
                                if (onProgressEvent != null)
                                {
                                    await onProgressEvent(progressEvent);
                                }
                            },
                            processLabel,
                            silence.Token);
                    }
                    finally
                    {
                        watchStop.Cancel();
                        await watch;
                    }

                    // A child counts as working while it prints progress events or uses CPU time; one blocked on
                    // a stalled mount does neither.
                    async Task CancelWhenSilentAsync()
                    {
                        try
                        {
                            long lastEvents = Interlocked.Read(ref progressEvents);
                            TimeSpan lastCpu = process.TotalProcessorTime;
                            long quietSince = Stopwatch.GetTimestamp();
                            while (true)
                            {
                                await Task.Delay(limit / 4, watchStop.Token);
                                long events = Interlocked.Read(ref progressEvents);
                                TimeSpan cpu = process.TotalProcessorTime;
                                if (events != lastEvents || cpu != lastCpu)
                                {
                                    lastEvents = events;
                                    lastCpu = cpu;
                                    quietSince = Stopwatch.GetTimestamp();
                                }
                                else if (Stopwatch.GetElapsedTime(quietSince) >= limit)
                                {
                                    silence.Cancel();
                                    return;
                                }
                            }
                        }
                        catch (OperationCanceledException) when (watchStop.IsCancellationRequested)
                        {
                        }
                        catch (InvalidOperationException)
                        {
                            // The child exited between two checks; there is nothing left to stop.
                        }
                    }
                },
                processLabel: processLabel,
                cancellationToken: silence.Token);
        }
        catch (OperationCanceledException)
            when (silence.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "[{ProcessLabel}] Stopped after {Minutes:0} minutes without progress or CPU time",
                processLabel,
                limit.TotalMinutes);
            // The key reaches the repair card in the reader's language; the text stays for the log.
            throw new ServiceUnavailableException(
                $"{processLabel} wrote no progress and used no CPU time for {limit.TotalMinutes:0} minutes, so it was stopped")
            {
                StageKey = SilenceStopStageKey
            };
        }
    }

    private async Task<ProcessExecutionResult> ExecuteWithProgressEventsAsync(
        Process process,
        Func<RustProgressEvent, Task>? onProgressEvent,
        string processLabel,
        CancellationToken cancellationToken)
    {
        // A child that already exited 0 has finished its work, so only cancel the remaining pipe reads
        // and exit wait when the child is still running or exited non-zero.
        using var reads = new CancellationTokenSource();
        using var stopReads = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited || process.ExitCode != 0)
                {
                    reads.Cancel();
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                try
                {
                    reads.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }, useSynchronizationContext: false);

        var errorTask = process.StandardError.ReadToEndAsync(reads.Token);

        try
        {
            var output = await ConsumeStdoutProgressEventsAsync(process, onProgressEvent, processLabel, reads.Token);

            await _processManager.WaitForExitAsync(process, reads.Token);

            return new ProcessExecutionResult
            {
                ExitCode = process.ExitCode,
                Output = output,
                Error = await errorTask
            };
        }
        finally
        {
            // Mirrors ExecuteWithProgressPollingAsync/LogStderrAsync's defensive stderr
            // observation: on a cancel/kill the read above may fault or never have been awaited
            // in the try block; observe it here so it never goes unobserved, and log any captured
            // stderr at Debug the same way the polling path does.
            try
            {
                var stderr = await errorTask;
                if (!string.IsNullOrWhiteSpace(stderr))
                {
                    _logger.LogDebug("[{ProcessLabel}] Canceled/exited process stderr: {Stderr}", processLabel, stderr);
                }
            }
            catch { /* read may fault when the child was killed */ }
        }
    }

    /// <summary>
    /// When set, progress lines are delivered to the callback and then discarded, and the returned
    /// text is only the latest line that is not a progress event. Only a run with a callback
    /// parses events; the eviction scan always has one (the silence limit adds one to a repair),
    /// and its result is that line. Keeping every progress line holds the whole run in the web
    /// process.
    /// </summary>
    internal static readonly AsyncLocal<bool> DropProgressStdout = new();

    // Per instance: the app registers one helper, and a test's own helper is not blocked by
    // another test's.
    private int _oomGroupRelaxed;

    /// <summary>The container's group out-of-memory switch. A test points it at its own file.</summary>
    internal string OomGroupPath { get; init; } = "/sys/fs/cgroup/memory.oom.group";

    /// <summary>
    /// A container set to kill every process together stops the site when the scan hits the
    /// memory cap. Clearing that flag lets the kernel kill only the scan child, which is marked
    /// to be chosen first. The file is owned by the container runtime and may not be writable.
    /// </summary>
    private void AllowOneProcessToBeKilled()
    {
        if (Interlocked.Exchange(ref _oomGroupRelaxed, 1) != 0)
        {
            return;
        }

        var path = OomGroupPath;
        try
        {
            if (!File.Exists(path) || File.ReadAllText(path).Trim() == "0")
            {
                return;
            }

            File.WriteAllText(path, "0\n");
            _logger.LogInformation(
                "A scan that runs out of memory will stop on its own. The site stays up.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(
                ex,
                "Could not turn off group out-of-memory kills. A scan that hits the container limit can still stop the site.");
        }
    }

    /// <summary>
    /// Reads a process's stdout continuously via ReadLineAsync (no polling, mirrors
    /// RustSpeedTrackerService's stdout-consumption technique), parsing each non-empty line as a
    /// progress_events.rs-shaped JSON event and invoking <paramref name="onProgressEvent"/> for
    /// each one successfully parsed. A malformed/partial line is logged at Debug and skipped
    /// rather than throwing or being silently swallowed. Returns the raw stdout text
    /// (newline-joined); while <see cref="DropProgressStdout"/> is set it returns only the last
    /// line that is not a progress event, and an empty string when no callback is given. Public so
    /// a caller with a bespoke process closure (e.g. one that also needs the raw <see cref="Process"/> for other reasons) can
    /// consume the live event stream directly instead of going through
    /// <see cref="ExecuteTrackedProcessWithProgressEventsAsync"/>.
    /// </summary>
    public async Task<string> ConsumeStdoutProgressEventsAsync(
        Process process,
        Func<RustProgressEvent, Task>? onProgressEvent,
        string processLabel,
        CancellationToken cancellationToken)
    {
        var dropProgressLines = DropProgressStdout.Value;
        var stdoutLines = new List<string>();
        string? keptResult = null;

        string? line;
        while ((line = await process.StandardOutput.ReadLineAsync(cancellationToken)) != null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (onProgressEvent == null)
            {
                stdoutLines.Add(line);
                continue;
            }

            // Progress envelopes are always emitted as a complete single-line JSON object. Some
            // binaries (e.g. cache_size) also print their final result PRETTY-PRINTED on this same
            // stream - those fragment lines ("{", "  \"totalBytes\": ...,", "}") are raw output,
            // not malformed events, so skip them without attempting a parse.
            var trimmed = line.Trim();
            if (!trimmed.StartsWith('{') || !trimmed.EndsWith('}'))
            {
                RememberStdoutLine(line);
                continue;
            }

            RustProgressEvent? progressEvent;
            try
            {
                progressEvent = JsonSerializer.Deserialize<RustProgressEvent>(trimmed, _jsonOptions);
            }
            catch (JsonException ex)
            {
                _logger.LogDebug(ex, "[{ProcessLabel}] Skipping unparseable stdout line: {Line}", processLabel, line);
                RememberStdoutLine(line);
                continue;
            }

            // A JSON line with no "event" field is not a progress_events.rs envelope (every emit
            // method sets a non-empty event); e.g. cache_eviction_scan prints its one-shot
            // ScanResult on this same stdout stream. Skip those so a non-envelope line can't fire a
            // spurious extra terminal callback (duplicate SignalR emit / progress-file read).
            var isProgress = progressEvent != null && !string.IsNullOrEmpty(progressEvent.Event);
            if (isProgress)
            {
                try
                {
                    await onProgressEvent(progressEvent!);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[{ProcessLabel}] Progress event callback threw for event {Event} ({StageKey})", processLabel, progressEvent!.Event, progressEvent.StageKey);
                }
            }

            if (!dropProgressLines || !isProgress)
            {
                RememberStdoutLine(line);
            }
        }

        void RememberStdoutLine(string stdoutLine)
        {
            if (dropProgressLines)
            {
                keptResult = stdoutLine;
            }
            else
            {
                stdoutLines.Add(stdoutLine);
            }
        }

        return dropProgressLines ? keptResult ?? string.Empty : string.Join(Environment.NewLine, stdoutLines);
    }

    /// <summary>
    /// Monitors a progress file and invokes callback with progress updates
    /// </summary>
    public Task MonitorProgressFileAsync<T>(
        string progressPath,
        Func<T, Task> onProgressUpdate,
        CancellationToken cancellationToken,
        int pollIntervalMs = DefaultProgressPollMs) where T : class =>
        PollProgressFileLoopAsync<T>(
            progressPath,
            onProgressUpdate,
            () => true,
            pollIntervalMs,
            cancellationToken);

    /// <summary>
    /// Validates that a Rust binary exists at the specified path
    /// </summary>
    public void EnsureBinaryExists(string binaryPath, string binaryName)
    {
        if (!File.Exists(binaryPath))
        {
            var errorMsg = $"{binaryName} binary not found at {binaryPath}. Please ensure the Rust binaries are built.";
            _logger.LogError(errorMsg);
            throw new FileNotFoundException(errorMsg);
        }
    }

    /// <summary>
    /// Reads an output JSON file and deserializes it (keeps the file for history)
    /// </summary>
    public async Task<T> ReadOutputJsonAsync<T>(
        string outputJsonPath,
        string operationName,
        CancellationToken cancellationToken = default) where T : class
    {
        if (!File.Exists(outputJsonPath))
        {
            _logger.LogError("[{Operation}] Output JSON file not found: {Path}", operationName, outputJsonPath);
            throw new FileNotFoundException($"{operationName} output file not found: {outputJsonPath}");
        }

        // Deserialize straight off the stream - report payloads (corruption chunk lists,
        // removal reports) can run to hundreds of MB, and ReadAllText would hold the whole
        // document as a string next to the parsed result.
        T? result;
        await using (var fileStream = File.OpenRead(outputJsonPath))
        {
            _logger.LogInformation("[{Operation}] Reading JSON output, {Length} bytes", operationName, fileStream.Length);
            result = await JsonSerializer.DeserializeAsync<T>(
                fileStream,
                _jsonOptions,
                cancellationToken);
        }

        if (result == null)
        {
            _logger.LogError("[{Operation}] Failed to parse output JSON", operationName);
            throw new InvalidDataException($"Failed to parse {operationName} output JSON");
        }

        return result;
    }

    /// <summary>
    /// Reads an output JSON file, deserializes it, and cleans it up
    /// </summary>
    public async Task<T> ReadAndCleanupOutputJsonAsync<T>(string outputJsonPath, string operationName) where T : class
    {
        var result = await ReadOutputJsonAsync<T>(outputJsonPath, operationName);

        // Clean up temporary JSON file
        await DeleteTempFileAsync(outputJsonPath);

        return result;
    }

    /// <summary>
    /// Streams a rust binary's output file into a JsonElement without materializing the
    /// document as a string first. Returns null (with a debug log) for an empty file;
    /// parse failures propagate so callers keep their existing cleanup semantics.
    /// </summary>
    private async Task<object?> DeserializeOutputFileAsync(
        string outputFile,
        string binaryName,
        CancellationToken cancellationToken = default)
    {
        await using var fileStream = File.OpenRead(outputFile);
        if (fileStream.Length == 0)
        {
            _logger.LogDebug("{Binary} output file is empty", binaryName);
            return null;
        }

        return await JsonSerializer.DeserializeAsync<object>(fileStream, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Waits for output monitoring tasks to complete with timeout
    /// </summary>
    public async Task AwaitOutputTasksAsync(Task stdoutTask, Task stderrTask, TimeSpan timeout)
    {
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Timeout waiting for stdout/stderr tasks to complete after {Timeout}s", timeout.TotalSeconds);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error waiting for stdout/stderr tasks");
        }
    }

    /// <summary>
    /// Runs the log_manager Rust executable for counting or removing log entries
    /// </summary>
    public async Task<RustExecutionResult> RunLogManagerAsync(
        string command,
        string logsPath,
        string? progressFile = null,
        string? service = null,
        CancellationToken cancellationToken = default)
    {
        string? outputFile = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Use path resolver to get the correct Rust binary path for the current platform
            string rustBinaryPath = _pathResolver.GetRustLogManagerPath();
            EnsureBinaryExists(rustBinaryPath, "log_manager");

            // Create temp file path once if not provided
            outputFile = progressFile ?? Path.GetTempFileName();

            // One entry per argument, so the service reaches the child as given.
            IReadOnlyList<string> arguments = command switch
            {
                "count" => ["count", logsPath, outputFile, "--progress"],
                // The child looks for its flags only before `--`, so a service named like one stays the service.
                "remove" when !string.IsNullOrEmpty(service) =>
                    ["--progress", "--", "remove", logsPath, service, outputFile],
                _ => throw new ArgumentException($"Invalid command or missing parameters: {command}")
            };

            ProcessStartInfo startInfo = CreateProcessStartInfo(rustBinaryPath, arguments);
            // No operationId/UI tracking for this call: it's a synchronous one-shot RPC invoked
            // per datasource from CacheManagementService.GetLogCountsForDatasourceAsync, not a
            // registered IUnifiedOperationTracker operation. The caller's token ends the child
            // when the page closes or the app stops.
            ProcessExecutionResult result = await ExecuteTrackedProcessWithProgressEventsAsync(
                startInfo,
                operationId: null,
                onProgressEvent: evt =>
                {
                    _logger.LogDebug("[log_manager] {Event} ({StageKey})", evt.Event, evt.StageKey);
                    return Task.CompletedTask;
                },
                "log_manager",
                cancellationToken);

            if (result.ExitCode == 0)
            {
                // Try to read output JSON if it exists
                object? data = null;

                if (File.Exists(outputFile))
                {
                    try
                    {
                        data = await DeserializeOutputFileAsync(outputFile, "log_manager", cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to parse log_manager output JSON");
                    }
                }

                return new RustExecutionResult
                {
                    Success = true,
                    ExitCode = 0,
                    Data = data,
                    Error = null
                };
            }

            // A child the caller's token killed exits non-zero once its output ends; on Windows that read
            // can miss the cancel, so surface cancellation as OperationCanceledException.
            cancellationToken.ThrowIfCancellationRequested();
            return new RustExecutionResult
            {
                Success = false,
                ExitCode = result.ExitCode,
                Data = null,
                Error = result.Error
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error running log_manager");
            return new RustExecutionResult
            {
                Success = false,
                ExitCode = -1,
                Data = null,
                Error = ex.Message
            };
        }
        finally
        {
            // Only the temp this call made; the caller owns a progress file it passed in.
            if (progressFile == null && outputFile != null)
            {
                await DeleteTempFileAsync(outputFile);
            }
        }
    }

    /// <summary>
    /// Streams the configured datasource's canonical plain/gzip log rotations through the Rust
    /// log manager and returns its final typed line count. Rust cancellation remains an
    /// <see cref="OperationCanceledException"/> and never becomes a zero count.
    /// </summary>
    public virtual async Task<LogLineCountResult> CountLogLinesAsync(
        string logsPath,
        string? resumePath = null,
        DateTime? sinceUtc = null,
        CancellationToken cancellationToken = default)
    {
        List<string> options = [];
        if (resumePath is not null)
        {
            options.Add("--resume");
            options.Add(resumePath);
        }
        if (sinceUtc.HasValue)
        {
            options.Add("--since");
            options.Add(sinceUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        }

        LogManagerFileProgress progress = await RunLogFileOperationAsync(
            "count-lines",
            logsPath,
            options,
            cancellationToken);

        return new LogLineCountResult(
            progress.LinesProcessed,
            progress.FilesProcessed,
            progress.SourceLineCounts ?? new Dictionary<string, long>())
        {
            FileLineCounts = progress.FileLineCounts ?? new Dictionary<string, long>(),
            StaleReadRecords = progress.StaleReadRecords ?? new Dictionary<string, StaleReadRecords>(),
            SourceLinesSince = progress.SourceLinesSince ?? new Dictionary<string, long>(),
            UnreadableSources = progress.UnreadableSources ?? []
        };
    }

    /// <summary>
    /// Deletes one host-validated active log path through the Rust log manager and returns the
    /// pre-delete byte count reported by Rust.
    /// </summary>
    public virtual async Task<LogFileDeletionResult> DeleteLogFileAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        var progress = await RunLogFileOperationAsync(
            "delete-file",
            filePath,
            [],
            cancellationToken);

        return new LogFileDeletionResult(progress.BytesDeleted);
    }

    /// <summary>
    /// Backstop deadline for one directory's content scan. A stall guard only (e.g. a hung
    /// <c>File::open</c>/<c>read</c> on a network-backed log path); a normal multi-source tail read
    /// completes far inside it. When it fires the child is killed and the scan surfaces a typed
    /// <see cref="TimeoutException"/> the Status Check maps to a fail-soft unreadable state.
    /// </summary>
    public static readonly TimeSpan DefaultContentScanTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Runs the log_service_manager content scan over one datasource log DIRECTORY and returns its
    /// positive-cache candidate records. The Rust side reuses the shared log-source discovery and
    /// BOTH canonical line parsers (the monolithic cachelog format and the per-service
    /// http-detailed format), so bare-metal per-service logs are read the same way as access.log.
    /// The scan is read-only and offset-independent (it never touches the live monitor positions);
    /// path/SSRF safety and host DNS validation stay in the C# caller. Caller cancellation remains a
    /// terminal <see cref="OperationCanceledException"/>; a stalled child that overruns
    /// <paramref name="timeout"/> is killed and surfaced as a <see cref="TimeoutException"/> (never
    /// an empty result), which the Status Check maps to a fail-soft unreadable state.
    /// </summary>
    public virtual async Task<RustContentScanResult> ScanContentSamplesAsync(
        string logDirectory,
        int maxTailBytes = RustContentScanResult.DefaultMaxTailBytes,
        int maxSamples = RustContentScanResult.DefaultMaxSamples,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var scanTimeout = timeout ?? DefaultContentScanTimeout;
        var outputFile = Path.GetTempFileName();
        // Bound the scan with a linked deadline so a stalled child cannot hang the detached Status
        // Check sweep indefinitely. The linked token kills the child when either the caller cancels
        // or the deadline elapses; the catch below keeps those two outcomes distinct.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(scanTimeout);
        try
        {
            var rustBinaryPath = _pathResolver.GetRustLogManagerPath();
            EnsureBinaryExists(rustBinaryPath, "log_service_manager");

            // ArgumentList preserves the configured directory verbatim without shell parsing.
            var startInfo = CreateProcessStartInfo(rustBinaryPath, string.Empty);
            startInfo.ArgumentList.Add("scan-content");
            startInfo.ArgumentList.Add(logDirectory);
            startInfo.ArgumentList.Add(outputFile);
            startInfo.ArgumentList.Add(maxTailBytes.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add(maxSamples.ToString(CultureInfo.InvariantCulture));

            var result = await ExecuteTrackedProcessWithProgressEventsAsync(
                startInfo,
                operationId: null,
                onProgressEvent: evt =>
                {
                    _logger.LogDebug(
                        "[log_service_manager:scan-content] {Event} ({StageKey})",
                        evt.Event,
                        evt.StageKey);
                    return Task.CompletedTask;
                },
                processLabel: "log_service_manager:scan-content",
                cancellationToken: timeoutCts.Token);

            result.EnsureSuccess("log_service_manager", "scan-content", timeoutCts.Token);
            timeoutCts.Token.ThrowIfCancellationRequested();

            return await ReadOutputJsonAsync<RustContentScanResult>(
                outputFile,
                "log_service_manager scan-content",
                timeoutCts.Token);
        }
        catch (OperationCanceledException)
            when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The internal deadline fired (not the caller): the child was killed after stalling past
            // the content-scan budget. Surface a typed timeout the Status Check turns into a
            // fail-soft unreadable state, never terminal cancellation.
            _logger.LogWarning(
                "log_service_manager scan-content exceeded the {TimeoutSeconds:0}s content-scan deadline",
                scanTimeout.TotalSeconds);
            throw new TimeoutException(
                $"log_service_manager scan-content exceeded the {scanTimeout.TotalSeconds:0}s content-scan deadline");
        }
        finally
        {
            await DeleteTempFileAsync(outputFile);
        }
    }

    private async Task<LogManagerFileProgress> RunLogFileOperationAsync(
        string command,
        string path,
        IReadOnlyList<string> options,
        CancellationToken cancellationToken)
    {
        var progressFile = Path.GetTempFileName();
        try
        {
            var rustBinaryPath = _pathResolver.GetRustLogManagerPath();
            EnsureBinaryExists(rustBinaryPath, "log_service_manager");

            // ArgumentList preserves configured paths verbatim without shell parsing or quote
            // construction. CreateProcessStartInfo still supplies the shared redirected/tracked
            // process configuration used by every Rust wrapper.
            var startInfo = CreateProcessStartInfo(rustBinaryPath, string.Empty);
            startInfo.ArgumentList.Add(command);
            startInfo.ArgumentList.Add(path);
            startInfo.ArgumentList.Add(progressFile);
            startInfo.ArgumentList.Add("--progress");
            foreach (var option in options)
            {
                startInfo.ArgumentList.Add(option);
            }

            var result = await ExecuteTrackedProcessWithProgressEventsAsync(
                startInfo,
                operationId: null,
                onProgressEvent: evt =>
                {
                    _logger.LogDebug(
                        "[log_service_manager:{Command}] {Event} ({StageKey})",
                        command,
                        evt.Event,
                        evt.StageKey);
                    return Task.CompletedTask;
                },
                processLabel: $"log_service_manager:{command}",
                cancellationToken: cancellationToken);

            result.EnsureSuccess("log_service_manager", command, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var progress = await ReadOutputJsonAsync<LogManagerFileProgress>(
                progressFile,
                $"log_service_manager {command}",
                cancellationToken);

            if (string.Equals(progress.Status, "canceled", StringComparison.OrdinalIgnoreCase))
            {
                throw new OperationCanceledException(
                    $"log_service_manager {command} was canceled.",
                    cancellationToken);
            }

            if (!string.Equals(progress.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
                progress.IsProcessing)
            {
                throw new InvalidDataException(
                    $"log_service_manager {command} did not produce a completed result.");
            }

            return progress;
        }
        finally
        {
            await DeleteTempFileAsync(progressFile);
        }
    }

    private sealed class LogManagerFileProgress
    {
        [System.Text.Json.Serialization.JsonPropertyName("is_processing")]
        public required bool IsProcessing { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("status")]
        public required string Status { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("lines_processed")]
        public required long LinesProcessed { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("files_processed")]
        public required long FilesProcessed { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("bytes_deleted")]
        public required long BytesDeleted { get; init; }

        /// <summary>Complete-record counts per logical source stem (count-lines only).</summary>
        [System.Text.Json.Serialization.JsonPropertyName("source_line_counts")]
        public Dictionary<string, long>? SourceLineCounts { get; init; }

        /// <summary>Complete-record counts per file name (count-lines only).</summary>
        [System.Text.Json.Serialization.JsonPropertyName("file_line_counts")]
        public Dictionary<string, long>? FileLineCounts { get; init; }

        /// <summary>Read records of removed files per stem with a resume record (count-lines --resume only).</summary>
        [System.Text.Json.Serialization.JsonPropertyName("stale_read_records")]
        public Dictionary<string, StaleReadRecords>? StaleReadRecords { get; init; }

        /// <summary>Complete records at or after --since per logical source stem (count-lines --since only).</summary>
        [System.Text.Json.Serialization.JsonPropertyName("source_lines_since")]
        public Dictionary<string, long>? SourceLinesSince { get; init; }

        /// <summary>Sources whose current file could not be read (count-lines only); left out when there is none.</summary>
        [System.Text.Json.Serialization.JsonPropertyName("unreadable_sources")]
        public List<string>? UnreadableSources { get; init; }
    }

    /// <summary>
    /// Runs the corruption_manager Rust executable for detecting or removing corrupted files
    /// </summary>
    public Task<RustExecutionResult> RunCorruptionManagerAsync(
        string command,
        string logsPath,
        string cachePath,
        string keyScheme,
        string? service = null,
        string? evidenceFile = null,
        string? progressFile = null,
        string? stemPositionsFile = null,
        string? resumeFile = null,
        Guid? operationId = null,
        Func<RustProgressEvent, Task>? onProgressEvent = null,
        Action<ProcessStartInfo>? configureProcess = null,
        long? sliceSizeBytes = null,
        CancellationToken cancellationToken = default) =>
        RunCorruptionManagerCommandAsync(
            command,
            logsPath,
            cachePath,
            keyScheme,
            service,
            evidenceFile,
            progressFile,
            stemPositionsFile,
            resumeFile,
            operationId,
            onProgressEvent,
            configureProcess,
            sliceSizeBytes,
            cancellationToken);

    private async Task<RustExecutionResult> RunCorruptionManagerCommandAsync(
        string command,
        string logsPath,
        string cachePath,
        string keyScheme,
        string? service,
        string? evidenceFile,
        string? progressFile,
        string? stemPositionsFile,
        string? resumeFile,
        Guid? operationId,
        Func<RustProgressEvent, Task>? onProgressEvent,
        Action<ProcessStartInfo>? configureProcess,
        long? sliceSizeBytes,
        CancellationToken cancellationToken)
    {
        // The Rust `remove` command's only data sink is its progress_json file, which the
        // CALLER monitors on a 500ms poll loop (CacheController). Previously that same caller path was
        // ALSO passed here as the "output JSON" we read back after exit — so the poller and the
        // result-reader raced on one file (a poll could read a half-written final-summary tick).
        // Keep them on DISTINCT paths: the Rust binary writes progress to `progressFile` (the poll
        // path) while the post-exit result read targets a SEPARATE internal temp. (Callers consume
        // only Success/Error, not Data, so an empty output read is harmless.) The temp is created up
        // front and removed unconditionally in the finally so it never leaks.
        var progressArg = progressFile;
        var outputFile = Path.GetTempFileName();

        try
        {
            // Use path resolver to get the correct Rust binary path for the current platform
            var rustBinaryPath = _pathResolver.GetRustCorruptionManagerPath();
            EnsureBinaryExists(rustBinaryPath, "corruption_manager");

            // Removal consumes the server-persisted evidence file. Mode, threshold,
            // URLs, and paths are never reconstructed from caller-selected flags.
            var arguments = BuildCorruptionManagerArguments(
                command,
                logsPath,
                cachePath,
                service,
                evidenceFile,
                progressArg,
                keyScheme,
                stemPositionsFile,
                operationId,
                resumeFile,
                sliceSizeBytes);

            _logger.LogInformation("[corruption_manager] Executing: {Binary} {Args}", rustBinaryPath, arguments);

            var startInfo = CreateProcessStartInfo(rustBinaryPath, arguments);
            configureProcess?.Invoke(startInfo);
            var result = await ExecuteTrackedProcessWithProgressEventsAsync(
                startInfo,
                operationId,
                onProgressEvent,
                "corruption_manager",
                cancellationToken);

            // Log stdout and stderr for debugging
            if (!string.IsNullOrEmpty(result.Output))
            {
                _logger.LogInformation("[corruption_manager] stdout: {Output}", result.Output);
            }
            if (!string.IsNullOrEmpty(result.Error))
            {
                _logger.LogWarning("[corruption_manager] stderr: {Error}", result.Error);
            }

            if (result.ExitCode == 0)
            {
                // Try to read the internal output JSON if the binary wrote one. This temp is DISTINCT
                // from the caller-polled progress file (see progressArg above), so reading it can never
                // collide with the 500ms poll. It is cleaned up unconditionally in the finally.
                object? data = null;

                if (File.Exists(outputFile))
                {
                    try
                    {
                        data = await DeserializeOutputFileAsync(outputFile, "corruption_manager", cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Failed to parse corruption_manager output JSON");
                    }
                }

                return new RustExecutionResult
                {
                    Success = true,
                    ExitCode = result.ExitCode,
                    Data = data,
                    Error = null
                };
            }

            // A child the person's stop killed exits non-zero once its output ends; on Windows that read does not see the
            // cancel, so the stop is reported as the cancel it is, as RustProcessResults.EnsureSuccess does.
            cancellationToken.ThrowIfCancellationRequested();
            return new RustExecutionResult
            {
                Success = false,
                ExitCode = result.ExitCode,
                Data = null,
                Error = result.Error
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error running corruption_manager");
            // A keyed stop (the repair silence limit) keeps its key for the repair card.
            return new RustExecutionResult
            {
                Success = false,
                ExitCode = -1,
                Data = null,
                Error = ex is ApiException { StageKey: { } stageKey } ? stageKey : ex.Message
            };
        }
        finally
        {
            // Always remove the internal output-JSON temp (distinct from the caller-polled progress
            // file). The caller owns cleanup of its own progress file.
            await DeleteTempFileAsync(outputFile);
        }
    }

    /// <summary>
    /// One entry per argument, so the service reaches the child as given. The service
    /// follows `--`, which clap reads as the end of the flags, so a service that begins with "-"
    /// is never taken for one.
    /// </summary>
    internal static IReadOnlyList<string> BuildCorruptionManagerArguments(
        string command,
        string logsPath,
        string cachePath,
        string? service,
        string? evidenceFile,
        string? progressFile,
        string keyScheme,
        string? stemPositionsFile = null,
        Guid? operationId = null,
        string? resumeFile = null,
        long? sliceSizeBytes = null) => command switch
        {
            "remove" when !string.IsNullOrEmpty(service)
                && !string.IsNullOrEmpty(cachePath)
                && !string.IsNullOrEmpty(evidenceFile)
                && !string.IsNullOrEmpty(progressFile)
                && !string.IsNullOrEmpty(keyScheme)
                && operationId.HasValue =>
                [
                    "remove",
                    "--evidence-file", evidenceFile, "--progress", "--key-scheme", keyScheme,
                    .. SliceSizeArguments(sliceSizeBytes),
                    "--operation-id", operationId.Value.ToString(),
                    "--", logsPath, cachePath, service, progressFile
                ],
            "remove-logs" when !string.IsNullOrEmpty(service)
                && !string.IsNullOrEmpty(cachePath)
                && !string.IsNullOrEmpty(evidenceFile)
                && !string.IsNullOrEmpty(progressFile)
                && !string.IsNullOrEmpty(keyScheme) =>
                [
                    "remove-logs",
                    "--evidence-file", evidenceFile, "--progress", "--key-scheme", keyScheme,
                    .. SliceSizeArguments(sliceSizeBytes),
                    .. string.IsNullOrEmpty(stemPositionsFile) ? [] : new[] { "--stem-positions", stemPositionsFile },
                    .. string.IsNullOrEmpty(resumeFile) ? [] : new[] { "--resume", resumeFile },
                    "--", logsPath, cachePath, service, progressFile
                ],
            "remove-structural" when !string.IsNullOrEmpty(cachePath)
                && !string.IsNullOrEmpty(evidenceFile)
                && !string.IsNullOrEmpty(progressFile)
                && !string.IsNullOrEmpty(keyScheme)
                && operationId.HasValue =>
                [
                    "remove-structural", cachePath, progressFile,
                    "--evidence-file", evidenceFile, "--progress", "--key-scheme", keyScheme,
                    .. SliceSizeArguments(sliceSizeBytes),
                    "--operation-id", operationId.Value.ToString()
                ],
            _ => throw new ArgumentException($"Invalid command or missing parameters: {command}")
        };

    /// <summary>
    /// Runs the cache_eviction_scan Rust executable
    /// </summary>
    public virtual async Task<RustExecutionResult> RunEvictionScanAsync(
        string datasourceConfigPath,
        string? progressFile = null,
        Guid? operationId = null,
        Func<RustProgressEvent, Task>? onProgressEvent = null,
        Guid? scanId = null,
        string? repairPath = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var rustBinaryPath = _pathResolver.GetRustEvictionScanPath();
            EnsureBinaryExists(rustBinaryPath, "cache_eviction_scan");

            var progressArg = progressFile ?? "none";
            if (!string.IsNullOrWhiteSpace(repairPath) && !scanId.HasValue)
            {
                throw new ArgumentException(
                    "A scan ID is required when an eviction repair file is supplied.",
                    nameof(scanId));
            }

            var arguments = $"\"{datasourceConfigPath}\" \"{progressArg}\" --progress"
                + (scanId.HasValue ? $" --operation-id \"{scanId.Value}\"" : string.Empty)
                + (!string.IsNullOrWhiteSpace(repairPath) ? $" --repair \"{repairPath}\"" : string.Empty);

            _logger.LogInformation("[cache_eviction_scan] Executing: {Binary} {Args}", rustBinaryPath, arguments);

            // Fail fast if cancellation already fired so we never spawn the child.
            cancellationToken.ThrowIfCancellationRequested();

            var startInfo = CreateProcessStartInfo(rustBinaryPath, arguments);
            DropProgressStdout.Value = true;
            try
            {
            var result = await ExecuteTrackedProcessWithProgressEventsAsync(
                startInfo,
                operationId,
                onProgressEvent,
                "cache_eviction_scan",
                cancellationToken);

            if (!string.IsNullOrEmpty(result.Error))
            {
                _logger.LogInformation("[cache_eviction_scan] stderr: {Error}", result.Error);
            }

            // cache_eviction_scan.rs prints its one-shot ScanResult JSON after every progress
            // envelope; on a failure only its failed envelope follows. While progress lines are
            // dropped the reader returns just the last line that is not a progress event, which is
            // that ScanResult. The ScanResult never carries an "event" field, so a JSON object with
            // one is never read as the result (it would read as a success with zero counts).
            JsonElement? scanResult = null;
            foreach (var line in result.Output
                         .Split('\n')
                         .Select(l => l.TrimEnd('\r'))
                         .Reverse())
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var element = System.Text.Json.JsonSerializer.Deserialize<JsonElement>(line);
                    if (element.ValueKind == JsonValueKind.Object && !element.TryGetProperty("event", out _))
                    {
                        scanResult = element;
                        break;
                    }
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Failed to parse cache_eviction_scan stdout JSON line: {Line}", line);
                }
            }

            if (result.ExitCode == 0)
            {
                if (scanResult is { } completed)
                {
                    return new RustExecutionResult { Success = true, Data = completed, Error = null };
                }

                // Exit 0 but no ScanResult line (empty/truncated stdout, or only progress
                // envelopes): treat as failure so the caller cannot complete the scan with zeroed
                // metrics as though it had succeeded.
                _logger.LogWarning("[cache_eviction_scan] Exited 0 but produced no ScanResult line; treating as scan failure");
                return new RustExecutionResult
                {
                    Success = false,
                    Data = null,
                    Error = "cache_eviction_scan exited successfully but produced no scan result line"
                };
            }

            // A failed scan printed its ScanResult with its own error, and a child killed after its
            // result keeps that result; a child killed before it printed none, and the exit code
            // tells the caller it ended from outside.
            if (scanResult is null)
            {
                _logger.LogWarning(
                    "[cache_eviction_scan] Exited with code {ExitCode} before printing a result",
                    result.ExitCode);
            }

            return new RustExecutionResult
            {
                Success = false,
                ExitCode = result.ExitCode,
                Data = scanResult,
                Error = result.Error
            };
            }
            finally
            {
                DropProgressStdout.Value = false;
            }
        }
        catch (OperationCanceledException)
        {
            // Let cancellation propagate so the caller's OCE handling runs instead of
            // being masked as a generic failure result.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error running cache_eviction_scan");
            // A keyed stop (the repair silence limit) keeps its key for the repair card.
            return new RustExecutionResult
            {
                Success = false,
                Data = null,
                Error = ex is ApiException { StageKey: { } stageKey } ? stageKey : ex.Message
            };
        }
    }
}
