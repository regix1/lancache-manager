using LancacheManager.Infrastructure.Data;

namespace LancacheManager.Tests;

/// <summary>
/// Guards the data-driven keyed banner source: the generic game_banners.json parse
/// (service -> { gameKey -> url }, skipping the "_comment" doc key), the service alias/normalization,
/// and the on-demand embedded serve (curated banners are served from the assembly with no stored
/// GameImage row, so they render the instant a curated game card appears).
/// </summary>
public class BannerSourceTests
{
    [Theory]
    [InlineData("blizzard", "blizzard")]
    [InlineData("Blizzard", "blizzard")]
    [InlineData("battle.net", "blizzard")]
    [InlineData("battlenet", "blizzard")]
    [InlineData("blizzard-eu", "blizzard")]
    [InlineData("riot", "riot")]
    [InlineData("riotgames", "riot")]
    public void NormalizeService_MapsKnownServicesAndAliases(string input, string expected)
    {
        Assert.Equal(expected, BannerSource.NormalizeService(input));
    }

    [Theory]
    [InlineData("steam")]
    [InlineData("epicgames")]
    [InlineData("wsus")]
    [InlineData("")]
    [InlineData(null)]
    public void NormalizeService_ReturnsNullForNonKeyedServices(string? input)
    {
        Assert.Null(BannerSource.NormalizeService(input));
    }

    [Fact]
    public void EmbeddedBannerKeys_ParsesCuratedJsonAndFindsPresentResources()
    {
        // Exercises the generic parse end-to-end: a malformed/empty parse or a missing JPEG resource
        // would yield an empty set (or throw), so a non-empty result proves the data-driven load works
        // AND the embedded banner assets are wired into the assembly.
        var keys = BannerSource.EmbeddedBannerKeys();
        Assert.NotEmpty(keys);
    }

    [Fact]
    public void TryGetEmbeddedBytesForKey_ServesACuratedBannerWithoutAStoredRow()
    {
        var (service, gameKey) = BannerSource.EmbeddedBannerKeys().First();

        Assert.True(BannerSource.TryGetEmbeddedBytesForKey(service, gameKey, out var bytes, out var contentType));
        Assert.NotEmpty(bytes);
        Assert.Equal("image/jpeg", contentType);
    }

    [Fact]
    public void TryGetEmbeddedBytesForKey_ReturnsFalseForUnknownKeyOrService()
    {
        Assert.False(BannerSource.TryGetEmbeddedBytesForKey("blizzard", "definitely-not-a-real-game", out _, out _));
        Assert.False(BannerSource.TryGetEmbeddedBytesForKey("steam", BannerSource.EmbeddedBannerKeys().First().GameKey, out _, out _));
    }

    [Fact]
    public void TeamfightTacticsTrafficGetsItsEmbeddedRiotBanner()
    {
        // The Rust processor keys teamfighttactics.* Riot traffic by the patchline "teamfighttactics".
        const string gameKey = "teamfighttactics";

        Assert.Equal("embedded://teamfight-tactics", BannerSource.TryGetUrl("riot", gameKey));
        Assert.Contains(("riot", gameKey), BannerSource.EmbeddedBannerKeys());
        Assert.True(BannerSource.TryGetEmbeddedBytesForKey("riot", gameKey, out var bytes, out var contentType));
        Assert.Equal("image/jpeg", contentType);
        Assert.Equal("d1b267bd6a34678f38eeb030afb87809c85c540e53244c58e376faeb1a3b3e04",
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
    }
}
