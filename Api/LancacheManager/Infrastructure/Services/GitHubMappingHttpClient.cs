// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Net;

namespace LancacheManager.Infrastructure.Services;

/// <summary>Proxy policy used for GitHub requests: the depot-map download, the Status Check domain list and its commit history, and update checks.</summary>
internal static class GitHubMappingHttpClient
{
    internal const string ClientName = "GitHubMappings";

    internal static SocketsHttpHandler CreateHandler(IConfiguration configuration)
    {
        var address = configuration["GitHubMappings:HttpsProxy"];
        if (string.IsNullOrWhiteSpace(address))
        {
            // The default handler honors HTTPS_PROXY, HTTP_PROXY and NO_PROXY, so an install that already
            // reaches GitHub through an ambient proxy keeps importing depot maps without setting this key.
            return new SocketsHttpHandler();
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var proxyUri)
            || (proxyUri.Scheme != Uri.UriSchemeHttp && proxyUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("GitHubMappings:HttpsProxy must be an absolute HTTP or HTTPS proxy URL.");
        }

        var proxy = new GitHubOnlyProxy(proxyUri);
        // WebProxy ignores the user info in its address, so user:pass@ becomes explicit proxy credentials.
        if (proxyUri.UserInfo.Length > 0)
        {
            var separator = proxyUri.UserInfo.IndexOf(':');
            var user = separator < 0 ? proxyUri.UserInfo : proxyUri.UserInfo[..separator];
            var password = separator < 0 ? string.Empty : proxyUri.UserInfo[(separator + 1)..];
            proxy.Credentials = new NetworkCredential(Uri.UnescapeDataString(user), Uri.UnescapeDataString(password));
        }

        return new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = proxy
        };
    }

    private sealed class GitHubOnlyProxy(Uri proxyUri) : IWebProxy
    {
        private readonly WebProxy _upstream = new(proxyUri);

        public ICredentials? Credentials
        {
            get => _upstream.Credentials;
            set => _upstream.Credentials = value;
        }

        // A suffix rule rather than a host list: GitHub has moved release assets between
        // githubusercontent.com subdomains before, and the next move must still use the proxy.
        public bool IsBypassed(Uri host)
        {
            var name = host.IdnHost.TrimEnd('.');
            return host.Scheme != Uri.UriSchemeHttps
                || host.Port != 443
                || !(name.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("codeload.github.com", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));
        }

        public Uri GetProxy(Uri destination) => IsBypassed(destination)
            ? destination
            : _upstream.GetProxy(destination) ?? destination;
    }
}
