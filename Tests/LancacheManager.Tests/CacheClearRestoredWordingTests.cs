using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;

namespace LancacheManager.Tests;

/// <summary>
/// A cache clear's card is worded from keys the browser translates: the recovery poll a reload reads
/// names the stage the clear is in, and a failed clear saves the failure key and its values, so the
/// run a restart restores ends on the same sentence the live card showed.
/// </summary>
public sealed class CacheClearRestoredWordingTests : IDisposable
{
    internal static readonly MethodInfo CompleteRunFromRecord = typeof(OperationStateService)
        .GetMethod("CompleteRunFromRecord", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lcm-clear-wording", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A temp tree the OS still holds open is not this test's concern.
        }
    }

    [Fact]
    public async Task ARestoredFailedClearEndsOnItsKeyAndTheValuesItNamesAsync()
    {
        await using var live = await ClearRun.CreateAsync(Path.Combine(_root, "live"), start: true);
        // cache_clear for a root it cannot list prints the error and exits 1.
        live.Cleaner.ExitCode = 1;

        var clearId = Assert.IsType<Guid>(await live.Clearing.StartCacheClearAsync());

        var ended = await live.WaitForTerminalAsync(clearId);
        Assert.Equal("failed", ended.Status);
        Assert.Equal("signalr.cacheClear.error.fatal", ended.Message);
        var detail = ended.FailureReason?.Context["errorDetail"]?.ToString();
        Assert.Contains("alpha could not be cleared", detail, StringComparison.Ordinal);
        var saved = live.State.LoadOperationRepairs().Single(repair => repair.Id == clearId);

        // A restart restores the run from its saved record, and the restored card ends at once from it.
        await using var restarted = await ClearRun.CreateAsync(Path.Combine(_root, "restarted"), start: false);
        await restarted.Clearing.RestoreRepairAsync(saved, CancellationToken.None);
        CompleteRunFromRecord.Invoke(restarted.Repairs.Owner, [saved]);

        var restored = Assert.Single(restarted.Repairs.Tracker.GetRuns().Runs, run => run.OperationId == clearId);
        Assert.Equal("failed", restored.Status);
        Assert.Equal("signalr.cacheClear.error.fatal", restored.Message);
        Assert.Equal("signalr.cacheClear.error.fatal", restored.FailureReason?.StageKey);
        Assert.Equal(detail, restored.FailureReason?.Context["errorDetail"]?.ToString());
        await restarted.Notifications.WhenEventAsync(SignalREvents.CacheClearingComplete).WaitAsync(TimeSpan.FromSeconds(5));
        var terminal = Assert.Single(
            restarted.Notifications.PayloadsFor<CacheClearComplete>(SignalREvents.CacheClearingComplete));
        Assert.Equal("signalr.cacheClear.error.fatal", terminal.StageKey);
        Assert.Equal(detail, terminal.Context?["errorDetail"]?.ToString());
    }

    [Fact]
    public async Task ASuccessfulClearEndsOnAKeyLiveAndRestoredAsync()
    {
        await using var live = await ClearRun.CreateAsync(Path.Combine(_root, "live"), start: true);

        var clearId = Assert.IsType<Guid>(await live.Clearing.StartCacheClearAsync());

        Assert.Equal("completed", (await live.WaitForTerminalAsync(clearId)).Status);
        await live.Notifications.WhenEventAsync(SignalREvents.CacheClearingComplete).WaitAsync(TimeSpan.FromSeconds(5));
        var liveTerminal = Assert.Single(
            live.Notifications.PayloadsFor<CacheClearComplete>(SignalREvents.CacheClearingComplete));
        Assert.Equal("signalr.cacheClear.cleared", liveTerminal.StageKey);
        Assert.Equal(1, Convert.ToInt32(liveTerminal.Context?["directories"]));
        var saved = live.State.LoadOperationRepairs().Single(repair => repair.Id == clearId);

        // A restart restores the run from its saved record, and the restored card ends at once from it.
        await using var restarted = await ClearRun.CreateAsync(Path.Combine(_root, "restarted"), start: false);
        await restarted.Clearing.RestoreRepairAsync(saved, CancellationToken.None);
        CompleteRunFromRecord.Invoke(restarted.Repairs.Owner, [saved]);

        await restarted.Notifications.WhenEventAsync(SignalREvents.CacheClearingComplete).WaitAsync(TimeSpan.FromSeconds(5));
        var restoredTerminal = Assert.Single(
            restarted.Notifications.PayloadsFor<CacheClearComplete>(SignalREvents.CacheClearingComplete));
        Assert.True(restoredTerminal.Success);
        Assert.Equal("signalr.cacheClear.completed", restoredTerminal.StageKey);
    }

    [Fact]
    public async Task TheRecoveryPollNamesTheClearStageByKeyAsync()
    {
        await using var run = await ClearRun.CreateAsync(_root, start: true);
        // The browser reads the poll as the app serializes it: camelCase JSON.
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        JsonElement? clearing = null;
        JsonElement? ticked = null;
        run.Cleaner.OnStart = () =>
            clearing = JsonSerializer.SerializeToElement(Assert.Single(run.Clearing.GetActiveOperations()), web);
        run.Cleaner.OnTicked = () =>
            ticked = JsonSerializer.SerializeToElement(Assert.Single(run.Clearing.GetActiveOperations()), web);

        var clearId = Assert.IsType<Guid>(await run.Clearing.StartCacheClearAsync());
        Assert.Equal("completed", (await run.WaitForTerminalAsync(clearId)).Status);

        // A reload before the cleaner's first tick finds the clearing stage.
        Assert.True(clearing!.Value.TryGetProperty("stageKey", out var clearingKey), clearing.Value.GetRawText());
        Assert.Equal("signalr.cacheClear.clearing", clearingKey.GetString());
        // A reload after a tick finds the cleaner's stage with the counts its sentence names.
        Assert.True(ticked!.Value.TryGetProperty("stageKey", out var tickedKey), ticked.Value.GetRawText());
        Assert.Equal("signalr.cacheClear.progress", tickedKey.GetString());
        Assert.True(ticked.Value.TryGetProperty("context", out var context), ticked.Value.GetRawText());
        Assert.Equal(1, context.GetProperty("processed").GetInt32());
        Assert.Equal(1, context.GetProperty("totalDirs").GetInt32());
        Assert.Equal(0, context.GetProperty("activeCount").GetInt32());
    }

    // The speed is saved after the files are gone, so a settings file that cannot be written leaves a clear
    // that worked, and a line in the log.
    [Fact]
    public async Task AClearWhoseSpeedCannotBeStoredEndsCompletedAsync()
    {
        var logger = new CapturingLogger<CacheClearingService>();
        await using ClearRun run = await ClearRun.CreateAsync(_root, start: true, logger);
        run.Cleaner.OnTicked = () => run.State.FailStateWrites = true;

        Guid clearId = Assert.IsType<Guid>(await run.Clearing.StartCacheClearAsync());

        OperationRun ended = await run.WaitForTerminalAsync(clearId);
        Assert.Equal("completed", ended.Status);
        Assert.Null(ended.FailureReason);
        Assert.Null(run.State.GetCacheClearRate(CacheDeleteMode.Preserve));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Exception is ServiceUnavailableException);
    }

    // The page puts its spinner on the disk the run row names. The progress names the disk in work, also during
    // a clear of all, so only the row tells the two apart.
    [Theory]
    [InlineData("alpha")]
    [InlineData(null)]
    public async Task TheRunRowNamesTheDatasourceTheClearWasAskedForAsync(string? asked)
    {
        await using ClearRun live = await ClearRun.CreateAsync(Path.Combine(_root, "live"), start: true);
        OperationRun? ticked = null;
        live.Cleaner.OnTicked = () => ticked = Assert.Single(live.Repairs.Tracker.GetRuns().Runs);

        Guid clearId = Assert.IsType<Guid>(await live.Clearing.StartCacheClearAsync(asked));

        await live.WaitForTerminalAsync(clearId);
        Assert.Equal("running", ticked!.Status);
        Assert.Equal(asked, ticked.Datasource);
        OperationRepair saved = live.State.LoadOperationRepairs().Single(repair => repair.Id == clearId);

        // A restart restores the run from its saved record.
        await using ClearRun restarted = await ClearRun.CreateAsync(Path.Combine(_root, "restarted"), start: false);
        await restarted.Clearing.RestoreRepairAsync(saved, CancellationToken.None);

        OperationRun restored = Assert.Single(
            restarted.Repairs.Tracker.GetRuns().Runs, row => row.OperationId == clearId);
        Assert.Equal(asked, restored.Datasource);
    }

    internal sealed class ClearRun : IAsyncDisposable
    {
        private ClearRun(
            OperationRepairTests.RepairHarness repairs,
            OperationRepairTests.FailingStateService state,
            FakeCleaner cleaner,
            CacheClearingService clearing,
            ScheduledRunReporterTests.CapturingNotificationService notifications)
        {
            Repairs = repairs;
            State = state;
            Cleaner = cleaner;
            Clearing = clearing;
            Notifications = notifications;
        }

        public OperationRepairTests.RepairHarness Repairs { get; }
        public OperationRepairTests.FailingStateService State { get; }
        public FakeCleaner Cleaner { get; }
        public CacheClearingService Clearing { get; }
        public ScheduledRunReporterTests.CapturingNotificationService Notifications { get; }

        public static async Task<ClearRun> CreateAsync(
            string root, bool start, ILogger<CacheClearingService>? logger = null)
        {
            var cache = Path.Combine(root, "cache", "alpha");
            var logs = Path.Combine(root, "logs", "alpha");
            Directory.CreateDirectory(Path.Combine(cache, "aa"));
            Directory.CreateDirectory(logs);
            await File.WriteAllTextAsync(Path.Combine(cache, "aa", "0123456789abcdef0123456789abcdef"), "x");
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["LanCache:DataSources:0:Name"] = "alpha",
                    ["LanCache:DataSources:0:LogPath"] = logs,
                    ["LanCache:DataSources:0:CachePath"] = cache,
                    ["LanCache:DataSources:0:Enabled"] = "true"
                })
                .Build();
            var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            Directory.CreateDirectory(paths.GetOperationsDirectory());
            // The service refuses to launch a cleaner whose binary is missing.
            await File.WriteAllTextAsync(paths.GetRustCacheCleanerPath(), string.Empty);

            var state = OperationRepairTests.CreateFailingStateService(Path.Combine(root, "state"));
            // The repair a clear owes is held, so only the clear itself writes its record.
            var repairs = await OperationRepairTests.RepairHarness.CreateAsync(
                root,
                start: start,
                stateService: state,
                apply: (_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken));
            var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
            var notifications = new ScheduledRunReporterTests.CapturingNotificationService();
            var cleaner = new FakeCleaner(paths);
            var clearing = new CacheClearingService(
                logger ?? NullLogger<CacheClearingService>.Instance,
                notifications,
                configuration,
                paths,
                state,
                cleaner,
                datasources,
                repairs.Tracker,
                new DatasourceCapabilityService(datasources),
                repairs.Owner,
                new OperationConflictChecker(repairs.Tracker, repairs.Owner, NullLogger<OperationConflictChecker>.Instance));
            return new ClearRun(repairs, state, cleaner, clearing, notifications);
        }

        public async Task<OperationRun> WaitForTerminalAsync(Guid operationId)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Repairs.Tracker.GetOperation(operationId)?.Status.IsTerminal() != true)
            {
                Assert.True(DateTime.UtcNow < deadline, "The clear did not end within 10 seconds");
                await Task.Delay(10);
            }
            return Assert.Single(Repairs.Tracker.GetRuns().Runs, run => run.OperationId == operationId);
        }

        public ValueTask DisposeAsync() => Repairs.DisposeAsync();
    }

    /// <summary>
    /// Plays cache_clear over the cache root it is given: a failing run exits with its error. A working
    /// run that deletes files deletes them, writes its progress file and prints one tick for it; then it
    /// either waits until the user's Cancel kills it, or writes its final progress (when it has not yet)
    /// and exits. Its progress reports <see cref="UndeletedFiles"/> files it could not delete. With
    /// <see cref="HeldPastCancel"/> set it is stuck: it ignores the Cancel and ends, canceled, only when
    /// the test completes that source.
    /// </summary>
    internal sealed class FakeCleaner(IPathResolver paths) : RustProcessHelper(
        NullLogger<RustProcessHelper>.Instance,
        new ProcessManager(NullLogger<ProcessManager>.Instance),
        paths,
        operationTracker: null!)
    {
        public int ExitCode { get; set; }
        public int FilesDeleted { get; set; } = 1;
        public bool HeldUntilCanceled { get; set; }
        public int UndeletedFiles { get; set; }
        public TaskCompletionSource? HeldPastCancel { get; set; }
        public TaskCompletionSource Running { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? OnStart { get; set; }
        public Action? OnTicked { get; set; }

        public override async Task<ProcessExecutionResult> ExecuteTrackedProcessWithProgressEventsAsync(
            ProcessStartInfo start,
            Guid? operationId,
            Func<RustProgressEvent, Task>? onProgressEvent,
            string processLabel = "rust",
            CancellationToken cancellationToken = default)
        {
            Assert.Equal("cache_cleaner", processLabel);
            var quoted = Regex.Matches(start.Arguments, "\"([^\"]*)\"");
            var cacheRoot = quoted[0].Groups[1].Value;
            var progressFile = quoted[1].Groups[1].Value;
            OnStart?.Invoke();
            if (ExitCode != 0)
            {
                return new ProcessExecutionResult
                {
                    ExitCode = ExitCode,
                    Error = "Error: failed to enumerate cache root: Input/output error (os error 5)"
                };
            }

            var finished = false;
            if (FilesDeleted > 0)
            {
                foreach (var file in Directory.EnumerateFiles(cacheRoot, "*", SearchOption.AllDirectories).ToList())
                {
                    File.Delete(file);
                }
                finished = !HeldUntilCanceled;
                await WriteProgressAsync(progressFile, finished, cancellationToken);
                await onProgressEvent!(new RustProgressEvent());
                OnTicked?.Invoke();
            }
            Running.TrySetResult();
            if (HeldPastCancel is { } stuck)
            {
                await stuck.Task;
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (HeldUntilCanceled)
            {
                // Only the user's Cancel stops it; canceling kills the real cleaner the same way.
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            if (!finished)
            {
                await WriteProgressAsync(progressFile, finished: true, CancellationToken.None);
            }
            return new ProcessExecutionResult { ExitCode = 0 };
        }

        private Task WriteProgressAsync(string progressFile, bool finished, CancellationToken cancellationToken) =>
            File.WriteAllTextAsync(
                progressFile,
                JsonSerializer.Serialize(new
                {
                    isProcessing = !finished,
                    percentComplete = finished ? 100.0 : 50.0,
                    status = finished ? "completed" : "running",
                    stageKey = "signalr.cacheClear.progress",
                    context = new { processed = 1, totalDirs = 1, activeCount = 0 },
                    directoriesProcessed = finished ? 1 : 0,
                    totalDirectories = 1,
                    bytesDeleted = FilesDeleted * 4096L,
                    filesDeleted = FilesDeleted,
                    activeDirectories = Array.Empty<string>(),
                    activeCount = 0,
                    undeletedFiles = UndeletedFiles
                }),
                cancellationToken);
    }
}
