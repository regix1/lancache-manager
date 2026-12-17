using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.Extensions.Logging;

namespace LancacheManager.Tests;

public sealed class CacheManagementServiceUnmappedFilesCancelTests
{
    [Fact]
    public async Task CanceledUnmappedRemoval_SkipsAbandonedLogImportFaultContinuationAsync()
    {
        await using UnmappedFileRemovalTests.Run run = await UnmappedFileRemovalTests.Run.CreateAsync();
        TaskCompletionSource readEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> readGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource faultLogged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        InvalidOperationException readFault = new("abandoned read fault");

        run.Log.OnLogged = (LogEntry entry) =>
        {
            if (entry.Level == LogLevel.Warning
                && entry.Exception is AggregateException aggregate
                && aggregate.InnerExceptions.Any((Exception inner) => ReferenceEquals(inner, readFault)))
            {
                faultLogged.TrySetResult();
            }
        };
        run.Importer.OnRead = async (ResolvedDatasource _) =>
        {
            readEntered.TrySetResult();
            return await readGate.Task;
        };

        Guid? startedId = await run.Service.StartUnmappedFileRemovalAsync(new UnmappedFilesLimits(10, 1_000_000));
        Guid operationId = Assert.IsType<Guid>(startedId);
        await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        run.Repairs.Tracker.CancelOperation(operationId);
        OperationInfo ended = await run.FinishedAsync(operationId);

        Assert.Equal(OperationStatus.Canceled, ended.Status);

        readGate.SetException(readFault);
        Task completed = await Task.WhenAny(faultLogged.Task, Task.Delay(TimeSpan.FromMilliseconds(250)));

        Assert.NotSame(faultLogged.Task, completed);
    }

    [Fact]
    public async Task DownloadStoppedUnmappedRemoval_StillLogsAbandonedLogImportFaultAsync()
    {
        await using UnmappedFileRemovalTests.Run run = await UnmappedFileRemovalTests.Run.CreateAsync();
        TaskCompletionSource readEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> readGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource faultLogged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        InvalidOperationException readFault = new("abandoned read fault");

        run.Log.OnLogged = (LogEntry entry) =>
        {
            if (entry.Level == LogLevel.Warning
                && entry.Exception is AggregateException aggregate
                && aggregate.InnerExceptions.Any((Exception inner) => ReferenceEquals(inner, readFault)))
            {
                faultLogged.TrySetResult();
            }
        };
        run.Importer.OnRead = async (ResolvedDatasource _) =>
        {
            readEntered.TrySetResult();
            return await readGate.Task;
        };

        Guid? startedId = await run.Service.StartUnmappedFileRemovalAsync(new UnmappedFilesLimits(10, 1_000_000));
        Guid operationId = Assert.IsType<Guid>(startedId);
        await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        CacheScanGateHarness.MakeBusy(run.Snapshot);
        OperationInfo ended = await run.FinishedAsync(operationId);

        Assert.Equal(OperationStatus.Failed, ended.Status);

        readGate.SetException(readFault);
        await faultLogged.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
