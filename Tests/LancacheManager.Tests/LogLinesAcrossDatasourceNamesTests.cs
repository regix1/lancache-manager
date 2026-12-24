using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An install whose logs lie directly in the log folder can name its one datasource differently from start to start:
/// it depends on whether the folders are searched and whether the cache holds files. Whatever happened to the logs in
/// between, each import goes on after the last line read: no new line is skipped and none is stored twice.
/// </summary>
public sealed class LogLinesAcrossDatasourceNamesTests
{
    private const string Stem = "access.log";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private enum AppStart
    {
        CacheHasFiles,
        CacheIsEmpty,
        SearchOff
    }

    private enum RepairOrder
    {
        BeforeTheStartOfTheMonitor,
        AroundTheStartOfTheMonitor,
        AfterTheStartOfTheMonitor
    }

    // A new install that searches its folders, then one start without the search and one with an empty cache.
    private static readonly AppStart[][] _startOrders =
    [
        [AppStart.CacheHasFiles, AppStart.SearchOff, AppStart.CacheHasFiles, AppStart.CacheIsEmpty],
        [AppStart.CacheHasFiles, AppStart.SearchOff, AppStart.CacheIsEmpty, AppStart.CacheHasFiles],
        [AppStart.CacheHasFiles, AppStart.CacheHasFiles, AppStart.SearchOff, AppStart.CacheIsEmpty],
        [AppStart.CacheHasFiles, AppStart.CacheHasFiles, AppStart.CacheIsEmpty, AppStart.SearchOff],
        [AppStart.CacheHasFiles, AppStart.CacheIsEmpty, AppStart.SearchOff, AppStart.CacheHasFiles],
        [AppStart.CacheHasFiles, AppStart.CacheIsEmpty, AppStart.CacheHasFiles, AppStart.SearchOff],
        [AppStart.CacheIsEmpty, AppStart.CacheHasFiles, AppStart.SearchOff, AppStart.CacheHasFiles],
        [AppStart.CacheIsEmpty, AppStart.SearchOff, AppStart.CacheHasFiles, AppStart.CacheHasFiles],
        [AppStart.CacheIsEmpty, AppStart.CacheHasFiles, AppStart.CacheHasFiles, AppStart.SearchOff]
    ];

    private static readonly (AppStart First, AppStart Next)[] _nameChanges =
    [
        (AppStart.CacheIsEmpty, AppStart.CacheHasFiles),
        (AppStart.CacheHasFiles, AppStart.CacheIsEmpty)
    ];

    [Fact]
    public async Task AStartWithoutTheFolderSearchSkipsNoLaterLineAsync()
    {
        var skipped = new List<string>();
        var twice = new List<string>();
        foreach (AppStart[] order in _startOrders)
        {
            for (int shortened = 0; shortened < order.Length - 1; shortened++)
            {
                using var install = new Install();
                for (int index = 0; index < order.Length; index++)
                {
                    using LogsControllerRustFileOperationsTests.ControllerFixture start = install.NewStart(order[index]);
                    await StartMonitorAsync(start);
                    install.WriteLines(2);
                    install.Import(start);
                    if (index == shortened)
                    {
                        string name = NameOf(start);
                        var removed = new Dictionary<string, long> { [Stem] = install.RemoveLines(int.MaxValue) };
                        start.State.ReduceLogPositionsAfterPurge(name, removed, removed);
                    }
                }

                install.AddProblems(
                    $"{string.Join(", ", order)}, lines removed from the log in start {shortened + 1}", skipped, twice);
            }
        }

        AssertEachLineOnce(skipped, twice);
    }

    [Fact]
    public async Task ARotatedLogDeletedAroundANameChangeSkipsNoNewLineAsync()
    {
        var skipped = new List<string>();
        var twice = new List<string>();
        foreach ((AppStart first, AppStart next) in _nameChanges)
        {
            foreach (bool deletedBeforeTheStart in new[] { true, false })
            {
                using var install = new Install();
                using (LogsControllerRustFileOperationsTests.ControllerFixture start = install.NewStart(first))
                {
                    await StartMonitorAsync(start);
                    install.WriteLines(3);
                    install.Import(start);
                    install.Rotate();
                    install.WriteLines(2);
                    install.Import(start);
                }

                if (deletedBeforeTheStart)
                {
                    install.DeleteRotatedLog();
                }
                install.WriteLines(2);
                using LogsControllerRustFileOperationsTests.ControllerFixture renamed = install.NewStart(next);
                await StartMonitorAsync(renamed);
                install.Import(renamed);
                if (!deletedBeforeTheStart)
                {
                    install.DeleteRotatedLog();
                }
                install.WriteLines(2);
                install.Import(renamed);

                install.AddProblems(
                    $"{first}, then {next}, rotated log deleted {(deletedBeforeTheStart ? "before" : "after")} that start",
                    skipped,
                    twice);
            }
        }

        AssertEachLineOnce(skipped, twice);
    }

