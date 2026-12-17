using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// A no-log service removal deletes the service's detection row and its platform's prefill "cached" rows
/// only while the service has no logged URL. When the log processor commits the service's first logged URL
/// before the removal commits, the removal keeps both, wherever between the removal's steps that import lands.
/// </summary>
[Collection(nameof(DetectionRowLockCollection))]
public sealed class NoLogServiceRemovalCommitWindowTests
{
    [Fact]
    public async Task AFirstLoggedUrlCommittedBeforeTheRemovalCommits_KeepsTheServiceAndItsPrefillRowsAsync()
    {
        var wrong = new List<string>();
        foreach (var importedWhen in new[]
                 {
                     ImportPoint.BeforeTheRemoval,
                     ImportPoint.AfterTheFirstLogCheck,
                     ImportPoint.AfterTheSecondLogCheck,
                     ImportPoint.AfterTheRemoval
                 })
        {
            await using var database = await TestDatabase.CreateAsync();
            await NoLogServiceRemovalTests.SeedServiceDetectionAndPrefillAsync(database.Factory, "steam", addPrefill: true);

            var logChecksSeen = 0;
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var holdAfterCheck = importedWhen switch
            {
                ImportPoint.AfterTheFirstLogCheck => 1,
                ImportPoint.AfterTheSecondLogCheck => 2,
                _ => 0
            };
            // Holds the removal right after its Nth read of the logged rows has run, so the import commits there.
            var gate = new CleanupCommandGate
            {
                ReaderFinished = async (command, _) =>
                {
                    if (command.CommandText.Contains("FROM \"LogEntries\"", StringComparison.Ordinal)
                        && Interlocked.Increment(ref logChecksSeen) == holdAfterCheck)
                    {
                        held.TrySetResult();
                        await release.Task;
                    }
                }
            };
            var removerContexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(database.ConnectionString)
                .AddInterceptors(gate)
                .Options);
            var store = new GameCacheDetectionDataService(removerContexts, NullLogger<GameCacheDetectionDataService>.Instance);

            var importedBeforeRemovalCommit = false;
            if (importedWhen == ImportPoint.BeforeTheRemoval)
            {
                await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(database.Factory, "steam");
                importedBeforeRemovalCommit = true;
            }

            var removal = store.RemoveServiceFromCacheAsync("steam", requireNoLoggedUrls: true);
            if (holdAfterCheck > 0)
            {
                await Task.WhenAny(held.Task, removal).WaitAsync(TimeSpan.FromSeconds(10));
                var import = held.Task.IsCompleted
                    ? RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(database.Factory, "steam")
                    : Task.CompletedTask;
                // The import either commits while the removal is held, or waits on a lock the removal holds
                // and so commits after the removal does.
                await WaitUntilCommittedOrWaitingOnLogEntriesAsync(database.ConnectionString, import);
                importedBeforeRemovalCommit = held.Task.IsCompleted && import.IsCompletedSuccessfully;
                release.TrySetResult();
                await removal.WaitAsync(TimeSpan.FromSeconds(10));
                await import.WaitAsync(TimeSpan.FromSeconds(10));
            }
            else
            {
                await removal.WaitAsync(TimeSpan.FromSeconds(10));
            }

            if (importedWhen == ImportPoint.AfterTheRemoval)
            {
                await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(database.Factory, "steam");
            }

            await using var db = await database.Factory.CreateDbContextAsync();
            var logged = await db.LogEntries.AnyAsync(row => row.Service == "steam");
            var listed = await db.CachedServiceDetections.AnyAsync(row => row.ServiceName == "steam");
            var prefillCached = await db.PrefillCachedApps.AnyAsync(row => row.Platform == PrefillPlatform.Steam);
            if (!logged)
            {
                wrong.Add($"{importedWhen}: the logged row was never imported, so this case proves nothing");
            }
            else if (importedBeforeRemovalCommit && (!listed || !prefillCached))
            {
                wrong.Add($"{importedWhen}: the first logged URL committed before the removal did, and the removal "
                          + $"still deleted the service row (listed={listed}) or its prefill cached rows (prefillCached={prefillCached})");
            }
        }

        Assert.True(wrong.Count == 0,
            "A no-log service removal deleted a service that was logged before it committed: " + string.Join("; ", wrong));
    }

    private static async Task WaitUntilCommittedOrWaitingOnLogEntriesAsync(string connectionString, Task import)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        using CancellationTokenSource timeout = new();
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!import.IsCompleted)
        {
            await using var command = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_locks l
                    JOIN pg_class c ON c.oid = l.relation
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = current_schema()
                      AND c.relname = 'LogEntries'
                      AND NOT l.granted)
                """, connection);
            if ((bool)(await command.ExecuteScalarAsync(timeout.Token))!)
            {
                return;
            }

            await Task.Delay(5, timeout.Token);
        }
    }

    private enum ImportPoint
    {
        BeforeTheRemoval,
        AfterTheFirstLogCheck,
        AfterTheSecondLogCheck,
        AfterTheRemoval
    }
}
