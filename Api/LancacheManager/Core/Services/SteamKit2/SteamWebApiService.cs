using System.Net;
using System.Text.Json;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Core.Services.SteamKit2;

/// <summary>
/// Service for accessing Steam Web API with automatic V2/V1 fallback
/// - V2: No API key required (api.steampowered.com/v2/)
/// - V1: Requires API key (api.steampowered.com/v1/)
/// </summary>
public class SteamWebApiService
{
    private readonly ILogger<SteamWebApiService> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SteamAuthStorageService _steamAuthRepository;

    // Cache API version status
    private DateTime _lastStatusCheck = DateTime.MinValue;
    private SteamApiVersion _cachedVersion = SteamApiVersion.Unknown;
    private readonly TimeSpan _statusCheckInterval = TimeSpan.FromMinutes(15);
    private readonly SemaphoreSlim _statusCheckLock = new(1, 1);

    public enum SteamApiVersion
    {
        Unknown,
        V2Active,      // V2 is working, no API key needed
        V1WithKey,     // V2 failed, using V1 with API key
        V1NoKey,       // V2 failed, V1 needs API key but none configured
        BothFailed     // Both V2 and V1 failed
    }

    public class ApiStatus
    {
        public SteamApiVersion Version { get; set; }
        public bool IsV2Available { get; set; }
        public bool IsV1Available { get; set; }
        public bool HasApiKey { get; set; }
        public bool IsFullyOperational { get; set; }
        public string? Message { get; set; }
        public DateTime LastChecked { get; set; }

        /// <summary>
        /// Reason a fresh check was not operational. A cached answer can be not operational with a null reason.
        /// </summary>
        public RunWarning? FailureReason { get; set; }
    }

