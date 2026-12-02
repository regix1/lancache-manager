using System.Text.Json;
using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Infrastructure.Data;

namespace LancacheManager.Tests;

/// <summary>
/// Every Battle.net product the TACT catalog names draws a banner: the catalog's product code, the
/// curated banner map and the embedded JPEG all meet on the same key.
/// </summary>
public sealed class BattleNetCatalogBannerTests
{
    [Theory]
    [InlineData("aris", "DOOM: The Dark Ages")]
    [InlineData("ark", "The Outer Worlds 2")]
    [InlineData("lbra", "Tony Hawk's Pro Skater 3 + 4")]
    [InlineData("lyra", "The Witcher 3: Wild Hunt — Remastered")]
    [InlineData("malb", "Cyberpunk 2077")]
    [InlineData("wow_classic", "WoW Mists of Pandaria Classic")]
    [InlineData("wow_classic_era", "WoW Classic")]
    [InlineData("wowf", "World of Warcraft: Forever")]
    [InlineData("wow_anniversary", "Burning Crusade Anniversary")]
    public void ProductCodeNamesItsGameWithABanner(string code, string gameName)
    {
        var products = ReadCatalogSection("products");

        Assert.True(products.TryGetValue(code, out var catalogName), $"catalog has no product '{code}'");
        Assert.Equal(gameName, catalogName);
        AssertEmbeddedBanner(code);
        // Its shipped banner is its art: no Steam entry the keyed route would serve ahead of it.
        Assert.Null(SteamAppIds.TryGetSteamAppId("blizzard", code));
    }

    [Fact]
    public void WorldOfWarcraftPathNamesWorldOfWarcraftWithItsBanner()
    {
        // wow, wow_classic, wow_classic_era, wowf and wow_anniversary all publish the tpr/wow CDN path.
        var segment = BattleNetMappingService.ExtractTactSegment("/tpr/wow/data/ab/cd/abcdef");

        Assert.Equal("wow", segment);
        Assert.Equal("World of Warcraft", ReadCatalogSection("products")[segment!]);
        AssertEmbeddedBanner(segment!);
    }

    [Fact]
    public void EveryCatalogGameHasAnEmbeddedBanner()
    {
        var products = ReadCatalogSection("products");

        // An alias maps a CDN path to a product code; its game and banner are that product's.
        foreach (var (path, code) in ReadCatalogSection("aliases"))
        {
            Assert.True(products.ContainsKey(code), $"alias '{path}' names no product '{code}'");
        }

        foreach (var code in products.Keys)
        {
            AssertEmbeddedBanner(code);
        }
    }

    private static void AssertEmbeddedBanner(string code)
    {
        Assert.True(
            BannerSource.TryGetEmbeddedBytesForKey("blizzard", code, out var bytes, out var contentType),
            $"no embedded banner for product '{code}'");
        Assert.Equal("image/jpeg", contentType);
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, bytes.Take(2));
    }

    private static Dictionary<string, string> ReadCatalogSection(string section)
    {
        using var stream = typeof(BannerSource).Assembly
            .GetManifestResourceStream("LancacheManager.tact_products.json")!;
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.GetProperty(section).EnumerateObject()
            .ToDictionary(entry => entry.Name, entry => entry.Value.GetString()!, StringComparer.Ordinal);
    }
}
