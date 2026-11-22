using System.Net;
using System.Text;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The Xbox naming pass saves its renames first and fetches banner art for the renamed titles afterwards. The
/// renamed rows are already stored when the banner step fails, so the open dashboard and the Downloads list must
/// still be told to read them again, exactly as after a pass whose banner step succeeds.
/// </summary>
public sealed class XboxRenameRefreshTests
{
    private const string BannerCanceled = "the banner fetch is canceled (a Cancel click or a logout)";
    private const string BannerSaveFails = "the banner art save fails";

    [Fact]
    public async Task ARenameWhoseBannerStepFailsStillTellsTheOpenPagesToRefreshAsync()
    {
        var expected = await EventNamesOfAPassAsync(failure: null);
        Assert.True(expected.Count > 0, "a pass whose banner step succeeds sent nothing, so this case proves nothing");

        var wrong = new List<string>();
        foreach (var failure in new[] { BannerCanceled, BannerSaveFails })
        {
            var sent = await EventNamesOfAPassAsync(failure);
            var missing = expected.Except(sent).ToList();
            if (missing.Count > 0)
            {
                wrong.Add($"when {failure} after the renames were saved, the pass never sent "
                    + $"[{string.Join(", ", missing)}], so the open dashboard and Downloads list keep the "
                    + "unnamed wsus row until an unrelated refresh");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    // Runs one naming pass over one unnamed download whose title has no banner yet, with the banner step failing
    // the given way (or succeeding when null), and returns the names of the events the pass sent.
    private static async Task<HashSet<string>> EventNamesOfAPassAsync(string? failure)
    {
        await using var database = await TestDatabase.CreateAsync();
        await XboxScheduledRefreshProgressTests.SeedUnnamedHaloDownloadAsync(database.Options);

        var saves = new CanceledDetectionUnmappedBucketTests.FailingSaves
        {
            FailuresLeft = failure == BannerSaveFails ? 1 : 0
        };
        var options = new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(saves).Options;
        var banner = new HeldHandler();
        if (failure != BannerCanceled)
        {
            banner.Answer.TrySetResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    XboxScheduledRefreshProgressTests.HaloBannerCatalog,
                    Encoding.UTF8,
                    "application/json")
            });
        }

        var sent = new ScheduledRunReporterTests.CapturingNotificationService();
        using var http = new HttpClient(banner, disposeHandler: false);
        var service = new XboxMappingService(
            new TestDbContextFactory(options),
            sent,
            new XboxApiDirectClient(http, NullLogger<XboxApiDirectClient>.Instance),
            NullLogger<XboxMappingService>.Instance);

        using var cancel = new CancellationTokenSource();
        var pass = service.ResolveDownloadsAsync(cancel.Token);
        if (failure == BannerCanceled)
        {
            await banner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await cancel.CancelAsync();
        }

        try
        {
            await pass.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(failure is null, $"the pass ended normally although {failure}, so this case proves nothing");
        }
        catch (Exception ex) when (failure is not null && ex is OperationCanceledException or DbUpdateException)
        {
            // The banner step's failure ends the pass; what it sent before that is what is checked.
        }

        await using (var read = new AppDbContext(database.Options))
        {
            var row = await read.Downloads.SingleAsync();
            Assert.True(
                row.GameName == "Halo Infinite",
                $"the pass did not save the rename (GameName '{row.GameName}'), so this case proves nothing");
        }

        return sent.Events.Select(captured => captured.EventName).ToHashSet();
    }
}
