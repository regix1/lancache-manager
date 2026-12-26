using System.Globalization;
using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// At an install's first start the live monitor records the UTC moment it first tried to read the logs and sets each
/// datasource's log positions to the first record at or after that moment, so lines written while a slow log mount
/// hangs are imported once it answers while older log history is skipped.
/// </summary>
public sealed class FreshInstallSeedOnSlowLogMountTests
{
    /// <summary>One mount answer limit for the start's slow read, with room for the start around it.</summary>
    private static readonly TimeSpan AnswerWindow = LogMount.AnswerLimit + TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AFirstStartOnASlowLogMountStillSkipsTheLogHistoryAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 6)),
            CancellationToken.None);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(6, 1, new Dictionary<string, long> { ["access.log"] = 6 })
            {
                SourceLinesSince = new Dictionary<string, long> { ["access.log"] = 3 }
            });
        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);

        // The listing of alpha's logs is held on the mount, so the start's read of the mount answers late.
        using var mountAnswers = new ManualResetEventSlim();
        Thread slowListing = StalledLogMountRouteTests.HoldRefreshLock(
            fixture.Datasources.GetDatasource("alpha")!,
            mountAnswers);
        DateTime beforeHangEnded;
        Task start = Task.Run(monitor.RunStartupAsync);
        try
        {
            await Task.WhenAny(start, Task.Delay(AnswerWindow));
            beforeHangEnded = DateTime.UtcNow;
        }
        finally
        {
            mountAnswers.Set();
            slowListing.Join();
        }

        await Record.ExceptionAsync(() => start.WaitAsync(AnswerWindow));
        Exception? lastTick = await TickOnceTheMountAnswersAsync(monitor);

        DateTime? storedMoment = fixture.State.GetSeedPendingSinceUtc();
        Assert.NotNull(storedMoment);
        Assert.True(storedMoment.Value <= beforeHangEnded,
            $"stored moment {storedMoment.Value:O} should not be later than before the hang ended ({beforeHangEnded:O})");
        Assert.Equal([storedMoment], fixture.RustHelper.CountSinceUtc);

        IReadOnlyDictionary<string, long> positions = fixture.State.GetLogSourcePositions("alpha");
        Assert.True(
            positions.GetValueOrDefault("access.log") == 3,
            "after a fresh install's first start on a log mount that answered after its "
            + $"{LogMount.AnswerLimit.TotalSeconds:0} s limit (start {start.Status}), and a run of the monitor's schedule once"
            + $" the mount answered ({lastTick?.GetType().Name ?? "ended"}), alpha's saved log positions are"
            + $" [{string.Join(", ", positions.Select(position => $"{position.Key}={position.Value}"))}] instead of"
            + " access.log=3");
    }

    [Fact]
    public async Task ARestartDuringASlowMountKeepsTheFirstStartMomentAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 6)),
            CancellationToken.None);

        int countCall = 0;
        fixture.RustHelper.CountHandler = (_, _) =>
        {
            countCall++;
            if (countCall == 1)
            {
                throw new ServiceUnavailableException("stalled during count");
            }
            return Task.FromResult(
                new LogLineCountResult(6, 1, new Dictionary<string, long> { ["access.log"] = 6 })
                {
                    SourceLinesSince = new Dictionary<string, long> { ["access.log"] = 3 }
                });
        };

        var monitor1 = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);
        using var mountAnswers = new ManualResetEventSlim();
        Thread slowListing = StalledLogMountRouteTests.HoldRefreshLock(
            fixture.Datasources.GetDatasource("alpha")!,
            mountAnswers);
        Task start = Task.Run(monitor1.RunStartupAsync);
        try
        {
            await Task.WhenAny(start, Task.Delay(AnswerWindow));
        }
        finally
        {
            mountAnswers.Set();
            slowListing.Join();
        }

        await Record.ExceptionAsync(() => start.WaitAsync(AnswerWindow));
        await TickOnceTheMountAnswersAsync(monitor1);

        DateTime? firstMoment = fixture.State.GetSeedPendingSinceUtc();
        Assert.NotNull(firstMoment);
        Assert.True(fixture.State.IsLogSeedPending("alpha"));
        Assert.Equal([firstMoment], fixture.RustHelper.CountSinceUtc);

        fixture.State.SetHasProcessedLogs(true);
        StateService restartedState = StateTestMethods.CreateStateService(Path.GetDirectoryName(fixture.AlphaLogPath)!);
        Assert.True(restartedState.HasProcessedLogs());
        Assert.Equal(firstMoment, restartedState.GetSeedPendingSinceUtc());

        var monitor2 = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture, restartedState, NullLogger<LiveLogMonitorService>.Instance);
        await monitor2.RunStartupAsync().WaitAsync(AnswerWindow);

        Assert.Equal(firstMoment, restartedState.GetSeedPendingSinceUtc());
        Assert.Equal([firstMoment, firstMoment], fixture.RustHelper.CountSinceUtc);
        Assert.Equal(3, restartedState.GetLogSourcePositions("alpha").GetValueOrDefault("access.log"));

        string stateJson = await File.ReadAllTextAsync(
            Path.Combine(fixture.PathResolver.GetStateDirectory(), "state.json"),
            CancellationToken.None);
        using JsonDocument doc = JsonDocument.Parse(stateJson);
        DateTime fileMoment = doc.RootElement
            .GetProperty("LogProcessing")
            .GetProperty("SeedPendingSinceUtc")
            .GetDateTime();
        Assert.Equal(firstMoment.Value, fileMoment.ToUniversalTime());
    }

    [Fact]
    public async Task ASourceWithNoRecordSinceFirstStartStartsAtEndAndLogsAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("a\n", 6)),
            CancellationToken.None);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "steam-access.log"),
            string.Concat(Enumerable.Repeat("s\n", 5)),
            CancellationToken.None);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(
                11,
                2,
                new Dictionary<string, long>
                {
                    ["access.log"] = 6,
                    ["steam-access.log"] = 5
                })
            {
                SourceLinesSince = new Dictionary<string, long>
                {
                    ["steam-access.log"] = 2
                }
            });

        var logger = new CapturingLogger<LiveLogMonitorService>();
        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture, fixture.State, logger);
        await monitor.RunStartupAsync().WaitAsync(AnswerWindow);

        IReadOnlyDictionary<string, long> positions = fixture.State.GetLogSourcePositions("alpha");
        Assert.Equal(6, positions.GetValueOrDefault("access.log"));
        Assert.Equal(3, positions.GetValueOrDefault("steam-access.log"));

        string momentText = fixture.State.GetSeedPendingSinceUtc()!.Value.ToString("O", CultureInfo.InvariantCulture);
        Assert.Contains(
            logger.Entries,
            entry => entry.Level == LogLevel.Information
                && entry.Message.Contains("alpha", StringComparison.Ordinal)
                && entry.Message.Contains("access.log", StringComparison.Ordinal)
                && entry.Message.Contains(momentText, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnInstallWithSavedPositionsNeverCountsOnASlowMountAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        fixture.State.SetHasProcessedLogs(true);
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 4 });
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 6)),
            CancellationToken.None);

        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);
        using var mountAnswers = new ManualResetEventSlim();
        Thread slowListing = StalledLogMountRouteTests.HoldRefreshLock(
            fixture.Datasources.GetDatasource("alpha")!,
            mountAnswers);
        Task start = Task.Run(monitor.RunStartupAsync);
        try
        {
            await Task.WhenAny(start, Task.Delay(AnswerWindow));
        }
        finally
        {
            mountAnswers.Set();
            slowListing.Join();
        }

        await Record.ExceptionAsync(() => start.WaitAsync(AnswerWindow));
        await TickOnceTheMountAnswersAsync(monitor);

        Assert.Equal(4, fixture.State.GetLogSourcePositions("alpha").GetValueOrDefault("access.log"));
        Assert.Empty(fixture.RustHelper.CountRequests);
    }

    [Fact]
    public async Task AFirstStartWhoseStateFileCannotBeWrittenImportsNoOldLogLineAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        string alphaLog = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(alphaLog, string.Concat(Enumerable.Repeat("x\n", 6)), CancellationToken.None);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(7, 1, new Dictionary<string, long> { ["access.log"] = 7 })
            {
                SourceLinesSince = new Dictionary<string, long> { ["access.log"] = 1 }
            });
        // An import writes this file before its child starts.
        string startPositions = Path.Combine(fixture.OperationsPath, "rust_positions_alpha.json");
        var state = (LogsControllerRustFileOperationsTests.WriteFailingStateService)fixture.State;
        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);

        state.FailWrites = true;
        DateTime beforeStart = DateTime.UtcNow;
        await monitor.RunStartupAsync().WaitAsync(AnswerWindow);
        DateTime afterStart = DateTime.UtcNow;
        await File.AppendAllTextAsync(alphaLog, new string('x', 12_000) + "\n", CancellationToken.None);

        Exception? firstLook = await Record.ExceptionAsync(() => monitor.RunAsync().WaitAsync(AnswerWindow));
        Exception? secondLook = await Record.ExceptionAsync(() => monitor.RunAsync().WaitAsync(AnswerWindow));
        Assert.True(
            !File.Exists(startPositions),
            "an import of the whole log history began although the first start's list of datasources was never saved: "
            + (File.Exists(startPositions) ? await File.ReadAllTextAsync(startPositions, CancellationToken.None) : string.Empty));
        Assert.IsType<ServiceUnavailableException>(firstLook);
        Assert.IsType<ServiceUnavailableException>(secondLook);
        Assert.Empty(fixture.RustHelper.CountRequests);

        state.FailWrites = false;
        await monitor.RunAsync().WaitAsync(AnswerWindow);

        DateTime? storedMoment = state.GetSeedPendingSinceUtc();
        Assert.NotNull(storedMoment);
        Assert.InRange(storedMoment.Value, beforeStart, afterStart);
        Assert.Equal([storedMoment], fixture.RustHelper.CountSinceUtc);
        Assert.Equal(6, state.GetLogSourcePositions("alpha").GetValueOrDefault("access.log"));

        await monitor.RunAsync().WaitAsync(AnswerWindow);
        Assert.Equal(6, await RemovalInTheRetryMinuteTests.ReadImportStartAsync(startPositions));
    }

    [Fact]
    public async Task AnInstallThatProcessedLogsGoesOnWhenTheListCannotBeSavedAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        fixture.State.SetHasProcessedLogs(true);
        string alphaLog = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(alphaLog, "x\n", CancellationToken.None);
        var state = (LogsControllerRustFileOperationsTests.WriteFailingStateService)fixture.State;
        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);

        state.FailWrites = true;
        await monitor.RunStartupAsync().WaitAsync(AnswerWindow);
        await File.AppendAllTextAsync(alphaLog, new string('x', 12_000) + "\n", CancellationToken.None);
        await monitor.RunAsync().WaitAsync(AnswerWindow);

        Assert.True(File.Exists(Path.Combine(fixture.OperationsPath, "rust_positions_alpha.json")));
        Assert.Empty(fixture.RustHelper.CountRequests);
    }

    /// <summary>
    /// Version 1.10.7 stored the datasources still to count and no start moment. The first start of this version is
    /// that moment. When it cannot be saved then, the next look saves it before it waits for a log that a removal holds.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AListStoredWithoutAMomentIsCountedFromTheFirstStartAfterTheUpgradeAsync(bool firstSaveFails)
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        fixture.State.SetHasProcessedLogs(true);
        fixture.State.UpdateState(stored => stored.LogProcessing.SeedPendingDatasources = new HashSet<string> { "alpha" });
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 6)),
            CancellationToken.None);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(6, 1, new Dictionary<string, long> { ["access.log"] = 6 })
            {
                SourceLinesSince = new Dictionary<string, long> { ["access.log"] = 2 }
            });
        var state = (LogsControllerRustFileOperationsTests.WriteFailingStateService)fixture.State;
        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);

        state.FailWrites = firstSaveFails;
        DateTime beforeStart = DateTime.UtcNow;
        await monitor.RunStartupAsync().WaitAsync(AnswerWindow);
        DateTime afterStart = DateTime.UtcNow;
        state.FailWrites = false;

        string root = Path.GetDirectoryName(fixture.AlphaLogPath)!;
        if (firstSaveFails)
        {
            Assert.Null(StateTestMethods.CreateStateService(root).GetSeedPendingSinceUtc());
            Assert.Empty(fixture.RustHelper.CountRequests);
            DatasourceFoundAtALaterStartTests.EndTheRetryWait(monitor);
            Task look;
            await using (await fixture.RepairOwner.LockLogFilesAsync(
                null, OperationType.LogRemoval, LogFileLockKind.Rewrite, CancellationToken.None))
            {
                look = monitor.RunAsync();
                await OperationRepairTests.WaitForAsync(
                    () => look.IsCompleted || state.GetSeedPendingSinceUtc() != null);
                Assert.False(look.IsCompleted, "the look did not wait for the log");
                Assert.NotNull(StateTestMethods.CreateStateService(root).GetSeedPendingSinceUtc());
                Assert.Empty(fixture.RustHelper.CountRequests);
            }
            await look.WaitAsync(AnswerWindow);
        }

        DateTime? storedMoment = StateTestMethods.CreateStateService(root).GetSeedPendingSinceUtc();
        Assert.NotNull(storedMoment);
        Assert.InRange(storedMoment.Value, beforeStart, afterStart);
        Assert.Equal([storedMoment], fixture.RustHelper.CountSinceUtc);
        Assert.Equal(4, state.GetLogSourcePositions("alpha").GetValueOrDefault("access.log"));
    }

    [Fact]
    public async Task ALookWithNoDatasourceStoresNoListAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        CacheScanGateHarness.SetField(fixture.Datasources, "_datasources", new List<ResolvedDatasource>());
        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);

        await monitor.RunStartupAsync().WaitAsync(AnswerWindow);
        await monitor.RunAsync().WaitAsync(AnswerWindow);

        Assert.Null(fixture.State.GetState().LogProcessing.SeedPendingDatasources);
    }

    /// <summary>
    /// Runs the monitor's schedule the way its one-second ticks do: a run that still finds the start's late read on the
    /// mount ends with the mount's reason, and the next run reads again. Returns how the last run ended.
    /// </summary>
    private static async Task<Exception?> TickOnceTheMountAnswersAsync(StalledLogMountLiveMonitorTests.MonitorRuns monitor)
    {
        DateTime deadline = DateTime.UtcNow + AnswerWindow;
        while (true)
        {
            // RunAsync takes no token; WaitAsync bounds the test's wait
            Exception? ended = await Record.ExceptionAsync(() => monitor.RunAsync().WaitAsync(AnswerWindow, CancellationToken.None));
            if (ended is not ServiceUnavailableException || DateTime.UtcNow >= deadline)
            {
                return ended;
            }

            await Task.Delay(100, CancellationToken.None);
        }
    }
}
