using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A new install skips the log history from before its first start. When its log folder hung at that start, the
/// starting line is counted a minute later, and an action that takes lines out of the logs in that minute leaves the
/// install waiting for the count: no import reads a line from before the first start, whether the action comes before
/// the count or after it. The actions are the removal of one service from the logs and the delete of the current log.
/// </summary>
public sealed class LogRemovalBeforeTheStartPositionTests
{
    private const int OldLines = 4;

    private enum LogAction
    {
        ServiceRemoval,
        FileDelete
    }

    private enum ActionOrder
    {
        BeforeTheCount,
        AfterTheCount
    }

    [Fact]
    public async Task ALogActionInTheRetryMinuteImportsNoLineFromBeforeTheFirstStartAsync()
    {
        var wrong = new List<string>();
        foreach (LogAction action in Enum.GetValues<LogAction>())
        {
            foreach (ActionOrder order in Enum.GetValues<ActionOrder>())
            {
                using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
                fixture.State.SetSetupCompleted(true);
                string currentLog = Path.Combine(fixture.AlphaLogPath, "access.log");
                await File.WriteAllLinesAsync(
                    currentLog + ".1", Enumerable.Repeat("old", OldLines), CancellationToken.None);
                await File.WriteAllLinesAsync(currentLog, ["new"], CancellationToken.None);
                if (action == LogAction.ServiceRemoval)
                {
                    await File.WriteAllLinesAsync(
                        Path.Combine(fixture.AlphaLogPath, "steam-access.log"), ["new"], CancellationToken.None);
                }

                bool mountHangs = true;
                fixture.RustHelper.CountHandler = (logs, _) => mountHangs
                    ? throw new ServiceUnavailableException("stalled during count")
                    : Task.FromResult(CountLines(logs));
                fixture.RustHelper.DeleteHandler = (path, _) =>
                {
                    long bytes = new FileInfo(path).Length;
                    File.Delete(path);
                    return Task.FromResult(new LogFileDeletionResult(bytes));
                };

                var firstStart = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);
                await Record.ExceptionAsync(() => firstStart.RunStartupAsync().WaitAsync(TimeSpan.FromSeconds(30)));
                Assert.True(fixture.State.IsLogSeedPending("alpha"),
                    $"{action}, {order}: the first start is not waiting for its count, so this case proves nothing");
                mountHangs = false;

                if (order == ActionOrder.BeforeTheCount)
                {
                    await RunAsync(fixture, action);
                    await File.AppendAllLinesAsync(currentLog, ["new" + new string('x', 12_000)], CancellationToken.None);
                    await Record.ExceptionAsync(() => firstStart.RunAsync().WaitAsync(TimeSpan.FromSeconds(30)));
                }

                // An import writes this file before its child starts.
                string importStart = Path.Combine(fixture.OperationsPath, "rust_positions_alpha.json");
                if (!File.Exists(importStart))
                {
                    // A restart counts at once instead of after the rest of the minute.
                    var restarted = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);
                    await restarted.RunStartupAsync().WaitAsync(TimeSpan.FromSeconds(30));
                    if (order == ActionOrder.AfterTheCount)
                    {
                        await RunAsync(fixture, action);
                    }
                    await File.AppendAllLinesAsync(currentLog, ["new" + new string('x', 12_000)], CancellationToken.None);
                    await Record.ExceptionAsync(() => restarted.RunAsync().WaitAsync(TimeSpan.FromSeconds(30)));
                }

                Assert.True(File.Exists(importStart), $"{action}, {order}: no import began, so this case proves nothing");
                using JsonDocument import = JsonDocument.Parse(
                    await File.ReadAllTextAsync(importStart, CancellationToken.None));
                long startLine = import.RootElement.GetProperty("sources").TryGetProperty("access.log", out JsonElement line)
                    ? line.GetInt64()
                    : 0;
                if (startLine < OldLines)
                {
                    wrong.Add($"{action}, {order}: the import starts at line {startLine} of access.log and reads "
                        + $"{OldLines - startLine} of the {OldLines} lines from before the first start");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private static async Task RunAsync(LogsControllerRustFileOperationsTests.ControllerFixture fixture, LogAction action)
    {
        if (action == LogAction.FileDelete)
        {
            Assert.IsType<OkObjectResult>(await fixture.Controller.DeleteLogFileAsync("alpha"));
            return;
        }

        var removal = new RustLogRemovalService(
            NullLogger<RustLogRemovalService>.Instance,
            fixture.PathResolver,
            (ISignalRNotificationService)(object)fixture.Notifications,
            fixture.CacheManagement,
            new LogRemovalProgressTests.StepRustProcessHelper(fixture.PathResolver, fixture.Tracker, fixture.RepairOwner),
            new NginxLogRotationService(
                NullLogger<NginxLogRotationService>.Instance,
                new ConfigurationBuilder().Build(),
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                fixture.PathResolver),
            dbContextFactory: null!,
            fixture.Datasources,
            fixture.Tracker,
            fixture.State,
            fixture.RepairOwner,
            fixture.Checker);
        Guid operationId = (await removal.StartRemovalForDatasourceInBackgroundAsync("steam", "alpha"))!.Value;
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        while (removal.GetRemovalStatus().IsProcessing && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, CancellationToken.None);
        }

        Assert.False(File.Exists(Path.Combine(fixture.AlphaLogPath, "steam-access.log")));
        Assert.Equal(OperationStatus.Completed, fixture.Tracker.GetOperation(operationId)!.Status);
    }

    internal static LogLineCountResult CountLines(string logs)
    {
        var fileLines = new Dictionary<string, long>();
        var sourceLines = new Dictionary<string, long>();
        var newLines = new Dictionary<string, long>();
        foreach (string path in Directory.GetFiles(logs))
        {
            string name = Path.GetFileName(path);
            string stem = LogSourceLayout.LogicalStem(name)!;
            string[] lines = File.ReadAllLines(path);
            fileLines[name] = lines.Length;
            sourceLines[stem] = sourceLines.GetValueOrDefault(stem) + lines.Length;
            newLines[stem] = newLines.GetValueOrDefault(stem)
                + lines.Count(line => line.StartsWith("new", StringComparison.Ordinal));
        }

        return new LogLineCountResult(sourceLines.Values.Sum(), fileLines.Count, sourceLines)
        {
            FileLineCounts = fileLines,
            SourceLinesSince = newLines
        };
    }
}
