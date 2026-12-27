using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A corruption removal's log step writes removed-line counts into its progress file before exiting
/// non-zero when an earlier log was already rewritten. The host must apply those counts so the
/// saved position matches resume.json and the retry writes its stem positions from the lowered numbers.
/// </summary>
public sealed class CorruptionLogStepFailedReportTests
{
    private const CorruptionDetectionMethod Method = CorruptionDetectionMethod.RepeatedMiss;

    private const string FailedPartialCheckpoint =
        """{"status":"failed","stageKey":"signalr.corruptionRemove.logsPartial","percentComplete":80,"filesProcessed":0,"totalFiles":0,"context":{"service":"steam","logLines":7,"logLinesBySource":{"access.log":7},"logLinesBeforePositionBySource":{"access.log":5},"permissionErrors":0,"otherErrors":1}}""";

    private const string RetryNoLinesRemovedCheckpoint =
        """{"status":"completed","stageKey":"signalr.gameRemove.finalizing","percentComplete":100,"filesProcessed":1,"totalFiles":1,"context":{"service":"steam","logLines":0,"logLinesBySource":{},"logLinesBeforePositionBySource":{},"downloads":0,"logEntries":0}}""";

    [Fact]
    public async Task FailedLogStepLowersSavedPositionsFromPartialReportAsync()
    {
        await using var fixture = new CorruptionRemovalContractTests.RemovalRun(Method, transport: true);
        fixture.Messages.Resume.TrySetResult();
        fixture.State.SetLogSourcePositions("default", new Dictionary<string, long> { ["access.log"] = 20 });
        fixture.State.SetLogTotalLines("default", 25);

        Task<bool> run = fixture.RunAsync();
        await fixture.ExpectAsync("default", "remove");
        Guid removalId = Assert.Single(fixture.Tracker.GetActiveOperations(OperationType.CorruptionRemoval)).Id;
        await fixture.Pipe!.SendAsync(CorruptionRemovalContractTests.Completion(Method, second: false), 0);
        await fixture.ExpectAsync("default", "remove-logs");
        await fixture.Pipe.SendAsync(FailedPartialCheckpoint, 1);

        bool completed = await run.WaitAsync(TimeSpan.FromSeconds(10));

        // The repair immediately starts the retry after the failed run finishes; snapshot the stored
        // counts before letting the retry finish so nothing can mask a missing adjustment.
        await fixture.ExpectAsync("default", "remove-logs");
        long stemAfterFailure = fixture.State.GetLogSourcePositions("default")["access.log"];
        long aggregateAfterFailure = fixture.State.GetLogPosition("default");
        long totalAfterFailure = fixture.State.GetLogTotalLines("default");

        await fixture.Pipe.SendAsync(RetryNoLinesRemovedCheckpoint, 0);
        OperationRepair repair = await fixture.WaitForCompletedRepairAsync(removalId);
        OperationRun row = Assert.Single(fixture.Tracker.GetRuns().Runs, item => item.OperationId == removalId);

        Assert.False(completed);
        Assert.Equal("failed", row.Status);
        Assert.Equal(15, stemAfterFailure);
        Assert.Equal(15, aggregateAfterFailure);
        Assert.Equal(18, totalAfterFailure);
        Assert.True(Assert.Single(repair.Sources).LogPositionsKept);
        Assert.Equal(15, fixture.State.GetLogSourcePositions("default")["access.log"]);
        Assert.Equal(15, fixture.State.GetLogPosition("default"));
        Assert.Equal(18, fixture.State.GetLogTotalLines("default"));
    }
}
