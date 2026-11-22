using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;

namespace LancacheManager.Tests;

/// <summary>
/// Guards the Epic Steam-first image fallback: an Epic game whose Epic app id has a curated Steam
/// appId (steam_fallback_appids.json "epic" section) renders Steam's header.jpg instead of Epic's own
/// art. These tests exercise GetEpicImageUrl directly, the branch the stale refresh uses to pick
/// Steam-first vs Epic's own art, and SteamAppIds.TryGetSteamAppIdForSection; the fetch
/// pass itself is covered by GameImageRefreshInPlaceTests. The GameImage
/// row FetchEpicImageAsync stores is unconditionally keyed by (AppId = mapping.AppId,
/// Service = "epicgames") regardless of which branch produced the url - that key never changes,
/// only the fetched bytes' source does.
/// </summary>
public class GameImageFetchServiceEpicImageUrlTests
{
    [Fact]
    public void GetEpicImageUrl_PrefersSteamHeaderOverEpicArt_WhenSteamAppIdResolved()
    {
        const long overwatchSteamAppId = 2357570;

        var url = GameImageFetchService.GetEpicImageUrl(overwatchSteamAppId, "https://cdn.epicgames.com/help/some-epic-art.jpg?w=200");

        Assert.Equal(GameImageFetchService.GetSteamHeaderImageUrl(overwatchSteamAppId), url);
        Assert.DoesNotContain("epicgames.com", url);
    }

    [Fact]
    public void GetEpicImageUrl_FallsBackToEpicArt_WhenNoSteamAppIdResolved()
    {
        const string epicImageUrl = "https://cdn.epicgames.com/help/some-epic-art.jpg";

        var url = GameImageFetchService.GetEpicImageUrl(steamAppId: null, epicImageUrl);

        Assert.Equal(EpicApiDirectClient.EnsureResizeParams(epicImageUrl), url);
    }

    [Fact]
    public void TryGetSteamAppIdForSection_ReachesARawSectionKeyThatNormalizeServiceRejects()
    {
        // NormalizeService has no alias for "epic" (Epic is keyed by its own store id, not by a game key), so
        // TryGetSteamAppId - which goes through NormalizeService - can never resolve it.
        Assert.Null(BannerSource.NormalizeService("epic"));
        Assert.Null(SteamAppIds.TryGetSteamAppId("epic", "Ginger"));

        // TryGetSteamAppIdForSection reads the raw JSON section directly, bypassing that gate, so it
        // resolves Cyberpunk 2077's Epic app id from the "epic" section.
        Assert.Equal(1091500L, SteamAppIds.TryGetSteamAppIdForSection("epic", "Ginger"));

        // "blizzard" is both a real, non-empty section AND (unlike "epic") one NormalizeService
        // already accepts, so agreement here proves TryGetSteamAppIdForSection reads directly off the
        // section key rather than depending on NormalizeService for the actual value.
        Assert.Equal(
            SteamAppIds.TryGetSteamAppId("blizzard", "pro"),
            SteamAppIds.TryGetSteamAppIdForSection("blizzard", "pro"));
    }

    [Fact]
    public void TryGetSteamAppIdForSection_IsCaseInsensitiveOnTheSectionKey()
    {
        Assert.Equal(2357570L, SteamAppIds.TryGetSteamAppIdForSection("Blizzard", "pro"));
        Assert.Equal(2357570L, SteamAppIds.TryGetSteamAppIdForSection("BLIZZARD", "pro"));
    }

    [Fact]
    public void TryGetSteamAppIdForSection_ReturnsNullForUnknownSectionOrGameKey()
    {
        Assert.Null(SteamAppIds.TryGetSteamAppIdForSection("not-a-real-service", "pro"));
        Assert.Null(SteamAppIds.TryGetSteamAppIdForSection("blizzard", "definitely-not-a-real-game"));
        Assert.Null(SteamAppIds.TryGetSteamAppIdForSection("blizzard", ""));
    }
}
