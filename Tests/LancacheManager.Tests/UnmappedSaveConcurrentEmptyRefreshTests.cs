using System.Data.Common;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Saving an unmapped services bucket and refreshing an empty detection summary share the singleton summary row, so
/// neither interleaving may delete the row after SaveUnmappedServicesAsync writes a non-empty bucket.
/// </summary>
[Collection(nameof(DetectionRowLockCollection))]
public sealed class UnmappedSaveConcurrentEmptyRefreshTests
{
    private enum SummaryOrder
    {
        RefreshReachesDeleteBeforeSaveRuns,
        SaveReachesWriteBeforeRefreshRuns
    }

    [Fact]
    public async Task SaveUnmappedServicesAndEmptyRefreshKeepTheSavedBucketInEveryOrderAsync()
    {
        var wrong = new List<string>();
        var bucket = new[]
        {
            new UnmappedService
            {
                Service = "wsus",
                FileCount = 12,
                TotalSizeBytes = 4096,
                SampleUrls = ["/c/msdownload/update.cab"]
            }
        };

        foreach (var order in Enum.GetValues<SummaryOrder>())
        {
            await using var database = await TestDatabase.CreateAsync();
            await using (var seed = new AppDbContext(database.Options))
            {
                seed.CachedDetectionSummaries.Add(new CachedDetectionSummary
                {
                    Id = CachedDetectionSummary.SingletonId,
                    GamesOnDiskBytes = 100,
                    GamesOnDiskCount = 1,
                    IdentifiedCacheBytes = 100,
                    ComputedAtUtc = DateTime.UtcNow.AddHours(-1),
                    UnmappedServicesJson = null
                });
                await seed.SaveChangesAsync();
            }

            var interceptor = new SummaryCommandGate();
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(database.ConnectionString)
                .AddInterceptors(interceptor)
                .Options;
            var contexts = new SummaryContexts(options);
            var service = new GameCacheDetectionDataService(
                contexts,
                NullLogger<GameCacheDetectionDataService>.Instance);

            if (order == SummaryOrder.RefreshReachesDeleteBeforeSaveRuns)
            {
                interceptor.HoldNextDelete = true;
                var refreshTask = service.RefreshDiskSummaryAsync();
                await interceptor.DeleteEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));

                contexts.CreatedCount = 0;
                var saveTask = service.SaveUnmappedServicesAsync(bucket);
                if (contexts.CreatedCount > 0)
                {
                    await saveTask.WaitAsync(TimeSpan.FromSeconds(15));
                    interceptor.ReleaseDelete.TrySetResult();
                    await refreshTask.WaitAsync(TimeSpan.FromSeconds(15));
                }
                else
                {
                    interceptor.ReleaseDelete.TrySetResult();
                    await refreshTask.WaitAsync(TimeSpan.FromSeconds(15));
                    await saveTask.WaitAsync(TimeSpan.FromSeconds(15));
                }
            }
            else
            {
                interceptor.HoldNextWrite = true;
                var saveTask = service.SaveUnmappedServicesAsync(bucket);
                await interceptor.WriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));

                contexts.CreatedCount = 0;
                var refreshTask = service.RefreshDiskSummaryAsync();
                if (contexts.CreatedCount > 0)
                {
                    interceptor.HoldNextDelete = true;
                    await interceptor.DeleteEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    interceptor.ReleaseWrite.TrySetResult();
                    await saveTask.WaitAsync(TimeSpan.FromSeconds(15));
                    interceptor.ReleaseDelete.TrySetResult();
                    await refreshTask.WaitAsync(TimeSpan.FromSeconds(15));
                }
                else
                {
                    interceptor.ReleaseWrite.TrySetResult();
                    await saveTask.WaitAsync(TimeSpan.FromSeconds(15));
                    await refreshTask.WaitAsync(TimeSpan.FromSeconds(15));
                }
            }

            await using var verify = new AppDbContext(database.Options);
            var summary = await verify.CachedDetectionSummaries
                .SingleOrDefaultAsync(row => row.Id == CachedDetectionSummary.SingletonId);
            if (summary is null || string.IsNullOrEmpty(summary.UnmappedServicesJson))
            {
                wrong.Add($"{order}: summary row after concurrent save and empty refresh was {(summary is null ? "deleted" : "left with empty UnmappedServicesJson")}");
            }
        }

        Assert.True(
            wrong.Count == 0,
            "an empty summary refresh deleted the singleton summary row after SaveUnmappedServicesAsync wrote an unmapped bucket:\n"
            + string.Join("\n", wrong));
    }

    internal sealed class SummaryContexts(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public int CreatedCount { get; set; }

        public AppDbContext CreateDbContext()
        {
            CreatedCount++;
            return new AppDbContext(options);
        }

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            CreatedCount++;
            return Task.FromResult(new AppDbContext(options));
        }
    }

    private sealed class SummaryCommandGate : DbCommandInterceptor
    {
        public bool HoldNextDelete { get; set; }
        public bool HoldNextWrite { get; set; }
        public TaskCompletionSource DeleteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseDelete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventArgs,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            await GateAsync(command, result);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventArgs,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) =>
            await GateAsync(command, result);

        private async ValueTask<T> GateAsync<T>(DbCommand command, T passthrough)
        {
            var sql = command.CommandText;
            if (HoldNextDelete
                && sql.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("CachedDetectionSummaries", StringComparison.Ordinal))
            {
                HoldNextDelete = false;
                DeleteEntered.TrySetResult();
                await ReleaseDelete.Task;
            }
            else if (HoldNextWrite
                && (sql.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) || sql.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase))
                && sql.Contains("CachedDetectionSummaries", StringComparison.Ordinal))
            {
                HoldNextWrite = false;
                WriteEntered.TrySetResult();
                await ReleaseWrite.Task;
            }

            return passthrough;
        }
    }
}
