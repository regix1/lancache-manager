using System.Collections.Concurrent;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Models;

namespace LancacheManager.Core.Services;

/// <summary>
/// Serialized, in-memory implementation of <see cref="IActivityRegistry"/>. Every mutation and every
/// read runs under a single <see cref="SemaphoreSlim"/>, and the snapshot is taken and sent inside that
/// gate — so a concurrent report from another domain thread can never deliver an older snapshot last
/// and leave a finished entity stuck "active" (the exact reorder hazard the Schedules dot fixed).
/// Snapshots carry a process-monotonic <c>Revision</c> so the client can also drop a stale one.
/// </summary>
public class ActivityRegistry : IActivityRegistry
{
    private readonly ISignalRNotificationService _notifications;
    private readonly ILogger<ActivityRegistry> _logger;

    // Active entries keyed by (domain, key, aspect) - a value tuple with structural equality, so no
    // composite string key is needed. Guarded by _gate; never read/written outside it.
    private readonly Dictionary<(string Domain, string Key, string Aspect), ActivityItem> _active = new();
    private readonly HashSet<(string Domain, string Key, string Aspect)> _mainAdminOnly = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Counts the reports and replaces of each (domain, aspect). Written under _gate; read without it by pollers.
    private readonly ConcurrentDictionary<(string Domain, string Aspect), long> _scopeVersions = new();
    private long _revision;
    private Func<DownloadSpeedSnapshot>? _readDownloads;
    private string _downloadStreamId = string.Empty;
    private long _downloadRevision;

    public ActivityRegistry(ISignalRNotificationService notifications, ILogger<ActivityRegistry> logger)
    {
        _notifications = notifications;
        _logger = logger;
    }

    public void BindDownloads(Func<DownloadSpeedSnapshot> read)
    {
        var existing = Interlocked.CompareExchange(ref _readDownloads, read, null);
        if (existing is not null && existing != read)
        {
            throw new InvalidOperationException("The current download reader is already bound.");
        }
    }

