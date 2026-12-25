using System.Globalization;
using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using static LancacheManager.Tests.CacheScanGateHarness;

namespace LancacheManager.Tests;

/// <summary>
/// Live speeds are tracked per datasource. When one datasource's log folder stops answering, the other datasources
/// must keep their live speeds: the tracker child still starts for them, a stalled datasource joins it once its folder
/// answers as trackable, and a row already shown on a healthy datasource stays on screen.
/// </summary>
public sealed class SpeedTrackerBesideAStalledLogMountTests
{
    /// <summary>The moment <see cref="SpeedActivityTests.Snapshot"/> stamps its rows with.</summary>
    private static readonly DateTime Now = SpeedActivityTests.Now;

    /// <summary>Room for the first tracker child to start once the loop has read every datasource.</summary>
    internal static readonly TimeSpan StartWindow = TimeSpan.FromSeconds(20);

    /// <summary>The tracker asks a stalled datasource again once a minute, with room for the restart after it.</summary>
    internal static readonly TimeSpan RejoinWindow = TimeSpan.FromSeconds(90);

    /// <summary>Longer than the tracker's 5 s report gap, so only a child that keeps reporting still counts.</summary>
    private static readonly TimeSpan ReportGapPassed = TimeSpan.FromSeconds(7);

    /// <summary>A child's snapshot reaches the speeds within a second or two; the source map is rebuilt once a minute.</summary>
    internal static readonly TimeSpan RowWindow = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AStalledLogMountOfOneDatasourceKeepsLiveSpeedsForTheOthersAsync()
    {
        // Run side by side on their own threads, so the two minute-long waits for the stalled datasource's next read
        // overlap.
        List<string>[] found = await Task.WhenAll(
            Task.Run(() => TrackWhileBetaStallsAsync(betaAnswersTrackable: true)),
            Task.Run(() => TrackWhileBetaStallsAsync(betaAnswersTrackable: false)));
        List<string> problems = found.SelectMany(list => list).ToList();

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public async Task ARejoinStopHidesReportingAndKeepsTheScanRefusedAsync()
    {
        (long? reportingDuringRejoin, DownloadInProgressException? refusalDuringRejoin, _, _, _) =
            await RunRejoinWithLiveRowAsync(advanceDuringGap: TimeSpan.Zero);

        Assert.Null(reportingDuringRejoin);
        Assert.Equal("errors.unmappedRemoval.downloadInProgress", refusalDuringRejoin?.StageKey);
    }

    [Fact]
    public async Task ARejoinStopKeepsTheRowsRemainingWindowAsync()
    {
        TimeSpan gap = TimeSpan.FromSeconds(25);
        (_, _, DownloadInProgressException? refusalAfterGap, DateTime originalActiveUntilUtc, DownloadSpeedSnapshot afterRestart) =
            await RunRejoinWithLiveRowAsync(advanceDuringGap: gap);

        Assert.Equal("errors.unmappedRemoval.downloadInProgress", refusalAfterGap?.StageKey);
        GameSpeedInfo game = Assert.Single(afterRestart.GameSpeeds);
        DownloadSource source = Assert.Single(game.Sources);
        Assert.True(
            source.ActiveUntilUtc >= originalActiveUntilUtc + gap,
            $"expected ActiveUntilUtc >= {originalActiveUntilUtc + gap:O} after a {gap.TotalSeconds:0} s rejoin gap, got {source.ActiveUntilUtc:O}");
    }

    [Fact]
    public async Task NoSourcesAfterAStoppedChildEndsTheRunAndAllowsScansAsync()
    {
        List<string> problems = [];
        foreach (bool stopByStep in new[] { true, false })
        {
            string? problem = await CheckNoSourcesAfterStopAsync(stopByStep);
            if (problem is not null)
            {
                problems.Add(problem);
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    private static async Task<(
        long? ReportingDuringRejoin,
        DownloadInProgressException? RefusalDuringRejoin,
        DownloadInProgressException? RefusalAfterGap,
        DateTime OriginalActiveUntilUtc,
        DownloadSpeedSnapshot AfterRestart)> RunRejoinWithLiveRowAsync(TimeSpan advanceDuringGap)
    {
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow.AddSeconds(-40));
        await using SpeedActivityTests.TrackerScene scene = await SpeedActivityTests.TrackerScene.OpenAsync(
            "lm-speed-rejoin-",
            [("alpha", "monolithic"), ("beta", "monolithic"), ("gamma", "monolithic")],
            clock,
            stalledSource: "beta");
        string root = scene.Root;
        string starts = scene.Starts;
        string gammaLogs = scene.Datasources.GetDatasource("gamma")!.LogPath;
        RustSpeedTrackerService tracker = scene.Tracker;
        TaskCompletionSource<bool> betaMount = scene.StalledMount!;
        TaskCompletionSource<bool>? gammaMount = null;
        CacheScanGate gate = GateOver(tracker);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => Starts(starts).Count >= 1, StartWindow), "first child did not start");
            Guid runId = (Guid)GetField(tracker, "_currentRunId")!;
            Assert.NotEqual(Guid.Empty, runId);

            DateTime seededAtUtc = clock.GetUtcNow().UtcDateTime;
            DateTime measuredUntilUtc = seededAtUtc.AddSeconds(70);
            DateTime activeUntilUtc = seededAtUtc.AddSeconds(80);
            await tracker.AcceptNativeSnapshotAsync(
                SpeedActivityTests.LiveFrame("alpha", seededAtUtc, 10_000, measuredUntilUtc, activeUntilUtc),
                runId,
                CancellationToken.None);
            await clock.WaitForActiveTimersAsync(2);

            betaMount.TrySetResult(true);
            await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(root).WaitAsync(StartWindow);

            clock.Advance(TimeSpan.FromSeconds(59));
            DateTime refreshedAtUtc = clock.GetUtcNow().UtcDateTime;
            await tracker.AcceptNativeSnapshotAsync(
                SpeedActivityTests.LiveFrame("alpha", refreshedAtUtc, 10_001, measuredUntilUtc, activeUntilUtc),
                runId,
                CancellationToken.None);

            gammaMount = await StalledCacheMountReasonTests.StallAsync(gammaLogs);

            var sawGammaSkipped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            long? reportingDuringRejoin = null;
            DownloadInProgressException? refusalDuringRejoin = null;
            DownloadInProgressException? refusalAfterGap = null;
            int handled = 0;
            scene.Logger.OnLogged = entry =>
            {
                if (!entry.Message.Contains("Skipping datasource 'gamma'", StringComparison.Ordinal)
                    || Interlocked.Exchange(ref handled, 1) != 0)
                {
                    return;
                }

                reportingDuringRejoin = tracker.ReadReportingChild();
                refusalDuringRejoin = gate.CheckDownloadRefusal();
                if (advanceDuringGap > TimeSpan.Zero)
                {
                    clock.Advance(advanceDuringGap);
                    refusalAfterGap = gate.CheckDownloadRefusal();
                }

                sawGammaSkipped.TrySetResult();
            };

            clock.Advance(TimeSpan.FromSeconds(1));
            await sawGammaSkipped.Task.WaitAsync(StartWindow);
            Assert.True(SpinWait.SpinUntil(() => Starts(starts).Count >= 2, StartWindow), "rejoined child did not start");

            return (
                reportingDuringRejoin,
                refusalDuringRejoin,
                refusalAfterGap,
                activeUntilUtc,
                tracker.ReadUnfilteredState().Snapshot);
        }
        finally
        {
            betaMount.TrySetResult(true);
            gammaMount?.TrySetResult(true);
        }
    }

