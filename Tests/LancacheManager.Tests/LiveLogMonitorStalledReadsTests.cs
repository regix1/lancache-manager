using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace LancacheManager.Tests;

/// <summary>
/// The live log monitor reads each datasource's log mount once a second. A read the mount does not answer is a
/// mount stall: the tick reports it as one, and a stalled datasource is not asked again on every tick for work
/// that holds the log files.
/// </summary>
public sealed class LiveLogMonitorStalledReadsTests
{
    private static readonly TimeSpan AnswerWindow = LogMount.AnswerLimit + TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ASizeReadOnAStalledLogMountEndsTheTickAsAMountStallAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        fixture.State.StartLogSeed([]);
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "a\n", CancellationToken.None);
        // A saved missing-sources warning makes the listing log that the sources are back. That line is written
        // inside the listing's read of the mount, after the listing passed the mount's stall check and before the
        // size read asks the mount.
        fixture.State.SetLogMissingSourcesWarning("alpha", "No access-log source found.");
        string alphaLogPath = fixture.Datasources.GetDatasource("alpha")!.LogPath;

        using var mountAnswers = new ManualResetEventSlim();
        using var leftBehind = new CancellationTokenSource();
        Task<int>? stalledRead = null;
        var logger = new CapturingLogger<LiveLogMonitorService>();
        logger.OnLogged = _ =>
        {
            if (stalledRead is not null)
            {
                return;
            }

            // Another read of alpha's folder starts and its caller stops waiting. The read still holds the mount,
            // so the next ask of that folder, the size read, finds the mount stalled after its 10 seconds.
            stalledRead = LogMount.AskAsync(
                () =>
                {
                    mountAnswers.Wait();
                    return 0;
                },
                alphaLogPath,
                leftBehind.Token);
            leftBehind.Cancel();
            Record.ExceptionAsync(() => stalledRead).GetAwaiter().GetResult();
        };
        var monitor = new LiveLogMonitorService(
            logger,
            new ConfigurationBuilder().Build(),
            fixture.Processor,
            fixture.State,
            fixture.Datasources,
            fixture.Checker,
            fixture.RustHelper,
            fixture.RepairOwner,
            (ISignalRNotificationService)(object)fixture.Notifications);
        MethodInfo tick = typeof(LiveLogMonitorService).GetMethod("ExecuteWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        Exception? ended;
        try
        {
            ended = await Record.ExceptionAsync(
                // ExecuteWorkAsync gets CancellationToken.None (a test has no token); WaitAsync bounds the test's wait
                () =>((Task)tick.Invoke(monitor, [CancellationToken.None])!).WaitAsync(AnswerWindow, CancellationToken.None));
        }
        finally
        {
            mountAnswers.Set();
        }

        Assert.NotNull(stalledRead);
        LogEntry[] errors = logger.Entries.Where(entry => entry.Level >= LogLevel.Error).ToArray();
        Assert.True(
            ended is ServiceUnavailableException && errors.Length == 0,
            "a tick whose only datasource's log mount stalled during the size read ended with "
            + $"{ended?.GetType().Name ?? "no exception"} and logged {errors.Length} error(s), so the stall counts as an "
            + "answered datasource and is logged as an error on every tick instead of being reported as a mount stall");
    }

    // The listing fails, and every look at the folder after it works.
    [LinuxFact]
    public async Task AFirstStartWhoseListingFailsOnceImportsNoOldLineAsync()
    {
        const int oldLines = 4;
        const string stem = "steam-access.log";
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        fixture.State.StartLogSeed(["alpha"]);
        fixture.RustHelper.CountHandler =
            (logs, _) => Task.FromResult(LogRemovalBeforeTheStartPositionTests.CountLines(logs));
        ResolvedDatasource alpha = fixture.Datasources.GetDatasource("alpha")!;
        string logs = Path.Combine(fixture.AlphaLogPath, "http");
        string logsAside = Path.Combine(fixture.AlphaLogPath, "http-aside");
        Directory.CreateDirectory(logsAside);
        await File.WriteAllLinesAsync(
            Path.Combine(logsAside, stem), Enumerable.Repeat("old", oldLines).Append("new line"), CancellationToken.None);
        // A link to itself answers every access with an error, root included.
        Directory.CreateSymbolicLink(logs, logs);
        alpha.LogSourceStems = [stem];
        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);
        MethodInfo initialize = typeof(LiveLogMonitorService)
            .GetMethod("InitializeDatasourceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object stateLock = typeof(StateService)
            .GetField("_lock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.State)!;

        Task firstRead;
        bool listed;
        // After the listing the read asks the state about the datasource, so it waits here until the folder is back.
        lock (stateLock)
        {
            firstRead = Task.Run(() => (Task)initialize.Invoke(monitor, [alpha, CancellationToken.None])!);
            listed = SpinWait.SpinUntil(() => alpha.LogSourceStems.Count == 0, LogMount.AnswerLimit / 2);
            File.Delete(logs);
            Directory.Move(logsAside, logs);
        }
        // InitializeDatasourceAsync gets CancellationToken.None (a test has no token); WaitAsync bounds the test's wait
        await firstRead.WaitAsync(AnswerWindow, CancellationToken.None);

        Assert.True(listed, "the listing did not fail, so this case proves nothing");
        Assert.True(
            fixture.State.IsLogStartUnset("alpha"),
            "a listing that failed was taken for a folder without logs, so its old lines are imported later");

        DatasourceFoundAtALaterStartTests.EndTheRetryWait(monitor);
        // RunAsync takes no token; WaitAsync bounds the test's wait
        await monitor.RunAsync().WaitAsync(AnswerWindow, CancellationToken.None);

        Assert.Equal(oldLines, fixture.State.GetLogSourcePositions("alpha").GetValueOrDefault(stem));
    }

    [Fact]
    public async Task ASeedCountOnAStalledLogMountIsNotRepeatedOnEveryTickAsync()
    {
        var problems = new List<string>();
        foreach (string stalled in new[] { "alpha", "beta" })
        {
            using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: true);
            fixture.State.SetSetupCompleted(true);
            // Empty logs: the datasource that answers has nothing new to import, so each tick only reads its sizes.
            await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), string.Empty, CancellationToken.None);
            await File.WriteAllTextAsync(Path.Combine(fixture.BetaLogPath, "access.log"), string.Empty, CancellationToken.None);
            fixture.State.StartLogSeed([stalled]);
            string stalledLogPath = stalled == "alpha" ? fixture.AlphaLogPath : fixture.BetaLogPath;
            fixture.RustHelper.CountHandler = (logsPath, _) => logsPath == stalledLogPath
                ? Task.FromException<LogLineCountResult>(
                    new ServiceUnavailableException($"The log directory {logsPath} did not answer within 10 s."))
                : Task.FromResult(new LogLineCountResult(0, 0, new Dictionary<string, long>()));
            var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);

            // Three ticks back to back, as the one-second schedule runs them while the other datasource answers.
            for (int tick = 0; tick < 3; tick++)
            {
                // RunAsync takes no token; WaitAsync bounds the test's wait
                await monitor.RunAsync().WaitAsync(AnswerWindow, CancellationToken.None);
            }

            int counts = fixture.RustHelper.CountRequests.Count(path => path == stalledLogPath);
            if (counts != 1)
            {
                problems.Add(
                    $"with {stalled}'s seed count stalled on its log mount, three ticks in a row counted {stalled}'s whole "
                    + $"log {counts} times under the log files' Rows lock instead of once before waiting for its retry time");
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }
}