    public async Task ReportAsync(string domain, string key, string aspect, bool isActive, int activeCount = 1, bool mainAdminOnly = false)
    {
        var downloads = CaptureDownloads();
        await _gate.WaitAsync();
        try
        {
            // Counted even when nothing changes: an absent report for an entry not yet listed still outdates a
            // poller's set read before it.
            _scopeVersions.AddOrUpdate((domain, aspect), 1, (_, version) => version + 1);
            var changed = ApplyDownloadsLocked(downloads);
            if (ApplyLocked(domain, key, aspect, isActive, activeCount, mainAdminOnly: mainAdminOnly))
            {
                changed = true;
            }

            if (changed)
            {
                await BroadcastLockedAsync();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ReplaceAsync(string domain, string aspect, IReadOnlyDictionary<string, int> activeKeys, IReadOnlySet<string>? mainAdminOnlyKeys = null, long? ifUnchangedSince = null)
    {
        var downloads = CaptureDownloads();
        await _gate.WaitAsync();
        try
        {
            if (ifUnchangedSince is { } version && _scopeVersions.GetValueOrDefault((domain, aspect)) != version)
            {
                return;
            }

            _scopeVersions.AddOrUpdate((domain, aspect), 1, (_, current) => current + 1);
            var changed = ApplyDownloadsLocked(downloads);

            // Drop any key currently active in this (domain, aspect) that is no longer present.
            var stale = _active.Keys
                .Where(k => k.Domain == domain && k.Aspect == aspect && !activeKeys.ContainsKey(k.Key))
                .ToList();
            foreach (var id in stale)
            {
                _active.Remove(id);
                _mainAdminOnly.Remove(id);
                changed = true;
            }

            foreach (var (key, count) in activeKeys)
            {
                var isMainAdminOnly = mainAdminOnlyKeys?.Contains(key) == true;
                if (ApplyLocked(domain, key, aspect, count > 0, count <= 0 ? 1 : count, mainAdminOnly: isMainAdminOnly))
                {
                    changed = true;
                }
            }

            if (changed)
            {
                await BroadcastLockedAsync();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public long GetScopeVersion(string domain, string aspect) => _scopeVersions.GetValueOrDefault((domain, aspect));

    public async Task ReplaceDownloadsAsync(DownloadSpeedSnapshot snapshot)
    {
        await _gate.WaitAsync();
        try
        {
            if (ApplyDownloadsLocked(snapshot))
            {
                await BroadcastLockedAsync();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ActivitySnapshot> GetSnapshotAsync(bool includeMainAdminOnly = true)
    {
        var downloads = CaptureDownloads();
        await _gate.WaitAsync();
        try
        {
            if (ApplyDownloadsLocked(downloads))
            {
                _revision++;
            }

            return SnapshotLocked(includeMainAdminOnly);
        }
        finally
        {
            _gate.Release();
        }
    }

    private DownloadSpeedSnapshot? CaptureDownloads() => Volatile.Read(ref _readDownloads)?.Invoke();

    private bool ApplyDownloadsLocked(DownloadSpeedSnapshot? snapshot)
    {
        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.StreamId))
        {
            return false;
        }

        if (string.Equals(snapshot.StreamId, _downloadStreamId, StringComparison.Ordinal) &&
            snapshot.Revision <= _downloadRevision)
        {
            return false;
        }

        var next = new Dictionary<string, DateTime?>(StringComparer.Ordinal);
        foreach (var game in snapshot.GameSpeeds)
        {
            if (!string.IsNullOrWhiteSpace(game.Key))
            {
                next[game.Key] = game.ActiveUntilUtc;
            }
        }

        foreach (var client in snapshot.ClientSpeeds)
        {
            if (!string.IsNullOrWhiteSpace(client.ClientIp))
            {
                next[client.ClientIp] = client.ActiveUntilUtc;
            }
        }

        var changed = !string.Equals(snapshot.StreamId, _downloadStreamId, StringComparison.Ordinal);
        var stale = _active.Keys
            .Where(k =>
                k.Domain == ActivityDomains.Download &&
                (k.Aspect != ActivityAspects.Downloading || !next.ContainsKey(k.Key)))
            .ToList();
        foreach (var id in stale)
        {
            _active.Remove(id);
            changed = true;
        }

        foreach (var (key, activeUntilUtc) in next)
        {
            if (ApplyLocked(
                    ActivityDomains.Download,
                    key,
                    ActivityAspects.Downloading,
                    true,
                    1,
                    activeUntilUtc))
            {
                changed = true;
            }
        }

        _downloadStreamId = snapshot.StreamId;
        _downloadRevision = snapshot.Revision;
        return changed;
    }

    /// <summary>Applies one entry. Returns true when the stored state actually changed.</summary>
    private bool ApplyLocked(
        string domain,
        string key,
        string aspect,
        bool isActive,
        int activeCount,
        DateTime? activeUntilUtc = null,
        bool mainAdminOnly = false)
    {
        var id = (domain, key, aspect);
        if (isActive && activeCount > 0)
        {
            var visibilityChanged = mainAdminOnly
                ? _mainAdminOnly.Add(id)
                : _mainAdminOnly.Remove(id);
            if (_active.TryGetValue(id, out var existing) &&
                existing.ActiveCount == activeCount &&
                existing.ActiveUntilUtc == activeUntilUtc &&
                !visibilityChanged)
            {
                return false;
            }

            _active[id] = new ActivityItem
            {
                Domain = domain,
                Key = key,
                Aspect = aspect,
                IsActive = true,
                ActiveCount = activeCount,
                ActiveUntilUtc = activeUntilUtc,
            };
            return true;
        }

        _mainAdminOnly.Remove(id);
        return _active.Remove(id);
    }

    private ActivitySnapshot SnapshotLocked(bool includeMainAdminOnly = true)
    {
        var activities = _active
            .Where(kvp => includeMainAdminOnly || !_mainAdminOnly.Contains(kvp.Key))
            .Select(kvp => kvp.Value)
            .OrderBy(v => v.Domain, StringComparer.Ordinal)
            .ThenBy(v => v.Key, StringComparer.Ordinal)
            .ThenBy(v => v.Aspect, StringComparer.Ordinal)
            .ToList();

        return new ActivitySnapshot
        {
            Revision = _revision,
            DownloadStreamId = _downloadStreamId,
            DownloadRevision = _downloadRevision,
            Activities = activities,
        };
    }

    internal static ActivitySnapshot ToGuestVisibleSnapshot(ActivitySnapshot snapshot)
    {
        return new ActivitySnapshot
        {
            Revision = snapshot.Revision,
            DownloadStreamId = snapshot.DownloadStreamId,
            DownloadRevision = snapshot.DownloadRevision,
            Activities = snapshot.Activities
                .Where(a => a.Domain == ActivityDomains.Download)
                .ToList(),
        };
    }

    private async Task BroadcastLockedAsync()
    {
        _revision++;
        var snapshot = SnapshotLocked(includeMainAdminOnly: true);
        try
        {
            await _notifications.NotifyGroupAsync(
                DownloadHub.MainAdminGroup, SignalREvents.ActivityUpdated, snapshot);
        }
        catch (Exception ex)
        {
            // Non-fatal: a failed presence broadcast must never break the domain work that reported it.
            _logger.LogWarning(ex, "Failed to broadcast {Event} snapshot to main admins", SignalREvents.ActivityUpdated);
        }

        try
        {
            var otherAdminSnapshot = SnapshotLocked(includeMainAdminOnly: false);
            await _notifications.NotifyGroupAsync(
                DownloadHub.OtherAdminGroup, SignalREvents.ActivityUpdated, otherAdminSnapshot);
        }
        catch (Exception ex)
        {
            // Non-fatal: a failed presence broadcast must never break the domain work that reported it.
            _logger.LogWarning(ex, "Failed to broadcast {Event} snapshot to admins", SignalREvents.ActivityUpdated);
        }

        try
        {
            var guestSnapshot = ToGuestVisibleSnapshot(snapshot);
            await _notifications.NotifyGuestAsync(SignalREvents.ActivityUpdated, guestSnapshot);
        }
        catch (Exception ex)
        {
            // Non-fatal: a failed presence broadcast must never break the domain work that reported it.
            _logger.LogWarning(ex, "Failed to broadcast {Event} snapshot to guests", SignalREvents.ActivityUpdated);
        }
    }
}
