using System.Net;
using LancacheManager.Core.Services.SteamKit2;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;

namespace LancacheManager.Tests;

/// <summary>
/// Steam's app list with a key holds only games unless the request asks for the other kinds. A full scan reads the apps
/// of this list, so a kind the request leaves out never gets a name.
/// </summary>
public sealed class SteamAppListKindsTests
{
    [Fact]
    public async Task TheAppListAFullScanReads_HoldsEveryKindOfAppSteamListsAsync()
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();
        using var steam = new StubHttpMessageHandler((request, _) => Task.FromResult(Answer(request.RequestUri!)));
        var webApi = new SteamWebApiService(
            NullLogger<SteamWebApiService>.Instance, new SingleHandlerHttpClients(steam), fixture.Storage);

        List<SteamWebApiService.SteamApp>? apps = await webApi.GetAppListAsync(CancellationToken.None);

        Assert.NotNull(apps);
        string[] kinds = ["game", "dlc", "software", "video", "hardware"];
        string[] missing = kinds.Where(kind => !apps.Any(app => app.Name == kind)).ToArray();
        Assert.True(missing.Length == 0,
            $"The app list a full scan reads leaves out these kinds of apps, so their downloads never get a name: {string.Join(", ", missing)}");
    }

    [Theory]
    [InlineData("""{"appid":20}""")]
    [InlineData("""{"appid":20,"name":null}""")]
    [InlineData("""{"appid":20,"name":7}""")]
    public async Task AnEntryWithoutANameInTheListWithoutAKey_KeepsItsNumberAsync(string entry)
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();
        string list = $$$"""{"applist":{"apps":[{"appid":10,"name":"Ten"},{{{entry}}},{"appid":30,"name":"Thirty"}]}}""";
        using var steam = new StubHttpMessageHandler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath.StartsWith("/ISteamApps/GetAppList/v2", StringComparison.Ordinal)
                ? StubHttpMessageHandler.JsonResponse(list)
                : new HttpResponseMessage(HttpStatusCode.NotFound)));
        var webApi = new SteamWebApiService(
            NullLogger<SteamWebApiService>.Instance, new SingleHandlerHttpClients(steam), fixture.Storage);

        List<SteamWebApiService.SteamApp>? apps = await webApi.GetAppListAsync(CancellationToken.None);

        Assert.NotNull(apps);
        Assert.Equal([(10, "Ten"), (20, null), (30, "Thirty")], apps.Select(app => (app.AppId, app.Name)));
    }

    // The older list is gone, and the list with a key answers one app, named after its kind, for each kind asked for.
    private static HttpResponseMessage Answer(Uri address)
    {
        if (!address.AbsolutePath.StartsWith("/IStoreService/GetAppList/v1", StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        Dictionary<string, StringValues> query = QueryHelpers.ParseQuery(address.Query);
        var apps = new List<string>();
        if (Asks(query, "include_games", unlessNamed: true)) apps.Add("""{"appid":10,"name":"game"}""");
        if (Asks(query, "include_dlc", unlessNamed: false)) apps.Add("""{"appid":20,"name":"dlc"}""");
        if (Asks(query, "include_software", unlessNamed: false)) apps.Add("""{"appid":30,"name":"software"}""");
        if (Asks(query, "include_videos", unlessNamed: false)) apps.Add("""{"appid":40,"name":"video"}""");
        if (Asks(query, "include_hardware", unlessNamed: false)) apps.Add("""{"appid":50,"name":"hardware"}""");
        return StubHttpMessageHandler.JsonResponse($$$"""{"response":{"apps":[{{{string.Join(",", apps)}}}]}}""");
    }

    private static bool Asks(Dictionary<string, StringValues> query, string kind, bool unlessNamed) =>
        query.TryGetValue(kind, out StringValues value) ? value == "true" || value == "1" : unlessNamed;
}