    [Fact]
    public async Task ACorruptionRemovalFinishedAroundANameChangeSkipsNoNewLineAsync()
    {
        var skipped = new List<string>();
        var twice = new List<string>();
        foreach ((AppStart first, AppStart next) in _nameChanges)
        {
            foreach (RepairOrder order in Enum.GetValues<RepairOrder>())
            {
                using var install = new Install();
                Guid removalId;
                using (LogsControllerRustFileOperationsTests.ControllerFixture start = install.NewStart(first))
                {
                    await StartMonitorAsync(start);
                    install.WriteLines(5);
                    install.Import(start);
                    removalId = await StopAfterTheCacheStepAsync(install, start);
                }

                install.WriteLines(3);
                using LogsControllerRustFileOperationsTests.ControllerFixture renamed = install.NewStart(next);
                if (order == RepairOrder.AfterTheStartOfTheMonitor)
                {
                    await StartMonitorAsync(renamed);
                }
                await FinishTheRemovalAsync(
                    install,
                    renamed,
                    removalId,
                    duringTheLogStep: () => order == RepairOrder.AroundTheStartOfTheMonitor
                        ? StartMonitorAsync(renamed)
                        : Task.CompletedTask);
                if (order == RepairOrder.BeforeTheStartOfTheMonitor)
                {
                    await StartMonitorAsync(renamed);
                }
                install.Import(renamed);

                install.AddProblems($"{first}, then {next}, removal finished {order}", skipped, twice);
            }
        }

        AssertEachLineOnce(skipped, twice);
    }

