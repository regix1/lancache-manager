using System.Net.Http.Headers;
using System.Text.Json;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Models;
using LancacheManager.Middleware;

namespace LancacheManager.Core.Services.Xbox;

/// <summary>
/// Typed <see cref="HttpClient"/> that performs the full manager-side, daemon-free Xbox MSA device-code
/// login + catalog harvest, ported faithfully from the prefill daemon's
/// <c>XboxPrefill/Handlers/XboxAccountManager.cs</c> + <c>XboxApi.cs</c> + <c>ManifestHandler.cs</c>
/// (all PROVEN live against a real account). It is the Xbox analog of <c>EpicApiDirectClient</c>:
///
///   device-code init (oauth20_connect.srf) -> poll (oauth20_token.srf, pending/slow_down) ->
///   refresh-token grant -> XBL user/authenticate -> XBL device/authenticate (SIGNED, ECDSA POP) ->
///   XSTS authorize for titlehub (user token, unsigned) AND update/packagespc (user+device, signed) ->
///   XBL3.0 header -> titlehub owned-titles -> per title: DisplayCatalog ContentId(s) ->
///   packagespc GetBasePackage (signed) -> /filestreamingservice/files/&lt;GUID&gt; CDN fragments.
///
/// The harvested <see cref="CdnInfo"/> list (ProductId -&gt; title + per-file fragments) is fed UNCHANGED
/// into the existing <c>XboxMappingService.MergeDaemonCatalogAsync</c> + <c>ResolveDownloadsAsync</c>.
/// Endpoints/scopes/client id live in <see cref="XboxAuthConstants"/> (not hardcoded deep here).
///
/// RUNTIME caveat: the live token dance + fragment mint cannot be verified without a real Microsoft
/// account; the byte-sensitive signer is locked by golden unit tests and this port mirrors the
/// proven-live daemon source.
/// </summary>
public class XboxAuthClient
{
    private static readonly string[] _excludedExtensions = { ".phf", ".xsp" };

    private static readonly JsonSerializerOptions _readOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<XboxAuthClient> _logger;

