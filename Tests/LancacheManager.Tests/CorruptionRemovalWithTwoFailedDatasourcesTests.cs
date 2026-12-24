using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// What a corrupted-files removal over two datasources says and repairs when more than one part of it goes wrong. The
/// removal child is the one CorruptionRemovalContractTests commands over its pipe.
/// </summary>
public sealed class CorruptionRemovalWithTwoFailedDatasourcesTests
{
    private const CorruptionDetectionMethod Method = CorruptionDetectionMethod.RepeatedMiss;

    private const string RefusedLog =
        """{"status":"failed","stageKey":"failed","percentComplete":25,"filesProcessed":0,"totalFiles":1,"context":{"errorDetail":"Permission denied (os error 13)"}}""";

    [Fact]
    public async Task ARepairWhoseFirstLogIsRefusedAgainFinishesTheSecondAsync()
    {
        await using var fixture = new CorruptionRemovalContractTests.RemovalRun(Method, transport: true, datasourceCount: 2);
        fixture.Messages.Resume.TrySetResult();
        Task<bool> run = fixture.RunAsync();
        await ExpectAsync(fixture, "default", "remove");
        Guid removalId = Assert.Single(fixture.Tracker.GetActiveOperations(OperationType.CorruptionRemoval)).Id;
        await fixture.Pipe!.SendAsync(CorruptionRemovalContractTests.Completion(Method, second: false), 0);
        await ExpectAsync(fixture, "default", "remove-logs");
        await fixture.Pipe.SendAsync(RefusedLog, 7);
        await ExpectAsync(fixture, "secondary", "remove");
        await fixture.Pipe.SendAsync(CorruptionRemovalContractTests.Completion(Method, second: true), 0);
        await ExpectAsync(fixture, "secondary", "remove-logs");
        await fixture.Pipe.SendAsync(RefusedLog, 7);
        Assert.False(await run.WaitAsync(TimeSpan.FromSeconds(10)), "a removal that finished on no datasource ended as completed");

        await ExpectAsync(fixture, "default", "remove-logs");
        await fixture.Pipe.SendAsync(RefusedLog, 7);
        await ExpectAsync(fixture, "secondary", "remove-logs");
        await fixture.Pipe.SendAsync(CorruptionRemovalContractTests.LogCompletion(second: true), 0);

        // A repair that failed waits a minute before its next pass, so the state after the first pass stands still.
        await OperationRepairTests.WaitForAsync(() => PendingRepair(fixture, removalId).RetryAtUtc is not null);
        OperationRepair repair = PendingRepair(fixture, removalId);
        Assert.False(repair.Sources.Single(source => source.Datasource == "default").LogPositionsKept);
        Assert.True(repair.Sources.Single(source => source.Datasource == "secondary").LogPositionsKept);
        Assert.True(File.Exists(EvidencePath(fixture, removalId, "default")), "the evidence the first log step still needs is gone");
        Assert.False(File.Exists(EvidencePath(fixture, removalId, "secondary")));
        Assert.Empty(await fixture.Detection.GetDetailsAsync(fixture.ScanId, "steam"));

        Task redo = fixture.Detection.ResumeRepairAsync(repair, CancellationToken.None);
        await ExpectAsync(fixture, "default", "remove-logs");
        await fixture.Pipe.SendAsync(CorruptionRemovalContractTests.LogCompletion(second: false), 0);
        await redo.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(PendingRepair(fixture, removalId).Sources.All(source => source.LogPositionsKept));
        Assert.False(File.Exists(EvidencePath(fixture, removalId, "default")));
    }

