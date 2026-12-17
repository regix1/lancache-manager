using System.Diagnostics;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using static LancacheManager.Tests.CacheScanGateHarness;

namespace LancacheManager.Tests;

/// <summary>
/// The live-speed tracker rebuilds its map of datasource log folders once a minute, asking each log mount whether it
/// can be tracked. A mount that has just stopped answering holds that ask for one answer limit. Whichever of the
/// tracker's readers runs that rebuild, its other readers (the cache scan gate, GET speeds, the tracker's own updates)
/// must keep answering at once instead of waiting for the stalled mount: with the map they already have when one was
/// built before, and only a cold start with no map waits for the rebuild.
/// </summary>
public sealed class SpeedReadsBesideASourceMapRebuildTests
{
    /// <summary>The moment <see cref="SpeedActivityTests.Snapshot"/> stamps its rows with.</summary>
    private static readonly DateTime Now = SpeedActivityTests.Now;

    /// <summary>One mount answer limit for the stalled ask, with room for the run around it.</summary>
    private static readonly TimeSpan AnswerWindow = LogMount.AnswerLimit + TimeSpan.FromSeconds(15);

    /// <summary>A read of the tracker that waits this long is waiting on the stalled mount, not on other work.</summary>
    private static readonly TimeSpan WaitedOnTheMount = LogMount.AnswerLimit / 2;

