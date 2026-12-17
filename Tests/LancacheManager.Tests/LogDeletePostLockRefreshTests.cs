using System.Collections.Concurrent;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies that <see cref="LogsController.DeleteLogFileAsync"/> broadcasts
/// <see cref="SignalREvents.ServiceCountsChanged"/> only after releasing its
/// <see cref="LogFileLockKind.Rewrite"/> lock, on both success and pre-delete failure.
/// </summary>
public sealed class LogDeletePostLockRefreshTests
{
    private static readonly TimeSpan StepCheckWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task DeleteLogFileAsync_SendsServiceCountsChangedOnlyAfterReleasingRewriteLockAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        string logPath = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(logPath, "line1\nline2\n", CancellationToken.None);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(2, 1, new Dictionary<string, long> { ["access.log"] = 2 })
            {
                FileLineCounts = new Dictionary<string, long> { ["access.log"] = 2 }
            });
        fixture.RustHelper.DeleteHandler = (path, _) =>
        {
            long bytes = new FileInfo(path).Length;
            File.Delete(path);
            return Task.FromResult(new LogFileDeletionResult(bytes));
        };

        ConcurrentQueue<bool> logsFreeAtSend = RecordLogsFreeAtCountsSend(fixture);

        IActionResult result = await fixture.Controller.DeleteLogFileAsync("alpha")
            // DeleteLogFileAsync takes no token; WaitAsync bounds the test's wait
            .WaitAsync(Wait, CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.NotEmpty(logsFreeAtSend);
        Assert.All(logsFreeAtSend, free => Assert.True(free,
            "DeleteLogFileAsync sent ServiceCountsChanged while its Rewrite lock was still held"));
    }

    [Fact]
    public async Task DeleteLogFileAsync_FailureBeforeDeleteStillSendsServiceCountsChangedAfterReleasingRewriteLockAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        string logPath = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(logPath, "line1\n", CancellationToken.None);
        fixture.RustHelper.CountHandler = (_, _) => throw new InvalidOperationException("injected count failure");

        ConcurrentQueue<bool> logsFreeAtSend = RecordLogsFreeAtCountsSend(fixture);

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            // DeleteLogFileAsync takes no token; WaitAsync bounds the test's wait
            () => fixture.Controller.DeleteLogFileAsync("alpha").WaitAsync(Wait, CancellationToken.None));

        Assert.Equal("injected count failure", failure.Message);
        Assert.NotEmpty(logsFreeAtSend);
        Assert.All(logsFreeAtSend, free => Assert.True(free,
            "DeleteLogFileAsync sent ServiceCountsChanged while its Rewrite lock was still held"));
    }

    /// <summary>Records, at each ServiceCountsChanged send, whether the log step was already free.</summary>
    private static ConcurrentQueue<bool> RecordLogsFreeAtCountsSend(
        LogsControllerRustFileOperationsTests.ControllerFixture fixture)
    {
        var logsFreeAtSend = new ConcurrentQueue<bool>();
        fixture.Notifications.OnInvoked = (method, args) =>
        {
            if (method.Name == nameof(ISignalRNotificationService.NotifyAllAsync)
                && args is { Length: > 0 }
                && string.Equals(args[0] as string, SignalREvents.ServiceCountsChanged, StringComparison.Ordinal))
            {
                logsFreeAtSend.Enqueue(
                    fixture.RepairOwner.WaitForLogStepAsync(active: false, CancellationToken.None).Wait(StepCheckWindow));
            }
        };
        return logsFreeAtSend;
    }
}
