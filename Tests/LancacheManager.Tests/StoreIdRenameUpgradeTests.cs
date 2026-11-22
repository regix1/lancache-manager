using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// Every store id is named by its store: SteamAppId, EpicAppId, XboxAppId, BattleNetAppId and
/// RiotAppId, in the database, the models and the payloads. The upgrade renames the stored columns
/// and their indexes, so each row keeps its ids. The migration cases run on PostgreSQL, the provider
/// the upgrade runs on.
/// </summary>
public sealed class StoreIdRenameUpgradeTests
{
    private const string MigrationBeforeTheUpgrade = "20261118040332_KeyGameImagesByGameKey";

    [Fact]
    public async Task Upgrade_KeepsEveryStoreIdUnderItsNewNameAsync()
    {
        await using var fixture = await TestDatabase.CreateAsync();
        await using var context = ScratchDatabase(fixture);
        try
        {
            await context.GetService<IMigrator>().MigrateAsync(MigrationBeforeTheUpgrade);
            // Five different values, so a rename that swapped two columns reads back wrong.
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"Downloads\" (\"Service\", \"GameName\", \"GameAppId\", \"EpicAppId\", \"XboxProductId\", " +
                "\"BattleNetProductCode\", \"RiotPatchline\", \"ClientIp\", \"Datasource\", \"CacheHitBytes\", \"CacheMissBytes\", " +
                "\"IsActive\", \"IsEvicted\", \"StartTimeUtc\", \"EndTimeUtc\") VALUES " +
                "('steam', 'Counter-Strike 2', 730, 'e1', '9N1', 'wow', 'valorant', '10.0.0.5', 'alpha', 0, 100, false, false, now(), now())");
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"CachedGameDetections\" (\"GameAppId\", \"EpicAppId\", \"Service\", \"GameName\", \"CacheFilesFound\", " +
                "\"TotalSizeBytes\", \"DepotIdsJson\", \"SampleUrlsJson\", \"DatasourcesJson\", \"IsEvicted\", \"IsUnresolvedDepot\", " +
                "\"LastDetectedUtc\", \"CreatedAtUtc\") VALUES " +
                "(730, NULL, 'steam', 'Counter-Strike 2', 1, 1, '[]', '[]', '[]', false, false, now(), now())");

            await context.Database.MigrateAsync();

            var download = await context.Downloads.AsNoTracking().SingleAsync();
            Assert.Equal(
                (730L, "e1", "9N1", "wow", "valorant"),
                (download.SteamAppId!.Value, download.EpicAppId, download.XboxAppId, download.BattleNetAppId, download.RiotAppId));
            var detection = await context.CachedGameDetections.AsNoTracking().SingleAsync();
            Assert.Equal(730L, detection.SteamAppId);

