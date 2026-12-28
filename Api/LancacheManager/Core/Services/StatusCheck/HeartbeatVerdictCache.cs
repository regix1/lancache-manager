// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Collections.Concurrent;
using LancacheManager.Models;

namespace LancacheManager.Core.Services.StatusCheck;

/// <summary>
/// Per-IP heartbeat verdict cache backing the sweep's active verification (contract amendment
/// v1.4): every unique resolved IP is probed at most once per TTL window no matter how many
/// domains resolve to it, concurrent requests for the same IP share one in-flight probe, and
/// probe fan-out is bounded. Test-domain requests reuse fresh sweep verdicts for free. An answer
/// that is not reachable stands only for a few seconds, so a cache that is back is seen soon.
///
/// Probes run detached from caller cancellation (the probe function's own short HTTP timeout
/// bounds them) so one canceled caller can never poison the shared cached task; callers still
/// honor their own token via <see cref="Task.WaitAsync(CancellationToken)"/>.
/// </summary>
internal sealed class HeartbeatVerdictCache
{
    private static readonly TimeSpan _unreachableTtl = TimeSpan.FromSeconds(5);

    private readonly Func<string, Task<HeartbeatResult>> _probe;
    private readonly TimeSpan _ttl;
    private readonly SemaphoreSlim _concurrency;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    private sealed class CacheEntry
    {
        internal CacheEntry(Func<Task<HeartbeatResult>> probe, TimeProvider clock)
        {
            CreatedAtUtc = clock.GetUtcNow();
            Probe = new Lazy<Task<HeartbeatResult>>(async () =>
            {
                HeartbeatResult result = await probe();
                EndedAtUtc = clock.GetUtcNow();
                return result;
            });
        }

        public Lazy<Task<HeartbeatResult>> Probe { get; }
        public DateTimeOffset CreatedAtUtc { get; }

        /// <summary>Set before <see cref="Probe"/> completes, so it is known once the answer is.</summary>
        public DateTimeOffset EndedAtUtc { get; private set; }
    }

    internal HeartbeatVerdictCache(
        Func<string, Task<HeartbeatResult>> probe,
        TimeSpan ttl,
        int maxConcurrency,
        TimeProvider? clock = null)
    {
        _probe = probe;
        _ttl = ttl;
        _concurrency = new SemaphoreSlim(maxConcurrency);
        _clock = clock ?? TimeProvider.System;
    }

    internal async Task<HeartbeatResult> GetAsync(string ip, CancellationToken cancellationToken)
    {
        while (true)
        {
            CacheEntry entry = _entries.GetOrAdd(ip, key => new CacheEntry(() => ProbeBoundedAsync(key), _clock));

            if (_clock.GetUtcNow() - entry.CreatedAtUtc > LifetimeOf(entry))
            {
                // Expired: retire this entry and loop so exactly one caller seeds the replacement.
                _entries.TryRemove(new KeyValuePair<string, CacheEntry>(ip, entry));
                continue;
            }

            // entry.Probe.Value runs ProbeBoundedAsync without a caller token so one canceled caller cannot abort the shared cached probe.
            return await entry.Probe.Value.WaitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// How long an entry may stand after its creation: the full window for a reachable answer and
    /// for a probe still in flight, and <see cref="_unreachableTtl"/> after the end of a probe whose
    /// answer is not reachable.
    /// </summary>
    private TimeSpan LifetimeOf(CacheEntry entry)
    {
        Lazy<Task<HeartbeatResult>> probe = entry.Probe;
        if (!probe.IsValueCreated || !probe.Value.IsCompletedSuccessfully || probe.Value.Result.Reachable)
        {
            return _ttl;
        }

        return entry.EndedAtUtc - entry.CreatedAtUtc + _unreachableTtl;
    }

    private async Task<HeartbeatResult> ProbeBoundedAsync(string ip)
    {
        await _concurrency.WaitAsync();
        try
        {
            return await _probe(ip);
        }
        finally
        {
            _concurrency.Release();
        }
    }
}
