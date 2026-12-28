// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using DnsClient;

namespace LancacheManager.Core.Services;

/// <summary>
/// One DNS server in the trusted reverse-lookup chain.
/// </summary>
internal sealed record HostnameResolver(LookupClient Client, string Address);

/// <summary>
/// A built resolver chain, when it expires, the client subnets it was built for, and the lifetime
/// window chosen when it was built. The subnets belong to it because the router addresses in the
/// chain are derived from them, so a chain is only reusable for a client whose subnet it already
/// covers. The lifetime window distinguishes a full chain from a short-lived chain built without
/// Docker resolvers even after a full chain enters its final minutes.
/// </summary>
internal sealed record CachedResolver(
    IReadOnlyList<HostnameResolver> Resolvers,
    DateTime ExpiresAtUtc,
    IReadOnlySet<string> SubnetPrefixes,
    TimeSpan Lifetime);

/// <summary>
/// What one reverse lookup established: the name the network published, if any, whether the
/// question was answered at all, and whether the cache entry should stand only for the short
/// window (for example when a resolver chain was built without Docker resolvers while Docker
/// lookup is enabled). "This machine has no reverse record" is an answered result; "the query
/// never got through" says nothing about the address and is forgotten quickly so the next refresh
/// asks again.
/// </summary>
internal readonly record struct HostnameLookupResult(string? Hostname, bool Answered, bool ShortLifetime = false);
