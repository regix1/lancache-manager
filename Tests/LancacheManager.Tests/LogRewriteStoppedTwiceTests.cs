using System.Collections.Concurrent;
using System.Diagnostics;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The three removals that rewrite a log, begun on a new install before the first start had counted that log, and
/// stopped with the app. Whatever each stop left behind, every download since the install reaches the history and no
/// line from before the install does. A datasource named "default" also keeps its position in an older place.
/// </summary>
public sealed class LogRewriteStoppedTwiceTests : IDisposable
{
    private static readonly string[] _linesFromBeforeTheInstall = ["old target 1", "old target 2", "old kept"];
    private static readonly string[] _linesBeforeTheFirstImport = ["new 1", "new 2"];
    private static readonly string[] _linesAfterTheRewrite = ["new 3", "new 4"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-log-rewrite-stopped-twice-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(OperationType.GameRemoval, "alpha")]
    [InlineData(OperationType.LogRemoval, "alpha")]
    [InlineData(OperationType.CorruptionRemoval, "alpha")]
    [InlineData(OperationType.GameRemoval, "default")]
    [InlineData(OperationType.LogRemoval, "default")]
    [InlineData(OperationType.CorruptionRemoval, "default")]
    public async Task EveryDownloadSinceTheInstallIsImportedAfterTwoStopsAsync(OperationType type, string datasource)
    {
        var wrong = new List<string>();
        foreach (bool firstStopAfterTheRewrite in new[] { false, true })
        {
            foreach (bool secondStopAfterTheRewrite in new[] { false, true })
            {
                string root = Path.Combine(_root, $"{firstStopAfterTheRewrite}-{secondStopAfterTheRewrite}");
                HashSet<string> imported = await StopTwiceAndFinishAsync(
                    type, datasource, root, firstStopAfterTheRewrite, secondStopAfterTheRewrite);

                string stops = $"first stop after the rewrite: {firstStopAfterTheRewrite}, second: {secondStopAfterTheRewrite}";
                wrong.AddRange(WrongImports(imported).Select(import => $"({stops}) {import}"));
            }
        }

        Assert.True(wrong.Count == 0, $"{type} in {datasource}: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// The next start finishes the removal while a live import pass already waits for the log. The pass was let in before
    /// the removal rewrote the log, so what it reads depends on the start position it finds once the log is free.
    /// </summary>
    [Theory]
    [InlineData(OperationType.GameRemoval, "alpha")]
    [InlineData(OperationType.LogRemoval, "alpha")]
    [InlineData(OperationType.CorruptionRemoval, "alpha")]
    [InlineData(OperationType.GameRemoval, "default")]
    [InlineData(OperationType.LogRemoval, "default")]
    [InlineData(OperationType.CorruptionRemoval, "default")]
    public async Task ALivePassThatWaitedForTheRewriteReadsOnlyDownloadsSinceTheInstallAsync(OperationType type, string datasource)
    {
        TimeSpan limit = TimeSpan.FromSeconds(30);
        var imported = new HashSet<string>();
        Guid removalId = await StopInsideTheLogStepAsync(type, datasource, _root, afterTheRewrite: false);

        await using OperationRepairTests.DispatchHarness next = await NextStartAsync(type, datasource, _root, [], held: false);
        CountTheLog(next, datasource);
        next.Importer.OnRead = _ => Task.FromResult(ReadForTheRemoval(next, datasource, imported));
        // The removal takes the log and then waits for the speed tracker, before it changes anything.
        Assert.True(next.Owner.TryBeginSpeedTrackerRun());
        await next.Owner.StartAsync(CancellationToken.None);
        await next.Owner.WaitForLogStepAsync(active: true, CancellationToken.None).WaitAsync(limit);
        Task<string[]> pass = RunLivePassAsync(next, datasource);
        await OperationRepairTests.WaitForAsync(() => pass.IsCompleted
            || next.Repairs.Tracker.GetActiveOperations(OperationType.LogProcessing)
                .Any(operation => operation.WaitingForLogLock || operation.BlockedByType is not null));
        Assert.False(pass.IsCompleted, "the live pass did not wait for the log");
        // The removed lines leave the log and new downloads arrive while the removal still holds it.
        RemoveTargetLines(next);
        await File.AppendAllLinesAsync(AccessLog(next), _linesAfterTheRewrite, CancellationToken.None);
        next.Owner.EndSpeedTrackerRun();

        string[] read = await pass.WaitAsync(limit);
        await next.WaitForCompletedAsync(removalId);
        imported.UnionWith(read);
        CountTheLog(next, datasource);
        Assert.True(Import(next, datasource, imported), "the log still waits for its start position after the removal ended");
        string[] wrong = [.. WrongImports(imported)];
        Assert.True(wrong.Length == 0, $"{type} in {datasource}: {string.Join("; ", wrong)}");
    }

    private static IEnumerable<string> WrongImports(HashSet<string> imported)
    {
        string[] missing = [.. _linesBeforeTheFirstImport.Concat(_linesAfterTheRewrite).Except(imported)];
        if (missing.Length > 0)
        {
            yield return $"never imported: {string.Join(", ", missing)}";
        }
        string[] tooOld = [.. _linesFromBeforeTheInstall.Intersect(imported)];
        if (tooOld.Length > 0)
        {
            yield return $"imported from before the install: {string.Join(", ", tooOld)}";
        }
    }

    /// <summary>The log lines the history holds once the third start has finished the removal.</summary>
    private static async Task<HashSet<string>> StopTwiceAndFinishAsync(
        OperationType type, string datasource, string root, bool firstStopAfterTheRewrite, bool secondStopAfterTheRewrite)
    {
        var imported = new HashSet<string>();
        Guid removalId = await StopInsideTheLogStepAsync(type, datasource, root, firstStopAfterTheRewrite);

        ConcurrentQueue<string> children = new();
        await using (OperationRepairTests.DispatchHarness second = await NextStartAsync(type, datasource, root, children, held: true))
        {
            // The count of this start ends before the repair gets its turn.
            CountTheLog(second, datasource);
            second.Importer.OnRead = _ => Task.FromResult(ReadForTheRemoval(second, datasource, imported));
            second.RemovalRust.HeldPurges = 1;
            await second.Owner.StartAsync(CancellationToken.None);
            await OperationRepairTests.WaitForAsync(() => !children.IsEmpty || second.RemovalRust.Launches.Any(launch => launch.Purge));
            if (secondStopAfterTheRewrite)
            {
                RemoveTargetLines(second);
            }
        }

        await using OperationRepairTests.DispatchHarness third = await NextStartAsync(type, datasource, root, children, held: false);
        await File.AppendAllLinesAsync(AccessLog(third), _linesAfterTheRewrite, CancellationToken.None);
        third.Importer.OnRead = _ => Task.FromResult(ReadForTheRemoval(third, datasource, imported));
        await third.Owner.StartAsync(CancellationToken.None);
        await third.WaitForCompletedAsync(removalId);
        CountTheLog(third, datasource);
        Assert.True(Import(third, datasource, imported), "the log still waits for its start position after the removal ended");
        return imported;
    }

    /// <summary>The install's first start, which begins the removal before it counted the log and stops inside its log step.</summary>
    private static async Task<Guid> StopInsideTheLogStepAsync(
        OperationType type, string datasource, string root, bool afterTheRewrite)
    {
        await using OperationRepairTests.DispatchHarness first = await OperationRepairTests.DispatchHarness.CreateAsync(root);
        await File.WriteAllLinesAsync(
            AccessLog(first), [.. _linesFromBeforeTheInstall, .. _linesBeforeTheFirstImport], CancellationToken.None);
        first.State.StartLogSeed([datasource]);
        Guid removalId = await BeginLogStepAsync(first, type, datasource);
        if (afterTheRewrite)
        {
            RemoveTargetLines(first);
        }
        return removalId;
    }

    internal static string AccessLog(OperationRepairTests.DispatchHarness harness) =>
        Path.Combine(harness.Root, "alpha-logs", "access.log");

    internal static async Task<Guid> BeginLogStepAsync(
        OperationRepairTests.DispatchHarness harness, OperationType type, string datasource)
    {
        if (type == OperationType.GameRemoval)
        {
            return await harness.BeginGameRemovalLogStepAsync(datasource);
        }

        OperationRepair removal = type == OperationType.CorruptionRemoval
            ? OperationRepairTests.CleanRemoval(harness, type)
            : new OperationRepair
            {
                Id = Guid.NewGuid(),
                Type = OperationType.LogRemoval,
                Name = "Log Removal",
                StartedAt = DateTime.UtcNow,
                LogRemoval = new LogRemovalRepair { Service = "steam", Datasource = datasource },
                Sources = [harness.RemovalSource()]
            };
        removal.Sources.Single().Datasource = datasource;
        await harness.Owner.PrepareRepairAsync(removal, CancellationToken.None);
        await harness.Owner.StartWorkAsync(removal.Id, datasource, CancellationToken.None);
        await OperationRepairTests.AcceptSourceAsync(harness, removal.Id);
        await harness.Owner.MarkLogRewriteStartedAsync(removal.Id, datasource);
        return removal.Id;
    }

    /// <summary>
    /// The app's next start, before its repairs run. The child that rewrites the log is held, so the test can stop the
    /// app on either side of the rewrite, or it finds no line left to remove and ends.
    /// </summary>
    internal static async Task<OperationRepairTests.DispatchHarness> NextStartAsync(
        OperationType type, string datasource, string root, ConcurrentQueue<string> children, bool held)
    {
        // Every new harness writes its own log, so the log the app stopped with goes back in its place.
        string log = Path.Combine(root, "alpha-logs", "access.log");
        string logAtTheStop = await File.ReadAllTextAsync(log, CancellationToken.None);
        OperationRepairTests.DispatchHarness? started = null;
        started = await OperationRepairTests.DispatchHarness.CreateAsync(
            root,
            start: false,
            registrations: services => services
                .AddSingleton(container => new RustLogRemovalService(
                    NullLogger<RustLogRemovalService>.Instance,
                    started!.Paths,
                    started.Notifications,
                    container.GetRequiredService<CacheManagementService>(),
                    new LogRewriteChild(started, datasource, children, held),
                    LogRotation(started),
                    dbContextFactory: null!,
                    started.Datasources,
                    started.Repairs.Tracker,
                    started.State,
                    started.Owner,
                    new OperationConflictChecker(
                        started.Repairs.Tracker, started.Owner, NullLogger<OperationConflictChecker>.Instance)))
                .AddSingleton(_ => new CorruptionDetectionService(
                    NullLogger<CorruptionDetectionService>.Instance,
                    started!.Configuration,
                    started.Paths,
                    new LogRewriteChild(started, datasource, children, held),
                    started.Notifications,
                    started.Datasources,
                    started.CorruptionContexts,
                    started.Owner,
                    started.Repairs.Tracker,
                    started.Capabilities,
                    CacheScanGateHarness.Idle(),
                    LogRotation(started),
                    started.State,
                    conflictChecker: null!)));
        started.Datasources.GetDatasource("alpha")!.Name = datasource;
        await File.WriteAllTextAsync(log, logAtTheStop, CancellationToken.None);
        if (type == OperationType.CorruptionRemoval)
        {
            string binary = started.Paths.GetRustCorruptionManagerPath();
            Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
            await File.WriteAllTextAsync(binary, "", CancellationToken.None);
        }
        return started;
    }

    private static NginxLogRotationService LogRotation(OperationRepairTests.DispatchHarness harness) => new(
        NullLogger<NginxLogRotationService>.Instance,
        harness.Configuration,
        new ProcessManager(NullLogger<ProcessManager>.Instance),
        harness.Paths);

    /// <summary>
    /// One live pass of the app's own importer, and the lines its child would import. No child runs here: the pass
    /// writes the line it starts at just before it launches one, and writes nothing when it leaves the log unread.
    /// </summary>
    internal static async Task<string[]> RunLivePassAsync(OperationRepairTests.DispatchHarness harness, string datasource)
    {
        await using ServiceProvider services = RemovalInTheRetryMinuteTests.ImportServices(harness.Owner);
        var processor = new RustLogProcessorService(
            NullLogger<RustLogProcessorService>.Instance,
            harness.Paths,
            harness.Notifications,
            harness.State,
            services,
            new RustProcessHelper(
                NullLogger<RustProcessHelper>.Instance,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                harness.Paths,
                harness.Repairs.Tracker),
            harness.Datasources,
            harness.Repairs.Tracker,
            TimeProvider.System);
        string startFile = Path.Combine(harness.Paths.GetOperationsDirectory(), $"rust_positions_{datasource}.json");
        _ = await Record.ExceptionAsync(() => processor.StartProcessingAsync(
            Path.GetDirectoryName(AccessLog(harness))!, liveIngest: true, datasourceName: datasource));
        if (!File.Exists(startFile))
        {
            return [];
        }
        long line = await RemovalInTheRetryMinuteTests.ReadImportStartAsync(startFile);
        return [.. (await File.ReadAllLinesAsync(AccessLog(harness), CancellationToken.None)).Skip((int)line)];
    }

    /// <summary>Replaces the log with one that has no line of the removed target, as the child does.</summary>
    internal static void RemoveTargetLines(OperationRepairTests.DispatchHarness harness)
    {
        string log = AccessLog(harness);
        string replacement = Path.Combine(harness.Root, "access.log.rewritten");
        File.WriteAllLines(replacement, File.ReadAllLines(log).Where(line => !line.Contains("target", StringComparison.Ordinal)));
        File.Delete(log);
        File.Move(replacement, log);
    }

    /// <summary>
    /// The live monitor's count of a log that waits for its start position: the import starts at the first line since
    /// the install.
    /// </summary>
    private static void CountTheLog(OperationRepairTests.DispatchHarness harness, string datasource)
    {
        if (!harness.State.IsLogStartUnset(datasource))
        {
            return;
        }
        int start = File.ReadAllLines(AccessLog(harness)).TakeWhile(line => _linesFromBeforeTheInstall.Contains(line)).Count();
        harness.State.SetLogSourcePositions(
            datasource, start > 0 ? new Dictionary<string, long> { ["access.log"] = start } : []);
        harness.State.RemoveLogSeedPending(datasource);
    }

    /// <summary>
    /// The import pass a game removal asks for before it rewrites the log. When the log still waits for its start
    /// position, the pass reads nothing and the live monitor counts the log before the removal tries again.
    /// </summary>
    private static bool ReadForTheRemoval(
        OperationRepairTests.DispatchHarness harness, string datasource, HashSet<string> imported)
    {
        bool read = Import(harness, datasource, imported);
        CountTheLog(harness, datasource);
        return read;
    }

    /// <summary>
    /// One import pass: reads from the stored position to the end of the log and stores the line it reached. A log that
    /// waits for its start position is left unread. Without a line for the log itself, the datasource's older position
    /// is where the pass starts.
    /// </summary>
    internal static bool Import(OperationRepairTests.DispatchHarness harness, string datasource, HashSet<string> imported)
    {
        if (harness.State.IsLogStartUnset(datasource))
        {
            return false;
        }
        string[] lines = File.ReadAllLines(AccessLog(harness));
        Dictionary<string, long> stored = harness.State.GetLogSourcePositions(datasource);
        long position = stored.Count == 0
            ? harness.State.GetLogPosition(datasource)
            : stored.GetValueOrDefault("access.log");
        imported.UnionWith(lines.Skip((int)position));
        harness.State.SetLogSourcePositions(datasource, new Dictionary<string, long> { ["access.log"] = lines.Length });
        return true;
    }

    /// <summary>
    /// The child of a log removal or a corruption removal. A held one waits for the app's stop; another one finds no
    /// line to remove, publishes the log unchanged and reports that it is done.
    /// </summary>
    private sealed class LogRewriteChild(
        OperationRepairTests.DispatchHarness harness,
        string datasource,
        ConcurrentQueue<string> launches,
        bool held) : RustProcessHelper(
            NullLogger<RustProcessHelper>.Instance,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            harness.Paths,
            harness.Repairs.Tracker)
    {
        public override async Task<ProcessExecutionResult> ExecuteTrackedProcessWithProgressEventsAsync(
            ProcessStartInfo start,
            Guid? operationId,
            Func<RustProgressEvent, Task>? onProgressEvent,
            string processLabel = "rust",
            CancellationToken cancellationToken = default)
        {
            launches.Enqueue(processLabel);
            if (held)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            await harness.RemovalRust.WritePublicationAsync(start, replaced: null, cancellationToken);
            string progressFile = processLabel == "log_removal"
                ? $"log_remove_progress_{datasource}.json"
                : $"corruption_removal_logs_{operationId}_{datasource}.json";
            await File.WriteAllTextAsync(
                Path.Combine(harness.Paths.GetOperationsDirectory(), progressFile),
                """{"status":"completed","percentComplete":100,"context":{"logLines":0}}""",
                cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        }
    }
}
