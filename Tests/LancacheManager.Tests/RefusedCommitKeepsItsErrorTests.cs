using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// When PostgreSQL refuses a COMMIT (a serialization failure under Serializable, or a dropped connection), the
/// transaction is already over by the time the error arrives. The rollback in the catch that follows then has
/// nothing to roll back, and Npgsql answers it with "This NpgsqlTransaction has completed". That second error must
/// not replace the first: the caller, the log and the run's card must name the refused commit, and a retrying
/// execution strategy must still see the transient error it retries on. Each save runs inside the database's
/// execution strategy, which reports a transient error it does not retry wrapped in an exception of its own; that
/// wrapper still carries the refusal, so it counts as the refusal. Every save that rolls back in the catch around its
/// own commit is checked.
/// </summary>
public sealed class RefusedCommitKeepsItsErrorTests
{
    private static readonly DateTime ScanStartedUtc = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task ARefusedCommitReachesTheCallerAsItselfAtEverySaveThatRollsBackAsync()
    {
        var members = new (string Member, Func<PostgresException, Task<string?>> Refuse)[]
        {
            ("CorruptionDetectionService.PersistCompletedScanAsync", async refusal =>
            {
                await using var database = await TestDatabase.CreateAsync();
                var service = CorruptionDetectionPersistenceTests.NewService(Refusing(database, 1, refusal));
                return await CallerSeesAsync(refusal, () => service.PersistCompletedScanAsync(
                    Guid.NewGuid(), 3, 30, CorruptionDetectionMethod.RepeatedMiss, ScanStartedUtc, ScanStartedUtc.AddSeconds(1), []));
            }),
            ("CorruptionDetectionService.DeleteSnapshotAsync", async refusal =>
            {
                await using var database = await TestDatabase.CreateAsync();
                var scanId = Guid.NewGuid();
                await CorruptionDetectionPersistenceTests.PersistScanAsync(
                    CorruptionDetectionPersistenceTests.NewService(database.Factory),
                    scanId, CorruptionDetectionMethod.RepeatedMiss, sequence: 601, ScanStartedUtc.AddSeconds(1));
                var service = CorruptionDetectionPersistenceTests.NewService(Refusing(database, 1, refusal));
                return await CallerSeesAsync(refusal, () => service.DeleteSnapshotAsync(scanId));
            }),
            ("CorruptionDetectionService.ApplyRemovalSuccessAsync", async refusal =>
            {
                await using var database = await TestDatabase.CreateAsync();
                var scanId = Guid.NewGuid();
                await CorruptionDetectionPersistenceTests.PersistScanAsync(
                    CorruptionDetectionPersistenceTests.NewService(database.Factory),
                    scanId, CorruptionDetectionMethod.Structural, sequence: 602, ScanStartedUtc.AddSeconds(1));
                var service = CorruptionDetectionPersistenceTests.NewService(Refusing(database, 1, refusal));
                return await CallerSeesAsync(refusal, () => service.ApplyRemovalSuccessAsync(scanId, ["default:scan-602"]));
            }),
            ("CorruptionDetectionService.InvalidateRepairAsync", async refusal =>
            {
                await using var database = await TestDatabase.CreateAsync();
                var service = CorruptionDetectionPersistenceTests.NewService(Refusing(database, 1, refusal));
                return await CallerSeesAsync(refusal, () => service.InvalidateRepairAsync(
                    new OperationRepair
                    {
                        Id = Guid.NewGuid(),
                        Type = OperationType.CorruptionRemoval,
                        Name = "Corruption removal: steam",
                        StartedAt = ScanStartedUtc,
                        Sources =
                        [
                            new OperationRepairSource
                            {
                                Datasource = "default",
                                CacheRoot = "/cache/default",
                                NativeLaunchAuthorized = true,
                                InvalidateCorruption = true
                            }
                        ]
                    },
                    CancellationToken.None));
            }),
            ("CacheClearingService.InvalidateCachedDetectionResultsAsync", async refusal =>
            {
                await using var database = await TestDatabase.CreateAsync();
                await using var context = Refusing(database, 1, refusal).CreateDbContext();
                return await CallerSeesAsync(refusal, () => CacheClearingService.InvalidateCachedDetectionResultsAsync(
                    context, CancellationToken.None));
            }),
            ("CacheReconciliationService eviction database step, every evicted row", refusal =>
                EvictionStepAsync(refusal, scope: null, key: null)),
            ("CacheReconciliationService eviction database step, one game", refusal =>
                EvictionStepAsync(refusal, scope: "steam", key: "480")),
            ("DatabaseService reset, row count", refusal => ResetAsync(refusal, commit: 1)),
            ("DatabaseService reset, delete", refusal => ResetAsync(refusal, commit: 2))
        };

        var wrong = new List<string>();
        foreach (var (member, refuse) in members)
        {
            var refusal = Refusal();
            if (await refuse(refusal) is { } seen)
            {
                wrong.Add($"{member}: {seen}");
            }
        }

        Assert.NotEmpty(members);
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>The error PostgreSQL answers a COMMIT it refuses under Serializable isolation.</summary>
    private static PostgresException Refusal() =>
        new("could not serialize access due to read/write dependencies among transactions", "ERROR", "ERROR", "40001");

    private static TestDbContextFactory Refusing(TestDatabase database, int commit, PostgresException refusal) =>
        new(new DbContextOptionsBuilder<AppDbContext>(database.Options)
            .AddInterceptors(new ResetCommitFault(commit, after: false, refusal: refusal)).Options);

    /// <summary>
    /// Null when the caller got the refused commit's own error, as itself or inside the execution strategy's wrapper;
    /// otherwise what it got instead.
    /// </summary>
    private static async Task<string?> CallerSeesAsync(PostgresException refusal, Func<Task> save)
    {
        var thrown = await Record.ExceptionAsync(save);
        if (thrown is null)
        {
            return "finished without an error, so the refused commit was never reached and this member proves nothing";
        }

        return ReferenceEquals(thrown, refusal) || ReferenceEquals(thrown.InnerException, refusal)
            ? null
            : $"PostgreSQL refused the commit with {refusal.SqlState} ({refusal.MessageText}), but the caller got "
                + $"{thrown.GetType().Name} ({thrown.Message}) from the rollback after it, so the log and the run name the "
                + "wrong cause and a retrying strategy no longer retries the transient refusal";
    }

    private static async Task<string?> EvictionStepAsync(PostgresException refusal, string? scope, string? key)
    {
        await using var harness = await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log"], false));
        await using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(harness.Database.Options)
            .AddInterceptors(new ResetCommitFault(1, after: false, refusal: refusal)).Options);
        var operationId = harness.Tracker.RegisterOperation(
            OperationType.EvictionRemoval, "Evicted Data Removal", new CancellationTokenSource());
        // The database step of the removal, reached directly so its context carries the refused commit, the way
        // RollbackAfterCancelKeepsTheErrorTests reaches it.
        var step = typeof(CacheReconciliationService).GetMethod("RunEvictionLogStepAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return await CallerSeesAsync(refusal, () => (Task)step.Invoke(harness.Scan,
            [context, operationId, new EvictionRemovalMetadata { Scope = scope, Key = key }, Array.Empty<OperationRepairSource>(), CancellationToken.None])!);
    }

    /// <summary>A reset of the Events table: its first commit closes the row count, its second the delete.</summary>
    private static async Task<string?> ResetAsync(PostgresException refusal, int commit)
    {
        await using var database = await TestDatabase.CreateAsync();
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        await using var serviceContext = await database.Factory.CreateDbContextAsync();
        await using var app = DatabaseResetSessionsClearedTests.NewApp();
        var (service, tracker, operationId) = DatabaseResetSessionsClearedTests.NewReset(
            database, serviceContext, app, notifications, new ResetCommitFault(commit, after: false, refusal: refusal));

        await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, ["Events"], CancellationToken.None);

        var run = tracker.GetOperation(operationId)!;
        if (run.Status != OperationStatus.Failed)
        {
            return $"the reset ended {run.Status}, so the refused commit was never reached and this member proves nothing";
        }

        // The card carries the message of the exception the reset caught. The same execution strategy, handed the
        // refusal itself, gives the wrapper's message the card reads when the refusal comes through that strategy.
        var wrapped = await Record.ExceptionAsync(() => serviceContext.Database.CreateExecutionStrategy()
            .ExecuteAsync(() => Task.FromException(Refusal())));
        var shown = run.FailureReason?.Context.GetValueOrDefault("errorDetail") as string;
        return shown == refusal.Message || shown == wrapped?.Message
            ? null
            : $"PostgreSQL refused the commit with {refusal.SqlState} ({refusal.MessageText}), but the reset's card reads "
                + $"\"{shown}\" from the rollback after it, so the person and the log are told the wrong cause";
    }
}