            var indexes = await context.Database.SqlQueryRaw<string>(
                "SELECT indexname AS \"Value\" FROM pg_indexes " +
                "WHERE schemaname = 'public' AND tablename IN ('Downloads', 'CachedGameDetections')").ToListAsync();
            Assert.Superset(
                new HashSet<string>
                {
                    "IX_Downloads_SteamAppId",
                    "IX_Downloads_XboxAppId",
                    "IX_Downloads_BattleNetAppId",
                    "IX_Downloads_RiotAppId",
                    "IX_CachedGameDetection_SteamAppId_EpicAppId"
                },
                indexes.ToHashSet());
            // The indexes renamed by the upgrade carry the old column names only before it.
            Assert.DoesNotContain(indexes, index =>
                index.Contains("GameApp", StringComparison.Ordinal)
                || index.Contains("Product", StringComparison.Ordinal)
                || index.Contains("Patchline", StringComparison.Ordinal));
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Upgrade_PutsEachDetectionKeyInItsStoreColumnAsync()
    {
        await using var fixture = await TestDatabase.CreateAsync();
        await using var context = ScratchDatabase(fixture);
        try
        {
            await context.GetService<IMigrator>().MigrateAsync(MigrationBeforeTheUpgrade);
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"CachedGameDetections\" (\"GameAppId\", \"EpicAppId\", \"Service\", \"GameName\", \"GameKey\", " +
                "\"CacheFilesFound\", \"TotalSizeBytes\", \"DepotIdsJson\", \"SampleUrlsJson\", \"DatasourcesJson\", \"IsEvicted\", " +
                "\"IsUnresolvedDepot\", \"LastDetectedUtc\", \"CreatedAtUtc\") VALUES " +
                "(0, NULL, 'blizzard', 'Overwatch 2', 'pro', 1, 1, '[]', '[]', '[]', false, false, now(), now()), " +
                "(0, NULL, 'blizzard-eu', 'Diablo IV', 'd4', 1, 1, '[]', '[]', '[]', false, false, now(), now()), " +
                "(0, NULL, 'Blizzard', 'World of Warcraft', 'wow', 1, 1, '[]', '[]', '[]', false, false, now(), now()), " +
                "(0, NULL, 'riot', 'Valorant', 'valorant', 1, 1, '[]', '[]', '[]', false, false, now(), now()), " +
                "(0, NULL, 'xbox', 'Halo', '9N1', 1, 1, '[]', '[]', '[]', false, false, now(), now()), " +
                "(2147483700, 'e1', 'epicgames', 'Fortnite', NULL, 1, 1, '[]', '[]', '[]', false, false, now(), now()), " +
                "(730, NULL, 'steam', 'Counter-Strike 2', NULL, 1, 1, '[]', '[]', '[]', false, false, now(), now())");

            await context.Database.MigrateAsync();

            var rows = (await context.CachedGameDetections.AsNoTracking().ToListAsync())
                .ToDictionary(row => row.GameName, row => (row.SteamAppId, row.EpicAppId, row.BattleNetAppId, row.RiotAppId, row.XboxAppId));
            Assert.Equal((0L, (string?)null, (string?)"pro", (string?)null, (string?)null), rows["Overwatch 2"]);
            Assert.Equal((0L, (string?)null, (string?)"d4", (string?)null, (string?)null), rows["Diablo IV"]);
            Assert.Equal((0L, (string?)null, (string?)"wow", (string?)null, (string?)null), rows["World of Warcraft"]);
            Assert.Equal((0L, (string?)null, (string?)null, (string?)"valorant", (string?)null), rows["Valorant"]);
            Assert.Equal((0L, (string?)null, (string?)null, (string?)null, (string?)"9N1"), rows["Halo"]);
            Assert.Equal((0L, (string?)"e1", (string?)null, (string?)null, (string?)null), rows["Fortnite"]);
            Assert.Equal((730L, (string?)null, (string?)null, (string?)null, (string?)null), rows["Counter-Strike 2"]);

            var columns = await context.Database.SqlQueryRaw<string>(
                "SELECT column_name AS \"Value\" FROM information_schema.columns " +
                "WHERE table_schema = 'public' AND table_name = 'CachedGameDetections'").ToListAsync();
            Assert.DoesNotContain("GameKey", columns);
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public void WireNames_NameEachStoreIdByItsStore()
    {
        // The app's HTTP and SignalR naming (Program.cs: JsonNamingPolicy.CamelCase).
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var download = new Download
        {
            Service = "steam",
            ClientIp = "10.0.0.5",
            SteamAppId = 730,
            EpicAppId = "e1",
            XboxAppId = "9N1",
            BattleNetAppId = "wow",
            RiotAppId = "valorant"
        };

        var names = PropertyNames(JsonSerializer.Serialize(download, options));

        Assert.Superset(
            new HashSet<string> { "steamAppId", "epicAppId", "xboxAppId", "battleNetAppId", "riotAppId" },
            names);
        Assert.DoesNotContain(names, name =>
            name.StartsWith("gameApp", StringComparison.Ordinal)
            || name.Contains("Product", StringComparison.Ordinal)
            || name.Contains("Patchline", StringComparison.Ordinal));

        var game = PropertyNames(JsonSerializer.Serialize(new GameCacheInfo { SteamAppId = 730, GameName = "Counter-Strike 2" }));
        Assert.Contains("steam_app_id", game);
        Assert.DoesNotContain(game, name => name.StartsWith("game_app", StringComparison.Ordinal));
    }

    [Fact]
    public void RemovalContext_NamesTheSteamAppId()
    {
        var context = CacheManagementService.RemovalContext("Portal 2", 620);

        Assert.Equal(620L, context["steamAppId"]);
        Assert.Equal(new[] { "gameName", "steamAppId" }, context.Keys.Order(StringComparer.Ordinal));
    }

    private static HashSet<string> PropertyNames(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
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
