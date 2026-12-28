// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Configuration;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Scheduling;
using LancacheManager.Infrastructure.Utilities;
using System.Collections.Concurrent;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace LancacheManager.Core.Services;

/// <summary>
/// Shared compute logic for <c>GET /api/dashboard/batch</c>. Extracted from DashboardController
/// so a startup warmer (DashboardCacheWarmerService) can pre-populate the IMemoryCache before the
/// first user request arrives - otherwise the first request after a server restart would run
/// 8 parallel DB queries on a cold connection pool.
/// </summary>
public partial class DashboardBatchService : IDashboardBatchService
{
    // Shared with the scheduled warmer so the live entry stays useful between refreshes
    // without turning the heavy query fan-out into a 15-second background workload.
    internal static readonly TimeSpan LiveCacheWindow = TimeSpan.FromMinutes(5);

    private readonly CacheManagementService _cacheService;
    private readonly GameCacheDetectionService _gameCacheDetectionService;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IStateService _stateRepository;
    private readonly IOptions<ApiOptions> _apiOptions;
    private readonly ILogger<DashboardBatchService> _logger;
    private readonly CacheSnapshotService _cacheSnapshotService;
    private readonly IMemoryCache _memoryCache;
    private readonly IClientHostnameService _clientHostnameService;
    private readonly IConfiguration _configuration;
    private readonly IOptions<MemoryCacheOptions> _memoryCacheOptions;
    private readonly JsonSerializerOptions _wireJsonOptions;
    private readonly Func<DownloadSpeedSnapshot> _readActivity;

    // Every request captures both applicable generations before doing any work. Generations are
    // part of the key, and a response is cached only if its captured generations remain current.
    private long _liveCacheGeneration;
    private long _detectionCacheGeneration;

    // Bumping a generation only makes the old entry unreachable by key; the entry itself keeps its
    // pre-serialized downloads section for the rest of its expiry window while the next request
    // builds a replacement beside it. Every entry is linked to the eviction token of the generation
    // that produced it, so an invalidation releases that memory immediately.
    private CancellationTokenSource _liveCacheEviction = new();
    private CancellationTokenSource _detectionCacheEviction = new();

    // One registered flight per view shares a fan-out across every reader, including readers that
    // captured a newer cache generation. The only unregistered build is the attempt-cap fallback,
    // reached after two attached flights fault. A build cannot be canceled while a reader remains
    // attached, so an attached reader never observes cancellation from another reader leaving.
    //
    // A reader returns only a result built from generations at or above the ones it captured. A
    // newer reader waits for the older registered build without keeping it alive, then retries.
    // Only a reader that captured its generations before this request and registers after the prior
    // build ends can make it wait again, and each such reader adds one wait.
    // The last attached reader cancels unfinished work, and each build retires its own registration
    // on every outcome so an abandoned view releases its database connections.
    private readonly ConcurrentDictionary<string, BatchFlight> _inflight = new();

    private sealed class BatchFlight
    {
        private readonly object _gate = new();
        private int _readers;