    private static async Task<string?> CheckNoSourcesAfterStopAsync(bool stopByStep)
    {
        string variant = stopByStep ? "log step" : "datasource rejoin";
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow.AddMinutes(-5));
        await using SpeedActivityTests.TrackerScene scene = await SpeedActivityTests.TrackerScene.OpenAsync(
            "lm-speed-empty-",
            [("alpha", "monolithic"), ("beta", "monolithic")],
            clock,
            stalledSource: "beta");
        string root = scene.Root;
        string starts = scene.Starts;
        string alphaLogs = scene.Datasources.GetDatasource("alpha")!.LogPath;
        string betaLogs = scene.Datasources.GetDatasource("beta")!.LogPath;
        RustSpeedTrackerService tracker = scene.Tracker;
        TaskCompletionSource<bool>? alphaMount = null;
        TaskCompletionSource<bool> betaMount = scene.StalledMount!;
        CacheScanGate gate = GateOver(tracker);
        try
        {
            if (!SpinWait.SpinUntil(() => Starts(starts).Count >= 1 && (Guid)GetField(tracker, "_currentRunId")! != Guid.Empty, StartWindow))
            {
                return $"({variant}) first child did not start";
            }

            Guid runId = (Guid)GetField(tracker, "_currentRunId")!;
            DateTime seededAtUtc = clock.GetUtcNow().UtcDateTime;
            int activeSeconds = stopByStep ? 15 : 80;
            await tracker.AcceptNativeSnapshotAsync(
                SpeedActivityTests.LiveFrame("alpha", seededAtUtc, 10_000, seededAtUtc.AddSeconds(activeSeconds - 10), seededAtUtc.AddSeconds(activeSeconds)),
                runId,
                CancellationToken.None);

            if (stopByStep)
            {
                alphaMount = await StalledCacheMountReasonTests.StallAsync(alphaLogs);
                await using (await scene.Owner
                    .LockLogFilesAsync(null, OperationType.GameRemoval, LogFileLockKind.Rewrite, CancellationToken.None)
                    .WaitAsync(StartWindow))
                {
                }
            }
            else
            {
                await clock.WaitForActiveTimersAsync(2);
                betaMount.TrySetResult(true);
                await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(root).WaitAsync(StartWindow);
                alphaMount = await StalledCacheMountReasonTests.StallAsync(alphaLogs);

                int restalled = 0;
                scene.Logger.OnLogged = entry =>
                {
                    if (entry.Message.Contains("Stopping Rust speed tracker", StringComparison.Ordinal)
                        && Interlocked.Exchange(ref restalled, 1) == 0)
                    {
                        betaMount = StalledCacheMountReasonTests.StallAsync(betaLogs).GetAwaiter().GetResult();
                    }
                };

                clock.Advance(TimeSpan.FromSeconds(60));
            }

            // In the rejoin variant the loop first stands in the stall its own log line makes, for the mount's whole limit.
            if (!SpinWait.SpinUntil(() => tracker.ReadUnfilteredState().UnreportedSinceUtc is not null, LogMount.AnswerLimit + TimeSpan.FromSeconds(5)))
            {
                return $"({variant}) no-source branch left UnreportedSinceUtc null and the old run active";
            }

            clock.Advance(TimeSpan.FromSeconds(activeSeconds + 20));
            if (!SpinWait.SpinUntil(() => tracker.ReadUnfilteredState().Snapshot.GameSpeeds.Count == 0, TimeSpan.FromSeconds(5)))
            {
                return $"({variant}) after advancing past the row end, the old row stayed in the snapshot";
            }

            (DateTime? unreportedSinceUtc, DownloadSpeedSnapshot snapshot) = tracker.ReadUnfilteredState();
            if (unreportedSinceUtc is null || snapshot.IsAvailable)
            {
                return $"({variant}) snapshot remained available (IsAvailable={snapshot.IsAvailable}, UnreportedSinceUtc={unreportedSinceUtc?.ToString("O") ?? "null"})";
            }

            DownloadInProgressException? refusal = gate.CheckDownloadRefusal();
            return refusal is null
                ? null
                : $"({variant}) scan gate still refused with {refusal.StageKey} after the old run ended and rows expired";
        }
        finally
        {
            alphaMount?.TrySetResult(true);
            betaMount.TrySetResult(true);
        }
    }

    [Fact]
    public async Task AStalledLogMountOfOneDatasourceKeepsTheOthersLiveSpeedRowsAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), $"lm-speed-beside-stall-{Guid.NewGuid():N}");
        DatasourceService datasources = DatasourceServiceWith(
            ("alpha", Path.Combine(root, "alpha-cache"), Path.Combine(root, "alpha-logs"), true, "monolithic"),
            ("beta", Path.Combine(root, "beta-cache"), Path.Combine(root, "beta-logs"), true, "monolithic"));
        RustSpeedTrackerService tracker = TrackerWith(
            new DownloadSpeedSnapshot { StreamId = "public-stream", TimestampUtc = Now },
            [],
            new TestClock(new DateTimeOffset(Now)),
            datasources);
        Guid runId = StartRun(tracker, datasources);

        // No source map is built yet, and beta's log folder does not answer when the first one is.
        TaskCompletionSource<bool> betaMount = await StalledCacheMountReasonTests.StallAsync(datasources.GetDatasource("beta")!.LogPath);
        try
        {
            DownloadSpeedSnapshot frame = SpeedActivityTests.Snapshot(Now.AddSeconds(2), Now.AddSeconds(15), isAvailable: true);
            frame.StreamId = string.Empty;
            frame.Revision = 1;
            Assert.Single(frame.GameSpeeds).Sources[0].Datasources = ["alpha"];
            await tracker.AcceptNativeSnapshotAsync(frame, runId, CancellationToken.None);

            List<string> shownOn = tracker.GetCurrentSnapshot().GameSpeeds
                .SelectMany(game => game.Sources)
                .SelectMany(source => source.Datasources)
                .ToList();
            Assert.True(
                shownOn.Contains("alpha"),
                "a client downloading through alpha at 500 B/s is missing from the live speeds while only beta's log folder"
                + $" does not answer (rows shown on: [{string.Join(", ", shownOn)}]), so one stalled datasource blanks the"
                + " live speeds of every other datasource");
        }
        finally
        {
            betaMount.TrySetResult(true);
        }
    }

    /// <summary>
    /// Starts the tracker's own restart loop over alpha and beta while beta's log folder does not answer, then lets the
    /// folder answer, trackable or not. Returns what went wrong, in words a reader of the failure can act on.
    /// </summary>
    private static async Task<List<string>> TrackWhileBetaStallsAsync(bool betaAnswersTrackable)
    {
        string variant = betaAnswersTrackable ? "beta answers as trackable" : "beta answers as untrackable";
        var problems = new List<string>();
        await using SpeedActivityTests.TrackerScene scene = await SpeedActivityTests.TrackerScene.OpenAsync(
            "lm-speed-beside-stall-",
            // An empty log folder with no layout set has no trustworthy service attribution, so it is not trackable.
            [("alpha", "monolithic"), ("beta", betaAnswersTrackable ? "monolithic" : "auto")],
            stalledSource: "beta");
        string starts = scene.Starts;
        string release = scene.Release;
        RustSpeedTrackerService tracker = scene.Tracker;
        TaskCompletionSource<bool> betaMount = scene.StalledMount!;
        if (!SpinWait.SpinUntil(() => Starts(starts).Count >= 1, StartWindow))
        {
            problems.Add(
                $"({variant}) with only beta's log folder not answering, no live speed tracker started within"
                + $" {StartWindow.TotalSeconds:0} s, so alpha's downloads show no live speed for as long as beta's mount stays stalled");
            return problems;
        }

        string first = Starts(starts)[0];
        if (!first.Contains("--source alpha ", StringComparison.Ordinal) || first.Contains("--source beta ", StringComparison.Ordinal))
        {
            problems.Add($"({variant}) the tracker started during beta's stall was given '{first}' instead of alpha's log folder alone");
        }

        // The first child prints a snapshot every second, so the speeds count as available before beta answers.
        SpinWait.SpinUntil(() => tracker.ReadUnfilteredState().UnreportedSinceUtc is null, StartWindow);
        // Past the tracker's report gap, a child reading alpha's logs must still count as reporting while beta is
        // out; otherwise rows stop aging and the cache scan gate cannot tell whether alpha's cache is being written.
        await Task.Delay(ReportGapPassed);
        if (tracker.ReadReportingChild() is null)
        {
            problems.Add(
                $"({variant}) {ReportGapPassed.TotalSeconds:0} s into beta's stall, the tracker had no reporting child"
                + " for alpha, so alpha's live rows stop aging while beta's mount stays stalled");
        }

        betaMount.TrySetResult(true);

        bool restarted = SpinWait.SpinUntil(() => Starts(starts).Count >= 2, RejoinWindow);
        if (!betaAnswersTrackable)
        {
            if (restarted)
            {
                problems.Add(
                    $"({variant}) the tracker was restarted with '{Starts(starts)[1]}' although beta's folder answered"
                    + " with no trackable logs, so alpha's live speeds were cut for nothing");
            }

            return problems;
        }

        if (!restarted)
        {
            problems.Add(
                $"({variant}) {RejoinWindow.TotalSeconds:0} s after beta's log folder answered again, no tracker had"
                + " started with beta, so beta's downloads show no live speed until the app restarts");
            return problems;
        }

        string second = Starts(starts)[1];
        if (!second.Contains("--source alpha ", StringComparison.Ordinal) || !second.Contains("--source beta ", StringComparison.Ordinal))
        {
            problems.Add($"({variant}) the tracker restarted for beta was given '{second}' instead of both log folders");
        }

        if (tracker.ReadUnfilteredState().UnreportedSinceUtc is not null)
        {
            problems.Add(
                $"({variant}) restarting the tracker to add beta marked the live speeds unavailable, which raises the"
                + " speeds-unavailable alert and refuses cache scans although nothing failed");
        }

        // The rejoined child now reports a download on beta; it must show on the next snapshot, not a minute later
        // when the source map is built again.
        File.WriteAllText(release, string.Empty);
        bool betaShown = SpinWait.SpinUntil(
            () => tracker.GetCurrentSnapshot().GameSpeeds
                .SelectMany(shown => shown.Sources)
                .Any(source => source.Datasources.Contains("beta")),
            RowWindow);
        if (!betaShown)
        {
            problems.Add(
                $"({variant}) the tracker restarted with beta reported a download on beta, but {RowWindow.TotalSeconds:0} s"
                + " later the live speeds still did not show it, so beta's downloads stay hidden until the source map"
                + " is built again");
        }

        return problems;
    }

    internal static List<string> Starts(string starts)
    {
        try
        {
            return File.Exists(starts) ? File.ReadAllLines(starts).Where(line => line.Length > 0).ToList() : [];
        }
        catch (IOException)
        {
            // The child is appending its line right now; the next poll reads it whole.
            return [];
        }
    }

    /// <summary>
    /// A stand-in for the native tracker: each start appends its arguments to <paramref name="starts"/>. The first start
    /// prints an empty snapshot every second with a rising revision, as a child reading healthy logs does. A later start
    /// waits for <paramref name="release"/> to exist, then prints one snapshot with a download on beta. Both then idle
    /// until they are killed.
    /// </summary>
    internal static string ArgumentRecordingChild(string root, string starts, string release)
    {
        const long RevisionMark = 987654321;
        DateTime seen = DateTime.UtcNow.AddMinutes(-1);
        string quiet = JsonSerializer.Serialize(new DownloadSpeedSnapshot
        {
            Version = 2,
            StreamId = string.Empty,
            Revision = RevisionMark,
            TimestampUtc = seen,
            IsAvailable = true,
            WindowSeconds = 2
        });
        int markAt = quiet.IndexOf(RevisionMark.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        string beforeRevision = quiet[..markAt];
        string afterRevision = quiet[(markAt + RevisionMark.ToString(CultureInfo.InvariantCulture).Length)..];

        DateTime activeUntil = DateTime.UtcNow.AddMinutes(10);
        DownloadSpeedSnapshot betaDownload = SpeedActivityTests.LiveFrame("beta", seen, 4, activeUntil, activeUntil);
        string row = JsonSerializer.Serialize(betaDownload);

        if (OperatingSystem.IsWindows())
        {
            string script = Path.Combine(root, "tracker.cmd");
            File.WriteAllText(
                script,
                $"@echo off\r\nsetlocal enabledelayedexpansion\r\nif exist \"{starts}\" goto later\r\necho %* >> \"{starts}\"\r\n"
                + $"set n=1\r\n:first\r\necho {beforeRevision}!n!{afterRevision}\r\nset /a n+=1\r\nping -n 2 127.0.0.1 >nul\r\ngoto first\r\n"
                + $":later\r\necho %* >> \"{starts}\"\r\n:gate\r\nif not exist \"{release}\" (ping -n 2 127.0.0.1 >nul & goto gate)\r\n"
                + $"echo {row}\r\n:idle\r\nping -n 2 127.0.0.1 >nul\r\ngoto idle\r\n");
            return script;
        }

        string shell = Path.Combine(root, "tracker.sh");
        ExecutableFile.Write(
            shell,
            $"#!/bin/sh\nif [ -e '{starts}' ]; then\nprintf '%s\\n' \"$*\" >> '{starts}'\n"
            + $"while [ ! -e '{release}' ]; do sleep 1; done\nprintf '%s\\n' '{row}'\nelse\n"
            + $"printf '%s\\n' \"$*\" >> '{starts}'\nn=1\n"
            + $"while true; do printf '%s%s%s\\n' '{beforeRevision}' \"$n\" '{afterRevision}'; n=$((n+1)); sleep 1; done\nfi\n"
            + "while true; do sleep 1; done\n");
        return shell;
    }
}
