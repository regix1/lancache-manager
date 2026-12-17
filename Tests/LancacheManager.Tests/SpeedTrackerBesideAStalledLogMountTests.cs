using System.Globalization;
using System.Text.Json;
using LancacheManager.Core.Services;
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
    public async Task AStalledLogMountOfOneDatasourceKeepsTheOthersLiveSpeedRowsAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), $"lm-speed-beside-stall-{Guid.NewGuid():N}");
        DatasourceService datasources = DatasourceServiceWith(
            ("alpha", Path.Combine(root, "alpha-cache"), Path.Combine(root, "alpha-logs"), true, "monolithic"),
            ("beta", Path.Combine(root, "beta-cache"), Path.Combine(root, "beta-logs"), true, "monolithic"));
        RustSpeedTrackerService tracker = TrackerWith(
            new DownloadSpeedSnapshot { StreamId = "public-stream", TimestampUtc = Now },
            [],
            new MutableClock(new DateTimeOffset(Now)),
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
        string root = Path.Combine(Path.GetTempPath(), $"lm-speed-beside-stall-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "alpha-logs"));
        Directory.CreateDirectory(Path.Combine(root, "beta-logs"));
        DatasourceService datasources = DatasourceServiceWith(
            ("alpha", Path.Combine(root, "alpha-cache"), Path.Combine(root, "alpha-logs"), true, "monolithic"),
            // An empty log folder with no layout set has no trustworthy service attribution, so it is not trackable.
            ("beta", Path.Combine(root, "beta-cache"), Path.Combine(root, "beta-logs"), true, betaAnswersTrackable ? "monolithic" : "auto"));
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
        finally
        {
            betaMount.TrySetResult(true);
            await stop.CancelAsync();
            await Record.ExceptionAsync(() => loop.WaitAsync(StartWindow));
        }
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
        DownloadSpeedSnapshot betaDownload = SpeedActivityTests.Snapshot(activeUntil, activeUntil, isAvailable: true);
        betaDownload.StreamId = string.Empty;
        betaDownload.TimestampUtc = seen;
        GameSpeedInfo game = Assert.Single(betaDownload.GameSpeeds);
        game.FirstSeenUtc = seen;
        game.LastSeenUtc = seen;
        game.Sources[0].FirstSeenUtc = seen;
        game.Sources[0].LastSeenUtc = seen;
        game.Sources[0].Datasources = ["beta"];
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
        File.WriteAllText(
            shell,
            $"#!/bin/sh\nif [ -e '{starts}' ]; then\nprintf '%s\\n' \"$*\" >> '{starts}'\n"
            + $"while [ ! -e '{release}' ]; do sleep 1; done\nprintf '%s\\n' '{row}'\nelse\n"
            + $"printf '%s\\n' \"$*\" >> '{starts}'\nn=1\n"
            + $"while true; do printf '%s%s%s\\n' '{beforeRevision}' \"$n\" '{afterRevision}'; n=$((n+1)); sleep 1; done\nfi\n"
            + "while true; do sleep 1; done\n");
        File.SetUnixFileMode(shell, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shell;
    }
}
