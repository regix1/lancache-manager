// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Globalization;
using LancacheManager.Infrastructure.Data;

namespace LancacheManager.Models;

/// <summary>
/// Stable, canonical identifier for a cache-state conflict target ("what does this operation touch?").
/// Used by <c>IOperationConflictChecker</c> to compare a new request against currently-active operations.
///
/// Canonicalization rules (applied at both register-time and lookup-time):
/// <list type="bullet">
///   <item><description><c>Kind="steam"</c>, <c>Key=appId.ToString(InvariantCulture)</c></description></item>
///   <item><description><c>Kind="epic"</c>,  <c>Key=epicAppId</c> (case-sensitive - Epic slugs are lowercase)</description></item>
///   <item><description><c>Kind="named"</c>, <c>Key="{service.ToLowerInvariant()}:{gameKey}"</c> (Blizzard/Riot/Xbox games: the service plus the game's typed key)</description></item>
///   <item><description><c>Kind="service"</c>, <c>Key=serviceName.ToLowerInvariant()</c></description></item>
///   <item><description><c>Kind="bulk"</c>,  <c>Key=""</c> (sentinel - bulk never <see cref="Matches"/> any entity)</description></item>
/// </list>
/// </summary>
public readonly record struct ConflictScope(string Kind, string Key, bool FullScan = false)
{
    public static ConflictScope SteamGame(long appId) => new("steam", appId.ToString(CultureInfo.InvariantCulture));
    public static ConflictScope EpicGame(string epicAppId) => new("epic", epicAppId);
    public static ConflictScope NamedGame(string service, string gameKey) => new("named", $"{service.ToLowerInvariant()}:{gameKey}");
    public static ConflictScope Service(string serviceName, bool fullScan = false) => new("service", serviceName.ToLowerInvariant(), fullScan);
    public static ConflictScope Bulk() => new("bulk", string.Empty);

    /// <summary>
    /// The scope of an eviction removal's selection: a named selection with a game key is that game's
    /// <see cref="NamedGame"/> scope, so it meets a removal or count of the same game and the removal
    /// of its service; any other selection is its scope and key when both are set, otherwise bulk.
    /// </summary>
    public static ConflictScope EvictionSelection(EvictionRemovalMetadata selection) =>
        selection is { Scope: "named", Key: { } service, GameKey: { } gameKey }
            ? NamedGame(service, gameKey)
            : string.IsNullOrEmpty(selection.Scope) || string.IsNullOrEmpty(selection.Key) ? Bulk() : new(selection.Scope, selection.Key);

    /// <summary>
    /// True if the two scopes refer to the SAME entity (same kind + same key, case-sensitive).
    /// </summary>
    public bool Matches(ConflictScope other) =>
        Kind == other.Kind && string.Equals(Key, other.Key, StringComparison.Ordinal);

    /// <summary>
    /// True if <c>this</c> is a service-level scope that covers <paramref name="other"/>
    /// (a steam/epic/named game belonging to that service). The caller must pass the game's service name
    /// (derivable from <see cref="Kind"/>: "steam" → "steam", "epic" → "epicgames", "named" → the
    /// blizzard/riot service the game belongs to).
    /// </summary>
    public bool Covers(ConflictScope other, string? otherGameService) =>
        Kind == "service" && otherGameService != null &&
        string.Equals(
            BannerSource.CacheServiceFamily(Key),
            BannerSource.CacheServiceFamily(otherGameService),
            StringComparison.Ordinal);

    /// <summary>
    /// Canonical "<c>kind:key</c>" string that names the scope in conflict verdicts and their log
    /// lines. Prefixing with kind prevents ambiguity between e.g. <c>ServiceRemoval svc="steam"</c>
    /// and <c>GameRemoval steam:?</c>.
    /// </summary>
    public string ToTrackerKey() => $"{Kind}:{Key}";
}
