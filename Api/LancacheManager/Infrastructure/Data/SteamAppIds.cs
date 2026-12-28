// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Reflection;
using System.Text.Json;

namespace LancacheManager.Infrastructure.Data;

/// <summary>
/// Single-source <c>game key -&gt; Steam appId</c> lookup for games that ALSO exist on Steam.
/// Backed by the embedded <c>steam_fallback_appids.json</c> resource, which is service-scoped so
/// any service can opt a game into "Steam-first": that game's Steam <c>header.jpg</c> wins over the
/// service's own art.
/// For services normalized by <see cref="BannerSource.NormalizeService"/> (Blizzard, Xbox,
/// Riot), keys are the game keys as stored (product code, patchline, Store product id) and the
/// service is normalized, so this map, the curated banner map, the serve route, and the stored
/// GameImage AppId can never drift. Epic never reaches
/// <see cref="BannerSource.NormalizeService"/>; it resolves its own "epic" section by Epic
/// app id via <see cref="TryGetSteamAppIdForSection"/> instead.
/// </summary>
public static class SteamAppIds
{
    private const string ResourceName = "LancacheManager.steam_fallback_appids.json";

    // (lower-cased section, game key) -> Steam appId.
    private static readonly Lazy<Dictionary<(string Service, string GameKey), long>> _byKey =
        new(LoadByKey);

    /// <summary>
    /// Every curated Blizzard, Riot and Xbox (service, game key) that resolves to a Steam appId. The
    /// serve route answers such a key from Steam's stored header even though nothing is stored under
    /// the key itself, so /available has to report those keys too. Without this it advertised the
    /// Steam appId alone, while the row asking whether a banner exists asks by key, and the banner
    /// never rendered. The Epic section is left out: an Epic game is served by the Epic route from
    /// its own row, never by the keyed route.
    /// </summary>
    public static IEnumerable<(string Service, string GameKey, long SteamAppId)> SteamBackedKeys()
        => _byKey.Value
            .Where(entry => entry.Key.Service is BannerSource.BlizzardService
                or BannerSource.RiotService
                or BannerSource.XboxService)
            .Select(entry => (entry.Key.Service, entry.Key.GameKey, entry.Value));

    /// <summary>
    /// Resolves the Steam appId for a keyed (service, game key), or null when the service is
    /// not keyed, the key is empty, or no Steam mapping exists for that game (in which case
    /// the caller falls back to the curated embedded banner).
    /// </summary>
    public static long? TryGetSteamAppId(string? service, string? gameKey)
    {
        var normalized = BannerSource.NormalizeService(service);
        if (normalized == null || string.IsNullOrWhiteSpace(gameKey)) return null;

        return _byKey.Value.TryGetValue((normalized, gameKey), out var appId)
            ? appId
            : null;
    }

    /// <summary>
    /// Resolves the Steam appId for a raw JSON section key directly, bypassing
    /// <see cref="BannerSource.NormalizeService"/>. For services that are keyed by their own
    /// catalog id (Epic's app id) and never reach the game-key banner lookup / NormalizeService
    /// gate that blizzard/riot/xbox go through.
    /// <paramref name="section"/> must match the literal top-level key used in
    /// <c>steam_fallback_appids.json</c> (case-insensitive).
    /// </summary>
    public static long? TryGetSteamAppIdForSection(string section, string? gameKey)
    {
        if (string.IsNullOrWhiteSpace(gameKey)) return null;

        return _byKey.Value.TryGetValue((section.ToLowerInvariant(), gameKey), out var appId)
            ? appId
            : null;
    }

    private static Dictionary<(string, string), long> LoadByKey()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"Embedded Steam appId map resource '{ResourceName}' not found. " +
                "Verify the EmbeddedResource link in LancacheManager.csproj.");

        // Parsed generically as { service -> { gameKey -> appId } } so ANY keyed service in
        // the JSON is loaded with no code change. Non-object top-level values (e.g. the "_comment"
        // doc string, or any future metadata key) are skipped. Keys are store ids, compared as
        // written: Store product ids and Epic app ids are case-sensitive.
        var raw = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(stream, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidOperationException("Embedded steam_fallback_appids.json is malformed");

        var result = new Dictionary<(string, string), long>();

        foreach (var (service, section) in raw)
        {
            if (section.ValueKind != JsonValueKind.Object) continue;

            var svc = service.ToLowerInvariant();
            foreach (var game in section.EnumerateObject())
            {
                if (game.Value.ValueKind != JsonValueKind.Number) continue;
                if (string.IsNullOrWhiteSpace(game.Name)) continue;
                if (!game.Value.TryGetInt64(out var appId) || appId <= 0) continue;
                result[(svc, game.Name)] = appId;
            }
        }

        return result;
    }
}
