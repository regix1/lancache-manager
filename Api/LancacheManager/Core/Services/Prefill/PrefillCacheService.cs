// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Collections.Concurrent;
using System.Data;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace LancacheManager.Core.Services;

/// <summary>
/// Service to manage the prefill cache - tracking which games/depots have been
/// successfully prefilled to prevent re-downloading unless there's an update.
/// </summary>
public class PrefillCacheService
{
    internal const string SteamCacheReceipt = "steam-depots-v1";
    // Transaction-scoped advisory key the PICS import and the prefill mapping writer take before they
    // touch SteamDepotMappings. The database reset (DatabaseService) and the orphan tag after a crawl
    // import (SteamKit2Service.Pics) write mapping rows without it. It sits outside the per-app cache
    // keys (0x4C434D0000000000 | appId) so it never collides with them.
    internal const long DepotOwnerLockKey = 0x4C434D4400000000;
    internal static long SteamAppLockKey(long appId) =>
        unchecked((long)0x4C434D0000000000UL | (uint)appId);
    private readonly IDbContextFactory<AppDbContext> _contextFactory;
    private readonly ILogger<PrefillCacheService> _logger;
    // Bounds the background mapping loops to one pooled connection while an import holds the advisory lock.
    private readonly SemaphoreSlim _depotMappingLoopGate = new(1, 1);
    // The records whose write failed, one per game. They live in memory only: after a restart such a game reads as
    // not cached until its next run.
    private readonly ConcurrentDictionary<(PrefillPlatform Platform, string AppId), UnwrittenRecord> _unwrittenRecords = new();
    // Held for one later write of a kept record, and by a clear from the drop of the kept records to the end of its
    // delete, so a later write never puts a game back into a list a clear emptied. A database reset holds it for the
    // drop before its delete and to end the reset afterward.
    private readonly SemaphoreSlim _laterWriteGate = new(1, 1);
    // Guarded by _laterWriteGate.
    private readonly List<UnwrittenRecord> _heldForReset = [];
    // The upgrade stamped evictions from before it with the database clock, which can run ahead of the app clock
    // that stamps a record, so an eviction proves a record gone only when it is later by more than this.
    private static readonly TimeSpan _evictionClockMargin = TimeSpan.FromMinutes(1);

    public PrefillCacheService(
        IDbContextFactory<AppDbContext> contextFactory,
        ILogger<PrefillCacheService> logger)
    {
        _contextFactory = contextFactory;
        _logger = logger;
    }

    /// <summary>
    /// Ensures a depot mapping exists in SteamDepotMappings for download resolution.
    /// This is called when prefill records a cached depot, capturing mappings that PICS may not provide.
    /// Returns true when it inserted the mapping or made it the depot's owner; throws when the write fails.
    /// </summary>
    internal async Task<bool> EnsureDepotMappingExistsAsync(
        AppDbContext context, long appId, long depotId, string? appName, CancellationToken cancellationToken = default)
    {
        var execution = context.Database.CreateExecutionStrategy();
        return await execution.ExecuteAsync(async _ =>
        {
            // A retried attempt must not save an entity a failed attempt left in the Added state.
            context.ChangeTracker.Clear();
            var relational = context.Database.IsRelational();
            // A restore inside a GitHub import runs in the import's transaction, so its rows commit with it.
            await using var transaction = relational && context.Database.CurrentTransaction == null
                ? await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;
            if (relational)
            {
                // The PICS import takes this key too before it reads or writes any mapping row, so a
                // prefill insert queues behind the import instead of deadlocking on its row locks.
                await context.Database.TakeAdvisoryLockAsync(
                    $"SELECT pg_advisory_xact_lock({DepotOwnerLockKey})", cancellationToken);
            }

            var depotMappings = await context.SteamDepotMappings
                .Where(m => m.DepotId == depotId)
                .ToListAsync(cancellationToken);
            var existingMapping = depotMappings.FirstOrDefault(m => m.AppId == appId);

            if (existingMapping != null)
            {
                var changed = false;
                var promoted = false;

                if (!string.IsNullOrEmpty(appName) && string.IsNullOrEmpty(existingMapping.AppName))
                {
                    existingMapping.AppName = appName;
                    existingMapping.DiscoveredAt = DateTime.UtcNow;
                    changed = true;
                }

                // A PICS owner describes the depot itself. A prefill mapping only records which
                // selected app downloaded it, so it must not become a second owner.
                if (existingMapping.IsOwner &&
                    existingMapping.Source == "Prefill" &&
                    depotMappings.Any(m => m.Id != existingMapping.Id && m.IsOwner))
                {
                    existingMapping.IsOwner = false;
                    changed = true;
                }

                // No import deletes an owner row, but a depot older versions left with no owner has only
                // this prefill row to name it, and without the promotion it stays "Unknown Game".
                if (!existingMapping.IsOwner &&
                    existingMapping.Source == "Prefill" &&
                    !depotMappings.Any(m => m.IsOwner))
                {
                    existingMapping.IsOwner = true;
                    changed = true;
                    promoted = true;
                }

                if (changed)
                {
                    await context.SaveChangesAsync(cancellationToken);
                    _logger.LogDebug("Updated depot mapping for {DepotId} -> {AppName}", depotId, appName);
                }
                if (transaction != null) await transaction.CommitAsync(cancellationToken);
                return promoted;
            }

            // Keep the existing PICS owner when the selected app downloaded a DLC or shared depot.
            var mapping = new SteamDepotMapping
            {
                DepotId = depotId,
                AppId = appId,
                AppName = appName,
                IsOwner = !depotMappings.Any(m => m.IsOwner),
                Source = "Prefill",
                DiscoveredAt = DateTime.UtcNow
            };

            context.SteamDepotMappings.Add(mapping);
            await context.SaveChangesAsync(cancellationToken);
            if (transaction != null) await transaction.CommitAsync(cancellationToken);
            _logger.LogInformation("Created depot mapping from prefill: depot {DepotId} -> app {AppId} ({AppName})",
                depotId, appId, appName);
            return true;
        }, cancellationToken);
    }

