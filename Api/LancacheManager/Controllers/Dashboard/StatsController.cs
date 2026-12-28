// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json;
using LancacheManager.Models;
using LancacheManager.Configuration;
using LancacheManager.Core.Cache;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

namespace LancacheManager.Controllers;

/// <summary>
/// RESTful controller for statistics and analytics
/// Handles client stats, service stats, and dashboard metrics
/// </summary>
[ApiController]
[Route("api/stats")]
[Authorize]
public class StatsController : ControllerBase
{
    // Held across an exclusions save's version check and its store, so two saves that read the same version
    // cannot both store.
    private static readonly SemaphoreSlim _exclusionsWriteLock = new(1, 1);

    // Held across an eviction-mode store, its two pushes and the removal it queues or cancels, so the last mode pushed
    // is the mode stored and no removal of an older Remove save is queued after a newer mode.
    private static readonly SemaphoreSlim _evictionSettingsWriteLock = new(1, 1);

    private readonly AppDbContext _context;
    private readonly IClientGroupsService _clientGroupsRepository;
    private readonly IStateService _stateRepository;
    private readonly IOptions<ApiOptions> _apiOptions;
    private readonly ISignalRNotificationService _notifications;
    private readonly CacheReconciliationService _reconciliationService;
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly IOperationWaitlist _operationQueue;
    private readonly DatasourceCapabilityService _capabilityService;
    private readonly IClientHostnameService _clientHostnameService;
    private readonly IEventsService _eventsService;
    private readonly Func<DownloadSpeedSnapshot> _readActivity;
    private readonly OperationStateService _operationStateService;

    public StatsController(
        AppDbContext context,
        IClientGroupsService clientGroupsRepository,
        IStateService stateRepository,
        IOptions<ApiOptions> apiOptions,
        ISignalRNotificationService notifications,
        CacheReconciliationService reconciliationService,
        IUnifiedOperationTracker operationTracker,
        IOperationWaitlist operationQueue,
        DatasourceCapabilityService capabilityService,
        IClientHostnameService clientHostnameService,
        IEventsService eventsService,
        RustSpeedTrackerService speedTracker,
        OperationStateService operationStateService)
    {
        _clientHostnameService = clientHostnameService;
        _capabilityService = capabilityService;
        _context = context;
        _clientGroupsRepository = clientGroupsRepository;
        _stateRepository = stateRepository;
        _apiOptions = apiOptions;
        _notifications = notifications;
        _reconciliationService = reconciliationService;
        _operationTracker = operationTracker;
        _operationQueue = operationQueue;
        _eventsService = eventsService;
        _readActivity = speedTracker.GetCurrentSnapshot;
        _operationStateService = operationStateService;
    }

    /// <summary>
    /// Converts a single event ID into a list for filtering.
    /// </summary>
    private static List<long> ParseEventId(long? eventId)
    {
        if (!eventId.HasValue)
            return new List<long>();

        return new List<long> { eventId.Value };
    }

    /// <summary>
    /// Builds the common base downloads query: hidden client filter + evicted filter.
    /// Avoids repeating this filter chain across multiple endpoints.
    /// </summary>
    private IQueryable<Download> BaseDownloadsQuery(List<string> hiddenClientIps, string evictedMode)
    {
        return _context.Downloads.AsNoTracking()
            .ApplyClientFilters(hiddenClientIps, [], [])
            .ApplyEvictedFilter(evictedMode);
    }

    /// <summary>
    /// Generic aggregate method that applies a selector to a downloads query,
    /// optionally excluding stats-excluded IPs.
    /// Uses a single atomic query to prevent race conditions from concurrent data changes.
    /// </summary>
    private static async Task<T> AggregateExcludingAsync<T>(
        IQueryable<Download> query,
        List<string> statsExcludedIps,
        Func<IQueryable<Download>, Task<T>> aggregator)
    {
        if (statsExcludedIps.Count == 0)
        {
            return await aggregator(query);
        }

        // Single atomic query - filter out excluded IPs directly
        // This prevents race conditions where data changes between queries
        var filtered = query.ApplyClientFilters([], statsExcludedIps, []);
        return await aggregator(filtered);
    }

