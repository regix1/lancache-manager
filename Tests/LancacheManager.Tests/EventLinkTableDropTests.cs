using LancacheManager.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// An event's downloads come from its start and end dates, so the upgrade drops the table that stored
/// event links and keeps every event and download. Rolling the upgrade back recreates the table empty,
/// with the column types and indexes it had before. The cases run on PostgreSQL, the provider the
/// upgrade runs on.
/// </summary>
public sealed class EventLinkTableDropTests
{
    private const string MigrationBeforeTheDrop = "20261119081500_ClearStoredPlaceholderTitles";

    private const string LinkTableExists =
        "SELECT to_regclass('\"EventDownloads\"') IS NOT NULL AS \"Value\"";

    [Fact]
    public async Task Upgrade_DropsTheStoredEventLinksAndKeepsEventsAndDownloadsAsync()
    {
        await using var fixture = await TestDatabase.CreateAsync();
        await using var context = ScratchDatabase(fixture);
        try
        {
            await context.GetService<IMigrator>().MigrateAsync(MigrationBeforeTheDrop);
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"Events\" (\"Name\", \"StartTimeUtc\", \"EndTimeUtc\", \"ColorIndex\", \"CreatedAtUtc\") " +
                "VALUES ('LAN weekend', now() - interval '3 hours', now() - interval '1 hour', 2, now())");
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"Downloads\" (\"Service\", \"ClientIp\", \"Datasource\", \"GameName\", \"SteamAppId\", \"DepotId\", " +
                "\"CacheHitBytes\", \"CacheMissBytes\", \"IsActive\", \"IsEvicted\", \"StartTimeUtc\", \"EndTimeUtc\") " +
                "VALUES ('steam', '10.0.0.5', 'default', 'Dota 2', 570, 571, 2048, 1024, false, false, " +
                "now() - interval '2 hours', now() - interval '119 minutes')");
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"EventDownloads\" (\"EventId\", \"DownloadId\", \"TaggedAtUtc\", \"AutoTagged\") " +
                "SELECT e.\"Id\", d.\"Id\", now(), true FROM \"Events\" e CROSS JOIN \"Downloads\" d");

            await context.Database.MigrateAsync();

            Assert.False(await context.Database.SqlQueryRaw<bool>(LinkTableExists).SingleAsync(),
                "the EventDownloads table still exists after the upgrade");
            Assert.Equal("LAN weekend", await context.Events.AsNoTracking().Select(row => row.Name).SingleAsync());
            Assert.Equal("Dota 2", await context.Downloads.AsNoTracking().Select(row => row.GameName).SingleAsync());
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Rollback_RecreatesTheLinkTableEmptyWithItsBigintColumnsAndIndexesAsync()
    {
        await using var fixture = await TestDatabase.CreateAsync();
        await using var context = ScratchDatabase(fixture);
        try
        {
            await context.Database.MigrateAsync();
            await context.GetService<IMigrator>().MigrateAsync(MigrationBeforeTheDrop);

            Assert.True(await context.Database.SqlQueryRaw<bool>(LinkTableExists).SingleAsync(),
                "the EventDownloads table is missing after the rollback");
            Assert.Equal(0L, await context.Database
                .SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM \"EventDownloads\"")
                .SingleAsync());
            Assert.Equal(
                "AutoTagged boolean,DownloadId bigint,EventId bigint,Id bigint,TaggedAtUtc timestamp with time zone",
                await context.Database.SqlQueryRaw<string>(
                    "SELECT string_agg(concat_ws(' ', column_name, data_type), ',' ORDER BY column_name) AS \"Value\" " +
                    "FROM information_schema.columns WHERE table_name = 'EventDownloads'").SingleAsync());
            Assert.Equal(
                "IX_EventDownloads_DownloadId,IX_EventDownloads_EventId_DownloadId,IX_EventDownloads_TaggedAtUtc,PK_EventDownloads",
                await context.Database.SqlQueryRaw<string>(
                    "SELECT string_agg(indexname, ',' ORDER BY indexname) AS \"Value\" " +
                    "FROM pg_indexes WHERE tablename = 'EventDownloads'").SingleAsync());
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    // A scratch database, as the other migration tests use: CREATE DATABASE waits for a checkpoint.
    private static AppDbContext ScratchDatabase(TestDatabase fixture)
    {
        using var existing = new AppDbContext(fixture.Options);
        var connection = new NpgsqlConnectionStringBuilder(existing.Database.GetConnectionString())
        {
            Database = $"lancache_migration_tests_{Guid.NewGuid():N}",
            SearchPath = "public",
            Pooling = false,
            CommandTimeout = 120
        };
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connection.ConnectionString, options =>
                options.EnableRetryOnFailure(3, TimeSpan.FromSeconds(5), null)).Options);
    }
}
