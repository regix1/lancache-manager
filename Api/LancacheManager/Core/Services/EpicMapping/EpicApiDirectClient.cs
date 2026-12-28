// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Net;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Core.Services.EpicMapping;

/// <summary>
/// Lightweight HTTP client that calls Epic Games APIs directly from lancache-manager,
/// without needing a Docker container. Used by EpicMappingService for the
/// Integrations page login flow and periodic catalog refresh.
/// </summary>
public class EpicApiDirectClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<EpicApiDirectClient> _logger;

    // Epic Games Launcher OAuth client credentials (public/well-known)
    private const string EpicClientId = "34a02cf8f4414e29b15921876da36f9a";
    private const string EpicClientSecret = "daafbccc737745039dffe53d94fc76cf";

    // API base URLs
    private const string AccountServiceUrl = "https://account-public-service-prod.ol.epicgames.com";
    private const string LauncherServiceUrl = "https://launcher-public-service-prod06.ol.epicgames.com";
    private const string CatalogServiceUrl = "https://catalog-public-service-prod06.ol.epicgames.com";

    public EpicApiDirectClient(HttpClient httpClient, ILogger<EpicApiDirectClient> logger)
    {
        _logger = logger;
        _httpClient = httpClient;
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>
    /// Gets the authorization URL for the user to visit in their browser.
    /// After logging in, they receive an authorization code to paste back.
    /// </summary>
    public string GetAuthorizationUrl()
    {
        var redirectUrl = Uri.EscapeDataString(
            $"https://www.epicgames.com/id/api/redirect?clientId={EpicClientId}&responseType=code");
        return $"https://www.epicgames.com/id/login?redirectUrl={redirectUrl}";
    }

    /// <summary>
    /// Exchanges an authorization code for OAuth tokens.
    /// </summary>
    public async Task<EpicOAuthTokens> ExchangeAuthCodeAsync(string authorizationCode, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Exchanging Epic authorization code for tokens...");

        var request = new HttpRequestMessage(HttpMethod.Post, $"{AccountServiceUrl}/account/api/oauth/token");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{EpicClientId}:{EpicClientSecret}")));

        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = authorizationCode,
            ["token_type"] = "eg1"
        });

        HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        string json = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Epic OAuth token exchange failed with status {StatusCode}", response.StatusCode);
            // Epic itself failed or refused for now, which says nothing about the code.
            if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new ServiceUnavailableException($"Epic did not answer the sign-in properly: {response.StatusCode}")
                {
                    StageKey = "errors.epic.unavailable",
                    Context = new Dictionary<string, object?> { ["status"] = (int)response.StatusCode }
                };
            }

            // The authorization code is pasted in by the user and expires quickly, so a rejected
            // exchange is a client-fixable input error rather than a server fault. Keep it a 400
            // carrying the real reason instead of the generic 500 message.
            throw new ValidationException($"Epic OAuth failed: {response.StatusCode}. Check your authorization code.")
            {
                StageKey = "errors.epic.oauthFailed",
                Context = new Dictionary<string, object?> { ["status"] = (int)response.StatusCode }
            };
        }

        var tokenResponse = JsonSerializer.Deserialize<EpicTokenResponse>(json);
        if (tokenResponse == null)
        {
            throw new InvalidOperationException("Failed to parse Epic OAuth response");
        }

        _logger.LogInformation("Epic OAuth successful for {DisplayName} (Account: {AccountId})",
            tokenResponse.DisplayName, tokenResponse.AccountId);

        return new EpicOAuthTokens
        {
            AccessToken = tokenResponse.AccessToken ?? throw new InvalidOperationException("No access token in response"),
            RefreshToken = tokenResponse.RefreshToken ?? throw new InvalidOperationException("No refresh token in response"),
            DisplayName = tokenResponse.DisplayName ?? "Epic User",
            AccountId = tokenResponse.AccountId ?? "",
            ExpiresAt = ParseExpiry(tokenResponse),
            RefreshExpiresAt = DateTime.UtcNow.AddSeconds(tokenResponse.RefreshExpiresIn)
        };
    }

    /// <summary>
    /// Refreshes tokens using a saved refresh token.
    /// </summary>
    public async Task<EpicOAuthTokens> RefreshTokenAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Refreshing Epic OAuth tokens...");

        var request = new HttpRequestMessage(HttpMethod.Post, $"{AccountServiceUrl}/account/api/oauth/token");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{EpicClientId}:{EpicClientSecret}")));

        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["token_type"] = "eg1"
        });

        HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        string json = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Epic OAuth refresh failed with status {StatusCode}", response.StatusCode);
            // A 403 can also refuse the address, which a new sign-in would not change, so the error code decides.
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                || (response.StatusCode == HttpStatusCode.Forbidden && NamesRefusedRefreshToken(json)))
            {
                throw new ValidationException($"Epic OAuth refresh failed: {response.StatusCode}")
                {
                    StageKey = "errors.epic.refreshRejected",
                    Context = new Dictionary<string, object?> { ["status"] = response.StatusCode.ToString() }
                };
            }

            response.EnsureSuccessStatusCode();
        }

        var tokenResponse = JsonSerializer.Deserialize<EpicTokenResponse>(json);
        if (tokenResponse == null)
        {
            throw new InvalidOperationException("Failed to parse Epic OAuth refresh response");
        }

        _logger.LogInformation("Epic OAuth refresh successful for {DisplayName}", tokenResponse.DisplayName);

        return new EpicOAuthTokens
        {
            AccessToken = tokenResponse.AccessToken ?? throw new InvalidOperationException("No access token"),
            RefreshToken = tokenResponse.RefreshToken ?? throw new InvalidOperationException("No refresh token"),
            DisplayName = tokenResponse.DisplayName ?? "Epic User",
            AccountId = tokenResponse.AccountId ?? "",
            ExpiresAt = ParseExpiry(tokenResponse),
            RefreshExpiresAt = DateTime.UtcNow.AddSeconds(tokenResponse.RefreshExpiresIn)
        };
    }

    private static bool NamesRefusedRefreshToken(string json)
    {
        try
        {
            using JsonDocument body = JsonDocument.Parse(json);
            return body.RootElement.TryGetProperty("errorCode", out JsonElement errorCode)
                && errorCode.GetString()?.EndsWith(".invalid_refresh_token", StringComparison.Ordinal) == true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // A block page is not Epic's error reply.
            return false;
        }
    }

    /// <summary>
    /// Creates a short-lived exchange code from the manager-owned Epic access token.
    /// </summary>
    public async Task<string> GetExchangeCodeAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{AccountServiceUrl}/account/api/oauth/exchange");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ValidationException($"Epic exchange code request failed: {response.StatusCode}")
            {
                StageKey = "errors.epic.exchangeCodeFailed",
                Context = new Dictionary<string, object?> { ["status"] = response.StatusCode.ToString() }
            };
        }

        var exchange = JsonSerializer.Deserialize<EpicExchangeCodeResponse>(json);
        if (string.IsNullOrWhiteSpace(exchange?.Code))
        {
            throw new InvalidOperationException("Epic exchange code response did not contain a code");
        }

        return exchange.Code;
    }

    /// <summary>
    /// Redeems an exchange code for a distinct OAuth session.
    /// </summary>
    public async Task<EpicOAuthTokens> ExchangeCodeAsync(string exchangeCode, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{AccountServiceUrl}/account/api/oauth/token");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{EpicClientId}:{EpicClientSecret}")));
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "exchange_code",
            ["exchange_code"] = exchangeCode,
            ["token_type"] = "eg1"
        });

        using HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ValidationException($"Epic exchange code redemption failed: {response.StatusCode}")
            {
                StageKey = "errors.epic.exchangeCodeFailed",
                Context = new Dictionary<string, object?> { ["status"] = response.StatusCode.ToString() }
            };
        }

        var tokenResponse = JsonSerializer.Deserialize<EpicTokenResponse>(json)
            ?? throw new InvalidOperationException("Failed to parse Epic exchange token response");

        return new EpicOAuthTokens
        {
            AccessToken = tokenResponse.AccessToken ?? throw new InvalidOperationException("No access token"),
            RefreshToken = tokenResponse.RefreshToken ?? throw new InvalidOperationException("No refresh token"),
            DisplayName = tokenResponse.DisplayName ?? "Epic User",
            AccountId = tokenResponse.AccountId ?? string.Empty,
            ExpiresAt = ParseExpiry(tokenResponse),
            RefreshExpiresAt = DateTime.UtcNow.AddSeconds(tokenResponse.RefreshExpiresIn)
        };
    }

    private static DateTime ParseExpiry(EpicTokenResponse response)
    {
        string[] formats = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"];
        if (!DateTimeOffset.TryParseExact(response.ExpiresAtStr, formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var expiry))
        {
            throw new InvalidOperationException("Epic token response did not contain a valid absolute expiry");
        }
        if (response.RefreshExpiresIn <= 0)
        {
            throw new InvalidOperationException("Epic token response did not contain a positive refresh expiry");
        }
        return expiry.UtcDateTime;
    }

    /// <summary>
    /// Fetches owned games from Epic's launcher assets API, then enriches with catalog metadata.
    /// Returns OwnedGame DTOs compatible with EpicGameMappingService.MergeOwnedGamesAsync(), and how many games'
    /// catalog reads failed. A game Epic has no catalog entry for (404) is not a failure.
    /// </summary>
    public async Task<(List<OwnedGame> Games, int Failed)> GetOwnedGamesAsync(string accessToken, Func<int, int, Task> onProgress, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Fetching Epic owned assets...");

        // Step 1: Get owned assets
        HttpResponseMessage assetsResponse = await FetchLauncherAssetsAsync(accessToken, cancellationToken);
        string assetsJson = await assetsResponse.Content.ReadAsStringAsync(cancellationToken);

        if (!assetsResponse.IsSuccessStatusCode)
        {
            _logger.LogError("Failed to fetch Epic assets: {StatusCode}", assetsResponse.StatusCode);
            throw new InvalidOperationException($"Failed to fetch Epic assets: {assetsResponse.StatusCode}");
        }

        // An account without games gets an empty list. An answer without the list did not answer the question.
        List<EpicAsset> assets = JsonSerializer.Deserialize<List<EpicAsset>>(assetsJson)
            ?? throw new InvalidOperationException("Epic answered the owned assets request without a list");
        _logger.LogInformation("Found {Count} Epic assets", assets.Count);

        // Step 2: Enrich with catalog metadata (title + images)
        var games = new List<OwnedGame>();
        var batchSize = 25;
        var processed = 0;
        int failed = 0;

        for (var i = 0; i < assets.Count; i += batchSize)
        {
            var batch = assets.Skip(i).Take(batchSize).ToList();

            foreach (var asset in batch)
            {
                if (cancellationToken.IsCancellationRequested) break;

                try
                {
                    // Small delay between catalog metadata API calls to avoid rate limiting (429)
                    await Task.Delay(100, cancellationToken);

                    EpicCatalogItem? metadata = await GetCatalogMetadataAsync(accessToken, asset.Namespace, asset.CatalogItemId, cancellationToken);

                    _logger.LogTrace("Epic catalog metadata for {AppName}: title={Title}", asset.AppName, metadata?.Title ?? "(null)");
                    if (metadata != null)
                    {
                        var imageUrl = GetBestImageUrl(metadata.KeyImages);
                        if (imageUrl == null && metadata.KeyImages?.Count > 0)
                        {
                            var types = string.Join(", ", metadata.KeyImages
                                .Where(ki => !string.IsNullOrEmpty(ki.Type))
                                .Select(ki => $"{ki.Type}({ki.Width}x{ki.Height})"));
                            _logger.LogWarning("No landscape image found for {AppName}. Available types: {Types}",
                                asset.AppName, types);
                        }
                        games.Add(new OwnedGame
                        {
                            AppId = asset.AppName,
                            Name = metadata.Title ?? string.Empty,
                            ImageUrl = imageUrl
                        });
                    }
                    else
                    {
                        games.Add(new OwnedGame
                        {
                            AppId = asset.AppName,
                            Name = string.Empty
                        });
                    }
                }
                // A request that times out throws TaskCanceledException too; only the caller's own cancel stops the loop. The
                // games read so far are returned and the one in flight is left out, so a cancel stores no name-only game.
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return (games, failed);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    failed++;
                    _logger.LogWarning(ex, "Failed to get catalog metadata for {AppName}, leaving the name empty", asset.AppName);
                    games.Add(new OwnedGame
                    {
                        AppId = asset.AppName,
                        Name = string.Empty
                    });
                }

                processed++;
                await onProgress(processed, assets.Count);
            }
        }

        _logger.LogInformation("Resolved {Count} Epic games with metadata", games.Count);
        return (games, failed);
    }

    /// <summary>
    /// Gets CDN info from owned assets by looking up each asset's manifest to obtain the
    /// real CDN base URL. The manifest URI contains the actual path used by Epic's CDN
    /// (e.g., /Builds/Org/o-xxx/hash/default) which is what appears in lancache logs.
    /// Also returns how many games' manifest reads failed; a game Epic has no path for is not a failure.
    /// </summary>
    public async Task<(List<CdnInfo> Paths, int Failed)> GetCdnInfoAsync(string accessToken, IReadOnlySet<string> skipAppIds, Func<int, int, Task> onProgress, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Fetching Epic CDN info from assets...");

        HttpResponseMessage assetsResponse = await FetchLauncherAssetsAsync(accessToken, cancellationToken);
        string assetsJson = await assetsResponse.Content.ReadAsStringAsync(cancellationToken);

        if (!assetsResponse.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Failed to fetch Epic assets for CDN info: {assetsResponse.StatusCode}");
        }

        List<EpicAsset> assets = JsonSerializer.Deserialize<List<EpicAsset>>(assetsJson)
            ?? throw new InvalidOperationException("Epic answered the owned assets request without a list");
        _logger.LogInformation("Found {Count} Epic assets, resolving manifest CDN paths...", assets.Count);

        var cdnInfos = new List<CdnInfo>();
        var successCount = 0;
        var failCount = 0;
        var processed = 0;

        foreach (var asset in assets)
        {
            if (cancellationToken.IsCancellationRequested) break;

            // Assets with no usable fields and games whose paths are already stored count as done without a request.
            if (string.IsNullOrEmpty(asset.BuildVersion) || string.IsNullOrEmpty(asset.AppName) || skipAppIds.Contains(asset.AppName))
            {
                processed++;
                await onProgress(processed, assets.Count);
                continue;
            }

            try
            {
                var chunkBaseUrl = await GetManifestBaseUrlAsync(
                    accessToken, asset.Namespace, asset.CatalogItemId, asset.AppName, cancellationToken);

                if (!string.IsNullOrEmpty(chunkBaseUrl))
                {
                    cdnInfos.Add(new CdnInfo
                    {
                        AppId = asset.AppName,
                        Name = asset.AppName,
                        CdnHost = "epicgames-download1.akamaized.net",
                        ChunkBaseUrl = chunkBaseUrl
                    });
                    _logger.LogTrace("Resolved Epic CDN path for {AppName}: {Path}", asset.AppName, chunkBaseUrl);
                    successCount++;
                }
                else
                {
                    _logger.LogWarning("Manifest lookup returned no CDN path for {AppName}, skipping", asset.AppName);
                }
            }
            // The caller's own cancel returns the paths resolved so far; a request that times out is skipped below.
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (cdnInfos, failCount);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to resolve manifest CDN path for {AppName}, skipping", asset.AppName);
                failCount++;
            }

            // Small delay between manifest API calls to avoid rate limiting
            try
            {
                await Task.Delay(100, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (cdnInfos, failCount);
            }

            processed++;
            await onProgress(processed, assets.Count);
        }

        _logger.LogInformation(
            "Epic CDN manifest resolution complete: {SuccessCount} succeeded, {FailCount} failed, {TotalCount} total patterns",
            successCount, failCount, cdnInfos.Count);
        return (cdnInfos, failCount);
    }

    /// <summary>
    /// Fetches the raw launcher assets list from Epic's launcher API.
    /// GET {LauncherServiceUrl}/launcher/api/public/assets/Windows?label=Live
    /// Shared by GetOwnedGamesAsync and GetCdnInfoAsync.
    /// </summary>
    private async Task<HttpResponseMessage> FetchLauncherAssetsAsync(string accessToken, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get,
            $"{LauncherServiceUrl}/launcher/api/public/assets/Windows?label=Live");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await _httpClient.SendToHostAsync(request, cancellationToken);
    }

    /// <summary>
    /// Calls the Epic manifest API for a single asset to obtain the real CDN base URL.
    /// The manifest URI contains the actual path structure used in lancache logs.
    /// </summary>
    private async Task<string?> GetManifestBaseUrlAsync(
        string accessToken, string ns, string catalogItemId, string appName, CancellationToken cancellationToken)
    {
        var url = $"{LauncherServiceUrl}/launcher/api/public/assets/v2/platform/Windows" +
                  $"/namespace/{ns}/catalogItem/{catalogItemId}/app/{appName}/label/Live";
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        // 404 means that Epic has no manifest for this game; any other refusal is a failed read.
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Epic manifest request failed: {response.StatusCode}");
        }

        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        var manifestResponse = JsonSerializer.Deserialize<EpicManifestResponse>(json);

        // Most games have a single Windows element with a single manifest URI.
        // Multiple elements could represent different platform variants, but we only
        // request Windows assets, so the first element/manifest is the correct one.
        // An empty list means, as a 404 does, that Epic has no manifest for this game; a missing part is a failed read.
        List<EpicManifestElement> elements = manifestResponse?.Elements
            ?? throw new InvalidOperationException("Epic manifest answer has no elements");
        if (elements.Count == 0) return null;
        List<EpicManifestEntry> manifests = elements[0].Manifests
            ?? throw new InvalidOperationException("Epic manifest answer has no manifests");
        if (manifests.Count == 0) return null;
        string? manifestUri = manifests[0].Uri;
        if (string.IsNullOrEmpty(manifestUri)) throw new InvalidOperationException("Epic manifest answer has no address");

        // Extract ChunkBaseUrl by stripping the manifest filename from the URI
        // URI: https://epicgames-download1.akamaized.net/Builds/Org/o-xxx/hash/default/manifest.manifest
        // ChunkBaseUrl: /Builds/Org/o-xxx/hash/default
        var uri = new Uri(manifestUri);
        var lastSlash = uri.AbsolutePath.LastIndexOf('/');
        if (lastSlash <= 0) throw new InvalidOperationException("Epic manifest address has no path");
        var pathWithoutFile = uri.AbsolutePath[..lastSlash];
        return pathWithoutFile;
    }

    /// <summary>
    /// Fetches catalog metadata for a single item (title + keyImages).
    /// </summary>
    private async Task<EpicCatalogItem?> GetCatalogMetadataAsync(
        string accessToken, string ns, string catalogItemId, CancellationToken cancellationToken)
    {
        var url = $"{CatalogServiceUrl}/catalog/api/shared/namespace/{ns}/bulk/items" +
                  $"?id={catalogItemId}&includeDLCDetails=true&includeMainGameDetails=true&country=US&locale=en";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        // 404 means that Epic has no catalog entry for this game; any other refusal is a failed read.
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Epic catalog request failed: {response.StatusCode}");
        }

        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        var items = JsonSerializer.Deserialize<Dictionary<string, EpicCatalogItem>>(json);

        return items?.GetValueOrDefault(catalogItemId);
    }

    /// <summary>
    /// Selects the best landscape image URL from keyImages array.
    /// Only selects wide/landscape images - never portrait/tall.
    /// Appends CDN resize parameters so we fetch a compact 640x360 image.
    /// </summary>
    internal static string? GetBestImageUrl(List<EpicKeyImage>? keyImages)
    {
        if (keyImages == null || keyImages.Count == 0) return null;

        // 1. Explicitly-wide types first (guaranteed landscape by name)
        var wideTypes = new[]
        {
            "DieselStoreFrontWide",      // 2560x1440 - primary wide store banner
            "OfferImageWide",            // 2560x1440 - wide offer banner
            "DieselGameBoxWide",         // Wide game box art
        };

        foreach (var wideType in wideTypes)
        {
            var match = keyImages.FirstOrDefault(img =>
                string.Equals(img.Type, wideType, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(img.Url));
            if (match != null)
            {
                var result = EnsureResizeParams(match.Url!);
                return result;
            }
        }

        // 2. DieselGameBox - very common but can be portrait, so require landscape dimensions
        var dieselGameBox = keyImages.FirstOrDefault(img =>
            string.Equals(img.Type, "DieselGameBox", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(img.Url)
            && img.Width > 0 && img.Height > 0 && img.Width > img.Height);
        if (dieselGameBox != null)
        {
            var result = EnsureResizeParams(dieselGameBox.Url!);
            return result;
        }

        // 3. Featured - always landscape (894x488)
        var featured = keyImages.FirstOrDefault(img =>
            string.Equals(img.Type, "Featured", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(img.Url));
        if (featured != null)
        {
            var result = EnsureResizeParams(featured.Url!);
            return result;
        }

        // 4. Last resort: pick the widest landscape image by actual dimensions
        var widestLandscape = keyImages
            .Where(img => !string.IsNullOrEmpty(img.Url) && img.Width > 0 && img.Height > 0 && img.Width > img.Height)
            .OrderByDescending(img => (double)img.Width / img.Height)
            .ThenByDescending(img => img.Width)
            .FirstOrDefault();
        if (widestLandscape != null)
        {
            var result = EnsureResizeParams(widestLandscape.Url!);
            return result;
        }

        return null;
    }

    /// <summary>
    /// Ensures an Epic CDN image URL includes resize parameters without double-applying them.
    /// Appends w=640&amp;h=360&amp;resize=1 (16:9, sufficient for card banners) if not already present.
    /// Used internally by GetBestImageUrl and externally by GameImagesController for legacy DB entries.
    /// </summary>
    internal static string EnsureResizeParams(string imageUrl)
    {
        if (string.IsNullOrEmpty(imageUrl) || !imageUrl.Contains("epicgames.com") || imageUrl.Contains("resize="))
        {
            return imageUrl;
        }

        var separator = imageUrl.Contains('?') ? "&" : "?";
        return $"{imageUrl}{separator}w=640&h=360&resize=1";
    }

    /// <summary>
    /// Fetches currently free games from Epic's public free games promotions API.
    /// This endpoint does NOT require authentication. Returns OwnedGame DTOs
    /// so results can be merged into the mapping DB alongside owned games.
    /// Returns an empty list when there are no active promotions. A failed read, an answer without the
    /// list included, throws, so the caller counts it as a failed step instead of reporting a clean run.
    /// </summary>
    public async Task<List<OwnedGame>> GetFreeGamesAsync(CancellationToken cancellationToken = default)
    {
        const string url = "https://store-site-backend-static.ak.epicgames.com/freeGamesPromotions" +
                           "?locale=en-US&country=US&allowCountries=US";

        _logger.LogInformation("Fetching Epic free games promotions...");

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        string json = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Epic free games promotions request failed: {response.StatusCode}");
        }

        var freeGamesResponse = JsonSerializer.Deserialize<EpicFreeGamesResponse>(json);
        List<EpicFreeGamesElement> elements = freeGamesResponse?.Data?.Catalog?.SearchStore?.Elements
            ?? throw new InvalidOperationException("Epic answered the free games request without a list");

        if (elements.Count == 0)
        {
            _logger.LogInformation("No free games found in Epic promotions response");
            return new List<OwnedGame>();
        }

        // Filter to only currently active free promotions (not upcoming ones)
        var activeElements = elements.Where(element =>
            element.Promotions?.PromotionalOffers != null
            && element.Promotions.PromotionalOffers.Count > 0
            && element.Promotions.PromotionalOffers.Any(offer =>
                offer.PromotionalOffers != null && offer.PromotionalOffers.Count > 0))
            .ToList();

        var games = activeElements.Select(element => new OwnedGame
        {
            AppId = element.Id ?? string.Empty,
            Name = element.Title ?? string.Empty,
            ImageUrl = GetBestImageUrl(element.KeyImages)
        }).Where(game => !string.IsNullOrEmpty(game.AppId)).ToList();

        _logger.LogInformation("Found {Count} currently free Epic games", games.Count);
        return games;
    }

}
