using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The live log monitor lists each datasource's log files at its start and on every run of its schedule. On a
/// stalled log mount each run must end, so the monitor does not show running for as long as the mount stays
/// stalled. Each start reads the lines written while the app was stopped.
/// </summary>
public sealed class StalledLogMountLiveMonitorTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    private static readonly (string What, Func<MonitorRuns, Task> Run)[] Runs =
    [
        ("the monitor's start", monitor => monitor.RunStartupAsync()),
        ("a run of the monitor's schedule", monitor => monitor.RunAsync())
    ];

    [Fact]
    public async Task EveryMonitorRunOnAStalledLogMountEndsAsync()
    {
        var problems = new List<string>();
        foreach (var (what, send) in Runs)
        {
            using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
            fixture.State.SetSetupCompleted(true);
            var monitor = new MonitorRuns(fixture);
            using var mountAnswers = new ManualResetEventSlim();
            var stalledListing = StalledLogMountRouteTests.HoldRefreshLock(
                fixture.Datasources.GetDatasource("alpha")!,
                mountAnswers);
            var run = Task.Run(() => send(monitor));
            try
            {
                if (await Task.WhenAny(run, Task.Delay(AnswerWindow)) != run)
                {
                    problems.Add($"{what} was still waiting on the stalled log mount 15 s after it began, so the monitor"
                        + " shows running for as long as the mount stays stalled");
                }
            }
            finally
            {
                mountAnswers.Set();
                stalledListing.Join();
                await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30)));
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    // 6 lines are in the log at the start. A datasource with a saved position gets one pass from there, also when
    // nothing is new; a first start begins at the end of the log and reads none of them.
    [LinuxTheory]
    [InlineData(4L)]
    [InlineData(6L)]
    [InlineData(null)]
    public async Task AStartReadsOnceFromTheSavedPositionAsync(long? savedPosition)
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"), string.Concat(Enumerable.Repeat("x\n", 6)), CancellationToken.None);
        if (savedPosition is { } position)
        {
            fixture.State.SetHasProcessedLogs(true);
            fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = position });
        }
        fixture.RustHelper.CountHandler =
            (logs, _) => Task.FromResult(LogRemovalBeforeTheStartPositionTests.CountLines(logs));
        // The import program: it notes the position it starts from and ends at the last line.
        string passes = Path.Combine(fixture.OperationsPath, "passes.txt");
        string program = fixture.PathResolver.GetRustLogProcessorPath();
        Directory.CreateDirectory(Path.GetDirectoryName(program)!);
        ExecutableFile.Write(
            program,
            "#!/bin/sh\n"
            + $"cat \"$5\" >> '{passes}'; echo >> '{passes}'\n"
            + "printf '{\"schema_version\":1,\"terminal_status\":\"completed\",\"is_processing\":false,\"percent_complete\":100,"
            + "\"status\":\"completed\",\"lines_parsed\":0,\"entries_saved\":0,\"total_lines\":6,"
            + "\"source_positions\":{\"access.log\":6}}\\n' > \"$2\"\n");
        // The fixture leaves out what a pass needs once its program has ended.
        CacheScanGateHarness.SetField(fixture.RustHelper, "_operationTracker", fixture.Tracker);
        CacheScanGateHarness.SetField(fixture.Processor, "_notifications", fixture.Notifications);
        var monitor = new MonitorRuns(fixture);

        // The runs take no token; WaitAsync bounds the test's wait.
        await monitor.RunStartupAsync().WaitAsync(AnswerWindow);
        for (int tick = 0; tick < 3; tick++)
        {
            await monitor.RunAsync().WaitAsync(AnswerWindow);
        }

        long[] starts = File.Exists(passes)
            ? (await File.ReadAllLinesAsync(passes, CancellationToken.None))
                .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("sources").GetProperty("access.log").GetInt64())
                .ToArray()
            : [];
        Assert.Equal(savedPosition is { } start ? [start] : [], starts);
        Assert.Equal(6, fixture.State.GetLogSourcePositions("alpha")["access.log"]);
    }

    /// <summary>Runs the monitor's start and one tick of its schedule, the way the host does.</summary>
    internal sealed class MonitorRuns(
        LogsControllerRustFileOperationsTests.ControllerFixture fixture,
        StateService state,
        ILogger<LiveLogMonitorService> logger)
        : LiveLogMonitorService(
            logger,
            new ConfigurationBuilder().Build(),
            fixture.Processor,
            state,
            fixture.Datasources,
            fixture.Checker,
            fixture.RustHelper,
            fixture.RepairOwner,
            (ISignalRNotificationService)(object)fixture.Notifications)
    {
        public MonitorRuns(LogsControllerRustFileOperationsTests.ControllerFixture fixture)
            : this(fixture, fixture.State, NullLogger<LiveLogMonitorService>.Instance)
        {
        }
        public Task RunAsync() => ExecuteWorkAsync(CancellationToken.None);

        public Task RunStartupAsync() => OnStartupAsync(CancellationToken.None);
    }
}
