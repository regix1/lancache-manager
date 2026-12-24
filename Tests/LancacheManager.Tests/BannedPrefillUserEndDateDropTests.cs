using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LancacheManager.Tests;

/// <summary>
/// The upgrade that lifts the bans past their end date keeps that date as their lift time, and names the app as the
/// one who lifted them.
/// </summary>
public sealed class BannedPrefillUserEndDateDropTests
{
    private const string MigrationBeforeTheDrop = "20261223130000_SetPrefillSessionLastLoginAtDefault";

    [Fact]
    public async Task Upgrade_KeepsTheEndDateOfABanThatRanOutAsItsLiftTimeAsync()
    {
        await using TestDatabase fixture = await TestDatabase.CreateAsync();
        await using var context = new AppDbContext(fixture.ScratchOptions());
        try
        {
            await context.GetService<IMigrator>().MigrateAsync(MigrationBeforeTheDrop);
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"BannedPrefillUsers\" (\"Username\", \"BannedAtUtc\", \"ExpiresAtUtc\", \"IsLifted\") " +
                "VALUES ('ran-out', '2026-10-01T08:00:00Z', '2026-11-01T08:00:00Z', false)");

            await context.Database.MigrateAsync();

            BannedPrefillUser ban = await context.BannedPrefillUsers.AsNoTracking().SingleAsync();
            Assert.Equal(new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc), ban.LiftedAtUtc);
            Assert.Equal("system", ban.LiftedBy);
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }
}
