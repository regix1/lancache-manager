using System.Reflection;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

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
        string root = Path.Combine(Path.GetTempPath(), "steam-app-list-unreadable-page-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            StateService state = StateTestMethods.CreateStateService(root);
            var storage = (SteamAuthStorageService)typeof(StateService)
                .GetField("_steamAuthStorage", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(state)!;
            storage.UpdateAuthData(auth => auth.SteamApiKey = "steam-api-key", saveSavedLogin: false);
            // The key check passes, the first V1 page sends two apps and says more follow, and the second page
            // sends secondPageBody with status 200.
            bool secondPageServed = false;
            var steamApi = new SteamAppListPagingEndTests.V1Pages(after =>
            {
                if (after == 0)
                {
                    return """{"response":{"apps":[{"appid":10,"name":"Ten"},{"appid":20,"name":"Twenty"}],"have_more_results":true,"last_appid":20}}""";
                }

                secondPageServed = true;
                return secondPageBody;
            });
            var webApi = new SteamWebApiService(
                NullLogger<SteamWebApiService>.Instance,
                new SingleHandlerHttpClients(steamApi),
                storage);

            List<SteamWebApiService.SteamApp>? apps = await webApi.GetAppListAsync(CancellationToken.None);

            Assert.True(secondPageServed, "The V1 listing never asked for its second page, so this case proves nothing");
            Assert.True(
                apps is null,
                $"Steam answered the second V1 app-list page with a body that is not an app list ({secondPageBody}), yet GetAppListAsync answered the {apps?.Count} apps of the first page as the full list");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
