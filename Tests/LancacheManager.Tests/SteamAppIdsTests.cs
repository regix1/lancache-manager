using System.Text.Json;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;

namespace LancacheManager.Tests;

/// <summary>
/// Guards the single-source game key -> Steam appId map (steam_fallback_appids.json) that makes
/// Blizzard, Xbox and Epic games render Steam's header.jpg when they also exist on Steam.
/// Exercises the generic parse (service -> { gameKey -> appId }, skipping the "_comment" key),
/// service aliasing, the Riot/unknown null fallbacks, and that a title never maps.
/// </summary>
public class SteamAppIdsTests
{
    [Fact]
    public void TryGetSteamAppId_LoadsTheRenamedEmbeddedResource()
    {
        // Proves the embedded resource wiring survived the blizzard_appids.json ->
        // steam_fallback_appids.json rename: a wrong LogicalName or a missing EmbeddedResource entry
        // in the csproj surfaces here as a thrown InvalidOperationException on the first lookup, not
        // a silent empty result.
        Assert.Equal(2357570L, SteamAppIds.TryGetSteamAppId("blizzard", "pro"));
    }

    [Theory]
    [InlineData("pro", 2357570L)]
    [InlineData("fenris", 2344520L)]
    [InlineData("auks", 1938090L)]
    [InlineData("scor", 1172620L)]
    public void TryGetSteamAppId_ResolvesKnownGameToVerifiedAppId(string gameKey, long expectedAppId)
    {
        Assert.Equal(expectedAppId, SteamAppIds.TryGetSteamAppId("blizzard", gameKey));
    }

    [Fact]
    public void TryGetSteamAppId_ComparesTheKeyAsWritten()
    {
        // Store product ids are case-sensitive store ids, so only the id as the store writes it maps.
        Assert.Equal(1240440L, SteamAppIds.TryGetSteamAppId("xbox", "9NP1P1WFS0LB"));
        Assert.Null(SteamAppIds.TryGetSteamAppId("xbox", "9np1p1wfs0lb"));
    }

    [Theory]
    [InlineData("blizzard")]
    [InlineData("Blizzard")]
    [InlineData("battle.net")]
    [InlineData("battlenet")]
    public void TryGetSteamAppId_NormalizesServiceAliases(string service)
    {
        // All Blizzard service aliases must resolve the same mapping (proves NormalizeService reuse).
        Assert.Equal(2344520L, SteamAppIds.TryGetSteamAppId(service, "fenris"));
    }

    [Fact]
    public void TryGetSteamAppId_NormalizesXboxServiceAliases()
    {
        Assert.Equal(1240440L, SteamAppIds.TryGetSteamAppId("xboxlive", "9NP1P1WFS0LB"));
        Assert.Equal(1240440L, SteamAppIds.TryGetSteamAppId("microsoft", "9NP1P1WFS0LB"));
    }

    [Theory]
    [InlineData("wow")]
    [InlineData("hsb")]
    [InlineData("d3")]
    [InlineData("not-a-product-code")]
    public void TryGetSteamAppId_ReturnsNullForGamesNotOnSteam(string gameKey)
    {
        Assert.Null(SteamAppIds.TryGetSteamAppId("blizzard", gameKey));
    }

    [Theory]
    [InlineData("league_of_legends")]
    [InlineData("valorant")]
    [InlineData("bacon")]
    public void TryGetSteamAppId_ReturnsNullForRiotGames(string patchline)
    {
        // The riot section is empty - none of these are on Steam, so there was never anything to
        // resolve. Riot itself is still a keyed banner service (unaffected - see
        // BannerSourceTests); it just has no Steam-appId entries here.
        Assert.Null(SteamAppIds.TryGetSteamAppId("riot", patchline));
    }

    [Theory]
    [InlineData("steam")]
    [InlineData("epicgames")]
    [InlineData("")]
    [InlineData(null)]
    public void TryGetSteamAppId_ReturnsNullForNonKeyedService(string? service)
    {
        Assert.Null(SteamAppIds.TryGetSteamAppId(service, "fenris"));
    }

    [Fact]
    public void TryGetSteamAppId_ReturnsNullForUnknownKey()
    {
        Assert.Null(SteamAppIds.TryGetSteamAppId("blizzard", "definitely-not-a-real-game"));
    }

    [Fact]
    public void AListedStoreIdMapsToItsSteamAppIdAndATitleNeverDoes()
    {
        // Halo Infinite's Store product id and Cyberpunk 2077's Epic app id.
        Assert.Equal(1240440L, SteamAppIds.TryGetSteamAppId("xbox", "9NP1P1WFS0LB"));
        Assert.Equal(1091500L, SteamAppIds.TryGetSteamAppIdForSection("epic", "Ginger"));
        Assert.Equal(
            GameImageFetchService.GetSteamHeaderImageUrl(1091500),
            GameImageFetchService.GetEpicImageUrl(
                SteamAppIds.TryGetSteamAppIdForSection("epic", "Ginger"),
                "https://cdn1.epicgames.com/offer/ginger.jpg"));

        Assert.Null(SteamAppIds.TryGetSteamAppId("xbox", "Sea of Thieves"));
        Assert.Null(SteamAppIds.TryGetSteamAppId("xbox", "sea-of-thieves"));
        Assert.Null(SteamAppIds.TryGetSteamAppIdForSection("epic", "Cyberpunk 2077"));
    }

    [Fact]
    public void SteamBackedKeys_LeavesTheEpicSectionOut()
    {
        Assert.Contains(SteamAppIds.SteamBackedKeys(), entry => entry.Service == "xbox");
        Assert.DoesNotContain(SteamAppIds.SteamBackedKeys(), entry => entry.Service == "epic");
    }

    [Fact]
    public void EveryShippedKeyIsAStoreId()
    {
        using var stream = typeof(SteamAppIds).Assembly
            .GetManifestResourceStream("LancacheManager.steam_fallback_appids.json")!;
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;

        using var catalogStream = typeof(SteamAppIds).Assembly
            .GetManifestResourceStream("LancacheManager.tact_products.json")!;
        using var catalog = JsonDocument.Parse(catalogStream);
        var productCodes = catalog.RootElement.GetProperty("products").EnumerateObject()
            .Select(product => product.Name)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var entry in root.GetProperty("blizzard").EnumerateObject())
        {
            Assert.True(productCodes.Contains(entry.Name), $"blizzard key '{entry.Name}' is not a tact_products.json code");
        }
        foreach (var entry in root.GetProperty("xbox").EnumerateObject())
        {
            Assert.Matches("^[0-9A-Z]{12}$", entry.Name);
        }
        foreach (var entry in root.GetProperty("epic").EnumerateObject())
        {
            Assert.DoesNotContain(" ", entry.Name);
        }
        Assert.Empty(root.GetProperty("riot").EnumerateObject());
    }
}
