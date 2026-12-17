using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class LiveLogMonitorServiceCancelTests
{
    [Fact]
    public async Task ProcessDatasourceAsync_StopsConflictCheckWhenCanceledAsync()
    {
        using CancellationTokenSource testCts = new();
        using LogsControllerRustFileOperationsTests.ControllerFixture fixture = new(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        string alphaLog = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(alphaLog, "a\n", testCts.Token);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(1, 1, new Dictionary<string, long> { ["access.log"] = 1 }));

        using ServiceProvider emptyServices = new ServiceCollection().BuildServiceProvider();
        OperationStateService unstartedOwner = new(
            NullLogger<OperationStateService>.Instance,
            new ConfigurationBuilder().Build(),
            fixture.State,
            emptyServices.GetRequiredService<IServiceScopeFactory>(),
            DispatchProxy.Create<IHostApplicationLifetime, NullReturningProxy>(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            fixture.Tracker);
        OperationConflictChecker blockingChecker = new(
            fixture.Tracker,
            unstartedOwner,
            NullLogger<OperationConflictChecker>.Instance);
        using IDisposable logPassHold = blockingChecker.HoldRun(
            OperationType.LogProcessing,
            [ConflictScope.Bulk()],
            () => Guid.NewGuid());

        LiveLogMonitorService monitor = new(
            NullLogger<LiveLogMonitorService>.Instance,
            new ConfigurationBuilder().Build(),
            fixture.Processor,
            fixture.State,
            fixture.Datasources,
            blockingChecker,
            fixture.RustHelper,
            fixture.RepairOwner,
            (ISignalRNotificationService)(object)fixture.Notifications);

        MethodInfo startupMethod = typeof(LiveLogMonitorService)
            .GetMethod("OnStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo executeWorkMethod = typeof(LiveLogMonitorService)
            .GetMethod("ExecuteWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await (Task)startupMethod.Invoke(monitor, [testCts.Token])!;
        await File.AppendAllTextAsync(alphaLog, new string('x', 12_000) + "\n", testCts.Token);

        using CancellationTokenSource cts = new();
        Task run = (Task)executeWorkMethod.Invoke(monitor, [cts.Token])!;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), testCts.Token);
            Assert.False(run.IsCompleted);

            cts.Cancel();

            Task finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(2), testCts.Token));
            Assert.Same(run, finished);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        finally
        {
            await unstartedOwner.StartAsync(testCts.Token);
            await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5), testCts.Token));
        }
    }
}
