using LancacheManager.Core.Services.SteamKit2;

namespace LancacheManager.Tests;

/// <summary>
/// With V2 unavailable and a key saved, the Steam Web API app list is read from V1 in pages. A page that
/// Steam answers 200 but whose body is not the app-list reply is a failed read, the same as a page Steam
/// answers with an error: the caller must not get the pages before it as the whole list.
/// </summary>
public sealed class SteamAppListUnreadablePageTests
{
    [Theory]
    [InlineData("<html><body>Bad Gateway</body></html>")]
    [InlineData("""{"error":"rate limited"}""")]
    public async Task GetAppList_AV1PageThatCannotBeReadFailsTheListingAsync(string secondPageBody)
    {
        List<SteamWebApiService.SteamApp>? apps = await ReadListAsync(secondPageBody);

        Assert.True(
            apps is null,
            $"Steam answered the second V1 app-list page with a body that is not an app list ({secondPageBody}), yet GetAppListAsync answered the {apps?.Count} apps of the first page as the full list");
    }

    [Theory]
    [InlineData("""{"appid":30}""")]
    [InlineData("""{"appid":30,"name":null}""")]
    [InlineData("""{"appid":30,"name":7}""")]
    public async Task GetAppList_AnEntryWithoutANameKeepsItsNumberAndItsPageAsync(string entry)
    {
        List<SteamWebApiService.SteamApp>? apps = await ReadListAsync(
            $$$"""{"response":{"apps":[{{{entry}}},{"appid":40,"name":"Forty"}]}}""");

        Assert.NotNull(apps);
        Assert.Equal(
            [(10, "Ten"), (20, "Twenty"), (30, null), (40, "Forty")],
            apps.Select(app => (app.AppId, app.Name)));
    }

    /// <summary>
    /// The list a full scan gets when the key check passes, the first V1 page sends two apps and says more follow, and
    /// the second page sends <paramref name="secondPageBody"/> with status 200.
    /// </summary>
    private static async Task<List<SteamWebApiService.SteamApp>?> ReadListAsync(string secondPageBody)
    {
        bool secondPageServed = false;
        List<SteamWebApiService.SteamApp>? apps = await SteamAppListPagingEndTests.ListAsync(after =>
        {
            if (after == 0)
            {
                return SteamAppListPagingEndTests.FirstPage;
            }

            secondPageServed = true;
            return secondPageBody;
        });

        Assert.True(secondPageServed, "The V1 listing never asked for its second page, so this case proves nothing");
        return apps;
    }
}