    [Fact]
    public async Task ARemovalThatFinishesNowhereEndsWithItsFirstErrorAsync()
    {
        await using var fixture = new CorruptionRemovalContractTests.RemovalRun(Method, transport: true, datasourceCount: 2);
        fixture.Messages.Resume.TrySetResult();
        Task<bool> run = fixture.RunAsync();
        await ExpectAsync(fixture, "default", "remove");
        await fixture.Pipe!.SendAsync(CorruptionRemovalContractTests.Completion(Method, second: false), 0);
        await ExpectAsync(fixture, "default", "remove-logs");
        await fixture.Pipe.SendAsync(RefusedLog, 7);
        // The second datasource's child ends without saying what it removed, which is an error of its own.
        await ExpectAsync(fixture, "secondary", "remove");
        await fixture.Pipe.SendAsync("""{"status":"running","stageKey":"running","percentComplete":25,"filesProcessed":0,"totalFiles":1}""", 0);

        Assert.False(await run.WaitAsync(TimeSpan.FromSeconds(10)));
        SignalRNotifications.CorruptionRemovalComplete ended = Assert.Single(fixture.Messages.Completions);
        Assert.Equal("signalr.corruptionRemove.error.fatal", ended.StageKey);
        string shown = Assert.IsType<string>(ended.Context!["errorDetail"]);
        Assert.True(shown.Contains("Commanded corruption process failure", StringComparison.Ordinal),
            "the card names a later datasource's error instead of the first one: " + shown);

        await ExpectAsync(fixture, "default", "remove-logs");
        await fixture.Pipe.SendAsync(CorruptionRemovalContractTests.LogCompletion(second: false), 0);
        await fixture.WaitForCompletedRepairAsync(ended.OperationId!.Value);
    }

    [Fact]
    public async Task ARemovalCanceledAfterItsFirstDatasourceFailedNamesThatDatasourceAsync()
    {
        await using var fixture = new CorruptionRemovalContractTests.RemovalRun(Method, transport: true, datasourceCount: 2);
        fixture.Messages.Resume.TrySetResult();
        Task<bool> run = fixture.RunAsync();
        await ExpectAsync(fixture, "default", "remove");
        Guid removalId = Assert.Single(fixture.Tracker.GetActiveOperations(OperationType.CorruptionRemoval)).Id;
        await fixture.Pipe!.SendAsync(CorruptionRemovalContractTests.Completion(Method, second: false), 0);
        await ExpectAsync(fixture, "default", "remove-logs");
        await fixture.Pipe.SendAsync(RefusedLog, 7);
        await ExpectAsync(fixture, "secondary", "remove");
        fixture.Tracker.CancelOperation(removalId);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(Assert.Single(fixture.Messages.Completions).Canceled);
        OperationRun row = Assert.Single(fixture.Tracker.GetRuns().Runs, item => item.OperationId == removalId);
        RunWarning warning = Assert.Single(row.Warnings);
        Assert.Equal("common.notifications.warnings.datasourcesFailed", warning.StageKey);
        Assert.Equal("default", warning.Context["datasources"]);

        // The log step that started is still finished after the cancel.
        await ExpectAsync(fixture, "default", "remove-logs");
        await fixture.Pipe.SendAsync(CorruptionRemovalContractTests.LogCompletion(second: false), 0);
        await fixture.WaitForCompletedRepairAsync(removalId);
    }

    /// <summary>Waits for the next removal child and checks which step of which datasource it runs.</summary>
    private static async Task ExpectAsync(
        CorruptionRemovalContractTests.RemovalRun fixture, string datasource, string command)
    {
        CorruptionRemovalEvidence evidence = await fixture.Pipe!.ConnectAsync();
        Assert.Equal((datasource, command), (evidence.Datasource, fixture.Pipe.Command));
    }

    private static OperationRepair PendingRepair(CorruptionRemovalContractTests.RemovalRun fixture, Guid removalId) =>
        fixture.States.GetPendingRepairs().Single(repair => repair.Id == removalId);

    private static string EvidencePath(
        CorruptionRemovalContractTests.RemovalRun fixture, Guid removalId, string datasource) =>
        CorruptionDetectionService.EvidenceFilePath(fixture.OperationsDirectory, removalId, datasource);
}