        public BatchFlight(
            long liveGeneration,
            long detectionGeneration,
            Func<BatchFlight, Task<DashboardBatchResponse>> run)
        {
            LiveGeneration = liveGeneration;
            DetectionGeneration = detectionGeneration;
            Cancellation = new CancellationTokenSource();
            Build = new Lazy<Task<DashboardBatchResponse>>(
                () => run(this),
                LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public long LiveGeneration { get; }
        public long DetectionGeneration { get; }
        public CancellationTokenSource Cancellation { get; }
        public Lazy<Task<DashboardBatchResponse>> Build { get; }

        public bool TryAttach()
        {
            lock (_gate)
            {
                if (_readers < 0)
                {
                    return false;
                }

                _readers++;
                return true;
            }
        }

        public void Detach()
        {
            var cancel = false;
            lock (_gate)
            {
                _readers--;
                if (_readers == 0 && !Build.Value.IsCompleted)
                {
                    _readers = -1;
                    cancel = true;
                }
            }

            if (cancel)
            {
                Cancellation.Cancel();
            }
        }
    }

    public DashboardBatchService(
        CacheManagementService cacheService,
        GameCacheDetectionService gameCacheDetectionService,
        IDbContextFactory<AppDbContext> dbContextFactory,
        IServiceScopeFactory scopeFactory,
        IStateService stateRepository,
        IOptions<ApiOptions> apiOptions,
        ILogger<DashboardBatchService> logger,
        CacheSnapshotService cacheSnapshotService,
        IMemoryCache memoryCache,
        IClientHostnameService clientHostnameService,
        IConfiguration configuration,
        IOptions<MemoryCacheOptions> memoryCacheOptions,
        IOptions<Microsoft.AspNetCore.Mvc.JsonOptions> mvcJsonOptions,
        RustSpeedTrackerService speedTracker)
    {
        _cacheService = cacheService;
        _gameCacheDetectionService = gameCacheDetectionService;
        _dbContextFactory = dbContextFactory;
        _scopeFactory = scopeFactory;
        _stateRepository = stateRepository;
        _apiOptions = apiOptions;
        _logger = logger;
        _cacheSnapshotService = cacheSnapshotService;
        _memoryCache = memoryCache;
        _clientHostnameService = clientHostnameService;
        _configuration = configuration;
        _memoryCacheOptions = memoryCacheOptions;
        // The MVC wire options: pre-serialized sections must match what the output formatter
        // would have produced for the same object, byte for byte.
        _wireJsonOptions = mvcJsonOptions.Value.JsonSerializerOptions;
        _readActivity = speedTracker.GetCurrentSnapshot;
    }

    public async Task<DashboardBatchResponse> GetBatchAsync(
        long? startTime,
        long? endTime,
        long? eventId,
        string? timeZoneId,
        bool includeClientHostnames,
        bool includeClientNicknames,
        CancellationToken cancellationToken,
        string? service = null,
        string? client = null)
    {
        // A reader that names no zone, or one this server cannot resolve, is grouped on the zone
        // the server reports as its own. That is still a zone name, so the database resolves each
        // row's own offset either way, and it is the id /api/system/config hands out.
        var readerTimeZoneId = KnownTimeZoneId(timeZoneId) ?? ServerTimeZone.IanaId(_configuration);

        var isLive = !startTime.HasValue && !endTime.HasValue;
        var liveCacheGeneration = isLive ? Volatile.Read(ref _liveCacheGeneration) : 0;
        var detectionCacheGeneration = Volatile.Read(ref _detectionCacheGeneration);

        // Shared state used by multiple sub-queries
        var hiddenClientIps = _stateRepository.GetHiddenClientIps();
        var statsExcludedOnlyIps = _stateRepository.GetStatsExcludedOnlyClientIps();
        var evictedMode = _stateRepository.GetEvictedDataMode();
        var prefillRules = _stateRepository.GetPrefillRules();
        // From the same read as the key below: a second read could see rules saved meanwhile and
        // cache their answer under the old rules' key.
        var hiddenPrefillRules = prefillRules.Where(rule => rule.Mode == ClientExclusionModes.Hide).ToList();
        var prefillRuleKeys = string.Join(";", prefillRules.Select(rule => rule.RuleKey));
        var eventIdList = eventId.HasValue ? new List<long> { eventId.Value } : new List<long>();
        var requiredGenerations = (Live: liveCacheGeneration, Detection: detectionCacheGeneration);

        // The zone is in the key because it changes the hourly buckets in the response body.
        // Whether client names and nicknames may appear is part of the key, not a filter applied
        // afterwards: one cached body is handed to every reader, so a guest must never be served the
        // entry an account holder warmed.
        // The download filters are in the key for the same reason the zone is: they change the body,
        // so a reader that picked a client must not be handed the entry an unfiltered reader warmed.
        // The two client-visibility lists sit beside evictedMode for the same reason, and because
        // saving them only raises the live generation: a ranged entry keeps its key across that
        // bump and would keep serving the pre-change clients, services, dashboard, sparklines and
        // hourly sections for the rest of its window. Joined with a character no address carries so
        // the two lists cannot run together into one shared spelling.
        // The prefill rules are in both keys so an answer computed under the old rules is never
        // served or joined after they change, even before the cache is cleared. Each rule key is
        // joined with ';', which no rule key contains.
        var batchKey = $"dashboard-batch:{startTime}:{endTime}:{eventId}:{evictedMode}:{prefillRuleKeys}:{readerTimeZoneId}:{includeClientHostnames}:{includeClientNicknames}:{service}:{client}:{string.Join(",", hiddenClientIps)}|{string.Join(",", statsExcludedOnlyIps)}";
        var cacheKey = $"dashboard-batch:{startTime}:{endTime}:{eventId}:{evictedMode}:{prefillRuleKeys}:{readerTimeZoneId}:{liveCacheGeneration}:{detectionCacheGeneration}:{includeClientHostnames}:{includeClientNicknames}:{service}:{client}:{string.Join(",", hiddenClientIps)}|{string.Join(",", statsExcludedOnlyIps)}";

        const int MaxContestedFlightAttempts = 2;
        var attempt = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            liveCacheGeneration = isLive ? Volatile.Read(ref _liveCacheGeneration) : 0;
            detectionCacheGeneration = Volatile.Read(ref _detectionCacheGeneration);
            // Read after the generations, so a token captured here is never older than the generation
            // it is paired with; the generationsAreCurrent check before the write covers the reverse.
            // The token STRUCT is what travels, never the source: a build can take seconds, an
            // invalidation lands on a notification thread meanwhile and disposes the source it
            // displaced, and CancellationTokenSource.Token throws once disposed. A token handed out
            // before that stays readable, reports itself already canceled, and the entry is declined.
            var liveCacheEviction = new CancellationChangeToken(Volatile.Read(ref _liveCacheEviction).Token);
            var detectionCacheEviction = new CancellationChangeToken(Volatile.Read(ref _detectionCacheEviction).Token);

            cacheKey = $"dashboard-batch:{startTime}:{endTime}:{eventId}:{evictedMode}:{prefillRuleKeys}:{readerTimeZoneId}:{liveCacheGeneration}:{detectionCacheGeneration}:{includeClientHostnames}:{includeClientNicknames}:{service}:{client}:{string.Join(",", hiddenClientIps)}|{string.Join(",", statsExcludedOnlyIps)}";

            if (_memoryCache.TryGetValue(cacheKey, out DashboardBatchResponse? cachedResponse) && cachedResponse != null)
            {
                return await WithFreshCacheInfoAsync(cachedResponse, cancellationToken);
            }

            if (attempt >= MaxContestedFlightAttempts)
            {
                // Continued contention kept handing this caller someone else's flight that
                // then failed; stop contending for the shared slot and run this caller's own
                // attempt directly, unregistered, so it is guaranteed to terminate instead of
                // looping under pathological contention.
                var response = await RunSingleFlightAsync(
                    cacheKey, startTime, endTime, eventIdList, readerTimeZoneId,
                    hiddenClientIps, statsExcludedOnlyIps, evictedMode, prefillRules, hiddenPrefillRules,
                    isLive, liveCacheGeneration, detectionCacheGeneration,
                    includeClientHostnames, includeClientNicknames,
                    service, client, liveCacheEviction, detectionCacheEviction, cancellationToken);
                return WithCurrentActivity(response, response.Cache);
            }

            var candidate = new BatchFlight(
                liveCacheGeneration,
                detectionCacheGeneration,
                flight => RunFlightAsync(
                    batchKey, flight, cacheKey, startTime, endTime, eventIdList, readerTimeZoneId,
                    hiddenClientIps, statsExcludedOnlyIps, evictedMode, prefillRules, hiddenPrefillRules,
                    isLive, liveCacheGeneration, detectionCacheGeneration,
                    includeClientHostnames, includeClientNicknames,
                    service, client, liveCacheEviction, detectionCacheEviction));
            var stored = _inflight.GetOrAdd(batchKey, candidate);
            var mine = ReferenceEquals(stored, candidate);

            if (!mine &&
                (stored.LiveGeneration < requiredGenerations.Live ||
                 stored.DetectionGeneration < requiredGenerations.Detection))
            {
                try
                {
                    // stored.Build.Value is a shared flight task with its own token, so WaitAsync cancels this reader's wait.
                    await stored.Build.Value.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // This result predates the request, so only this reader's cancellation matters.
                }

                continue;
            }

            if (!stored.TryAttach())
            {
                try
                {
                    // stored.Build.Value is a shared flight task with its own token, so WaitAsync cancels this reader's wait.
                    await stored.Build.Value.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // The closed flight is leaving the registration; the next loop replaces it.
                }

                continue;
            }

            try
            {
                // stored.Build.Value is a shared flight task with its own token, so WaitAsync cancels this reader's wait.
                DashboardBatchResponse response = await stored.Build.Value.WaitAsync(cancellationToken);
                // A joined build read the cache card when it started, and a failed or canceled
                // clear marks the scan outdated without expiring the build, so a joiner re-reads
                // the card as a cache hit does.
                return mine
                    ? WithCurrentActivity(response, response.Cache)
                    : await WithFreshCacheInfoAsync(response, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                attempt++;
                if (mine)
                {
                    // This caller's own fresh flight failed; propagate directly instead of
                    // looping forever on a repeatable fault, matching the pre-single-flight
                    // behavior where each waiter's own compute attempt threw straight up.
                    throw;
                }
                // A flight this caller only joined ended for a reason other than its own
                // token; loop back and contend again, up to the attempt cap above.
            }
            finally
            {
                stored.Detach();
            }
        }
    }

    private async Task<DashboardBatchResponse> RunFlightAsync(
        string flightKey,
        BatchFlight flight,
        string cacheKey,
        long? startTime, long? endTime,
        List<long> eventIdList, string readerTimeZoneId,
        List<string> hiddenClientIps, List<string> statsExcludedOnlyIps, string evictedMode,
        List<ClientExclusionRule> prefillRules, List<ClientExclusionRule> hiddenPrefillRules,
        bool isLive, long liveCacheGeneration, long detectionCacheGeneration,
        bool includeClientHostnames, bool includeClientNicknames,
        string? service, string? client,
        IChangeToken liveCacheEviction, IChangeToken detectionCacheEviction)
    {
        try
        {
            return await RunSingleFlightAsync(
                cacheKey, startTime, endTime, eventIdList, readerTimeZoneId,
                hiddenClientIps, statsExcludedOnlyIps, evictedMode, prefillRules, hiddenPrefillRules,
                isLive, liveCacheGeneration, detectionCacheGeneration,
                includeClientHostnames, includeClientNicknames,
                service, client, liveCacheEviction, detectionCacheEviction, flight.Cancellation.Token);
        }
        finally
        {
            _inflight.TryRemove(new KeyValuePair<string, BatchFlight>(flightKey, flight));
        }
    }

    /// <summary>
    /// The actual cache-miss compute path for one single-flight: fans out every sub-query,
    /// assembles the response, and writes it to the memory cache when every section
    /// succeeded and the captured generations are still current. Runs entirely under the
    /// flight's own token. Individual readers use their request tokens only while waiting.
    /// </summary>
    private async Task<DashboardBatchResponse> RunSingleFlightAsync(
        string cacheKey,
        long? startTime, long? endTime,
        List<long> eventIdList, string readerTimeZoneId,
        List<string> hiddenClientIps, List<string> statsExcludedOnlyIps, string evictedMode,
        List<ClientExclusionRule> prefillRules, List<ClientExclusionRule> hiddenPrefillRules,
        bool isLive, long liveCacheGeneration, long detectionCacheGeneration,
        bool includeClientHostnames, bool includeClientNicknames,
        string? service, string? client,
        IChangeToken liveCacheEviction, IChangeToken detectionCacheEviction,
        CancellationToken cancellationToken)
    {
        // Cache must complete first because cached detection depends on its result.
        CacheInfo? cacheResult = await SafeExecuteAsync("cache", () => GetCacheInfoAsync(), cancellationToken);
        // Used space without one disk is as unknown as a failed read, so detection reads as outdated.
        long usedCacheSize = cacheResult is { DatasourcesNotAnswering.Count: 0 } ? cacheResult.UsedCacheSize : 0;

        // Launch remaining queries fully in parallel. Each section creates its own context.
        Task<object?> clientsTask = SafeExecuteAsync("clients", () => GetClientStatsAsync(startTime, endTime, eventIdList, hiddenClientIps, evictedMode, statsExcludedOnlyIps, prefillRules, includeClientHostnames, includeClientNicknames, cancellationToken), cancellationToken);
        Task<object?> servicesTask = SafeExecuteAsync("services", () => GetServiceStatsAsync(startTime, endTime, eventIdList, hiddenClientIps, evictedMode, statsExcludedOnlyIps, prefillRules, cancellationToken), cancellationToken);
        Task<object?> dashboardTask = SafeExecuteAsync("dashboard", () => GetDashboardStatsAsync(startTime, endTime, eventIdList, hiddenClientIps, evictedMode, statsExcludedOnlyIps, prefillRules, cancellationToken), cancellationToken);
        Task<object?> downloadTotalsTask = SafeExecuteAsync("downloadTotals", () => GetDownloadTotalsAsync(startTime, endTime, eventIdList, hiddenClientIps, evictedMode, hiddenPrefillRules, cancellationToken), cancellationToken);
        Task<object?> filteredDownloadTotalsTask = SafeExecuteAsync("filteredDownloadTotals", () => GetFilteredDownloadTotalsAsync(startTime, endTime, eventIdList, hiddenClientIps, evictedMode, hiddenPrefillRules, service, client, cancellationToken), cancellationToken);
        Task<object?> serviceOptionsTask = SafeExecuteAsync("serviceOptions", () => GetServiceOptionsAsync(startTime, endTime, eventIdList, hiddenClientIps, evictedMode, hiddenPrefillRules, cancellationToken), cancellationToken);
        Task<object?> clientOptionsTask = SafeExecuteAsync("clientOptions", () => GetClientOptionsAsync(startTime, endTime, eventIdList, hiddenClientIps, evictedMode, hiddenPrefillRules, cancellationToken), cancellationToken);
        Task<object?> recentDownloadsTask = SafeExecuteAsync("recentDownloads", () => GetRecentDownloadsAsync(startTime, endTime, eventIdList, hiddenClientIps, evictedMode, hiddenPrefillRules, service, client, cancellationToken), cancellationToken);
        Task<object?> detectionTask = SafeExecuteAsync("detection", () => GetCachedDetectionAsync(usedCacheSize, cancellationToken), cancellationToken);
        Task<object?> sparklinesTask = SafeExecuteAsync("sparklines", () => GetSparklineDataAsync(startTime, endTime, eventIdList, hiddenClientIps, evictedMode, statsExcludedOnlyIps, prefillRules, cancellationToken), cancellationToken);
        Task<object?> hourlyTask = SafeExecuteAsync("hourlyActivity", () => GetHourlyActivityAsync(startTime, endTime, eventIdList, readerTimeZoneId, hiddenClientIps, evictedMode, statsExcludedOnlyIps, prefillRules, cancellationToken), cancellationToken);
        Task<object?> cacheSnapshotTask = SafeExecuteAsync("cacheSnapshot", () => GetCacheSnapshotAsync(startTime, endTime, cancellationToken), cancellationToken);

        await Task.WhenAll(clientsTask, servicesTask, dashboardTask, downloadTotalsTask, filteredDownloadTotalsTask, serviceOptionsTask, clientOptionsTask, recentDownloadsTask, detectionTask, sparklinesTask, hourlyTask, cacheSnapshotTask);

        var detectionResult = await detectionTask;

        // Pre-serialize the recent slice once per cache window. It is the only section still
        // carrying rows, so it dominates the payload, and a JsonElement re-emits as a raw UTF-8
        // copy on every poll of every client instead of re-serializing the rows per request. The
        // entity list itself is released here instead of living in the cache entry.
        // Serializing to UTF-8 first and parsing that buffer, rather than SerializeToElement,
        // is what makes the entry's real byte length available for SetSize below.
        var recentDownloadsResult = await recentDownloadsTask;
        byte[] recentDownloadsUtf8 = recentDownloadsResult == null
            ? []
            : JsonSerializer.SerializeToUtf8Bytes(recentDownloadsResult, _wireJsonOptions);
        object? recentDownloadsSection = recentDownloadsResult == null
            ? null
            : JsonSerializer.Deserialize<JsonElement>(recentDownloadsUtf8);
        // The parsed element owns its own copy of the bytes, so only the length is carried forward.
        var recentDownloadsSectionBytes = recentDownloadsUtf8.Length;

        DashboardBatchResponse response = new()
        {
            Cache = cacheResult,
            Clients = await clientsTask,
            Services = await servicesTask,
            Dashboard = await dashboardTask as DashboardStatsResponse,
            DownloadTotals = await downloadTotalsTask,
            FilteredDownloadTotals = await filteredDownloadTotalsTask,
            ServiceOptions = await serviceOptionsTask,
            ClientOptions = await clientOptionsTask,
            RecentDownloads = recentDownloadsSection,
            Detection = detectionResult,
            Sparklines = await sparklinesTask,
            HourlyActivity = await hourlyTask,
            CacheSnapshot = await cacheSnapshotTask
        };

        // Non-live ranges (startTime/endTime fixed) cache for 60s; live uses the shared warm window.
        // The size is the recent slice's real byte length plus what the remaining sections
        // used to be charged as the whole entry, so the global SizeLimit sees an entry's true
        // cost instead of a flat 50 KB. A moving time window mints a new key per request, and it
        // is that limit which now bounds how many of those can pile up; ranged entries are the
        // low-priority ones so compaction takes them before the live entry every reader shares.
        var entrySize = 50_000L + recentDownloadsSectionBytes;
        var cacheOptions = new MemoryCacheEntryOptions()
            .SetAbsoluteExpiration(isLive ? LiveCacheWindow : TimeSpan.FromSeconds(60))
            .SetSize(entrySize)
            .SetPriority(isLive ? CacheItemPriority.High : CacheItemPriority.Low)
            .AddExpirationToken(detectionCacheEviction);

        // The live generation is part of the key only for live requests, so only they are linked
        // to its token; a ranged entry's live generation is a constant zero.
        if (isLive)
        {
            cacheOptions.AddExpirationToken(liveCacheEviction);
        }

        var generationsAreCurrent =
            detectionCacheGeneration == Volatile.Read(ref _detectionCacheGeneration)
            && (!isLive || liveCacheGeneration == Volatile.Read(ref _liveCacheGeneration));
        // A response with a failed (null) section would otherwise be served as-is for the
        // whole cache window; skipping the write makes the next request recompute.
        if (generationsAreCurrent && !HasFailedSection(response))
        {
            _memoryCache.Set(cacheKey, response, cacheOptions);

            // An entry bigger than the whole SizeLimit is refused without an exception and without
            // evicting anything, so on a large enough downloads table the dashboard would stop
            // being cached at all and rebuild on every poll with nothing to explain it.
            if (_memoryCacheOptions.Value.SizeLimit is long sizeLimit && entrySize > sizeLimit)
            {
                _logger.LogWarning(
                    "dashboard batch response is {EntryBytes} bytes and the memory cache limit is {SizeLimitBytes} bytes, so it was not cached and every request will rebuild it",
                    entrySize,
                    sizeLimit);
            }
        }

        return response;
    }

    /// <summary>
    /// Serves a cache hit. Cache file scan stats (totalFiles, cacheScanTimestampUtc) change
    /// independently of traffic aggregates, so mount + persisted scan are re-read on every
    /// hit - onto a copy, because the cached instance is shared by concurrent requests.
    /// When the re-read fails, the copy keeps the cached section instead of reporting a
    /// failure for data the cache still holds; the entry expires within its window and the
    /// recompute path surfaces any persistent failure.
    /// </summary>
    private async Task<DashboardBatchResponse> WithFreshCacheInfoAsync(DashboardBatchResponse cached, CancellationToken cancellationToken)
    {
        CacheInfo? freshCache = await SafeExecuteAsync("cache", () => GetCacheInfoAsync(), cancellationToken);
        return WithCurrentActivity(cached, freshCache ?? cached.Cache);
    }

    private DashboardBatchResponse WithCurrentActivity(DashboardBatchResponse response, CacheInfo? cache)
    {
        var current = _readActivity();
        return new DashboardBatchResponse
        {
            Cache = cache,
            Clients = response.Clients,
            Services = response.Services,
            Dashboard = response.Dashboard == null ? null : WithCurrentActivity(response.Dashboard, current),
            DownloadTotals = response.DownloadTotals,
            FilteredDownloadTotals = response.FilteredDownloadTotals,
            ServiceOptions = response.ServiceOptions,
            ClientOptions = response.ClientOptions,
            RecentDownloads = response.RecentDownloads,
            Detection = response.Detection,
            Sparklines = response.Sparklines,
            HourlyActivity = response.HourlyActivity,
            CacheSnapshot = response.CacheSnapshot
        };
    }

    private static DashboardStatsResponse WithCurrentActivity(
        DashboardStatsResponse response,
        DownloadSpeedSnapshot current) => new()
        {
            TotalBandwidthSaved = response.TotalBandwidthSaved,
            TotalAddedToCache = response.TotalAddedToCache,
            TotalServed = response.TotalServed,
            CacheHitRatio = response.CacheHitRatio,
            ActiveDownloads = current.GameSpeeds.Count,
            ActiveClients = current.ClientSpeeds.Count,
            ActivityStreamId = current.StreamId,
            ActivityRevision = current.Revision,
            UniqueClients = response.UniqueClients,
            TopService = response.TopService,
            PrefillSeparated = response.PrefillSeparated,
            Period = response.Period,
            ServiceBreakdown = response.ServiceBreakdown,
            LastUpdated = response.LastUpdated
        };

    /// <inheritdoc />
    public void InvalidateLiveCache()
    {
        // Exchange rather than a plain assignment: these run on SignalR notification threads, so
        // two invalidations can overlap and each must cancel exactly the source it took out.
        // The evicted source is canceled but never disposed: CancellationTokenSource.Token
        // throws ObjectDisposedException once the source is disposed, and a request reads it
        // from the field it captured, so disposing here would fail any request that an
        // invalidation overlaps. A canceled source holds no timer and is collectable as-is.
        var evicted = Interlocked.Exchange(ref _liveCacheEviction, new CancellationTokenSource());
        Interlocked.Increment(ref _liveCacheGeneration);
        evicted.Cancel();
    }

    /// <inheritdoc />
    public void InvalidateDetectionCache()
    {
        var evicted = Interlocked.Exchange(ref _detectionCacheEviction, new CancellationTokenSource());
        Interlocked.Increment(ref _detectionCacheGeneration);
        evicted.Cancel();
    }

    /// <inheritdoc />
    public void InvalidateAllCache()
    {
        var liveEvicted = Interlocked.Exchange(ref _liveCacheEviction, new CancellationTokenSource());
        var detectionEvicted = Interlocked.Exchange(ref _detectionCacheEviction, new CancellationTokenSource());
        Interlocked.Increment(ref _liveCacheGeneration);
        Interlocked.Increment(ref _detectionCacheGeneration);
        liveEvicted.Cancel();
        detectionEvicted.Cancel();
    }

    // ───────────────────── Sub-query implementations ─────────────────────

    // Deliberately takes no CancellationToken: the underlying call reads mount metadata and
    // small persisted state files, not the database, and completes in milliseconds.
    private async Task<CacheInfo> GetCacheInfoAsync()
    {
        return await _cacheService.GetCacheInfoAsync();
    }

    private async Task<object> GetClientStatsAsync(
        long? startTime, long? endTime,
        List<long> eventIdList,
        List<string> hiddenClientIps, string evictedMode,
        List<string> statsExcludedOnlyIps, List<ClientExclusionRule> prefillRules, bool includeClientHostnames,
        bool includeClientNicknames, CancellationToken cancellationToken)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var maxLimit = _apiOptions.Value.MaxClientsPerRequest;
        var defaultLimit = _apiOptions.Value.DefaultClientsLimit;
        var effectiveLimit = Math.Min(defaultLimit, maxLimit);

        var query = context.Downloads.AsNoTracking();
        query = query.ApplyEventFilter(eventIdList, context.Events);
        query = query.ApplyEvictedFilter(evictedMode);
        query = query.ApplyClientFilters(hiddenClientIps, statsExcludedOnlyIps, prefillRules);
        query = query.ApplyTimeRange(startTime, endTime);

        // The GROUP BY and its client-side duration fold are shared with GET /api/stats/clients, so
        // the two surfaces cannot drift at the step above the shared ranking helper.
        List<ClientIpAggregate> ipAggregates = await ClientStatsAggregationHelper.QueryIpAggregatesAsync(query, cancellationToken);

        // IClientGroupsService is Scoped (its AppDbContext is) and this service is a singleton,
        // so the nickname mapping is read through a per-call scope, like the live downloads path.
        // A reader who may not see nicknames gets no mapping, so each address keeps its own row
        // under its host name or address.
        var ipToGroupMapping = new Dictionary<string, ClientGroupAssignment>();
        if (includeClientNicknames)
        {
            using var scope = _scopeFactory.CreateScope();
            var clientGroupsService = scope.ServiceProvider.GetRequiredService<IClientGroupsService>();
            ipToGroupMapping = await clientGroupsService.GetIpMappingAsync(cancellationToken);
        }

        // Empty unless the hostname lookup is on and this reader may be shown names, in which case
        // a row with no nickname is labeled with the machine's own name instead of its address.
        // Only the addresses that will be displayed are resolved, so the busiest clients are the
        // ones that get names. A reader who may not see them costs no query at all: the label is
        // decided here, not stripped from the response afterwards, because a name and a nickname
        // arrive in the same field and cannot be told apart once they are.
        var ipToHostname = includeClientHostnames
            ? (await _clientHostnameService.ResolveAsync(
                ClientStatsAggregationHelper.TopClientIpsByTraffic(ipAggregates, effectiveLimit), cancellationToken)).Hostnames
            : new Dictionary<string, string>();

        // Same shared fold as GET /api/stats/clients: groups are summed before the top-N cut and
        // the rows carry the nickname, so both surfaces rank and label clients identically.
        return ClientStatsAggregationHelper.AggregateAndRank(
            ipAggregates, ipToGroupMapping, ipToHostname, effectiveLimit);
    }

