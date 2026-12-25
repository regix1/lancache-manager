using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class LogsControllerRustFileOperationsTests
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ResetToBeginning_IsStateOnlyAndDoesNotLaunchRustAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogPosition("alpha", 17);
        fixture.State.SetLogTotalLines("alpha", 41);
        fixture.WriteResume("alpha", "alpha-resume");
        fixture.WriteResume("beta", "beta-resume");

        var result = await fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha",
            new UpdateLogPositionRequest { Position = 0 });

        var response = Assert.IsType<LogPositionResponse>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(0, response.Position);
        Assert.Equal(0, fixture.State.GetLogPosition("alpha"));
        Assert.Equal(41, fixture.State.GetLogTotalLines("alpha"));
        Assert.Empty(fixture.RustHelper.CountRequests);
        Assert.False(File.Exists(fixture.ResumePath("alpha")));
        Assert.True(File.Exists(fixture.ResumePath("beta")));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    public async Task Reset_DuringAnUnmappedRemovalIsRefusedAndChangesNothingAsync(long position)
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogPosition("alpha", 17);
        fixture.RepairOwner.SetUnmappedRemovalRunning(true);

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha",
            new UpdateLogPositionRequest { Position = position }));

        Assert.Equal("errors.logs.unmappedRemovalRunning", refusal.StageKey);
        Assert.Equal(17, fixture.State.GetLogPosition("alpha"));
        Assert.Empty(fixture.RustHelper.CountRequests);
    }

    [Fact]
    public async Task DeleteLogFile_DuringAnUnmappedRemovalIsRefusedAndDeletesNothingAsync()
    {
        using var fixture = new ControllerFixture();
        var logPath = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(logPath, "sixsix");
        fixture.State.SetLogPosition("alpha", 9);
        fixture.RepairOwner.SetUnmappedRemovalRunning(true);

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => fixture.Controller.DeleteLogFileAsync("alpha"));

        Assert.Equal("errors.logs.unmappedRemovalRunning", refusal.StageKey);
        Assert.True(File.Exists(logPath));
        Assert.Empty(fixture.RustHelper.DeleteRequests);
        Assert.Equal(9, fixture.State.GetLogPosition("alpha"));
    }

    // A reset keeps every saved series: each one it finds goes to 0, and a series moved away keeps
    // its position, so it still reads as missing and the unmapped removal stays refused, also after
    // a restart.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResetToBeginning_KeepsTheSavedPositionOfAMissingSeriesAsync(bool oneDatasource)
    {
        using var fixture = new ControllerFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "line\n");
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long>
        {
            ["access.log"] = 9,
            ["steam-access.log"] = 5
        });
        var reset = new UpdateLogPositionRequest { Position = 0 };

        var result = oneDatasource
            ? await fixture.Controller.ResetDatasourceLogPositionAsync("alpha", reset)
            : await fixture.Controller.ResetLogPositionAsync(reset);

        Assert.IsType<OkObjectResult>(result);
        var kept = new Dictionary<string, long> { ["steam-access.log"] = 5, ["access.log"] = 0 };
        Assert.Equal(kept, fixture.State.GetLogSourcePositions("alpha"));
        Assert.Equal(0, fixture.State.GetLogPosition("alpha"));
        var restarted = StateTestMethods.CreateStateService(Path.GetDirectoryName(fixture.AlphaLogPath)!);
        Assert.Equal(kept, restarted.GetLogSourcePositions("alpha"));
    }

    [Fact]
    public async Task ResetToEnd_KeepsTheSavedPositionOfAMissingSeriesAsync()
    {
        using var fixture = new ControllerFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "line\n");
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long>
        {
            ["access.log"] = 9,
            ["steam-access.log"] = 5
        });
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(3, 1, new Dictionary<string, long> { ["access.log"] = 3 }));

        var result = await fixture.Controller.ResetDatasourceLogPositionAsync("alpha", request: null);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(
            new Dictionary<string, long> { ["access.log"] = 3, ["steam-access.log"] = 5 },
            fixture.State.GetLogSourcePositions("alpha"));
    }

    // Delete Log File is the way a person clears a series they removed on purpose.
    [Fact]
    public async Task DeleteLogFile_ClearsTheSavedPositionOfAMissingSeriesAsync()
    {
        using var fixture = new ControllerFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "sixsix");
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long>
        {
            ["access.log"] = 1,
            ["steam-access.log"] = 5
        });
        fixture.RustHelper.DeleteHandler = (path, _) =>
        {
            var bytes = new FileInfo(path).Length;
            File.Delete(path);
            return Task.FromResult(new LogFileDeletionResult(bytes));
        };

        Assert.IsType<OkObjectResult>(await fixture.Controller.DeleteLogFileAsync("alpha"));

        Assert.Empty(RustLogProcessorService.MissingSeriesPositions(
            fixture.State.GetLogSourcePositions("alpha"), []));
    }

    // Two resets waiting behind one step: the second is refused at once, so the first is never
    // reported done and then overwritten. One reset runs at a time across every datasource, and
    // the refusal names the reset that runs, not log processing.
    [Theory]
    [InlineData(1L, 0L, 9L, "alpha")]
    [InlineData(0L, 1L, 0L, "alpha")]
    [InlineData(1L, 0L, 9L, "beta")]
    [InlineData(1L, 1L, 9L, "all")]
    public async Task ASecondResetWhileOneWaitsBehindAStepIsRefusedAsync(
        long firstPosition,
        long secondPosition,
        long finalPosition,
        string secondTarget)
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogPosition("alpha", 7);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(9, 1, new Dictionary<string, long> { ["access.log"] = 9 }));
        var step = await HoldStepAsync(fixture);

        var first = fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha", new UpdateLogPositionRequest { Position = firstPosition });
        Assert.False(first.IsCompleted);
        var secondRequest = new UpdateLogPositionRequest { Position = secondPosition };
        var second = await (secondTarget == "all"
            ? fixture.Controller.ResetLogPositionAsync(secondRequest)
            : fixture.Controller.ResetDatasourceLogPositionAsync(secondTarget, secondRequest)).WaitAsync(_wait);

        var refusal = Assert.IsType<ErrorResponse>(Assert.IsType<ConflictObjectResult>(second).Value);
        Assert.Equal("errors.logs.resetRunning", refusal.StageKey);
        await step.DisposeAsync();
        Assert.IsType<OkObjectResult>(await first.WaitAsync(_wait));
        Assert.Equal(finalPosition, fixture.State.GetLogPosition("alpha"));
    }

    // Each way a reset ends frees the next one: done, refused, failed, done after waiting for a step.
    [Theory]
    [InlineData("done")]
    [InlineData("refused")]
    [InlineData("failed")]
    [InlineData("doneAfterWaiting")]
    [InlineData("removalStarted")]
    public async Task AResetThatEndedLetsTheNextOneRunAsync(string ending)
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogPosition("alpha", 7);
        var toEnd = new UpdateLogPositionRequest { Position = 1 };
        switch (ending)
        {
            case "done":
                fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
                    new LogLineCountResult(9, 1, new Dictionary<string, long> { ["access.log"] = 9 }));
                Assert.IsType<OkObjectResult>(await fixture.Controller.ResetDatasourceLogPositionAsync("alpha", toEnd));
                break;
            case "refused":
                SetRunFlag(fixture.Processor, true);
                await using (await LogFileLockTests.LockAsync(fixture.RepairOwner, LogFileLockKind.Ingest))
                {
                    Assert.IsType<ConflictObjectResult>(await fixture.Controller.ResetDatasourceLogPositionAsync("alpha", toEnd));
                }
                SetRunFlag(fixture.Processor, false);
                break;
            case "failed":
                fixture.RustHelper.CountHandler = (_, _) =>
                    throw new RustProcessException("log_service_manager", 1, "fixture failure", "count-lines");
                await Assert.ThrowsAsync<ServiceUnavailableException>(
                    () => fixture.Controller.ResetDatasourceLogPositionAsync("alpha", toEnd));
                break;
            case "doneAfterWaiting":
                // A person who leaves while the reset waits for a step does not stop it; it runs once the step ends.
                fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
                    new LogLineCountResult(9, 1, new Dictionary<string, long> { ["access.log"] = 9 }));
                var step = await HoldStepAsync(fixture);
                var waiting = fixture.Controller.ResetDatasourceLogPositionAsync("alpha", toEnd);
                await step.DisposeAsync();
                Assert.IsType<OkObjectResult>(await waiting.WaitAsync(_wait));
                break;
            default:
                // An unmapped removal that starts while the reset waits refuses it at the log lock.
                var held = await HoldStepAsync(fixture);
                var behindStep = fixture.Controller.ResetDatasourceLogPositionAsync(
                    "alpha", new UpdateLogPositionRequest { Position = 0 });
                fixture.RepairOwner.SetUnmappedRemovalRunning(true);
                await held.DisposeAsync();
                await Assert.ThrowsAsync<ConflictException>(() => behindStep.WaitAsync(_wait));
                fixture.RepairOwner.SetUnmappedRemovalRunning(false);
                break;
        }

        Assert.IsType<OkObjectResult>(await fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha", new UpdateLogPositionRequest { Position = 0 }));
        Assert.Equal(0, fixture.State.GetLogPosition("alpha"));
    }

    // Refused like the other log actions, not parked in the queue behind the removal.
    [Fact]
    public async Task RemoveServiceLogs_DuringAnUnmappedRemovalIsRefusedAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.RepairOwner.SetUnmappedRemovalRunning(true);

        var refusal = await Assert.ThrowsAsync<ConflictException>(
            () => fixture.Controller.RemoveServiceLogsFromDatasourceAsync("alpha", "steam"));

        Assert.Equal("errors.logs.unmappedRemovalRunning", refusal.StageKey);
    }

    [Fact]
    public async Task ReadOnlyLogs_AreRefusedWithTheirStageKeyAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.Datasources.GetDatasource("alpha")!.LogsWriteAccess = DirectoryWriteAccess.ReadOnlyMount;

        var removal = Assert.IsType<BadRequestObjectResult>(
            await fixture.Controller.RemoveServiceLogsFromDatasourceAsync("alpha", "steam"));
        var delete = Assert.IsType<BadRequestObjectResult>(
            await fixture.Controller.DeleteLogFileAsync("alpha"));

        foreach (var refused in new[] { removal, delete })
        {
            var error = Assert.IsType<ErrorResponse>(refused.Value);
            Assert.Equal("errors.logs.directoryReadOnly", error.StageKey);
            Assert.Equal("alpha", error.Context!["datasource"]);
        }
    }

    [Fact]
    public async Task ResetAllToBeginning_IsStateOnlyForEveryDatasourceAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogPosition("alpha", 17);
        fixture.State.SetLogPosition("beta", 19);
        fixture.WriteResume("alpha", "alpha-resume");
        fixture.WriteResume("beta", "beta-resume");

        var result = await fixture.Controller.ResetLogPositionAsync(
            new UpdateLogPositionRequest { Position = 0 });

        var response = Assert.IsType<LogPositionResponse>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(0, response.Position);
        Assert.Equal(0, fixture.State.GetLogPosition("alpha"));
        Assert.Equal(0, fixture.State.GetLogPosition("beta"));
        Assert.Empty(fixture.RustHelper.CountRequests);
        Assert.False(File.Exists(fixture.ResumePath("alpha")));
        Assert.False(File.Exists(fixture.ResumePath("beta")));
    }

    [Fact]
    public async Task ResetToEnd_CountsEachDatasourceOnceAndReturnsAggregateAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.WriteResume("alpha", "alpha-resume");
        fixture.WriteResume("beta", "beta-resume");
        fixture.RustHelper.CountHandler = (path, _) => Task.FromResult(
            new LogLineCountResult(path == fixture.AlphaLogPath ? 3 : 5, 1, new Dictionary<string, long>()));

        var result = await fixture.Controller.ResetLogPositionAsync(request: null);

        var response = Assert.IsType<LogPositionResponse>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(8, response.Position);
        Assert.Equal(3, fixture.State.GetLogPosition("alpha"));
        Assert.Equal(3, fixture.State.GetLogTotalLines("alpha"));
        Assert.Equal(5, fixture.State.GetLogPosition("beta"));
        Assert.Equal(5, fixture.State.GetLogTotalLines("beta"));
        Assert.Equal(new[] { fixture.AlphaLogPath, fixture.BetaLogPath }, fixture.RustHelper.CountRequests);
        Assert.False(File.Exists(fixture.ResumePath("alpha")));
        Assert.False(File.Exists(fixture.ResumePath("beta")));
    }

    [Fact]
    public async Task ResetToEnd_RustFailureDoesNotOverwriteDatasourceStateAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogPosition("alpha", 12);
        fixture.State.SetLogTotalLines("alpha", 13);
        fixture.WriteResume("alpha", "alpha-resume");
        fixture.RustHelper.CountHandler = (_, _) =>
            throw new RustProcessException("log_service_manager", 1, "fixture failure", "count-lines");

        await LogCountOrListingFailedTests.AssertRefusedAsync(() =>
            fixture.Controller.ResetDatasourceLogPositionAsync("alpha", request: null));

        Assert.Equal(12, fixture.State.GetLogPosition("alpha"));
        Assert.Equal(13, fixture.State.GetLogTotalLines("alpha"));
        Assert.True(File.Exists(fixture.ResumePath("alpha")));
    }

    // Every datasource is counted before any is written, so a count that fails on a later
    // datasource leaves the earlier one where it was.
    [Fact]
    public async Task ResetAllToEnd_ACountThatFailsOnALaterDatasourceMovesNoDatasourceAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 1 });
        fixture.State.SetLogPosition("alpha", 1);
        fixture.State.SetLogPosition("beta", 30);
        fixture.State.SetLogTotalLines("beta", 31);
        fixture.WriteResume("alpha", "alpha-resume");
        fixture.WriteResume("beta", "beta-resume");
        fixture.RustHelper.CountHandler = (path, _) => path == fixture.BetaLogPath
            ? throw new RustProcessException("log_service_manager", 1, "fixture failure", "count-lines")
            : Task.FromResult(new LogLineCountResult(3, 1, new Dictionary<string, long> { ["access.log"] = 3 }));

        await LogCountOrListingFailedTests.AssertRefusedAsync(() =>
            fixture.Controller.ResetLogPositionAsync(request: null));

        Assert.Equal(
            new Dictionary<string, long> { ["access.log"] = 1 },
            fixture.State.GetLogSourcePositions("alpha"));
        Assert.Equal(1, fixture.State.GetLogPosition("alpha"));
        Assert.Equal(30, fixture.State.GetLogPosition("beta"));
        Assert.Equal(31, fixture.State.GetLogTotalLines("beta"));
        Assert.True(File.Exists(fixture.ResumePath("alpha")));
        Assert.True(File.Exists(fixture.ResumePath("beta")));
    }

    // An empty series gets no key, so its file going away later does not read as a missing
    // series. A missing series saved at 0 keeps its key.
    [Fact]
    public async Task ResetToEnd_StoresNoKeyForAnEmptySeriesAndKeepsAMissingSeriesSavedAtZeroAsync()
    {
        using var fixture = new ControllerFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "line\n");
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["steam-access.log"] = 0 });
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(new LogLineCountResult(
            3,
            2,
            new Dictionary<string, long> { ["access.log"] = 3, ["epic-access.log"] = 0 }));

        var result = await fixture.Controller.ResetDatasourceLogPositionAsync("alpha", request: null);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(
            new Dictionary<string, long> { ["access.log"] = 3, ["steam-access.log"] = 0 },
            fixture.State.GetLogSourcePositions("alpha"));
    }

    [Fact]
    public async Task ResetToEnd_ACanceledCountDoesNotPersistFallbackZeroAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogPosition("alpha", 21);
        fixture.State.SetLogTotalLines("alpha", 22);
        fixture.WriteResume("alpha", "alpha-resume");
        // The count child ends canceled (for example by shutdown) before it reports any lines.
        fixture.RustHelper.CountHandler = (_, _) => throw new OperationCanceledException();

        Task<IActionResult> reset = fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha",
            request: null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reset.WaitAsync(_wait));
        Assert.NotEmpty(fixture.RustHelper.CountRequests);
        Assert.Equal(21, fixture.State.GetLogPosition("alpha"));
        Assert.Equal(22, fixture.State.GetLogTotalLines("alpha"));
        Assert.True(File.Exists(fixture.ResumePath("alpha")));
    }

    [Fact]
    public async Task ResetToEnd_HoldsProcessingGateWhileCountRunsAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogPosition("alpha", 7);
        fixture.WriteResume("alpha", "alpha-resume");
        var countStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.RustHelper.CountHandler = async (path, _) =>
        {
            countStarted.TrySetResult(true);
            await releaseCount.Task;
            return new LogLineCountResult(
                7,
                1,
                new Dictionary<string, long> { ["access.log"] = 7 });
        };

        var reset = fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha",
            new UpdateLogPositionRequest { Position = 1 });
        await countStarted.Task;

        Assert.False(fixture.Processor.IsProcessing);
        OperationInfo activeRun = Assert.Single(fixture.Tracker.GetActiveOperations());
        Assert.Equal(OperationType.LogProcessing, activeRun.Type);
        Assert.Equal(NotificationMode.Hidden, activeRun.Notice?.Mode);
        var conflict = await fixture.Checker.CheckAsync(
            OperationType.LogProcessing,
            ConflictScope.Bulk(),
            CancellationToken.None);
        Assert.NotNull(conflict);
        Assert.Equal(nameof(OperationType.LogProcessing), conflict!.ActiveOperationType);

        releaseCount.TrySetResult(true);
        var result = await reset;

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(7, fixture.State.GetLogPosition("alpha"));
        Assert.False(File.Exists(fixture.ResumePath("alpha")));
        Assert.False(fixture.Processor.IsProcessing);
        Assert.Empty(fixture.Tracker.GetActiveOperations());
    }

    [Fact]
    public void ResetToEndRun_DoesNotTouchRunningPassFlag()
    {
        using var fixture = new ControllerFixture();
        Guid runId = fixture.Processor.BeginResetToEndRun();
        Assert.False(fixture.Processor.IsProcessing);
        Assert.Single(fixture.Tracker.GetActiveOperations());

        SetRunFlag(fixture.Processor, true);
        fixture.Processor.EndResetToEndRun(runId);

        Assert.True(fixture.Processor.IsProcessing);
        Assert.Empty(fixture.Tracker.GetActiveOperations());
        SetRunFlag(fixture.Processor, false);
    }

    [Fact]
    public async Task ResetToEnd_ActiveLogProcessingConflictDoesNotCountAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.Tracker.RegisterOperation(
            OperationType.LogProcessing,
            "Existing log processing",
            new CancellationTokenSource());
        await using LogFileLock import = await LogFileLockTests.LockAsync(fixture.RepairOwner, LogFileLockKind.Ingest);

        var result = await fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha",
            new UpdateLogPositionRequest { Position = 1 });

        var refusal = Assert.IsType<ErrorResponse>(Assert.IsType<ConflictObjectResult>(result).Value);
        Assert.Equal("errors.logs.processingActive", refusal.StageKey);
        Assert.Empty(fixture.RustHelper.CountRequests);
    }

    [Theory]
    [InlineData(OperationType.DownloadHistoryUpgrade, false)]
    [InlineData(OperationType.DownloadHistoryUpgrade, true)]
    [InlineData(OperationType.CacheSizeScan, false)]
    [InlineData(OperationType.CacheSizeScan, true)]
    public async Task ResetToEnd_RunsBesideAJobThatIsNotLogProcessingAsync(OperationType activeType, bool resetAll)
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogPosition("alpha", 17);
        fixture.State.SetLogPosition("beta", 19);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(3, 1, new Dictionary<string, long>()));
        fixture.Tracker.RegisterOperation(activeType, "Other job", new CancellationTokenSource());

        var result = resetAll
            ? await fixture.Controller.ResetLogPositionAsync(request: null)
            : await fixture.Controller.ResetDatasourceLogPositionAsync("alpha", request: null);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(3, fixture.State.GetLogPosition("alpha"));
        Assert.Equal(resetAll ? 3 : 19, fixture.State.GetLogPosition("beta"));
    }

    [Fact]
    public async Task ResetToEnd_WaitsForAStepThenHoldsTheLogsWhileItCountsAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogPosition("alpha", 7);
        fixture.RustHelper.CountHandler = async (_, cancellationToken) =>
        {
            // Counting outside the lock would let a step lower positions that this write then undoes.
            await fixture.RepairOwner.WaitForLogStepAsync(active: true, cancellationToken)
                // WaitForLogStepAsync already takes the token; WaitAsync adds the test's time limit
                .WaitAsync(_wait, cancellationToken);
            return new LogLineCountResult(9, 1, new Dictionary<string, long> { ["access.log"] = 9 });
        };
        var step = await HoldStepAsync(fixture);

        var reset = fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha",
            new UpdateLogPositionRequest { Position = 1 });
        Assert.False(reset.IsCompleted);
        Assert.Empty(fixture.RustHelper.CountRequests);

        await step.DisposeAsync();
        Assert.IsType<OkObjectResult>(await reset.WaitAsync(_wait));
        Assert.Equal(9, fixture.State.GetLogPosition("alpha"));
        Assert.False(fixture.Processor.IsProcessing);
        await fixture.RepairOwner.WaitForLogStepAsync(active: false, CancellationToken.None).WaitAsync(_wait);
    }

    [Theory]
    [InlineData(0L, 0L)]
    [InlineData(1L, 9L)]
    public async Task Reset_GoesBeforeTheImportThatWaitsBehindTheSameStepAsync(long requested, long stored)
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogPosition("alpha", 7);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(9, 1, new Dictionary<string, long> { ["access.log"] = 9 }));
        var step = await HoldStepAsync(fixture);
        // A manual import that started during the step has set IsProcessing and waits at the lock.
        SetRunFlag(fixture.Processor, true);
        Task<LogFileLock> pass = LogFileLockTests.LockAsync(fixture.RepairOwner, LogFileLockKind.Ingest);

        var reset = fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha",
            new UpdateLogPositionRequest { Position = requested });
        Assert.False(reset.IsCompleted);

        await step.DisposeAsync();
        await using var passLock = await pass.WaitAsync(_wait);
        // The import reads its start position once it holds the logs, so this is the one it starts from.
        Assert.Equal(stored, fixture.State.GetLogPosition("alpha"));
        Assert.IsType<OkObjectResult>(await reset.WaitAsync(_wait));
        SetRunFlag(fixture.Processor, false);
    }

    [Fact]
    public async Task ResetToEnd_WaitingForTheLogsFinishesAndLeavesProcessingFreeAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogPosition("alpha", 7);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(9, 1, new Dictionary<string, long> { ["access.log"] = 9 }));
        // A step that holds the logs still waits for the running speed tracker child to exit.
        Assert.True(fixture.RepairOwner.TryBeginSpeedTrackerRun());

        var reset = fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha",
            new UpdateLogPositionRequest { Position = 1 });
        await fixture.RepairOwner.WaitForLogStepAsync(active: true, CancellationToken.None).WaitAsync(_wait);
        Assert.False(fixture.Processor.IsProcessing);
        Assert.Empty(fixture.Tracker.GetActiveOperations());

        // A person who leaves now does not stop the reset; it finishes once the child exits.
        fixture.RepairOwner.EndSpeedTrackerRun();
        Assert.IsType<OkObjectResult>(await reset.WaitAsync(_wait));

        Assert.False(fixture.Processor.IsProcessing);
        Assert.Empty(fixture.Tracker.GetActiveOperations());
        Assert.Equal(9, fixture.State.GetLogPosition("alpha"));
        await fixture.RepairOwner.WaitForLogStepAsync(active: false, CancellationToken.None).WaitAsync(_wait);
    }

    [Fact]
    public async Task ResetToBeginning_WaitsForAStepHoldingTheLogsAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogPosition("alpha", 17);
        var step = await HoldStepAsync(fixture);

        var reset = fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha",
            new UpdateLogPositionRequest { Position = 0 });
        Assert.False(reset.IsCompleted);
        Assert.Equal(17, fixture.State.GetLogPosition("alpha"));

        await step.DisposeAsync();
        Assert.IsType<OkObjectResult>(await reset.WaitAsync(_wait));
        Assert.Equal(0, fixture.State.GetLogPosition("alpha"));
    }

    [Fact]
    public async Task GetLogPositions_FirstRunUsesRustLineCountFallbackAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.RustHelper.CountHandler = (path, _) => Task.FromResult(
            new LogLineCountResult(path == fixture.AlphaLogPath ? 2 : 6, 1, new Dictionary<string, long>()));

        var result = await fixture.Controller.GetLogPositionsAsync();

        var ok = Assert.IsType<OkObjectResult>(result);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var positions = json.RootElement.EnumerateArray().ToArray();
        Assert.Equal(2, positions[0].GetProperty("totalLines").GetInt64());
        Assert.Equal(6, positions[1].GetProperty("totalLines").GetInt64());
        Assert.Equal(new[] { fixture.AlphaLogPath, fixture.BetaLogPath }, fixture.RustHelper.CountRequests);
    }

    [Fact]
    public async Task DeleteLogFile_UsesRustThenResetsStateAndToleratesNginxReopenFailureAsync()
    {
        using var fixture = new ControllerFixture();
        var logPath = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(logPath, "sixsix");
        fixture.State.SetLogPosition("alpha", 9);
        fixture.State.SetLogTotalLines("alpha", 9);
        fixture.RustHelper.DeleteHandler = (path, _) =>
        {
            var bytes = new FileInfo(path).Length;
            File.Delete(path);
            return Task.FromResult(new LogFileDeletionResult(bytes));
        };

        var result = await fixture.Controller.DeleteLogFileAsync("alpha");

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(new[] { logPath }, fixture.RustHelper.DeleteRequests);
        Assert.False(File.Exists(logPath));
        Assert.Equal(0, fixture.State.GetLogPosition("alpha"));
        Assert.Equal(0, fixture.State.GetLogTotalLines("alpha"));
    }

    [Fact]
    public async Task DeleteLogFile_ADeleteWhoseReopenFailedAnswersOkNamingTheErrorAsync()
    {
        ReopenWaitingNginx? nginx = null;
        using var fixture = new ControllerFixture(paths => nginx = new ReopenWaitingNginx(paths));
        var logPath = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(logPath, "sixsix");
        fixture.RustHelper.DeleteHandler = (path, _) =>
        {
            var bytes = new FileInfo(path).Length;
            File.Delete(path);
            return Task.FromResult(new LogFileDeletionResult(bytes));
        };
        nginx!.ReopenExitCode = 1;
        nginx.ReleaseReopen.SetResult();

        var result = await fixture.Controller.DeleteLogFileAsync("alpha");

        var ok = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<LogFileDeleteResponse>(ok.Value);
        Assert.Contains("exit code 1", response.ReopenError);
        Assert.False(File.Exists(logPath));
    }

    [Fact]
    public async Task DeleteLogFile_AbortedRequestStillResetsThePositionsAsync()
    {
        ReopenWaitingNginx? nginx = null;
        using var fixture = new ControllerFixture(paths => nginx = new ReopenWaitingNginx(paths));
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "sixsix");
        fixture.State.SetLogPosition("alpha", 9);
        fixture.State.SetLogTotalLines("alpha", 9);
        fixture.RustHelper.DeleteHandler = (path, _) =>
        {
            var bytes = new FileInfo(path).Length;
            File.Delete(path);
            return Task.FromResult(new LogFileDeletionResult(bytes));
        };
        // The delete takes no request token, so a browser that leaves while it waits for the reopen cannot stop it.
        var delete = fixture.Controller.DeleteLogFileAsync("alpha");
        await nginx!.ReopenReached.Task.WaitAsync(_wait);
        nginx.ReleaseReopen.SetResult();

        Assert.IsType<OkObjectResult>(await delete.WaitAsync(_wait));
        Assert.Equal(0, fixture.State.GetLogPosition("alpha"));
        Assert.Equal(0, fixture.State.GetLogTotalLines("alpha"));
    }

    [Fact]
    public async Task DeleteLogFile_AbortDuringTheDeleteStillResetsThePositionsAsync()
    {
        using var fixture = new ControllerFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "sixsix");
        fixture.State.SetLogPosition("alpha", 9);
        fixture.State.SetLogTotalLines("alpha", 9);
        using var request = new CancellationTokenSource();
        fixture.Controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestAborted = request.Token }
        };
        fixture.RustHelper.DeleteHandler = (path, cancellationToken) =>
        {
            var bytes = new FileInfo(path).Length;
            File.Delete(path);
            request.Cancel();
            // The real helper checks the token again after the child exits 0.
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new LogFileDeletionResult(bytes));
        };

        var result = await fixture.Controller.DeleteLogFileAsync("alpha");

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(0, fixture.State.GetLogPosition("alpha"));
        Assert.Equal(0, fixture.State.GetLogTotalLines("alpha"));
    }

    [Fact]
    public async Task DeleteLogFile_FailedDeleteStillResetsThePositionsAsync()
    {
        using var fixture = new ControllerFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "sixsix");
        fixture.State.SetLogPosition("alpha", 9);
        fixture.State.SetLogTotalLines("alpha", 9);
        fixture.RustHelper.DeleteHandler = (path, _) =>
        {
            File.Delete(path);
            throw new IOException("Injected unlink failure.");
        };

        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Controller.DeleteLogFileAsync("alpha"));

        Assert.Equal(0, fixture.State.GetLogPosition("alpha"));
        Assert.Equal(0, fixture.State.GetLogTotalLines("alpha"));
    }

    [Fact]
    public async Task DeleteLogFile_WaitsForAStepThenHoldsTheLogsWhileDeletingAsync()
    {
        using var fixture = new ControllerFixture();
        var logPath = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(logPath, "sixsix");
        fixture.State.SetLogPosition("alpha", 9);
        fixture.RustHelper.DeleteHandler = async (path, cancellationToken) =>
        {
            await fixture.RepairOwner.WaitForLogStepAsync(active: true, cancellationToken)
                // WaitForLogStepAsync already takes the token; WaitAsync adds the test's time limit
                .WaitAsync(_wait, cancellationToken);
            var bytes = new FileInfo(path).Length;
            File.Delete(path);
            return new LogFileDeletionResult(bytes);
        };
        var step = await HoldStepAsync(fixture);

        var delete = fixture.Controller.DeleteLogFileAsync("alpha");
        Assert.False(delete.IsCompleted);
        Assert.Empty(fixture.RustHelper.DeleteRequests);
        Assert.Equal(9, fixture.State.GetLogPosition("alpha"));

        await step.DisposeAsync();
        Assert.IsType<OkObjectResult>(await delete.WaitAsync(_wait));
        Assert.False(File.Exists(logPath));
        Assert.Equal(0, fixture.State.GetLogPosition("alpha"));
        await fixture.RepairOwner.WaitForLogStepAsync(active: false, CancellationToken.None).WaitAsync(_wait);
    }

    [Fact]
    public async Task DeleteLogFile_RustFailureLeavesFileAndStateUntouchedAsync()
    {
        using var fixture = new ControllerFixture();
        var logPath = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(logPath, "keep");
        fixture.State.SetLogPosition("alpha", 7);
        fixture.State.SetLogTotalLines("alpha", 8);
        fixture.RustHelper.DeleteHandler = (_, _) =>
            throw new RustProcessException("log_service_manager", 1, "fixture failure", "delete-file");

        ServiceUnavailableException failed = await Assert.ThrowsAsync<ServiceUnavailableException>(() =>
            fixture.Controller.DeleteLogFileAsync("alpha"));

        Assert.Equal("signalr.logService.delete.failed", failed.StageKey);
        Assert.IsType<RustProcessException>(failed.InnerException);
        Assert.True(File.Exists(logPath));
        Assert.Equal(7, fixture.State.GetLogPosition("alpha"));
        Assert.Equal(8, fixture.State.GetLogTotalLines("alpha"));
    }

    [Fact]
    public async Task DeleteLogFile_AFailedDeleteAndAFailedReopenAnswerWithTheDeleteAsync()
    {
        ReopenWaitingNginx? nginx = null;
        CapturingLogger<LogsController> log = new();
        using var fixture = new ControllerFixture(
            paths => nginx = new ReopenWaitingNginx(paths),
            controllerLogger: log);
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "keep");
        var unlinkFailure = new IOException("Injected unlink failure.");
        fixture.RustHelper.DeleteHandler = (_, _) => throw unlinkFailure;
        nginx!.ReopenExitCode = 1;
        nginx.ReleaseReopen.SetResult();

        ServiceUnavailableException failed = await Assert.ThrowsAsync<ServiceUnavailableException>(() =>
            fixture.Controller.DeleteLogFileAsync("alpha"));

        Assert.Equal("signalr.logService.delete.failed", failed.StageKey);
        Assert.Same(unlinkFailure, failed.InnerException);
        Assert.Contains(log.Entries, entry => entry.Exception == unlinkFailure);
        Assert.Contains(log.Entries, entry => entry.Message.Contains("exit code 1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeleteLogFile_AFailureWithItsOwnKeyKeepsItWhenTheReopenFailsTooAsync()
    {
        ReopenWaitingNginx? nginx = null;
        using var fixture = new ControllerFixture(paths => nginx = new ReopenWaitingNginx(paths));
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "keep");
        var refusal = new ConflictException("Injected refusal.") { StageKey = "errors.logs.fileUnreadable" };
        fixture.RustHelper.DeleteHandler = (_, _) => throw refusal;
        nginx!.ReopenExitCode = 1;
        nginx.ReleaseReopen.SetResult();

        Assert.Same(refusal, await Assert.ThrowsAsync<ConflictException>(() =>
            fixture.Controller.DeleteLogFileAsync("alpha")));
    }

    [SupportedOSPlatform("linux")]
    [LinuxFact]
    public async Task DeleteLogFile_ADeleteThatGivesNoAnswerFailsAlthoughTheFileIsGoneAsync()
    {
        using var fixture = new ControllerFixture();
        string logPath = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(logPath, "x\n");
        fixture.State.SetLogPosition("alpha", 1);
        RustProcessHelper deleting = WithLogManager(fixture, "rm \"$2\"\n");
        fixture.RustHelper.DeleteHandler = deleting.DeleteLogFileAsync;

        ServiceUnavailableException failed = await Assert.ThrowsAsync<ServiceUnavailableException>(() =>
            fixture.Controller.DeleteLogFileAsync("alpha"));

        Assert.Equal("signalr.logService.delete.failed", failed.StageKey);
        Assert.IsType<InvalidDataException>(failed.InnerException);
        Assert.False(File.Exists(logPath));
        Assert.Equal(0, fixture.State.GetLogPosition("alpha"));
    }

    /// <summary>The last line of a count that the log program printed.</summary>
    private const string PrintedCount =
        "{\"event\":\"complete\",\"operationId\":\"87cadfcd-6299-4829-a0e9-0969785dc89a\",\"success\":true,\"status\":\"completed\",\"stageKey\":\"signalr.logService.complete\",\"context\":{\"bytesDeleted\":0,\"datasourceName\":null,\"fileLineCounts\":{\"access.log\":2,\"access.log.1\":1,\"steam-access.log\":0},\"filesProcessed\":3,\"filesWithErrors\":1,\"linesProcessed\":3,\"linesRemoved\":0,\"message\":\"Line counting completed. 3 lines across 3 files.\",\"serviceCounts\":null,\"sourceLineCounts\":{\"access.log\":3,\"steam-access.log\":0},\"sourceLinesSince\":{\"access.log\":1,\"steam-access.log\":0},\"staleReadRecords\":{\"access.log\":{\"position\":6,\"records\":5}},\"unreadableSources\":[\"steam-access.log\"]},\"canceled\":false,\"errorDetail\":null}";

    private const string CanceledEvent =
        "{\"event\":\"complete\",\"operationId\":\"1\",\"success\":false,\"status\":\"canceled\",\"stageKey\":\"signalr.logService.canceled\",\"context\":{\"bytesDeleted\":0,\"filesProcessed\":1,\"linesProcessed\":5,\"sourceLineCounts\":{\"access.log\":5}},\"canceled\":true,\"errorDetail\":null}";

    [SupportedOSPlatform("linux")]
    [LinuxFact]
    public async Task CountAndDelete_ReadTheLastPrintedEventAndPassNoFileForTheAnswerAsync()
    {
        using var fixture = new ControllerFixture(includeBeta: false);
        string logPath = Path.Combine(fixture.AlphaLogPath, "access.log");
        string launches = Path.Combine(fixture.OperationsPath, "launches.txt");
        RustProcessHelper helper = WithLogManager(
            fixture,
            $"echo \"$*\" >> '{launches}'\n"
            + "if [ \"$1\" = count-lines ]; then\n"
            + $"  printf '%s\\n' 'not an event' '{PrintedCount}'\n"
            + "else\n"
            + $"  printf '%s\\n' '{CompletedEvent("\"bytesDeleted\":4,\"filesProcessed\":1,\"linesProcessed\":0")}' 'not an event'\n"
            + "fi\n");

        LogLineCountResult counted = await helper.CountLogLinesAsync(fixture.AlphaLogPath);
        LogFileDeletionResult deleted = await helper.DeleteLogFileAsync(logPath);

        Assert.Equal(3, counted.LinesProcessed);
        Assert.Equal(3, counted.FilesProcessed);
        Assert.Equal(new Dictionary<string, long> { ["access.log"] = 3, ["steam-access.log"] = 0 }, counted.SourceLineCounts);
        Assert.Equal(
            new Dictionary<string, long> { ["access.log"] = 2, ["access.log.1"] = 1, ["steam-access.log"] = 0 },
            counted.FileLineCounts);
        Assert.Equal(new Dictionary<string, long> { ["access.log"] = 1, ["steam-access.log"] = 0 }, counted.SourceLinesSince);
        Assert.Equal(new StaleReadRecords(6, 5), Assert.Single(counted.StaleReadRecords).Value);
        Assert.Equal(["steam-access.log"], counted.UnreadableSources);
        Assert.Equal(4, deleted.BytesDeleted);
        Assert.Equal(
            [$"count-lines {fixture.AlphaLogPath} --progress", $"delete-file {logPath} --progress"],
            await File.ReadAllLinesAsync(launches));
    }

    public static TheoryData<string, string, Type> BrokenAnswers => new()
    {
        { "count-lines", "", typeof(InvalidDataException) },
        { "count-lines", PrintedCount[..^20], typeof(InvalidDataException) },
        {
            "count-lines",
            "{\"event\":\"progress\",\"operationId\":\"1\",\"percentComplete\":50.0,\"status\":\"running\",\"stageKey\":\"signalr.logService.count.counting\",\"context\":{\"bytesDeleted\":0,\"filesProcessed\":1,\"linesProcessed\":5}}",
            typeof(InvalidDataException)
        },
        { "count-lines", CompletedEvent("\"message\":\"no numbers\""), typeof(JsonException) },
        {
            "count-lines",
            CompletedEvent("\"bytesDeleted\":0,\"filesProcessed\":1,\"linesProcessed\":5,\"fileLineCounts\":{\"access.log\":5}"),
            typeof(InvalidDataException)
        },
        {
            "count-lines",
            CompletedEvent("\"bytesDeleted\":0,\"filesProcessed\":1,\"linesProcessed\":5,\"sourceLineCounts\":{\"access.log\":5}"),
            typeof(InvalidDataException)
        },
        { "count-lines", CanceledEvent, typeof(OperationCanceledException) },
        { "delete-file", "", typeof(InvalidDataException) },
        { "delete-file", CompletedEvent("\"message\":\"no numbers\""), typeof(JsonException) },
        { "delete-file", CanceledEvent, typeof(OperationCanceledException) }
    };

    [SupportedOSPlatform("linux")]
    [LinuxTheory]
    [MemberData(nameof(BrokenAnswers))]
    public async Task CountAndDelete_AnAnswerThatIsMissingOrBrokenFailsAsync(string command, string answer, Type failure)
    {
        using var fixture = new ControllerFixture(includeBeta: false);
        RustProcessHelper helper = WithLogManager(
            fixture,
            "printf '%s\\n' '{\"event\":\"started\",\"operationId\":\"1\",\"status\":\"running\",\"stageKey\":\"signalr.logService.count.starting\",\"context\":{}}'\n"
            + $"printf '%s\\n' '{answer}'\n");

        await Assert.ThrowsAsync(failure, () => command == "count-lines"
            ? helper.CountLogLinesAsync(fixture.AlphaLogPath)
            : helper.DeleteLogFileAsync(Path.Combine(fixture.AlphaLogPath, "access.log")));
    }

    /// <summary>The last event of a count or a delete that ended well, with <paramref name="context"/> as its numbers.</summary>
    internal static string CompletedEvent(string context) =>
        "{\"event\":\"complete\",\"operationId\":\"1\",\"success\":true,\"status\":\"completed\",\"stageKey\":\"signalr.logService.complete\",\"context\":{"
        + context + "},\"canceled\":false,\"errorDetail\":null}";

    /// <summary>A process helper whose log program is the shell script <paramref name="body"/>.</summary>
    [SupportedOSPlatform("linux")]
    internal static RustProcessHelper WithLogManager(ControllerFixture fixture, string body)
    {
        UnreadLogCountAnswerTests.WriteChild(fixture.PathResolver.GetRustLogManagerPath(), body);
        return new RustProcessHelper(
            NullLogger<RustProcessHelper>.Instance,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            fixture.PathResolver,
            operationTracker: null!)
        {
            OomGroupPath = Path.Combine(fixture.OperationsPath, "memory.oom.group")
        };
    }

    public sealed record LogDeleteCase(
        string Name,
        (string File, int Lines)[] Files,
        Dictionary<string, long> Saved,
        long LegacySaved,
        string[] Deleted,
        bool Fails,
        Dictionary<string, long> Expected,
        long ExpectedTotal,
        int ReplacementLines = 0,
        long StaleRecords = 0,
        (string From, string To)[]? Renames = null,
        string[]? Appended = null,
        bool NginxWrites = false);

    public static TheoryData<LogDeleteCase> LogDeleteCases => new()
    {
        new LogDeleteCase(
            "monolithic success, no rotation",
            new[] { ("access.log", 6) },
            new Dictionary<string, long> { ["access.log"] = 6 },
            0,
            new[] { "access.log" },
            false,
            new Dictionary<string, long> { ["access.log"] = 0 },
            0),
        new LogDeleteCase(
            "monolithic success keeps the rotation's read lines",
            new[] { ("access.log.1", 4), ("access.log", 3) },
            new Dictionary<string, long> { ["access.log"] = 7 },
            0,
            new[] { "access.log" },
            false,
            new Dictionary<string, long> { ["access.log"] = 4 },
            4),
        new LogDeleteCase(
            "monolithic success, datasource with only a legacy total",
            new[] { ("access.log.1", 4), ("access.log", 3) },
            new Dictionary<string, long>(),
            7,
            new[] { "access.log" },
            false,
            new Dictionary<string, long> { ["access.log"] = 4 },
            4),
        new LogDeleteCase(
            "monolithic success, saved position inside the rotation",
            new[] { ("access.log.1", 4), ("access.log", 3) },
            new Dictionary<string, long> { ["access.log"] = 2 },
            0,
            new[] { "access.log" },
            false,
            new Dictionary<string, long> { ["access.log"] = 2 },
            4),
        new LogDeleteCase(
            "per-service success removes every series",
            new[] { ("steam-access.log.1", 4), ("steam-access.log", 3), ("epicgames-access.log", 2) },
            new Dictionary<string, long> { ["steam-access.log"] = 7, ["epicgames-access.log"] = 2 },
            0,
            new[] { "steam-access.log", "steam-access.log.1", "epicgames-access.log" },
            false,
            new Dictionary<string, long> { ["steam-access.log"] = 0, ["epicgames-access.log"] = 0 },
            0),
        new LogDeleteCase(
            "per-service failure before any unlink",
            new[] { ("steam-access.log.1", 4), ("steam-access.log", 3), ("epicgames-access.log", 2) },
            new Dictionary<string, long> { ["steam-access.log"] = 7, ["epicgames-access.log"] = 2 },
            0,
            Array.Empty<string>(),
            true,
            new Dictionary<string, long> { ["steam-access.log"] = 7, ["epicgames-access.log"] = 2 },
            9),
        new LogDeleteCase(
            "per-service failure after a current file, before its rotation",
            new[] { ("steam-access.log.1", 4), ("steam-access.log", 3), ("epicgames-access.log", 2) },
            new Dictionary<string, long> { ["steam-access.log"] = 7, ["epicgames-access.log"] = 2 },
            0,
            new[] { "steam-access.log" },
            true,
            new Dictionary<string, long> { ["steam-access.log"] = 4, ["epicgames-access.log"] = 2 },
            6),
        new LogDeleteCase(
            "per-service failure after a whole series",
            new[] { ("steam-access.log.1", 4), ("steam-access.log", 3), ("epicgames-access.log", 2) },
            new Dictionary<string, long> { ["steam-access.log"] = 7, ["epicgames-access.log"] = 2 },
            0,
            new[] { "epicgames-access.log" },
            true,
            new Dictionary<string, long> { ["steam-access.log"] = 7, ["epicgames-access.log"] = 0 },
            7),
        new LogDeleteCase(
            "a rotation of a series that keeps its current file disappears during the delete, which then fails before any unlink",
            new[] { ("steam-access.log.1", 4), ("steam-access.log", 3), ("epicgames-access.log", 2) },
            new Dictionary<string, long> { ["steam-access.log"] = 7, ["epicgames-access.log"] = 2 },
            0,
            new[] { "steam-access.log.1" },
            true,
            new Dictionary<string, long> { ["steam-access.log"] = 7, ["epicgames-access.log"] = 2 },
            5),
        new LogDeleteCase(
            "monolithic failure after the unlink",
            new[] { ("access.log.1", 4), ("access.log", 3) },
            new Dictionary<string, long> { ["access.log"] = 7 },
            0,
            new[] { "access.log" },
            true,
            new Dictionary<string, long> { ["access.log"] = 4 },
            4),
        new LogDeleteCase(
            "monolithic success, nginx re-creates access.log before the check",
            new[] { ("access.log.1", 4), ("access.log", 3) },
            new Dictionary<string, long> { ["access.log"] = 7 },
            0,
            new[] { "access.log" },
            false,
            new Dictionary<string, long> { ["access.log"] = 4 },
            4,
            ReplacementLines: 2),
        new LogDeleteCase(
            "per-service success after a reset to the beginning for all",
            new[] { ("steam-access.log.1", 4), ("steam-access.log", 3), ("epicgames-access.log", 2) },
            new Dictionary<string, long>(),
            0,
            new[] { "steam-access.log", "steam-access.log.1", "epicgames-access.log" },
            false,
            new Dictionary<string, long>(),
            0),
        new LogDeleteCase(
            "monolithic success after logrotate removed a read rotation since the last import",
            new[] { ("access.log.1", 6), ("access.log", 3) },
            new Dictionary<string, long> { ["access.log"] = 10 },
            0,
            new[] { "access.log" },
            false,
            new Dictionary<string, long> { ["access.log"] = 4 },
            6,
            StaleRecords: 6),
        new LogDeleteCase(
            "monolithic success, logrotate shifts the rotation during the delete",
            new[] { ("access.log.1", 4), ("access.log", 3) },
            new Dictionary<string, long> { ["access.log"] = 7 },
            0,
            new[] { "access.log" },
            false,
            new Dictionary<string, long> { ["access.log"] = 4 },
            4,
            Renames: new[] { ("access.log.1", "access.log.2") }),
        new LogDeleteCase(
            "monolithic success, a rotation nginx still appends to keeps its read lines",
            new[] { ("access.log.1", 4), ("access.log", 3) },
            new Dictionary<string, long> { ["access.log"] = 7 },
            0,
            new[] { "access.log" },
            false,
            new Dictionary<string, long> { ["access.log"] = 4 },
            4,
            Appended: new[] { "access.log.1" }),
        new LogDeleteCase(
            "monolithic failure before the unlink while nginx appends to access.log keeps its position",
            new[] { ("access.log.1", 4), ("access.log", 3) },
            new Dictionary<string, long> { ["access.log"] = 7 },
            0,
            Array.Empty<string>(),
            true,
            new Dictionary<string, long> { ["access.log"] = 7 },
            7,
            Appended: new[] { "access.log" },
            NginxWrites: true),
        new LogDeleteCase(
            "per-service failure after a whole series while nginx appends to another series keeps that series' position",
            new[] { ("steam-access.log.1", 4), ("steam-access.log", 3), ("epicgames-access.log", 2) },
            new Dictionary<string, long> { ["steam-access.log"] = 7, ["epicgames-access.log"] = 2 },
            0,
            new[] { "epicgames-access.log" },
            true,
            new Dictionary<string, long> { ["steam-access.log"] = 7, ["epicgames-access.log"] = 0 },
            7,
            Appended: new[] { "steam-access.log" },
            NginxWrites: true)
    };

    [Theory]
    [MemberData(nameof(LogDeleteCases))]
    public async Task DeleteLogFile_KeepsTheReadLinesStillOnDiskAsync(LogDeleteCase deleteCase)
    {
        ReopenWaitingNginx? nginx = null;
        using var fixture = deleteCase.NginxWrites
            ? new ControllerFixture(paths => nginx = new ReopenWaitingNginx(paths))
            : new ControllerFixture();
        // nginx holds the files it writes, so the delete takes no lease on them; its reopen answers at once.
        nginx?.ReleaseReopen.SetResult();
        foreach (var (file, lines) in deleteCase.Files)
        {
            await File.WriteAllTextAsync(
                Path.Combine(fixture.AlphaLogPath, file),
                string.Concat(Enumerable.Repeat("x\n", lines)));
        }
        if (deleteCase.LegacySaved > 0)
        {
            fixture.State.SetLogPosition("alpha", deleteCase.LegacySaved);
        }
        else
        {
            fixture.State.SetLogSourcePositions("alpha", deleteCase.Saved);
        }
        fixture.State.SetLogTotalLines("alpha", deleteCase.Files.Sum(entry => entry.Lines));
        var countsPath = Path.Combine(fixture.OperationsPath, "log_count_progress_alpha.json");
        await File.WriteAllTextAsync(countsPath, "{}");
        fixture.RustHelper.CountHandler = (path, _) =>
        {
            var perStem = new Dictionary<string, long>();
            var perFile = new Dictionary<string, long>();
            var files = 0;
            foreach (var file in Directory.GetFiles(path))
            {
                var stem = LogSourceLayout.LogicalStem(Path.GetFileName(file));
                if (stem is null)
                {
                    continue;
                }
                var lines = File.ReadAllText(file).Count(c => c == '\n');
                perStem[stem] = perStem.GetValueOrDefault(stem) + lines;
                perFile[Path.GetFileName(file)] = lines;
                files++;
            }
            return Task.FromResult(new LogLineCountResult(perStem.Values.Sum(), files, perStem)
            {
                FileLineCounts = perFile,
                StaleReadRecords = deleteCase.StaleRecords > 0
                    ? deleteCase.Saved.ToDictionary(
                        pair => pair.Key,
                        pair => new StaleReadRecords(pair.Value, deleteCase.StaleRecords))
                    : new Dictionary<string, StaleReadRecords>()
            });
        };
        var positionDuringDelete = -1L;
        fixture.RustHelper.DeleteHandler = (_, _) =>
        {
            positionDuringDelete = fixture.State.GetLogPosition("alpha");
            // Written beside the file it replaces and moved into place after the delete, so the new
            // file cannot be handed the deleted file's inode.
            var replacement = Path.Combine(fixture.AlphaLogPath, "replacement.tmp");
            if (deleteCase.ReplacementLines > 0)
            {
                File.WriteAllText(replacement, string.Concat(Enumerable.Repeat("x\n", deleteCase.ReplacementLines)));
            }
            foreach (var file in deleteCase.Deleted)
            {
                File.Delete(Path.Combine(fixture.AlphaLogPath, file));
            }
            foreach (var (from, to) in deleteCase.Renames ?? Array.Empty<(string From, string To)>())
            {
                File.Move(Path.Combine(fixture.AlphaLogPath, from), Path.Combine(fixture.AlphaLogPath, to));
            }
            foreach (var file in deleteCase.Appended ?? Array.Empty<string>())
            {
                File.AppendAllText(Path.Combine(fixture.AlphaLogPath, file), "x\n");
            }
            if (deleteCase.ReplacementLines > 0)
            {
                File.Move(replacement, Path.Combine(fixture.AlphaLogPath, "access.log"));
            }
            if (deleteCase.Fails)
            {
                throw new IOException("Injected unlink failure.");
            }
            return Task.FromResult(new LogFileDeletionResult(0));
        };

        if (deleteCase.Fails)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => fixture.Controller.DeleteLogFileAsync("alpha"));
        }
        else
        {
            Assert.IsType<OkObjectResult>(await fixture.Controller.DeleteLogFileAsync("alpha"));
        }

        // Nothing is written before the delete, so a kill before its first unlink leaves the saved position.
        Assert.Equal(deleteCase.LegacySaved + deleteCase.Saved.Values.Sum(), positionDuringDelete);
        var positions = fixture.State.GetLogSourcePositions("alpha");
        foreach (var (stem, expected) in deleteCase.Expected)
        {
            Assert.Equal(expected, positions.GetValueOrDefault(stem));
        }
        Assert.Equal(deleteCase.Expected.Values.Sum(), fixture.State.GetLogPosition("alpha"));
        Assert.Equal(deleteCase.ExpectedTotal, fixture.State.GetLogTotalLines("alpha"));
        Assert.False(File.Exists(countsPath));
        Assert.Equal(
            Path.Combine(fixture.OperationsPath, "rust_resume_alpha.json"),
            Assert.Single(fixture.RustHelper.CountResumePaths));
        var push = Assert.Single(fixture.Notifications.Invocations);
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), push.Method);
        Assert.Equal(SignalREvents.ServiceCountsChanged, push.Args[0]);
    }

    [Fact]
    public async Task DeleteLogFile_AFailedPositionUpdateStillReopensNginxAsync()
    {
        ReopenWaitingNginx? nginx = null;
        using var fixture = new ControllerFixture(paths => nginx = new ReopenWaitingNginx(paths));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log.1"),
            string.Concat(Enumerable.Repeat("x\n", 4)));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 3)));
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 7 });
        var state = (WriteFailingStateService)fixture.State;
        fixture.RustHelper.DeleteHandler = (path, _) =>
        {
            File.Delete(path);
            state.FailWrites = true;
            return Task.FromResult(new LogFileDeletionResult(0));
        };

        var delete = fixture.Controller.DeleteLogFileAsync("alpha");
        await nginx!.ReopenReached.Task.WaitAsync(_wait);
        nginx.ReleaseReopen.SetResult();

        var ok = Assert.IsType<OkObjectResult>(await delete);
        var body = Assert.IsType<LogFileDeleteResponse>(ok.Value);
        var json = JsonSerializer.SerializeToElement(
            body,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.True(json.TryGetProperty("warningStageKey", out var warningKey));
        Assert.Equal("common.notifications.warnings.logFilePositionsNotSaved", warningKey.GetString());
        state.FailWrites = false;
    }

    [Fact]
    public async Task DeleteLogFile_ACountThatFailsDeletesNothingAsync()
    {
        using var fixture = new ControllerFixture();
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log.1"),
            string.Concat(Enumerable.Repeat("x\n", 4)));
        var logPath = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(logPath, string.Concat(Enumerable.Repeat("x\n", 3)));
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 7 });
        fixture.State.SetLogTotalLines("alpha", 7);
        fixture.RustHelper.CountHandler = (_, _) =>
            throw new InvalidOperationException("Injected count failure.");

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Controller.DeleteLogFileAsync("alpha"));

        Assert.Empty(fixture.RustHelper.DeleteRequests);
        Assert.True(File.Exists(logPath));
        Assert.Equal(7, fixture.State.GetLogPosition("alpha"));
        Assert.Equal(7, fixture.State.GetLogTotalLines("alpha"));
    }

    [Fact]
    public async Task DeleteLogFile_ARotationDuringTheCountDeletesNothingAsync()
    {
        using var fixture = new ControllerFixture();
        var rotated = Path.Combine(fixture.AlphaLogPath, "access.log.1");
        var current = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(rotated, string.Concat(Enumerable.Repeat("x\n", 4)));
        await File.WriteAllTextAsync(current, string.Concat(Enumerable.Repeat("x\n", 3)));
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 7 });
        fixture.RustHelper.CountHandler = (_, _) =>
        {
            // logrotate runs during the count: the chosen file moves aside and nginx opens a new one.
            File.Move(rotated, Path.Combine(fixture.AlphaLogPath, "access.log.2"));
            File.Move(current, rotated);
            File.WriteAllText(current, "x\n");
            return Task.FromResult(new LogLineCountResult(0, 0, new Dictionary<string, long>()));
        };

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => fixture.Controller.DeleteLogFileAsync("alpha"));

        Assert.Equal("errors.logs.filesChanged", refusal.StageKey);
        Assert.NotNull(refusal.Context);
        Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(refusal.Context["reason"])));
        Assert.Empty(fixture.RustHelper.DeleteRequests);
        Assert.True(File.Exists(current));
        Assert.Equal(7, fixture.State.GetLogPosition("alpha"));
    }

    [Fact]
    public async Task DeleteLogFile_ALogrotateBeforeTheUnlinkIsReportedAsync()
    {
        ReopenWaitingNginx? nginx = null;
        using var fixture = new ControllerFixture(paths => nginx = new ReopenWaitingNginx(paths));
        var rotated = Path.Combine(fixture.AlphaLogPath, "access.log.1");
        var current = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(rotated, string.Concat(Enumerable.Repeat("x\n", 4)));
        await File.WriteAllTextAsync(current, string.Concat(Enumerable.Repeat("x\n", 3)));
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 7 });
        nginx!.ReleaseReopen.SetResult();
        fixture.RustHelper.DeleteHandler = (path, _) =>
        {
            // nginx logs a request, then logrotate runs after the last check and before the unlink: the chosen
            // file moves aside, nginx opens a new one, and the unlink by path removes the new file.
            File.AppendAllText(current, "x\n");
            File.Move(rotated, Path.Combine(fixture.AlphaLogPath, "access.log.2"));
            File.Move(current, rotated);
            File.WriteAllText(current, "x\n");
            File.Delete(path);
            return Task.FromResult(new LogFileDeletionResult(2));
        };

        await Assert.ThrowsAsync<ConflictException>(() => fixture.Controller.DeleteLogFileAsync("alpha"));

        Assert.Equal(4, File.ReadAllText(rotated).Count(c => c == '\n'));
        Assert.Equal(7, fixture.State.GetLogPosition("alpha"));
    }

    [Fact]
    public async Task DeleteLogFile_ALogrotateDuringTheWriterSearchDeletesNothingAsync()
    {
        ReopenWaitingNginx? nginx = null;
        using var fixture = new ControllerFixture(paths => nginx = new ReopenWaitingNginx(paths));
        var current = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(current, string.Concat(Enumerable.Repeat("x\n", 3)));
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 3 });
        // logrotate moves the chosen file while the delete looks for its writer.
        nginx!.DuringWriterSearch = () => File.Move(current, Path.Combine(fixture.AlphaLogPath, "access.log.1"));

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => fixture.Controller.DeleteLogFileAsync("alpha"));

        Assert.Equal("errors.logs.writerCheckFailed", refusal.StageKey);
        Assert.Empty(fixture.RustHelper.DeleteRequests);
        Assert.Equal(3, fixture.State.GetLogPosition("alpha"));
    }

    [Fact]
    public async Task DeleteLogFile_AWriterSearchThatDoesNotAnswerDeletesNothingAndSaysWhyAsync()
    {
        ReopenWaitingNginx? nginx = null;
        using var fixture = new ControllerFixture(paths => nginx = new ReopenWaitingNginx(paths));
        var current = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(current, string.Concat(Enumerable.Repeat("x\n", 3)));
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 3 });
        nginx!.HangWriterSearch = true;

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => fixture.Controller.DeleteLogFileAsync("alpha"))
            .WaitAsync(TimeSpan.FromSeconds(45));

        Assert.Equal("errors.logs.writerCheckFailed", refusal.StageKey);
        Assert.Contains("30 seconds", refusal.Message);
        Assert.Empty(fixture.RustHelper.DeleteRequests);
        Assert.Equal(3, fixture.State.GetLogPosition("alpha"));
    }

    [Fact]
    public async Task DeleteLogFile_AFileTheAppCannotOpenDuringTheWriterSearchDeletesNothingAsync()
    {
        ReopenWaitingNginx? nginx = null;
        using var fixture = new ControllerFixture(paths => nginx = new ReopenWaitingNginx(paths));
        var current = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(current, string.Concat(Enumerable.Repeat("x\n", 3)));
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 3 });
        // logrotate moves the chosen file while the delete looks for its writer and leaves in its place a
        // path the app cannot open as a file.
        nginx!.DuringWriterSearch = () =>
        {
            File.Move(current, Path.Combine(fixture.AlphaLogPath, "access.log.1"));
            Directory.CreateDirectory(current);
        };

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => fixture.Controller.DeleteLogFileAsync("alpha"));

        Assert.Equal("errors.logs.writerCheckFailed", refusal.StageKey);
        Assert.Empty(fixture.RustHelper.DeleteRequests);
        Assert.Equal(3, fixture.State.GetLogPosition("alpha"));
    }

    // Nobody can prove that nothing writes to a log this app may not open, so the delete leaves every log in place.
    [LinuxFact]
    public async Task DeleteLogFile_ALogThisAppMayNotOpenIsNamedAndNothingIsDeletedAsync()
    {
        // A kernel setting that may only be written: the kernel refuses to open it for reading to root too.
        // Never write to a path that links to it.
        const string writeOnlySetting = "/proc/sys/vm/compact_memory";
        foreach (string[] logs in new string[][] { ["access.log"], ["steam-access.log", "epicgames-access.log"] })
        {
            using var fixture = new ControllerFixture();
            string refused = Path.Combine(fixture.AlphaLogPath, logs[0]);
            File.CreateSymbolicLink(refused, writeOnlySetting);
            Assert.True(File.Exists(refused), "the refused log reads as missing, so this case proves nothing");
            Assert.Throws<UnauthorizedAccessException>(() => NginxWriterProbe.ReadIdentity(refused));
            string[] readable = [.. logs.Skip(1).Select(log => Path.Combine(fixture.AlphaLogPath, log))];
            foreach (string path in readable)
            {
                await File.WriteAllTextAsync(path, "keep\n", CancellationToken.None);
            }
            Dictionary<string, long> saved = logs.ToDictionary(log => log, _ => 4L);
            fixture.State.SetLogSourcePositions("alpha", saved);

            ConflictException refusal = await Assert.ThrowsAsync<ConflictException>(() =>
                fixture.Controller.DeleteLogFileAsync("alpha"));

            Assert.Equal("errors.logs.fileUnreadable", refusal.StageKey);
            Assert.Equal(refused, refusal.Context?["path"]);
            Assert.Empty(fixture.RustHelper.DeleteRequests);
            Assert.Equal(writeOnlySetting, new FileInfo(refused).LinkTarget);
            Assert.All(readable, path => Assert.Equal("keep\n", File.ReadAllText(path)));
            Assert.Equal(saved, fixture.State.GetLogSourcePositions("alpha"));
        }
    }

    [Fact]
    public async Task DeleteLogFile_MissingFileReturnsNotFoundWithoutLaunchingRustAsync()
    {
        using var fixture = new ControllerFixture();

        var result = await fixture.Controller.DeleteLogFileAsync("alpha");

        Assert.IsType<NotFoundObjectResult>(result);
        Assert.Empty(fixture.RustHelper.DeleteRequests);
    }

    [Fact]
    public async Task FreshInstallSeed_ALogDeleteDuringTheCountIsNotUndoneAsync()
    {
        using var fixture = new ControllerFixture();
        var logPath = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(logPath, "keep");
        var countStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.RustHelper.CountHandler = async (_, _) =>
        {
            if (!countStarted.TrySetResult())
            {
                return new LogLineCountResult(0, 0, new Dictionary<string, long>());
            }
            await releaseCount.Task;
            return new LogLineCountResult(8, 1, new Dictionary<string, long> { ["access.log"] = 8 });
        };
        fixture.RustHelper.DeleteHandler = (path, _) =>
        {
            var bytes = new FileInfo(path).Length;
            File.Delete(path);
            return Task.FromResult(new LogFileDeletionResult(bytes));
        };
        var monitor = new LiveLogMonitorService(
            NullLogger<LiveLogMonitorService>.Instance,
            new ConfigurationBuilder().Build(),
            fixture.Processor,
            fixture.State,
            fixture.Datasources,
            fixture.Checker,
            fixture.RustHelper,
            fixture.RepairOwner,
            (ISignalRNotificationService)(object)fixture.Notifications);
        var seed = (Task)typeof(LiveLogMonitorService)
            .GetMethod("OnStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(monitor, new object[] { CancellationToken.None })!;
        await countStarted.Task.WaitAsync(_wait);

        var delete = fixture.Controller.DeleteLogFileAsync("alpha");
        await Task.WhenAny(delete, Task.Delay(TimeSpan.FromSeconds(1)));
        Assert.False(delete.IsCompleted);

        releaseCount.SetResult();
        await seed.WaitAsync(_wait);
        Assert.IsType<OkObjectResult>(await delete.WaitAsync(_wait));
        Assert.Equal(0, fixture.State.GetLogPosition("alpha"));
        Assert.Equal(0, fixture.State.GetLogTotalLines("alpha"));
        Assert.False(File.Exists(logPath));
    }

    [Fact]
    public async Task FreshInstallSeed_StoresNoKeyForAnEmptySeriesAsync()
    {
        using var fixture = new ControllerFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "line\n");
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(new LogLineCountResult(
            3,
            2,
            new Dictionary<string, long> { ["access.log"] = 3, ["steam-access.log"] = 0 }));
        var monitor = new LiveLogMonitorService(
            NullLogger<LiveLogMonitorService>.Instance,
            new ConfigurationBuilder().Build(),
            fixture.Processor,
            fixture.State,
            fixture.Datasources,
            fixture.Checker,
            fixture.RustHelper,
            fixture.RepairOwner,
            (ISignalRNotificationService)(object)fixture.Notifications);

        await ((Task)typeof(LiveLogMonitorService)
            .GetMethod("OnStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(monitor, new object[] { CancellationToken.None })!).WaitAsync(_wait);

        Assert.Contains(fixture.AlphaLogPath, fixture.RustHelper.CountRequests);
        Assert.Equal(
            new Dictionary<string, long> { ["access.log"] = 3 },
            fixture.State.GetLogSourcePositions("alpha"));
    }

    // A pass reports a series once it reaches it, so an empty per-service log reported at 0 leaves
    // no 0 key. A partial pass keeps the 0 only when one of that series' files had an error, which
    // can mean it stopped before reading it. A missing series saved at 0 keeps its key either way.
    // A log folder whose name holds ": ", even right after a log file name, still matches its
    // series' file errors.
    [Theory]
    [InlineData(true, false, "")]
    [InlineData(true, true, "access.log: old")]
    [InlineData(false, false, "")]
    [InlineData(false, true, "")]
    [InlineData(false, true, "lan: logs")]
    [InlineData(false, true, "access.log: old")]
    public void ImportPass_StoresAnEmptySeriesAtZeroOnlyWhenPartial(bool completed, bool seriesFileFailed, string logFolder)
    {
        using var fixture = new ControllerFixture();
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long>
        {
            ["steam-access.log"] = 0,
            ["epic-access.log"] = 0
        });
        var progress = new LogProcessingProgress
        {
            SourcePositions = new Dictionary<string, long> { ["access.log"] = 3, ["steam-access.log"] = 0 }
        };
        if (seriesFileFailed)
        {
            progress.FilesWithErrors.Add($"{Path.Combine(fixture.AlphaLogPath, logFolder, "steam-access.log.1")}: read failed");
        }

        var merged = (Dictionary<string, long>?)typeof(RustLogProcessorService)
            .GetMethod("MergedSourcePositions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(fixture.Processor, new object[] { "alpha", progress, completed });

        var keepsZero = seriesFileFailed && !completed;
        var expected = keepsZero
            ? new Dictionary<string, long> { ["access.log"] = 3, ["steam-access.log"] = 0, ["epic-access.log"] = 0 }
            : new Dictionary<string, long> { ["access.log"] = 3, ["epic-access.log"] = 0 };
        Assert.Equal(expected, merged);
        Assert.Equal(
            keepsZero,
            RustLogProcessorService.MissingSeriesPositions(merged!, new[] { "access.log" }).ContainsKey("steam-access.log"));
    }

    [Fact]
    public async Task FreshInstallSeed_APassThatSavedFirstKeepsItsPositionsAsync()
    {
        using var fixture = new ControllerFixture();
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 3)));
        await using var pass = await fixture.RepairOwner.LockLogFilesAsync(
            null,
            OperationType.LogProcessing,
            LogFileLockKind.Ingest,
            CancellationToken.None);
        fixture.RustHelper.CountHandler = (_, _) =>
            Task.FromResult(new LogLineCountResult(8, 1, new Dictionary<string, long> { ["access.log"] = 8 }));
        var monitor = new LiveLogMonitorService(
            NullLogger<LiveLogMonitorService>.Instance,
            new ConfigurationBuilder().Build(),
            fixture.Processor,
            fixture.State,
            fixture.Datasources,
            fixture.Checker,
            fixture.RustHelper,
            fixture.RepairOwner,
            (ISignalRNotificationService)(object)fixture.Notifications);
        var seed = (Task)typeof(LiveLogMonitorService)
            .GetMethod("OnStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(monitor, new object[] { CancellationToken.None })!;
        var stepWaiters = typeof(OperationStateService)
            .GetField("_logStepWaiters", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var deadline = DateTime.UtcNow + _wait;
        while ((int)stepWaiters.GetValue(fixture.RepairOwner)! != 1)
        {
            Assert.True(DateTime.UtcNow < deadline);
            await Task.Delay(50);
        }

        // The pass that holds the logs saves its end positions while the seed waits for them.
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 3 });
        await pass.DisposeAsync();
        await seed.WaitAsync(_wait);

        Assert.Equal(
            new Dictionary<string, long> { ["access.log"] = 3 },
            fixture.State.GetLogSourcePositions("alpha"));
        Assert.DoesNotContain(fixture.AlphaLogPath, fixture.RustHelper.CountRequests);
    }

    [Fact]
    public async Task FreshInstallSeed_ARestartSeedsTheDatasourcesLeftAsync()
    {
        using var fixture = new ControllerFixture();
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 3)));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.BetaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 5)));
        var betaCounts = 0;
        fixture.RustHelper.CountHandler = (path, _) =>
        {
            if (path == fixture.AlphaLogPath)
            {
                return Task.FromResult(new LogLineCountResult(3, 1, new Dictionary<string, long> { ["access.log"] = 3 }));
            }
            if (betaCounts++ == 0)
            {
                // A pass elsewhere finishes, then the app stops.
                fixture.State.SetHasProcessedLogs(true);
                throw new OperationCanceledException();
            }
            return Task.FromResult(new LogLineCountResult(5, 1, new Dictionary<string, long> { ["access.log"] = 5 }));
        };
        Task StartMonitor() => (Task)typeof(LiveLogMonitorService)
            .GetMethod("OnStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(
                new LiveLogMonitorService(
                    NullLogger<LiveLogMonitorService>.Instance,
                    new ConfigurationBuilder().Build(),
                    fixture.Processor,
                    fixture.State,
                    fixture.Datasources,
                    fixture.Checker,
                    fixture.RustHelper,
                    fixture.RepairOwner,
                    (ISignalRNotificationService)(object)fixture.Notifications),
                new object[] { CancellationToken.None })!;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(StartMonitor);
        await StartMonitor().WaitAsync(_wait);

        Assert.Equal(
            new Dictionary<string, long> { ["access.log"] = 5 },
            fixture.State.GetLogSourcePositions("beta"));
    }

    [Fact]
    public async Task FreshInstallSeed_AResetToBeginningDuringSeedingSticksAsync()
    {
        using var fixture = new ControllerFixture();
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 3)));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.BetaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 5)));
        var alphaCounting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.RustHelper.CountHandler = async (path, _) =>
        {
            if (path == fixture.AlphaLogPath)
            {
                alphaCounting.SetResult();
                await release.Task;
                return new LogLineCountResult(3, 1, new Dictionary<string, long> { ["access.log"] = 3 });
            }
            return new LogLineCountResult(5, 1, new Dictionary<string, long> { ["access.log"] = 5 });
        };
        var monitor = new LiveLogMonitorService(
            NullLogger<LiveLogMonitorService>.Instance,
            new ConfigurationBuilder().Build(),
            fixture.Processor,
            fixture.State,
            fixture.Datasources,
            fixture.Checker,
            fixture.RustHelper,
            fixture.RepairOwner,
            (ISignalRNotificationService)(object)fixture.Notifications);
        var seed = (Task)typeof(LiveLogMonitorService)
            .GetMethod("OnStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(monitor, new object[] { CancellationToken.None })!;
        await alphaCounting.Task.WaitAsync(_wait);

        await fixture.Processor.ResetLogPosition("beta");
        release.SetResult();
        await seed.WaitAsync(_wait);

        // The reset keeps the series it found at 0, so the seed sees a settled datasource and skips it.
        Assert.Equal(
            new Dictionary<string, long> { ["access.log"] = 0 },
            fixture.State.GetLogSourcePositions("beta"));
        Assert.DoesNotContain(fixture.BetaLogPath, fixture.RustHelper.CountRequests);
    }

    public sealed record SeedCase(string Name, string[] Steps, bool BetaSeeded);

    public static TheoryData<SeedCase> SeedCases => new()
    {
        new SeedCase("a fresh install seeds a datasource with logs", ["logs", "start"], true),
        new SeedCase("a stop during the seed count seeds the datasource at the next start", ["logs", "start-stopped", "start"], true),
        new SeedCase("an empty log folder at the first start, then a LogEntries reset", ["start", "logs", "pass", "db-reset", "start"], false),
        new SeedCase("a missing log folder at the first start, then a LogEntries reset", ["no-folder", "start", "logs", "pass", "db-reset", "start"], false),
        new SeedCase("a failed count at the first start, then a LogEntries reset", ["logs", "start-count-fails", "pass", "db-reset", "start"], false),
        new SeedCase("positions saved before the first start, then a LogEntries reset", ["logs", "partial", "start", "db-reset", "start"], false),
        new SeedCase("a restart before any pass, then a reset to the beginning and a restart", ["logs", "start", "start", "reset", "start"], false),
        new SeedCase("a restart before any pass, a pass, then a per-table LogEntries reset", ["logs", "start", "start", "pass", "db-reset-table", "start"], false),
        new SeedCase("a stop during the seed count, then a LogEntries reset", ["logs", "start-stopped", "db-reset", "start"], false),
        new SeedCase("a failed count, then a log file delete and a service's log removal", ["logs", "start-count-fails", "delete", "removal", "start"], true),
        new SeedCase("a failed count, then a reset to the beginning that finds no log", ["logs", "start-count-fails", "no-folder", "reset", "logs", "start"], false),
    };

    [Theory]
    [MemberData(nameof(SeedCases))]
    public async Task FreshInstallSeed_SettlesEachDatasourceOnceAsync(SeedCase seedCase)
    {
        using var fixture = new ControllerFixture();
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 3)));
        Exception? betaCountFailure = null;
        fixture.RustHelper.CountHandler = (path, _) =>
        {
            if (path == fixture.BetaLogPath && betaCountFailure is { } failure)
            {
                betaCountFailure = null;
                throw failure;
            }
            var perStem = new Dictionary<string, long>();
            foreach (var file in Directory.GetFiles(path))
            {
                if (LogSourceLayout.LogicalStem(Path.GetFileName(file)) is { } stem)
                {
                    perStem[stem] = perStem.GetValueOrDefault(stem) + File.ReadAllText(file).Count(c => c == '\n');
                }
            }
            return Task.FromResult(new LogLineCountResult(perStem.Values.Sum(), perStem.Count, perStem));
        };
        Task StartMonitor() => (Task)typeof(LiveLogMonitorService)
            .GetMethod("OnStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(
                new LiveLogMonitorService(
                    NullLogger<LiveLogMonitorService>.Instance,
                    new ConfigurationBuilder().Build(),
                    fixture.Processor,
                    fixture.State,
                    fixture.Datasources,
                    fixture.Checker,
                    fixture.RustHelper,
                    fixture.RepairOwner,
                    (ISignalRNotificationService)(object)fixture.Notifications),
                new object[] { CancellationToken.None })!;

        var countsBeforeLastStart = 0;
        foreach (var step in seedCase.Steps)
        {
            switch (step)
            {
                case "logs":
                    Directory.CreateDirectory(fixture.BetaLogPath);
                    await File.WriteAllTextAsync(
                        Path.Combine(fixture.BetaLogPath, "access.log"),
                        string.Concat(Enumerable.Repeat("x\n", 5)));
                    break;
                case "no-folder":
                    Directory.Delete(fixture.BetaLogPath, recursive: true);
                    break;
                case "start":
                    countsBeforeLastStart = fixture.RustHelper.CountRequests.Count;
                    await StartMonitor().WaitAsync(_wait);
                    break;
                case "start-count-fails":
                    betaCountFailure = new InvalidOperationException("Injected count failure.");
                    await StartMonitor().WaitAsync(_wait);
                    break;
                case "start-stopped":
                    // The app stops while it counts beta's logs.
                    betaCountFailure = new OperationCanceledException();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(StartMonitor);
                    break;
                case "pass":
                    fixture.State.RecordLogIngestPass(
                        "beta",
                        new Dictionary<string, long> { ["access.log"] = 5 },
                        5,
                        diagnostics: null);
                    break;
                case "partial":
                    // A pass that saved part of its work before it ended.
                    fixture.State.SetLogSourcePositions("beta", new Dictionary<string, long> { ["access.log"] = 2 });
                    break;
                case "reset":
                    await fixture.Processor.ResetLogPosition("beta");
                    break;
                case "delete":
                    // What a log file delete saves when no read line survives it.
                    fixture.State.SetLogSourcePositions("beta", new Dictionary<string, long>());
                    break;
                case "removal":
                    fixture.State.ClearLogSourcePositions("beta", ["steam-access.log"]);
                    break;
                case "db-reset":
                    fixture.State.ClearLogProcessingPositions();
                    break;
                case "db-reset-table":
                    // The per-table LogEntries reset's position writes.
                    foreach (var name in new[] { "alpha", "beta" })
                    {
                        fixture.State.SetLogSourcePositions(name, new Dictionary<string, long>());
                        fixture.State.SetLogPosition(name, 0);
                        fixture.State.SetLogTotalLines(name, 0);
                    }
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(seedCase), step, "Unknown seed step");
            }
        }

        var countedAtLastStart = fixture.RustHelper.CountRequests.Skip(countsBeforeLastStart).ToList();
        if (seedCase.BetaSeeded)
        {
            Assert.Equal(
                new Dictionary<string, long> { ["access.log"] = 5 },
                fixture.State.GetLogSourcePositions("beta"));
            Assert.Contains(fixture.BetaLogPath, countedAtLastStart);
        }
        else
        {
            // A reset to the beginning keeps the series it found at 0; nothing past 0 means no seed.
            Assert.All(fixture.State.GetLogSourcePositions("beta").Values, position => Assert.Equal(0, position));
            Assert.DoesNotContain(fixture.BetaLogPath, countedAtLastStart);
        }
    }

    [Fact]
    public void FreshInstallSeed_TheListedMarkerSurvivesASave()
    {
        var listed = new AppState();
        listed.LogProcessing.SeedPendingDatasources = new HashSet<string>();

        Assert.NotNull(JsonSerializer.Deserialize<AppState>(JsonSerializer.Serialize(listed))!
            .LogProcessing.SeedPendingDatasources);
        Assert.Null(JsonSerializer.Deserialize<AppState>(JsonSerializer.Serialize(new AppState()))!
            .LogProcessing.SeedPendingDatasources);
    }

    // A log run that cannot start for a reason other than "busy" is refused at once with the words the
    // route gave before. Thrown from a start run by the queue, the refusal reaches the caller unchanged and goes out
    // as a 503 that carries its key.
    [Fact]
    public async Task StartAll_WithNoDatasourceEnabled_IsRefusedWithItsKeyAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"logs-controller-start-refused-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["LanCache:DataSources:0:Name"] = "alpha",
                    ["LanCache:DataSources:0:CachePath"] = Path.Combine(root, "alpha-cache"),
                    ["LanCache:DataSources:0:LogPath"] = Path.Combine(root, "alpha-logs"),
                    ["LanCache:DataSources:0:Enabled"] = "false"
                })
                .Build();
            var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)pathResolver).Root = root;
            var datasources = new DatasourceService(configuration, pathResolver, NullLogger<DatasourceService>.Instance);
            Assert.Empty(datasources.GetDatasources());
            var processor = new RustLogProcessorService(
                NullLogger<RustLogProcessorService>.Instance,
                pathResolver,
                notifications: null!,
                stateService: null!,
                serviceProvider: null!,
                rustProcessHelper: null!,
                datasources,
                operationTracker: null!,
                TimeProvider.System);

            var refusal = await Assert.ThrowsAsync<ServiceUnavailableException>(() => processor.StartAllInBackgroundAsync());
            Assert.Equal("errors.logs.startFailed", refusal.StageKey);

            var tracker = new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            var queue = new OperationWaitlistService(
                tracker,
                OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
                NullLogger<OperationWaitlistService>.Instance);
            var startRefusal = await Assert.ThrowsAsync<ServiceUnavailableException>(() => queue.EnqueueAsync(
                OperationType.LogProcessing, ConflictScope.Bulk(), "Log Processing",
                processor.StartAllInBackgroundAsync, OperationRequestKey.Plain));
            Assert.Equal("errors.logs.startFailed", startRefusal.StageKey);
            Assert.Empty(tracker.GetActiveOperations());

            Task Throw(HttpContext context) => throw startRefusal;
            var middleware = new GlobalExceptionMiddleware(
                Throw,
                NullLogger<GlobalExceptionMiddleware>.Instance,
                DispatchProxy.Create<IHostEnvironment, NullReturningProxy>());
            var httpContext = new DefaultHttpContext();
            httpContext.Response.Body = new MemoryStream();
            await middleware.InvokeAsync(httpContext);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, httpContext.Response.StatusCode);
            httpContext.Response.Body.Position = 0;
            using var body = await JsonDocument.ParseAsync(httpContext.Response.Body);
            Assert.Equal("errors.logs.startFailed", body.RootElement.GetProperty("stageKey").GetString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Both log routes hand their start to the queue, which checks and starts under one lock, so a log run
    // never starts beside a cache clear, database reset, history upgrade or another log run. The route
    // checks nothing and starts nothing itself.
    [Theory]
    [InlineData(null)]
    [InlineData("alpha")]
    public async Task ProcessLogs_EntersTheQueueAndParksThereAsync(string? datasourceName)
    {
        var waiting = new OperationStartResponse { OperationId = Guid.NewGuid(), Status = OperationStartStatus.Queued };
        var queue = new RecordingOperationWaitlist(waiting);
        using var fixture = new ControllerFixture(operationQueue: queue);

        var result = await ProcessLogsAsync(fixture.Controller, datasourceName);

        var accepted = Assert.IsType<AcceptedResult>(result);
        Assert.Same(waiting, accepted.Value);
        Assert.Equal(OperationType.LogProcessing, queue.Type);
        Assert.Equal(ConflictScope.Bulk(), queue.Scope);
        Assert.Equal(datasourceName, queue.Target);
        Assert.False(fixture.Processor.IsProcessing);
        Assert.Empty(fixture.Tracker.GetActiveOperations(OperationType.LogProcessing));
    }

    // A log run with nothing in its way starts at once and answers with the running operation's id.
    [Theory]
    [InlineData(null)]
    [InlineData("alpha")]
    public async Task ProcessLogs_ThatStartsAtOnceAnswersWithTheRunningIdAsync(string? datasourceName)
    {
        var operationId = Guid.NewGuid();
        var queue = new RecordingOperationWaitlist(new OperationStartResponse { OperationId = operationId, Status = OperationStartStatus.Started });
        using var fixture = new ControllerFixture(operationQueue: queue);

        var result = await ProcessLogsAsync(fixture.Controller, datasourceName);

        var response = Assert.IsType<OperationResponse>(Assert.IsType<AcceptedResult>(result).Value);
        Assert.Equal(operationId, response.OperationId);
        Assert.Equal(OperationStatus.Running, response.Status);
    }

    private static Task<IActionResult> ProcessLogsAsync(LogsController controller, string? datasourceName) =>
        datasourceName is null
            ? controller.ProcessAllLogsAsync()
            : controller.ProcessDatasourceLogsAsync(datasourceName);

    [Fact]
    public async Task ServiceCountsRoutes_UseDatasourceProgressFileAcrossRepeatedCallsAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.CreateLogManagerBinary();
        fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
        {
            string outputFile = launch.ArgumentList[2];
            await File.WriteAllTextAsync(outputFile, "{\"service_counts\":{\"steam\":4}}", cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        ActionResult<List<DatasourceServiceCountsResponse>> first =
            await fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
        ActionResult<List<DatasourceServiceCountsResponse>> second =
            await fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);

        List<DatasourceServiceCountsResponse> firstRows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
            Assert.IsType<OkObjectResult>(first.Result).Value);
        List<DatasourceServiceCountsResponse> secondRows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
            Assert.IsType<OkObjectResult>(second.Result).Value);
        Assert.All(firstRows, row =>
        {
            Assert.False(row.CountFailed);
            Assert.Equal(4UL, row.ServiceCounts["steam"]);
        });
        Assert.All(secondRows, row =>
        {
            Assert.False(row.CountFailed);
            Assert.Equal(4UL, row.ServiceCounts["steam"]);
        });

        string expectedAlpha = Path.Combine(fixture.OperationsPath, "log_count_progress_alpha.json");
        string expectedBeta = Path.Combine(fixture.OperationsPath, "log_count_progress_beta.json");
        HashSet<string> expectedPair = new(StringComparer.Ordinal) { expectedAlpha, expectedBeta };
        Assert.Equal(4, fixture.RustHelper.TrackedProgressEventArgs.Count);
        Assert.Equal(
            expectedPair,
            fixture.RustHelper.TrackedProgressEventArgs.Take(2).Select(args => args[2]).ToHashSet(StringComparer.Ordinal));
        Assert.Equal(
            expectedPair,
            fixture.RustHelper.TrackedProgressEventArgs.Skip(2).Select(args => args[2]).ToHashSet(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ServiceLogCounts_RoutesAndBackgroundCallUseOneMinuteSilenceLimitAsync()
    {
        using var fixture = new ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();
        fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
        {
            await File.WriteAllTextAsync(launch.ArgumentList[2], "{\"service_counts\":{\"steam\":2}}", cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        Assert.Null(RustProcessHelper.ChildSilenceLimit.Value);

        await fixture.Controller.GetServiceCountsAsync(CancellationToken.None);
        await fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
        Dictionary<string, long> background = await fixture.CacheManagement.GetServiceLogCountsAsync(
            forceRefresh: false,
            CancellationToken.None);

        Assert.Equal(2L, background["steam"]);
        Assert.Equal(3, fixture.RustHelper.RecordedSilenceLimits.Count);
        Assert.All(fixture.RustHelper.RecordedSilenceLimits, limit => Assert.Equal(TimeSpan.FromMinutes(1), limit));
    }

    [Fact]
    public async Task ServiceLogCounts_SilenceStopReportsCountFailedAndReleasesLocksForNextCallAsync()
    {
        using var fixture = new ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();
        int starts = 0;
        fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
        {
            if (Interlocked.Increment(ref starts) == 1)
            {
                throw new ServiceUnavailableException("stopped without progress")
                {
                    StageKey = RustProcessHelper.SilenceStopStageKey
                };
            }

            await File.WriteAllTextAsync(launch.ArgumentList[2], "{\"service_counts\":{\"steam\":6}}", cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        ActionResult<List<DatasourceServiceCountsResponse>> first =
            await fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
        DatasourceServiceCountsResponse firstRow = Assert.Single(
            Assert.IsType<List<DatasourceServiceCountsResponse>>(Assert.IsType<OkObjectResult>(first.Result).Value));
        Assert.True(firstRow.CountFailed);

        ActionResult<List<DatasourceServiceCountsResponse>> second =
            await fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
        DatasourceServiceCountsResponse secondRow = Assert.Single(
            Assert.IsType<List<DatasourceServiceCountsResponse>>(Assert.IsType<OkObjectResult>(second.Result).Value));
        Assert.False(secondRow.CountFailed);
        Assert.Equal(6UL, secondRow.ServiceCounts["steam"]);
    }

    [Fact]
    public async Task ServiceLogCounts_RouteAnswersCountFailedAfterSilentBackgroundCountStopsAsync()
    {
        using var fixture = new ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();
        var backgroundStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBackground = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        fixture.RustHelper.TrackedProgressEventHandler = async (_, cancellationToken) =>
        {
            if (Interlocked.Increment(ref starts) == 1)
            {
                backgroundStarted.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await releaseBackground.Task.WaitAsync(_wait, cancellationToken);
            }

            throw new ServiceUnavailableException("stopped without progress")
            {
                StageKey = RustProcessHelper.SilenceStopStageKey
            };
        };

        Task<Dictionary<string, long>> background = Task.Run(
            () => fixture.CacheManagement.GetServiceLogCountsAsync(forceRefresh: false, CancellationToken.None));
        await backgroundStarted.Task.WaitAsync(_wait);

        Task<ActionResult<List<DatasourceServiceCountsResponse>>> route = Task.Run(
            () => fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None));
        await Task.Delay(50);
        Assert.False(route.IsCompleted);

        releaseBackground.TrySetResult();
        await Assert.ThrowsAsync<ServiceUnavailableException>(() => background.WaitAsync(_wait));

        ActionResult<List<DatasourceServiceCountsResponse>> reply = await route.WaitAsync(_wait);
        DatasourceServiceCountsResponse row = Assert.Single(
            Assert.IsType<List<DatasourceServiceCountsResponse>>(Assert.IsType<OkObjectResult>(reply.Result).Value));
        Assert.True(row.CountFailed);
    }

    [Fact]
    public async Task ServiceLogCounts_FailuresReportCountFailedOnByDatasourceAndStageKeyOnAggregateAsync()
    {
        // Case 1: child exits non-zero on alpha while beta succeeds.
        using (var fixture = new ControllerFixture())
        {
            fixture.CreateLogManagerBinary();
            fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
            {
                if (launch.ArgumentList[1] == fixture.AlphaLogPath)
                {
                    return new ProcessExecutionResult { ExitCode = 1, Error = "count error" };
                }

                await File.WriteAllTextAsync(launch.ArgumentList[2], "{\"service_counts\":{\"steam\":3}}", cancellationToken);
                return new ProcessExecutionResult { ExitCode = 0 };
            };

            List<DatasourceServiceCountsResponse> rows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None)).Result).Value);
            Assert.True(rows.Single(row => row.Datasource == "alpha").CountFailed);
            Assert.False(rows.Single(row => row.Datasource == "beta").CountFailed);
            Assert.Equal(3UL, rows.Single(row => row.Datasource == "beta").ServiceCounts["steam"]);

            await LogCountOrListingFailedTests.AssertRefusedAsync(
                () => fixture.Controller.GetServiceCountsAsync(CancellationToken.None));
        }

        // Case 2: log_manager binary is missing.
        using (var fixture = new ControllerFixture(includeBeta: false))
        {
            List<DatasourceServiceCountsResponse> rows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None)).Result).Value);
            Assert.True(Assert.Single(rows).CountFailed);

            await LogCountOrListingFailedTests.AssertRefusedAsync(
                () => fixture.Controller.GetServiceCountsAsync(CancellationToken.None));
        }

        // Case 3: child exits 0 without writing the progress file (no invalidation).
        using (var fixture = new ControllerFixture(includeBeta: false))
        {
            fixture.CreateLogManagerBinary();
            fixture.RustHelper.TrackedProgressEventHandler = (_, _) =>
                Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });

            List<DatasourceServiceCountsResponse> rows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None)).Result).Value);
            Assert.True(Assert.Single(rows).CountFailed);

            await LogCountOrListingFailedTests.AssertRefusedAsync(
                () => fixture.Controller.GetServiceCountsAsync(CancellationToken.None));
        }

        // Case 4: folder check stalls (ServiceUnavailableException from LogMount).
        using (var fixture = new ControllerFixture())
        {
            fixture.CreateLogManagerBinary();
            fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
            {
                await File.WriteAllTextAsync(launch.ArgumentList[2], "{\"service_counts\":{\"steam\":2}}", cancellationToken);
                return new ProcessExecutionResult { ExitCode = 0 };
            };

            LogMountCanceledAskTests.HeldRead stalled = await LogMountCanceledAskTests.CanceledReadAsync(fixture.AlphaLogPath);
            try
            {
                List<DatasourceServiceCountsResponse> rows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                    Assert.IsType<OkObjectResult>((await fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None)).Result).Value);
                Assert.True(rows.Single(row => row.Datasource == "alpha").CountFailed);
                Assert.False(rows.Single(row => row.Datasource == "beta").CountFailed);

                await LogCountOrListingFailedTests.AssertRefusedAsync(
                    () => fixture.Controller.GetServiceCountsAsync(CancellationToken.None));
            }
            finally
            {
                stalled.Answer(1);
            }
        }
    }

    [Fact]
    public async Task ServiceLogCounts_CallerCancellationThrowsWithoutErrorLogAsync()
    {
        var rustLogger = new CapturingLogger<RustProcessHelper>();
        var cacheLogger = new CapturingLogger<CacheManagementService>();
        var controllerLogger = new CapturingLogger<LogsController>();
        using var fixture = new ControllerFixture(
            includeBeta: false,
            rustLogger: rustLogger,
            cacheLogger: cacheLogger,
            controllerLogger: controllerLogger);
        fixture.CreateLogManagerBinary();

        // Each cancel waits until the count child is running, so it lands inside the child run and
        // not in the mount check that comes before it.
        TaskCompletionSource childStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.RustHelper.TrackedProgressEventHandler = async (_, cancellationToken) =>
        {
            childStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        using (var cancelBackground = new CancellationTokenSource())
        {
            Task<Dictionary<string, long>> background = fixture.CacheManagement.GetServiceLogCountsAsync(
                forceRefresh: false,
                cancelBackground.Token);
            await childStarted.Task.WaitAsync(_wait);
            await cancelBackground.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => background.WaitAsync(_wait));
        }

        childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var cancelPerDatasource = new CancellationTokenSource())
        {
            Task<Dictionary<string, ServiceLogCounts?>?> perDatasource =
                fixture.CacheManagement.TryGetServiceLogCountsByDatasourceAsync(
                    fixture.Datasources.GetDatasources(),
                    cancellationToken: cancelPerDatasource.Token);
            await childStarted.Task.WaitAsync(_wait);
            await cancelPerDatasource.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => perDatasource.WaitAsync(_wait));
        }

        childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var cancelRoute = new CancellationTokenSource())
        {
            Task<ActionResult<List<DatasourceServiceCountsResponse>>> route =
                fixture.Controller.GetServiceCountsByDatasourceAsync(cancelRoute.Token);
            await childStarted.Task.WaitAsync(_wait);
            await cancelRoute.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => route.WaitAsync(_wait));
        }

        Assert.DoesNotContain(rustLogger.Entries, entry => entry.Level >= LogLevel.Error);
        Assert.DoesNotContain(cacheLogger.Entries, entry => entry.Level >= LogLevel.Error);
        Assert.DoesNotContain(controllerLogger.Entries, entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task ServiceLogCounts_InvalidationBeforeResultReadRecountsOnceAsync()
    {
        using var fixture = new ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();
        int starts = 0;
        fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
        {
            int startNumber = Interlocked.Increment(ref starts);
            string outputFile = launch.ArgumentList[2];
            await File.WriteAllTextAsync(outputFile, "{\"service_counts\":{\"steam\":7}}", cancellationToken);
            if (startNumber == 1)
            {
                await fixture.CacheManagement.InvalidateServiceCountsAsync();
            }

            return new ProcessExecutionResult { ExitCode = 0 };
        };

        ActionResult<List<DatasourceServiceCountsResponse>> reply =
            await fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
        DatasourceServiceCountsResponse row = Assert.Single(
            Assert.IsType<List<DatasourceServiceCountsResponse>>(Assert.IsType<OkObjectResult>(reply.Result).Value));

        Assert.False(row.CountFailed);
        Assert.Equal(7UL, row.ServiceCounts["steam"]);
        Assert.Equal(2, starts);
    }

    [Fact]
    public async Task GetLogPositions_CountsOnceAndReusesSavedTotalOnSecondCallAsync()
    {
        using var fixture = new ControllerFixture(includeBeta: false);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(42, 1, new Dictionary<string, long>()));

        IActionResult first = await fixture.Controller.GetLogPositionsAsync(CancellationToken.None);
        IActionResult second = await fixture.Controller.GetLogPositionsAsync(CancellationToken.None);

        DatasourceLogPositionResponse firstRow = Assert.Single(
            Assert.IsType<List<DatasourceLogPositionResponse>>(Assert.IsType<OkObjectResult>(first).Value));
        DatasourceLogPositionResponse secondRow = Assert.Single(
            Assert.IsType<List<DatasourceLogPositionResponse>>(Assert.IsType<OkObjectResult>(second).Value));

        Assert.Equal(42, firstRow.TotalLines);
        Assert.Equal(42, secondRow.TotalLines);
        Assert.Single(fixture.RustHelper.CountRequests);
    }

    [Fact]
    public async Task GetLogPositions_ACountThatFailsLeavesTheOtherDatasourcesRowReadableAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.RustHelper.CountHandler = (path, _) => path == fixture.AlphaLogPath
            ? throw new RustProcessException("log_service_manager", 1, "fixture failure", "count-lines")
            : Task.FromResult(new LogLineCountResult(42, 1, new Dictionary<string, long>()));

        IActionResult? result = null;
        Exception? failure = await Record.ExceptionAsync(async () =>
            result = await fixture.Controller.GetLogPositionsAsync(CancellationToken.None));

        Assert.Null(failure);
        List<DatasourceLogPositionResponse> rows = Assert.IsType<List<DatasourceLogPositionResponse>>(
            Assert.IsType<OkObjectResult>(result).Value);
        Assert.True(rows.Single(row => row.Datasource == "alpha").TotalLinesUnknown);
        DatasourceLogPositionResponse beta = rows.Single(row => row.Datasource == "beta");
        Assert.Equal(42, beta.TotalLines);
        Assert.False(beta.TotalLinesUnknown);
    }

    [Fact]
    public async Task GetLogPositions_DoesNotOverwriteTotalWrittenWhileCountRanAsync()
    {
        using var fixture = new ControllerFixture(includeBeta: false);
        fixture.RustHelper.CountHandler = (_, _) =>
        {
            fixture.State.SetLogTotalLines("alpha", 999);
            return Task.FromResult(new LogLineCountResult(42, 1, new Dictionary<string, long>()));
        };

        IActionResult result = await fixture.Controller.GetLogPositionsAsync(CancellationToken.None);
        DatasourceLogPositionResponse row = Assert.Single(
            Assert.IsType<List<DatasourceLogPositionResponse>>(Assert.IsType<OkObjectResult>(result).Value));

        Assert.Equal(999, fixture.State.GetLogTotalLines("alpha"));
        Assert.Equal(999, row.TotalLines);
    }

    [Fact]
    public async Task GetLogPositions_HoldsReadLockAcrossCountAndSaveAgainstRewriteAsync()
    {
        using var fixture = new ControllerFixture(includeBeta: false);
        var countStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.RustHelper.CountHandler = async (_, cancellationToken) =>
        {
            countStarted.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await finishCount.Task.WaitAsync(_wait, cancellationToken);
            return new LogLineCountResult(42, 1, new Dictionary<string, long>());
        };

        Task<IActionResult> positionsTask = Task.Run(
            () => fixture.Controller.GetLogPositionsAsync(CancellationToken.None));
        await countStarted.Task.WaitAsync(_wait);

        Task<LogFileLock> rewriteLockTask = fixture.RepairOwner.LockLogFilesAsync(
            operationId: null,
            OperationType.GameRemoval,
            LogFileLockKind.Rewrite,
            CancellationToken.None);
        await Task.Delay(50);
        Assert.False(rewriteLockTask.IsCompleted);

        finishCount.TrySetResult();
        await using (LogFileLock rewriteLock = await rewriteLockTask.WaitAsync(_wait))
        {
            // The Read lock held through the save, so the counted total is already saved when Rewrite arrives.
            Assert.Equal(42, fixture.State.GetLogTotalLines("alpha"));
            fixture.State.SetLogTotalLines("alpha", 5);
        }

        Assert.IsType<OkObjectResult>(await positionsTask.WaitAsync(_wait));
        Assert.Equal(5, fixture.State.GetLogTotalLines("alpha"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetLogPositions_AnswersWithinBudgetWhileRewriteHoldsLogsAsync(bool includeBeta)
    {
        using var fixture = new ControllerFixture(includeBeta: includeBeta);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(42, 1, new Dictionary<string, long>()));

        await using LogFileLock rewriteLock = await HoldStepAsync(fixture);

        var stopwatch = Stopwatch.StartNew();
        IActionResult result = await fixture.Controller.GetLogPositionsAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(15));
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"request took {stopwatch.Elapsed.TotalSeconds:0.0} s");
        List<DatasourceLogPositionResponse> rows = Assert.IsType<List<DatasourceLogPositionResponse>>(
            Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(includeBeta ? 2 : 1, rows.Count);
        Assert.Empty(fixture.RustHelper.CountRequests);
        Assert.Equal(0, fixture.State.GetLogTotalLines("alpha"));
        if (includeBeta)
        {
            Assert.Equal(0, fixture.State.GetLogTotalLines("beta"));
        }
    }

    [Fact]
    public async Task GetLogPositions_EndsWithinBudgetWhenRewriteReleasesRightBeforeBudgetEndsAsync()
    {
        using var fixture = new ControllerFixture(includeBeta: false);
        fixture.RustHelper.CountHandler = async (_, cancellationToken) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return new LogLineCountResult(50, 1, new Dictionary<string, long>());
        };

        LogFileLock rewriteLock = await HoldStepAsync(fixture);
        Task releaseTask = Task.Run(async () =>
        {
            await Task.Delay(LogMount.AnswerLimit - TimeSpan.FromMilliseconds(100));
            await rewriteLock.DisposeAsync();
        });

        var stopwatch = Stopwatch.StartNew();
        IActionResult result = await fixture.Controller.GetLogPositionsAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(15));
        stopwatch.Stop();
        await releaseTask.WaitAsync(_wait);

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"request took {stopwatch.Elapsed.TotalSeconds:0.0} s");
        DatasourceLogPositionResponse row = Assert.Single(
            Assert.IsType<List<DatasourceLogPositionResponse>>(Assert.IsType<OkObjectResult>(result).Value));
        Assert.Equal(0, row.TotalLines);
        Assert.Equal(0, fixture.State.GetLogTotalLines("alpha"));
    }

    [Fact]
    public async Task GetLogPositions_AnswersWithinBudgetDuringSlowRowsCountAndReusesSavedTotalAsync()
    {
        using var fixture = new ControllerFixture(includeBeta: false);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(42, 1, new Dictionary<string, long>()));

        await using (LogFileLock rowsLock = await fixture.RepairOwner.LockLogFilesAsync(
            operationId: null,
            OperationType.LogProcessing,
            LogFileLockKind.Rows,
            CancellationToken.None))
        {
            var stopwatch = Stopwatch.StartNew();
            IActionResult first = await fixture.Controller.GetLogPositionsAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(15));
            stopwatch.Stop();

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"request took {stopwatch.Elapsed.TotalSeconds:0.0} s");
            DatasourceLogPositionResponse firstRow = Assert.Single(
                Assert.IsType<List<DatasourceLogPositionResponse>>(Assert.IsType<OkObjectResult>(first).Value));
            Assert.Equal(0, firstRow.TotalLines);
            Assert.Empty(fixture.RustHelper.CountRequests);

            fixture.State.SetLogTotalLines("alpha", 77);
        }

        IActionResult second = await fixture.Controller.GetLogPositionsAsync(CancellationToken.None);
        DatasourceLogPositionResponse secondRow = Assert.Single(
            Assert.IsType<List<DatasourceLogPositionResponse>>(Assert.IsType<OkObjectResult>(second).Value));
        Assert.Equal(77, secondRow.TotalLines);
        Assert.Empty(fixture.RustHelper.CountRequests);
    }

    [Fact]
    public async Task GetLogPositions_DoesNotSaveDisabledDatasourceCountAsync()
    {
        using var fixture = new ControllerFixture();
        fixture.Datasources.GetDatasource("beta")!.Enabled = false;
        fixture.RustHelper.CountHandler = (logsPath, _) => Task.FromResult(
            new LogLineCountResult(logsPath == fixture.AlphaLogPath ? 12 : 33, 1, new Dictionary<string, long>()));

        IActionResult first = await fixture.Controller.GetLogPositionsAsync(CancellationToken.None);
        IActionResult second = await fixture.Controller.GetLogPositionsAsync(CancellationToken.None);

        List<DatasourceLogPositionResponse> firstRows = Assert.IsType<List<DatasourceLogPositionResponse>>(
            Assert.IsType<OkObjectResult>(first).Value);
        List<DatasourceLogPositionResponse> secondRows = Assert.IsType<List<DatasourceLogPositionResponse>>(
            Assert.IsType<OkObjectResult>(second).Value);

        Assert.Equal(12, firstRows.Single(row => row.Datasource == "alpha").TotalLines);
        Assert.Equal(33, firstRows.Single(row => row.Datasource == "beta").TotalLines);
        Assert.Equal(12, secondRows.Single(row => row.Datasource == "alpha").TotalLines);
        Assert.Equal(33, secondRows.Single(row => row.Datasource == "beta").TotalLines);
        Assert.Equal(12, fixture.State.GetLogTotalLines("alpha"));
        Assert.Equal(0, fixture.State.GetLogTotalLines("beta"));
        Assert.Single(fixture.RustHelper.CountRequests, path => path == fixture.AlphaLogPath);
        Assert.Equal(2, fixture.RustHelper.CountRequests.Count(path => path == fixture.BetaLogPath));
    }

    private sealed class RecordingOperationWaitlist(OperationStartResponse response) : IOperationWaitlist
    {
        public OperationType? Type { get; private set; }
        public ConflictScope? Scope { get; private set; }
        public string? Target { get; private set; }

        public Task<OperationStartResponse> EnqueueAsync(
            OperationType type,
            ConflictScope scope,
            string displayName,
            Func<Task<Guid?>> start,
            OperationRequestKey requestKey,
            bool reportRefusal = false,
            RunNotice? notice = null,
            string? target = null,
            CancellationToken cancellationToken = default)
        {
            Type = type;
            Scope = scope;
            Target = target;
            return Task.FromResult(response);
        }

        public Task<T> RunLockedAsync<T>(Func<Task<T>> section, CancellationToken cancellationToken) => section();

        public Task<OperationConflictResponse?> StartUnlessBusyAsync(
            OperationType type,
            ConflictScope scope,
            Func<Task<Guid?>> start,
            OperationRequestKey requestKey,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static Task<LogFileLock> HoldStepAsync(ControllerFixture fixture) =>
        fixture.RepairOwner.LockLogFilesAsync(
            null,
            OperationType.GameRemoval,
            LogFileLockKind.Rewrite,
            CancellationToken.None);

    internal static void SetRunFlag(RustLogProcessorService processor, bool value)
    {
        typeof(RustLogProcessorService)
            .GetProperty(nameof(RustLogProcessorService.IsProcessing))!
            .GetSetMethod(nonPublic: true)!
            .Invoke(processor, new object[] { value });
    }

    internal sealed class ControllerFixture : IDisposable
    {
        private readonly string _root;
        private readonly ServiceProvider _services;
        private readonly OperationStateService _repairOwner;
        private readonly bool _keepRoot;

        /// <param name="discoveryRoot">
        /// An app start over this folder: it finds its datasources in the cache and logs folders there, reads the
        /// state an earlier start saved, and keeps the folder for the next start.
        /// </param>
        /// <param name="searchFolders">Whether a start over <paramref name="discoveryRoot"/> searches the folders.</param>
        public ControllerFixture(
            Func<IPathResolver, NginxLogRotationService>? nginx = null,
            IOperationWaitlist? operationQueue = null,
            bool includeBeta = true,
            ILogger<RustProcessHelper>? rustLogger = null,
            ILogger<CacheManagementService>? cacheLogger = null,
            ILogger<LogsController>? controllerLogger = null,
            string? discoveryRoot = null,
            bool searchFolders = true)
        {
            _keepRoot = discoveryRoot is not null;
            _root = discoveryRoot ?? Path.Combine(Path.GetTempPath(), $"logs-controller-rust-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_root);
            AlphaLogPath = Path.Combine(_root, "alpha-logs");
            BetaLogPath = Path.Combine(_root, "beta-logs");
            Directory.CreateDirectory(AlphaLogPath);
            Directory.CreateDirectory(BetaLogPath);
            Directory.CreateDirectory(Path.Combine(_root, "alpha-cache"));
            Directory.CreateDirectory(Path.Combine(_root, "beta-cache"));

            var settings = new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = Path.Combine(_root, "alpha-cache"),
                ["LanCache:DataSources:0:LogPath"] = AlphaLogPath,
                ["LanCache:DataSources:0:Enabled"] = "true",
                ["NginxLogRotation:Enabled"] = "false"
            };
            if (includeBeta)
            {
                settings["LanCache:DataSources:1:Name"] = "beta";
                settings["LanCache:DataSources:1:CachePath"] = Path.Combine(_root, "beta-cache");
                settings["LanCache:DataSources:1:LogPath"] = BetaLogPath;
                settings["LanCache:DataSources:1:Enabled"] = "true";
            }
            if (discoveryRoot is not null)
            {
                settings = new Dictionary<string, string?>
                {
                    ["LanCache:AutoDiscoverDatasources"] = searchFolders ? "true" : "false",
                    ["LanCache:CachePath"] = Path.Combine(_root, "cache"),
                    ["LanCache:LogPath"] = Path.Combine(_root, "logs"),
                    ["NginxLogRotation:Enabled"] = "false"
                };
            }

            IConfigurationRoot configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(settings)
                .Build();

            IPathResolver pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)pathResolver).Root = _root;
            PathResolver = pathResolver;
            OperationsPath = pathResolver.GetOperationsDirectory();
            Directory.CreateDirectory(OperationsPath);

            State = _keepRoot
                ? StateTestMethods.CreateStateService(_root)
                : CreateStateService(_root, configuration, pathResolver);
            Datasources = ResolveDatasources(configuration, pathResolver, State);
            RustHelper = new FakeRustProcessHelper(pathResolver, rustLogger);

            Tracker = new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            OperationStateService? repairOwner = null;
            RustLogProcessorService? processor = null;
            _services = new ServiceCollection()
                .AddSingleton(_ => repairOwner!)
                .AddSingleton(_ => processor!)
                // A log reset forgets the marking record; no prefill rule is saved here, so it never reads rows.
                .AddSingleton(new PrefillSessionService(contextFactory: null!, NullLogger<PrefillSessionService>.Instance))
                .BuildServiceProvider();
            _repairOwner = repairOwner = new OperationStateService(
                NullLogger<OperationStateService>.Instance,
                configuration,
                State,
                _services.GetRequiredService<IServiceScopeFactory>(),
                DispatchProxy.Create<IHostApplicationLifetime, NullReturningProxy>(),
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                Tracker);
            _repairOwner.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
            Checker = new OperationConflictChecker(
                Tracker,
                _repairOwner,
                NullLogger<OperationConflictChecker>.Instance);

            Processor = processor = new RustLogProcessorService(
                NullLogger<RustLogProcessorService>.Instance,
                pathResolver,
                notifications: null!,
                State,
                _services,
                RustHelper,
                Datasources,
                Tracker,
                TimeProvider.System);
            NginxLogRotationService nginxRotation = nginx?.Invoke(pathResolver) ?? new NginxLogRotationService(
                NullLogger<NginxLogRotationService>.Instance,
                configuration,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                pathResolver);
            ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            Notifications = (RecordingNotificationProxy)(object)notifications;

            CacheManagement = new CacheManagementService(
                configuration,
                cacheLogger ?? NullLogger<CacheManagementService>.Instance,
                pathResolver,
                RustHelper,
                nginxRotation,
                Datasources,
                State,
                dbContextFactory: null!,
                gameCacheDetectionService: null!,
                Tracker,
                notifications,
                envFileReader: null!,
                Checker,
                new DatasourceCapabilityService(Datasources),
                CacheScanGateHarness.Idle(),
                _repairOwner,
                null!);

            Controller = new LogsController(
                Processor,
                rustLogRemovalService: null!,
                controllerLogger ?? NullLogger<LogsController>.Instance,
                pathResolver,
                RustHelper,
                Datasources,
                State,
                nginxRotation,
                operationQueue: operationQueue!,
                _repairOwner,
                CacheManagement,
                notifications);
        }

        public string AlphaLogPath { get; }
        public string BetaLogPath { get; }
        public string OperationsPath { get; }
        public IPathResolver PathResolver { get; }
        public DatasourceService Datasources { get; }
        public StateService State { get; }
        public FakeRustProcessHelper RustHelper { get; }
        public RustLogProcessorService Processor { get; }
        public UnifiedOperationTracker Tracker { get; }
        public OperationConflictChecker Checker { get; }
        public RecordingNotificationProxy Notifications { get; }
        public CacheManagementService CacheManagement { get; }
        public LogsController Controller { get; }
        public OperationStateService RepairOwner => _repairOwner;

        public void CreateLogManagerBinary()
        {
            string binaryPath = PathResolver.GetRustLogManagerPath();
            Directory.CreateDirectory(Path.GetDirectoryName(binaryPath)!);
            File.WriteAllText(binaryPath, string.Empty);
        }

        public string ResumePath(string datasourceName) =>
            Path.Combine(OperationsPath, $"rust_resume_{datasourceName}.json");

        public void WriteResume(string datasourceName, string contents) =>
            File.WriteAllText(ResumePath(datasourceName), contents);

        public void Dispose()
        {
            // A read the log mount gave up on keeps running once the mount answers, and it can still save state
            // under this root (a missing-sources warning writes state.json), so deleting the root first races it.
            StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(_root)
                .WaitAsync(TimeSpan.FromSeconds(30))
                .GetAwaiter()
                .GetResult();
            foreach (var operation in Tracker.GetActiveOperations())
            {
                Tracker.CompleteOperation(operation.Id, success: false, error: "Disposed test fixture");
            }
            _repairOwner.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            _services.Dispose();
            if (!_keepRoot)
            {
                Directory.Delete(_root, recursive: true);
            }
        }

        /// <summary>The datasources of one start, built by the service container as the app builds them.</summary>
        internal static DatasourceService ResolveDatasources(
            IConfiguration configuration,
            IPathResolver pathResolver,
            StateService state)
        {
            using ServiceProvider services = new ServiceCollection()
                .AddSingleton(configuration)
                .AddSingleton(pathResolver)
                .AddSingleton<ILogger<DatasourceService>>(NullLogger<DatasourceService>.Instance)
                .AddSingleton(state)
                .AddSingleton<DatasourceService>()
                .BuildServiceProvider();
            return services.GetRequiredService<DatasourceService>();
        }

        private static WriteFailingStateService CreateStateService(
            string root,
            IConfiguration configuration,
            IPathResolver pathResolver)
        {
            var dataProtection = DataProtectionProvider.Create(
                new DirectoryInfo(Path.Combine(root, "dp-keys")));
            var apiKeyService = new ApiKeyService(
                NullLogger<ApiKeyService>.Instance,
                configuration,
                pathResolver);
            var encryption = new SecureStateEncryptionService(
                dataProtection,
                apiKeyService,
                NullLogger<SecureStateEncryptionService>.Instance);
            var steamAuthStorage = new SteamAuthStorageService(
                NullLogger<SteamAuthStorageService>.Instance,
                pathResolver,
                encryption);
            var state = new WriteFailingStateService(
                NullLogger<StateService>.Instance,
                pathResolver,
                encryption,
                steamAuthStorage);

            var cachedState = typeof(StateService).GetField(
                "_cachedState",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            cachedState.SetValue(state, new AppState { SetupCompleted = true });
            return state;
        }
    }

    internal sealed class WriteFailingStateService : StateService
    {
        public WriteFailingStateService(
            ILogger<StateService> logger,
            IPathResolver pathResolver,
            SecureStateEncryptionService encryption,
            SteamAuthStorageService steamAuthStorage)
            : base(logger, pathResolver, encryption, steamAuthStorage)
        {
        }

        public bool FailWrites { get; set; }

        /// <summary>How many writes still succeed once <see cref="FailWrites"/> is set, before the writes fail.</summary>
        public int WritesBeforeFailure { get; set; }

        protected override void WriteState(string contents)
        {
            if (FailWrites && WritesBeforeFailure-- <= 0)
            {
                throw new IOException("Injected state write failure.");
            }

            base.WriteState(contents);
        }
    }

    internal sealed class FakeRustProcessHelper : RustProcessHelper
    {
        public FakeRustProcessHelper(IPathResolver pathResolver, ILogger<RustProcessHelper>? logger = null)
            : base(
                logger ?? NullLogger<RustProcessHelper>.Instance,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                pathResolver,
                operationTracker: null!)
        {
        }

        private readonly object _recordLock = new();

        public List<string> CountRequests { get; } = new();
        public List<string?> CountResumePaths { get; } = new();
        public List<DateTime?> CountSinceUtc { get; } = new();
        public List<string> DeleteRequests { get; } = new();
        public List<IReadOnlyList<string>> TrackedProgressEventArgs { get; } = new();
        public List<TimeSpan?> RecordedSilenceLimits { get; } = new();

        public Func<string, CancellationToken, Task<LogLineCountResult>> CountHandler { get; set; } =
            (_, _) => Task.FromResult(new LogLineCountResult(0, 0, new Dictionary<string, long>()));

        public Func<string, CancellationToken, Task<LogFileDeletionResult>> DeleteHandler { get; set; } =
            (_, _) => Task.FromResult(new LogFileDeletionResult(0));

        public Func<ProcessStartInfo, CancellationToken, Task<ProcessExecutionResult>>? TrackedProgressEventHandler { get; set; }

        public override Task<ProcessExecutionResult> ExecuteTrackedProcessWithProgressEventsAsync(
            ProcessStartInfo launch,
            Guid? operationId,
            Func<RustProgressEvent, Task>? onProgressEvent,
            string processLabel = "rust",
            CancellationToken cancellationToken = default)
        {
            lock (_recordLock)
            {
                TrackedProgressEventArgs.Add(launch.ArgumentList.ToArray());
                RecordedSilenceLimits.Add(ChildSilenceLimit.Value);
            }
            if (TrackedProgressEventHandler != null)
            {
                return TrackedProgressEventHandler(launch, cancellationToken);
            }

            return base.ExecuteTrackedProcessWithProgressEventsAsync(
                launch,
                operationId,
                onProgressEvent,
                processLabel,
                cancellationToken);
        }

        public override Task<LogLineCountResult> CountLogLinesAsync(
            string logsPath,
            string? resumePath = null,
            DateTime? sinceUtc = null,
            CancellationToken cancellationToken = default)
        {
            lock (_recordLock)
            {
                CountRequests.Add(logsPath);
                CountResumePaths.Add(resumePath);
                CountSinceUtc.Add(sinceUtc);
            }
            return CountHandler(logsPath, cancellationToken);
        }

        public override Task<LogFileDeletionResult> DeleteLogFileAsync(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            lock (_recordLock)
            {
                DeleteRequests.Add(filePath);
            }
            return DeleteHandler(filePath, cancellationToken);
        }
    }

    /// <summary>
    /// One host nginx writer over the test logs. Its reopen completes <see cref="ReopenReached"/>
    /// and then waits for <see cref="ReleaseReopen"/>.
    /// </summary>
    internal sealed class ReopenWaitingNginx : NginxLogRotationService
    {
        public ReopenWaitingNginx(IPathResolver pathResolver)
            : base(
                NullLogger<NginxLogRotationService>.Instance,
                new ConfigurationBuilder().Build(),
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                pathResolver)
        {
        }

        public TaskCompletionSource ReopenReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseReopen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Runs while the delete looks for the log files' writer.</summary>
        public Action? DuringWriterSearch { get; set; }
        /// <summary>The writer search blocks until the process is killed, as a host read on a stuck process does.</summary>
        public bool HangWriterSearch { get; set; }
        /// <summary>The exit code of the reopen signal; the real signal exits non-zero when the writer is gone.</summary>
        public int ReopenExitCode { get; set; }
        protected override bool CanProbeHostWriters => true;

        protected override async Task<ProcessCommandResult> RunProcessAsync(
            ProcessStartInfo start,
            string label,
            CancellationToken cancellationToken = default)
        {
            switch (label)
            {
                case "host nginx writer identity":
                    DuringWriterSearch?.Invoke();
                    if (HangWriterSearch)
                    {
                        // TaskCompletionSource.Task takes no token
                        return await new TaskCompletionSource<ProcessCommandResult>().Task.WaitAsync(cancellationToken);
                    }
                    return new ProcessCommandResult { ExitCode = 0, Output = "4242|waiting\n" };
                case "host nginx verified reopen":
                    ReopenReached.SetResult();
                    // TaskCompletionSource.Task takes no token
                    await ReleaseReopen.Task.WaitAsync(cancellationToken);
                    return new ProcessCommandResult { ExitCode = ReopenExitCode };
                default:
                    throw new InvalidOperationException($"Unexpected nginx command: {label}");
            }
        }
    }

}
