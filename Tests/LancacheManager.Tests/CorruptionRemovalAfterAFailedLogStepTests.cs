using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A service's corrupted files can sit on two datasources. When the first one's files are removed and its log step
/// then fails, because the app may not read one of its log files, the removal goes on to the second datasource and
/// ends as completed with a warning that names the first. The removal child is the one CorruptionRemovalContractTests
/// commands over its pipe, so the refused log file is its answer and not a file mode.
/// </summary>
public sealed class CorruptionRemovalAfterAFailedLogStepTests
{
    [Fact]
    public async Task ARefusedLogFileOnTheFirstDatasourceLeavesNoCorruptedFilesOnTheSecondAsync()
    {
        const CorruptionDetectionMethod method = CorruptionDetectionMethod.RepeatedMiss;
        await using var fixture = new CorruptionRemovalContractTests.RemovalRun(method, transport: true, datasourceCount: 2);
        Task<bool> run = fixture.RunAsync();
        CorruptionRemovalEvidence started = await fixture.Pipe!.ConnectAsync();
        Assert.Equal("default", started.Datasource);
        Guid operationId = Assert.Single(fixture.Tracker.GetActiveOperations(OperationType.CorruptionRemoval)).Id;
        await fixture.Pipe.SendAsync(CorruptionRemovalContractTests.Completion(method, second: false), 0);
        await fixture.Pipe.ConnectAsync();
        Assert.Equal("remove-logs", fixture.Pipe.Command);
        await fixture.Pipe.SendAsync(
            """{"status":"failed","stageKey":"failed","percentComplete":25,"filesProcessed":0,"totalFiles":1,"context":{"errorDetail":"Permission denied (os error 13)"}}""",
            7);

        // The next child is the second datasource's removal, or the repair of a run that ended here.
        CorruptionRemovalEvidence next = await fixture.Pipe.ConnectAsync();
        Assert.True(next.Datasource == "secondary" && fixture.Pipe.Command == "remove",
            "one log file the app may not read on the first datasource ended the removal, so the corrupted files on the "
            + $"second datasource stay: the next step was {fixture.Pipe.Command} on {next.Datasource}, and the run is "
            + fixture.Tracker.GetOperation(operationId)?.Status);
        await CorruptionRemovalContractTests.CompleteDatasourceAsync(fixture.Pipe, method, second: true);

        Assert.True(await run.WaitAsync(TimeSpan.FromSeconds(10)), "the removal cleaned the second datasource and ended as failed");
        OperationRun row = Assert.Single(fixture.Tracker.GetRuns().Runs, item => item.OperationId == operationId);
        Assert.Equal("completed", row.Status);
        RunWarning warning = Assert.Single(row.Warnings);
        Assert.Equal("common.notifications.warnings.datasourcesFailed", warning.StageKey);
        Assert.Equal("default", warning.Context["datasources"]);

        // The repair finishes the first datasource's log step.
        CorruptionRemovalEvidence redone = await fixture.Pipe.ConnectAsync();
        Assert.Equal("default", redone.Datasource);
        Assert.Equal("remove-logs", fixture.Pipe.Command);
        await fixture.Pipe.SendAsync(CorruptionRemovalContractTests.LogCompletion(second: false), 0);
        OperationRepair repair = await fixture.WaitForCompletedRepairAsync(operationId);
        Assert.Equal(OperationStatus.Completed, repair.Outcome);
        fixture.Messages.Resume.TrySetResult();
    }
}