    private async Task<object> GetServiceStatsAsync(
        long? startTime, long? endTime,
        List<long> eventIdList,
        List<string> hiddenClientIps, string evictedMode,
        List<string> statsExcludedOnlyIps, List<ClientExclusionRule> prefillRules, CancellationToken cancellationToken)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.Downloads.AsNoTracking()
            .ApplyClientFilters(hiddenClientIps, statsExcludedOnlyIps, prefillRules)
            .ApplyEvictedFilter(evictedMode);

        query = query.ApplyEventFilter(eventIdList, context.Events);
        query = query.ApplyTimeRange(startTime, endTime);

        List<ServiceStats> serviceStats = await ServiceStatsQuery(query).ToListAsync(cancellationToken);

        // xboxlive and microsoft rows are folded into xbox before UTC marking
        return ServiceBreakdownMerger.MergeXboxRows(serviceStats).WithUtcMarking();
    }

    private async Task<object> GetDashboardStatsAsync(
        long? startTime, long? endTime,
        List<long> eventIdList,
        List<string> hiddenClientIps, string evictedMode,
        List<string> statsExcludedOnlyIps, List<ClientExclusionRule> prefillRules, CancellationToken cancellationToken)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        DateTime? cutoffTime = startTime.HasValue ? startTime.Value.FromUnixSeconds() : null;
        DateTime? endDateTime = endTime.HasValue ? endTime.Value.FromUnixSeconds() : null;

        var downloadsQuery = context.Downloads.AsNoTracking()
            .ApplyClientFilters(hiddenClientIps, [], [])
            .ApplyEvictedFilter(evictedMode);

        downloadsQuery = downloadsQuery.ApplyEventFilter(eventIdList, context.Events);

        downloadsQuery = downloadsQuery.ApplyTimeRange(startTime, endTime);

        // Calculate period metrics (exclude stats-excluded IPs, and prefill rows when separated)
        var addedToCacheQuery = downloadsQuery.ApplyClientFilters([], statsExcludedOnlyIps, []);
        var periodQuery = addedToCacheQuery.ApplyClientFilters([], [], prefillRules);

        // Combined period aggregates: hitBytes + missBytes + count in ONE query (was 3 round trips)
        var periodAgg = await periodQuery
            .GroupBy(d => 1)
            .Select(g => new
            {
                HitBytes = g.Sum(d => d.CacheHitBytes),
                MissBytes = g.Sum(d => d.CacheMissBytes),
                Count = g.Count()
            })
            .FirstOrDefaultAsync(cancellationToken);

        var periodHitBytes = periodAgg?.HitBytes ?? 0;
        var periodMissBytes = periodAgg?.MissBytes ?? 0;
        var periodTotal = periodHitBytes + periodMissBytes;
        var periodHitRatio = periodTotal > 0 ? (periodHitBytes * 100.0) / periodTotal : 0;
        var periodDownloadCount = periodAgg?.Count ?? 0;

        // A prefill still fills the cache, so Added to cache keeps prefill rows. With no prefill
        // rule the two queries read the same rows and the first sum is reused.
        var periodAddedToCache = prefillRules.Count > 0
            ? await addedToCacheQuery.SumAsync(d => d.CacheMissBytes, cancellationToken)
            : periodMissBytes;

        // Unique clients in period
        int uniqueClientsCount = await periodQuery.Select(d => d.ClientIp).Distinct().CountAsync(cancellationToken);

        // Combined all-time aggregates: hitBytes + missBytes in ONE query (was 2 round trips)
        var allTimeQuery = context.Downloads.AsNoTracking()
            .ApplyClientFilters(hiddenClientIps, statsExcludedOnlyIps, [])
            .ApplyEvictedFilter(evictedMode);

        var allTimeAgg = await allTimeQuery
            .ApplyClientFilters([], [], prefillRules)
            .GroupBy(d => 1)
            .Select(g => new
            {
                HitBytes = g.Sum(d => d.CacheHitBytes),
                MissBytes = g.Sum(d => d.CacheMissBytes)
            })
            .FirstOrDefaultAsync(cancellationToken);

        var totalHitBytes = allTimeAgg?.HitBytes ?? 0;
        var totalMissBytes = allTimeAgg?.MissBytes ?? 0;
        var totalServed = totalHitBytes + totalMissBytes;
        var cacheHitRatio = totalServed > 0 ? (totalHitBytes * 100.0) / totalServed : 0;
        var totalAddedToCache = prefillRules.Count > 0
            ? await allTimeQuery.SumAsync(d => d.CacheMissBytes, cancellationToken)
            : totalMissBytes;

        // Service breakdown (also provides top service - no separate query needed). It reads the
        // same rows as periodTotal, so the shares add up to 100% while a client is stats-excluded.
        List<ServiceBreakdownItem> serviceBreakdown = await ServiceBreakdownMerger.QueryMergedAsync(periodQuery, periodTotal, cancellationToken);

        var topServiceName = serviceBreakdown.FirstOrDefault()?.Service ?? "N/A";

        var periodLabel = DashboardPeriod.Label(cutoffTime, endDateTime);
        var current = _readActivity();