    /// <summary>
    /// Puts back the depot mappings prefill recorded after a Steam-crawl import, so the games prefill
    /// cached keep their names. A stopped crawl stops here too, so its force stop ends within seconds; each
    /// row is its own write, so the rows not reached yet keep their old names until the next import.
    /// </summary>
    public async Task RestoreDepotMappingsAsync(CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var failed = await RestoreDepotMappingsAsync(context, cancellationToken);
        if (failed > 0)
        {
            throw new InvalidOperationException($"{failed} prefill depot mappings could not be restored");
        }
    }

    /// <summary>
    /// Restores the prefill depot mappings on the given context and returns how many could not be
    /// restored. Inside the caller's transaction each failed row rolls back to its own savepoint, so
    /// the other rows still commit with that transaction.
    /// </summary>
    internal async Task<int> RestoreDepotMappingsAsync(AppDbContext context, CancellationToken cancellationToken)
    {
        var depots = await context.PrefillCachedDepots
            .AsNoTracking()
            .OrderByDescending(depot => depot.CachedAtUtc)
            .Select(depot => new { depot.AppId, depot.DepotId, depot.AppName })
            .ToListAsync(cancellationToken);
        var failed = 0;
        foreach (var depot in depots.DistinctBy(depot => (depot.AppId, depot.DepotId)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await EnsureDepotMappingExistsAsync(context, depot.AppId, depot.DepotId, depot.AppName, cancellationToken);
            }
            // A cancel while a row waits for the mapping key ends the restore instead of counting a failed row.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed to update depot mapping for depot {DepotId} app {AppId}", depot.DepotId, depot.AppId);
                failed++;
            }
            // A failed insert stays tracked and would be retried by every later save.
            context.ChangeTracker.Clear();
        }
        return failed;
    }

    public async Task<PrefillCacheSnapshot> GetCacheSnapshotAsync(
        IReadOnlyCollection<uint> appIds,
        CancellationToken cancellationToken = default)
    {
        var requested = appIds.Distinct().Order().ToArray();
        var requestedText = requested.Select(appId => appId.ToString()).ToArray();
        await using var retryContext = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var execution = retryContext.Database.CreateExecutionStrategy();
        return await execution.ExecuteAsync(async _ =>
        {
            await using AppDbContext context = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await context.Database.BeginTransactionAsync(
                IsolationLevel.RepeatableRead,
                cancellationToken);
            var receipts = await context.PrefillCachedApps
                .AsNoTracking()
                .Where(app => app.Platform == PrefillPlatform.Steam && requestedText.Contains(app.AppId))
                .Select(app => new { app.AppId, app.CacheRevision })
                .ToDictionaryAsync(
                    app => app.AppId,
                    app => app.CacheRevision,
                    StringComparer.Ordinal,
                    cancellationToken);
            var evictedDepots = EvictedCachedDepots(context);
            var depots = await context.PrefillCachedDepots
                .AsNoTracking()
                .Where(depot => !evictedDepots.Any(evicted => evicted.Id == depot.Id))
                .OrderBy(depot => depot.DepotId)
                .ThenBy(depot => depot.ManifestId)
                .Select(depot => new CachedDepotInput
                {
                    AppId = depot.AppId,
                    DepotId = depot.DepotId,
                    ManifestId = depot.ManifestId
                })
                .ToListAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return new PrefillCacheSnapshot
            {
                Depots = depots,
                Scope = requested.Select(appId =>
                {
                    var text = appId.ToString();
                    var authority = !receipts.TryGetValue(text, out var receipt)
                        ? CacheAuthority.Empty
                        : StringComparer.Ordinal.Equals(receipt, SteamCacheReceipt)
                            ? CacheAuthority.Snapshot
                            : CacheAuthority.Absent;
                    return new CacheAppScope { AppId = appId, Authority = authority };
                }).ToList()
            };
        }, cancellationToken);
    }

    /// <summary>
    /// A finished game whose record could not be written: what the write takes, the time of that write, and the cache
    /// generation the game's files belong to.
    /// </summary>
    internal sealed record UnwrittenRecord(
        PrefillPlatform Platform,
        string AppId,
        string? AppName,
        long TotalBytes,
        string? CachedBy,
        string? CacheRevision,
        IReadOnlyList<DepotManifestProgressInfo>? Depots,
        DateTime RunStartedAtUtc,
        DateTime CachedAtUtc,
        string? CacheGeneration);

    /// <summary>Keeps a record for <see cref="WriteKeptRecordsAsync"/>; of two for one game, that of the later run.</summary>
    internal void KeepUnwritten(UnwrittenRecord record)
        => _unwrittenRecords.AddOrUpdate((record.Platform, record.AppId), record,
            (_, kept) => kept.RunStartedAtUtc > record.RunStartedAtUtc ? kept : record);

    /// <summary>
    /// Gives each kept record of the platform to <paramref name="write"/> and drops it once that ends without an error.
    /// A record from before the last change of the cache generation is dropped without a write, because its files may
    /// be gone. Returns true when a write ended without an error, whether it changed a row or not: the first write may
    /// have stored the record and lost only its answer.
    /// </summary>
    internal async Task<bool> WriteKeptRecordsAsync(PrefillPlatform platform, Func<string?> getCacheGeneration,
        Func<UnwrittenRecord, Task> write, CancellationToken cancellationToken)
    {
        bool written = false;
        foreach ((PrefillPlatform Platform, string AppId) game in _unwrittenRecords.Keys.Where(game => game.Platform == platform))
        {
            await _laterWriteGate.WaitAsync(cancellationToken);
            try
            {
                // A clear that held the gate dropped the record.
                if (!_unwrittenRecords.TryGetValue(game, out UnwrittenRecord? record)) continue;
                if (record.CacheGeneration == getCacheGeneration())
                {
                    await write(record);
                    written = true;
                }
                // A record another run left during the write stays.
                _unwrittenRecords.TryRemove(KeyValuePair.Create(game, record));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed again to record cached app {AppId} for {Platform}", game.AppId, platform);
            }
            finally
            {
                _laterWriteGate.Release();
            }
        }
        return written;
    }

    /// <summary>
    /// Records one Steam app and its depots as cached now, or at <paramref name="firstTriedAtUtc"/> when an earlier
    /// write of the record failed. A run that started before the one that wrote the stored row replaces nothing: it
    /// adds only the depots no row holds.
    /// Returns true when the stored apps or manifests changed.
    /// </summary>
    public async Task<bool> RecordSteamCacheAsync(
        long appId,
        string? appName,
        long totalBytes,
        string? cachedBy,
        IReadOnlyList<DepotManifestProgressInfo>? depots,
        DateTime? runStartedAtUtc = null,
        DateTime? firstTriedAtUtc = null,
        CancellationToken cancellationToken = default)
    {
        if (appId is <= 0 or > uint.MaxValue || totalBytes < 0 || depots is not { Count: > 0 })
            return false;
        // The steam prefill daemon still sends "App {appId}" for an app it has no name for
        // (steam-prefill-daemon DownloadHandler.AttemptDownloadAsync), so that exact form is no name.
        if (appName == $"App {appId}") appName = null;

        var accepted = new List<DepotManifestProgressInfo>();
        foreach (var group in depots.GroupBy(depot => depot.DepotId).OrderBy(group => group.Key))
        {
            if (group.Key is <= 0 or > uint.MaxValue
                || group.Any(depot => depot.ManifestId == 0 || depot.TotalBytes < 0)
                || group.Select(depot => depot.ManifestId).Distinct().Skip(1).Any())
            {
                return false;
            }

            var first = group.First();
            accepted.Add(new DepotManifestProgressInfo
            {
                DepotId = first.DepotId,
                ManifestId = first.ManifestId,
                TotalBytes = group.Max(depot => depot.TotalBytes)
            });
        }

        var appIdText = appId.ToString();
        DateTime now = firstTriedAtUtc ?? DateTime.UtcNow;
        await using var retryContext = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var execution = retryContext.Database.CreateExecutionStrategy();
        bool changed = await execution.ExecuteAsync(async _ =>
        {
            await using AppDbContext context = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var relational = context.Database.IsRelational();
            await using var transaction = relational
                ? await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;
            if (relational)
            {
                long cacheLock = SteamAppLockKey(appId);
                await context.Database.TakeAdvisoryLockAsync(
                    $"SELECT pg_advisory_xact_lock({cacheLock})",
                    cancellationToken);
            }

            var existingApp = await context.PrefillCachedApps
                .SingleOrDefaultAsync(app => app.Platform == PrefillPlatform.Steam && app.AppId == appIdText,
                    cancellationToken);
            var depotIds = accepted.Select(depot => depot.DepotId).ToArray();
            var existingDepots = await context.PrefillCachedDepots
                .Where(depot => depotIds.Contains(depot.DepotId))
                .ToListAsync(cancellationToken);
            var cacheChanged = existingApp?.CacheRevision != SteamCacheReceipt
                || accepted.Any(depot => !existingDepots.Any(existing =>
                    existing.DepotId == depot.DepotId && existing.ManifestId == depot.ManifestId))
                || existingDepots.Any(existing => accepted.Any(depot =>
                    depot.DepotId == existing.DepotId && depot.ManifestId != existing.ManifestId));
            // All a run that started earlier than the stored row may add.
            List<DepotManifestProgressInfo> unknownDepots = accepted
                .Where(depot => !existingDepots.Any(existing => existing.DepotId == depot.DepotId)).ToList();

            if (!relational)
            {
                bool startedEarlier = runStartedAtUtc < existingApp?.RunStartedAtUtc;
                if (!startedEarlier)
                {
                    var app = existingApp ?? new PrefillCachedApp
                    {
                        Platform = PrefillPlatform.Steam,
                        AppId = appIdText
                    };
                    app.AppName = appName ?? app.AppName;
                    app.TotalBytes = totalBytes;
                    app.CachedAtUtc = now;
                    app.CachedBy = cachedBy ?? app.CachedBy;
                    app.CacheRevision = SteamCacheReceipt;
                    app.RunStartedAtUtc = runStartedAtUtc;
                    if (existingApp is null) context.PrefillCachedApps.Add(app);
                }
                foreach (var depot in startedEarlier ? unknownDepots : accepted)
                {
                    context.PrefillCachedDepots.RemoveRange(existingDepots.Where(existing =>
                        existing.DepotId == depot.DepotId && existing.ManifestId != depot.ManifestId));
                    var existing = existingDepots.SingleOrDefault(row =>
                        row.DepotId == depot.DepotId && row.ManifestId == depot.ManifestId);
                    if (existing is null)
                    {
                        context.PrefillCachedDepots.Add(new PrefillCachedDepot
                        {
                            AppId = appId,
                            DepotId = depot.DepotId,
                            ManifestId = depot.ManifestId,
                            AppName = appName,
                            TotalBytes = depot.TotalBytes,
                            CachedAtUtc = now,
                            CachedBy = cachedBy
                        });
                    }
                    else
                    {
                        existing.CachedAtUtc = now;
                        existing.CachedBy = cachedBy;
                    }
                }
                await context.SaveChangesAsync(cancellationToken);
                return startedEarlier ? unknownDepots.Count > 0 : cacheChanged;
            }

            int appRows = await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "PrefillCachedApps"
                    ("Platform", "AppId", "AppName", "CachedAtUtc", "CachedBy", "TotalBytes", "CacheRevision", "RunStartedAtUtc")
                VALUES ({PrefillPlatform.Steam.ToString()}, {appIdText}, {appName}, {now}, {cachedBy}, {totalBytes}, {SteamCacheReceipt}, {runStartedAtUtc}::timestamptz)
                ON CONFLICT ("Platform", "AppId") DO UPDATE SET
                    "AppName" = COALESCE(EXCLUDED."AppName", "PrefillCachedApps"."AppName"),
                    "CachedAtUtc" = EXCLUDED."CachedAtUtc",
                    "CachedBy" = COALESCE(EXCLUDED."CachedBy", "PrefillCachedApps"."CachedBy"),
                    "TotalBytes" = EXCLUDED."TotalBytes",
                    "CacheRevision" = EXCLUDED."CacheRevision",
                    "RunStartedAtUtc" = EXCLUDED."RunStartedAtUtc"
                WHERE EXCLUDED."RunStartedAtUtc" IS NULL OR "PrefillCachedApps"."RunStartedAtUtc" IS NULL
                    OR "PrefillCachedApps"."RunStartedAtUtc" <= EXCLUDED."RunStartedAtUtc"
                """, cancellationToken);
            // The update left the row of a run that started later as it is.
            bool replaced = appRows > 0;
            foreach (var depot in replaced ? accepted : unknownDepots)
            {
                var manifestId = (decimal)depot.ManifestId;
                if (replaced)
                {
                    await context.Database.ExecuteSqlInterpolatedAsync($"""
                        DELETE FROM "PrefillCachedDepots"
                        WHERE "DepotId" = {depot.DepotId} AND "ManifestId" <> {manifestId}
                        """, cancellationToken);
                }
                await context.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "PrefillCachedDepots"
                        ("AppId", "DepotId", "ManifestId", "AppName", "CachedAtUtc", "CachedBy", "TotalBytes")
                    VALUES ({appId}, {depot.DepotId}, {manifestId}, {appName}, {now}, {cachedBy}, {depot.TotalBytes})
                    ON CONFLICT ("DepotId", "ManifestId") DO UPDATE SET
                        "CachedAtUtc" = EXCLUDED."CachedAtUtc",
                        "CachedBy" = EXCLUDED."CachedBy"
                    """, cancellationToken);
            }
            await transaction!.CommitAsync(cancellationToken);
            return replaced ? cacheChanged : unknownDepots.Count > 0;
        }, cancellationToken);

        // The mapping write can wait for a whole depot import on the owner-row lock, and the caller
        // publishes run progress, so it must not hold the run up.
        _ = Task.Run(() => RecordDepotMappingsAsync(appId, appName, accepted), CancellationToken.None);
        return changed;
    }

    private async Task RecordDepotMappingsAsync(long appId, string? appName, IReadOnlyList<DepotManifestProgressInfo> accepted)
    {
        await _depotMappingLoopGate.WaitAsync();
        try
        {
            await using var mappingContext = await _contextFactory.CreateDbContextAsync(CancellationToken.None);
            foreach (var depot in accepted)
            {
                try
                {
                    await EnsureDepotMappingExistsAsync(mappingContext, appId, depot.DepotId, appName);
                }
                catch (LockBusyException ex)
                {
                    // Every later depot would wait on the same held key; the next import's restore
                    // writes these mappings back from the cached depots.
                    _logger.LogWarning(ex, "Depot mappings for app {AppId} skipped: another write holds the mapping table", appId);
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to update depot mapping for depot {DepotId} app {AppId}", depot.DepotId, appId);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update depot mappings for app {AppId}", appId);
        }
        finally
        {
            _depotMappingLoopGate.Release();
        }
    }

    /// <summary>
    /// Records one app as cached now, or at <paramref name="firstTriedAtUtc"/> when an earlier write of the record
    /// failed, creating or updating its row. The revision of the run that started later stays stored, whichever run
    /// ends or saves first.
    /// Returns true when the row is new or its cache revision changed; false when nothing changed
    /// or a run that started later already saved the row.
    /// </summary>
    public async Task<bool> RecordCachedAppAsync(
        PrefillPlatform platform, string appId, string? appName, long totalBytes, string? cachedBy,
        string? cacheRevision = null, DateTime? runStartedAtUtc = null, DateTime? firstTriedAtUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        await using var context = await _contextFactory.CreateDbContextAsync();
        var existing = await context.PrefillCachedApps
            .FirstOrDefaultAsync(a => a.Platform == platform && a.AppId == appId);
        // A blank revision names no revision, so the record stores none.
        var revision = string.IsNullOrWhiteSpace(cacheRevision) ? null : cacheRevision;
        var name = string.IsNullOrWhiteSpace(appName) ? null : appName;
        var by = string.IsNullOrWhiteSpace(cachedBy) ? null : cachedBy;
        DateTime cachedAtUtc = firstTriedAtUtc ?? DateTime.UtcNow;
        if (existing == null)
        {
            context.PrefillCachedApps.Add(new PrefillCachedApp
            {
                Platform = platform,
                AppId = appId,
                AppName = name,
                CachedBy = by,
                CachedAtUtc = cachedAtUtc,
                TotalBytes = totalBytes,
                CacheRevision = revision,
                RunStartedAtUtc = runStartedAtUtc
            });
            try
            {
                await context.SaveChangesAsync();
                return true;
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Another run saved the row between the read and this insert; its start decides below.
                _logger.LogDebug(ex, "App {AppId} for {Platform} was recorded by another writer", appId, platform);
                context.ChangeTracker.Clear();
                existing = await context.PrefillCachedApps
                    .FirstAsync(a => a.Platform == platform && a.AppId == appId);
            }
        }

        if (runStartedAtUtc < existing.RunStartedAtUtc) return false;
        var changed = !StringComparer.Ordinal.Equals(existing.CacheRevision, revision);
        if (context.Database.IsRelational())
        {
            // The row is locked and its revision read in the statement that replaces it, so a run that saved since the
            // read above is waited for and its revision is the one compared. The start is checked again inside the
            // update, so a later-started run that saved since the read keeps its row.
            var replaced = await context.Database.SqlQuery<string?>($"""
                WITH previous AS (
                    SELECT "Id", "CacheRevision" FROM "PrefillCachedApps" WHERE "Id" = {existing.Id} FOR UPDATE)
                UPDATE "PrefillCachedApps" AS app SET
                    "CachedAtUtc" = {cachedAtUtc},
                    "TotalBytes" = {totalBytes},
                    "CacheRevision" = {revision},
                    "RunStartedAtUtc" = {runStartedAtUtc}::timestamptz,
                    "AppName" = COALESCE({name}, app."AppName"),
                    "CachedBy" = COALESCE({by}, app."CachedBy")
                FROM previous
                WHERE app."Id" = previous."Id"
                    AND ({runStartedAtUtc}::timestamptz IS NULL OR app."RunStartedAtUtc" IS NULL
                        OR app."RunStartedAtUtc" <= {runStartedAtUtc}::timestamptz)
                RETURNING previous."CacheRevision" AS "Value"
                """).ToListAsync();
            return replaced.Count > 0 && !StringComparer.Ordinal.Equals(replaced[0], revision);
        }

        existing.CachedAtUtc = cachedAtUtc;
        existing.TotalBytes = totalBytes;
        existing.CacheRevision = revision;
        existing.RunStartedAtUtc = runStartedAtUtc;
        if (name != null) existing.AppName = name;
        if (by != null) existing.CachedBy = by;
        await context.SaveChangesAsync();
        return changed;
    }

    public async Task<List<CachedAppInfo>> GetCachedAppsAsync(PrefillPlatform platform, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var evicted = EvictedCachedApps(context);
        var cachedApps = await context.PrefillCachedApps
            .AsNoTracking()
            .Where(a => a.Platform == platform && !evicted.Any(e => e.Id == a.Id))
            .Select(a => new CachedAppInfo
            {
                AppId = a.AppId,
                AppName = a.AppName,
                DepotCount = platform == PrefillPlatform.Steam
                    ? context.PrefillCachedDepots.Count(d => d.AppId.ToString() == a.AppId) : 0,
                TotalBytes = a.TotalBytes,
                CachedAtUtc = a.CachedAtUtc,
                CachedBy = a.CachedBy,
                CacheRevision = a.CacheRevision
            })
            .OrderByDescending(a => a.CachedAtUtc)
            .ToListAsync(cancellationToken);

        return cachedApps;
    }

    /// <summary>
    /// Cached apps that at least one of <paramref name="downloads"/> matches by platform key.
    /// A keyless download matches no record.
    /// </summary>
    /// <param name="evictedAfterRecorded">
    /// When true, a download matches only when its files were evicted after the app was recorded.
    /// </param>
    internal static IQueryable<PrefillCachedApp> MatchingCachedApps(
        AppDbContext context, IQueryable<Download> downloads, bool evictedAfterRecorded = false)
    {
        var steam = PrefillPlatform.Steam.ToService();
        var epic = PrefillPlatform.Epic.ToService();
        var xbox = PrefillPlatform.Xbox.ToService();
        var battleNet = PrefillPlatform.BattleNet.ToService();
        var riot = PrefillPlatform.Riot.ToService();
        return context.PrefillCachedApps.Where(a => downloads.Any(d =>
            (!evictedAfterRecorded || (d.IsEvicted && d.EvictedAtUtc > a.CachedAtUtc + _evictionClockMargin))
            && ((a.Platform == PrefillPlatform.Steam && d.Service == steam && d.SteamAppId.ToString() == a.AppId)
            || (a.Platform == PrefillPlatform.Epic && d.Service == epic
                && !string.IsNullOrWhiteSpace(d.EpicAppId) && d.EpicAppId == a.AppId)
            || (a.Platform == PrefillPlatform.Xbox && d.Service == xbox
                && !string.IsNullOrWhiteSpace(d.XboxAppId) && d.XboxAppId == a.AppId)
            || (a.Platform == PrefillPlatform.BattleNet && d.Service == battleNet
                && !string.IsNullOrWhiteSpace(d.BattleNetAppId) && d.BattleNetAppId == a.AppId)
            || (a.Platform == PrefillPlatform.Riot && d.Service == riot
                && !string.IsNullOrWhiteSpace(d.RiotAppId) && d.RiotAppId == a.AppId))));
    }

    /// <summary>
    /// Cached apps whose files are gone: no matching download is live, and at least one was evicted
    /// after the app was recorded. A game prefilled again after its old version was evicted has a
    /// live download, so the old evicted one never hides it. An eviction proves a record gone only
    /// when it happened after the record was written; the upgrade stamps rows evicted before this
    /// version with the upgrade time, so they still prove gone every record written before it.
    /// </summary>
    internal static IQueryable<PrefillCachedApp> EvictedCachedApps(AppDbContext context)
    {
        var live = MatchingCachedApps(context, context.Downloads.Where(d => !d.IsEvicted));
        return MatchingCachedApps(context, context.Downloads.Where(d => d.IsEvicted), evictedAfterRecorded: true)
            .Where(a => !live.Any(l => l.Id == a.Id));
    }

    /// <summary>
    /// Steam cached depots whose files are gone: no Steam download of the depot's app is live, and at
    /// least one was evicted after the depot was recorded. An eviction proves a record gone only when
    /// it happened after the record was written; the upgrade stamps rows evicted before this version
    /// with the upgrade time, so they still prove gone every record written before it.
    /// </summary>
    internal static IQueryable<PrefillCachedDepot> EvictedCachedDepots(AppDbContext context)
    {
        var steam = PrefillPlatform.Steam.ToService();
        return context.PrefillCachedDepots.Where(depot =>
            !context.Downloads.Any(d => d.Service == steam && d.SteamAppId == depot.AppId && !d.IsEvicted)
            && context.Downloads.Any(d => d.Service == steam && d.SteamAppId == depot.AppId
                && d.IsEvicted && d.EvictedAtUtc > depot.CachedAtUtc + _evictionClockMargin));
    }

    /// <summary>
    /// Clears the cache for a specific app (for force re-download).
    /// </summary>
    /// <returns>
    /// The number of depot rows removed. Cached status is read per depot+manifest with no app term,
    /// so an app whose depots all sit under another app's rows reads as cached while owning none,
    /// and clearing it removes nothing.
    /// </returns>
    public async Task<(int RemovedApps, int RemovedDepots)> ClearAppCacheAsync(PrefillPlatform platform, string appId)
    {
        await _laterWriteGate.WaitAsync();
        try
        {
            _unwrittenRecords.TryRemove((platform, appId), out UnwrittenRecord? dropped);
            try
            {
                await using AppDbContext context = await _contextFactory.CreateDbContextAsync();

                if (context.Database.IsRelational())
                {
                    try
                    {
                        IExecutionStrategy execution = context.Database.CreateExecutionStrategy();
                        (int RemovedApps, int RemovedDepots) removed = await execution.ExecuteAsync(async () =>
                        {
                            await using AppDbContext transactionContext = await _contextFactory.CreateDbContextAsync();
                            await using IDbContextTransaction transaction = await transactionContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
                            long parsedAppId = 0;
                            bool hasParsedAppId = platform == PrefillPlatform.Steam && long.TryParse(appId, out parsedAppId);
                            if (hasParsedAppId)
                            {
                                long cacheLock = SteamAppLockKey(parsedAppId);
                                await transactionContext.Database.TakeAdvisoryLockAsync(
                                    $"SELECT pg_advisory_xact_lock({cacheLock})",
                                    default);
                            }

                            int removedApps = await transactionContext.PrefillCachedApps
                                .Where(a => a.Platform == platform && a.AppId == appId)
                                .ExecuteDeleteAsync();
                            int removedDepots = hasParsedAppId
                                ? await transactionContext.PrefillCachedDepots
                                    .Where(d => d.AppId == parsedAppId)
                                    .ExecuteDeleteAsync()
                                : 0;
                            await transaction.CommitAsync();
                            return (removedApps, removedDepots);
                        });
                        _heldForReset.RemoveAll(record => record.Platform == platform && record.AppId == appId);
                        return removed;
                    }
                    catch (LockBusyException)
                    {
                        throw new ConflictException(
                            "Another operation is touching the same cache files. Wait for it to finish.")
                        {
                            StageKey = "errors.conflict.overlappingEntity"
                        };
                    }
                }

                List<PrefillCachedApp> apps = await context.PrefillCachedApps.Where(a => a.Platform == platform && a.AppId == appId).ToListAsync();
                List<PrefillCachedDepot> entries = platform == PrefillPlatform.Steam && long.TryParse(appId, out long numericAppId)
                    ? await context.PrefillCachedDepots.Where(d => d.AppId == numericAppId).ToListAsync()
                    : [];
                context.PrefillCachedApps.RemoveRange(apps);
                context.PrefillCachedDepots.RemoveRange(entries);
                await context.SaveChangesAsync();
                _heldForReset.RemoveAll(record => record.Platform == platform && record.AppId == appId);
                return (apps.Count, entries.Count);
            }
            catch
            {
                if (dropped is not null) KeepUnwritten(dropped);
                throw;
            }
        }
        finally
        {
            _laterWriteGate.Release();
        }
    }

    /// <summary>
    /// Clears the entire prefill cache (for admin use).
    /// </summary>
    public async Task<(int RemovedApps, int RemovedDepots)> ClearAllCacheAsync(PrefillPlatform platform)
    {
        await _laterWriteGate.WaitAsync();
        try
        {
            List<UnwrittenRecord> dropped = DropKeptRecords(platform);
            try
            {
                await using AppDbContext retryContext = await _contextFactory.CreateDbContextAsync();
                IExecutionStrategy execution = retryContext.Database.CreateExecutionStrategy();
                (int RemovedApps, int RemovedDepots) removed = await execution.ExecuteAsync(async () =>
                {
                    await using AppDbContext context = await _contextFactory.CreateDbContextAsync();
                    await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
                    int apps = await context.PrefillCachedApps
                        .Where(a => a.Platform == platform)
                        .ExecuteDeleteAsync();
                    int depots = platform == PrefillPlatform.Steam
                        ? await context.PrefillCachedDepots.ExecuteDeleteAsync()
                        : 0;
                    await transaction.CommitAsync();
                    return (apps, depots);
                });
                _heldForReset.RemoveAll(record => record.Platform == platform);
                return removed;
            }
            catch
            {
                foreach (UnwrittenRecord record in dropped) KeepUnwritten(record);
                throw;
            }
        }
        finally
        {
            _laterWriteGate.Release();
        }
    }

    /// <summary>
    /// Drops and holds the kept records of the platforms for a database reset, which deletes the rows itself. A later
    /// write on its way ends first, so the reset deletes its row too.
    /// </summary>
    internal async Task DropKeptRecordsAsync(IReadOnlyCollection<PrefillPlatform> platforms, CancellationToken cancellationToken)
    {
        await _laterWriteGate.WaitAsync(cancellationToken);
        try
        {
            foreach (PrefillPlatform platform in platforms)
            {
                _heldForReset.AddRange(DropKeptRecords(platform));
            }
        }
        finally
        {
            _laterWriteGate.Release();
        }
    }

    /// <summary>
    /// Ends a database reset's hold on dropped records, restoring them when the reset did not commit.
    /// </summary>
    internal async Task EndResetAsync(bool committed)
    {
        await _laterWriteGate.WaitAsync(CancellationToken.None);
        try
        {
            if (!committed)
            {
                foreach (UnwrittenRecord record in _heldForReset)
                {
                    KeepUnwritten(record);
                }
            }
            _heldForReset.Clear();
        }
        finally
        {
            _laterWriteGate.Release();
        }
    }

    // Takes no gate: the caller holds _laterWriteGate, which lets one holder in.
    private List<UnwrittenRecord> DropKeptRecords(PrefillPlatform platform)
    {
        var dropped = new List<UnwrittenRecord>();
        foreach ((PrefillPlatform Platform, string AppId) game in _unwrittenRecords.Keys.Where(game => game.Platform == platform))
        {
            if (_unwrittenRecords.TryRemove(game, out UnwrittenRecord? record))
            {
                dropped.Add(record);
            }
        }
        return dropped;
    }

    /// <summary>
    /// Gets all cached depots in the format needed for the prefill daemon.
    /// Returns the complete list of depot/manifest pairs that are currently cached.
    /// </summary>
    public async Task<List<(long AppId, long DepotId, ulong ManifestId)>> GetAllCachedDepotsAsync()
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        var evictedDepots = EvictedCachedDepots(context);
        var cachedDepots = await context.PrefillCachedDepots
            .AsNoTracking()
            .Where(d => !evictedDepots.Any(evicted => evicted.Id == d.Id))
            .Select(d => new { d.AppId, d.DepotId, d.ManifestId })
            .ToListAsync();

        _logger.LogDebug("Retrieved {Count} cached depot manifests from database", cachedDepots.Count);

        return cachedDepots.Select(d => ((long)d.AppId, (long)d.DepotId, d.ManifestId)).ToList();
    }

}
