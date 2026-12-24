using System.Collections.Concurrent;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// A user imports the history of another LANCache Manager. Every download of that history must be stored, also when
/// several started in the same second, a second import must add nothing, and an open Dashboard must show the new
/// rows when the import ends, however it ends.
/// </summary>
public sealed class HistoryImportStoredRowsTests
{
    private const string Completes = "completes";
    private const string IsCanceled = "is canceled";
    private const string IsForceStopped = "is force stopped";
    private const string Fails = "fails";

    private static readonly DateTime SameSecond = new(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(1000, false)]
    [InlineData(1000, true)]
    [InlineData(2, false)]
    public async Task DownloadsThatStartedInTheSameSecondAreAllImportedOnceAsync(int batchSize, bool overwriteExisting)
    {
        await using TestDatabase source = await TestDatabase.CreateAsync();
        await using TestDatabase target = await CreateTargetAsync();
        // The log import writes one row per PC, service and depot, and log times are whole seconds.
        var history = new List<Download>
        {
            Started("steam", "10.0.0.9", depot: 101, bytes: 1000),
            Started("steam", "10.0.0.9", depot: 102, bytes: 2000),
            Started("wsus", "10.0.0.9", depot: null, bytes: 3000),
            Started("epicgames", "10.0.0.9", depot: null, bytes: 4000),
            Started("steam", "10.0.0.10", depot: 101, bytes: 5000)
        };
        if (!overwriteExisting)
        {
            // Two Epic games of one PC: neither has a depot, so the source's rows tell them apart by nothing the
            // import reads but their sizes. "Update existing" cannot tell which of the two a later import means.
            history.Add(Started("epicgames", "10.0.0.9", depot: null, bytes: 6000));
        }
        await AddAsync(source, history);
        List<string> expected = await RowsAsync(source);

        MigrationImportResponse first = await ImportAsync(source, target, batchSize, overwriteExisting);

        List<string> stored = await RowsAsync(target);
        Assert.True(expected.SequenceEqual(stored),
            $"The import read {expected.Count} downloads, reported {first.Imported} imported and {first.Skipped} skipped, " +
            $"and stored {stored.Count}. Missing: {string.Join(", ", expected.Except(stored))}");
        Assert.Equal((ulong)expected.Count, first.Imported);
        Assert.Equal(0UL, first.Skipped);

        if (!overwriteExisting)
        {
            // The Xbox naming gives a Windows Update download that turned out to be a game the service "xbox".
            await TestDatabase.ExecuteAsync(
                target.ConnectionString, "UPDATE \"Downloads\" SET \"Service\" = 'xbox' WHERE \"Service\" = 'wsus'");
            stored = await RowsAsync(target);
        }

        MigrationImportResponse second = await ImportAsync(source, target, batchSize, overwriteExisting);

        Assert.Equal(stored, await RowsAsync(target));
        if (!overwriteExisting)
        {
            Assert.Equal(0UL, second.Imported);
            Assert.Equal((ulong)expected.Count, second.Skipped);
        }
    }

    [Fact]
    public async Task DownloadsOfManyPcsThatStartedInTheSameSecondAreEachReadOnceAsync()
    {
        await using TestDatabase source = await TestDatabase.CreateAsync();
        await using TestDatabase target = await CreateTargetAsync();
        await AddAsync(source, Enumerable.Range(1, 200)
            .Select(pc => Started("steam", $"10.0.1.{pc}", depot: 101, bytes: pc)));
        List<string> expected = await RowsAsync(source);

        // PostgreSQL chooses between the index and a sort by the table's statistics; this holds it to the sort.
        MigrationImportResponse answer = await ImportAsync(
            source, target, batchSize: 7, sourceOptions: "-c enable_indexscan=off -c enable_bitmapscan=off");

        List<string> stored = await RowsAsync(target);
        Assert.True(expected.SequenceEqual(stored),
            $"The import read {expected.Count} downloads in pages of 7, reported {answer.Imported} imported and " +
            $"{answer.Skipped} skipped, and left out {expected.Except(stored).Count()} that no page held");
    }