        return new DashboardStatsResponse
        {
            TotalBandwidthSaved = totalHitBytes,
            TotalAddedToCache = totalAddedToCache,
            TotalServed = totalServed,
            CacheHitRatio = cacheHitRatio,
            ActiveDownloads = current.GameSpeeds.Count,
            ActiveClients = current.ClientSpeeds.Count,
            ActivityStreamId = current.StreamId,
            ActivityRevision = current.Revision,
            UniqueClients = uniqueClientsCount,
            TopService = topServiceName,
            PrefillSeparated = prefillRules.Count > 0,
            Period = new DashboardPeriodStats
            {
                Duration = periodLabel,
                Since = cutoffTime,
                BandwidthSaved = periodHitBytes,
                AddedToCache = periodAddedToCache,
                TotalServed = periodTotal,
                HitRatio = periodHitRatio,
                Downloads = periodDownloadCount
            },
            ServiceBreakdown = serviceBreakdown,
            LastUpdated = DateTime.UtcNow
        };
    }

    /// <summary>
    /// How many game groups the recent section carries. The rows are grouped before they are
    /// capped, so one game producing hundreds of downloads can no longer crowd every other game
    /// out of the section.
    /// </summary>
    private const int RecentGameGroupLimit = 100;

    /// <summary>
    /// How many member ids one group carries, newest first. The aggregate covers the whole range,
    /// so a group standing for weeks of Windows Update traffic would otherwise carry an id per
    /// row. Five hundred is what the batch event route answers in one call
    /// (<c>POST downloads/batch-download-events</c>), so a group never offers more ids than the
    /// request that consumes them can ask about at once. A badge on a member older than the newest
    /// five hundred does not resolve.
    /// </summary>
    private const int RecentGroupDownloadIdLimit = 500;

    /// <summary>
    /// How many of the range's newest rows are read to decide which games the section lists. They
    /// come back in StartTimeUtc order, which is indexed, so this is what keeps the cost of the
    /// unbounded view flat: without it the aggregate scanned the whole table, which measured 4.2
    /// seconds over ten million rows and returned 415,720 rows to draw a panel of a hundred games.
    /// <para>
    /// It bounds the list of games and no figure on it. Every game this slice names is then totaled
    /// over the reader's whole range, so a count is the game's real count however old its downloads
    /// are. A game is missing from the list only when the newest rows this many hold fewer than
    /// <see cref="RecentGameGroupLimit"/> games, which takes one game to have written thousands of
    /// rows more recently than every other, and a game with no recent row is not a recent game.
    /// </para>
    /// </summary>
    private const int RecentGamePickRowLimit = 20000;

    /// <summary>
    /// How long a finished row keeps riding the raw array beside the active ones. A live preview
    /// retires when the row behind it comes back finished, so a row that simply vanished from the
    /// feed on the poll after it completed would leave its preview on screen until the client's
    /// own sticky timeout. This tail is twice that timeout, so a late poll still sees the row.
    /// </summary>
    private static readonly TimeSpan _recentFinishedTail = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The downloads the dashboard's own surfaces are allowed to see. Composed from
    /// <see cref="DownloadQueryExtensions"/> so the totals, the filter options and the recent
    /// slice can never disagree about which rows exist. Rows tagged to app 0 are dropped on the
    /// live view only, the way the download list itself has always treated them. The evicted
    /// filter runs on both arms, matching the client and service cards drawn beside these figures,
    /// which have always applied it whatever the range.
    /// </summary>
    private static IQueryable<Download> BuildVisibleDownloadsQuery(
        AppDbContext context,
        long? startTime, long? endTime,
        List<long> eventIdList,
        List<string> hiddenClientIps, string evictedMode, List<ClientExclusionRule> hiddenPrefillRules)
    {
        var query = context.Downloads.AsNoTracking()
            .ApplyClientFilters(hiddenClientIps, [], hiddenPrefillRules)
            .ApplyEmptySessionFilter()
            .ApplyEventFilter(eventIdList, context.Events)
            .ApplyTimeRange(startTime, endTime);

        var isLive = !startTime.HasValue && !endTime.HasValue && eventIdList.Count == 0;
        if (isLive)
        {
            query = query.Where(d => !d.SteamAppId.HasValue || d.SteamAppId.Value != 0);
        }

        return query.ApplyEvictedFilter(evictedMode);
    }

    /// <summary>
    /// Narrows a downloads query to the service and the clients the reader picked. The service
    /// arrives as the folded key the dropdown shows, so an xbox selection is expanded back into
    /// every raw value behind it - LINQ cannot translate the fold itself. The client value is a
    /// comma-separated list because a dropdown entry can stand for a client group, which is several
    /// addresses; a single address is that list with one member.
    /// </summary>
    private static IQueryable<Download> ApplyDownloadFilters(IQueryable<Download> query, string? service, string? client)
    {
        if (!string.IsNullOrEmpty(service) && service != "all")
        {
            if (ServiceBreakdownMerger.NormalizeXboxService(service) == "xbox")
            {
                var xboxServiceNames = ServiceBreakdownMerger.XboxRawServiceNames;
                query = query.Where(d => xboxServiceNames.Contains(d.Service));
            }
            else
            {
                query = query.Where(d => d.Service == service);
            }
        }

        if (!string.IsNullOrEmpty(client) && client != "all")
        {
            var clientIps = client.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            query = query.Where(d => clientIps.Contains(d.ClientIp));
        }

        return query;
    }

    private async Task<object> GetDownloadTotalsAsync(
        long? startTime, long? endTime,
        List<long> eventIdList,
        List<string> hiddenClientIps, string evictedMode, List<ClientExclusionRule> hiddenPrefillRules, CancellationToken cancellationToken)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await QueryDownloadTotalsAsync(
            BuildVisibleDownloadsQuery(context, startTime, endTime, eventIdList, hiddenClientIps, evictedMode, hiddenPrefillRules),
            cancellationToken);
    }

    private async Task<object> GetFilteredDownloadTotalsAsync(
        long? startTime, long? endTime,
        List<long> eventIdList,
        List<string> hiddenClientIps, string evictedMode, List<ClientExclusionRule> hiddenPrefillRules,
        string? service, string? client, CancellationToken cancellationToken)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await QueryDownloadTotalsAsync(
            ApplyDownloadFilters(
                BuildVisibleDownloadsQuery(context, startTime, endTime, eventIdList, hiddenClientIps, evictedMode, hiddenPrefillRules),
                service, client),
            cancellationToken);
    }

    /// <summary>
    /// Bytes and rows in ONE round trip, the same grouping the period totals use. TotalBytes is
    /// computed off the entity with no column behind it, so the sum names the two stored columns.
    /// Shared by the filtered and unfiltered passes so the two can only ever differ by the filters.
    /// </summary>
    private static async Task<DownloadTotals> QueryDownloadTotalsAsync(IQueryable<Download> query, CancellationToken cancellationToken)
    {
        var totals = await query
            .GroupBy(d => 1)
            .Select(g => new
            {
                HitBytes = g.Sum(d => d.CacheHitBytes),
                MissBytes = g.Sum(d => d.CacheMissBytes),
                Count = g.Count()
            })
            .FirstOrDefaultAsync(cancellationToken);

        return new DownloadTotals
        {
            CacheHitBytes = totals?.HitBytes ?? 0,
            CacheMissBytes = totals?.MissBytes ?? 0,
            Count = totals?.Count ?? 0
        };
    }

    private async Task<object> GetServiceOptionsAsync(
        long? startTime, long? endTime,
        List<long> eventIdList,
        List<string> hiddenClientIps, string evictedMode, List<ClientExclusionRule> hiddenPrefillRules, CancellationToken cancellationToken)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var query = BuildVisibleDownloadsQuery(context, startTime, endTime, eventIdList, hiddenClientIps, evictedMode, hiddenPrefillRules);

        // Unlike the service breakdown this keeps localhost and ip-address. Neither names a service
        // that files on disk can be attributed to, but both are still values a reader filters by,
        // and dropping them here would take two entries out of the dropdown.
        return await query
            .GroupBy(d => d.Service)
            .Select(g => new ServiceFilterOption
            {
                Service = g.Key,
                HasLargeFiles = g.Max(d => d.CacheHitBytes + d.CacheMissBytes) > 1024 * 1024
            })
            .ToListAsync(cancellationToken);
    }

    private async Task<object> GetClientOptionsAsync(
        long? startTime, long? endTime,
        List<long> eventIdList,
        List<string> hiddenClientIps, string evictedMode, List<ClientExclusionRule> hiddenPrefillRules, CancellationToken cancellationToken)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var query = BuildVisibleDownloadsQuery(context, startTime, endTime, eventIdList, hiddenClientIps, evictedMode, hiddenPrefillRules);

        return await query.Select(d => d.ClientIp).Distinct().ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The recent-activity section: the newest games, grouped here rather than in the browser, and
    /// beside them the raw rows the live previews reconcile against. Every active row is carried
    /// whatever its age: a prefill that has been running for hours is old and still running, and
    /// it is that row's advancing byte count which retires the preview sitting beside it, so an
    /// age-bounded array would leave that preview on screen for good.
    /// </summary>
    private async Task<object> GetRecentDownloadsAsync(
        long? startTime, long? endTime,
        List<long> eventIdList,
        List<string> hiddenClientIps, string evictedMode, List<ClientExclusionRule> hiddenPrefillRules,
        string? service, string? client, CancellationToken cancellationToken)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var query = ApplyDownloadFilters(
            BuildVisibleDownloadsQuery(context, startTime, endTime, eventIdList, hiddenClientIps, evictedMode, hiddenPrefillRules),
            service, client);

        var showClean = evictedMode == EvictedDataMode.ShowClean.ToWireString();

        // Which games the section lists, decided over a bounded slice of the range's newest rows.
        // These rows carry no sums: the slice answers ordering, and a slice of newest rows cannot
        // total a game whose older downloads fall outside it. So this fold is read for its keys and
        // its LastSeen alone, and the groups the reader sees are built from the second pass below.
        List<DashboardGroupRow> pickRows = await BuildRecentPickQuery(query).ToListAsync(cancellationToken);
        var pickIdentities = pickRows.Select(GroupMemberKey.Of).ToList();
        await GameNameResolver.ResolveAsync(context, pickRows, cancellationToken);

        var pickGroups = new Dictionary<string, DashboardGameGroup>(StringComparer.Ordinal);
        var pickIdentitiesByKey = new Dictionary<string, HashSet<GroupMemberKey>>(StringComparer.Ordinal);
        foreach (var (row, identity) in pickRows.Zip(pickIdentities))
        {
            FoldIntoGameGroups(pickGroups, pickIdentitiesByKey, row, identity, showClean);
        }

        var listedGroups = pickGroups.Values
            .OrderByDescending(g => g.LastSeen)
            .Take(RecentGameGroupLimit)
            .ToList();
        var listedKeys = listedGroups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);

        var finishedCutoff = DateTime.UtcNow - _recentFinishedTail;
        var rows = await query
            .Where(d => d.IsActive || d.EndTimeUtc >= finishedCutoff)
            .OrderByDescending(d => d.StartTimeUtc)
            .ToListAsync(cancellationToken);

        if (showClean)
        {
            foreach (var d in rows) d.IsEvicted = false;
        }

        // The resolver writes a name onto a row that has none, so the stored identity is read off
        // both sets first. That identity is what the aggregate grouped on and what the member ids
        // are fetched by, and neither is the resolved name.
        var activeIdentities = rows.Where(d => d.IsActive).Select(GroupMemberKey.Of).ToList();

        // A Steam depot that was not in the mapping table when a download was ingested leaves that
        // row carrying a depot id and no app id, and the backfill fills it in later. So one game's
        // history is routinely stored under two identities, and they only become one game after the
        // resolver runs, which is after the query. The depots each listed game's app owns are read
        // here so the filter below reaches both halves.
        var listedAppIds = listedGroups
            .Where(g => g.SteamAppId is > 0)
            .Select(g => g.SteamAppId!.Value)
            .Distinct()
            .ToList();
        List<SteamDepotMapping> ownedDepots = listedAppIds.Count == 0
            ? []
            : await context.SteamDepotMappings.AsNoTracking()
                .Where(m => m.IsOwner && listedAppIds.Contains(m.AppId))
                .ToListAsync(cancellationToken);

        // The active rows join the games the slice listed, because an active game is appended to
        // the section however old it is and the group it is appended as comes from the aggregate.
        // A prefill that has been running for days has no row in the newest slice, so without this
        // the aggregate would hold nothing for it.
        var listedIdentities = listedKeys
            .SelectMany(key => pickIdentitiesByKey[key])
            .Concat(activeIdentities)
            .Concat(ExpandListedIdentities(listedGroups, pickIdentitiesByKey, ownedDepots))
            .Distinct()
            .ToList();

        // One aggregate pass over the range exactly as the reader chose it, narrowed to the games
        // above. The key is the identity the ingestion already wrote onto the row, so every member
        // of a game reaches the same group whatever its age and the totals are the game's real
        // totals over that range. Narrowing to a hundred games is what makes the pass affordable
        // where grouping the whole table was not.
        List<DashboardGroupRow> groupRows = listedIdentities.Count == 0
            ? []
            : await BuildRecentGroupedQuery(ApplyIdentityFilter(query, listedIdentities)).ToListAsync(cancellationToken);

        var groupIdentities = groupRows.Select(GroupMemberKey.Of).ToList();
        // The resolver writes a name into every row it fills, so which aggregate rows stored a
        // title is read before it runs.
        var storedTitleRows = groupRows.Where(r => !string.IsNullOrEmpty(r.GameName)).ToHashSet();

        // One resolve pass: the aggregate rows need names for the fold key and the raw rows carry
        // theirs to the browser.
        await GameNameResolver.ResolveAsync(context, [.. groupRows, .. rows], cancellationToken);

        var groupsByKey = new Dictionary<string, DashboardGameGroup>(StringComparer.Ordinal);
        // Held as a set because one game can arrive under several identities, and reading one
        // identity twice would list its members twice.
        var identitiesByKey = new Dictionary<string, HashSet<GroupMemberKey>>(StringComparer.Ordinal);
        var keyByIdentity = new Dictionary<GroupMemberKey, string>();
        foreach (var (row, identity) in groupRows.Zip(groupIdentities))
        {
            keyByIdentity[identity] = FoldIntoGameGroups(groupsByKey, identitiesByKey, row, identity, showClean);
        }

        // One game's rows can carry several titles (a catalog rename, or two depots of one app named
        // differently), and the fold kept whichever row came first. The game shows the greatest stored
        // title, and the greatest resolved one only when no row stored any, the same rule as the
        // orphaned-download list.
        foreach (var titleRows in groupRows.Zip(groupIdentities).GroupBy(pair => keyByIdentity[pair.Second]))
        {
            var group = groupsByKey[titleRows.Key];
            if (!group.HasRealGameName) continue;
            var stored = titleRows.Where(pair => storedTitleRows.Contains(pair.First)).ToList();
            var title = (stored.Count > 0 ? stored : titleRows.ToList())
                .Select(pair => pair.First.GameName!)
                .Max(StringComparer.Ordinal)!;
            group.Name = title;
            group.GameName = title;
        }

        // The filter above admits rows of identities outside the listed games, because it matches
        // one column list at a time rather than whole identities. Those fold into games of their
        // own, and a game the slice did not list is dropped here rather than allowed to displace
        // one it did.
        var groups = groupsByKey.Values
            .Where(g => listedKeys.Contains(g.Id))
            .OrderByDescending(g => g.LastSeen)
            .ToList();

        // An active game whose newest download is older than the newest hundred still belongs on
        // the panel, so it is carried in here rather than left out for being older than they are.
        // The aggregate above already holds its whole group, active rows included, so the group
        // joins the list as it stands and its count is the range total like every other row's. The
        // sort below then places it among the running games rather than at the end. A row inserted
        // between the two reads is not in the aggregate yet and waits for the next poll.
        var carriedKeys = new HashSet<string>(groups.Select(g => g.Id), StringComparer.Ordinal);
        foreach (var identity in activeIdentities)
        {
            if (!keyByIdentity.TryGetValue(identity, out var key)) continue;
            if (!carriedKeys.Add(key)) continue;
            groups.Add(groupsByKey[key]);
        }

        // Running games hold a block at the top, ordered by when each started. Sorted after the
        // append above so a running game older than the newest hundred joins that block instead of
        // trailing the list. A running game's newest start keeps advancing while it downloads, which
        // is what walked it up the panel a row at a time; its earliest start does not move, so the
        // row keeps one slot until it finishes. Finished games all take MaxValue here, so their own
        // order is left to LastSeen exactly as before.
        groups = groups
            .OrderBy(g => g.IsActive ? 0 : 1)
            .ThenBy(g => g.IsActive ? g.FirstSeen : DateTime.MaxValue)
            .ThenByDescending(g => g.LastSeen)
            .ToList();

        // The derived fields are stored rather than computed on read, because the browser's type
        // is checked against the properties this class declares and a computed one is not one.
        foreach (var group in groups)
        {
            group.TotalBytes = group.CacheHitBytes + group.CacheMissBytes;
            // A group of zero-byte rows is the metadata traffic the views draw differently.
            group.Type = group.TotalBytes > 0 ? "content" : "metadata";
            group.IsEvicted = group.EvictedCount == group.Count;
            group.IsPartiallyEvicted = group.EvictedCount > 0 && group.EvictedCount < group.Count;
        }

        await FillGroupDownloadIdsAsync(query, groups, identitiesByKey, cancellationToken);

        // Projected onto the narrower row here rather than serialized as entities: LastUrl sits on
        // every row and no client reads it.
        var wireRows = rows.Select(d => new DashboardDownloadRow
        {
            Id = d.Id,
            Service = d.Service,
            ClientIp = d.ClientIp,
            StartTimeUtc = d.StartTimeUtc,
            EndTimeUtc = d.EndTimeUtc,
            CacheHitBytes = d.CacheHitBytes,
            CacheMissBytes = d.CacheMissBytes,
            IsActive = d.IsActive,
            IsEvicted = d.IsEvicted,
            SteamAppId = d.SteamAppId,
            GameName = d.GameName,
            GameImageUrl = d.GameImageUrl,
            DepotId = d.DepotId,
            EpicAppId = d.EpicAppId,
            XboxAppId = d.XboxAppId,
            BattleNetAppId = d.BattleNetAppId,
            RiotAppId = d.RiotAppId,
            Datasource = d.Datasource,
            DurationSeconds = d.DurationSeconds
        }).ToList();

        return new { groups, rows = wireRows };
    }

    /// <summary>
    /// The identities behind the latest-ending <see cref="RecentGamePickRowLimit"/> rows of the
    /// range. It says which games the section lists and in what order, and nothing else: the rows
    /// carry the identity columns and latest activity of each, and no sums, because a slice cannot
    /// total a game whose older downloads fall outside it.
    /// <para>
    /// The slice uses end time, so a long download that finished recently is included however long
    /// ago it began. The later SQL ordering by last start only feeds the fold; the visible list uses
    /// the group's last-seen value, which the fold derives from the latest end.
    /// </para>
    /// </summary>
    private static IQueryable<DashboardGroupRow> BuildRecentPickQuery(IQueryable<Download> query)
    {
        return query
            .OrderByDescending(d => d.EndTimeUtc)
            .Take(RecentGamePickRowLimit)
            .GroupBy(d => new
            {
                d.SteamAppId,
                d.DepotId,
                d.EpicAppId,
                d.XboxAppId,
                d.BattleNetAppId,
                d.RiotAppId,
                d.Service,
                d.ClientIp
            })
            .Select(g => new DashboardGroupRow
            {
                SteamAppId = g.Key.SteamAppId,
                GameName = g.Max(d => d.GameName),
                DepotId = g.Key.DepotId,
                EpicAppId = g.Key.EpicAppId,
                XboxAppId = g.Key.XboxAppId,
                BattleNetAppId = g.Key.BattleNetAppId,
                RiotAppId = g.Key.RiotAppId,
                Service = g.Key.Service,
                ClientIp = g.Key.ClientIp,
                LastStartTimeUtc = g.Max(d => d.StartTimeUtc),
                LastEndTimeUtc = g.Max(d => d.EndTimeUtc > d.StartTimeUtc ? d.EndTimeUtc : d.StartTimeUtc),
                FirstStartTimeUtc = g.Min(d => d.StartTimeUtc),
                ActiveCount = g.Sum(d => d.IsActive ? 1 : 0)
            })
            .OrderByDescending(r => r.LastStartTimeUtc);
    }

    /// <summary>
    /// The identities a listed game's rows can also be stored under, so a game whose history is
    /// split across two of them is read whole. A Steam row ingested before its depot was mapped
    /// carries the depot id alone; the same game's later rows carry the app id, and the backfill
    /// eventually rewrites the earlier ones. Whichever half the newest slice happened to see, the
    /// other half is stored under an identity the slice never named.
    /// <para>
    /// So each listed game contributes its resolved app id and every depot that app owns. The app
    /// id reaches the rows stored with it and the depots reach the rows stored without it. Only the
    /// read widens: a depot with more than one owner brings rows of a game that is not listed, and
    /// those fold into that game and are dropped, because the fold still picks the owner by
    /// <see cref="GameNameResolver"/>'s rule and this adds no second one.
    /// </para>
    /// <para>
    /// The columns each key does not carry are taken from an identity the game already has, so a
    /// key contributes one app id or one depot id to the filter and nothing else.
    /// </para>
    /// </summary>
    private static List<GroupMemberKey> ExpandListedIdentities(
        List<DashboardGameGroup> listedGroups,
        Dictionary<string, HashSet<GroupMemberKey>> identitiesByKey,
        List<SteamDepotMapping> ownedDepots)
    {
        var expanded = new List<GroupMemberKey>();
        foreach (var group in listedGroups)
        {
            if (group.SteamAppId is not > 0) continue;
            if (!identitiesByKey.TryGetValue(group.Id, out var identities)) continue;

            var identity = identities.First();
            expanded.Add(identity with { SteamAppId = group.SteamAppId, DepotId = null });
            foreach (var mapping in ownedDepots)
            {
                if (mapping.AppId != group.SteamAppId.Value) continue;
                expanded.Add(identity with { SteamAppId = null, DepotId = mapping.DepotId });
            }
        }

        return expanded;
    }

    /// <summary>
    /// Narrows a downloads query to the rows of a set of identities. The filter is one list per
    /// identity column rather than one term per identity, which keeps it to a single indexed pass;
    /// it is therefore over-broad, and both callers match the whole identity again afterwards. The
    /// last arm is the rows that carry no store key, told apart by their service alone. Every row
    /// of an identity in the set matches at least one arm, so no group is computed over a partial
    /// set.
    /// </summary>
    private static IQueryable<Download> ApplyIdentityFilter(
        IQueryable<Download> query,
        IReadOnlyCollection<GroupMemberKey> identities)
    {
        var appIds = identities.Where(k => k.SteamAppId.HasValue).Select(k => k.SteamAppId!.Value).Distinct().ToList();
        var depotIds = identities.Where(k => k.DepotId.HasValue).Select(k => k.DepotId!.Value).Distinct().ToList();
        var epicAppIds = identities.Where(k => k.EpicAppId != null).Select(k => k.EpicAppId!).Distinct().ToList();
        var xboxProductIds = identities.Where(k => k.XboxAppId != null).Select(k => k.XboxAppId!).Distinct().ToList();
        var battleNetCodes = identities.Where(k => k.BattleNetAppId != null).Select(k => k.BattleNetAppId!).Distinct().ToList();
        var riotPatchlines = identities.Where(k => k.RiotAppId != null).Select(k => k.RiotAppId!).Distinct().ToList();
        var services = identities.Select(k => k.Service).Distinct().ToList();

        return query.Where(d => (d.SteamAppId != null && appIds.Contains(d.SteamAppId.Value))
                             || (d.DepotId != null && depotIds.Contains(d.DepotId.Value))
                             || (d.EpicAppId != null && epicAppIds.Contains(d.EpicAppId))
                             || (d.XboxAppId != null && xboxProductIds.Contains(d.XboxAppId))
                             || (d.BattleNetAppId != null && battleNetCodes.Contains(d.BattleNetAppId))
                             || (d.RiotAppId != null && riotPatchlines.Contains(d.RiotAppId))
                             || (d.SteamAppId == null && d.DepotId == null
                                 && d.EpicAppId == null && d.XboxAppId == null
                                 && d.BattleNetAppId == null && d.RiotAppId == null
                                 && services.Contains(d.Service)));
    }

    /// <summary>
    /// Aggregates the visible downloads per identity and client, so only group-level scalars cross
    /// the database boundary. The identity columns are the store keys the ingestion writes at
    /// insert: a Steam row whose depot was mapped carries SteamAppId, one whose depot was not
    /// carries DepotId, an Epic row carries EpicAppId, an Xbox row carries XboxAppId, a
    /// Blizzard row BattleNetAppId, a Riot row RiotAppId, and a row with none of them is
    /// told by its service. The title is not one of them: one key's rows can carry several
    /// stored titles, so the group carries one of them for display. Every row therefore lands in
    /// exactly one group and every group folds into exactly one game, so one pass over the range
    /// yields the game's real totals with no window to fall outside of.
    /// </summary>
    private static IQueryable<DashboardGroupRow> BuildRecentGroupedQuery(IQueryable<Download> query)
    {
        return query
            .GroupBy(d => new
            {
                d.SteamAppId,
                d.DepotId,
                d.EpicAppId,
                d.XboxAppId,
                d.BattleNetAppId,
                d.RiotAppId,
                d.Service,
                d.ClientIp
            })
            .Select(g => new DashboardGroupRow
            {
                SteamAppId = g.Key.SteamAppId,
                GameName = g.Max(d => d.GameName),
                DepotId = g.Key.DepotId,
                EpicAppId = g.Key.EpicAppId,
                XboxAppId = g.Key.XboxAppId,
                BattleNetAppId = g.Key.BattleNetAppId,
                RiotAppId = g.Key.RiotAppId,
                Service = g.Key.Service,
                ClientIp = g.Key.ClientIp,
                CacheHitBytes = g.Sum(d => d.CacheHitBytes),
                CacheMissBytes = g.Sum(d => d.CacheMissBytes),
                LastStartTimeUtc = g.Max(d => d.StartTimeUtc),
                LastEndTimeUtc = g.Max(d => d.EndTimeUtc > d.StartTimeUtc ? d.EndTimeUtc : d.StartTimeUtc),
                FirstStartTimeUtc = g.Min(d => d.StartTimeUtc),
                RequestCount = g.Count(),
                EvictedCount = g.Sum(d => d.IsEvicted ? 1 : 0),
                ActiveCount = g.Sum(d => d.IsActive ? 1 : 0)
            })
            .OrderByDescending(r => r.LastStartTimeUtc);
    }

    /// <summary>
    /// Folds one identity-and-client aggregate into the game it belongs to, minting the group the
    /// first time that game is seen. A row whose resolved name does not name a game lands in its
    /// service's bucket instead, which is the rule the panel applied while it did this grouping
    /// itself. ShowClean drops the evicted tally so the group's flags stay clear, matching what
    /// the raw rows get in that mode. The identity arrives separately because the resolver has
    /// already overwritten the row's own name by the time the fold runs. Returns the group key it
    /// folded into, which is how the caller finds the group an active row belongs to.
    /// </summary>
    private static string FoldIntoGameGroups(
        Dictionary<string, DashboardGameGroup> groups,
        Dictionary<string, HashSet<GroupMemberKey>> identitiesByKey,
        DashboardGroupRow row,
        GroupMemberKey identity,
        bool showClean)
    {
        var foldedService = ServiceBreakdownMerger.NormalizeXboxService(row.Service);
        var gameKey = row.BattleNetAppId ?? row.RiotAppId ?? row.XboxAppId;
        var isGame = !string.IsNullOrWhiteSpace(row.GameName)
            && DownloadsController.IsRealGameName(row.GameName!, row.Service)
            && (row.SteamAppId is > 0 || !string.IsNullOrEmpty(row.EpicAppId) || gameKey != null);

        string key;
        string name;
        if (isGame)
        {
            // A game is keyed on its own key, never its title: two editions, or two stores, that
            // share a title are separate games with separate files. A named row with no key falls
            // to its service bucket below.
            key = row.SteamAppId is > 0
                ? $"game-appid-{row.SteamAppId}"
                : !string.IsNullOrEmpty(row.EpicAppId)
                    ? $"game-epic-{row.EpicAppId}"
                    : $"game-{foldedService.ToLowerInvariant()}-{gameKey}";
            name = row.GameName!;
        }
        else
        {
            // The folded service itself, not a title. The bucket's label is written in the
            // reader's language from the locale files, so a title rendered here in English would
            // reach a reader who does not read English and no gate would notice.
            key = $"service-{foldedService.ToLowerInvariant()}";
            name = foldedService;
        }

        if (!groups.TryGetValue(key, out var group))
        {
            group = new DashboardGameGroup
            {
                Id = key,
                Name = name,
                Service = foldedService,
                HasRealGameName = isGame,
                SteamAppId = isGame ? row.SteamAppId : null,
                EpicAppId = isGame ? row.EpicAppId : null,
                BattleNetAppId = isGame ? row.BattleNetAppId : null,
                RiotAppId = isGame ? row.RiotAppId : null,
                XboxAppId = isGame ? row.XboxAppId : null,
                GameName = isGame ? row.GameName : null
            };
            groups[key] = group;
        }

        group.CacheHitBytes += row.CacheHitBytes;
        group.CacheMissBytes += row.CacheMissBytes;
        group.Count += row.RequestCount;
        if (!showClean)
        {
            group.EvictedCount += row.EvictedCount;
        }
        if (row.LastEndTimeUtc > group.LastSeen)
        {
            group.LastSeen = row.LastEndTimeUtc;
        }
        group.IsActive |= row.ActiveCount > 0;
        if (row.FirstStartTimeUtc < group.FirstSeen)
        {
            group.FirstSeen = row.FirstStartTimeUtc;
        }
        group.ClientIps.Add(row.ClientIp);

        if (!identitiesByKey.TryGetValue(key, out var identities))
        {
            identities = [];
            identitiesByKey[key] = identities;
        }
        identities.Add(identity);

        return key;
    }

    /// <summary>
    /// Member ids for the groups that survived the cap, read in a second query the way the retro
    /// page fills its own. They are left off the aggregate deliberately: reading them there costs
    /// one row per member over every group the pass touched rather than only the ones being sent.
    /// The database hands back the newest <see cref="RecentGroupDownloadIdLimit"/> of each identity
    /// separately, so no group's ids can be crowded out by a louder one. A group standing for
    /// several identities is then trimmed here, newest first, to that same limit or to its own
    /// count if that is smaller, so the id list can never be longer than the count drawn beside it.
    /// </summary>
    private static async Task FillGroupDownloadIdsAsync(
        IQueryable<Download> query,
        List<DashboardGameGroup> groups,
        Dictionary<string, HashSet<GroupMemberKey>> identitiesByKey,
        CancellationToken cancellationToken)
    {
        var groupsByIdentity = new Dictionary<GroupMemberKey, DashboardGameGroup>();
        foreach (var group in groups)
        {
            if (!identitiesByKey.TryGetValue(group.Id, out var identities)) continue;
            foreach (var identity in identities) groupsByIdentity[identity] = group;
        }
        if (groupsByIdentity.Count == 0) return;

        var identityRows = await BuildGroupMemberQuery(
                query, groupsByIdentity.Keys, RecentGroupDownloadIdLimit)
            .ToListAsync(cancellationToken);

        // Each identity's window arrives newest first, but a group can stand for several of them
        // and the query does not interleave them, so they are merged by start time before the trim
        // below drops anything.
        var members = new List<(GroupMemberKey Identity, long Id, DateTime StartTimeUtc)>();
        foreach (var row in identityRows)
        {
            var identity = new GroupMemberKey(
                row.SteamAppId, row.DepotId,
                row.EpicAppId, row.XboxAppId, row.BattleNetAppId, row.RiotAppId,
                row.Service, row.ClientIp);
            foreach (var member in row.Members)
            {
                members.Add((identity, member.Id, member.StartTimeUtc));
            }
        }

        foreach (var member in members.OrderByDescending(m => m.StartTimeUtc))
        {
            if (!groupsByIdentity.TryGetValue(member.Identity, out var group)) continue;
            if (group.DownloadIds.Count >= Math.Min(RecentGroupDownloadIdLimit, group.Count)) continue;
            group.DownloadIds.Add(member.Id);
        }
    }

    /// <summary>
    /// The newest rows of every identity in the set, at most <paramref name="perGroupLimit"/> each.
    /// The limit is per identity rather than over the whole read, because a shared budget lets one
    /// loud game take the newest rows and leaves a quiet one beside it with none of its own.
    /// <para>
    /// The filter is <see cref="ApplyIdentityFilter"/> narrowed further to the client addresses in
    /// the set, since a member id is only ever read for an identity that names one. Both are
    /// over-broad, with the exact match done by the caller in memory.
    /// </para>
    /// <para>
    /// LINQ has no window operator. Grouping on the identity and taking the newest rows inside the
    /// group is the shape the provider turns into ROW_NUMBER OVER (PARTITION BY the identity), and
    /// it is the only shape found that both the database provider and the in-memory one used by
    /// the seeded tests accept. A rewrite that loses the partition goes back to a shared budget.
    /// </para>
    /// </summary>
    private static IQueryable<IdentityMembers> BuildGroupMemberQuery(
        IQueryable<Download> query,
        IReadOnlyCollection<GroupMemberKey> identities,
        int perGroupLimit)
    {
        var clientIps = identities.Select(k => k.ClientIp).Distinct().ToList();

        return ApplyIdentityFilter(query, identities)
            .Where(d => clientIps.Contains(d.ClientIp))
            .GroupBy(d => new
            {
                d.SteamAppId,
                d.DepotId,
                d.EpicAppId,
                d.XboxAppId,
                d.BattleNetAppId,
                d.RiotAppId,
                d.Service,
                d.ClientIp
            })
            .Select(g => new IdentityMembers
            {
                SteamAppId = g.Key.SteamAppId,
                DepotId = g.Key.DepotId,
                EpicAppId = g.Key.EpicAppId,
                XboxAppId = g.Key.XboxAppId,
                BattleNetAppId = g.Key.BattleNetAppId,
                RiotAppId = g.Key.RiotAppId,
                Service = g.Key.Service,
                ClientIp = g.Key.ClientIp,
                Members = g.OrderByDescending(d => d.StartTimeUtc)
                    .Take(perGroupLimit)
                    .Select(d => new GroupMemberRow(d.Id, d.StartTimeUtc))
                    .ToList()
            });
    }

    /// <summary>
    /// One identity and the newest of its rows, carrying the identity columns so the caller can
    /// match it back to the group it belongs to.
    /// </summary>
    internal sealed class IdentityMembers
    {
        public long? SteamAppId { get; init; }
        public long? DepotId { get; init; }
        public string? EpicAppId { get; init; }
        public string? XboxAppId { get; init; }
        public string? BattleNetAppId { get; init; }
        public string? RiotAppId { get; init; }
        public string Service { get; init; } = string.Empty;
        public string ClientIp { get; init; } = string.Empty;
        public List<GroupMemberRow> Members { get; init; } = [];
    }

    /// <summary>
    /// One member the ids are read from. The start time rides along so the ids stay newest first
    /// when a group stands for more than one identity and their windows have to be interleaved.
    /// </summary>
    internal sealed record GroupMemberRow(long Id, DateTime StartTimeUtc);

    /// <summary>
    /// The stored identity of one aggregate row: the store keys the ingestion wrote and the client
    /// that pulled it, never the title. It is read before <see cref="GameNameResolver"/> runs,
    /// because the resolver writes an app id onto a row stored under its depot alone and the member
    /// ids are fetched by what is stored. Resolution and the fold that follows it read nothing but
    /// these columns and the group's title, so one identity always reaches exactly one group. That
    /// is what lets the member ids be looked up by it.
    /// </summary>
    internal sealed record GroupMemberKey(
        long? SteamAppId,
        long? DepotId,
        string? EpicAppId,
        string? XboxAppId,
        string? BattleNetAppId,
        string? RiotAppId,
        string Service,
        string ClientIp)
    {
        public static GroupMemberKey Of(DashboardGroupRow row) => new(
            row.SteamAppId, row.DepotId,
            row.EpicAppId, row.XboxAppId, row.BattleNetAppId, row.RiotAppId,
            row.Service, row.ClientIp);

        public static GroupMemberKey Of(Download row) => new(
            row.SteamAppId, row.DepotId,
            row.EpicAppId, row.XboxAppId, row.BattleNetAppId, row.RiotAppId,
            row.Service, row.ClientIp);
    }

    /// <summary>
    /// One game of the batch response's recent section, carrying what the panel's row draws and
    /// nothing it computes from members: the eviction flags, the distinct client addresses the
    /// dropdown narrows on, and the member ids the event badges are fetched with.
    /// </summary>
    internal sealed class DashboardGameGroup
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public string Service { get; init; } = string.Empty;
        public long TotalBytes { get; set; }
        public long CacheHitBytes { get; set; }
        public long CacheMissBytes { get; set; }
        public int Count { get; set; }
        public DateTime LastSeen { get; set; }
        /// <summary>True while any download behind this game is still running. Internal, so it stays
        /// off the wire: it orders the list here and the browser has no use for it, and this response
        /// is charged its serialized length against the dashboard cache.</summary>
        internal bool IsActive { get; set; }
        /// <summary>Earliest start behind this game, which is what orders the running block. It does
        /// not move while the game downloads, so the row keeps its slot until it finishes. Internal
        /// for the same reason as <see cref="IsActive"/>.</summary>
        internal DateTime FirstSeen { get; set; } = DateTime.MaxValue;
        public bool IsEvicted { get; set; }
        public bool IsPartiallyEvicted { get; set; }
        public bool HasRealGameName { get; init; }
        public long? SteamAppId { get; init; }
        public string? EpicAppId { get; init; }
        public string? BattleNetAppId { get; init; }
        public string? RiotAppId { get; init; }
        public string? XboxAppId { get; init; }
        public string? GameName { get; set; }
        public HashSet<string> ClientIps { get; } = new(StringComparer.Ordinal);
        public List<long> DownloadIds { get; } = [];

        /// <summary>
        /// Members that are evicted, counted while the group is folded. Internal rather than
        /// public so it stays off the wire: the two flags above are what the panel reads, and the
        /// browser's type declares every public member this class has.
        /// </summary>
        internal int EvictedCount { get; set; }
    }

    /// <summary>
    /// One row of the batch response's recent slice: <see cref="Download"/> minus the columns
    /// nothing on the wire reads. The computed members mirror the entity's.
    /// </summary>
    internal sealed class DashboardDownloadRow
    {
        public long Id { get; init; }
        public string Service { get; init; } = string.Empty;
        public string ClientIp { get; init; } = string.Empty;
        public DateTime StartTimeUtc { get; init; }
        public DateTime EndTimeUtc { get; init; }
        public long CacheHitBytes { get; init; }
        public long CacheMissBytes { get; init; }
        public bool IsActive { get; init; }
        public bool IsEvicted { get; init; }
        public long? SteamAppId { get; init; }
        public string? GameName { get; init; }
        public string? GameImageUrl { get; init; }
        public long? DepotId { get; init; }
        public string? EpicAppId { get; init; }
        public string? XboxAppId { get; init; }
        public string? BattleNetAppId { get; init; }
        public string? RiotAppId { get; init; }
        public string Datasource { get; init; } = string.Empty;
        public double? DurationSeconds { get; init; }

        public long TotalBytes => CacheHitBytes + CacheMissBytes;

        public double CacheHitPercent => TotalBytes > 0 ? (CacheHitBytes * 100.0) / TotalBytes : 0;

        public double AverageBytesPerSecond
        {
            get
            {
                var duration = DurationSeconds ?? (EndTimeUtc - StartTimeUtc).TotalSeconds;
                return duration > 0 ? TotalBytes / duration : 0;
            }
        }
    }

    private async Task<object> GetCachedDetectionAsync(long usedCacheSizeBytes, CancellationToken cancellationToken)
    {
        GameCacheDetectionService.DetectionOperationResponse? cachedResults = await _gameCacheDetectionService.GetCachedDetectionAsync(cancellationToken);
        var games = cachedResults?.Games ?? [];

        // A response carrying only the unmapped bucket has no detection rows behind it, so its
        // StartTime is the load time rather than a scan time. The Games on Disk card would print
        // that as the moment the last scan ran. The bucket belongs to the detection panel.
        if (cachedResults == null || (games.Count == 0 && (cachedResults.Services?.Count ?? 0) == 0))
        {
            return CachedDetectionResponseBuilder.BuildEmpty();
        }

        // Live usage is already fetched for this batch; reuse it so the games-on-disk
        // staleness flag reflects the same snapshot the rest of the response was built from.
        var detectionStale = await _cacheService.IsDetectionSummaryStaleAsync(usedCacheSizeBytes, cancellationToken);

        return CachedDetectionResponseBuilder.Build(
            games,
            cachedResults.Services,
            cachedResults.TotalServicesDetected,
            cachedResults.StartTime.AsUtc(),
            slimForDashboard: true,
            diskSummary: cachedResults.DiskSummary,
            summaryComputedAtUtc: cachedResults.SummaryComputedAtUtc,
            detectionStale: detectionStale);
    }

    // ───────────────────── New batch sub-queries (sparklines, hourly, cache snapshot) ─────────────────────

    private async Task<object> GetSparklineDataAsync(
        long? startTime, long? endTime,
        List<long> eventIdList,
        List<string> hiddenClientIps, string evictedMode,
        List<string> statsExcludedOnlyIps, List<ClientExclusionRule> prefillRules, CancellationToken cancellationToken)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var query = BuildBaseDownloadsQuery(context, hiddenClientIps, evictedMode);
        query = query.ApplyEventFilter(eventIdList, context.Events);

        DateTime? cutoffTime = null;
        DateTime? endDateTime = null;

        if (startTime.HasValue)
        {
            cutoffTime = startTime.Value.FromUnixSeconds();
            // Same overlap rule as the hourly section: a download still running at the cutoff
            // served part of its bytes inside the range. The start arm keeps unwritten ends.
            query = query.Where(d => d.EndTimeUtc >= cutoffTime || d.StartTimeUtc >= cutoffTime);
        }
        if (endTime.HasValue)
        {
            endDateTime = endTime.Value.FromUnixSeconds();
            query = query.Where(d => d.StartTimeUtc <= endDateTime);
        }

        var filteredQuery = query.ApplyClientFilters([], statsExcludedOnlyIps, []);

        // Rows, not a GROUP BY: spreading a download's bytes over the buckets it was active in
        // needs each row's own window, which no per-bucket aggregate carries.
        var spans = await filteredQuery
            .ApplyClientFilters([], [], prefillRules)
            .Select(d => new HourOfDayBuckets.Span(d.StartTimeUtc, d.EndTimeUtc, d.CacheHitBytes, d.CacheMissBytes))
            .ToListAsync(cancellationToken);

        // Added to cache keeps prefill rows, since a prefill still fills the cache. With no
        // prefill rule it reads the same rows, so the list is reused.
        var addedToCacheSpans = prefillRules.Count > 0
            ? await filteredQuery
                .Select(d => new HourOfDayBuckets.Span(d.StartTimeUtc, d.EndTimeUtc, d.CacheHitBytes, d.CacheMissBytes))
                .ToListAsync(cancellationToken)
            : spans;

        // The drawn extent: every download's active window clipped to the picked range. Width and
        // chart window both come from this, so a still-running download carries the series to its
        // last write instead of ending it at the moment it began. It is read from the Added to
        // cache rows, which hold every row the other series draw, so all four share one window.
        DateTime? firstDrawn = null;
        DateTime? lastDrawn = null;
        foreach (var span in addedToCacheSpans)
        {
            var start = span.StartUtc;
            var end = span.EndUtc > start ? span.EndUtc : start;
            var from = cutoffTime is { } lower && lower > start ? lower : start;
            var to = endDateTime is { } upper && upper < end ? upper : end;
            if (to < from)
            {
                continue;
            }
            if (firstDrawn is null || from < firstDrawn)
            {
                firstDrawn = from;
            }
            if (lastDrawn is null || to > lastDrawn)
            {
                lastDrawn = to;
            }
        }

        // Width comes from the stretch that actually has downloads, not only the picker. A live
        // view or a 7-day window that only contains one event day would otherwise stay on daily
        // buckets and collapse to a single point.
        double rangeHours = 999999;
        if (startTime.HasValue && endTime.HasValue)
        {
            rangeHours = (endTime.Value - startTime.Value) / 3600.0;
        }

        if (firstDrawn is not null && lastDrawn is not null)
        {
            var dataHours = Math.Max((lastDrawn.Value - firstDrawn.Value).TotalHours, 0);
            rangeHours = startTime.HasValue && endTime.HasValue
                ? Math.Min(rangeHours, dataHours)
                : dataHours;
        }

        var bucketMinutes = SparklineBuckets.ResolveMinutes(rangeHours);
        var present = SparklineBuckets.Spread(spans, bucketMinutes, cutoffTime, endDateTime);

        // The window comes from the rows the query returned, never from the picker: the width above
        // is already narrowed to those rows, and the two have to agree.
        DateTime windowStart;
        DateTime windowEnd;
        if (firstDrawn is not null && lastDrawn is not null)
        {
            (windowStart, windowEnd) = SparklineBuckets.CoveringWindow(firstDrawn.Value, lastDrawn.Value, bucketMinutes);
        }
        else
        {
            windowStart = DateTime.UtcNow;
            windowEnd = windowStart;
        }

        var bucketedData = SparklineBuckets.Fill(windowStart, windowEnd, bucketMinutes, present);
        var addedToCacheBuckets = prefillRules.Count > 0
            ? SparklineBuckets.Fill(windowStart, windowEnd, bucketMinutes,
                SparklineBuckets.Spread(addedToCacheSpans, bucketMinutes, cutoffTime, endDateTime))
            : bucketedData;

        var bandwidthSavedData = bucketedData.Select(d => (double)d.CacheHitBytes).ToList();
        var addedToCacheData = addedToCacheBuckets.Select(d => (double)d.CacheMissBytes).ToList();
        var totalServedData = bucketedData.Select(d => (double)(d.CacheHitBytes + d.CacheMissBytes)).ToList();
        var cacheHitRatioData = bucketedData.Select(d =>
        {
            var total = d.CacheHitBytes + d.CacheMissBytes;
            return total > 0 ? (d.CacheHitBytes * 100.0) / total : 0.0;
        }).ToList();
        // DateTimeOffset applies the host's local offset to anything not marked UTC, which shifts
        // the buckets Fill inserted away from the ones the query returned.
        var bucketStarts = bucketedData
            .Select(d => new DateTimeOffset(DateTime.SpecifyKind(d.Start, DateTimeKind.Utc)).ToUnixTimeSeconds())
            .ToList();

        // Traffic is a property of the bucket, not of one metric, so every metric trims on this.
        var lastBucketWithTraffic = addedToCacheBuckets.FindLastIndex(d => d.CacheHitBytes + d.CacheMissBytes > 0);

        return new SparklineDataResponse
        {
            BandwidthSaved = BuildSparklineMetric(bandwidthSavedData, SparklineTrendScale.Proportional, lastBucketWithTraffic),
            CacheHitRatio = BuildSparklineMetric(cacheHitRatioData, SparklineTrendScale.Points, lastBucketWithTraffic),
            TotalServed = BuildSparklineMetric(totalServedData, SparklineTrendScale.Proportional, lastBucketWithTraffic),
            AddedToCache = BuildSparklineMetric(addedToCacheData, SparklineTrendScale.Proportional, lastBucketWithTraffic),
            BucketMinutes = bucketMinutes,
            BucketStarts = bucketStarts,
            Period = startTime.HasValue ? "filtered" : "all"
        };
    }

    private async Task<object> GetHourlyActivityAsync(
        long? startTime, long? endTime,
        List<long> eventIdList, string readerTimeZoneId,
        List<string> hiddenClientIps, string evictedMode,
        List<string> statsExcludedOnlyIps, List<ClientExclusionRule> prefillRules, CancellationToken cancellationToken)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var query = BuildBaseDownloadsQuery(context, hiddenClientIps, evictedMode);
        query = query.ApplyEventFilter(eventIdList, context.Events);

        DateTime? cutoffTime = null;
        DateTime? endDateTime = null;

        if (startTime.HasValue)
        {
            cutoffTime = startTime.Value.FromUnixSeconds();
            // In range when the active window reaches past the cutoff, not only when the download
            // began inside it: one still running at the cutoff served part of its bytes in range.
            // The start-time arm keeps rows whose end was never written.
            query = query.Where(d => d.EndTimeUtc >= cutoffTime || d.StartTimeUtc >= cutoffTime);
        }
        if (endTime.HasValue)
        {
            endDateTime = endTime.Value.FromUnixSeconds();
            query = query.Where(d => d.StartTimeUtc <= endDateTime);
        }

        var filteredQuery = query
            .ApplyClientFilters([], statsExcludedOnlyIps, prefillRules);

        // Rows, not a GROUP BY: spreading a download's bytes over the hours it was active needs
        // each row's own window, which no per-hour aggregate carries.
        var spans = await filteredQuery
            .Select(d => new HourOfDayBuckets.Span(d.StartTimeUtc, d.EndTimeUtc, d.CacheHitBytes, d.CacheMissBytes))
            .ToListAsync(cancellationToken);

        // Divisor for the per-day averages: how many times each hour of the day repeats over the
        // period. For a picked range that is the range's own length; with no range it is the
        // stretch the recorded downloads cover. Both arms count the same way, where counting only
        // days that saw traffic shrank the divisor over every quiet day and inflated the averages.
        var periodStart = cutoffTime;
        var periodEnd = endDateTime;
        if (spans.Count > 0)
        {
            periodStart ??= spans.Min(s => s.StartUtc);
            periodEnd ??= spans.Max(s => s.EndUtc > s.StartUtc ? s.EndUtc : s.StartUtc);
        }

        var daysInPeriod = periodStart.HasValue && periodEnd.HasValue
            ? Math.Max(1, (int)Math.Ceiling((periodEnd.Value - periodStart.Value).TotalDays))
            : 1;

        long? periodStartTimestamp = periodStart is { } first
            ? new DateTimeOffset(first.AsUtc()).ToUnixTimeSeconds()
            : null;
        long? periodEndTimestamp = periodEnd is { } last
            ? new DateTimeOffset(last.AsUtc()).ToUnixTimeSeconds()
            : null;

        // Every name this field can carry came out of KnownTimeZoneId or ServerTimeZone.IanaId,
        // both of which only pass names this resolver accepts.
        var zone = ScheduleTiming.ResolveTimeZone(readerTimeZoneId)!;

        // Bucketed on the reader's clock, the same one the widget draws its current-hour marker on.
        var allHours = HourOfDayBuckets.Build(spans, zone, cutoffTime, endDateTime);

        foreach (var hour in allHours)
        {
            hour.AvgDownloads = Math.Round((double)hour.Downloads / daysInPeriod, 1);
            hour.AvgBytesServed = hour.BytesServed / daysInPeriod;
        }

        var peakHour = PeakHour(allHours);

        return new HourlyActivityResponse
        {
            Hours = allHours,
            PeakHour = peakHour,
            TotalDownloads = allHours.Sum(h => h.Downloads),
            TotalBytesServed = allHours.Sum(h => h.BytesServed),
            DaysInPeriod = daysInPeriod,
            PeriodStart = periodStartTimestamp,
            PeriodEnd = periodEndTimestamp,
            Period = startTime.HasValue ? "filtered" : "all"
        };
    }

    private async Task<object> GetCacheSnapshotAsync(long? startTime, long? endTime, CancellationToken cancellationToken)
    {
        // A property of the running scheduler, not of the query range, so every return path below
        // (including both HasData=false ones) can report it.
        var nextSnapshotUtc = _cacheSnapshotService.NextRunUtc;

        if (!startTime.HasValue || !endTime.HasValue)
        {
            return new CacheSnapshotResponse { HasData = false, NextSnapshotUtc = nextSnapshotUtc };
        }

        var startUtc = startTime.Value.FromUnixSeconds();
        var endUtc = endTime.Value.FromUnixSeconds();

        CacheSnapshotSummary? summary = await _cacheSnapshotService.GetSnapshotSummaryAsync(startUtc, endUtc, cancellationToken);

        if (summary == null)
        {
            return new CacheSnapshotResponse { HasData = false, NextSnapshotUtc = nextSnapshotUtc };
        }

        return new CacheSnapshotResponse
        {
            HasData = true,
            StartUsedSize = summary.StartUsedSize,
            EndUsedSize = summary.EndUsedSize,
            AverageUsedSize = summary.AverageUsedSize,
            TotalCacheSize = summary.TotalCacheSize,
            SnapshotCount = summary.SnapshotCount,
            IsEstimate = summary.IsEstimate,
            NextSnapshotUtc = nextSnapshotUtc
        };
    }

    // ───────────────────── Shared query helpers ─────────────────────

    /// <summary>
    /// The zone id in IANA form, or null when this server cannot resolve the name. An unresolvable
    /// name would leave the hourly section with no clock to bucket on, so it is refused here and
    /// the caller falls back to the server's own zone. Neither the incoming name nor
    /// TimeZoneInfo.Id is kept as it stands: either can be the Windows spelling, and one zone has
    /// to mean one cache key, so the name is put into IANA form first.
    /// </summary>
    internal static string? KnownTimeZoneId(string? timeZoneId)
    {
        if (timeZoneId is null)
        {
            return null;
        }

        var ianaId = ServerTimeZone.IanaId(timeZoneId, timeZoneId);
        return ScheduleTiming.ResolveTimeZone(ianaId) is not null ? ianaId : null;
    }

    /// <summary>
    /// The per-service totals both the batch endpoint and the services endpoint report.
    /// </summary>
    internal static IQueryable<ServiceStats> ServiceStatsQuery(IQueryable<Download> filteredQuery)
    {
        return filteredQuery
            .ApplyPlaceholderServiceFilter()
            .GroupBy(d => d.Service)
            .Select(g => new ServiceStats
            {
                Service = g.Key,
                TotalCacheHitBytes = g.Sum(d => d.CacheHitBytes),
                TotalCacheMissBytes = g.Sum(d => d.CacheMissBytes),
                TotalDownloads = g.Count(),
                LastActivityUtc = g.Max(d => d.EndTimeUtc > d.StartTimeUtc ? d.EndTimeUtc : d.StartTimeUtc)
            })
            .OrderByDescending(s => s.TotalCacheHitBytes + s.TotalCacheMissBytes);
    }

    /// <summary>
    /// The hour that served the most bytes, which is the hour the heatmap shades darkest. Counting
    /// downloads instead names a different hour when one large game outweighs many small ones.
    /// </summary>
    internal static int PeakHour(IReadOnlyList<HourlyActivityItem> hours)
    {
        return hours.MaxBy(h => h.BytesServed)?.Hour ?? 0;
    }

    private static IQueryable<Download> BuildBaseDownloadsQuery(AppDbContext context, List<string> hiddenClientIps, string evictedMode)
    {
        return context.Downloads.AsNoTracking()
            .ApplyClientFilters(hiddenClientIps, [], [])
            .ApplyEvictedFilter(evictedMode);
    }

    /// <summary>
    /// How a sparkline's trend is measured. Byte counts have no fixed upper bound, so they are
    /// compared proportionally; a percentage ratio is already normalized to 0-100, so it is
    /// compared by point difference instead.
    /// </summary>
    internal enum SparklineTrendScale
    {
        Proportional,
        Points
    }

    internal static SparklineMetric BuildSparklineMetric(
        List<double> data,
        SparklineTrendScale scale,
        int lastBucketWithTraffic)
    {
        // Gap-filled slots are real points, so trailing empty buckets would compare 0 against 0 and
        // report "stable" whatever the range did. Trimmed to the last bucket that carried traffic,
        // never to the last one this metric was non-zero in: a hit ratio that genuinely falls to 0%
        // is a measurement. The data itself stays whole, index-aligned with BucketStarts.
        var measured = lastBucketWithTraffic >= 0
            ? data.GetRange(0, lastBucketWithTraffic + 1)
            : data;

        if (measured.Count < 2)
            return new SparklineMetric { Data = data, Trend = "stable" };

        double recent;
        double earlier;
        if (measured.Count >= 4)
        {
            // Compare the last few points to the points immediately before them, so the trend
            // matches what the tail of the rendered sparkline looks like.
            int recentCount = Math.Min(3, measured.Count / 2);
            recent = measured.TakeLast(recentCount).Average();
            earlier = measured.Skip(Math.Max(0, measured.Count - recentCount * 2)).Take(recentCount).Average();
        }
        else
        {
            // Too few points to window, so compare last to first.
            recent = measured.Last();
            earlier = measured.First();
        }

        double diff = scale == SparklineTrendScale.Proportional
            ? (recent - earlier) / Math.Max(earlier, 0.001)
            : recent - earlier;
        double threshold = scale == SparklineTrendScale.Proportional ? 0.05 : 2.0;
        string trend = diff > threshold ? "up" : diff < -threshold ? "down" : "stable";

        return new SparklineMetric { Data = data, Trend = trend };
    }

    // ───────────────────── Helpers ─────────────────────

    /// <summary>
    /// True when any sub-query section of the batch response is null. The wire contract uses
    /// null for a failed sub-query and an empty collection / HasData=false for a successful
    /// empty result, so a null section means the response is incomplete.
    /// </summary>
    internal static bool HasFailedSection(DashboardBatchResponse response)
    {
        return response.Cache == null
            || response.Clients == null
            || response.Services == null
            || response.Dashboard == null
            || response.DownloadTotals == null
            || response.FilteredDownloadTotals == null
            || response.ServiceOptions == null
            || response.ClientOptions == null
            || response.RecentDownloads == null
            || response.Detection == null
            || response.Sparklines == null
            || response.HourlyActivity == null
            || response.CacheSnapshot == null;
    }

    /// <summary>
    /// Classifies an exception from a sub-query as a cancellation. Covers direct
    /// OperationCanceledException/TaskCanceledException, cancellations wrapped in an
    /// AggregateException (e.g. from task combinators), and any exception observed after
    /// the request token was canceled.
    /// </summary>
    internal static bool IsCancellation(Exception ex, CancellationToken cancellationToken)
    {
        if (ex is OperationCanceledException)
        {
            return true;
        }

        if (ex is AggregateException aggregate)
        {
            foreach (var inner in aggregate.Flatten().InnerExceptions)
            {
                if (inner is OperationCanceledException)
                {
                    return true;
                }
            }
        }

        return cancellationToken.IsCancellationRequested;
    }

    private async Task<object?> SafeExecuteAsync(string name, Func<Task<object>> action, CancellationToken cancellationToken)
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsCancellation(ex, cancellationToken))
        {
            // A canceled request is not a failed sub-query; soft-nulling it here would let a
            // client abort masquerade as missing data.
            _logger.LogInformation("sub-query '{Name}' canceled", name);
            throw new OperationCanceledException($"sub-query '{name}' was canceled", ex, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "sub-query '{Name}' failed", name);
            return null;
        }
    }

    /// <summary>
    /// Overload for CacheInfo (value type differs from object)
    /// </summary>
    private async Task<CacheInfo?> SafeExecuteAsync(string name, Func<Task<CacheInfo>> action, CancellationToken cancellationToken)
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsCancellation(ex, cancellationToken))
        {
            _logger.LogInformation("sub-query '{Name}' canceled", name);
            throw new OperationCanceledException($"sub-query '{name}' was canceled", ex, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "sub-query '{Name}' failed", name);
            return null;
        }
    }
}
