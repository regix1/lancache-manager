using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using static LancacheManager.Tests.CacheScanGateHarness;

namespace LancacheManager.Tests;

/// <summary>
/// A tracker child can start while another reader rebuilds the live-speed source map on a log mount that has just
/// stopped answering, and the child can find a datasource's logs in a new folder (an http/ folder appeared under it).
/// Whatever order the rebuild, the child start, the child's first download frame and the end of the rebuild come in,
/// the download the new child reported shows in GET speeds.
/// </summary>
public sealed class ChildStartBesideASourceMapRebuildTests
{
    /// <summary>The moment <see cref="SpeedActivityTests.Snapshot"/> stamps its rows with.</summary>
    private static readonly DateTime Now = SpeedActivityTests.Now;

    /// <summary>One mount answer limit for the stalled ask, with room for the run around it.</summary>
    private static readonly TimeSpan AnswerWindow = LogMount.AnswerLimit + TimeSpan.FromSeconds(15);

    private static readonly string[] Steps = ["rebuild starts", "child starts", "frame arrives", "rebuild ends"];

    [Fact]
    public async Task TheNewChildsDownloadShowsWhateverOrderTheRebuildEndsInAsync()
    {
        List<string[]> orders = KeptEndingPerScheduleTests.Orders(Steps.Length)
            .Select(indexes => indexes.Select(index => Steps[index]).ToArray())
            .Where(order => Array.IndexOf(order, "rebuild starts") < Array.IndexOf(order, "rebuild ends")
                && Array.IndexOf(order, "child starts") < Array.IndexOf(order, "frame arrives"))
            .ToList();
        Assert.NotEmpty(orders);

        var problems = new List<string>();
        foreach (string[] order in orders)
        {
            string? problem = await CheckAsync(order);
            if (problem is not null)
            {
                problems.Add(problem);
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// Runs the four steps in <paramref name="order"/> on a tracker over alpha and beta whose source map was built two
    /// minutes ago. Null when GET speeds then shows the beta download the new child reported, else what it showed.
    /// </summary>
    private static async Task<string?> CheckAsync(string[] order)
    {
        string root = Path.Combine(Path.GetTempPath(), $"lm-child-start-rebuild-{Guid.NewGuid():N}");
        string alphaLogs = Path.Combine(root, "alpha-logs");
        string betaLogs = Path.Combine(root, "beta-logs");
        Directory.CreateDirectory(alphaLogs);
        Directory.CreateDirectory(betaLogs);
        File.WriteAllText(Path.Combine(alphaLogs, "access.log"), "line\n");
        try
        {
            DatasourceService datasources = DatasourceServiceWith(
                ("alpha", Path.Combine(root, "alpha-cache"), alphaLogs, true, "monolithic"),
                ("beta", Path.Combine(root, "beta-cache"), betaLogs, true, "monolithic"));
            var rebuilding = new AsyncLocal<bool>();
            int rebuildClockReads = 0;
            var rebuildHoldsItsLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new PicsDataServiceCacheTests.MutableTimeProvider(new DateTimeOffset(Now))
            {
                // A rebuild reads the clock once before it takes its lock and once after, then asks the mounts.
                BeforeRead = () =>
                {
                    if (rebuilding.Value && Interlocked.Increment(ref rebuildClockReads) == 2)
                    {
                        rebuildHoldsItsLock.TrySetResult();
                    }
                }
            };
            RustSpeedTrackerService tracker = TrackerWith(
                new DownloadSpeedSnapshot { StreamId = "public-stream", TimestampUtc = Now },
                [],
                clock,
                datasources);
            StartRun(tracker, datasources);
            SetField(tracker, "_currentSources", CaptureRoots(datasources));
            SetField(tracker, "_currentSourcesBuiltUtc", Now - TimeSpan.FromMinutes(2));

            Guid childRun = Guid.NewGuid();
            using var mountAnswers = new ManualResetEventSlim();
            Thread? listing = null;
            Task? rebuild = null;
            try
            {
                foreach (string step in order)
                {
                    if (step == "rebuild starts")
                    {
                        // alpha's log mount stops answering, and a GET speeds read finds the map due for a rebuild.
                        listing = StalledLogMountRouteTests.HoldRefreshLock(datasources.GetDatasource("alpha")!, mountAnswers);
                        rebuild = Task.Factory.StartNew(
                            () =>
                            {
                                rebuilding.Value = true;
                                tracker.GetCurrentSnapshot();
                            },
                            CancellationToken.None,
                            TaskCreationOptions.LongRunning,
                            TaskScheduler.Default);
                        await Task.WhenAny(rebuildHoldsItsLock.Task, rebuild).WaitAsync(AnswerWindow);
                    }
                    else if (step == "child starts")
                    {
                        // beta's logs now sit in its http/ folder, so the new child reads them there.
                        Directory.CreateDirectory(Path.Combine(betaLogs, "http"));
                        File.WriteAllText(Path.Combine(betaLogs, "http", "steam-access.log"), "line\n");
                        datasources.GetDatasource("beta")!.RefreshLogSources();
                        await SpeedActivityTests.BeginChildAsync(tracker, childRun, datasources);
                    }
                    else if (step == "frame arrives")
                    {
                        DownloadSpeedSnapshot frame = SpeedActivityTests.Snapshot(Now.AddSeconds(2), Now.AddSeconds(15), isAvailable: true);
                        frame.StreamId = string.Empty;
                        frame.Revision = 1;
                        Assert.Single(frame.GameSpeeds).Sources[0].Datasources = ["beta"];
                        await tracker.AcceptNativeSnapshotAsync(frame, childRun, CancellationToken.None).WaitAsync(AnswerWindow);
                    }
                    else
                    {
                        mountAnswers.Set();
                        listing!.Join();
                        await rebuild!.WaitAsync(AnswerWindow);
                    }
                }
            }
            finally
            {
                mountAnswers.Set();
                listing?.Join();
                if (rebuild is not null)
                {
                    await Record.ExceptionAsync(() => rebuild.WaitAsync(AnswerWindow));
                }

                await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(root).WaitAsync(AnswerWindow);
            }

            List<string> shown = tracker.GetCurrentSnapshot().GameSpeeds
                .SelectMany(game => game.Sources)
                .SelectMany(source => source.Datasources)
                .ToList();
            return shown.Contains("beta", StringComparer.OrdinalIgnoreCase)
                ? null
                : $"({string.Join(", ", order)}) GET speeds shows downloads on [{string.Join(", ", shown)}] after the new"
                    + " tracker child reported one on beta, whose logs moved to beta's http/ folder, so the download is"
                    + " missing from the dashboard until the child reports it again";
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