    public SteamWebApiService(
        ILogger<SteamWebApiService> logger,
        IHttpClientFactory httpClientFactory,
        SteamAuthStorageService steamAuthRepository)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _steamAuthRepository = steamAuthRepository;
    }

    /// <summary>
    /// Get current Steam Web API status with V2/V1 fallback information
    /// </summary>
    public async Task<ApiStatus> GetApiStatusAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        // Return cached status if recent enough and not forcing refresh
        if (!forceRefresh && DateTime.UtcNow - _lastStatusCheck < _statusCheckInterval && _cachedVersion != SteamApiVersion.Unknown)
        {
            return BuildCachedStatus();
        }

        // Acquire lock to prevent concurrent status checks
        await _statusCheckLock.WaitAsync(cancellationToken);
        try
        {
            // Double-check after acquiring lock
            if (!forceRefresh && DateTime.UtcNow - _lastStatusCheck < _statusCheckInterval && _cachedVersion != SteamApiVersion.Unknown)
            {
                return BuildCachedStatus();
            }

            // Check if we have an API key configured
            string? apiKey = ReadApiKey();
            bool hasApiKey = !string.IsNullOrWhiteSpace(apiKey);

            // Test V2 first (no API key needed)
            (bool isV2Available, RunWarning? v2FailureReason) = await TestV2ApiAsync(cancellationToken);

            if (isV2Available)
            {
                _cachedVersion = SteamApiVersion.V2Active;
                _lastStatusCheck = DateTime.UtcNow;
                _logger.LogInformation("Steam Web API V2 is available - no API key required");

                return new ApiStatus
                {
                    Version = SteamApiVersion.V2Active,
                    IsV2Available = true,
                    IsV1Available = false, // Not tested since V2 works
                    HasApiKey = hasApiKey,
                    IsFullyOperational = true,
                    Message = "Steam Web API V2 is active (no API key required)",
                    LastChecked = _lastStatusCheck
                };
            }

            _logger.LogWarning("Steam Web API V2 is unavailable - checking V1 fallback");

            // V2 failed, check V1 with API key
            if (hasApiKey)
            {
                bool isV1Available;
                RunWarning? v1FailureReason = null;
                try
                {
                    isV1Available = await TestV1ApiAsync(apiKey!, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (ServiceUnavailableException ex)
                {
                    _logger.LogWarning(ex, "Steam Web API V1 test failed while checking API status");
                    isV1Available = false;
                    v1FailureReason = ScheduledServiceBase.RefusalReason(ex);
                }

                if (isV1Available)
                {
                    _cachedVersion = SteamApiVersion.V1WithKey;
                    _lastStatusCheck = DateTime.UtcNow;
                    _logger.LogInformation("Steam Web API V1 is available with configured API key");

                    return new ApiStatus
                    {
                        Version = SteamApiVersion.V1WithKey,
                        IsV2Available = false,
                        IsV1Available = true,
                        HasApiKey = true,
                        IsFullyOperational = true,
                        Message = "Steam Web API V2 unavailable - using V1 with API key",
                        LastChecked = _lastStatusCheck
                    };
                }

                // Both V2 and V1 failed
                _cachedVersion = SteamApiVersion.BothFailed;
                _lastStatusCheck = DateTime.UtcNow;
                _logger.LogError("Both Steam Web API V2 and V1 are unavailable");

                return new ApiStatus
                {
                    Version = SteamApiVersion.BothFailed,
                    IsV2Available = false,
                    IsV1Available = false,
                    HasApiKey = true,
                    IsFullyOperational = false,
                    Message = "Both Steam Web API V2 and V1 are unavailable",
                    LastChecked = _lastStatusCheck,
                    FailureReason = v1FailureReason ?? RunWarning.FromKey("errors.steam.apiKeyInvalid")
                };
            }

            // V2 failed and no API key configured for V1
            _cachedVersion = SteamApiVersion.V1NoKey;
            _lastStatusCheck = DateTime.UtcNow;
            _logger.LogWarning("Steam Web API V2 unavailable and no V1 API key configured");

            return new ApiStatus
            {
                Version = SteamApiVersion.V1NoKey,
                IsV2Available = false,
                IsV1Available = false, // Can't test without key
                HasApiKey = false,
                IsFullyOperational = false,
                Message = "Steam Web API V2 unavailable - V1 requires API key (not configured)",
                LastChecked = _lastStatusCheck,
                FailureReason = v2FailureReason
            };
        }
        finally
        {
            _statusCheckLock.Release();
        }
    }

    /// <summary>
    /// Shared helper that creates an HttpClient, sets the timeout, and performs a GET request.
    /// Callers are responsible for disposing the returned HttpResponseMessage.
    /// </summary>
    private async Task<HttpResponseMessage> FetchAsync(string url, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using HttpClient client = _httpClientFactory.CreateClient();
        client.Timeout = timeout;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        return await client.SendToHostAsync(request, cancellationToken);
    }

    /// <summary>
    /// Test Steam Web API V2 availability (no API key required)
    /// Tests the ISteamApps/GetAppList/v2 endpoint which should work without authentication
    /// </summary>
    /// <returns>
    /// Available true when V2 answered 200 with an <c>applist</c> object. When false,
    /// <c>FailureReason</c> carries <c>errors.http.hostUnreachable</c> if the request never
    /// got an answer, or <c>management.depotMapping.modes.fullWebApiRequiredHelp</c> otherwise.
    /// </returns>
    private async Task<(bool Available, RunWarning? FailureReason)> TestV2ApiAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // V2 endpoint for getting app list (no key required)
            string url = "https://api.steampowered.com/ISteamApps/GetAppList/v2/";

            using HttpResponseMessage response = await FetchAsync(url, TimeSpan.FromSeconds(10), cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                string content = await response.Content.ReadAsStringAsync(cancellationToken);
                // Verify it's actually valid JSON with expected structure
                using JsonDocument doc = JsonDocument.Parse(content);
                // V2 uses "applist" structure
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("applist", out _))
                {
                    return (true, null);
                }
            }

            return (false, RunWarning.FromKey("management.depotMapping.modes.fullWebApiRequiredHelp"));
        }
        // A canceled caller is not an unavailable API: answering false here would cache that answer.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ServiceUnavailableException ex)
        {
            _logger.LogDebug(ex, "Steam Web API V2 test could not reach host");
            return (false, ScheduledServiceBase.RefusalReason(ex));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Steam Web API V2 test failed");
            return (false, RunWarning.FromKey("management.depotMapping.modes.fullWebApiRequiredHelp"));
        }
    }

    /// <summary>
    /// Test Steam Web API V1 availability with provided API key
    /// Uses IStoreService/GetAppList/v1 which validates the API key
    /// </summary>
    /// <returns>
    /// True when Steam answered 200 with a <c>response</c> object, and false only when Steam
    /// refused the key with 401 or 403. Network failures, timeouts, 5xx/429, and unexpected
    /// responses throw <see cref="ServiceUnavailableException"/> with a keyed reason.
    /// </returns>
    private async Task<bool> TestV1ApiAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        // V1 endpoint that validates API key
        string url = $"https://api.steampowered.com/IStoreService/GetAppList/v1/?key={apiKey}&max_results=1";

        using HttpResponseMessage response = await FetchAsync(url, TimeSpan.FromSeconds(10), cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            string content = await response.Content.ReadAsStringAsync(cancellationToken);
            try
            {
                using JsonDocument doc = JsonDocument.Parse(content);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("response", out _))
                {
                    _logger.LogInformation("Steam Web API V1 key validated successfully");
                    return true;
                }
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Steam Web API V1 test returned unreadable JSON");
                throw CreateV1Failure("errors.steam.connectionFailed", "The Steam connection failed.", ex);
            }

            _logger.LogWarning("Steam Web API V1 test returned an unexpected response body");
            throw CreateV1Failure("errors.steam.connectionFailed", "The Steam connection failed.");
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogWarning("Steam Web API V1 refused the key with status code: {StatusCode}", response.StatusCode);
            return false;
        }

        if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            _logger.LogWarning("Steam Web API V1 test failed with status code: {StatusCode}", response.StatusCode);
            throw CreateV1Failure("errors.steam.serversBusy", "Steam's servers are busy right now.");
        }

        _logger.LogWarning("Steam Web API V1 test failed with unexpected status code: {StatusCode}", response.StatusCode);
        throw CreateV1Failure("errors.steam.connectionFailed", "The Steam connection failed.");
    }

    private static ServiceUnavailableException CreateV1Failure(string stageKey, string message, Exception? innerException = null) =>
        new(message, innerException) { StageKey = stageKey };

    /// <summary>
    /// Save or update the Steam Web API key
    /// </summary>
    public long IntegrationReleaseVersion => _steamAuthRepository.IntegrationReleaseVersion;

    public void SaveApiKey(string apiKey, long? expectedReleaseVersion = null, Guid? accountId = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("API key cannot be empty", nameof(apiKey));
        }

        _steamAuthRepository.SetSteamApiKey(apiKey.Trim(), accountId, expectedReleaseVersion);

        // Invalidate cache to force re-check with new key
        _cachedVersion = SteamApiVersion.Unknown;
        _lastStatusCheck = DateTime.MinValue;

        _logger.LogInformation("Steam Web API key saved successfully");
    }

    /// <summary>
    /// Remove the configured Steam Web API key
    /// </summary>
    public void RemoveApiKey(Guid? accountId = null)
    {
        _steamAuthRepository.SetSteamApiKey(null, accountId);

        // Invalidate cache
        _cachedVersion = SteamApiVersion.Unknown;
        _lastStatusCheck = DateTime.MinValue;

        _logger.LogInformation("Steam Web API key removed");
    }

    /// <summary>
    /// Test if a provided API key is valid without saving it
    /// </summary>
    public async Task<bool> TestApiKeyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return false;
        }

        return await TestV1ApiAsync(apiKey.Trim(), cancellationToken);
    }

    /// <summary>
    /// Get app list from Steam Web API with automatic V2/V1 fallback
    /// </summary>
    /// <returns>
    /// Null when neither version could give us a list, whether because the API refused or because
    /// the call failed. Never an empty list standing in for a failure: callers must not read null
    /// as "Steam has no apps".
    /// </returns>
    public async Task<List<SteamApp>?> GetAppListAsync(CancellationToken cancellationToken)
    {
        var status = await GetApiStatusAsync(cancellationToken: cancellationToken);

        if (!status.IsFullyOperational)
        {
            _logger.LogWarning("Cannot get app list - Steam Web API is not operational: {Message}", status.Message);
            return null;
        }

        try
        {
            if (status.Version == SteamApiVersion.V2Active)
            {
                var v2Apps = await FetchV2AppListAsync(cancellationToken);
                if (v2Apps != null && v2Apps.Count > 0)
                {
                    return v2Apps;
                }

                _logger.LogWarning("Steam Web API V2 reported as available but returned no app data - attempting V1 fallback if possible");

                // Force status refresh so future calls re-test availability
                InvalidateCachedStatus();

                if (!status.HasApiKey)
                {
                    _logger.LogWarning("V2 app list fetch failed and no API key is configured for V1 fallback");
                    return null;
                }

                await GetApiStatusAsync(forceRefresh: true, cancellationToken);

                var fallbackApps = await FetchV1AppListAsync(cancellationToken);
                if (fallbackApps == null || fallbackApps.Count == 0)
                {
                    _logger.LogError("Steam Web API V1 fallback failed to return any apps");
                }

                return fallbackApps;
            }
            else if (status.Version == SteamApiVersion.V1WithKey)
            {
                // V1 requires pagination - fetch all pages
                return await FetchV1AppListAsync(cancellationToken);
            }
            else
            {
                _logger.LogError("Invalid API status for getting app list: {Version}", status.Version);
                return null;
            }
        }
        // A canceled caller is not a failed listing: answering null here would end its run as a failure.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting app list from Steam Web API");
            return null;
        }
    }

    /// <summary>
    /// Get all apps from V1 API with pagination (V1 limits to 50k per request)
    /// </summary>
    private async Task<List<SteamApp>?> FetchV1AppListAsync(CancellationToken cancellationToken)
    {
        var authData = _steamAuthRepository.GetAuthData();
        var apiKey = authData.SteamApiKey;

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _logger.LogError("Cannot fetch V1 app list - API key is missing");
            return null;
        }

        var allApps = new List<SteamApp>();
        long lastAppId = 0;
        int pageCount = 0;
        bool listEnded = false;
        const int maxPages = 20; // Safety limit (50k per page = 1M max apps)

        _logger.LogInformation("Fetching app list from Steam Web API V1 (with pagination)...");

        while (pageCount < maxPages)
        {
            pageCount++;
            // Steam lists only games unless each other kind is asked for.
            string url = $"https://api.steampowered.com/IStoreService/GetAppList/v1/?key={apiKey}&include_games=true&include_dlc=true&include_software=true&include_videos=true&include_hardware=true&max_results=50000&last_appid={lastAppId}";

            using var response = await FetchAsync(url, TimeSpan.FromSeconds(30), cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("Failed to get V1 app list page {Page}: HTTP {StatusCode}", pageCount, response.StatusCode);
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var (apps, hasMore, nextLastAppId) = ParseV1AppListPage(content);

            if (apps == null)
            {
                _logger.LogError("Failed to read V1 app list page {Page}", pageCount);
                return null;
            }

            allApps.AddRange(apps);
            _logger.LogInformation("Fetched page {Page}: {Count} apps (total: {Total})", pageCount, apps.Count, allApps.Count);

            if (!hasMore)
            {
                // Steam said this was the last page
                listEnded = true;
                break;
            }

            // Steam said more apps follow, but this page gives no way to ask for them: stopping here
            // would hand back part of the list as the whole of it.
            if (apps.Count == 0 || nextLastAppId == lastAppId)
            {
                _logger.LogError("V1 app list page {Page} said more apps follow but did not move past app {LastAppId}", pageCount, lastAppId);
                return null;
            }

            lastAppId = nextLastAppId;
        }

        if (!listEnded)
        {
            _logger.LogError("V1 app list still had more pages after {Pages} pages", maxPages);
            return null;
        }

        _logger.LogInformation("V1 pagination complete: {Total} apps fetched across {Pages} pages", allApps.Count, pageCount);
        return allApps;
    }

    /// <summary>Fetches the full app list from the V2 endpoint.</summary>
    /// <returns>Null when the V2 fetch failed or answered with a status we cannot use.</returns>
    private async Task<List<SteamApp>?> FetchV2AppListAsync(CancellationToken cancellationToken)
    {
        try
        {
            var url = "https://api.steampowered.com/ISteamApps/GetAppList/v2/";
            using var response = await FetchAsync(url, TimeSpan.FromSeconds(30), cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to get app list from V2: HTTP {StatusCode}", response.StatusCode);
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            return ParseV2AppList(content);
        }
        // A canceled caller is not an unavailable V2: answering null here would start the V1 fallback.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Steam Web API V2 app list fetch failed");
            return null;
        }
    }

    private void InvalidateCachedStatus()
    {
        _cachedVersion = SteamApiVersion.Unknown;
        _lastStatusCheck = DateTime.MinValue;
    }

    /// <summary>Reads the app entries out of a V2 app-list response body.</summary>
    /// <returns>Null when the response was not the shape V2 is supposed to send.</returns>
    private List<SteamApp>? ParseV2AppList(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            // V2 (ISteamApps/GetAppList/v2) uses "applist" → "apps"
            if (!doc.RootElement.TryGetProperty("applist", out var applist) ||
                !applist.TryGetProperty("apps", out var apps))
            {
                return null;
            }

            var appList = new List<SteamApp>();
            foreach (var app in apps.EnumerateArray())
            {
                if (app.TryGetProperty("appid", out var appIdElement) &&
                    app.TryGetProperty("name", out var nameElement))
                {
                    var appId = appIdElement.GetInt64();
                    var name = nameElement.GetString() ?? $"App {appId}";

                    appList.Add(new SteamApp
                    {
                        AppId = appId,
                        Name = name
                    });
                }
            }

            return appList;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to parse V2 app list response");
            return null;
        }
    }

    /// <summary>
    /// Parse a single page of V1 API response and extract pagination info
    /// </summary>
    /// <returns>
    /// Tuple of (apps, hasMore, lastAppId). A null <c>apps</c> means the page could not be read,
    /// not that the page was empty, and stops the paging rather than ending it cleanly.
    /// </returns>
    private (List<SteamApp>? apps, bool hasMore, long lastAppId) ParseV1AppListPage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            // V1 (IStoreService/GetAppList/v1) uses "response" → "apps"
            if (!doc.RootElement.TryGetProperty("response", out var response))
            {
                return (null, false, 0);
            }

            // Check if there are more results
            bool hasMore = false;
            long lastAppId = 0;

            if (response.TryGetProperty("have_more_results", out var haveMoreElement))
            {
                hasMore = haveMoreElement.GetBoolean();
            }

            if (response.TryGetProperty("last_appid", out var lastAppIdElement))
            {
                lastAppId = lastAppIdElement.GetInt64();
            }

            // Parse the apps array
            if (!response.TryGetProperty("apps", out var apps))
            {
                return (new List<SteamApp>(), hasMore, lastAppId);
            }

            var appList = new List<SteamApp>();
            foreach (var app in apps.EnumerateArray())
            {
                if (app.TryGetProperty("appid", out var appIdElement) &&
                    app.TryGetProperty("name", out var nameElement))
                {
                    var appId = appIdElement.GetInt64();
                    var name = nameElement.GetString() ?? $"App {appId}";

                    appList.Add(new SteamApp
                    {
                        AppId = appId,
                        Name = name
                    });
                }
            }

            return (appList, hasMore, lastAppId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to parse V1 app list page");
            return (null, false, 0);
        }
    }

    /// <summary>
    /// The saved key for the status, or none while the login file is damaged, so the page can still offer to save a new one.
    /// </summary>
    private string? ReadApiKey()
    {
        try
        {
            return _steamAuthRepository.GetAuthData().SteamApiKey;
        }
        catch (ServiceUnavailableException ex) when (ex.InnerException is JsonException)
        {
            // The login store has already logged the reason.
            return null;
        }
    }

    private ApiStatus BuildCachedStatus()
    {
        bool hasApiKey = !string.IsNullOrWhiteSpace(ReadApiKey());

        return _cachedVersion switch
        {
            SteamApiVersion.V2Active => new ApiStatus
            {
                Version = SteamApiVersion.V2Active,
                IsV2Available = true,
                IsV1Available = false,
                HasApiKey = hasApiKey,
                IsFullyOperational = true,
                Message = "Steam Web API V2 is active (no API key required)",
                LastChecked = _lastStatusCheck
            },
            SteamApiVersion.V1WithKey => new ApiStatus
            {
                Version = SteamApiVersion.V1WithKey,
                IsV2Available = false,
                IsV1Available = true,
                HasApiKey = true,
                IsFullyOperational = true,
                Message = "Steam Web API V2 unavailable - using V1 with API key",
                LastChecked = _lastStatusCheck
            },
            SteamApiVersion.V1NoKey => new ApiStatus
            {
                Version = SteamApiVersion.V1NoKey,
                IsV2Available = false,
                IsV1Available = false,
                HasApiKey = hasApiKey,
                IsFullyOperational = false,
                Message = "Steam Web API V2 unavailable - V1 requires API key (not configured)",
                LastChecked = _lastStatusCheck
            },
            SteamApiVersion.BothFailed => new ApiStatus
            {
                Version = SteamApiVersion.BothFailed,
                IsV2Available = false,
                IsV1Available = false,
                HasApiKey = hasApiKey,
                IsFullyOperational = false,
                Message = "Both Steam Web API V2 and V1 are unavailable",
                LastChecked = _lastStatusCheck
            },
            _ => new ApiStatus
            {
                Version = SteamApiVersion.Unknown,
                IsV2Available = false,
                IsV1Available = false,
                HasApiKey = hasApiKey,
                IsFullyOperational = false,
                Message = "Steam Web API status unknown - check pending",
                LastChecked = _lastStatusCheck
            }
        };
    }

    /// <summary>
    /// Get cached Web API availability status synchronously (doesn't trigger a new check)
    /// Returns true if either V2 is active or V1 is configured with an API key
    /// </summary>
    public bool IsAvailableCached()
    {
        // Web API is available if V2 works or V1 is configured with a key
        return _cachedVersion == SteamApiVersion.V2Active || _cachedVersion == SteamApiVersion.V1WithKey;
    }

    public class SteamApp
    {
        public long AppId { get; set; }
        public string Name { get; set; } = string.Empty;
    }
}