    private static List<ClientExclusionRule> NormalizeClientRules(
        IEnumerable<ClientExclusionRule>? rules,
        out List<string> invalidIps,
        out bool prefillRuleRefused)
    {
        invalidIps = new List<string>();
        prefillRuleRefused = false;
        var normalized = new List<ClientExclusionRule>();
        var prefillRuleSeen = false;

        if (rules == null)
        {
            return normalized;
        }

        foreach (var rule in rules)
        {
            var trimmed = rule?.Ip?.Trim() ?? string.Empty;
            // An unknown traffic value is reported through the same invalid list as a bad
            // address, so the request gets the one rejection the endpoint has.
            if (rule?.Traffic is not (ClientExclusionTraffic.All or ClientExclusionTraffic.Prefill))
            {
                invalidIps.Add(trimmed);
                continue;
            }

            // An empty address means "every address", which only a prefill rule may say.
            var normalizedIp = string.Empty;
            if (trimmed.Length > 0 && !ClientIpList.TryNormalize(trimmed, out normalizedIp))
            {
                invalidIps.Add(trimmed);
                continue;
            }
            if (normalizedIp.Length == 0 && rule.Traffic == ClientExclusionTraffic.All)
            {
                invalidIps.Add(trimmed);
                continue;
            }

            // Prefill traffic is one setting for every address and service: one prefill rule with no
            // address and no services. A page loaded before that can still send per-address or
            // per-service rules; they are refused, counted before the duplicate check below.
            if (rule.Traffic == ClientExclusionTraffic.Prefill)
            {
                if (normalizedIp.Length > 0 || rule.Services is { Count: > 0 } || prefillRuleSeen)
                {
                    prefillRuleRefused = true;
                    continue;
                }

                prefillRuleSeen = true;
            }

            // Anything other than an explicit "exclude" collapses to "hide" (matches StateService).
            var mode = string.Equals(rule.Mode, ClientExclusionModes.Exclude, StringComparison.OrdinalIgnoreCase)
                ? ClientExclusionModes.Exclude
                : ClientExclusionModes.Hide;

            var candidate = new ClientExclusionRule
            {
                Ip = normalizedIp,
                Mode = mode,
                Traffic = rule.Traffic,
                Services = (rule.Services ?? []).ToList()
            };
            if (normalized.Any(r => r.RuleKey == candidate.RuleKey))
            {
                continue;
            }

            normalized.Add(candidate);
        }

        return normalized;
    }


