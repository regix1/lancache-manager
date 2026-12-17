using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The Log Removal card asks the service-count routes when it opens. Each route must answer inside the
/// browser's wait while something else holds the log files: a running log step, a log step waiting
/// behind another holder, or a background count of the same logs.
/// </summary>
public sealed class LogRemovalCountWaitTests
{
    /// <summary>How long the browser waits for an API answer before it gives up.</summary>
    private static readonly TimeSpan BrowserWait = TimeSpan.FromSeconds(15);

    public enum LogsHolder
    {
        RunningStep,
        QueuedStep,
        BackgroundCount
    }

    [Theory]
    [InlineData(LogsHolder.RunningStep)]
    [InlineData(LogsHolder.QueuedStep)]
    [InlineData(LogsHolder.BackgroundCount)]
    public async Task ServiceCountRoutes_AnswerWhileTheLogsAreHeldAsync(LogsHolder holder)
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();
        var backgroundStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBackground = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
        {
            if (holder == LogsHolder.BackgroundCount && Interlocked.Increment(ref starts) == 1)
            {
                backgroundStarted.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await releaseBackground.Task.WaitAsync(cancellationToken);
            }

            await File.WriteAllTextAsync(launch.ArgumentList[2], "{\"service_counts\":{\"steam\":3}}", cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        LogFileLock? heldLock = null;
        Task<LogFileLock>? waitingStep = null;
        Task<Dictionary<string, long>>? background = null;
        switch (holder)
        {
            case LogsHolder.RunningStep:
                heldLock = await fixture.RepairOwner.LockLogFilesAsync(
                    operationId: null,
                    OperationType.GameRemoval,
                    LogFileLockKind.Rewrite,
                    CancellationToken.None);
                break;
            case LogsHolder.QueuedStep:
                // A log pass holds the files and a removal's rewrite waits behind it, so the step is queued.
                heldLock = await fixture.RepairOwner.LockLogFilesAsync(
                    operationId: null,
                    OperationType.LogProcessing,
                    LogFileLockKind.Ingest,
                    CancellationToken.None);
                waitingStep = fixture.RepairOwner.LockLogFilesAsync(
                    operationId: null,
                    OperationType.GameRemoval,
                    LogFileLockKind.Rewrite,
                    CancellationToken.None);
                Assert.False(waitingStep.IsCompleted);
                break;
            case LogsHolder.BackgroundCount:
                background = Task.Run(
                    () => fixture.CacheManagement.GetServiceLogCountsAsync(forceRefresh: false, CancellationToken.None));
                await backgroundStarted.Task.WaitAsync(BrowserWait);
                break;
        }

        Task<ActionResult<List<DatasourceServiceCountsResponse>>> byDatasource = Task.Run(
            () => fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None));
        Task<ActionResult<Dictionary<string, ulong>>> aggregate = Task.Run(
            () => fixture.Controller.GetServiceCountsAsync(CancellationToken.None));
        try
        {
            Task browserGivesUp = Task.Delay(BrowserWait);
            bool byDatasourceAnswered = await Task.WhenAny(byDatasource, browserGivesUp) == byDatasource;
            bool aggregateAnswered = await Task.WhenAny(aggregate, browserGivesUp) == aggregate;

            Assert.True(
                byDatasourceAnswered,
                $"GET /api/logs/service-counts/by-datasource was still waiting {BrowserWait.TotalSeconds:0} s after the Log Removal card asked while a {holder} held the log files, so the card stays on its spinner with every row hidden");
            Assert.True(
                aggregateAnswered,
                $"GET /api/logs/service-counts was still waiting {BrowserWait.TotalSeconds:0} s after it was asked while a {holder} held the log files");

            List<DatasourceServiceCountsResponse> rows = Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>((await byDatasource).Result).Value);
            Assert.Equal("alpha", Assert.Single(rows).Datasource);
            Exception? aggregateError = await Record.ExceptionAsync(() => aggregate);
            Assert.True(
                aggregateError is null or ServiceUnavailableException,
                $"GET /api/logs/service-counts ended with {aggregateError?.GetType().Name} instead of counts or a 503");
        }
        finally
        {
            releaseBackground.TrySetResult();
            if (heldLock is not null)
            {
                await heldLock.DisposeAsync();
            }
            if (waitingStep is not null)
            {
                await (await waitingStep.WaitAsync(BrowserWait)).DisposeAsync();
            }

            await Record.ExceptionAsync(() => Task.WhenAll(
                byDatasource,
                aggregate,
                background ?? Task.CompletedTask).WaitAsync(BrowserWait));
        }
    }
}
