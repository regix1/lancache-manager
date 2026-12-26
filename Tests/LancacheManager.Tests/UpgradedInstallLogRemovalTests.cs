using System.Globalization;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An install upgraded from 1.10.7 while a datasource still waited for its first line count: that version stored the
/// waiting name and no start time. A removal that rewrites the log is interrupted before the count succeeds, and is
/// finished later. Downloads logged since the last import, up to the end of the finished removal, reach the history
/// with the next import, and no line from before the upgrade does.
/// </summary>
public sealed class UpgradedInstallLogRemovalTests
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(30);

    private static readonly string[] _linesFromBeforeTheUpgrade =
    [
        "2025-03-04T05:06:07.0000000Z old target 1",
        "2025-03-04T05:06:08.0000000Z old target 2",
        "2025-03-04T05:06:09.0000000Z old kept"
    ];

    private static readonly string[] _downloadsSinceTheLastImport =
        ["new before the rewrite", "new after the rewrite", "new after the removal"];

    [Theory]
    [InlineData(OperationType.GameRemoval, false)]
    [InlineData(OperationType.LogRemoval, false)]
    [InlineData(OperationType.CorruptionRemoval, false)]
    [InlineData(OperationType.GameRemoval, true)]
    [InlineData(OperationType.LogRemoval, true)]
    [InlineData(OperationType.CorruptionRemoval, true)]
    public async Task EveryDownloadLoggedWhileAnInterruptedRemovalIsFinishedIsImportedAsync(
        OperationType type, bool otherDatasourceProcessed)
    {
        var wrong = new List<string>();
        foreach (bool appRestarts in new[] { true, false })
        {
            foreach (bool countedBeforeTheRepair in new[] { true, false })
            {
                foreach (bool firstSaveRefused in new[] { false, true })
                {
                    string[] problems = await InterruptAndFinishAsync(
                        type, otherDatasourceProcessed, appRestarts, countedBeforeTheRepair, firstSaveRefused);
                    wrong.AddRange(problems.Select(problem =>
                        $"({(appRestarts ? "the app restarted" : "the log step failed")}, "
                        + $"counted {(countedBeforeTheRepair ? "before" : "after")} the repair, "
                        + $"first save refused: {firstSaveRefused}) {problem}"));
                }
            }
        }

        Assert.True(
            wrong.Count == 0,
            $"{type}, other datasource processed: {otherDatasourceProcessed}: {string.Join("; ", wrong)}");
    }

    private static async Task<string[]> InterruptAndFinishAsync(
        OperationType type,
        bool otherDatasourceProcessed,
        bool appRestarts,
        bool countedBeforeTheRepair,
        bool firstSaveRefused)
    {
        using var logs = new LogsControllerRustFileOperationsTests.ControllerFixture();
        // The removals and the live monitor work on the same log folder.
        string root = Path.GetDirectoryName(logs.AlphaLogPath)!;
        await File.WriteAllLinesAsync(
            Path.Combine(logs.AlphaLogPath, "access.log"), _linesFromBeforeTheUpgrade, CancellationToken.None);
        await WriteStateOfTheOldVersionAsync(root, otherDatasourceProcessed);
        bool countAnswers = false;
        logs.RustHelper.CountHandler = (folder, _) => countAnswers
            ? Task.FromResult(CountLines(folder, logs.RustHelper.CountSinceUtc[^1]))
            : throw new IOException("The log could not be read");

        // The first start after the upgrade: the count fails, and a removal is interrupted inside its log step.
        OperationRepairTests.DispatchHarness harness = await LogRewriteStoppedTwiceTests.NextStartAsync(
            type, "alpha", root, [], held: false);
        try
        {
            Assert.True(harness.State.IsLogStartUnset("alpha"));
            Assert.Null(harness.State.GetSeedPendingSinceUtc());
            await harness.Owner.StartAsync(CancellationToken.None);
            StalledLogMountLiveMonitorTests.MonitorRuns monitor = NewMonitor(logs, harness);
            harness.State.FailStateWrites = firstSaveRefused;
            await monitor.RunStartupAsync().WaitAsync(_limit);
            harness.State.FailStateWrites = false;
            await monitor.RunAsync().WaitAsync(_limit);
            Assert.True(harness.State.IsLogStartUnset("alpha"), "the count did not fail, so this case proves nothing");
            Guid removalId = await LogRewriteStoppedTwiceTests.BeginLogStepAsync(harness, type, "alpha");

            countAnswers = countedBeforeTheRepair;
            if (appRestarts)
            {
                await harness.DisposeAsync();
                harness = await LogRewriteStoppedTwiceTests.NextStartAsync(type, "alpha", root, [], held: false);
                monitor = NewMonitor(logs, harness);
                await monitor.RunStartupAsync().WaitAsync(_limit);
            }
            else
            {
                await DatasourceFoundAtALaterStartTests.CountAgainAsync(monitor);
            }

            var imported = new HashSet<string>();
            if (countedBeforeTheRepair)
            {
                await LogDownloadAsync(harness, "new read by the last import");
                Assert.True(LogRewriteStoppedTwiceTests.Import(harness, "alpha", imported), "the count set no start position");
            }
            countAnswers = true;
            // A game removal reads the log before it rewrites it. A log without a start position is counted first.
            harness.Importer.OnRead = async _ =>
            {
                bool read = LogRewriteStoppedTwiceTests.Import(harness, "alpha", imported);
                if (!read)
                {
                    await DatasourceFoundAtALaterStartTests.CountAgainAsync(monitor);
                }
                return read;
            };

            // The finished removal takes the log and then waits for the speed tracker, before it changes anything.
            Assert.True(harness.Owner.TryBeginSpeedTrackerRun());
            await (appRestarts
                ? harness.Owner.StartAsync(CancellationToken.None)
                : harness.Owner.FinishRepairAsync(removalId, success: false, canceled: false, error: "The log step failed"));
            await harness.Owner.WaitForLogStepAsync(active: true, CancellationToken.None).WaitAsync(_limit);
            await LogDownloadAsync(harness, _downloadsSinceTheLastImport[0]);
            LogRewriteStoppedTwiceTests.RemoveTargetLines(harness);
            await LogDownloadAsync(harness, _downloadsSinceTheLastImport[1]);
            harness.Owner.EndSpeedTrackerRun();
            await harness.WaitForCompletedAsync(removalId);

            if (harness.State.IsLogStartUnset("alpha"))
            {
                await DatasourceFoundAtALaterStartTests.CountAgainAsync(monitor);
            }
            await LogDownloadAsync(harness, _downloadsSinceTheLastImport[2]);
            imported.UnionWith(await LogRewriteStoppedTwiceTests.RunLivePassAsync(harness, "alpha"));
            return [.. WrongImports(imported)];
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    private static IEnumerable<string> WrongImports(HashSet<string> imported)
    {
        string[] missing =
            [.. _downloadsSinceTheLastImport.Where(download => !imported.Any(line => line.EndsWith(download, StringComparison.Ordinal)))];
        if (missing.Length > 0)
        {
            yield return $"never imported: {string.Join(", ", missing)}";
        }
        string[] tooOld = [.. _linesFromBeforeTheUpgrade.Intersect(imported)];
        if (tooOld.Length > 0)
        {
            yield return $"imported from before the upgrade: {string.Join(", ", tooOld)}";
        }
    }

    /// <summary>
    /// The state.json 1.10.7 leaves when it stops during the first count of "alpha". With two datasources, the other
    /// one can have its position and downloads by then.
    /// </summary>
    private static async Task WriteStateOfTheOldVersionAsync(string root, bool otherDatasourceProcessed)
    {
        string folder = OperationRepairTests.StateParts(Path.Combine(root, "state")).Resolver.GetStateDirectory();
        Directory.CreateDirectory(folder);
        string positions = otherDatasourceProcessed ? "\"beta\": 12" : "";
        string sourcePositions = otherDatasourceProcessed ? "\"beta\": { \"access.log\": 12 }" : "";
        await File.WriteAllTextAsync(
            Path.Combine(folder, "state.json"),
            $$"""
            {
              "LogProcessing": {
                "Position": 0,
                "DatasourcePositions": { {{positions}} },
                "DatasourceTotalLines": { {{positions}} },
                "DatasourceSourcePositions": { {{sourcePositions}} },
                "SeedPendingDatasources": [ "alpha" ],
                "DatasourceDiagnostics": {},
                "LastUpdated": "2025-03-04T05:06:10Z"
              },
              "SetupCompleted": true,
              "HasProcessedLogs": {{(otherDatasourceProcessed ? "true" : "false")}}
            }
            """,
            CancellationToken.None);
    }

    private static StalledLogMountLiveMonitorTests.MonitorRuns NewMonitor(
        LogsControllerRustFileOperationsTests.ControllerFixture logs, OperationRepairTests.DispatchHarness harness) =>
        new(logs, harness.State, NullLogger<LiveLogMonitorService>.Instance);

    private static Task LogDownloadAsync(OperationRepairTests.DispatchHarness harness, string download) =>
        File.AppendAllLinesAsync(
            LogRewriteStoppedTwiceTests.AccessLog(harness),
            [$"{DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)} {download}"],
            CancellationToken.None);

    /// <summary>What the count child answers: every line, and the lines written at or after the asked time.</summary>
    private static LogLineCountResult CountLines(string folder, DateTime? sinceUtc)
    {
        string[] lines = File.ReadAllLines(Path.Combine(folder, "access.log"));
        int linesSince = lines.Count(line =>
            DateTime.Parse(line.Split(' ')[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) >= sinceUtc);
        return new LogLineCountResult(lines.Length, 1, new Dictionary<string, long> { ["access.log"] = lines.Length })
        {
            SourceLinesSince = new Dictionary<string, long> { ["access.log"] = linesSince }
        };
    }
}
