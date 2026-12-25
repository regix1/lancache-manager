using System.Runtime.Versioning;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A log the app could not read is not a log with no lines. A first start and "Start from End" must not take the
/// beginning of such a log as its start position, or the whole old log is imported once it can be read.
/// </summary>
public sealed class UnreadableLogStartPositionTests
{
    private static readonly TimeSpan AnswerWindow = LogMount.AnswerLimit + TimeSpan.FromSeconds(10);

    private static readonly string UnreadableAnswer = LogsControllerRustFileOperationsTests.CompletedEvent(
        "\"linesProcessed\":0,\"filesProcessed\":1,\"bytesDeleted\":0,"
        + "\"sourceLineCounts\":{\"access.log\":0},\"sourceLinesSince\":{\"access.log\":0},"
        + "\"fileLineCounts\":{\"access.log\":0},\"filesWithErrors\":1,\"unreadableSources\":[\"access.log\"]");

    [Fact]
    public async Task AFirstStartWhoseLineCountFailsImportsNoOldLineAsync()
    {
        using LogsControllerRustFileOperationsTests.ControllerFixture fixture = await FirstInstallAsync();
        fixture.RustHelper.CountHandler = (_, _) =>
            throw new RustProcessException("log_service_manager", 1, "fixture failure", "count-lines");

        await AssertStaysPendingThenSeedsAsync(fixture);
    }

    [SupportedOSPlatform("linux")]
    [LinuxFact]
    public async Task AFirstStartWithAnUnreadableLogImportsNoOldLineAsync()
    {
        using LogsControllerRustFileOperationsTests.ControllerFixture fixture = await FirstInstallAsync();
        RustProcessHelper counting = AnswerCountsWith(fixture, UnreadableAnswer);
        fixture.RustHelper.CountHandler = (path, cancellationToken) =>
            counting.CountLogLinesAsync(path, cancellationToken: cancellationToken);

        await AssertStaysPendingThenSeedsAsync(fixture);
    }

    [Fact]
    public async Task AFirstStartWhoseLogFolderCannotBeListedStaysPendingAsync()
    {
        using LogsControllerRustFileOperationsTests.ControllerFixture fixture = await FirstInstallAsync();
        ResolvedDatasource alpha = fixture.Datasources.GetDatasource("alpha")!;
        // Every listing of a file as a folder is refused, on each system and for each user.
        string refusesListing = Path.Combine(fixture.OperationsPath, "refuses-listing");
        await File.WriteAllTextAsync(refusesListing, string.Empty, CancellationToken.None);
        alpha.ConfiguredLogPath = refusesListing;
        StalledLogMountLiveMonitorTests.MonitorRuns monitor = new(fixture);

        await monitor.RunStartupAsync().WaitAsync(AnswerWindow);
        await monitor.RunAsync().WaitAsync(AnswerWindow);

        Assert.True(
            fixture.State.IsLogSeedPending("alpha"),
            "a log folder that could not be listed was settled as one without logs, so its old lines are imported later");
        Assert.NotNull(fixture.State.GetLogIngestDiagnostics("alpha")?.MissingSourcesMessage);

        alpha.ConfiguredLogPath = fixture.AlphaLogPath;
        alpha.LogPath = fixture.AlphaLogPath;
        await AssertARestartSeedsAsync(fixture);
    }