    [Theory]
    [InlineData(Completes)]
    [InlineData(IsCanceled)]
    [InlineData(IsForceStopped)]
    [InlineData(Fails)]
    public async Task AnOpenDashboardReadsTheImportedRowsWhenTheImportEndsAsync(string ending)
    {
        await using TestDatabase source = await TestDatabase.CreateAsync();
        await using TestDatabase target = await CreateTargetAsync();
        await AddAsync(source, Enumerable.Range(1, 3)
            .Select(pc => Started("steam", $"10.0.0.{pc}", depot: 101, bytes: 1000)));

        var contexts = new BlockingDbContexts(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"history-import-ending-{Guid.NewGuid():N}")
            .Options);
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 500 * 1024 * 1024 });
        DashboardBatchService batches = DashboardBatchCacheContractTests.BatchServiceWith(contexts, cache);
        using ServiceProvider services = new ServiceCollection()
            .AddSingleton<IDashboardBatchService>(batches)
            .BuildServiceProvider();
        var sent = new ConcurrentQueue<string>();
        var ended = new TaskCompletionSource<SignalRNotifications.DataImportComplete>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = new SignalRNotificationService(
            CacheDashboardRefreshTests.HubSending((eventName, message) =>
            {
                sent.Enqueue(eventName);
                if (message is SignalRNotifications.DataImportComplete complete)
                {
                    ended.TrySetResult(complete);
                }

                return Task.CompletedTask;
            }),
            null!, null!, null!, null!, null!,
            NullLogger<SignalRNotificationService>.Instance,
            services);

        using var processes = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processes, NullLogger<UnifiedOperationTracker>.Instance);
        int committed = 0;
        string? notProving = null;
        // Between the import's second and third batch: a Dashboard on a picked range loads, then the ending happens.
        DataMigrationController controller = CreateController(target, notifications, tracker, async () =>
        {
            if (++committed != 2)
            {
                return;
            }

            notProving = await CacheDashboardRefreshTests.CacheRangedBatchAsync(contexts, cache, batches);
            Guid importId = Assert.Single(tracker.GetActiveOperations(OperationType.DataImport)).Id;
            switch (ending)
            {
                case IsCanceled:
                    tracker.CancelOperation(importId);
                    break;
                case IsForceStopped:
                    // What the card's force stop does to a job without a repair record.
                    Assert.True(tracker.ForceKillOperation(importId, followHandoff: false), "The force stop was refused");
                    tracker.CompleteOperation(importId, success: false, canceled: true);
                    break;
                case Fails:
                    // The next page of the source is refused, as when that database goes away during the import.
                    await TestDatabase.ExecuteAsync(
                        source.ConnectionString, "ALTER TABLE \"Downloads\" RENAME TO \"DownloadsGone\"");
                    break;
            }
        });

        Exception? failure = await Record.ExceptionAsync(
            () => controller.ImportLancacheManagerAsync(RequestFor(source, batchSize: 1)));

        SignalRNotifications.DataImportComplete card = await ended.Task.WaitAsync(ForceStoppedOwnerHost.Timeout);
        Assert.Null(notProving);
        Assert.Equal(ending == Fails, failure is PostgresException);
        Assert.Equal(ending == Completes, card.Success);
        Assert.Equal(ending is IsCanceled or IsForceStopped, card.Canceled);
        Assert.Equal(ending == Completes ? 3 : 2, (await RowsAsync(target)).Count);

        var wrong = new List<string>();
        foreach (string refresh in new[] { SignalREvents.DownloadsRefresh, SignalREvents.DownloadHistoryChanged })
        {
            int times = sent.Count(name => name == refresh);
            if (times != 1)
            {
                wrong.Add($"{refresh}, which makes an open page read its downloads again, was sent {times} times instead of once");
            }
        }

        if (await CacheDashboardRefreshTests.RangedRefetchProblemAsync(
                contexts, batches, "a 24h dashboard was still handed the batch cached during the import, without the imported rows")
            is { } stale)
        {
            wrong.Add(stale);
        }

        Assert.True(wrong.Count == 0, $"After an import that stored rows {ending}: {string.Join("; ", wrong)}");
    }

    private static Download Started(string service, string client, long? depot, long bytes) => new()
    {
        Service = service,
        ClientIp = client,
        StartTimeUtc = SameSecond,
        EndTimeUtc = SameSecond.AddSeconds(30),
        CacheHitBytes = bytes,
        DepotId = depot,
        Datasource = "default"
    };

    private static async Task AddAsync(TestDatabase source, IEnumerable<Download> history)
    {
        await using AppDbContext context = source.Factory.CreateDbContext();
        context.Downloads.AddRange(history);
        await context.SaveChangesAsync();
    }

    private static async Task<List<string>> RowsAsync(TestDatabase database)
    {
        await using AppDbContext context = database.Factory.CreateDbContext();
        List<Download> rows = await context.Downloads.AsNoTracking().ToListAsync();
        return rows
            .Select(row => $"{row.Service} {row.ClientIp} depot {row.DepotId?.ToString() ?? "none"} {row.CacheHitBytes} bytes")
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static async Task<TestDatabase> CreateTargetAsync()
    {
        TestDatabase target = await TestDatabase.CreateAsync();
        // Migrated databases keep this default, which the generated test schema omits.
        await TestDatabase.ExecuteAsync(
            target.ConnectionString, "ALTER TABLE \"Downloads\" ALTER COLUMN \"IsEvicted\" SET DEFAULT FALSE");
        return target;
    }

    // Both schemas share one test database, which the import refuses as "the same database" when the host is written
    // the same way; naming the server by its host name keeps the two apart.
    private static DataMigrationImportRequest RequestFor(
        TestDatabase source, int batchSize, bool overwriteExisting = false, string? sourceOptions = null) => new()
    {
        ConnectionString = new NpgsqlConnectionStringBuilder(source.ConnectionString)
        {
            Host = "localhost",
            Options = sourceOptions
        }.ConnectionString,
        BatchSize = batchSize,
        OverwriteExisting = overwriteExisting
    };

    private static async Task<MigrationImportResponse> ImportAsync(
        TestDatabase source, TestDatabase target, int batchSize, bool overwriteExisting = false, string? sourceOptions = null)
    {
        using var processes = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processes, NullLogger<UnifiedOperationTracker>.Instance);
        DataMigrationController controller = CreateController(
            target, new ScheduledRunReporterTests.CapturingNotificationService(), tracker);
        IActionResult answer = await controller.ImportLancacheManagerAsync(
            RequestFor(source, batchSize, overwriteExisting, sourceOptions));
        return Assert.IsType<MigrationImportResponse>(Assert.IsType<OkObjectResult>(answer).Value);
    }

    private static DataMigrationController CreateController(
        TestDatabase target,
        ISignalRNotificationService notifications,
        UnifiedOperationTracker tracker,
        Func<Task>? batchCommitted = null)
    {
        OperationConflictChecker checker = OperationConflictTestServices.Create(
            tracker, NullLogger<OperationConflictChecker>.Instance);
        var settings = new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = target.ConnectionString };
        return new DataMigrationController(
            NullLogger<DataMigrationController>.Instance,
            notifications,
            tracker,
            new OperationWaitlistService(tracker, checker, NullLogger<OperationWaitlistService>.Instance),
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            checker,
            null!)
        {
            BatchCommitted = batchCommitted
        };
    }
}
