using System.Globalization;
using System.Reflection;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;

namespace LancacheManager.Tests;

public partial class XboxScheduledRefreshProgressTests
{
    private const string ApprovedTokenBody = """{"access_token":"access","refresh_token":"replacement"}""";
    private const string CatalogWithoutBanners = """{"Products":[]}""";
    private static readonly string[] ThreeOwnedTitles = ["9NBLGGH4R311", "9NBLGGH4R312", "9NBLGGH4R313"];

    [Fact]
    public async Task AnXboxSignInEndsCompletedWhileItsTitlesAreStillBeingReadAsync()
    {
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = ApprovedTokenBody,
            CompleteHarvest = true,
            HoldFirstHarvest = true
        };
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, auth);
        var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
        var attempt = Guid.NewGuid();

        await harness.Service.StartLoginAsync(null, caller: owner, attemptId: attempt);
        // Microsoft approved and the account checks passed; the read of the owned titles is held here.
        await auth.FirstHarvestReached.WaitAsync(TimeSpan.FromSeconds(20));
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (harness.Service.GetAuthStatus(owner, attempt).LoginEnding is null && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }

            var ending = harness.Service.GetAuthStatus(owner, attempt).LoginEnding;
            Assert.True(ending?.Status == OperationStatus.Completed,
                "the Xbox sign-in window is still waiting after Microsoft confirmed: its ending is "
                + (ending is null ? "not recorded" : ending.Status.ToString())
                + " while the catalog's titles are still being read, so the window closes only after the whole catalog job");
            var completedStates = harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged)
                .OfType<SignalRNotifications.XboxMappingAuthStateChanged>()
                .Count(state => state.Status == OperationStatus.Completed);
            Assert.True(completedStates == 1,
                $"no completed sign-in event was sent while the titles were being read ({completedStates} sent)");
        }
        finally
        {
            auth.ReleaseFirstHarvest();
        }

        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task AnXboxSignInCardCountsTheTitlesItReadsAndEndsWithTheGameCountAsync()
    {
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = ApprovedTokenBody,
            CompleteHarvest = true,
            OwnedProductIds = ThreeOwnedTitles
        };
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, auth);
        var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);

        await harness.Service.StartLoginAsync(null, caller: owner);
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(30));

        AssertTheCardCountedThreeTitles(harness);
        var complete = Assert.Single(harness.Notifications.EventsFor(SignalREvents.XboxMappingComplete)
            .OfType<ScheduledRunCompleteEvent>());
        Assert.True(complete.StageKey == "signalr.xboxMapping.mappingDone" && ContextNumber(complete.Context, "count") == 3,
            $"the sign-in card ended on {complete.StageKey} with count [{ContextNumber(complete.Context, "count")}], "
            + "not on signalr.xboxMapping.mappingDone with the 3 games it mapped");
    }

    [Fact]
    public async Task AScheduledXboxRefreshCountsTheTitlesItReadsAsync()
    {
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = ApprovedTokenBody,
            CompleteHarvest = true,
            OwnedProductIds = ThreeOwnedTitles
        };
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, auth);
        using var signer = XblRequestSigner.CreateNew();
        harness.AuthStorage.SaveAuthData(new XboxAuthData
        {
            OwnerAccountId = Guid.NewGuid(),
            RefreshToken = "original",
            DeviceKeyPkcs8 = signer.ExportPkcs8Base64()
        });
        typeof(XboxCatalogMappingService).GetField("_isAuthenticated", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(harness.Service, true);

        await harness.Service.RefreshNowAsync();
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(30));

        AssertTheCardCountedThreeTitles(harness);
    }

    private static void AssertTheCardCountedThreeTitles(Harness harness)
    {
        // The stub's three titles each resolved to a fragment, so the run had three games to count.
        Assert.Equal(3, harness.Service.GamesDiscovered);
        var progress = harness.Notifications.EventsFor(SignalREvents.XboxMappingProgress)
            .OfType<ScheduledRunProgressEvent>()
            .ToList();
        Assert.True(progress.Any(p => p.StageKey == "signalr.xboxMapping.readingLibrary"
                && ContextNumber(p.Context, "done") == 3
                && ContextNumber(p.Context, "total") == 3),
            "the Xbox mapping card never showed signalr.xboxMapping.readingLibrary at 3 / 3 for the 3 owned titles; it showed only "
            + string.Join(", ", progress.Select(p => p.StageKey)));
    }

    private static int? ContextNumber(Dictionary<string, object?>? context, string key) =>
        context is not null && context.TryGetValue(key, out var value) && value is not null
            ? Convert.ToInt32(value, CultureInfo.InvariantCulture)
            : null;
}
