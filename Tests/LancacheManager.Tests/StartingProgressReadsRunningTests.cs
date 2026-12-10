using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An operation that has started reads Running from its first progress on: a database reset's progress before its
/// first table, and an eviction scan's progress before the scan writes a status of its own.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public class StartingProgressReadsRunningTests
{
    [Fact]
    public async Task ADatabaseResetReadsRunningBeforeItsFirstTableAsync()
    {
        var notifications = new ScheduledRunReporterTests.CapturingNotificationService();
        var contexts = new BlockingDbContexts(new ThrowingDbContextFactory());
        var service = new DatabaseService(
            context: null!,
            notifications,
            NullLogger<DatabaseService>.Instance,
            pathResolver: null!,
            contexts,
            steamKit2Service: null!,
            xboxCatalogMappingService: null!,
            epicMappingService: null!,
            serviceProvider: new ServiceCollection().AddSingleton<IOperationConflictChecker>(OperationConflictTestServices.Create(new UnifiedOperationTracker(new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance), NullLogger<OperationConflictChecker>.Instance)).BuildServiceProvider(),
            cacheManagementService: null!,
            stateRepository: null!,
            datasourceService: null!,
            new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance));

        var operationId = service.StartResetAsync(["Downloads"]);
        try
        {
            // The reset's work waits on its database context, so the progress read here is the one the start wrote.
            await contexts.FirstCreateStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var progress = DatabaseService.CurrentResetProgress;
            Assert.NotNull(progress);
            Assert.Equal(operationId, progress.OperationId);
            Assert.Equal(OperationStatus.Running, progress.Status);
        }
        finally
        {
            contexts.ReleaseFirstCreate.TrySetResult(true);
            await notifications.WhenEventAsync(SignalREvents.DatabaseResetComplete).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void AnEvictionScanProgressReadsRunningUntilTheScanWritesItsStatus()
    {
        Assert.Equal(OperationStatus.Running, new EvictionScanProgressData().Status);
    }
}
