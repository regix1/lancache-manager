using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// Banners are stored and served by the game key: a Blizzard product code, a Riot patchline or an
/// Xbox Store product id. The upgrade moves each banner stored before it onto its game's one key, so
/// it keeps showing with no fetch pass, and deletes a banner that cannot take exactly one key. The
/// migration cases run on PostgreSQL, the provider the upgrade runs on.
/// </summary>
[Collection(nameof(GameImageExecutionLockCollection))]
public sealed class BannerKeyUpgradeTests
{
    private const string MigrationBeforeTheUpgrade = "20261118013335_AddUserSessionSignInMethod";

    [Fact]
    public async Task Upgrade_KeepsABannerWhoseTitleHasOneKeyAndDeletesTheOthersAsync()
    {
        await using var fixture = await TestDatabase.CreateAsync();
        await using var context = ScratchDatabase(fixture);
        try
        {
            await context.GetService<IMigrator>().MigrateAsync(MigrationBeforeTheUpgrade);
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"XboxGameMappings\" (\"ProductId\", \"Title\", \"DiscoveredAtUtc\", \"LastSeenAtUtc\", \"ImageUrl\") VALUES " +
                "('9NA', 'Halo Infinite', now(), now(), NULL), " +
                "('9N1', 'Halo', now(), now(), NULL), " +
                "('9N2', 'Halo', now(), now(), NULL)");
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"GameImages\" (\"AppId\", \"Service\", \"ImageData\", \"ContentType\", \"SourceUrl\", \"FetchedAtUtc\") VALUES " +
                "('world-of-warcraft', 'blizzard', decode('01', 'hex'), 'image/jpeg', 'embedded://world-of-warcraft', now()), " +
                "('valorant', 'riot', decode('02', 'hex'), 'image/jpeg', 'embedded://valorant', now()), " +
                "('halo-infinite', 'xbox', decode('03', 'hex'), 'image/jpeg', NULL, now()), " +
                "('halo', 'xbox', decode('04', 'hex'), 'image/jpeg', NULL, now()), " +
                "('forgotten-game', 'xbox', decode('05', 'hex'), 'image/jpeg', NULL, now())");

            await context.Database.MigrateAsync();

            var rows = await context.GameImages
                .AsNoTracking()
                .OrderBy(image => image.Service).ThenBy(image => image.AppId)
                .Select(image => new { image.Service, image.AppId, image.ImageData })
                .ToListAsync();
            Assert.Equal(
                new[] { ("blizzard", "wow", (byte)1), ("riot", "valorant", (byte)2), ("xbox", "9NA", (byte)3) },
                rows.Select(row => (row.Service, row.AppId, row.ImageData.Single())));
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Upgrade_MarksEveryEpicBannerDueForRefreshAndLeavesSteamBannersAsync()
    {
        await using var fixture = await TestDatabase.CreateAsync();
        await using var context = ScratchDatabase(fixture);
        try
        {
            await context.GetService<IMigrator>().MigrateAsync(MigrationBeforeTheUpgrade);
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"GameImages\" (\"AppId\", \"Service\", \"ImageData\", \"ContentType\", \"SourceUrl\", \"FetchedAtUtc\") VALUES " +
                "('Ginger', 'epicgames', decode('0a', 'hex'), 'image/jpeg', NULL, date_trunc('second', now() - interval '1 day')), " +
                "('1091500', 'steam', decode('0b', 'hex'), 'image/jpeg', NULL, date_trunc('second', now() - interval '1 day'))");
            var steamFetchedAtUtc = await context.GameImages.AsNoTracking()
                .Where(image => image.Service == "steam")
                .Select(image => image.FetchedAtUtc)
                .SingleAsync();

            await context.Database.MigrateAsync();

            var epic = await context.GameImages.AsNoTracking().SingleAsync(image => image.Service == "epicgames");
            Assert.True(epic.FetchedAtUtc < DateTime.UtcNow.AddDays(-7),
                $"the Epic banner was fetched at {epic.FetchedAtUtc:o}, so the next pass would not refresh it");
            Assert.Equal(new byte[] { 0x0a }, epic.ImageData);

            var steam = await context.GameImages.AsNoTracking().SingleAsync(image => image.Service == "steam");
            Assert.Equal(steamFetchedAtUtc, steam.FetchedAtUtc);
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task KeyRoute_ServesTheShippedBannerByCodeAndEachEditionsOwnBannerAsync()
    {
        var firstEdition = Enumerable.Repeat((byte)0x11, 6000).ToArray();
        var secondEdition = Enumerable.Repeat((byte)0x22, 6000).ToArray();
        await using var context = EmbeddedBannerVersionTests.CreateContext();
        context.GameImages.AddRange(
            new GameImage { AppId = "9N1", Service = "xbox", ImageData = firstEdition, FetchedAtUtc = DateTime.UtcNow },
            new GameImage { AppId = "9N2", Service = "xbox", ImageData = secondEdition, FetchedAtUtc = DateTime.UtcNow });
        await context.SaveChangesAsync();
        var controller = EmbeddedBannerVersionTests.CreateController(context);

        Assert.True(BannerSource.TryGetEmbeddedBytes("embedded://world-of-warcraft", out var shipped, out _));
        var wow = Assert.IsType<FileContentResult>(
            await controller.GetKeyedHeaderImageAsync("blizzard", "wow", null, CancellationToken.None));
        Assert.Equal(shipped, wow.FileContents);

        var first = Assert.IsType<FileContentResult>(
            await controller.GetKeyedHeaderImageAsync("xbox", "9N1", null, CancellationToken.None));
        Assert.Equal(firstEdition, first.FileContents);
        var second = Assert.IsType<FileContentResult>(
            await controller.GetKeyedHeaderImageAsync("xbox", "9N2", null, CancellationToken.None));
        Assert.Equal(secondEdition, second.FileContents);

        var listed = Assert.IsType<AvailableGameImagesResponse>(
            Assert.IsType<OkObjectResult>(
                (await controller.GetAvailableImageIdsAsync(CancellationToken.None)).Result).Value);
        Assert.Contains("wow", (IDictionary<string, long>)listed.Images["blizzard"]);
        Assert.Contains("9N1", (IDictionary<string, long>)listed.Images["xbox"]);
        Assert.Contains("9N2", (IDictionary<string, long>)listed.Images["xbox"]);
        Assert.DoesNotContain(listed.Images.Values, set => set.ContainsKey("world-of-warcraft"));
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
