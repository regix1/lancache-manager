using LancacheManager.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LancacheManager.Tests;

/// <summary>
/// Versions before the ingest keyed Xbox sessions by product stored every Xbox game a client
/// downloaded in one sitting as one Downloads row. The upgrade splits such a row into one row per
/// product when each of its log rows resolves to a product through the stored CDN patterns. Each
/// case brings a scratch PostgreSQL database to the schema before the upgrade, stores rows the way
/// older versions did, runs the upgrade and reads the rows back.
/// </summary>
public sealed class SplitMergedXboxDownloadsTests
{
    private const string MigrationBeforeTheUpgrade = "20261120120000_DropEventDownloads";
    private const string Halo = "9NP1HALO0001";
    private const string Forza = "9NP2FORZA001";
    private const string HaloUrl = "/filestreamingservice/files/AAAAAAAA-1111-1111-1111-111111111111/halo.msixvc";
    private const string ForzaUrl = "/filestreamingservice/files/bbbbbbbb-2222-2222-2222-222222222222/forza.msixvc";
    private const string GenericUrl = "/filestreamingservice/files/cccccccc-3333-3333-3333-333333333333/windows.cab";

    private static readonly string[] Patterns =
    [
        Pattern(Halo, "Halo Infinite", "/filestreamingservice/files/aaaaaaaa-1111-1111-1111-111111111111"),
        Pattern(Forza, "Forza Horizon 5", "/filestreamingservice/files/bbbbbbbb-2222-2222-2222-222222222222")
    ];

    [Fact]
    public async Task MergedRowBecomesOneRowPerProductAsync()
    {
        string[] rows =
        [
            .. Patterns,
            Download(101, "10.0.0.1", hit: 300, miss: 80, gameName: "Halo Infinite", productId: Halo, minutes: (0, 3)),
            Entry(101, "10.0.0.1", 0, HaloUrl + "?part=1", "HIT", 100),
            Entry(101, "10.0.0.1", 1, HaloUrl + "?part=2", "MISS", 50),
            Entry(101, "10.0.0.1", 2, ForzaUrl + "?part=1", "HIT", 200),
            Entry(101, "10.0.0.1", 3, ForzaUrl + "?part=2", "MISS", 30)
        ];

        await UpgradeAsync(async options =>
        {
            await using var db = new AppDbContext(options);
            var downloads = await db.Downloads.AsNoTracking()
                .Where(d => d.ClientIp == "10.0.0.1")
                .ToListAsync();
            Assert.Equal(2, downloads.Count);

            var halo = Assert.Single(downloads, d => d.XboxAppId == Halo);
            Assert.Equal(101, halo.Id);
            Assert.Equal((100L, 50L), (halo.CacheHitBytes, halo.CacheMissBytes));
            Assert.Equal(At(0), halo.StartTimeUtc);
            Assert.Equal(At(1), halo.EndTimeUtc);
            Assert.Equal(HaloUrl + "?part=2", halo.LastUrl);

            var forza = Assert.Single(downloads, d => d.XboxAppId == Forza);
            Assert.Equal((200L, 30L), (forza.CacheHitBytes, forza.CacheMissBytes));
            Assert.Equal(At(2), forza.StartTimeUtc);
            Assert.Equal(At(3), forza.EndTimeUtc);
            Assert.Equal(ForzaUrl + "?part=2", forza.LastUrl);
            Assert.Equal(("wsus", "default", true), (forza.Service, forza.Datasource, forza.IsPrefill));

            Assert.All(downloads, download =>
            {
                Assert.Null(download.GameName);
                Assert.Null(download.GameImageUrl);
            });
            Assert.Equal(380, downloads.Sum(d => d.CacheHitBytes + d.CacheMissBytes));

            var entries = await db.LogEntries.AsNoTracking()
                .Where(e => e.ClientIp == "10.0.0.1")
                .ToListAsync();
            Assert.All(entries, entry => Assert.Equal(
                entry.Url.StartsWith(HaloUrl, StringComparison.Ordinal) ? halo.Id : forza.Id,
                entry.DownloadId));
        }, rows);
    }

    [Fact]
    public async Task RowWithProductsAndUnresolvedEntriesStaysUnchangedAsync()
    {
        string[] rows =
        [
            .. Patterns,
            Download(102, "10.0.0.2", hit: 300, miss: 60, gameName: "Halo Infinite", productId: Halo, minutes: (0, 2)),
            Entry(102, "10.0.0.2", 0, HaloUrl, "HIT", 100),
            Entry(102, "10.0.0.2", 1, ForzaUrl, "HIT", 200),
            Entry(102, "10.0.0.2", 2, GenericUrl, "MISS", 60)
        ];

        await UpgradeAsync(options => AssertUnchangedAsync(options, "10.0.0.2", 102, 300, 60, "Halo Infinite", Halo), rows);
    }

