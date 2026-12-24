using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// GET /api/depots/rebuild/progress answers the phase of the depot run beside its busy flag. Once a GitHub
/// import, a local-file import or an apply to downloads has ended, no step runs, so the answer names no
/// running step, however the run ended.
/// </summary>
// The fixture holds the image fetch's process-wide execution lock for each test's lifetime.
[Collection(nameof(GameImageExecutionLockCollection))]
public sealed class EndedDepotRunPhaseTests
{
    private const string GitHubImport = "GitHub import";
    private const string LocalImport = "local-file import";
    private const string Apply = "apply to downloads";

    [Theory]
    [InlineData(GitHubImport, DepotScanPhase.Completed)]
    [InlineData(GitHubImport, DepotScanPhase.Canceled)]
    [InlineData(GitHubImport, DepotScanPhase.Failed)]
    [InlineData(LocalImport, DepotScanPhase.Completed)]
    [InlineData(LocalImport, DepotScanPhase.Canceled)]
    [InlineData(LocalImport, DepotScanPhase.Failed)]
    [InlineData(Apply, DepotScanPhase.Completed)]
    [InlineData(Apply, DepotScanPhase.Canceled)]
    [InlineData(Apply, DepotScanPhase.Failed)]
    public async Task AnEndedDepotRunLeavesNoRunningPhaseInTheProgressAnswerAsync(string kind, DepotScanPhase ending)
    {
        await using DepotImportTests.Fixture fixture = await DepotImportTests.Fixture.CreateAsync();
        await fixture.SeedAsync();
        fixture.Events.BeforeSend = (name, content) =>
        {
            if (name != "DepotMappingStarted") return;
            if (ending == DepotScanPhase.Canceled)
                _ = fixture.Service.CancelRebuildAsync();
            if (ending == DepotScanPhase.Failed)
                fixture.Recorder.OnExecuting = _ => throw new InvalidOperationException("The database dropped the connection");
        };

        Task run = kind switch
        {
            GitHubImport => fixture.Service.ImportFromGitHubAsync(),
            LocalImport => fixture.Service.ImportFromLocalFileAsync(
                new RunNotice(NotificationMode.Manual, RunTrigger.Manual), new TaskCompletionSource<Guid?>(), CancellationToken.None),
            _ => fixture.Service.ManuallyApplyDepotMappingsAsync()
        };
        // A canceled or failed run can also throw; the ending it recorded is checked below.
        await Task.WhenAny(run).WaitAsync(TimeSpan.FromSeconds(30));

        string recorded = Assert.Single(fixture.Tracker.GetRuns().Runs, row => row.OperationType == "depotMapping").Status;
        Assert.True(string.Equals(recorded, ending.ToString(), StringComparison.OrdinalIgnoreCase),
            $"The {kind} was meant to end {ending} but ended {recorded}, so the test proves nothing");
        SteamPicsProgress progress = fixture.Service.GetProgress();
        Assert.False(progress.IsProcessing, $"The {kind} ended, but the progress answer still reads as processing");
        Assert.True(progress.Status == DepotScanPhase.Idle || progress.Status == ending,
            $"The {kind} ended {ending} and nothing runs, but the progress answer still names the phase {progress.Status}");
    }
}
