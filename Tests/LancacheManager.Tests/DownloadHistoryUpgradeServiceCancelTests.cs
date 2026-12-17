using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public class DownloadHistoryUpgradeServiceCancelTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ExecuteAsync_CanceledStoppingToken_CancelsStartupRequestBeforeEnteringRequestRunAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        ISignalRNotificationService notifications =
            DispatchProxy.Create<ISignalRNotificationService, AccountLoginTests.SilentNotifications>();
        UnifiedOperationTracker tracker = new(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance,
            notifications);
        IOperationConflictChecker checker =
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
        OperationWaitlistService queue = new(tracker, checker, NullLogger<OperationWaitlistService>.Instance);
        TaskCompletionSource cleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using DownloadHistoryUpgradeService service = new(
            database.Factory,
            notifications,
            tracker,
            queue,
            OperationConflictTestServices.Owner,
            cleanup.Task,
            NullLogger<DownloadHistoryUpgradeService>.Instance,
            checker);

        using CancellationTokenSource stopping = new();
        stopping.Cancel();

        MethodInfo executeAsync = typeof(DownloadHistoryUpgradeService).GetMethod(
            "ExecuteAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("DownloadHistoryUpgradeService.ExecuteAsync was not found.");

        Task executeTask = (Task)executeAsync.Invoke(service, [stopping.Token])!;
        await executeTask;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await service.StartupRequest.WaitAsync(WaitLimit));
        Assert.True(service.StartupRequest.IsCanceled);
    }
}