    [Fact]
    public async Task SingleProductUnresolvedAndUnevenRowsStayUnchangedAsync()
    {
        string[] rows =
        [
            .. Patterns,
            Download(103, "10.0.0.3", hit: 100, miss: 50, gameName: "Halo Infinite", productId: Halo, minutes: (0, 1)),
            Entry(103, "10.0.0.3", 0, HaloUrl + "?part=1", "HIT", 100),
            Entry(103, "10.0.0.3", 1, HaloUrl + "?part=2", "MISS", 50),
            Download(104, "10.0.0.4", hit: 70, miss: 0, gameName: null, productId: null, minutes: (0, 0)),
            Entry(104, "10.0.0.4", 0, GenericUrl, "HIT", 70),
            // Older versions summed only exact HIT and MISS lines, so this row's stored total
            // leaves out the STALE line and no split of its log rows adds up to it.
            Download(105, "10.0.0.5", hit: 100, miss: 0, gameName: null, productId: null, minutes: (0, 1)),
            Entry(105, "10.0.0.5", 0, HaloUrl, "HIT", 100),
            Entry(105, "10.0.0.5", 1, ForzaUrl, "STALE", 40)
        ];

        await UpgradeAsync(async options =>
        {
            await AssertUnchangedAsync(options, "10.0.0.3", 103, 100, 50, "Halo Infinite", Halo);
            await AssertUnchangedAsync(options, "10.0.0.4", 104, 70, 0, null, null);
            await AssertUnchangedAsync(options, "10.0.0.5", 105, 100, 0, null, null);
        }, rows);
    }

    private static async Task AssertUnchangedAsync(
        DbContextOptions<AppDbContext> options,
        string clientIp,
        long id,
        long hit,
        long miss,
        string? gameName,
        string? productId)
    {
        await using var db = new AppDbContext(options);
        var download = Assert.Single(await db.Downloads.AsNoTracking()
            .Where(d => d.ClientIp == clientIp)
            .ToListAsync());
        Assert.Equal(id, download.Id);
        Assert.Equal((hit, miss), (download.CacheHitBytes, download.CacheMissBytes));
        Assert.Equal(gameName, download.GameName);
        Assert.Equal(productId, download.XboxAppId);
        Assert.All(
            await db.LogEntries.AsNoTracking().Where(e => e.ClientIp == clientIp).ToListAsync(),
            entry => Assert.Equal(id, entry.DownloadId));
    }

    private static DateTime At(int minutes) =>
        new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc).AddMinutes(minutes);

    private static string Timestamp(int minutes) => $"'{At(minutes):yyyy-MM-dd HH:mm:ss}+00'";

    private static string Pattern(string productId, string title, string fragment) =>
        "INSERT INTO \"XboxCdnPatterns\" (\"ProductId\", \"Title\", \"UrlFragment\", \"CdnHost\", \"DiscoveredAtUtc\", \"LastSeenAtUtc\") " +
        $"VALUES ('{productId}', '{title}', '{fragment}', 'assets1.xboxlive.com', now(), now())";

    private static string Download(
        long id,
        string clientIp,
        long hit,
        long miss,
        string? gameName,
        string? productId,
        (int Start, int End) minutes)
    {
        var storedName = gameName is null ? "NULL" : $"'{gameName}'";
        var storedProduct = productId is null ? "NULL" : $"'{productId}'";
        return "INSERT INTO \"Downloads\" (\"Id\", \"Service\", \"ClientIp\", \"Datasource\", \"GameName\", \"GameImageUrl\", " +
            "\"XboxAppId\", \"LastUrl\", \"CacheHitBytes\", \"CacheMissBytes\", \"IsActive\", \"IsEvicted\", \"IsPrefill\", " +
            "\"StartTimeUtc\", \"EndTimeUtc\") " +
            $"VALUES ({id}, 'wsus', '{clientIp}', 'default', {storedName}, 'https://images.example/{id}.jpg', {storedProduct}, " +
            $"'{HaloUrl}', {hit}, {miss}, false, false, true, {Timestamp(minutes.Start)}, {Timestamp(minutes.End)})";
    }

    private static string Entry(long downloadId, string clientIp, int minutes, string url, string cacheStatus, long bytes) =>
        "INSERT INTO \"LogEntries\" (\"Timestamp\", \"ClientIp\", \"Service\", \"Method\", \"Url\", \"StatusCode\", " +
        "\"BytesServed\", \"CacheStatus\", \"DownloadId\", \"CreatedAt\", \"Datasource\") " +
        $"VALUES ({Timestamp(minutes)}, '{clientIp}', 'wsus', 'GET', '{url}', 200, {bytes}, '{cacheStatus}', {downloadId}, now(), 'default')";

    /// <summary>
    /// Brings a scratch database to the schema before the upgrade, stores <paramref name="rows"/> there the way older
    /// versions did, runs the upgrade, hands the database to <paramref name="read"/> and drops it afterwards.
    /// </summary>
    private static async Task UpgradeAsync(Func<DbContextOptions<AppDbContext>, Task> read, params string[] rows)
    {
        await using var fixture = await TestDatabase.CreateAsync();
        var options = fixture.ScratchOptions();
        await using var context = new AppDbContext(options);
        try
        {
            await context.GetService<IMigrator>().MigrateAsync(MigrationBeforeTheUpgrade);
            foreach (var row in rows)
            {
                await context.Database.ExecuteSqlRawAsync(row);
            }

            await context.Database.MigrateAsync();
            await read(options);
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }
}
