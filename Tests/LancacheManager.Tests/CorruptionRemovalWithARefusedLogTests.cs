using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// While the app may not read one log file, "Remove corrupted files" still cleans the other logs and the rows of the
/// files it deleted. It ends as completed with a warning that names each kept log, and owes no repair that would fail
/// on the same log again. The removal child is the one CorruptionRemovalContractTests commands over its pipe.
/// </summary>
public sealed class CorruptionRemovalWithARefusedLogTests
{
    private const CorruptionDetectionMethod Method = CorruptionDetectionMethod.RepeatedMiss;

    private const string LogsCleanedBesideTheRefusedOne =
        """{"status":"completed","percentComplete":100,"context":{"logLines":3,"downloads":4,"logEntries":5,"permissionErrors":1,"logLinesBySource":{"access.log":2},"logLinesBeforePositionBySource":{"access.log":2}}}""";

    /// <param name="redoneByTheRepair">
    /// The first datasource's child fails for another reason once, so its repair, as a Retry does, runs the step again.
    /// </param>
    [Theory]
    [InlineData("access.log", 1, false)]
    [InlineData("access.log", 1, true)]
    [InlineData("access.log.1", 1, false)]
    [InlineData("access.log.1", 1, true)]
    [InlineData("access.log.1", 2, false)]
    [InlineData("access.log.1", 2, true)]
    public async Task ACorruptionRemovalFinishesAndNamesTheLogItMayNotReadAsync(
        string refusedLog,
        int datasourceCount,
        bool redoneByTheRepair)
    {
        // The refused log links to a Linux kernel path.
        if (!OperatingSystem.IsLinux()) return;

        await using var fixture =
            new CorruptionRemovalContractTests.RemovalRun(Method, transport: true, datasourceCount: datasourceCount);
        fixture.Messages.Resume.TrySetResult();
        foreach (ResolvedDatasource datasource in fixture.Datasources)
        {
            string refused = Path.Combine(datasource.LogPath, refusedLog);
            File.Delete(refused);
            File.CreateSymbolicLink(refused, EvictedRemovalWithARefusedLogTests.WriteOnlySetting);
            Assert.Throws<UnauthorizedAccessException>(() => NginxWriterProbe.ReadIdentity(refused));
        }

        Task<bool> run = fixture.RunAsync();
        Guid removalId = Guid.Empty;
        for (int index = 0; index < datasourceCount; index++)
        {
            string name = fixture.Datasources[index].Name;
            await fixture.ExpectAsync(name, "remove");
            removalId = Assert.Single(fixture.Tracker.GetActiveOperations(OperationType.CorruptionRemoval)).Id;
            await fixture.Pipe!.SendAsync(CorruptionRemovalContractTests.Completion(Method, second: index == 1), 0);
            // A step that stops at the refused log starts no child, and the next child is another datasource's.
            Task<CorruptionRemovalEvidence> child = fixture.Pipe.ConnectAsync();
            await Task.WhenAny(run, child);
            Assert.True(
                child.IsCompletedSuccessfully && (await child).Datasource == name && fixture.Pipe.Command == "remove-logs",
                $"the corrupted files of '{name}' are deleted and their log lines and rows stay, because the app may not read "
                + $"{refusedLog}: {fixture.Tracker.GetOperation(removalId)?.Message}");
            if (redoneByTheRepair && index == 0)
            {
                await fixture.Pipe.SendAsync(
                    """{"status":"failed","stageKey":"failed","percentComplete":25,"filesProcessed":0,"totalFiles":1,"context":{"errorDetail":"disk unavailable"}}""",
                    7);
            }
            else
            {
                await fixture.Pipe.SendAsync(LogsCleanedBesideTheRefusedOne, 0);
            }
        }
        bool completed = await run.WaitAsync(TimeSpan.FromSeconds(10));
        // With one datasource, a removal that finished on none of them ends as failed.
        Assert.Equal(!redoneByTheRepair || datasourceCount > 1, completed);
        if (redoneByTheRepair)
        {
            await fixture.ExpectAsync(fixture.Datasources[0].Name, "remove-logs");
            await fixture.Pipe!.SendAsync(LogsCleanedBesideTheRefusedOne, 0);
        }

        OperationRepair repair = await fixture.WaitForCompletedRepairAsync(removalId);
        Assert.All(repair.Sources, source => Assert.True(source.LogPositionsKept));
        OperationRun row = Assert.Single(fixture.Tracker.GetRuns().Runs, item => item.OperationId == removalId);
        Assert.Equal(completed ? "completed" : "failed", row.Status);
        // A repair adds what it finds to its own record.
        IReadOnlyList<RunWarning> warnings = redoneByTheRepair ? repair.Warnings ?? [] : row.Warnings;
        List<string> named = warnings
            .SelectMany(warning => warning.Context.Values)
            .Select(value => value?.ToString() ?? string.Empty)
            .Where(value => value.Contains(refusedLog, StringComparison.Ordinal))
            .ToList();
        string shown = string.Join(" | ", warnings.Select(warning =>
            $"{warning.StageKey}: {string.Join(", ", warning.Context.Values)}"));
        Assert.True(named.Count == 1, $"the card does not name the kept log {refusedLog} once: {shown}");
        Assert.All(fixture.Datasources, datasource => Assert.Contains($"{datasource.Name} ({refusedLog})", named[0]));
    }
}
