// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Reflection;
using System.Text.Json;

namespace LancacheManager.Infrastructure.Data;

/// <summary>
/// Curated <c>game key -&gt; embedded banner</c> lookup for keyed services (Blizzard/Battle.net
/// and Riot) that have no Steam appId or Epic catalog id and therefore cannot use a CDN-by-id
/// guess. Backed by the embedded <c>game_banners.json</c> resource, keyed by Battle.net product
/// code and Riot patchline. The stored GameImage AppId, the controller route segment and the
/// frontend request URL all carry that same key.
/// </summary>
public static class BannerSource
{
    private const string ResourceName = "LancacheManager.game_banners.json";

    /// <summary>
    /// Sentinel scheme used in <c>game_banners.json</c> values. A value of
    /// <c>embedded://{file}</c> means the banner bytes come from the embedded resource
    /// <c>LancacheManager.banners.{file}.jpg</c> and must NEVER be fetched over the network.
    /// </summary>
    private const string EmbeddedScheme = "embedded://";

    /// <summary>Canonical service keys this source covers.</summary>
    public const string BlizzardService = "blizzard";
    public const string RiotService = "riot";
    public const string XboxService = "xbox";

    // (service, game key) -> source url.
    private static readonly Lazy<Dictionary<(string Service, string GameKey), string>> _byKey =
        new(LoadByKey);

    // Curated (service, game key) pairs whose banner is an embedded:// sentinel AND whose JPEG
    // resource is present in the assembly. These are served on-demand (no stored GameImage row
    // needed), so the /available endpoint advertises them and the serve route resolves them instantly.
    private static readonly Lazy<HashSet<(string Service, string GameKey)>> _embeddedKeys =
        new(LoadEmbeddedKeys);

    // Set of curated service keys (the top-level sections of game_banners.json), so NormalizeService
    // recognizes any keyed service present in the data with no code change.
    private static readonly Lazy<HashSet<string>> _services =
        new(() => _byKey.Value.Keys.Select(k => k.Service).ToHashSet(StringComparer.Ordinal));

    /// <summary>
    /// Normalizes a service string to one of the canonical keys this source covers,
    /// or null if the service is not keyed here.
    /// </summary>
    public static string? NormalizeService(string? service)
    {
        if (string.IsNullOrWhiteSpace(service)) return null;
        var lower = service.ToLowerInvariant();
        return lower switch
        {
            // Well-known aliases mapping an nginx/request service name to its game_banners.json key.
            // A cache-domains setup can name Blizzard `blizzard-eu`, `battlenet` or `battle.net`; this
            // must stay in sync with is_blizzard_service in the log processor, which keys those
            // downloads by product.
            _ when lower.Contains("blizzard") || lower.Contains("battle") => BlizzardService,
            "riot" or "riotgames" => RiotService,
            // Xbox is keyed but its banners come from the DisplayCatalog at runtime (NOT the
            // curated game_banners.json / embedded JPEGs), so it is recognized by alias here even
            // though it has no curated section. Its GameImage rows are fetched + stored dynamically.
            "xbox" or "xboxlive" or "microsoft" => XboxService,
            // Any OTHER service with a curated section in game_banners.json is keyed too, so a
            // new keyed service needs only a JSON section + embedded JPEGs (no code change).
            _ => _services.Value.Contains(lower) ? lower : null
        };
    }

    /// <summary>
    /// Canonical cache-file service family for <paramref name="service"/>: folds every alias
    /// <see cref="NormalizeService"/> recognizes plus <c>wsus</c> (Delivery Optimization traffic
    /// whose cache files and LogEntries carry Xbox game slices) to <see cref="XboxService"/>, and
    /// returns any other non-empty service lowercased so cache-overlap checks share one rule.
    /// </summary>
    public static string? CacheServiceFamily(string? service)
    {
        if (string.IsNullOrWhiteSpace(service)) return null;
        var lower = service.ToLowerInvariant();
        if (lower == "wsus") return XboxService;
        return NormalizeService(lower) ?? lower;
    }

    /// <summary>
    /// Resolves the curated banner entry (an embedded:// sentinel) for a keyed (service, game key). Returns null when
    /// the service is not keyed, the key is empty, or no curated entry exists (no fallback
    /// placeholder URL - a missing entry means no banner is fetched).
    /// </summary>
    public static string? TryGetUrl(string? service, string? gameKey)
    {
        var normalized = NormalizeService(service);
        if (normalized == null || string.IsNullOrWhiteSpace(gameKey)) return null;

        return _byKey.Value.TryGetValue((normalized, gameKey), out var url) ? url : null;
    }

