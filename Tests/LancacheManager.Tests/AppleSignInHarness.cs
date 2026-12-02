using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using SetCookieHeaderValue = Microsoft.Net.Http.Headers.SetCookieHeaderValue;

namespace LancacheManager.Tests;

internal static class AppleSignInHarness
{
    public const string SessionCookieName = "LancacheManager.Session";
    public const string AppleIssuer = "https://appleid.apple.com";
    public const string AppleClientId = "com.example.web";
    public const string AppleTokenEndpoint = "https://appleid.apple.com/auth/token";
    public const string OwnerSubject = "owner";
    public static readonly Uri Site = new("https://lancache.example.test");

    public static void StageApple(AccessService access, ECDsa applePrivateKey)
        => access.Apply(
            new AccessSetupRequest
            {
                Mode = AccountMode.Oidc,
                ApiKey = "checked-by-controller",
                Login = new LoginSetupRequest
                {
                    Kind = LoginKind.Apple,
                    ClientId = AppleClientId,
                    ClientSecret = string.Empty,
                    TeamId = "TEAM123456",
                    KeyId = "KEY1234567",
                    PrivateKey = applePrivateKey.ExportPkcs8PrivateKeyPem()
                }
            },
            null);

    /// <summary>
    /// Starts the sign-in and opens its challenge, as the sign-in button does, and returns the state
    /// Apple will post back. The nonce of the authorize request goes to the fake token endpoint.
    /// </summary>
    public static async Task<string> ChallengeAsync(
        HttpClient client, BrowserCookies browser, AppleTokenAnswer apple, LoginStartRequest request)
    {
        using var start = browser.Request(HttpMethod.Post, new Uri(Site, "/api/auth/login/start"), crossSite: false);
        start.Content = JsonContent.Create(request);
        using var started = await browser.SendAsync(client, start);
        Assert.True(
            started.StatusCode == HttpStatusCode.OK,
            $"the Apple sign-in did not start: {(int)started.StatusCode} {await started.Content.ReadAsStringAsync()}");
        var startUrl = Assert.IsType<OidcStartResponse>(await started.Content.ReadFromJsonAsync<OidcStartResponse>()).Url;

        using var challenge = browser.Request(HttpMethod.Get, new Uri(Site, startUrl), crossSite: false);
        using var challenged = await browser.SendAsync(client, challenge);
        Assert.Equal(HttpStatusCode.Redirect, challenged.StatusCode);
        var authorize = Assert.IsType<Uri>(challenged.Headers.Location);
        Assert.Equal("appleid.apple.com", authorize.Host);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(authorize.Query);
        apple.Nonce = query["nonce"].ToString();
        var state = query["state"].ToString();
        Assert.False(string.IsNullOrEmpty(apple.Nonce));
        Assert.False(string.IsNullOrEmpty(state));
        return state;
    }