    /// <summary>
    /// Leaves the record a removal of repeated-miss files leaves when the app ends after its cache step and before
    /// its log step.
    /// </summary>
    private static async Task<Guid> StopAfterTheCacheStepAsync(
        Install install, LogsControllerRustFileOperationsTests.ControllerFixture start)
    {
        ResolvedDatasource datasource = Assert.Single(start.Datasources.GetDatasources());
        Guid scanId = Guid.NewGuid();
        var removal = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.CorruptionRemoval,
            Name = "Corruption removal: steam",
            StartedAt = DateTime.UtcNow,
            Corruption = new CorruptionRepair
            {
                ScanId = scanId,
                ContractVersion = CorruptionReport.SupportedContractVersion,
                DetectionMethod = CorruptionDetectionMethod.RepeatedMiss,
                Service = "steam"
            },
            Removal = new RemovalRepair
            {
                EntityKey = "steam",
                EntityName = "steam",
                EntityKind = "service",
                Service = "steam",
                DetectionMethod = CorruptionDetectionMethod.RepeatedMiss,
                CorruptionScanId = scanId
            },
            Target = new CacheRepairTarget { Service = "steam" },
            Sources =
            [
                new OperationRepairSource
                {
                    Datasource = datasource.Name,
                    LogRoot = datasource.LogPath,
                    CacheRoot = datasource.CachePath,
                    KeyScheme = "monolithic",
                    ApplyCorruptionCandidates = true
                }
            ]
        };
        await using OperationRepairTests.RepairHarness stopped =
            await OperationRepairTests.RepairHarness.CreateAsync(install.RepairFolder);
        await stopped.Owner.PrepareRepairAsync(removal, CancellationToken.None);
        await stopped.Owner.StartWorkAsync(removal.Id, datasource.Name, CancellationToken.None);
        await stopped.Owner.SaveRepairAsync(
            removal.Id,
            saved =>
            {
                OperationRepairSource source = Assert.Single(saved.Sources);
                source.NativeCompletionAccepted = true;
                source.CorruptionCounts = new CorruptionRemovalCounts { FilesDeleted = 1 };
            },
            CancellationToken.None);
        return removal.Id;
    }

    private static async Task FinishTheRemovalAsync(
        Install install,
        LogsControllerRustFileOperationsTests.ControllerFixture start,
        Guid removalId,
        Func<Task> duringTheLogStep)
    {
        const int removedLines = 3;
        CorruptionDetectionService? detection = null;
        await using OperationRepairTests.RepairHarness restarted = await OperationRepairTests.RepairHarness.CreateAsync(
            install.RepairFolder,
            start: false,
            apply: (repair, cancellationToken) => detection!.ResumeRepairAsync(repair, cancellationToken));
        IConfiguration configuration = new ConfigurationBuilder().Build();
        var processes = new ProcessManager(NullLogger<ProcessManager>.Instance);
        detection = new CorruptionDetectionService(
            NullLogger<CorruptionDetectionService>.Instance,
            configuration,
            start.PathResolver,
            start.RustHelper,
            (ISignalRNotificationService)(object)start.Notifications,
            start.Datasources,
            dbContextFactory: null!,
            restarted.Owner,
            restarted.Tracker,
            new DatasourceCapabilityService(start.Datasources),
            CacheScanGateHarness.Idle(),
            new NginxLogRotationService(
                NullLogger<NginxLogRotationService>.Instance, configuration, processes, start.PathResolver),
            start.State,
            conflictChecker: null!);
        await File.WriteAllTextAsync(
            start.PathResolver.GetRustCorruptionManagerPath(), string.Empty, CancellationToken.None);
        await using var answers = new CorruptionRemovalContractTests.RemovalPipe(start.OperationsPath);
        start.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
        {
            // The child counts a removed line as read below the saved position, and every one without a position.
            string[] arguments = [.. launch.ArgumentList];
            int positionsAt = Array.IndexOf(arguments, "--stem-positions");
            long readLines = long.MaxValue;
            if (positionsAt >= 0)
            {
                Dictionary<string, long> saved = JsonSerializer.Deserialize<Dictionary<string, long>>(
                    await File.ReadAllTextAsync(arguments[positionsAt + 1], cancellationToken))!;
                readLines = saved.GetValueOrDefault(Stem);
            }
            // The first line of the log is older than the install and stays.
            long removedBefore = Math.Clamp(readLines - 1, 0, removedLines);
            await duringTheLogStep();
            await answers.PublishAsync();
            await File.WriteAllTextAsync(
                arguments[^1],
                $$"""{"context":{"logLinesBySource":{"access.log":{{removedLines}}},"logLinesBeforePositionBySource":{"access.log":{{removedBefore}}},"logLines":{{removedLines}},"downloads":0,"logEntries":{{removedLines}}},"percentComplete":100,"status":"completed"}""",
                cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        await restarted.Owner.StartAsync(CancellationToken.None);
        await OperationRepairTests.WaitForAsync(() => restarted.StateService.LoadOperationRepairs()
            .Any(repair => repair.Id == removalId && repair.Phase == OperationRepairPhase.Completed));
        Assert.Equal(removedLines, install.RemoveLines(removedLines));
    }

    private static async Task StartMonitorAsync(LogsControllerRustFileOperationsTests.ControllerFixture start)
    {
        start.State.SetSetupCompleted(true);
        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(start);
        // RunStartupAsync takes no token; WaitAsync bounds the wait.
        await monitor.RunStartupAsync().WaitAsync(Limit, CancellationToken.None);
    }

    private static string NameOf(LogsControllerRustFileOperationsTests.ControllerFixture start) =>
        Assert.Single(start.Datasources.GetDatasources()).Name;

    private static void AssertEachLineOnce(List<string> skipped, List<string> twice)
    {
        Assert.True(skipped.Count == 0, "new log lines were never read:\n" + string.Join("\n", skipped));
        Assert.True(twice.Count == 0, "log lines were stored twice:\n" + string.Join("\n", twice));
    }

    /// <summary>
    /// The folder of one install with its log and the lines its imports stored. An import takes its start line from
    /// the app's saved state and its resume record from the file the app names, and skips as log_processor does: the
    /// saved lines, less the ones the record shows went away with a deleted log (log_resume.rs, deleted_prefix_records).
    /// </summary>
    private sealed class Install : IDisposable
    {
        private readonly string _root =
            Path.Combine(Path.GetTempPath(), "lm-datasource-names-" + Guid.NewGuid().ToString("N"));
        private readonly List<string> _written = [];
        private readonly HashSet<(string Datasource, string Line)> _stored = [];
        private readonly HashSet<string> _skipped = [];
        private int _lastLine;

        public Install()
        {
            Directory.CreateDirectory(Path.Combine(_root, "logs"));
            Directory.CreateDirectory(Path.Combine(_root, "cache"));
            File.WriteAllLines(Log, ["old"]);
        }

        public string RepairFolder => Path.Combine(_root, "repairs");
        private string Log => Path.Combine(_root, "logs", Stem);
        private string RotatedLog => Log + ".1";

        public LogsControllerRustFileOperationsTests.ControllerFixture NewStart(AppStart kind)
        {
            string cacheContent = Path.Combine(_root, "cache", "00");
            if (kind == AppStart.CacheIsEmpty)
            {
                Directory.Delete(Directory.CreateDirectory(cacheContent).FullName);
            }
            else
            {
                Directory.CreateDirectory(cacheContent);
            }
            var start = new LogsControllerRustFileOperationsTests.ControllerFixture(
                discoveryRoot: _root, searchFolders: kind != AppStart.SearchOff);
            start.RustHelper.CountHandler = (logs, _) =>
                Task.FromResult(LogRemovalBeforeTheStartPositionTests.CountLines(logs));
            return start;
        }

        public void WriteLines(int count)
        {
            string[] lines = [.. Enumerable.Range(_lastLine + 1, count).Select(number => $"new {number}")];
            _lastLine += count;
            _written.AddRange(lines);
            File.AppendAllLines(Log, lines);
        }

        public void Rotate() => File.Move(Log, RotatedLog);

        public void DeleteRotatedLog() => File.Delete(RotatedLog);

        /// <summary>Takes up to that many of the oldest new lines out of the log and the stored rows.</summary>
        public int RemoveLines(int most)
        {
            string[] lines = File.ReadAllLines(Log);
            string[] removed = [.. lines.Where(line => line != "old").Take(most)];
            File.WriteAllLines(Log, lines.Except(removed));
            _written.RemoveAll(removed.Contains);
            _stored.RemoveWhere(row => removed.Contains(row.Line));
            return removed.Length;
        }

        public void Import(LogsControllerRustFileOperationsTests.ControllerFixture start)
        {
            string name = NameOf(start);
            Dictionary<string, long> positions = start.State.GetLogSourcePositions(name);
            long startLine = positions.Count == 0
                ? start.State.GetLogPosition(name)
                : positions.GetValueOrDefault(Stem);
            string resumePath = RustLogProcessorService.ResumePath(start.PathResolver, name);
            ResumeRecord? record = File.Exists(resumePath)
                ? JsonSerializer.Deserialize<ResumeRecord>(File.ReadAllText(resumePath))
                : null;
            string[][] logs = [.. new[] { RotatedLog, Log }.Where(File.Exists).Select(File.ReadAllLines)];
            long deletedLines = record?.Position == startLine ? DeletedLines(record, logs) : 0;

            string[] lines = [.. logs.SelectMany(log => log)];
            foreach (string line in lines.Skip(checked((int)(startLine - deletedLines))).Where(line => line != "old"))
            {
                _stored.Add((name, line));
            }
            _skipped.UnionWith(_written.Except(_stored.Select(row => row.Line)));

            start.State.SetHasProcessedLogs(true);
            start.State.RecordLogIngestPass(
                name, new Dictionary<string, long> { [Stem] = lines.Length }, lines.Length, diagnostics: null);
            var end = new ResumeRecord(lines.Length, [.. logs.Select(log => new ReadLog(log[0], log.Length))]);
            File.WriteAllText(resumePath, JsonSerializer.Serialize(end));
        }

        public void AddProblems(string steps, List<string> skipped, List<string> twice)
        {
            if (_skipped.Count > 0)
            {
                skipped.Add($"{steps}: {string.Join(", ", _skipped)}");
            }
            string[] repeated =
            [
                .. _stored.GroupBy(row => row.Line).Where(rows => rows.Count() > 1).Select(rows => rows.Key)
            ];
            if (repeated.Length > 0)
            {
                twice.Add($"{steps}: {string.Join(", ", repeated)}");
            }
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);

        // With no saved log left, nothing proves where the last import stopped, and every saved line counts as gone.
        private static long DeletedLines(ResumeRecord record, string[][] logs)
        {
            int firstLeft = record.Logs.FindIndex(saved => logs.Any(log => log[0] == saved.FirstLine));
            return firstLeft < 0 ? record.Position : record.Logs.Take(firstLeft).Sum(saved => saved.Lines);
        }

        private sealed record ResumeRecord(long Position, List<ReadLog> Logs);

        private sealed record ReadLog(string FirstLine, long Lines);
    }
}