    [Fact]
    public async Task TrackerReadsAnswerWhileTheSourceMapWaitsOnAStalledLogMountAsync()
    {
        var members = new (string Method, Func<RustSpeedTrackerService, Guid, Task> Run)[]
        {
            (nameof(RustSpeedTrackerService.GetCurrentSnapshot), (tracker, _) =>
            {
                tracker.GetCurrentSnapshot();
                return Task.CompletedTask;
            }),
            (nameof(RustSpeedTrackerService.ReadUnfilteredState), (tracker, _) =>
            {
                tracker.ReadUnfilteredState();
                return Task.CompletedTask;
            }),
            (nameof(RustSpeedTrackerService.AgeCurrentSnapshotAsync), (tracker, _) => tracker.AgeCurrentSnapshotAsync(CancellationToken.None)),
            (nameof(RustSpeedTrackerService.AcceptNativeSnapshotAsync), (tracker, runId) =>
            {
                DownloadSpeedSnapshot frame = SpeedActivityTests.Snapshot(Now.AddSeconds(2), Now.AddSeconds(15), isAvailable: true);
                frame.StreamId = string.Empty;
                frame.Revision = 1;
                Assert.Single(frame.GameSpeeds).Sources[0].Datasources = ["beta"];
                return tracker.AcceptNativeSnapshotAsync(frame, runId, CancellationToken.None);
            })
        };
        Assert.NotEmpty(members);

        List<string> found = NginxWriterSignalStartFailureTests.CallersOf("Core/Services/Logs/RustSpeedTrackerService.cs", "CurrentSources()");
        Assert.NotEmpty(found);
        string[] notDriven = found.Except(members.Select(member => member.Method), StringComparer.Ordinal).ToArray();
        Assert.True(
            notDriven.Length == 0,
            $"these methods read the live-speed source map with no member here to check: {string.Join(", ", notDriven)}");

        // Each member has its own folders, so the stalled asks run side by side and cost one limit together.
        string?[] problems = await Task.WhenAll(members.Select(member => Task.Factory.StartNew(
            () => CheckAsync(member.Method, member.Run),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap()));

        // A map built before and past its minute: one rebuild waits on beta's mount, and a GET speeds or cache scan gate
        // read beside it answers at once with the map it already has. Only a cold start with no map waits.
        string[] readers = [nameof(RustSpeedTrackerService.GetCurrentSnapshot), nameof(RustSpeedTrackerService.ReadUnfilteredState)];
        var warmRuns = new List<Task<string?>>();
        foreach ((string Method, Func<RustSpeedTrackerService, Guid, Task> Run) member in members)
        {
            foreach ((string Method, Func<RustSpeedTrackerService, Guid, Task> Run) reader in members.Where(
                candidate => readers.Contains(candidate.Method, StringComparer.Ordinal)))
            {
                warmRuns.Add(Task.Factory.StartNew(
                    () => CheckBuiltMapAsync(member, reader),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default).Unwrap());
            }
        }

        Assert.NotEmpty(warmRuns);
        string?[] warmProblems = await Task.WhenAll(warmRuns);

        string[] all = problems.Concat(warmProblems).OfType<string>().ToArray();
        Assert.True(all.Length == 0, string.Join("\n", all));
    }

    /// <summary>
    /// Runs <paramref name="member"/> and <paramref name="reader"/> side by side on a tracker whose source map was built
    /// two minutes ago, while beta's log folder does not answer its listing. Null when one of them answered at once with
    /// the map it had, else how long the faster one waited.
    /// </summary>
    private static async Task<string?> CheckBuiltMapAsync(
        (string Method, Func<RustSpeedTrackerService, Guid, Task> Run) member,
        (string Method, Func<RustSpeedTrackerService, Guid, Task> Run) reader)
    {
        (RustSpeedTrackerService tracker, Guid runId, DatasourceService datasources) = TrackerOverBeta();
        SetField(tracker, "_currentSources", CaptureRoots(datasources));
        SetField(tracker, "_currentSourcesBuiltUtc", Now - TimeSpan.FromMinutes(2));

        using var mountAnswers = new ManualResetEventSlim();
        Thread listing = StalledLogMountRouteTests.HoldRefreshLock(datasources.GetDatasource("beta")!, mountAnswers);
        Task<TimeSpan>[] runs = [TimedAsync(member.Run, tracker, runId), TimedAsync(reader.Run, tracker, runId)];
        try
        {
            await Record.ExceptionAsync(() => Task.WhenAll(runs).WaitAsync(AnswerWindow));
        }
        finally
        {
            mountAnswers.Set();
            listing.Join();
            await Record.ExceptionAsync(() => Task.WhenAll(runs).WaitAsync(AnswerWindow));
        }

        string[] faulted = runs
            .Select((run, index) => run.IsFaulted ? $"{(index == 0 ? member.Method : reader.Method)} failed with {run.Exception!.InnerException}" : null)
            .OfType<string>()
            .ToArray();
        if (faulted.Length > 0)
        {
            return $"with a live-speed source map built two minutes ago, {string.Join("; ", faulted)}";
        }

        TimeSpan faster = runs.Select(run => run.IsCompletedSuccessfully ? run.Result : AnswerWindow).Min();
        return faster < WaitedOnTheMount
            ? null
            : $"with a live-speed source map built two minutes ago, {member.Method} and {reader.Method} ran side by side"
                + $" while beta's log folder did not answer, and the faster of the two waited {faster.TotalSeconds:0.0} s"
                + " instead of answering at once with the map it had, so GET speeds and the cache scan gate stall for one"
                + " mount answer limit per stalled datasource";
    }

    /// <summary>How long <paramref name="run"/> took on <paramref name="tracker"/>, run on its own thread.</summary>
    private static Task<TimeSpan> TimedAsync(Func<RustSpeedTrackerService, Guid, Task> run, RustSpeedTrackerService tracker, Guid runId) =>
        Task.Factory.StartNew(
            async () =>
            {
                long started = Stopwatch.GetTimestamp();
                await run(tracker, runId);
                return Stopwatch.GetElapsedTime(started);
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();

    /// <summary>A tracker over one datasource, beta, with a tracker run that reads beta's log folder.</summary>
    private static (RustSpeedTrackerService Tracker, Guid RunId, DatasourceService Datasources) TrackerOverBeta()
    {
        string root = Path.Combine(Path.GetTempPath(), $"lm-speed-source-map-{Guid.NewGuid():N}");
        DatasourceService datasources = DatasourceServiceWith(
            ("beta", Path.Combine(root, "beta-cache"), Path.Combine(root, "beta-logs"), true, "monolithic"));
        RustSpeedTrackerService tracker = TrackerWith(
            new DownloadSpeedSnapshot { StreamId = "public-stream", TimestampUtc = Now },
            [],
            new MutableClock(new DateTimeOffset(Now)),
            datasources);
        return (tracker, StartRun(tracker, datasources), datasources);
    }

    /// <summary>
    /// Runs <paramref name="method"/> while beta's log folder does not answer its listing and no source map is built yet,
    /// reading the tracker for the cache scan gate over and over until the run ends. Null when every read answered at
    /// once, else how long the slowest one waited.
    /// </summary>
    private static async Task<string?> CheckAsync(string method, Func<RustSpeedTrackerService, Guid, Task> run)
    {
        (RustSpeedTrackerService tracker, Guid runId, DatasourceService datasources) = TrackerOverBeta();

        using var mountAnswers = new ManualResetEventSlim();
        Thread listing = StalledLogMountRouteTests.HoldRefreshLock(datasources.GetDatasource("beta")!, mountAnswers);
        Task running = Task.Run(() => run(tracker, runId));
        TimeSpan longest = TimeSpan.Zero;
        try
        {
            long deadline = Stopwatch.GetTimestamp() + (long)(AnswerWindow.TotalSeconds * Stopwatch.Frequency);
            while (!running.IsCompleted && Stopwatch.GetTimestamp() < deadline)
            {
                long started = Stopwatch.GetTimestamp();
                tracker.ReadReportingChild();
                TimeSpan waited = Stopwatch.GetElapsedTime(started);
                longest = waited > longest ? waited : longest;
                await Task.WhenAny(running, Task.Delay(TimeSpan.FromMilliseconds(50)));
            }
        }
        finally
        {
            mountAnswers.Set();
            listing.Join();
            await Record.ExceptionAsync(() => running.WaitAsync(AnswerWindow));
        }

        if (running.IsFaulted)
        {
            return $"{method} failed with {running.Exception!.InnerException} while beta's log folder did not answer";
        }

        return longest < WaitedOnTheMount
            ? null
            : $"while {method} rebuilt the live-speed source map with beta's log folder not answering, the cache scan"
                + $" gate's read of the tracker waited {longest.TotalSeconds:0.0} s, so cache scans, GET speeds and the"
                + " tracker's own updates stall for one mount answer limit per stalled datasource";
    }
}
