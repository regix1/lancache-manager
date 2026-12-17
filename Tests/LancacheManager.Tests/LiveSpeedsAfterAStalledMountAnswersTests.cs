using LancacheManager.Core.Services;
using LancacheManager.Models;
using static LancacheManager.Tests.CacheScanGateHarness;
using static LancacheManager.Tests.SpeedTrackerBesideAStalledLogMountTests;

namespace LancacheManager.Tests;

/// <summary>
/// Once a stalled log folder answers again, the live speed tracker restarts with that datasource, and the downloads it
/// then reports on it must show at once, whichever restart brought the datasource back: a log step that stopped the
/// tracker after the folder answered, or the tracker's own check of the stalled folder.
/// </summary>
[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class LiveSpeedsAfterAStalledMountAnswersTests
{
    [Fact]
    public async Task ADatasourceThatAnswersAgainShowsItsLiveSpeedsAtOnceAsync()
    {
        // Run side by side on their own threads, so the minute-long wait for the tracker's own check overlaps the other.
        string?[] found = await Task.WhenAll(
            Task.Run(() => RestartWithBetaAsync(stepFirst: true)),
            Task.Run(() => RestartWithBetaAsync(stepFirst: false)));
        List<string> problems = found.OfType<string>().ToList();

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// Starts the tracker's own loop over alpha and beta while beta's log folder does not answer, so the first child's
    /// snapshots build the source map without beta. Beta's folder then answers, and the tracker restarts with beta
    /// either because a log step stopped it (<paramref name="stepFirst"/>) or because its own check of beta found it.
    /// The restarted child reports a download on beta. Null when that download is shown at once, else what went wrong.
    /// </summary>
    private static async Task<string?> RestartWithBetaAsync(bool stepFirst)
    {
        string variant = stepFirst
            ? "a log step stopped the tracker after beta answered"
            : "the tracker's own check found beta answering";
        string root = Path.Combine(Path.GetTempPath(), $"lm-speeds-after-stall-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "alpha-logs"));
        Directory.CreateDirectory(Path.Combine(root, "beta-logs"));
        DatasourceService datasources = DatasourceServiceWith(
            ("alpha", Path.Combine(root, "alpha-cache"), Path.Combine(root, "alpha-logs"), true, "monolithic"),
            ("beta", Path.Combine(root, "beta-cache"), Path.Combine(root, "beta-logs"), true, "monolithic"));
        string starts = Path.Combine(root, "starts.txt");
        string release = Path.Combine(root, "release");
        TaskCompletionSource<bool> betaMount = await StalledCacheMountReasonTests.StallAsync(datasources.GetDatasource("beta")!.LogPath);
        await using OperationRepairTests.RepairHarness harness = await OperationRepairTests.RepairHarness.CreateAsync(root, start: false);
        using var stop = new CancellationTokenSource();
        (RustSpeedTrackerService tracker, Task loop) = SpeedActivityTests.StartLoop(
            harness.Owner,
            ArgumentRecordingChild(root, starts, release),
            new CapturingLogger<RustSpeedTrackerService>(),
            stop.Token,
            prepared =>
            {
                SetField(prepared, "_datasourceService", datasources);
                SetField(prepared, "_capabilityService", new DatasourceCapabilityService(datasources));
            });
        try
        {
            // The first child reads alpha alone; its first snapshot builds the source map while beta does not answer.
            if (!SpinWait.SpinUntil(() => Starts(starts).Count >= 1, StartWindow)
                || !SpinWait.SpinUntil(() => tracker.ReadUnfilteredState().UnreportedSinceUtc is null, StartWindow))
            {
                return $"({variant}) no tracker child reported for alpha within {StartWindow.TotalSeconds:0} s of the start";
            }

            betaMount.TrySetResult(true);
            await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(root).WaitAsync(StartWindow);
            if (stepFirst)
            {
                // A removal takes the logs before the tracker's own check of beta is due, then gives them back.
                await using (await harness.Owner
                    .LockLogFilesAsync(null, OperationType.GameRemoval, LogFileLockKind.Rewrite, CancellationToken.None)
                    .WaitAsync(StartWindow))
                {
                }
            }

            if (!SpinWait.SpinUntil(() => Starts(starts).Count >= 2, stepFirst ? StartWindow : RejoinWindow))
            {
                return $"({variant}) the tracker did not restart after beta's log folder answered again";
            }

            string second = Starts(starts)[1];
            if (!second.Contains("--source beta ", StringComparison.Ordinal))
            {
                return $"({variant}) the tracker restarted with '{second}', without beta's log folder";
            }

            // The restarted child now reports a download on beta.
            File.WriteAllText(release, string.Empty);
            bool betaShown = SpinWait.SpinUntil(
                () => tracker.GetCurrentSnapshot().GameSpeeds
                    .SelectMany(shown => shown.Sources)
                    .Any(source => source.Datasources.Contains("beta")),
                RowWindow);
            return betaShown
                ? null
                : $"({variant}) the tracker restarted with beta reported a download on beta, but {RowWindow.TotalSeconds:0} s"
                    + " later the live speeds still did not show it, so beta's downloads stay hidden for up to a minute"
                    + " after its log folder answered again";
        }
        finally
        {
            betaMount.TrySetResult(true);
            await stop.CancelAsync();
            await Record.ExceptionAsync(() => loop.WaitAsync(StartWindow));
        }
    }
}
