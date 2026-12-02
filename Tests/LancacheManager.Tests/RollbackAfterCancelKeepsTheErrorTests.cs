using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// A database error inside a corruption scan save or an eviction removal's database step rolls the transaction back.
/// When the run is canceled in that moment, the rollback must still run and the error must still reach the caller
/// and the log as itself, so the run ends failed with its real cause instead of reading as canceled.
/// </summary>
public sealed class RollbackAfterCancelKeepsTheErrorTests
{
    private static readonly DateTime ScanStartedUtc = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task ADatabaseErrorWhileACorruptionScanSaveIsCanceledIsThrownAndLoggedAsItselfAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var run = new CancellationTokenSource();
        var failure = StorageFailure();
        var logger = new CapturingLogger<CorruptionDetectionService>();
        var service = new CorruptionDetectionService(
            logger,
            configuration: new ConfigurationBuilder().Build(),
            pathResolver: null!,
            rustProcessHelper: null!,
            notifications: null!,
            datasourceService: null!,
            dbContextFactory: new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(database.Options)
                .AddInterceptors(FailsAfterCancel(run, failure)).Options),
            operationStateService: null!,
            operationTracker: null!,
            capabilityService: null!,
            cacheScanGate: CacheScanGateHarness.Idle(),
            nginxLogRotationService: null!,
            stateService: null!,
            conflictChecker: null!);

        var thrown = await Record.ExceptionAsync(() => service.PersistCompletedScanAsync(
            Guid.NewGuid(), 3, 30, CorruptionDetectionMethod.RepeatedMiss, ScanStartedUtc, ScanStartedUtc.AddSeconds(1),
            [], cancellationToken: run.Token));

        Assert.Same(failure, thrown);
        Assert.Same(failure, Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Error).Exception);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("steam", "480")]
    public async Task ADatabaseErrorWhileAnEvictionRemovalStepIsCanceledIsThrownAsItselfAsync(string? scope, string? key)
    {
        await using var harness = await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log"], false));
        using var run = new CancellationTokenSource();
        var failure = StorageFailure();
        await using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(harness.Database.Options)
            .AddInterceptors(FailsAfterCancel(run, failure)).Options);
        var operationId = harness.Tracker.RegisterOperation(
            OperationType.EvictionRemoval, "Evicted Data Removal", new CancellationTokenSource());
        // The database step of the removal, reached directly so its context carries the failing statement.
        var step = typeof(CacheReconciliationService).GetMethod("RunEvictionLogStepAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var thrown = await Record.ExceptionAsync(() => (Task)step.Invoke(harness.Scan,
            [context, operationId, new EvictionRemovalMetadata { Scope = scope, Key = key }, Array.Empty<OperationRepairSource>(), run.Token])!);

        Assert.Same(failure, thrown);
    }

    private static PostgresException StorageFailure() => new("storage failed", "ERROR", "ERROR", "XX000");

    /// <summary>The run is canceled while its first write fails with a database error.</summary>
    private static CleanupCommandGate FailsAfterCancel(CancellationTokenSource run, PostgresException failure) => new()
    {
        NonQueryStarting = (_, _) =>
        {
            run.Cancel();
            throw failure;
        }
    };
}
