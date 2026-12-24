using LancacheManager.Core.Services;
using LancacheManager.Models;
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

    [Fact]
    public async Task AnUntrackableDatasourceThatBecomesTrackableJoinsWithinOneIntervalAsync()
    {
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow.AddSeconds(-40));
        await using SpeedActivityTests.TrackerScene scene = await SpeedActivityTests.TrackerScene.OpenAsync(
            "lm-speeds-untrackable-join-",
            [("alpha", "monolithic"), ("beta", "auto")],
            clock);
        string starts = scene.Starts;
        string betaLogs = scene.Datasources.GetDatasource("beta")!.LogPath;

        Assert.True(SpinWait.SpinUntil(() => Starts(starts).Count >= 1, StartWindow), "first child did not start");
        string first = Starts(starts)[0];
        Assert.Contains("--source alpha ", first, StringComparison.Ordinal);
        Assert.DoesNotContain("--source beta ", first, StringComparison.Ordinal);
        await clock.WaitForActiveTimersAsync(1);

        await File.WriteAllTextAsync(Path.Combine(betaLogs, "access.log"), string.Empty);
        clock.Advance(TimeSpan.FromSeconds(60));

        Assert.True(
            SpinWait.SpinUntil(() => Starts(starts).Count >= 2, StartWindow),
            "tracker did not restart with beta after beta became trackable");
        string second = Starts(starts)[1];
        Assert.Contains("--source alpha ", second, StringComparison.Ordinal);
        Assert.Contains("--source beta ", second, StringComparison.Ordinal);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task ADatasourceThatStaysUntrackableDoesNotRestartAndLogsOnceAsync()
    {
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow.AddSeconds(-40));
        await using SpeedActivityTests.TrackerScene scene = await SpeedActivityTests.TrackerScene.OpenAsync(
            "lm-speeds-untrackable-log-",
            [("alpha", "monolithic"), ("beta", "auto")],
            clock);
        string starts = scene.Starts;

        Assert.True(SpinWait.SpinUntil(() => Starts(starts).Count >= 1, StartWindow), "first child did not start");
        await clock.WaitForActiveTimersAsync(1);

        for (int ask = 0; ask < 3; ask++)
        {
            clock.Advance(TimeSpan.FromSeconds(60));
            await clock.WaitForActiveTimersAsync(1);
        }

        Assert.Single(Starts(starts));
        int betaLines = scene.Logger.Entries.Count(entry =>
            entry.Message.Contains("Skipping datasource 'beta'", StringComparison.Ordinal));
        Assert.Equal(1, betaLines);
    }

    [Fact]
    public async Task AStalledDatasourceThatAnswersUntrackableIsPolledAgainAsync()
    {
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow.AddSeconds(-40));
        var logger = new CapturingLogger<RustSpeedTrackerService>();
        var sawUntrackable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        logger.OnLogged = entry =>
        {
            if (entry.Message.Contains("Skipping datasource 'beta'", StringComparison.Ordinal)
                && entry.Message.Contains("not trackable", StringComparison.Ordinal))
            {
                sawUntrackable.TrySetResult();
            }
        };
        await using SpeedActivityTests.TrackerScene scene = await SpeedActivityTests.TrackerScene.OpenAsync(
            "lm-speeds-stall-untrackable-",
            [("alpha", "monolithic"), ("beta", "auto")],
            clock,
            stalledSource: "beta",
            logger: logger);
        string starts = scene.Starts;
        string betaLogs = scene.Datasources.GetDatasource("beta")!.LogPath;

        Assert.True(SpinWait.SpinUntil(() => Starts(starts).Count >= 1, StartWindow), "first child did not start");
        await clock.WaitForActiveTimersAsync(1);

        scene.StalledMount!.TrySetResult(true);
        await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(scene.Root).WaitAsync(StartWindow);

        clock.Advance(TimeSpan.FromSeconds(60));
        await sawUntrackable.Task.WaitAsync(StartWindow);
        await clock.WaitForActiveTimersAsync(1);

        await File.WriteAllTextAsync(Path.Combine(betaLogs, "access.log"), string.Empty);
        clock.Advance(TimeSpan.FromSeconds(60));

        Assert.True(
            SpinWait.SpinUntil(() => Starts(starts).Count >= 2, StartWindow),
            "tracker did not restart after a stalled-then-untrackable datasource became trackable");
        string second = Starts(starts)[1];
        Assert.Contains("--source alpha ", second, StringComparison.Ordinal);
        Assert.Contains("--source beta ", second, StringComparison.Ordinal);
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
        await using SpeedActivityTests.TrackerScene scene = await SpeedActivityTests.TrackerScene.OpenAsync(
            "lm-speeds-after-stall-",
            [("alpha", "monolithic"), ("beta", "monolithic")],
            stalledSource: "beta");
        string starts = scene.Starts;
        string release = scene.Release;
        RustSpeedTrackerService tracker = scene.Tracker;

        // The first child reads alpha alone; its first snapshot builds the source map while beta does not answer.
        if (!SpinWait.SpinUntil(() => Starts(starts).Count >= 1, StartWindow)
            || !SpinWait.SpinUntil(() => tracker.ReadUnfilteredState().UnreportedSinceUtc is null, StartWindow))
        {
            return $"({variant}) no tracker child reported for alpha within {StartWindow.TotalSeconds:0} s of the start";
        }

        scene.StalledMount!.TrySetResult(true);
        await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(scene.Root).WaitAsync(StartWindow);
        if (stepFirst)
        {
            // A removal takes the logs before the tracker's own check of beta is due, then gives them back.
            await using (await scene.Owner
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
}