    [SupportedOSPlatform("linux")]
    [LinuxTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartFromEndWithAnUnreadableLogMovesNoPositionAsync(bool everyDatasource)
    {
        using LogsControllerRustFileOperationsTests.ControllerFixture fixture = new();
        foreach (string name in new[] { "alpha", "beta" })
        {
            fixture.State.SetLogSourcePositions(name, new Dictionary<string, long> { ["access.log"] = 12 });
        }
        RustProcessHelper counting = AnswerCountsWith(fixture, UnreadableAnswer);
        fixture.RustHelper.CountHandler = (path, cancellationToken) => path == fixture.BetaLogPath
            ? counting.CountLogLinesAsync(path, cancellationToken: cancellationToken)
            : Task.FromResult(new LogLineCountResult(20, 1, new Dictionary<string, long> { ["access.log"] = 20 }));

        ServiceUnavailableException refusal = await Assert.ThrowsAsync<ServiceUnavailableException>(() => everyDatasource
            ? fixture.Controller.ResetLogPositionAsync(request: null)
            : fixture.Controller.ResetDatasourceLogPositionAsync("beta", request: null));

        Assert.Equal("errors.logs.countFailed", refusal.StageKey);
        Assert.Equal(12, fixture.State.GetLogSourcePositions("alpha")["access.log"]);
        Assert.Equal(12, fixture.State.GetLogSourcePositions("beta")["access.log"]);
        Assert.False(fixture.RepairOwner.IsLogResetRunning);
    }

    /// <summary>
    /// The folder above can hold the logs of another datasource, so an import that cannot open its own folder must
    /// end with the reason instead of reading there.
    /// </summary>
    [Theory]
    [InlineData(true, false, "errors.logs.directoryMissing")]
    [InlineData(true, true, "errors.logs.directoryMissing")]
    [InlineData(false, false, "signalr.logProcessing.failedForDatasourceWithError")]
    [InlineData(false, true, "signalr.logProcessing.failedForDatasourceWithError")]
    public async Task AnImportWhoseLogFolderCannotBeOpenedFailsWithItsReasonAsync(bool missing, bool batch, string reason)
    {
        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log"], false));
        string folder = run.Datasources.GetDatasources().Single(source => source.Name == "alpha").LogPath;
        await File.WriteAllTextAsync(
            Path.Combine(Path.GetDirectoryName(folder)!, "access.log"), "GET /other HTTP/1.1\n", CancellationToken.None);
        Directory.Delete(folder, recursive: true);
        if (!missing)
        {
            // Opening a file as a folder is refused on each system and for each user.
            await File.WriteAllTextAsync(folder, string.Empty, CancellationToken.None);
        }
        CapturingLogger<RustLogProcessorService> log = new();
        CacheScanGateHarness.SetField(run.LogProcessor, "_logger", log);

        bool succeeded = batch
            ? await run.LogProcessor.StartProcessingAsync()
            : await run.LogProcessor.StartProcessingAsync(folder, datasourceName: "alpha");

        Assert.False(succeeded);
        object? sent = await run.Notifications.WaitForAsync(SignalREvents.LogProcessingComplete, _ => true);
        SignalRNotifications.LogProcessingComplete completed = Assert.IsType<SignalRNotifications.LogProcessingComplete>(sent);
        Assert.Equal(OperationStatus.Failed, completed.Status);
        Assert.Equal(reason, completed.Message);
        Assert.Equal("alpha", completed.Context?["datasource"]);
        OperationInfo operation = run.Tracker.GetOperation(completed.OperationId!.Value)!;
        Assert.Equal(reason, operation.FailureReason?.StageKey);
        // An import writes this file before its child reads the first log.
        Assert.Empty(Directory.GetFiles(run.Root, "rust_positions_alpha.json", SearchOption.AllDirectories));
        if (!missing)
        {
            Assert.Contains(log.Entries, entry => entry.Exception?.InnerException is IOException);
        }
    }

    private static async Task<LogsControllerRustFileOperationsTests.ControllerFixture> FirstInstallAsync()
    {
        LogsControllerRustFileOperationsTests.ControllerFixture fixture = new(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 6)),
            CancellationToken.None);
        return fixture;
    }

    private static async Task AssertStaysPendingThenSeedsAsync(
        LogsControllerRustFileOperationsTests.ControllerFixture fixture)
    {
        // An import writes this file before its child starts.
        string startPositions = Path.Combine(fixture.OperationsPath, "rust_positions_alpha.json");
        StalledLogMountLiveMonitorTests.MonitorRuns monitor = new(fixture);

        await monitor.RunStartupAsync().WaitAsync(AnswerWindow);
        await File.AppendAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"), new string('x', 12_000) + "\n", CancellationToken.None);
        await monitor.RunAsync().WaitAsync(AnswerWindow);

        Assert.True(
            fixture.State.IsLogSeedPending("alpha"),
            "a log that could not be read was settled as one with 0 lines, so its old lines are imported later");
        Assert.False(File.Exists(startPositions), "an import of the whole old log began");
        Assert.Single(fixture.RustHelper.CountRequests);

        await AssertARestartSeedsAsync(fixture);
    }

    /// <summary>A new monitor over the same state reads the logs again, as a restart does.</summary>
    private static async Task AssertARestartSeedsAsync(LogsControllerRustFileOperationsTests.ControllerFixture fixture)
    {
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(7, 1, new Dictionary<string, long> { ["access.log"] = 7 })
            {
                SourceLinesSince = new Dictionary<string, long> { ["access.log"] = 1 }
            });

        await new StalledLogMountLiveMonitorTests.MonitorRuns(fixture).RunStartupAsync().WaitAsync(AnswerWindow);

        Assert.Equal(6, fixture.State.GetLogSourcePositions("alpha").GetValueOrDefault("access.log"));
        Assert.False(fixture.State.IsLogSeedPending("alpha"));
    }

    [SupportedOSPlatform("linux")]
    private static RustProcessHelper AnswerCountsWith(
        LogsControllerRustFileOperationsTests.ControllerFixture fixture, string answer) =>
        LogsControllerRustFileOperationsTests.WithLogManager(fixture, $"printf '%s\\n' '{answer}'\n");
}