    public XboxAuthClient(HttpClient httpClient, ILogger<XboxAuthClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!_httpClient.DefaultRequestHeaders.Contains("User-Agent"))
        {
            _httpClient.DefaultRequestHeaders.Add("User-Agent", XboxAuthConstants.DefaultUserAgent);
        }
    }

    #region MSA device-code flow

    /// <summary>Requests a device code from MSA (<c>oauth20_connect.srf</c>).</summary>
    internal async Task<XboxDeviceCodeResponse> RequestDeviceCodeAsync(CancellationToken cancellationToken = default)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = XboxAuthConstants.ClientId,
            ["scope"] = XboxAuthConstants.AuthScope,
            ["response_type"] = "device_code"
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, XboxAuthConstants.DeviceCodeUrl)
        {
            Content = new FormUrlEncodedContent(form)
        };
        using HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        var deviceCode = JsonSerializer.Deserialize<XboxDeviceCodeResponse>(json, _readOptions);
        if (deviceCode?.DeviceCode == null)
        {
            throw new InvalidOperationException("Failed to obtain a device code from Microsoft.");
        }
        return deviceCode;
    }

    /// <summary>
    /// Polls the MSA token endpoint until the user approves the device code. Handles
    /// <c>authorization_pending</c> (keep polling) and <c>slow_down</c> (increase interval). An unreachable
    /// host or a 5xx answer also increases the interval and polls on; any other error is fatal. Times out at
    /// the device code's <c>expires_in</c> deadline.
    /// </summary>
    internal async Task<XboxMsaTokenResponse> PollForTokenAsync(
        XboxDeviceCodeResponse deviceCode,
        DateTime expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(deviceCode.DeviceCode))
        {
            throw new InvalidOperationException("Device code is missing; cannot poll for a token.");
        }

        var interval = TimeSpan.FromSeconds(Math.Max(deviceCode.Interval, 1));
        var deadline = new DateTimeOffset(expiresAtUtc);

        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(interval, cancellationToken);
            if (DateTimeOffset.UtcNow >= deadline) break;

            var form = new Dictionary<string, string>
            {
                ["client_id"] = XboxAuthConstants.ClientId,
                ["grant_type"] = XboxAuthConstants.DeviceCodeGrantType,
                ["device_code"] = deviceCode.DeviceCode
            };

            XboxMsaTokenResponse token;
            try
            {
                token = await PostTokenFormAsync(form, cancellationToken);
            }
            catch (Exception ex) when (ex is ServiceUnavailableException
                or HttpRequestException { StatusCode: >= System.Net.HttpStatusCode.InternalServerError })
            {
                interval = interval.Add(TimeSpan.FromSeconds(5));
                // No further poll fits before the code expires, so this failure ends the sign-in and names the host.
                if (DateTimeOffset.UtcNow + interval >= deadline) throw;
                _logger.LogWarning(ex, "Xbox sign-in poll got no answer; polling again");
                continue;
            }

            if (token.AccessToken != null)
            {
                // A device-code access token by itself only keeps Xbox connected for this process.
                // Never report a successful login unless it can be restored after restart.
                if (string.IsNullOrWhiteSpace(token.RefreshToken))
                {
                    throw new InvalidOperationException(
                        "Xbox sign-in did not return a refresh token; persistent login is unavailable.");
                }

                return token;
            }

            // authorization_pending / slow_down => keep polling. Anything else is fatal.
            if (token.Error == "slow_down")
            {
                interval = interval.Add(TimeSpan.FromSeconds(5));
            }
            else if (token.Error != null && token.Error != "authorization_pending")
            {
                var detail = string.IsNullOrWhiteSpace(token.ErrorDescription) ? token.Error : $"{token.Error}: {token.ErrorDescription}";
                throw new InvalidOperationException($"Xbox device-code login failed: {detail}");
            }
        }

        throw new TimeoutException("Xbox device-code login timed out. Please try again.");
    }

    /// <summary>
    /// Exchanges a saved MSA refresh token for a fresh access token (and a rotated refresh token).
    /// Throws when the refresh token is expired/invalid so the caller can clear credentials.
    /// </summary>
    internal async Task<XboxMsaTokenResponse> RefreshAccessTokenAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        // The legacy login.live.com refresh grant REQUIRES the scope parameter (the same MBI_SSL scope the
        // refresh token was issued under). Omitting it makes the endpoint return invalid_scope, which the
        // startup auto-reconnect then mistakes for an expired token and clears the saved login, so the user
        // is silently logged out on every restart. See the msndevs MSA protocol docs (oauth20_token.srf).
        var form = new Dictionary<string, string>
        {
            ["client_id"] = XboxAuthConstants.ClientId,
            ["scope"] = XboxAuthConstants.AuthScope,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken
        };

        XboxMsaTokenResponse token = await PostTokenFormAsync(form, cancellationToken);
        if (token.AccessToken == null)
        {
            var detail = token.Error == null
                ? "no access token"
                : string.IsNullOrWhiteSpace(token.ErrorDescription) ? token.Error : $"{token.Error}: {token.ErrorDescription}";
            throw new InvalidOperationException($"Xbox token refresh failed: {detail}");
        }
        return token;
    }

    private async Task<XboxMsaTokenResponse> PostTokenFormAsync(Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, XboxAuthConstants.TokenUrl)
        {
            Content = new FormUrlEncodedContent(form)
        };
        using HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        // Before the body is read: a 5xx answer can be empty or an HTML page, which is no token response.
        if ((int)response.StatusCode >= 500) response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        var token = JsonSerializer.Deserialize<XboxMsaTokenResponse>(json, _readOptions);
        if (form["grant_type"] == "refresh_token"
            && response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized
            && token?.Error == "invalid_grant")
            throw new ValidationException("The Xbox refresh token was rejected")
            {
                StageKey = "errors.integration.reauthenticationRequired"
            };
        return token ?? throw new InvalidOperationException("Microsoft returned an empty token response.");
    }

    #endregion

    #region Catalog harvest (XBL/XSTS chain -> titlehub -> packagespc fragments)

    /// <summary>
    /// Runs the full XBL/XSTS token chain with the MSA access token + device signer and reads the account's
    /// xuid and gamertag. Every account refusal (an XErr) is thrown here, before any title is read.
    /// </summary>
    internal async Task<XboxAccountTokens> AuthenticateAccountAsync(string msaAccessToken, XblRequestSigner signer, CancellationToken cancellationToken = default)
    {
        string userToken = await AuthenticateUserAsync(msaAccessToken, cancellationToken);
        string deviceToken = await AuthenticateDeviceAsync(signer, cancellationToken);

        // Titlehub audience: user token only (unsigned). Update/package audience: device-bearing + signed.
        XboxXstsTokenResponse titleHubXsts = await AuthorizeXstsAsync(userToken, deviceToken: null, XboxAuthConstants.TitleHubRelyingParty, signed: false, signer, cancellationToken);
        XboxXstsTokenResponse updateXsts = await AuthorizeXstsAsync(userToken, deviceToken, XboxAuthConstants.UpdateRelyingParty, signed: true, signer, cancellationToken);

        var titleClaims = titleHubXsts.DisplayClaims?.Xui?.FirstOrDefault();
        var updateClaims = updateXsts.DisplayClaims?.Xui?.FirstOrDefault();

        var xuid = titleClaims?.Xid;
        if (string.IsNullOrEmpty(xuid))
        {
            throw new InvalidOperationException("No Xbox user id (xuid) returned from XSTS authorization.");
        }

        var titleHubHeader = BuildXblAuthorizationHeader(titleClaims?.Uhs, titleHubXsts.Token);
        var updateHeader = BuildXblAuthorizationHeader(updateClaims?.Uhs, updateXsts.Token);

        // Best-effort gamertag for the UI; never blocks the harvest.
        string? displayName = await TryGetGamertagAsync(xuid, titleHubHeader, cancellationToken);
        return new XboxAccountTokens(xuid, displayName, titleHubHeader, updateHeader);
    }

    /// <summary>
    /// Enumerates the account's owned titles via titlehub and resolves each title to its per-file CDN
    /// fragments via DisplayCatalog + the signed GetBasePackage call. Returns the <see cref="CdnInfo"/> list
    /// to feed into <c>MergeDaemonCatalogAsync</c> and how many titles could not be read; a title Microsoft
    /// lists no package for is not one of them. <paramref name="onProgress"/> gets (titles read, titles
    /// owned) after every title, skipped ones included.
    /// </summary>
    internal async Task<(List<CdnInfo> Titles, int Failed)> HarvestTitlesAsync(
        XboxAccountTokens account, XblRequestSigner signer, Func<int, int, Task> onProgress, CancellationToken cancellationToken = default)
    {
        List<XboxTitleHubTitle> titles = await GetOwnedTitlesAsync(account.Xuid, account.TitleHubHeader, cancellationToken);
        _logger.LogInformation("Xbox titlehub returned {Count} prefillable owned title(s)", titles.Count);

        var cdnInfos = new List<CdnInfo>();
        var processed = 0;
        int failed = 0;
        foreach (var title in titles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!string.IsNullOrEmpty(title.ProductId)
                    && await ResolveTitleAsync(title, title.ProductId, account.UpdateHeader, signer, cancellationToken) is { } resolved)
                {
                    cdnInfos.Add(resolved);
                }
            }
            // An HttpClient timeout is a canceled task with an inner TimeoutException: a slow request, not a cancel, so it fails this title only.
            catch (Exception ex) when (ex is not OperationCanceledException || ex.InnerException is TimeoutException)
            {
                failed++;
                _logger.LogWarning(ex, "Failed to resolve Xbox package for product {ProductId} ({Title})", title.ProductId, title.Name);
            }

            processed++;
            await onProgress(processed, titles.Count);
        }

        _logger.LogInformation("Xbox catalog harvest produced CDN fragments for {Count} title(s)", cdnInfos.Count);
        return (cdnInfos, failed);
    }

    private async Task<CdnInfo?> ResolveTitleAsync(
        XboxTitleHubTitle title, string productId, string updateHeader, XblRequestSigner signer, CancellationToken cancellationToken)
    {
        List<string> contentIds = await GetContentIdsAsync(productId, cancellationToken);
        if (contentIds.Count == 0)
        {
            return null;
        }

        var allFiles = new List<XboxPackageFile>();
        foreach (var contentId in contentIds)
        {
            XboxGetBasePackageResponse package = await GetBasePackageAsync(contentId, updateHeader, signer, cancellationToken);
            if (package.PackageFound && package.PackageFiles != null)
            {
                allFiles.AddRange(package.PackageFiles);
            }
        }

        var fragments = CollectFilePathFragments(allFiles, out var cdnHost);
        if (fragments.Count == 0)
        {
            return null;
        }

        var resolved = new CdnInfo
        {
            AppId = productId,
            Name = string.IsNullOrWhiteSpace(title.Name) ? productId : title.Name,
            CdnHost = cdnHost ?? "assets1.xboxlive.com",
            FilePathFragments = fragments
        };

        // Gentle pacing between titles, mirroring EpicApiDirectClient's catalog loop.
        await Task.Delay(100, cancellationToken);
        return resolved;
    }

    private async Task<string> AuthenticateUserAsync(string accessToken, CancellationToken cancellationToken)
    {
        var body = new XboxXblUserAuthRequest
        {
            Properties = new XboxXblUserAuthProperties { RpsTicket = accessToken }
        };
        var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(body);

        using var request = new HttpRequestMessage(HttpMethod.Post, XboxAuthConstants.UserAuthUrl);
        request.Headers.Add("x-xbl-contract-version", "1");
        request.Content = new ByteArrayContent(bodyBytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        await EnsureXblAuthSuccessAsync(response, cancellationToken);

        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<XboxXblAuthResponse>(json, _readOptions);
        if (result?.Token == null)
        {
            throw new InvalidOperationException("Failed to obtain the Xbox user token.");
        }
        return result.Token;
    }

    private async Task<string> AuthenticateDeviceAsync(XblRequestSigner signer, CancellationToken cancellationToken)
    {
        var body = new XboxXblDeviceAuthRequest
        {
            Properties = new XboxXblDeviceAuthProperties
            {
                Id = $"{{{Guid.NewGuid()}}}",
                ProofKey = signer.GetProofKey()
            }
        };
        var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(body);

        var uri = new Uri(XboxAuthConstants.DeviceAuthUrl);
        var signature = signer.Sign("POST", uri.PathAndQuery, string.Empty, bodyBytes);

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.Add("x-xbl-contract-version", "1");
        request.Headers.Add("Signature", signature);
        request.Content = new ByteArrayContent(bodyBytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        await EnsureXblAuthSuccessAsync(response, cancellationToken);

        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<XboxXblAuthResponse>(json, _readOptions);
        if (result?.Token == null)
        {
            throw new InvalidOperationException("Failed to obtain the Xbox device token.");
        }
        return result.Token;
    }

    private async Task<XboxXstsTokenResponse> AuthorizeXstsAsync(
        string userToken, string? deviceToken, string relyingParty, bool signed, XblRequestSigner signer, CancellationToken cancellationToken)
    {
        var body = new XboxXstsAuthRequest
        {
            RelyingParty = relyingParty,
            Properties = new XboxXstsAuthProperties
            {
                UserTokens = new[] { userToken },
                DeviceToken = deviceToken
            }
        };
        var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(body);

        var uri = new Uri(XboxAuthConstants.XstsAuthUrl);
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.Add("x-xbl-contract-version", "1");
        if (signed)
        {
            request.Headers.Add("Signature", signer.Sign("POST", uri.PathAndQuery, string.Empty, bodyBytes));
        }
        request.Content = new ByteArrayContent(bodyBytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        await EnsureXblAuthSuccessAsync(response, cancellationToken);

        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<XboxXstsTokenResponse>(json, _readOptions);
        if (result?.Token == null)
        {
            throw new InvalidOperationException($"Failed to obtain the XSTS token for {relyingParty}.");
        }
        return result;
    }

    private async Task<List<XboxTitleHubTitle>> GetOwnedTitlesAsync(string xuid, string titleHubHeader, CancellationToken cancellationToken)
    {
        var url = $"{XboxAuthConstants.TitleHubBaseUrl}/users/xuid({xuid})/titles/titlehistory/decoration/detail,image,productId,gamepass";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Authorization", titleHubHeader);
        request.Headers.Add("x-xbl-contract-version", "2");
        request.Headers.Add("Accept-Language", "en-US");

        using HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        var titleHub = JsonSerializer.Deserialize<XboxTitleHubResponse>(json, _readOptions);

        // Only MS-Store/Xbox titles (non-null pfn AND productId) are resolvable to a package; de-dup by ProductId.
        return (titleHub?.Titles ?? new List<XboxTitleHubTitle>())
            .Where(t => !string.IsNullOrEmpty(t.Pfn) && !string.IsNullOrEmpty(t.ProductId))
            .GroupBy(t => t.ProductId!, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<List<string>> GetContentIdsAsync(string productId, CancellationToken cancellationToken)
    {
        var url = $"{XboxAuthConstants.DisplayCatalogBaseUrl}/v7.0/products?bigIds={productId}&market=US&languages=en-US,neutral&fieldsTemplate=details";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        // DisplayCatalog is anonymous - no auth header.
        using HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        var catalog = JsonSerializer.Deserialize<XboxDisplayCatalogResponse>(json, _readOptions);

        var contentIds = new List<string>();
        foreach (var product in catalog?.Products ?? new List<XboxDisplayCatalogProduct>())
        {
            foreach (var skuAvailability in product.DisplaySkuAvailabilities ?? new List<XboxDisplaySkuAvailability>())
            {
                foreach (var package in skuAvailability.Sku?.Properties?.Packages ?? new List<XboxDisplayCatalogPackage>())
                {
                    if (!string.IsNullOrEmpty(package.ContentId) &&
                        !contentIds.Contains(package.ContentId, StringComparer.OrdinalIgnoreCase))
                    {
                        contentIds.Add(package.ContentId);
                    }
                }
            }
        }

        return contentIds;
    }

    private async Task<XboxGetBasePackageResponse> GetBasePackageAsync(
        string contentId, string updateHeader, XblRequestSigner signer, CancellationToken cancellationToken)
    {
        var uri = new Uri($"{XboxAuthConstants.PackageServiceBaseUrl}{contentId}");
        var signature = signer.Sign("GET", uri.PathAndQuery, updateHeader, Array.Empty<byte>());

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add("Authorization", updateHeader);
        request.Headers.Add("Signature", signature);
        request.Headers.Add("x-xbl-contract-version", "1");

        using HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        var package = JsonSerializer.Deserialize<XboxGetBasePackageResponse>(json, _readOptions);
        return package ?? new XboxGetBasePackageResponse { PackageFound = false };
    }

    private async Task<string?> TryGetGamertagAsync(string xuid, string titleHubHeader, CancellationToken cancellationToken)
    {
        try
        {
            var url = $"{XboxAuthConstants.ProfileBaseUrl}/users/xuid({xuid})/profile/settings?settings=Gamertag";

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Authorization", titleHubHeader);
            request.Headers.Add("x-xbl-contract-version", "2");
            request.Headers.Add("Accept-Language", "en-US");

            using HttpResponseMessage response = await _httpClient.SendToHostAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            string json = await response.Content.ReadAsStringAsync(cancellationToken);
            var profile = JsonSerializer.Deserialize<XboxProfileResponse>(json, _readOptions);
            var gamertag = profile?.ProfileUsers?
                .FirstOrDefault()?.Settings?
                .FirstOrDefault(s => string.Equals(s.Id, "Gamertag", StringComparison.OrdinalIgnoreCase))?.Value;

            return string.IsNullOrWhiteSpace(gamertag) ? null : gamertag;
        }
        // An HttpClient timeout is a canceled task with an inner TimeoutException: a slow request, not a cancel, so the lookup below returns no gamertag.
        catch (OperationCanceledException ex) when (ex.InnerException is not TimeoutException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to fetch Xbox gamertag for xuid {Xuid} (non-fatal)", xuid);
            return null;
        }
    }

    /// <summary>
    /// Replaces <c>EnsureSuccessStatusCode</c> on the account-facing XBL calls (user authenticate, device
    /// authenticate, XSTS authorize). Those endpoints put the reason the ACCOUNT was refused in an
    /// <c>XErr</c> code in the 401 body - which country restrictions, child accounts and profile-less
    /// Microsoft accounts all hit - so throwing without reading the body reduces every one of them to
    /// "401 Unauthorized".
    /// </summary>
    internal static async Task EnsureXblAuthSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken = default)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        long? xErr = null;
        try
        {
            string json = await response.Content.ReadAsStringAsync(cancellationToken);
            var error = JsonSerializer.Deserialize<XboxXblAuthErrorResponse>(json, _readOptions);
            if (error?.XErr > 0)
            {
                xErr = error.XErr;
            }
        }
        catch (JsonException)
        {
            // Not a JSON body; fall through to the plain HTTP message.
        }

        var (stageKey, context, message) = xErr switch
        {
            2148916227 => ("signalr.xbox.mapping.errors.accountBanned", null,
                "This account is banned from Xbox Live."),
            2148916233 => ("signalr.xbox.mapping.errors.noXboxProfile", (IReadOnlyDictionary<string, object>?)null,
                "This Microsoft account has no Xbox profile. Sign in once at xbox.com to create one, then try again."),
            2148916234 => ("signalr.xbox.mapping.errors.termsNotAccepted", null,
                "This account has not accepted the current Xbox terms. Sign in at xbox.com to accept them, then try again."),
            2148916235 => ("signalr.xbox.mapping.errors.regionUnavailable", null,
                "Xbox Live is not available in this account's country or region."),
            2148916236 or 2148916237 => ("signalr.xbox.mapping.errors.ageVerificationRequired", null,
                "This account needs age verification in its country before it can use Xbox Live."),
            2148916238 => ("signalr.xbox.mapping.errors.childAccount", null,
                "This is a child account. An adult must add it to a Microsoft family group before it can use Xbox Live."),
            not null => ("signalr.xbox.mapping.errors.refused",
                new Dictionary<string, object> { ["code"] = xErr.Value },
                $"Xbox refused the sign-in (XErr {xErr}, HTTP {(int)response.StatusCode})."),
            null => ("signalr.xbox.mapping.errors.httpFailure",
                new Dictionary<string, object> { ["status"] = (int)response.StatusCode },
                $"Xbox authentication failed with HTTP {(int)response.StatusCode}.")
        };
        throw new XboxLogonException(message, stageKey, context);
    }

    #endregion

    #region Pure helpers (unit-tested)

    /// <summary>Builds the <c>XBL3.0 x={uhs};{token}</c> authorization header.</summary>
    internal static string BuildXblAuthorizationHeader(string? uhs, string? token)
    {
        return $"XBL3.0 x={uhs};{token}";
    }

    /// <summary>
    /// Reduces a package's files to the stable per-file CDN path fragments the manager matches against
    /// (the query string is stripped, case-insensitively de-duplicated). Joins each file's
    /// <c>CdnRootPaths[0]</c> with its <c>RelativeUrl</c> exactly as the daemon does, takes the URL's
    /// path (query stripped), and outputs the first file's host as <paramref name="cdnHost"/>. Mirrors the
    /// daemon's <c>ManifestHandler.CollectFilePathFragments</c> (minus the slice expansion the manager does
    /// not need). Each fragment is a <c>/filestreamingservice/files/&lt;GUID&gt;</c> or assets1 package path
    /// that <c>XboxMappingService.IsValidFragment</c> validates downstream.
    /// </summary>
    internal static List<string> CollectFilePathFragments(IEnumerable<XboxPackageFile> files, out string? cdnHost)
    {
        cdnHost = null;
        var fragments = new List<string>();

        foreach (var file in files)
        {
            if (ShouldSkipPackageFile(file))
            {
                continue;
            }

            var cdnRoot = file.CdnRootPaths![0].TrimEnd('/');
            var fullUrl = $"{cdnRoot}/{file.RelativeUrl!.TrimStart('/')}";
            if (!Uri.TryCreate(fullUrl, UriKind.Absolute, out var uri))
            {
                continue;
            }

            cdnHost ??= uri.Host;

            var pathAndQuery = uri.PathAndQuery;
            var fragment = pathAndQuery.Contains('?')
                ? pathAndQuery[..pathAndQuery.IndexOf('?')]
                : pathAndQuery;
            fragments.Add(fragment);
        }

        return fragments.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool ShouldSkipPackageFile(XboxPackageFile file)
    {
        if (string.IsNullOrEmpty(file.FileName)
            || string.IsNullOrEmpty(file.RelativeUrl)
            || file.CdnRootPaths == null
            || file.CdnRootPaths.Length == 0
            || string.IsNullOrEmpty(file.CdnRootPaths[0]))
        {
            return true;
        }
        return _excludedExtensions.Any(ext => file.FileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
    }

    #endregion
}
