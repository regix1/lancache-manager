using System.Reflection;
using System.Runtime.Versioning;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;

namespace LancacheManager.Tests;

/// <summary>
/// Background service log counts and removal datasource checks ask the logs folder through
/// <see cref="LogMount.AskAsync"/> so a stalled log mount ends the call with the mount's reason
/// instead of blocking a thread, while a missing logs folder keeps its normal empty/skipped answer.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class StalledLogMountServiceCountTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(5);

    [LinuxFact]
    public async Task BackgroundServiceLogCount_EndsOnAStalledLogMountInsteadOfBlockingAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
        string root = Path.GetDirectoryName(fixture.AlphaLogPath)!;
        string child = Path.Combine(root, nameof(IPathResolver.GetRustLogManagerPath));
        File.WriteAllText(child, "#!/bin/sh\nexec sleep 600\n");
        File.SetUnixFileMode(child, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // Hold an unanswered read on AlphaLogPath so LogMount treats the mount as stalled.
        var mount = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var priorRequest = new CancellationTokenSource();
        Task<int> stalledAsk = LogMount.AwaitAsync(() =>
        {
            blocked.TrySetResult();
            return mount.Task;
        }, fixture.AlphaLogPath, priorRequest.Token);
        await blocked.Task.WaitAsync(AnswerWindow);
        await priorRequest.CancelAsync();
        await Record.ExceptionAsync(() => stalledAsk.WaitAsync(AnswerWindow));

        using var abort = new CancellationTokenSource();
        Task<Dictionary<string, long>> countTask = Task.Run(
            () => fixture.CacheManagement.GetServiceLogCountsAsync(forceRefresh: false, abort.Token));
        try
        {
            bool ended = await Task.WhenAny(countTask, Task.Delay(AnswerWindow)) == countTask;
            Assert.True(
                ended,
                $"GetServiceLogCountsAsync was still waiting on the stalled log mount {AnswerWindow.TotalSeconds:0} s later");

            ServiceUnavailableException ex = await Assert.ThrowsAsync<ServiceUnavailableException>(() => countTask);
            Assert.Equal("errors.logs.mountNotAnswering", ex.StageKey);
        }
        finally
        {
            mount.TrySetResult(1);
            await abort.CancelAsync();
            await Task.WhenAny(countTask, Task.Delay(TimeSpan.FromSeconds(10)));
        }
    }

    [Fact]
    public async Task BackgroundServiceLogCount_ReturnsEmptyCountsWhenLogFolderIsMissingAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
        Directory.Delete(fixture.AlphaLogPath, recursive: true);
        Directory.Delete(fixture.BetaLogPath, recursive: true);

        Dictionary<string, long> counts = await fixture.CacheManagement.GetServiceLogCountsAsync(
            forceRefresh: false,
            CancellationToken.None);

        Assert.Empty(counts);
    }

    [Fact]
    public async Task RemovalDatasourceCheck_EndsWithMountReasonOnStalledLogMountAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();

        var mount = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var priorRequest = new CancellationTokenSource();
        Task<int> stalledAsk = LogMount.AwaitAsync(() =>
        {
            blocked.TrySetResult();
            return mount.Task;
        }, fixture.AlphaLogPath, priorRequest.Token);
        await blocked.Task.WaitAsync(AnswerWindow);
        await priorRequest.CancelAsync();
        await Record.ExceptionAsync(() => stalledAsk.WaitAsync(AnswerWindow));

        try
        {
            ServiceUnavailableException ex = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => InvokePrepareRemovalExecutionPlanAsync(fixture));
            Assert.Equal("errors.logs.mountNotAnswering", ex.StageKey);
        }
        finally
        {
            mount.TrySetResult(1);
        }
    }

    [Fact]
    public async Task RemovalDatasourceCheck_SkipsDatasourceWhenLogFolderIsMissingAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();
        Directory.Delete(fixture.AlphaLogPath, recursive: true);

        object plan = await InvokePrepareRemovalExecutionPlanAsync(fixture);
        PropertyInfo skippedProperty = plan.GetType().GetProperty("DatasourcesSkipped")!;
        int skipped = (int)skippedProperty.GetValue(plan)!;

        Assert.Equal(1, skipped);
    }

    private static async Task<object> InvokePrepareRemovalExecutionPlanAsync(
        LogsControllerRustFileOperationsTests.ControllerFixture fixture)
    {
        MethodInfo method = typeof(CacheManagementService).GetMethod(
            "PrepareRemovalExecutionPlan",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        object[] args =
        [
            "[Test]",
            fixture.PathResolver.GetRustLogManagerPath(),
            "test",
            "out",
            "prog",
            "steam",
            false,
            CancellationToken.None
        ];

        try
        {
            var task = (Task)method.Invoke(fixture.CacheManagement, args)!;
            await task;
            return task.GetType().GetProperty("Result")!.GetValue(task)!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}
