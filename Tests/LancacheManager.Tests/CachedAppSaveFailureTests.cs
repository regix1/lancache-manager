using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace LancacheManager.Tests;

/// <summary>
/// Recording a prefilled app as cached can lose to another writer that saved the same app first; that is the one
/// save failure the cache record may pass over quietly. Any other database refusal means the app was never recorded,
/// and the failure must reach the caller or the log as a failure. The database here refuses the row on a check
/// constraint, which no other writer causes.
/// </summary>
public sealed class CachedAppSaveFailureTests
{
    [Fact]
    public async Task ACachedAppSaveTheDatabaseRefusesIsNotPassedOffAsAnotherWritersSaveAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var context = database.Factory.CreateDbContext())
        {
            await context.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"PrefillCachedApps\" ADD CONSTRAINT \"TotalBytesNotNegative\" CHECK (\"TotalBytes\" >= 0)");
        }
        var logger = new CapturingLogger<PrefillCacheService>();
        var cache = new PrefillCacheService(database.Factory, logger);

        DbUpdateException? failure = null;
        bool? answer = null;
        try
        {
            answer = await cache.RecordCachedAppAsync(PrefillPlatform.Steam, "10", "Game", -1, "admin");
        }
        catch (DbUpdateException ex)
        {
            failure = ex;
        }

        await using (var context = database.Factory.CreateDbContext())
            Assert.False(await context.PrefillCachedApps.AnyAsync(), "the refused row was stored anyway");
        Assert.True(failure is not null || logger.Entries.Any(entry => entry.Level >= LogLevel.Warning),
            $"the database refused the cached-app row on a check constraint, and the save answered {answer} with only "
            + "this log: " + string.Join("; ", logger.Entries.Select(entry => $"{entry.Level} \"{entry.Message}\"")));
    }
}
