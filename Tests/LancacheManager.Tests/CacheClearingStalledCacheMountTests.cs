using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A background cache clear holds the Bulk conflict hold until its code ends. A stalled cache mount
/// must end the clear through <see cref="LogMount"/> with a cache-mount failure and release the Bulk
/// hold, instead of walking into bare cache-folder calls that block forever.
/// </summary>
public sealed class CacheClearingStalledCacheMountTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task StartCacheClear_FailsAndReleasesBulkHoldWhenCacheMountStopsAnsweringAsync()
    {
        await using ForceStoppedOwnerHost host = await ForceStoppedOwnerHost.CreateAsync();
        DatasourceService datasources = host.Services.GetRequiredService<DatasourceService>();
        string cachePath = Assert.Single(datasources.GetDatasources()).CachePath;
        CacheClearingService clearing = host.Create<CacheClearingService>();

        var mount = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var priorRequest = new CancellationTokenSource();
        Task<bool> stalledAsk = LogMount.AwaitAsync(() =>
        {
            blocked.TrySetResult();
            return mount.Task;
        }, cachePath, priorRequest.Token);
        await blocked.Task.WaitAsync(AnswerWindow);
        await priorRequest.CancelAsync();
        await Record.ExceptionAsync(() => stalledAsk.WaitAsync(AnswerWindow));

        try
        {
            Guid operationId = Assert.IsType<Guid>(await clearing.StartCacheClearAsync());
            DateTime deadline = DateTime.UtcNow + AnswerWindow;
            OperationInfo? operation = null;
            while (DateTime.UtcNow < deadline)
            {
                operation = host.Tracker.GetOperation(operationId);
                if (operation?.Status.IsTerminal() == true)
                {
                    break;
                }
                await Task.Delay(25);
            }

            Assert.NotNull(operation);
            Assert.Equal(OperationStatus.Failed, operation.Status);
            Assert.Equal("errors.cache.mountNotAnswering", operation.Message);
            Assert.NotNull(operation.FailureReason);
            Assert.Equal("errors.cache.mountNotAnswering", operation.FailureReason.StageKey);
            string stalledPath = Assert.IsType<string>(operation.FailureReason.Context["path"]);
            Assert.Equal(cachePath, stalledPath);

            OperationConflictResponse? conflictAfter = null;
            while (DateTime.UtcNow < deadline)
            {
                conflictAfter = await host.Checker.CheckAsync(
                    OperationType.CacheClearing,
                    ConflictScope.Bulk(),
                    CancellationToken.None);
                if (conflictAfter is null)
                {
                    break;
                }
                await Task.Delay(25);
            }

            Assert.Null(conflictAfter);
        }
        finally
        {
            mount.TrySetResult(true);
        }
    }
}
