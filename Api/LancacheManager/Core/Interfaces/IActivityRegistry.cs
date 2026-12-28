// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;
using LancacheManager.Security;

namespace LancacheManager.Core.Interfaces;

/// <summary>
/// Single source of truth for "is this entity active/running right now" across every domain
/// (schedules, tracked operations, sessions, prefill, integrations, downloads). Domains report
/// transitions here; the registry serializes a full-snapshot <c>ActivityUpdated</c> SignalR broadcast
/// (mirroring <c>ServiceScheduleRegistry</c>'s SemaphoreSlim-serialized <c>SchedulesUpdated</c>)
/// so every green status dot reads one event. All members are safe to call concurrently from any thread.
/// </summary>
public interface IActivityRegistry
{
    /// <summary>
    /// Binds the authoritative current-download reader. The registry invokes it before taking its
    /// own lock so the two state owners cannot deadlock each other.
    /// </summary>
    void BindDownloads(Func<DownloadSpeedSnapshot> read);

    /// <summary>
    /// Marks the (<paramref name="domain"/>, <paramref name="key"/>, <paramref name="aspect"/>) entry
    /// active or inactive. Broadcasts a fresh snapshot only when the effective state actually changed,
    /// so a redundant report is a no-op.
    /// </summary>
    Task ReportAsync(string domain, string key, string aspect, bool isActive, int activeCount = 1, SessionAudience? audience = null);

    /// <summary>
    /// Replaces the entire active set for one (<paramref name="domain"/>, <paramref name="aspect"/>)
    /// with exactly <paramref name="activeKeys"/> (key -&gt; active count). Keys previously active in
    /// this domain/aspect but absent here become inactive. For pollers that recompute a full set each
    /// tick (e.g. active downloads). Broadcasts only on a membership/count change.
    /// With <paramref name="ifUnchangedSince"/>, the set is left as it is when any report or replace of this
    /// domain/aspect landed after that <see cref="GetScopeVersion"/> read, since the caller's set is older than it.
    /// </summary>
    Task ReplaceAsync(string domain, string aspect, IReadOnlyDictionary<string, int> activeKeys, IReadOnlyDictionary<string, SessionAudience>? audiences = null, long? ifUnchangedSince = null);

    /// <summary>
    /// How many reports and replaces of one (<paramref name="domain"/>, <paramref name="aspect"/>) have landed so
    /// far. A poller reads it before it reads its source and passes it to <see cref="ReplaceAsync"/>.
    /// </summary>
    long GetScopeVersion(string domain, string aspect);

    /// <summary>
    /// Replaces the download projection from the authoritative server snapshot.
    /// </summary>
    Task ReplaceDownloadsAsync(DownloadSpeedSnapshot snapshot);

    /// <summary>
    /// The current snapshot, used to seed a newly-connected client (SignalR cannot replay events the
    /// client missed before it connected).
    /// </summary>
    Task<ActivitySnapshot> GetSnapshotAsync(VisibleAccounts visible = default);
}
