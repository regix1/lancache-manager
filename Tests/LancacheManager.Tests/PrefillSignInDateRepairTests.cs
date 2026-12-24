using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LancacheManager.Tests;

/// <summary>
/// The upgrade gives a stored prefill session that never got a sign-in date its create time, and leaves every
/// row that has a sign-in date as it is. The case runs on PostgreSQL, the provider the upgrade runs on.
/// </summary>
public sealed class PrefillSignInDateRepairTests
{
    private const string MigrationBeforeTheRepair = "20261222190000_AddUserAccountUpdatedAtUtc";

    [Fact]
    public async Task Upgrade_GivesARowWithoutASignInDateItsCreateTimeAndKeepsEveryOtherDateAsync()
    {
        await using TestDatabase fixture = await TestDatabase.CreateAsync();
        await using var context = new AppDbContext(fixture.ScratchOptions());
        try
        {
            await context.GetService<IMigrator>().MigrateAsync(MigrationBeforeTheRepair);
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"PrefillSessions\" (\"SessionId\", \"CreatedBySessionId\", \"Platform\", \"Status\", " +
                "\"IsPersistent\", \"IsAuthenticated\", \"IsPrefilling\", \"CreatedAtUtc\", \"ExpiresAtUtc\", \"LastLoginAtUtc\") " +
                "VALUES ('never-set', gen_random_uuid(), 'Steam', 'Orphaned', true, false, false, " +
                "'2026-11-01T08:00:00Z', '2026-12-01T08:00:00Z', DEFAULT), " +
                "('signed-in', gen_random_uuid(), 'Epic', 'Orphaned', true, false, false, " +
                "'2026-11-01T08:00:00Z', '2026-12-05T09:00:00Z', '2026-11-05T09:00:00Z')");

            await context.Database.MigrateAsync();

            Dictionary<string, DateTime> signIns = await context.PrefillSessions.AsNoTracking()
                .ToDictionaryAsync(row => row.SessionId, row => row.LastLoginAtUtc);
            Assert.Equal(new DateTime(2026, 11, 5, 9, 0, 0, DateTimeKind.Utc), signIns["signed-in"]);
            Assert.Equal(new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc), signIns["never-set"]);
            Assert.Equal(DateTimeKind.Utc, signIns["never-set"].Kind);
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }
}