    /// <summary>
    /// Gets per-client traffic totals ranked by total bytes.
    /// </summary>
    /// <remarks>
    /// Client-group members are folded together into one row, with an optional event filter.
    /// Hidden and stats-excluded clients are dropped unless <paramref name="includeExcluded"/> is set.
    /// </remarks>
    /// <param name="includeExcluded">
    /// Skips the hidden/stats-excluded client filters when true. Client management passes this so
    /// admins can still pick any known client even while it is excluded from normal stats.
    /// </param>
    [HttpGet("clients")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(List<ClientStatsWithGroup>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<ClientStatsWithGroup>>> GetClientsAsync(
        [FromQuery] long? startTime = null,
        [FromQuery] long? endTime = null,
        [FromQuery] int? limit = null,
        [FromQuery] long? eventId = null,
        [FromQuery] bool includeExcluded = false,
        CancellationToken cancellationToken = default)
    {
        // The hidden clients are for the client management page, which only an administrator opens.
        if (includeExcluded && HttpContext.GetUserSession()?.SessionType == SessionType.User)
        {
            return Forbid();
        }

        // Get configuration
        var maxLimit = _apiOptions.Value.MaxClientsPerRequest;
        var defaultLimit = _apiOptions.Value.DefaultClientsLimit;
        var effectiveLimit = Math.Min(limit ?? defaultLimit, maxLimit);

        // Parse event IDs
        var eventIdList = ParseEventId(eventId);

        // A deleted event matches no downloads, so an unknown id would
        // otherwise flow through ApplyEventFilter as an empty (but 200 OK) result instead of
        // a clear signal that the id is gone.
        if (eventId.HasValue)
        {
            await _eventsService.GetByIdOrThrowAsync(eventId.Value, "Event", cancellationToken);
        }

        // Build base query with time filtering
        var query = _context.Downloads.AsNoTracking();

        // Apply event filter if provided (only downloads inside the event's dates)
        query = query.ApplyEventFilter(eventIdList, _context.Events);

        // Normal stats omit hidden clients and stats-only exclusions.
        // Management passes includeExcluded=true so admins can still pick any known client.
        var hiddenClientIps = includeExcluded ? new List<string>() : _stateRepository.GetHiddenClientIps();
        var statsExcludedOnlyIps = includeExcluded ? new List<string>() : _stateRepository.GetStatsExcludedOnlyClientIps();
        // Management's pickers (includeExcluded) list every client, the prefill machine included.
        query = query.ApplyClientFilters(
            hiddenClientIps, statsExcludedOnlyIps, includeExcluded ? [] : _stateRepository.GetPrefillRules());

        var evictedMode = _stateRepository.GetEvictedDataMode();
        query = query.ApplyEvictedFilter(evictedMode);
        query = query.ApplyTimeRange(startTime, endTime);

        // The GROUP BY and its client-side duration fold are shared with the dashboard batch, so
        // the two surfaces cannot drift at the step above the shared ranking helper.
        List<ClientIpAggregate> ipAggregates = await ClientStatsAggregationHelper.QueryIpAggregatesAsync(query, cancellationToken);

        Dictionary<string, ClientGroupAssignment> ipToGroupMapping = await _clientGroupsRepository.GetIpMappingAsync(cancellationToken);

        // Empty unless the hostname lookup is on, in which case a row with no nickname is labeled
        // with the machine's own name instead of its address. Only the addresses that will be
        // displayed are resolved, so the busiest clients are the ones that get names.
        var ipToHostname = (await _clientHostnameService.ResolveAsync(
            ClientStatsAggregationHelper.TopClientIpsByTraffic(ipAggregates, effectiveLimit), cancellationToken)).Hostnames;

        // Group members are folded before the limit is applied, so a nickname spread over
        // several IPs ranks on its combined traffic. IMPROVEMENT #4: configurable limit.
        var allStats = ClientStatsAggregationHelper.AggregateAndRank(
            ipAggregates, ipToGroupMapping, ipToHostname, effectiveLimit);

        return Ok(allStats);
    }

    /// <summary>
    /// Gets the current stats exclusion settings.
    /// </summary>
    /// <remarks>
    /// Returns the legacy stats-excluded-only IP list plus the full mode-aware rule set (hide vs exclude),
    /// each service whose last prefill run that moved bytes recorded no address, and the start of the
    /// newest run recorded before this install recorded run addresses.
    /// </remarks>
    [HttpGet("exclusions")]
    [Authorize(Policy = "AccountHolder", Roles = "admin")]
    [ProducesResponseType(typeof(StatsExclusionsResponse), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<StatsExclusionsResponse>> GetExcludedClients(CancellationToken cancellationToken = default)
    {
        // A run is named only once every enabled datasource's last full ingest pass began after it
        // ended: had its tagged request reached a log this manager reads, that pass would have read it.
        // A datasource with no full pass yet has no cursor, so nothing can be named.
        List<DateTime?> cursors = _capabilityService.GetEnabledDatasourceNames()
            .Select(name => _stateRepository.GetPrefillMarkingCursorUtc(name))
            .ToList();
        var readPast = cursors.Contains(null) ? null : cursors.Min();
        // Every read below sees one snapshot: the ingest commits a run's address and drops its probe together, so
        // runs read before that commit and probes read after it would name a service whose run is measured.
        var execution = _context.Database.CreateExecutionStrategy();
        return await execution.ExecuteAsync(async _ =>
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(
                System.Data.IsolationLevel.RepeatableRead,
                cancellationToken);
            var unmeasured = new List<(Guid Id, PrefillPlatform Platform)>();
            if (readPast is DateTime readPastUtc)
            {
                var runs = await _context.PrefillRuns
                    .AsNoTracking()
                    .Where(run => run.CompletedAtUtc != null)
                    .OrderByDescending(run => run.CompletedAtUtc)
                    .Select(run => new { run.Id, run.SnapshotJson, run.ClientAddressesJson, run.CompletedAtUtc, run.Session!.Platform })
                    .ToListAsync(cancellationToken);
                var decided = new HashSet<PrefillPlatform>();
                foreach (var run in runs.Where(run => !decided.Contains(run.Platform)))
                {
                    var snapshot = JsonSerializer.Deserialize<DaemonRunSnapshot>(run.SnapshotJson)
                        ?? throw new JsonException("Persisted run snapshot is null.");
                    // A run canceled before it sent its tagged request moved nothing and had nothing to record.
                    if (snapshot.BytesTransferred > 0 && decided.Add(run.Platform)
                        && run.ClientAddressesJson == "[]" && run.CompletedAtUtc < readPastUtc)
                    {
                        unmeasured.Add((run.Id, run.Platform));
                    }
                }
            }

            // A probe row means the ingest read the run's tagged request and its address is not committed yet.
            var unmeasuredIds = unmeasured.Select(run => run.Id).ToList();
            var pending = await _context.PrefillAddressProbes
                .AsNoTracking()
                .Where(probe => unmeasuredIds.Contains(probe.Token))
                .Select(probe => probe.Token)
                .ToListAsync(cancellationToken);

            // Every run written since this install's update stores an address list, so a run with none
            // was recorded before the install began recording run addresses.
            var lastRunBeforeAddresses = await _context.PrefillRuns
                .AsNoTracking()
                .Where(run => run.ClientAddressesJson == null)
                .MaxAsync(run => (DateTime?)run.StartedAtUtc, cancellationToken);

            var rules = _stateRepository.GetExcludedClientRules();
            return Ok(new StatsExclusionsResponse
            {
                Ips = _stateRepository.GetStatsExcludedOnlyClientIps(),
                Rules = rules,
                UnmeasuredPrefillPlatforms = unmeasured
                    .Where(run => !pending.Contains(run.Id))
                    .Select(run => run.Platform)
                    .OrderBy(platform => platform)
                    .ToList(),
                LastRunBeforeAddressesUtc = lastRunBeforeAddresses,
                Version = StoredVersion.Of(rules)
            });
        }, cancellationToken);
    }

    /// <summary>
    /// Replaces the stats exclusion rules.
    /// </summary>
    /// <remarks>
    /// Accepts the mode-aware rule set when provided, falling back to the legacy IP-only list
    /// otherwise, so older clients keep working.
    /// </remarks>
    [HttpPut("exclusions")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(StatsExclusionsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<StatsExclusionsResponse>> UpdateExcludedClientsAsync([FromBody] UpdateStatsExclusionsRequest request)
    {
        List<ClientExclusionRule> rules;
        await _exclusionsWriteLock.WaitAsync();
        try
        {
            // A save over rules another save replaced since it read them is refused. A save with no version is
            // checked against nothing, so older clients keep working.
            if (request.Version is not null && request.Version != StoredVersion.Of(_stateRepository.GetExcludedClientRules()))
            {
                return Conflict(new OperationConflictResponse { StageKey = "errors.conflict.exclusionsChanged" });
            }

            // Prefer mode-aware rules when provided; fall back to the legacy ips-only payload.
            if (request.Rules != null)
            {
                var normalizedRules = NormalizeClientRules(request.Rules, out var invalidRuleIps, out var prefillRuleRefused);
                if (invalidRuleIps.Count > 0)
                {
                    return BadRequest(new
                    {
                        error = "Invalid exclusion rules",
                        message = "One or more exclusions are not valid. Please correct them and try again.",
                        stageKey = "errors.stats.invalidExclusions",
                        invalidIps = invalidRuleIps,
                    });
                }

                if (prefillRuleRefused)
                {
                    return BadRequest(new
                    {
                        error = "Prefill rule refused",
                        message = "Prefill traffic is one setting now. Reload the page and pick Count, Stats only or Hidden.",
                        stageKey = "errors.stats.prefillRuleRefused",
                    });
                }

                _stateRepository.SetExcludedClientRules(normalizedRules);
            }
            else
            {
                var normalizedIps = ClientIpList.Normalize(request.Ips, out var invalidIps);
                if (invalidIps.Count > 0)
                {
                    return BadRequest(new
                    {
                        error = "Invalid exclusion rules",
                        message = "One or more exclusions are not valid. Please correct them and try again.",
                        stageKey = "errors.stats.invalidExclusions",
                        invalidIps,
                    });
                }

                _stateRepository.SetExcludedClientIps(normalizedIps);
            }

            // Read after either store: the legacy address save rewrites the rules too.
            rules = _stateRepository.GetExcludedClientRules();
        }
        finally
        {
            _exclusionsWriteLock.Release();
        }

        // Notify clients to refresh downloads/stats since exclusions affect all tabs
        await _notifications.NotifyAllAsync(SignalREvents.DownloadsRefresh, new
        {
            reason = "exclusions-updated"
        });
        // Prefill rules change the totals in every time range, so this broadcast expires the whole
        // dashboard batch, not just its live window.
        await _notifications.NotifyAllAsync(SignalREvents.PrefillTrafficSettingChanged);
        return Ok(new StatsExclusionsResponse
        {
            Ips = _stateRepository.GetStatsExcludedOnlyClientIps(),
            Rules = rules,
            Version = StoredVersion.Of(rules)
        });
    }

    /// <summary>
    /// Gets the current eviction settings.
    /// </summary>
    /// <remarks>
    /// Includes the evicted-data display mode.
    /// </remarks>
    [HttpGet("eviction")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(EvictionSettingsResponse), StatusCodes.Status200OK)]
    public ActionResult<EvictionSettingsResponse> GetEvictionSettings()
    {
        var evictedDataMode = _stateRepository.GetEvictedDataMode();
        return Ok(new EvictionSettingsResponse
        {
            EvictedDataMode = evictedDataMode
        });
    }

    /// <summary>
    /// Lists download records that no log entry backs any more, grouped by game or service.
    /// </summary>
    /// <remarks>
    /// The eviction scan cannot verify these rows, so it never flags or removes them; the user
    /// picks which groups to remove.
    /// </remarks>
    [HttpGet("eviction/orphans")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(OrphanedDownloadsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<OrphanedDownloadsResponse>> GetOrphanedDownloadsAsync(CancellationToken cancellationToken)
    {
        var groups = await OrphanedDownloadRecords.ListAsync(_context, cancellationToken);
        return Ok(new OrphanedDownloadsResponse { Groups = groups });
    }

    /// <summary>
    /// Removes the chosen download records. Only rows that still have no log entries are deleted;
    /// nothing on disk or in the logs is touched.
    /// </summary>
    [HttpPost("eviction/orphans/remove")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(OrphanedDownloadsRemovedResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<OrphanedDownloadsRemovedResponse>> RemoveOrphanedDownloadsAsync(
        [FromBody] RemoveOrphanedDownloadsRequest request)
    {
        var removed = await _reconciliationService.RemoveOrphanedDownloadsAsync(_context, request.DownloadIds, CancellationToken.None);
        if (removed > 0)
        {
            await _notifications.NotifyAllAsync(SignalREvents.DownloadsRefresh, new SignalRNotifications.HistoryRefresh());
            await _notifications.NotifyAllAsync(SignalREvents.DownloadHistoryChanged);
        }

        return Ok(new OrphanedDownloadsRemovedResponse { Removed = removed });
    }

    /// <summary>
    /// Updates the eviction settings.
    /// </summary>
    /// <remarks>
    /// EvictedDataMode is optional so the Schedules page can save just the toggles without knowing
    /// (or touching) the current display mode. Switching to Remove mode auto-starts a destructive
    /// bulk eviction removal, parked in the wait-queue on conflict rather than rejected outright.
    /// </remarks>
    [HttpPut("eviction")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(EvictionSettingsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<EvictionSettingsResponse>> UpdateEvictionSettingsAsync([FromBody] UpdateEvictionSettingsRequest request)
    {
        // EvictedDataMode is optional: the Schedules page saves only the toggles and
        // must not touch (or have to know) the current display mode.
        var validModes = new[] { EvictedDataMode.Show.ToWireString(), EvictedDataMode.ShowClean.ToWireString(), EvictedDataMode.Hide.ToWireString(), EvictedDataMode.Remove.ToWireString() };
        if (!string.IsNullOrEmpty(request.EvictedDataMode) && !validModes.Contains(request.EvictedDataMode))
        {
            return BadRequest(new
            {
                error = "Invalid eviction mode",
                message = $"Mode must be one of: {string.Join(", ", validModes)}",
                stageKey = "errors.stats.invalidEvictionMode",
                context = new { modes = string.Join(", ", validModes) },
            });
        }

        // Remove mode auto-starts a destructive, key-recipe-dependent eviction removal;
        // reject it up front when any datasource's cache keys cannot be computed.
        if (request.EvictedDataMode == EvictedDataMode.Remove.ToWireString())
        {
            var capabilityDenial = await CacheRouteGuards.DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
            if (capabilityDenial != null)
            {
                return capabilityDenial;
            }
        }

        OperationStartResponse? removal = null;
        await _evictionSettingsWriteLock.WaitAsync(CancellationToken.None);
        try
        {
            if (!string.IsNullOrEmpty(request.EvictedDataMode))
            {
                _stateRepository.SetEvictedDataMode(request.EvictedDataMode);

                if (request.EvictedDataMode != EvictedDataMode.Remove.ToWireString())
                {
                    // The removal a Remove save left waiting would delete the records this mode keeps. A removal a
                    // person asked for waits under the plain key and stays.
                    foreach (OperationInfo waiting in _operationTracker.GetWaitingOperations()
                        .Where(operation => operation.RequestKey is RemoveModeRequestKey))
                    {
                        _operationTracker.CancelOperation(waiting.Id);
                    }
                }
            }
            // Notify clients to refresh downloads/stats since eviction mode affects all tabs
            await _notifications.NotifyAllAsync(SignalREvents.DownloadsRefresh, new
            {
                reason = "eviction-updated"
            });
            // The mode in force, in the shape of this route's response, so every open page applies it. Read under
            // the lock, so it is the mode this save stored, or the stored one when this save sent none.
            await _notifications.NotifyAllAsync(SignalREvents.EvictionSettingsChanged, new
            {
                evictedDataMode = _stateRepository.GetEvictedDataMode()
            });

            if (request.EvictedDataMode == EvictedDataMode.Remove.ToWireString())
            {
                // Wait-queue model: a conflicting bulk eviction removal is parked, never 409'd. The
                // queue checks and starts under one lock, so two saves at once start one removal.
                // CancellationToken.None in the closure: at promotion the HTTP request is gone.
                async Task<Guid?> StartBulkRemovalAsync() =>
                    await _reconciliationService.StartBulkEvictionRemovalAsync(CancellationToken.None);

                removal = await _operationQueue.EnqueueAsync(
                    OperationType.EvictionRemoval, ConflictScope.Bulk(), "Evicted Data Removal (all)",
                    StartBulkRemovalAsync, new RemoveModeRequestKey(), reportRefusal: false, notice: null, target: null, CancellationToken.None);
            }
        }
        finally
        {
            _evictionSettingsWriteLock.Release();
        }

        if (removal is not null)
        {
            return Accepted(new
            {
                evictedDataMode = _stateRepository.GetEvictedDataMode(),
                operationId = (Guid?)removal.OperationId,
                status = removal.Status
            });
        }

        return Ok(new EvictionSettingsResponse
        {
            EvictedDataMode = _stateRepository.GetEvictedDataMode()
        });
    }

    /// <summary>
    /// Manually starts an eviction scan.
    /// </summary>
    /// <remarks>
    /// Requires every datasource to have one unambiguous cache-key scheme, since the scan needs it
    /// to identify evictable entries. A conflicting scan is parked in the wait-queue rather than rejected,
    /// and a scan that meets a download waits for downloads to end.
    /// </remarks>
    [HttpPost("eviction/reconcile")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(EvictionScanStartedResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<EvictionScanStartedResponse>> ReconcileAsync()
    {
        // The eviction scan requires one unambiguous key scheme across every datasource;
        // reject mixed or unknown evidence before the scan, which also revalidates.
        var capabilityDenial = await CacheRouteGuards.DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
        if (capabilityDenial != null)
        {
            return capabilityDenial;
        }

        // A download writing to the cache is not refused here: the scan starts, meets the download
        // itself, and its schedule holds it on a waiting card until downloads end.
        var notice = new RunNotice(_reconciliationService.EffectiveNotificationMode, RunTrigger.Manual);
        Task<Guid?> StartManualScanAsync() => Task.FromResult(_reconciliationService.RunManualAsync(notice));
        var result = await _operationQueue.EnqueueAsync(
            OperationType.EvictionScan, ConflictScope.Bulk(), "Eviction Scan",
            StartManualScanAsync, OperationRequestKey.Plain, reportRefusal: false, notice: notice, target: null);
        if (result.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(result);
        }

        return Ok(new EvictionScanStartedResponse
        {
            OperationId = result.OperationId
        });
    }

    /// <summary>
    /// Clears the evicted flag on every download.
    /// </summary>
    /// <remarks>
    /// Undoes the effect of eviction removal without touching the cache itself.
    /// </remarks>
    [HttpPost("eviction/reset")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(EvictionResetResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<EvictionResetResponse>> ResetEvictionsAsync()
    {
        // Clearing the flags while an eviction step reads them, or before a repair rewrites them,
        // leaves rows and log lines that disagree.
        await _operationStateService.WaitForRecoveryOwnershipAsync(CancellationToken.None);
        int? resetCount = await _operationQueue.RunLockedAsync(async () =>
        {
            if (_operationStateService.GetBlockingRepair() is not null
                || _operationTracker.GetActiveOperations(null).Any(operation =>
                    operation.Type is OperationType.EvictionScan
                        or OperationType.EvictionRemoval
                        or OperationType.GameRemoval
                        or OperationType.ServiceRemoval
                        or OperationType.CorruptionRemoval
                        or OperationType.CacheClearing
                        or OperationType.DatabaseReset
                        or OperationType.DownloadHistoryUpgrade))
            {
                return (int?)null;
            }

            IExecutionStrategy retryPolicy = _context.Database.CreateExecutionStrategy();
            try
            {
                return await retryPolicy.ExecuteAsync(async () =>
                {
                    await using IDbContextTransaction transaction = await _context.Database.BeginTransactionAsync();
                    try
                    {
                        await _context.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '2s'");
                        int count = await _context.Downloads
                            .Where(d => d.IsEvicted)
                            .ExecuteUpdateAsync(s => s.SetProperty(d => d.IsEvicted, false));
                        await transaction.CommitAsync();
                        return count;
                    }
                    catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
                    {
                        // Leave the retrying strategy on lock timeout instead of waiting through its retries.
                        throw new LockBusyException(ex);
                    }
                });
            }
            catch (LockBusyException)
            {
                return null;
            }
        }, CancellationToken.None);

        if (resetCount is null)
        {
            return Conflict(new OperationConflictResponse { StageKey = "errors.conflict.evictionResetBusy" });
        }

        // Also when no download was left to reset, so a second press finishes a first one that stopped here.
        await _reconciliationService.UnevictDetectionsAsync(_context, CancellationToken.None);
        await _notifications.NotifyAllAsync(SignalREvents.DownloadsRefresh, new SignalRNotifications.HistoryRefresh());
        await _notifications.NotifyAllAsync(SignalREvents.DownloadHistoryChanged);
        await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
        return Ok(new EvictionResetResponse { Reset = resetCount.Value });
    }

    /// <summary>
    /// Gets the running eviction scan's progress.
    /// </summary>
    /// <remarks>
    /// Returns an idle/completed snapshot when none is running. Replaces the old polling-status
    /// pattern for every other surface; this one is kept because the Schedules page still polls it directly.
    /// </remarks>
    [HttpGet("eviction/scan/status")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(EvictionScanStatusResponse), StatusCodes.Status200OK)]
    public ActionResult<EvictionScanStatusResponse> EvictionScanStatus()
    {
        var activeScan = _operationTracker.GetActiveOperations(OperationType.EvictionScan).FirstOrDefault();
        if (activeScan == null)
        {
            return Ok(new EvictionScanStatusResponse
            {
                IsProcessing = false,
                Status = OperationStatus.Completed,
                PercentComplete = 0.0,
                Message = string.Empty,
                // StageKey/Context mirror the SignalR EvictionScanProgress shape so the recovery
                // config (RECOVERY_CONFIGS.evictionScan.createNotification) can render the live stage
                // label instead of the generic "Scanning..." fallback. No scan active → null.
                StageKey = null,
                Context = null,
                OperationId = null
            });
        }

        // UpdateProgress stores the current progress stage key in Message (see the scan progress
        // monitor in CacheReconciliationService), so it doubles as the i18n stageKey the frontend
        // recovery card interpolates. The tracker's OperationInfo carries no context dictionary, so
        // the reconciliation service exposes the latest progress context (totalProcessed/
        // totalEstimate) for placeholder-bearing keys like signalr.evictionScan.progress. The tracker writes a key
        // from registration on, so it is never empty.
        var context = activeScan.Metadata is Dictionary<string, object?> values &&
            values.GetValueOrDefault("context") is IReadOnlyDictionary<string, object?> currentContext
            ? currentContext : _reconciliationService.CurrentScanProgressContext;

        return Ok(new EvictionScanStatusResponse
        {
            IsProcessing = true,
            Status = activeScan.Status,
            PercentComplete = activeScan.PercentComplete,
            Message = activeScan.Message,
            StageKey = activeScan.Message,
            Context = context,
            OperationId = activeScan.Id
        });
    }

    /// <summary>
    /// Gets per-service traffic totals for the given period.
    /// </summary>
    /// <remarks>
    /// Aggregated live from Downloads, not the cached ServiceStats table, which caused values to
    /// fluctuate against the dashboard.
    /// </remarks>
    [HttpGet("services")]
    [ProducesResponseType(typeof(List<ServiceStats>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<ServiceStats>>> GetServicesAsync([FromQuery] string? since = null, [FromQuery] long? startTime = null, [FromQuery] long? endTime = null, [FromQuery] long? eventId = null, CancellationToken cancellationToken = default)
    {
        // Parse event IDs
        var eventIdList = ParseEventId(eventId);

        // A deleted event matches no downloads, so an unknown id would
        // otherwise flow through ApplyEventFilter as an empty (but 200 OK) result instead of
        // a clear signal that the id is gone.
        if (eventId.HasValue)
        {
            await _eventsService.GetByIdOrThrowAsync(eventId.Value, "Event", cancellationToken);
        }

        // ALWAYS query Downloads table directly to ensure consistency with dashboard stats
        // Previously used cached ServiceStats table which caused fluctuating values
        // Filter out hidden IPs completely, but include excluded IPs (they'll be excluded from calculations)
        var hiddenClientIps = _stateRepository.GetHiddenClientIps();
        var statsExcludedOnlyIps = _stateRepository.GetStatsExcludedOnlyClientIps();
        var evictedMode = _stateRepository.GetEvictedDataMode();
        var query = BaseDownloadsQuery(hiddenClientIps, evictedMode);

        // Apply event filter if provided (only downloads inside the event's dates)
        query = query.ApplyEventFilter(eventIdList, _context.Events);

        // Apply time filtering if provided
        query = query.ApplyTimeRange(startTime, endTime);
        if (!endTime.HasValue && !string.IsNullOrEmpty(since) && since != "all")
        {
            // Parse time period string for backwards compatibility
            var cutoffTime = TimeUtils.ParseTimePeriod(since);
            if (cutoffTime.HasValue)
            {
                query = query.Where(d => d.EndTimeUtc >= cutoffTime.Value || d.StartTimeUtc >= cutoffTime.Value);
            }
        }
        // No filter = all data (consistent with dashboard)

        // Aggregate by service from Downloads table (exclude stats-excluded IPs from calculations)
        var serviceStatsQuery = query
            .ApplyClientFilters([], statsExcludedOnlyIps, _stateRepository.GetPrefillRules());
        var serviceStats = await DashboardBatchService
            .ServiceStatsQuery(serviceStatsQuery)
            .ToListAsync(cancellationToken);

        return Ok(serviceStats.WithUtcMarking());
    }

    /// <summary>
    /// Gets the dashboard summary.
    /// </summary>
    /// <remarks>
    /// Includes all-time totals, current status, and period-specific metrics plus a per-service
    /// breakdown for the requested window. All-time totals ignore the event filter, so they always
    /// represent overall system stats regardless of which event is selected.
    /// </remarks>
    [HttpGet("dashboard")]
    [ProducesResponseType(typeof(DashboardStatsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<DashboardStatsResponse>> DashboardStatsAsync(
        [FromQuery] long? startTime = null,
        [FromQuery] long? endTime = null,
        [FromQuery] long? eventId = null,
        CancellationToken cancellationToken = default)
    {
        // Parse event IDs
        var eventIdList = ParseEventId(eventId);

        // A deleted event matches no downloads, so an unknown id would
        // otherwise flow through ApplyEventFilter as an empty (but 200 OK) result instead of
        // a clear signal that the id is gone.
        if (eventId.HasValue)
        {
            await _eventsService.GetByIdOrThrowAsync(eventId.Value, "Event", cancellationToken);
        }

        var hiddenClientIps = _stateRepository.GetHiddenClientIps();
        var statsExcludedOnlyIps = _stateRepository.GetStatsExcludedOnlyClientIps();
        var evictedMode = _stateRepository.GetEvictedDataMode();
        var prefillRules = _stateRepository.GetPrefillRules();

        // Use Unix timestamps if provided, otherwise return ALL data (no time filter)
        // This ensures consistency: frontend always provides timestamps for time-filtered queries
        DateTime? cutoffTime = null;
        DateTime? endDateTime = null;

        if (startTime.HasValue)
        {
            cutoffTime = startTime.Value.FromUnixSeconds();
        }
        if (endTime.HasValue)
        {
            endDateTime = endTime.Value.FromUnixSeconds();
        }
        // If no timestamps provided, cutoffTime and endDateTime remain null = query ALL data

        // IMPORTANT: Calculate ALL metrics from Downloads table directly (no cache)
        // This ensures consistency - mixing cached ServiceStats with live Downloads caused fluctuating values

        // Build the base query for period-specific metrics
        // Filter out hidden IPs completely, but include excluded IPs (they'll be excluded from calculations)
        var downloadsQuery = BaseDownloadsQuery(hiddenClientIps, evictedMode);

        // Apply event filter if provided (only downloads inside the event's dates)
        downloadsQuery = downloadsQuery.ApplyEventFilter(eventIdList, _context.Events);

        downloadsQuery = downloadsQuery.ApplyTimeRange(startTime, endTime);

        // Calculate ALL-TIME totals from Downloads table directly (no cache)
        // Note: All-time totals should NOT be filtered by event - they represent overall system stats
        // Filter out hidden IPs, but exclude stats-excluded IPs from calculations
        // Served, saved, hit ratio and counts leave out the prefill rows a prefill rule covers; Added
        // to cache reads the rows without that filter, since a prefill still fills the cache. With
        // no prefill rule the two read the same rows and the first sum is reused.
        var allTimeQuery = BaseDownloadsQuery(hiddenClientIps, evictedMode);
        var allTimeServedQuery = allTimeQuery.ApplyClientFilters([], [], prefillRules);
        var totalHitBytes = await AggregateExcludingAsync(allTimeServedQuery, statsExcludedOnlyIps,
            q => q.SumAsync(d => d.CacheHitBytes, cancellationToken));
        var totalMissBytes = await AggregateExcludingAsync(allTimeServedQuery, statsExcludedOnlyIps,
            q => q.SumAsync(d => d.CacheMissBytes, cancellationToken));
        var totalAddedToCache = prefillRules.Count > 0
            ? await AggregateExcludingAsync(allTimeQuery, statsExcludedOnlyIps,
                q => q.SumAsync(d => d.CacheMissBytes, cancellationToken))
            : totalMissBytes;

        // Calculate PERIOD-specific metrics (exclude stats-excluded IPs from calculations)
        var periodServedQuery = downloadsQuery.ApplyClientFilters([], [], prefillRules);
        var periodHitBytes = await AggregateExcludingAsync(periodServedQuery, statsExcludedOnlyIps,
            q => q.SumAsync(d => d.CacheHitBytes, cancellationToken));
        var periodMissBytes = await AggregateExcludingAsync(periodServedQuery, statsExcludedOnlyIps,
            q => q.SumAsync(d => d.CacheMissBytes, cancellationToken));
        var periodDownloadCount = await AggregateExcludingAsync(periodServedQuery, statsExcludedOnlyIps,
            q => q.CountAsync(cancellationToken));
        var periodAddedToCache = prefillRules.Count > 0
            ? await AggregateExcludingAsync(downloadsQuery, statsExcludedOnlyIps,
                q => q.SumAsync(d => d.CacheMissBytes, cancellationToken))
            : periodMissBytes;
        var periodTotal = periodHitBytes + periodMissBytes;

        // Same xbox-folded per-service breakdown DashboardBatchService uses, so both endpoints
        // report the same top service for identical data instead of each keeping its own group-by.
        // Two things change against the group-by this replaced: xbox and xboxlive now fold into
        // one service, and the top service is scoped to the requested period and event filter
        // instead of all time. Reading it off the breakdown in this same response is what keeps
        // the two agreeing. It reads the same rows as periodTotal, stats-excluded clients left out,
        // so the shares add up to 100%.
        var filteredQuery = periodServedQuery.ApplyClientFilters([], statsExcludedOnlyIps, []);
        var serviceBreakdown = await ServiceBreakdownMerger.QueryMergedAsync(
            filteredQuery, periodTotal, cancellationToken);
        var topServiceName = serviceBreakdown.FirstOrDefault()?.Service ?? "N/A";

        // Unique clients: count distinct IPs, excluding stats-excluded IPs
        int uniqueClientsCount;
        if (cutoffTime.HasValue || endDateTime.HasValue)
        {
            // For period queries, count distinct IPs excluding stats-excluded
            List<string> allIps = await periodServedQuery.Select(d => d.ClientIp).Distinct().ToListAsync(cancellationToken);
            var excludedCount = statsExcludedOnlyIps.Count > 0 
                ? allIps.Count(ip => statsExcludedOnlyIps.Contains(ip))
                : 0;
            uniqueClientsCount = allIps.Count - excludedCount;
        }
        else
        {
            // For all-time, count distinct IPs excluding stats-excluded
            var allIps = await allTimeServedQuery
                .Select(d => d.ClientIp)
                .Distinct()
                .ToListAsync(cancellationToken);
            var excludedCount = statsExcludedOnlyIps.Count > 0 
                ? allIps.Count(ip => statsExcludedOnlyIps.Contains(ip))
                : 0;
            uniqueClientsCount = allIps.Count - excludedCount;
        }

        // All-time metrics (from Downloads table directly)
        var totalBandwidthSaved = totalHitBytes;
        var totalServed = totalBandwidthSaved + totalMissBytes;
        var cacheHitRatio = totalServed > 0
            ? (double)totalBandwidthSaved / totalServed
            : 0;

        // Period-specific metrics
        var periodHitRatio = periodTotal > 0
            ? (double)periodHitBytes / periodTotal
            : 0;

        var periodLabel = DashboardPeriod.Label(cutoffTime, endDateTime);
        var current = _readActivity();

        return Ok(new DashboardStatsResponse
        {
            // All-time metrics (always from ServiceStats totals)
            TotalBandwidthSaved = totalBandwidthSaved,
            TotalAddedToCache = totalAddedToCache,
            TotalServed = totalServed,
            CacheHitRatio = cacheHitRatio,

            // Current status
            ActiveDownloads = current.GameSpeeds.Count,
            ActiveClients = current.ClientSpeeds.Count,
            ActivityStreamId = current.StreamId,
            ActivityRevision = current.Revision,
            UniqueClients = uniqueClientsCount,
            TopService = topServiceName,
            PrefillSeparated = prefillRules.Count > 0,

            // Period-specific metrics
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

            // Service breakdown (uses period-filtered query for consistency, including event filter if provided)
            ServiceBreakdown = serviceBreakdown,

            LastUpdated = DateTime.UtcNow
        });
    }

}