    /// <summary>
    /// Apple's cross-site form post, then every redirect the app answers with that stays on this site
    /// and inside /api. Returns the first location outside /api, and what the last answer said.
    /// </summary>
    public static async Task<(string? Landing, string Failure)> AppleSendsThePersonBackAsync(
        HttpClient client, BrowserCookies browser, string callbackPath, string state)
    {
        using var callback = browser.Request(HttpMethod.Post, new Uri(Site, callbackPath), crossSite: true);
        callback.Headers.TryAddWithoutValidation("Origin", AppleIssuer);
        callback.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = "apple-authorization-code",
            ["state"] = state
        });
        var answer = await browser.SendAsync(client, callback);
        try
        {
            for (var hop = 0; hop < 5; hop++)
            {
                var next = answer.Headers.Location is { } location
                    && (int)answer.StatusCode is >= 300 and < 400
                        ? new Uri(Site, location)
                        : null;
                if (next is null || next.Host != Site.Host || !next.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
                {
                    return (next?.PathAndQuery,
                        $"{(int)answer.StatusCode} to {next?.PathAndQuery ?? "nowhere"} {await answer.Content.ReadAsStringAsync()}");
                }

                answer.Dispose();
                using var follow = browser.Request(HttpMethod.Get, next, crossSite: false);
                answer = await browser.SendAsync(client, follow);
            }
            return (null, $"more than five redirects inside /api, the last {(int)answer.StatusCode}");
        }
        finally
        {
            answer.Dispose();
        }
    }

    /// <summary>
    /// The cookies one browser holds for this site, with the SameSite rule the browser applies to each
    /// and the expiry it drops each at, read on the browser's clock. A cookie set with no SameSite
    /// attribute is treated as Lax, as browsers do.
    /// </summary>
    internal sealed class BrowserCookies(TimeProvider clock)
    {
        private readonly Dictionary<string, (string Value, SameSiteMode SameSite, DateTimeOffset? Expires)> _cookies =
            new(StringComparer.Ordinal);

        public void Set(string name, string value, SameSiteMode sameSite) => _cookies[name] = (value, sameSite, null);

        public string? Value(string name) => _cookies.TryGetValue(name, out var cookie) ? cookie.Value : null;

        // A request from another site sends only the SameSite=None cookies. A request from this site, or a
        // top-level GET a redirect from this site starts, sends the others as well.
        public HttpRequestMessage Request(HttpMethod method, Uri url, bool crossSite)
        {
            var now = clock.GetUtcNow();
            foreach (var expired in _cookies.Where(cookie => cookie.Value.Expires <= now).Select(cookie => cookie.Key).ToList())
                _cookies.Remove(expired);
            var request = new HttpRequestMessage(method, url);
            var sent = _cookies
                .Where(cookie => !crossSite || cookie.Value.SameSite == SameSiteMode.None)
                .Select(cookie => $"{cookie.Key}={cookie.Value.Value}")
                .ToArray();
            if (sent.Length > 0)
                request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", sent));
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", crossSite ? "cross-site" : "same-origin");
            return request;
        }

        public async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request)
        {
            var response = await client.SendAsync(request);
            if (response.Headers.TryGetValues("Set-Cookie", out var headers)
                && SetCookieHeaderValue.TryParseList(headers.ToList(), out var cookies))
            {
                var now = clock.GetUtcNow();
                foreach (var cookie in cookies)
                {
                    var name = cookie.Name.ToString();
                    DateTimeOffset? expires = cookie.MaxAge is { } maxAge ? now + maxAge : cookie.Expires;
                    if (expires <= now)
                    {
                        _cookies.Remove(name);
                        continue;
                    }

                    _cookies[name] = (
                        cookie.Value.ToString(),
                        cookie.SameSite switch
                        {
                            Microsoft.Net.Http.Headers.SameSiteMode.None => SameSiteMode.None,
                            Microsoft.Net.Http.Headers.SameSiteMode.Strict => SameSiteMode.Strict,
                            _ => SameSiteMode.Lax
                        },
                        expires);
                }
            }
            return response;
        }
    }

    /// <summary>
    /// Apple's side: its configuration and signing key, and its token endpoint, which trades the
    /// authorization code for an ID token that names the owner and carries the nonce of the sign-in it
    /// answers. The token is valid from a minute before the real time to half an hour after it, so it
    /// is current on any clock this test moves.
    /// </summary>
    internal sealed class AppleTokenAnswer(SecurityKey signingKey) : HttpMessageHandler
    {
        public string? Nonce { get; set; }

        public void Configure(IServiceCollection services, string scheme)
        {
            var configuration = new OpenIdConnectConfiguration
            {
                Issuer = AppleIssuer,
                AuthorizationEndpoint = "https://appleid.apple.com/auth/authorize",
                TokenEndpoint = AppleTokenEndpoint,
                JwksUri = "https://appleid.apple.com/auth/keys"
            };
            configuration.SigningKeys.Add(signingKey);
            services.PostConfigure<OpenIdConnectOptions>(scheme, options =>
            {
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                options.Backchannel = new HttpClient(this);
            });
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.ToString() != AppleTokenEndpoint)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            const string accessToken = "apple-access-token";
            var hash = SHA256.HashData(Encoding.ASCII.GetBytes(accessToken));
            var now = DateTime.UtcNow;
            var idToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = AppleIssuer,
                Audience = AppleClientId,
                IssuedAt = now,
                NotBefore = now.AddMinutes(-1),
                Expires = now.AddMinutes(30),
                Claims = new Dictionary<string, object>
                {
                    ["sub"] = OwnerSubject,
                    ["nonce"] = Nonce is null ? string.Empty : Nonce,
                    ["at_hash"] = Base64UrlEncoder.Encode(hash[..(hash.Length / 2)])
                },
                SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256)
            });
            var body = $"{{\"access_token\":\"{accessToken}\",\"token_type\":\"Bearer\",\"expires_in\":3600,\"id_token\":\"{idToken}\"}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
