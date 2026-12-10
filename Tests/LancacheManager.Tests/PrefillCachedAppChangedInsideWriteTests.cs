using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A record of a cached app answers "changed" only when the revision it replaces differs from the one it writes, even
/// when another save of the row is still open when the record starts and commits while the record waits for it.
/// </summary>
public sealed class PrefillCachedAppChangedInsideWriteTests
{
    [Theory]
    [InlineData("revision-1", false)]
    [InlineData("revision-2", true)]
    public async Task RecordCachedApp_BehindAnOpenSaveOfTheRow_ComparesWithThatSaveAsync(string recorded, bool changed)
    {
        await using var database = await TestDatabase.CreateAsync();
        var start = DateTime.UtcNow.AddHours(-1);
        var row = new PrefillCachedApp
        {
            Platform = PrefillPlatform.Epic,
            AppId = "app",
            AppName = "Game",
            CachedAtUtc = start,
            TotalBytes = 1,
            CacheRevision = "revision-0",
            RunStartedAtUtc = start
        };
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.PrefillCachedApps.Add(row);
            await seed.SaveChangesAsync();
        }

        await using var holder = new AppDbContext(database.Options);
        await using var open = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "PrefillCachedApps" SET "CacheRevision" = 'revision-1' WHERE "Id" = {row.Id}""");

        var service = new PrefillCacheService(database.Factory, NullLogger<PrefillCacheService>.Instance);
        var record = service.RecordCachedAppAsync(PrefillPlatform.Epic, "app", "Game", 1, null, recorded, start.AddMinutes(1));
        Assert.True(await PrefillContainerOrchestrationTests.WaitForALockWaitAsync(database.Options),
            "the record never waited for the open save of the row");
        await open.CommitAsync();

        Assert.Equal(changed, await record.WaitAsync(TimeSpan.FromSeconds(30)));
        await using var read = new AppDbContext(database.Options);
        Assert.Equal(recorded, await read.PrefillCachedApps
            .Where(app => app.Id == row.Id)
            .Select(app => app.CacheRevision)
            .SingleAsync());
    }
}