    /// <summary>
    /// Resolves an <c>embedded://{file}</c> sentinel URL to the hard-coded banner bytes embedded as
    /// <c>LancacheManager.banners.{file}.jpg</c>. Returns true with the JPEG bytes and
    /// <c>image/jpeg</c> content type when the url is an embedded sentinel whose resource exists;
    /// returns false for any non-embedded url (so the caller can fall through to a network fetch).
    /// This is the sole source for the curated Blizzard and Riot banners - they are never fetched at runtime.
    /// </summary>
    public static bool TryGetEmbeddedBytes(string url, out byte[] bytes, out string contentType)
    {
        bytes = Array.Empty<byte>();
        contentType = "image/jpeg";

        var resourceName = EmbeddedResourceName(url);
        if (resourceName == null) return false;

        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null) return false;

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        bytes = ms.ToArray();
        return bytes.Length > 0;
    }

    /// <summary>
    /// Resolves a curated keyed (service, game key) DIRECTLY to its embedded banner bytes,
    /// without needing a stored GameImage row. Lets the serve route return curated Blizzard/Riot
    /// banners instantly (the JPEGs live in the assembly). Returns false when the service is not
    /// keyed, no curated entry exists for the key, or that entry is not an <c>embedded://</c>
    /// sentinel.
    /// </summary>
    public static bool TryGetEmbeddedBytesForKey(string? service, string? gameKey, out byte[] bytes, out string contentType)
    {
        bytes = Array.Empty<byte>();
        contentType = "image/jpeg";

        var normalized = NormalizeService(service);
        if (normalized == null || string.IsNullOrWhiteSpace(gameKey)) return false;

        return _byKey.Value.TryGetValue((normalized, gameKey), out var url)
            && TryGetEmbeddedBytes(url, out bytes, out contentType);
    }

    /// <summary>
    /// Whether <see cref="TryGetEmbeddedBytesForKey"/> would serve a shipped banner for this
    /// (service, game key), answered from the loaded map without reading the JPEG.
    /// </summary>
    public static bool HasEmbeddedBanner(string? service, string? gameKey)
    {
        var normalized = NormalizeService(service);
        if (normalized == null || string.IsNullOrWhiteSpace(gameKey)) return false;

        return _embeddedKeys.Value.Contains((normalized, gameKey));
    }

    /// <summary>
    /// All curated keyed (service, game key) pairs whose banner is an embedded:// sentinel
    /// with a present JPEG resource. The /available endpoint reports these so the frontend renders
    /// a curated game's banner the instant its card appears, with no fetched GameImage row required.
    /// </summary>
    public static IReadOnlyCollection<(string Service, string GameKey)> EmbeddedBannerKeys() => _embeddedKeys.Value;

    // The resource an embedded:// value names, or null for any other value. The serve path and the
    // loader below both read the resource name from the value, never from the map key.
    private static string? EmbeddedResourceName(string url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !url.StartsWith(EmbeddedScheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var file = url.Substring(EmbeddedScheme.Length).Trim();
        return file.Length == 0 ? null : $"LancacheManager.banners.{file}.jpg";
    }

    private static Dictionary<(string, string), string> LoadByKey()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"Embedded banner map resource '{ResourceName}' not found. " +
                "Verify the EmbeddedResource link in LancacheManager.csproj.");

        // Parsed generically as { service -> { gameKey -> url } } so ANY keyed service in the
        // JSON is loaded with no code change. Non-object top-level values (e.g. the "_comment" doc
        // string, or any future metadata key) are skipped.
        var raw = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(stream, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidOperationException("Embedded game_banners.json is malformed");

        var result = new Dictionary<(string, string), string>();

        foreach (var (service, section) in raw)
        {
            if (section.ValueKind != JsonValueKind.Object) continue;

            var svc = service.ToLowerInvariant();
            foreach (var game in section.EnumerateObject())
            {
                if (game.Value.ValueKind != JsonValueKind.String) continue;
                var url = game.Value.GetString();
                if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(game.Name)) continue;
                result[(svc, game.Name)] = url;
            }
        }

        return result;
    }

    private static HashSet<(string Service, string GameKey)> LoadEmbeddedKeys()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceNames = new HashSet<string>(assembly.GetManifestResourceNames(), StringComparer.Ordinal);

        var keys = new HashSet<(string Service, string GameKey)>();
        foreach (var (key, url) in _byKey.Value)
        {
            if (EmbeddedResourceName(url) is { } resourceName && resourceNames.Contains(resourceName))
            {
                keys.Add(key);
            }
        }

        return keys;
    }
}
