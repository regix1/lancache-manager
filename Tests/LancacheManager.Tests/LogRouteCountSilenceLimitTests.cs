using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies that log line counts run by position-reset and log-file-delete routes apply
/// <see cref="RustProcessHelper.LogCountSilenceLimit"/> so a silent child releases the log lock,
/// and that log deletion clears the silence limit before launching the delete child.
/// </summary>
public sealed class LogRouteCountSilenceLimitTests
{
    private static readonly TimeSpan ActionWindow = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ResetPositionToEnd_SilentCountStopsAndReleasesTheLogsAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "line1\nline2\n");
        var mountAnswers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.RustHelper.CountHandler = async (_, cancellationToken) =>
        {
            if (RustProcessHelper.ChildSilenceLimit.Value == RustProcessHelper.LogCountSilenceLimit)
            {
                throw new ServiceUnavailableException("log_manager wrote no progress and used no CPU time, so it was stopped")
                {
                    StageKey = RustProcessHelper.SilenceStopStageKey
                };
            }

            // TaskCompletionSource.Task takes no token
            await mountAnswers.Task.WaitAsync(cancellationToken);
            return new LogLineCountResult(2, 1, new Dictionary<string, long> { ["access.log"] = 2 });
        };

        Task<IActionResult> reset = Task.Run(() => fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha",
            new UpdateLogPositionRequest { Position = 1 }));
        try
        {
            Task finished = await Task.WhenAny(reset, Task.Delay(ActionWindow));
            Assert.Same(reset, finished);
            ServiceUnavailableException refusal = await Assert.ThrowsAsync<ServiceUnavailableException>(() => reset);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, refusal.StageKey);

            Task logsFree = fixture.RepairOwner.WaitForLogStepAsync(active: false, CancellationToken.None);
            bool freed = await Task.WhenAny(logsFree, Task.Delay(TimeSpan.FromSeconds(1))) == logsFree;
            Assert.True(freed, "the Rows log lock stayed held after the silent count stopped");
            Assert.Equal(0, fixture.State.GetLogPosition("alpha"));
        }
        finally
        {
            mountAnswers.TrySetResult();
            await Record.ExceptionAsync(() => reset.WaitAsync(ActionWindow));
        }
    }

    [Fact]
    public async Task DeleteLogFile_CountUsesSilenceLimitAndDeleteRunsWithoutLimitAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        string logPath = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(logPath, "line1\n");

        TimeSpan? countSilenceLimit = null;
        TimeSpan? deleteSilenceLimit = TimeSpan.FromSeconds(99);
        fixture.RustHelper.CountHandler = (_, _) =>
        {
            countSilenceLimit = RustProcessHelper.ChildSilenceLimit.Value;
            return Task.FromResult(new LogLineCountResult(1, 1, new Dictionary<string, long> { ["access.log"] = 1 }));
        };
        fixture.RustHelper.DeleteHandler = (path, _) =>
        {
            deleteSilenceLimit = RustProcessHelper.ChildSilenceLimit.Value;
            long bytes = new FileInfo(path).Length;
            File.Delete(path);
            return Task.FromResult(new LogFileDeletionResult(bytes));
        };

        IActionResult result = await fixture.Controller.DeleteLogFileAsync("alpha");

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(RustProcessHelper.LogCountSilenceLimit, countSilenceLimit);
        Assert.Null(deleteSilenceLimit);
    }

    [Fact]
    public async Task DeleteLogFile_SilentCountStopsAndReleasesTheLogsWithoutDeletingAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        string logPath = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(logPath, "line1\n");
        var mountAnswers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.RustHelper.CountHandler = async (_, cancellationToken) =>
        {
            if (RustProcessHelper.ChildSilenceLimit.Value == RustProcessHelper.LogCountSilenceLimit)
            {
                throw new ServiceUnavailableException("log_manager wrote no progress and used no CPU time, so it was stopped")
                {
                    StageKey = RustProcessHelper.SilenceStopStageKey
                };
            }

            // TaskCompletionSource.Task takes no token
            await mountAnswers.Task.WaitAsync(cancellationToken);
            return new LogLineCountResult(1, 1, new Dictionary<string, long> { ["access.log"] = 1 });
        };

        Task<IActionResult> delete = Task.Run(() => fixture.Controller.DeleteLogFileAsync("alpha"));
        try
        {
            Task finished = await Task.WhenAny(delete, Task.Delay(ActionWindow));
            Assert.Same(delete, finished);
            ServiceUnavailableException refusal = await Assert.ThrowsAsync<ServiceUnavailableException>(() => delete);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, refusal.StageKey);

            Task logsFree = fixture.RepairOwner.WaitForLogStepAsync(active: false, CancellationToken.None);
            bool freed = await Task.WhenAny(logsFree, Task.Delay(TimeSpan.FromSeconds(1))) == logsFree;
            Assert.True(freed, "the Rewrite log lock stayed held after the silent count stopped");
            Assert.Empty(fixture.RustHelper.DeleteRequests);
            Assert.True(File.Exists(logPath));
        }
        finally
        {
            mountAnswers.TrySetResult();
            await Record.ExceptionAsync(() => delete.WaitAsync(ActionWindow));
        }
    }
}
