using System.Net;
using System.Reflection;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The V1 app list is read in pages, and only Steam saying no more results follow ends it. A page that says
/// more follow but gives no way to ask for them, and a listing that is still not done at the page limit,
/// are failed reads: the caller must not get the pages read so far as the whole list.
/// </summary>
public sealed class SteamAppListPagingEndTests
{
    internal const string FirstPage =
        """{"response":{"apps":[{"appid":10,"name":"Ten"},{"appid":20,"name":"Twenty"}],"have_more_results":true,"last_appid":20}}""";

    [Theory]
    // More follow, but the next page is empty.
    [InlineData("""{"response":{"have_more_results":true,"last_appid":30}}""")]
    // More follow, but the next page does not move past the last app.
    [InlineData("""{"response":{"apps":[{"appid":30,"name":"Thirty"}],"have_more_results":true,"last_appid":20}}""")]
    public async Task GetAppList_APageThatSaysMoreFollowButDoesNotMoveOnFailsTheListingAsync(string secondPage)
    {
        List<SteamWebApiService.SteamApp>? apps = await ListAsync(lastAppId => lastAppId == 0 ? FirstPage : secondPage);

        Assert.True(apps is null, $"Steam answered {secondPage} after a page that said more follow, yet GetAppListAsync answered {apps?.Count} apps as the full list");
    }

    [Fact]
    public async Task GetAppList_AListingStillNotDoneAtThePageLimitFailsTheListingAsync()
    {
        List<SteamWebApiService.SteamApp>? apps = await ListAsync(lastAppId =>
            $$$"""{"response":{"last_appid":{{{lastAppId + 1}}},"have_more_results":true,"apps":[{"appid":{{{lastAppId + 1}}},"name":"App"}]}}""");

        Assert.True(apps is null, $"Every page said more apps follow, yet GetAppListAsync answered the {apps?.Count} apps read before the page limit as the full list");
    }

    // Steam ends the list with a reply that has no apps and does not say more follow.
    [Fact]
    public async Task GetAppList_AnEmptyLastPageEndsTheListingAsync()
    {
        List<SteamWebApiService.SteamApp>? apps = await ListAsync(lastAppId => lastAppId == 0 ? FirstPage : """{"response":{}}""");

        Assert.Equal(new long[] { 10, 20 }, apps?.Select(app => app.AppId));
    }

    // V2 is down and a key is saved, so the listing reads V1 pages; each page's body comes from the last app id it asks after.
    internal static async Task<List<SteamWebApiService.SteamApp>?> ListAsync(Func<long, string> pageAfter)
    {
        string root = Path.Combine(Path.GetTempPath(), "steam-app-list-paging-end-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            StateService state = StateTestMethods.CreateStateService(root);
            var storage = (SteamAuthStorageService)typeof(StateService)
                .GetField("_steamAuthStorage", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(state)!;
            storage.UpdateAuthData(auth => auth.SteamApiKey = "steam-api-key", saveSavedLogin: false);
            var webApi = new SteamWebApiService(
                NullLogger<SteamWebApiService>.Instance,
                new SingleHandlerHttpClients(new V1Pages(pageAfter)),
                storage);

            return await webApi.GetAppListAsync(CancellationToken.None);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>V2 refuses, the V1 key check passes, and each V1 page answers the body named for its <c>last_appid</c>.</summary>
    internal sealed class V1Pages(Func<long, string> pageAfter) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            if (!url.Contains("/IStoreService/GetAppList/v1/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            string body = url.Contains("max_results=50000", StringComparison.Ordinal)
                ? pageAfter(long.Parse(url[(url.IndexOf("last_appid=", StringComparison.Ordinal) + "last_appid=".Length)..]))
                : """{"response":{"apps":[]}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
