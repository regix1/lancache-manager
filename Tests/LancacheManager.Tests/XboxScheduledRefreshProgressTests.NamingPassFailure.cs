using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// The naming pass saves its renames first and stores banner art for the renamed titles afterwards. When that banner
/// save fails the renames are already stored, so the refresh goes on like after any other failed step: it still runs
/// the banner backfill and ends completed with a step warning, never failed with the raw database error.
/// </summary>
public partial class XboxScheduledRefreshProgressTests
{
    [Fact]
    public async Task ARefreshWhoseNamingPassCannotSaveBannerArtStillBackfillsAndEndsWithAStepWarningAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var harness = await NewNamingPassHarnessAsync(database);

        var thrown = await Record.ExceptionAsync(() => harness.Service.RefreshNowAsync());
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var (renamedTo, bannerUrl) = await ReadNamingResultAsync(database);
        Assert.True(renamedTo == "Halo Infinite", $"the naming pass did not save the rename (GameName '{renamedTo}'), so this case proves nothing");

        var terminal = harness.Notifications.XboxLifecycleEvents().Single(e => e.IsTerminal);
        var warnings = harness.Tracker.GetOperation(terminal.OperationId)!.Warnings;
        var wrong = new List<string>();
        if (terminal.Status != OperationStatus.Completed || thrown is not null)
        {
            wrong.Add($"the refresh ended {terminal.Status} (stage '{terminal.StageKey}', thrown: {thrown?.Message}) although "
                + "the renames were saved and only the naming pass's banner save failed");
        }

        if (!warnings.Any(warning => warning.StageKey == "common.notifications.warnings.xboxStepsFailed"))
        {
            wrong.Add("the refresh left no xboxStepsFailed warning for the failed naming step");
        }

        if (string.IsNullOrEmpty(bannerUrl))
        {
            wrong.Add("the banner backfill never ran after the failed naming step, so the renamed title still has no banner art");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    // Seeds one unnamed wsus download whose product has a stored title and no banner yet, and builds a harness on that
    // database whose first save (the naming pass's banner save) fails; the rename is a bulk update and is still saved.
    private static async Task<Harness> NewNamingPassHarnessAsync(TestDatabase database, HttpMessageHandler? authHandler = null)
    {
        await SeedUnnamedHaloDownloadAsync(database.Options);
        return new Harness(
            new StubCatalogHandler(HaloBannerCatalog),
            authHandler,
            new CanceledDetectionUnmappedBucketTests.FailingSaves { FailuresLeft = 1 },
            database.Options);
    }

    /// <summary>The public DisplayCatalog's answer for the seeded product: one banner image.</summary>
    internal const string HaloBannerCatalog =
        """{"Products":[{"ProductId":"9NBLGGH537DL","LocalizedProperties":[{"ProductTitle":"Halo Infinite","Images":[{"Uri":"//store-images.example.test/halo.jpg","ImagePurpose":"SuperHeroArt","Height":1080,"Width":1920}]}]}]}""";

    /// <summary>Seeds one unnamed wsus download whose product has a stored title ("Halo Infinite") and no banner yet.</summary>
    internal static async Task SeedUnnamedHaloDownloadAsync(DbContextOptions<AppDbContext> options)
    {
        const string productId = "9NBLGGH537DL";
        await using var seed = new AppDbContext(options);
        seed.XboxGameMappings.Add(new XboxGameMapping
        {
            ProductId = productId,
            Title = "Halo Infinite",
            LastSeenAtUtc = DateTime.UtcNow
        });
        var download = ResolverUnmatchedScanTests.NewDownload("wsus", "https://assets.example.test/no-pattern", active: false);
        download.XboxAppId = productId;
        seed.Downloads.Add(download);
        await seed.SaveChangesAsync();
    }

    // The seeded download's name and its product's stored banner, as the Downloads list and the mappings list read them.
    private static async Task<(string? GameName, string? ImageUrl)> ReadNamingResultAsync(TestDatabase database)
    {
        await using var read = new AppDbContext(database.Options);
        return ((await read.Downloads.SingleAsync()).GameName, (await read.XboxGameMappings.SingleAsync()).ImageUrl);
    }
}
