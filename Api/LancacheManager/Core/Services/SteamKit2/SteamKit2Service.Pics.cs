// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using SteamKit2;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;

namespace LancacheManager.Core.Services.SteamKit2;

public partial class SteamKit2Service
{
    private int _emitTotalMappings;
    private int _emitDownloadsUpdated;
    private int _failedPicsBatches;
    private int _failedOrphanBatches;

    public bool TryStartRebuild(
        bool incrementalOnly = false,
        RunTrigger trigger = RunTrigger.Manual,
        RunNotice? notice = null,
        TaskCompletionSource<Guid?>? started = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryTakeDepotLock())
        {
            return false;
        }
        // Set before the run's source is published, so a sign-out that finds the source also stops the crawl.
        _picsCrawlRunning = true;
        // The progress answer must not carry the phase an earlier run ended on: a polled "completed"
        // reads as this run having finished.
        _currentStatus = DepotScanPhase.Connecting;

        // Built once, under the single-flight guard, before any lifecycle event is emitted: a direct
        // (REST) rebuild defaults to a manual trigger in the effective notification mode, while the
        // scheduled dispatch passes the notice it was admitted with.
        var runNotice = notice ?? new RunNotice(EffectiveNotificationMode, trigger);

        _logger.LogInformation("Starting Steam PICS depot crawl");
        _lastScanWasForced = false; // Reset flag at start of new scan
        lock (_baselineLock) _baselineCommitted = false;
        _activeDepotScanMode = incrementalOnly ? DepotScanMode.Incremental : DepotScanMode.Full;

        // The scanned set only exists to stop one crawl re-fetching an app that its own owner-app
        // expansion added a second time. Held across crawls it also drops an app that changed again
        // since the last one, which is never rescanned until the process restarts, so it starts empty
        // on every run and not just on a full scan. Orphan resolution reads the set later in the same
        // run, so the reset belongs here rather than anywhere after the batch pass.
        // _scanDepotListings holds only depots that got their first owner in this scan, so it resets
        // with the scanned set before every run.
        _scannedApps.Clear();
        _scanDepotListings.Clear();

        CancellationTokenSource runCts;
        try
        {
            runCts = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(_cancellationTokenSource.Token, cancellationToken)
                : CancellationTokenSource.CreateLinkedTokenSource(_cancellationTokenSource.Token);
        }
        catch (ObjectDisposedException)
        {
            runCts = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : new CancellationTokenSource();
        }
        _currentRebuildCts = runCts;

        async Task RunAsync()
        {
            await using var reporter = CreateTrackedRebuildReporter(runCts, runNotice);

            try
            {
                await reporter.StartAsync(new Dictionary<string, object?>
                {
                    ["scanMode"] = _activeDepotScanMode,
                });
                _currentPicsOperationId = reporter.OperationId;
                // Lets a caller hold the queue lock until this run is registered, and no longer.
                started?.TrySetResult(reporter.OperationId);

                await ConnectAndBuildIndexAsync(incrementalOnly, reporter.Token).ConfigureAwait(false);
                _logger.LogInformation("PICS crawl completed successfully");
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Steam PICS depot crawl canceled");
                // Also a run stopped while it connects.
                _currentStatus = DepotScanPhase.Canceled;
                _depotRunFailures.TryRemove(reporter.OperationId, out var failure);
                await reporter.CompleteAsync(
                    success: false,
                    error: failure,
                    canceled: failure is null,
                    stageKey: failure is null
                        ? "signalr.depotMapping.canceled"
                        : "signalr.depotMapping.failed",
                    context: CreateDepotContext(errorDetail: failure));
            }
            catch (LockBusyException ex)
            {
                _logger.LogError(ex, "Steam PICS depot crawl stopped: another depot mapping write holds the mapping table");
                _currentStatus = DepotScanPhase.Failed;
                _lastErrorMessage = ex.Message;
                await reporter.CompleteAsync(
                    success: false,
                    error: "signalr.depotMapping.mappingWriteBusy",
                    stageKey: "signalr.depotMapping.mappingWriteBusy",
                    context: CreateDepotContext());
            }
            catch (SteamLogonException ex)
            {
                _logger.LogError(ex, "Steam PICS depot crawl failed during Steam logon ({Result})", ex.Result);
                _currentStatus = DepotScanPhase.Failed;
                _lastErrorMessage = ex.Message;
                await reporter.CompleteFailedAsync(
                    new RunWarning(ex.StageKey, new Dictionary<string, object?> { ["result"] = ex.Result }),
                    CreateDepotContext());
            }
            catch (AsyncJobFailedException ex)
            {
                _logger.LogError(ex, "Steam PICS depot crawl failed");
                _currentStatus = DepotScanPhase.Failed;
                _lastErrorMessage = ex.Message;
                await reporter.CompleteFailedAsync(RunWarning.FromKey("errors.steam.connectionFailed"), CreateDepotContext());
            }
            catch (Exception ex) when (RefusalReason(ex) is { } reason)
            {
                _logger.LogError(ex, "Steam PICS depot crawl failed");
                _currentStatus = DepotScanPhase.Failed;
                _lastErrorMessage = ex.Message;
                await reporter.CompleteFailedAsync(reason, CreateDepotContext());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Steam PICS depot crawl failed");
                _currentStatus = DepotScanPhase.Failed;
                _lastErrorMessage = ex.Message;
                await reporter.CompleteAsync(
                    success: false,
                    error: ex.Message,
                    stageKey: "signalr.depotMapping.failed",
                    context: CreateDepotContext(errorDetail: ex.Message));
            }
            finally
            {
                // A sign-in can hold the gate for minutes; it then owns the session, so the crawl leaves it and
                // ends instead of waiting.
                var version = Interlocked.Read(ref _sessionVersion);
                if (!_hasPendingLoginOwner && _steamClient?.IsConnected == true
                    && await _sessionGate.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
                {
                    try
                    {
                        if (!_hasPendingLoginOwner && version == Interlocked.Read(ref _sessionVersion))
                        {
                            _intentionalDisconnect = true;
                            await DisconnectAsync();
                        }
                    }
                    finally { _sessionGate.Release(); }
                }

                _depotRunFailures.TryRemove(reporter.OperationId, out _);
                // Unpublished before it is disposed, so a sign-out never finds a disposed source to cancel.
                ReleaseDepotLock();
                runCts.Dispose();
            }
        }

        // A manual "rebuild now" bypasses the scheduled base loop that normally flips the running state.
        // Raise the schedule/activity broadcast before starting the worker so manual rebuilds light the
        // depot status dot immediately and an instantly terminating worker cannot clear the state first.
        RaiseExecutionStateChanged();
        _currentBuildTask = Task.Run(async () =>
        {
            try
            {
                await RunAsync();
            }
            finally
            {
                started?.TrySetResult(null);
            }
        }, CancellationToken.None);
        return true;
    }

    /// <summary>
    /// Takes the single depot-run flag, with a conflict hold beside it, or answers false while another depot run
    /// holds it. Both stay until <see cref="ReleaseDepotLock"/> at the end of the run's own code: a force stop
    /// ends the run's card at once while its code may still be finishing, and the hold keeps every conflict
    /// check seeing the run until then, so a request made meanwhile waits on a card and starts after it.
    /// </summary>
    private bool TryTakeDepotLock()
    {
        if (Interlocked.CompareExchange(ref _rebuildActive, 1, 0) != 0) return false;
        try
        {
            // The checker is a singleton (Program.cs registration), so every conflict check reads this hold.
            using var scope = _scopeFactory.CreateScope();
            _depotRunHold = scope.ServiceProvider.GetRequiredService<IOperationConflictChecker>().HoldRun(
                OperationType.DepotMapping, [ConflictScope.Bulk()], () => _currentPicsOperationId ?? Guid.Empty);
            return true;
        }
        catch
        {
            // No run starts, so nothing else would free the flag.
            Interlocked.Exchange(ref _rebuildActive, 0);
            throw;
        }
    }

    /// <summary>
    /// Ends a depot run at the end of its own code, on every exit: clears what it published, frees the flag,
    /// then drops the hold, which wakes the requests waiting on it.
    /// </summary>
    private void ReleaseDepotLock()
    {
        _currentRebuildCts = null;
        _currentMappingReporter = null;
        _currentPicsOperationId = null;
        _picsCrawlRunning = false;
        // Taken before the flag frees: a run that starts right after it installs a hold of its own.
        var hold = Interlocked.Exchange(ref _depotRunHold, null);
        Interlocked.Exchange(ref _rebuildActive, 0);
        hold?.Dispose();
        RaiseExecutionStateChanged();
    }

    /// <summary>
    /// Starts a depot crawl with its conflict check and its start under the operation queue's lock.
    /// A crawl blocked by another job waits on the queue's card and starts when that job ends.
    /// Returns whether a crawl started now; false when one was already running or this one is waiting.
    /// </summary>
    public async Task<bool> StartRebuildThroughQueueAsync(bool incrementalOnly, RunNotice notice, CancellationToken cancellationToken)
    {
        IOperationWaitlist queue;
        using (var scope = _scopeFactory.CreateScope())
        {
            queue = scope.ServiceProvider.GetRequiredService<IOperationWaitlist>();
        }

        var started = false;

        // A crawl joins only a crawl of the same mode; a full crawl asked during an incremental one runs after it.
        var requestKey = DepotMappingRequestKey.Crawl(incrementalOnly);
        var conflict = await queue.StartUnlessBusyAsync(
            OperationType.DepotMapping, ConflictScope.Bulk(),
            async () =>
            {
                Guid? operationId = await StartRebuildAsync(incrementalOnly, notice, cancellationToken);
                started = operationId is not null;
                return operationId;
            },
            requestKey, cancellationToken);
        if (conflict != null)
        {
            // A crawl blocked by another job waits on the queue's card and starts when that job ends.
            // The caller's token belongs to a request or schedule tick that has ended by the time a
            // waiting crawl starts; the crawl's own card cancels it from then on.
            await queue.EnqueueAsync(
                OperationType.DepotMapping, ConflictScope.Bulk(), "Depot Mapping",
                async () =>
                {
                    Guid? operationId = await StartRebuildAsync(incrementalOnly, notice, CancellationToken.None);
                    started = operationId is not null;
                    return operationId;
                },
                requestKey,
                reportRefusal: false, notice: notice, target: null, cancellationToken);
        }

        return started;
    }

    internal async Task<Guid?> StartRebuildAsync(
        bool incrementalOnly,
        RunNotice notice,
        CancellationToken cancellationToken)
    {
        TaskCompletionSource<Guid?> registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryStartRebuild(incrementalOnly, notice: notice, started: registered, cancellationToken: cancellationToken))
        {
            return null;
        }

        // A run that failed before it registered resolves null and did no work.
        return await registered.Task;
    }

    /// <summary>
    /// Cancel the current PICS rebuild if one is running
    /// </summary>
    /// <returns>
    /// False both when there was no rebuild to cancel and when the cancel itself failed. A caller
    /// that needs the rebuild actually stopped has to read the crawl's own status, not this.
    /// </returns>
    public async Task<bool> CancelRebuildAsync()
    {
        lock (_baselineLock)
        {
            if (_baselineCommitted) return false;
        }
        if (!IsRebuildRunning || _currentRebuildCts == null)
        {
            return false;
        }

        var operationId = _currentPicsOperationId;

        try
        {
            _logger.LogInformation("Canceling active PICS rebuild (operationId: {OperationId})", operationId);

            // The crawl's token stops its own waits. Shared connection waits may belong to a sign-in.

            if (_currentPicsOperationId.HasValue)
            {
                _depotRunFailures.TryRemove(_currentPicsOperationId.Value, out _);
            }
            _currentMappingReporter?.RequestCancellation();
            _currentRebuildCts.Cancel();


            // The DepotMappingComplete SignalR notification is sent by RunAsync when it catches
            // the OperationCanceledException, so we don't send it here to avoid duplicates.

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error canceling PICS rebuild");
            return false;
        }
    }

    private MappingOperationReporter CreateDepotMappingReporter(
        RunNotice notice,
        CancellationToken cancellationToken) =>
        new(
            _notifications,
            _operationTracker,
            MappingOperations.Steam,
            notice,
            _logger,
            CreateDepotPayloadFactories(),
            cancellationToken: cancellationToken);

    /// <summary>
    /// The reporter every rebuild-style depot run uses (PICS, GitHub, local import, apply-to-downloads),
    /// published as the current run's. The run releases its tracking fields and the rebuild flag itself, in
    /// <see cref="ReleaseDepotLock"/> at the end of its code, not when its card ends: a force stop ends the card
    /// while the code may still be finishing.
    /// </summary>
    private MappingOperationReporter CreateTrackedRebuildReporter(CancellationTokenSource runCts, RunNotice notice)
    {
        MappingOperationReporter reporter = CreateDepotMappingReporter(notice, runCts.Token);
        _currentMappingReporter = reporter;
        return reporter;
    }

    /// <summary>
    /// The sign-in the status shows. A saved login that cannot be read counts as none, so the status still answers; the
    /// Steam logon still refuses with the reason.
    /// </summary>
    public bool HasReadableSteamLogin
    {
        get
        {
            try
            {
                return IsSteamAuthenticated;
            }
            catch (Exception ex) when (ex is ServiceUnavailableException or IOException)
            {
                // The login store has already logged the reason.
                return false;
            }
        }
    }

    private ScheduledRunPayloadFactories CreateDepotPayloadFactories() =>
        new(
            started => new DepotMappingStarted(
                started.ServiceKey,
                started.OperationId,
                started.StageKey,
                started.Context,
                _activeDepotScanMode,
                DateTime.UtcNow,
                TotalApps: ContextInt(started.Context, "totalApps"),
                ProcessedApps: ContextInt(started.Context, "processedApps")),
            progress => new DepotMappingProgress(
                progress.ServiceKey,
                progress.OperationId,
                progress.Status,
                progress.StageKey,
                progress.PercentComplete,
                progress.Context,
                _activeDepotScanMode,
                DateTime.UtcNow,
                TotalApps: ContextInt(progress.Context, "totalApps"),
                ProcessedApps: ContextInt(progress.Context, "processedApps"),
                TotalBatches: ContextInt(progress.Context, "totalBatches"),
                ProcessedBatches: ContextInt(progress.Context, "processedBatches"),
                DepotMappingsFound: ContextInt(progress.Context, "depotMappingsFound"),
                FailedBatches: ContextInt(progress.Context, "failedBatches"),
                RemainingApps: ContextInt(progress.Context, "remainingApps"),
                IsReconnecting: ContextBool(progress.Context, "isReconnecting"),
                ReconnectAttempt: ContextNullableInt(progress.Context, "reconnectAttempt"),
                MaxReconnectAttempts: ContextNullableInt(progress.Context, "maxReconnectAttempts"),
                ProcessedMappings: ContextInt(progress.Context, "processedMappings"),
                TotalMappings: ContextInt(progress.Context, "totalMappings"),
                MappingsApplied: ContextInt(progress.Context, "mappingsApplied")),
            complete => new DepotMappingComplete(
                complete.OperationId,
                complete.Success,
                complete.Status,
                complete.Canceled,
                TotalMappings: ContextNullableInt(complete.Context, "totalMappings") ?? _emitTotalMappings,
                DownloadsUpdated: ContextNullableInt(complete.Context, "mappingsApplied") ?? _emitDownloadsUpdated,
                ScanMode: _activeDepotScanMode,
                Error: complete.Error,
                Timestamp: DateTime.UtcNow,
                StageKey: complete.StageKey,
                PercentComplete: complete.PercentComplete,
                Context: complete.Context,
                DepotMappingsFound: ContextNullableInt(complete.Context, "depotMappingsFound"),
                TotalApps: ContextNullableInt(complete.Context, "totalApps"),
                TotalBatches: ContextNullableInt(complete.Context, "totalBatches")));

    private Dictionary<string, object?> CreateDepotContext(
        int? depotMappingsFound = null,
        int? totalMappings = null,
        int? processedMappings = null,
        int? mappingsApplied = null,
        bool isReconnecting = false,
        int? reconnectAttempt = null,
        string? errorDetail = null) =>
        new()
        {
            ["totalApps"] = _totalAppsToProcess,
            ["processedApps"] = _processedApps,
            ["totalBatches"] = _totalBatches,
            ["processedBatches"] = _processedBatches,
            ["depotMappingsFound"] = depotMappingsFound ?? _depotToAppMappings.Count,
            ["remainingApps"] = Math.Max(0, _totalAppsToProcess - _processedApps),
            ["totalMappings"] = totalMappings ?? 0,
            ["processedMappings"] = processedMappings ?? 0,
            ["mappingsApplied"] = mappingsApplied ?? 0,
            ["isReconnecting"] = isReconnecting,
            ["reconnectAttempt"] = reconnectAttempt,
            ["maxReconnectAttempts"] = isReconnecting ? MaxBatchConnectionRetries : null,
            ["errorDetail"] = errorDetail,
            ["scanMode"] = _activeDepotScanMode,
        };

    private static int ContextInt(Dictionary<string, object?>? context, string key) =>
        ContextNullableInt(context, key) ?? 0;

    /// <summary>
    /// Null when the key is absent, or when its value is not a number this progress context can
    /// read. The three caught exceptions are the ones <see cref="Convert.ToInt32(object)"/> raises
    /// for a value that is simply the wrong shape, which is an ordinary thing for the untrusted
    /// context dictionary to hold; anything else is a fault in our own code and still propagates.
    /// Deliberately not logged, since a line per non-numeric key would drown the run.
    /// </summary>
    private static int? ContextNullableInt(Dictionary<string, object?>? context, string key)
    {
        if (context?.TryGetValue(key, out var value) != true || value is null)
        {
            return null;
        }

        try
        {
            return Convert.ToInt32(value);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException)
        {
            return null;
        }
    }

    private static bool ContextBool(Dictionary<string, object?>? context, string key) =>
        context?.TryGetValue(key, out var value) == true && value is bool flag && flag;

    private async Task ConnectAndBuildIndexAsync(bool incrementalOnly, CancellationToken cancellationToken)
    {
        try
        {
            // Steam ended an earlier session, not the saved sign-in, so each scan starts on the account again.
            _sessionReplaced = false;
            await EnsureSessionAsync(cancellationToken);
            await BuildDepotIndexAsync(incrementalOnly, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Cancellation is expected - don't retry, just rethrow
            throw;
        }
    }

    /// <summary>
    /// Build depot index by querying PICS for all apps
    /// </summary>
    private async Task BuildDepotIndexAsync(bool incrementalOnly, CancellationToken cancellationToken)
    {
        var finished = false;
        try
        {
            (List<uint> appIds, bool isIncremental) = await PrepareForScanAsync(incrementalOnly, cancellationToken);
            await ProcessAppBatchesAsync(appIds, cancellationToken);
            await FinalizeAndNotifyAsync(isIncremental, cancellationToken);
            finished = true;
        }
        catch (OperationCanceledException)
        {
            // Cancellation is expected - don't log as error
            _logger.LogDebug("Depot mapping scan was canceled");
            // The phase and the notification are set by RunAsync when it catches this exception
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error building depot index");

            // Terminal DepotMappingComplete (error) is emitted by the onTerminalEmit closure inside
            // CompleteOperation. The exception propagates to RunAsync, which sets the phase and error and
            // passes ex.Message as the error to CompleteOperation, so the closure reconstructs the same
            // wire message/error.

            // Re-throw the exception so calling code knows the operation failed
            throw;
        }
        finally
        {
            // A full crawl empties the maps before it lists apps, and an incremental crawl can leave
            // newly discovered owners or orphan results in memory before finishing. A scan that stops
            // early would leave them ahead of the table, so the progress count and readiness read the
            // table again. The crawl still holds the depot lock here, so no other depot run can start
            // before this read lands.
            if (!finished)
            {
                await ReadMappingsBackAsync("an unfinished crawl");
            }
        }
    }

    /// <summary>
    /// Prepare for depot index scan: load existing data, determine scan mode, and enumerate app IDs
    /// </summary>
    private async Task<(List<uint> appIds, bool isIncremental)> PrepareForScanAsync(bool incrementalOnly, CancellationToken cancellationToken)
    {
        await PinBaselineAsync(cancellationToken);
        var baseline = await GetDepotBaselineAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (incrementalOnly && !baseline.HasUsableBaseline)
            throw new InvalidOperationException("A full scan or a committed depot snapshot is required before incremental updates");
        _currentStatus = DepotScanPhase.Connecting;
        _lastErrorMessage = null; // Clear previous errors when starting new scan
        _logger.LogInformation("Starting to build depot index via Steam PICS (incremental={Incremental}, Current mappings in memory: {Count})...",
            incrementalOnly, _depotToAppMappings.Count);

        // Check if we already have data loaded in memory (fast)
        // Use in-memory count if available, otherwise estimate from database (non-blocking for logging)
        int estimatedDatabaseDepotCount = _depotToAppMappings.Count;
        if (estimatedDatabaseDepotCount == 0)
        {
            // Only do database count if memory is empty - run in background for logging
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scopedDb = _scopeFactory.CreateScopedDbContext();
                    int dbCount = await scopedDb.DbContext.SteamDepotMappings.CountAsync(cancellationToken);
                    _logger.LogInformation("Database has {Count} depot mappings", dbCount);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Failed to count database depot mappings");
                }
            }, cancellationToken);
        }

        // Load existing data from JSON file if it exists
        var existingData = await _picsDataService.LoadFromJsonAsync();
        // The file read takes no token; a run stopped during it ends here, before it clears or loads the maps.
        cancellationToken.ThrowIfCancellationRequested();
        bool hasExistingJsonData = existingData?.DepotMappings?.Any() == true;
        bool hasExistingDatabaseData = estimatedDatabaseDepotCount > 1000; // Require substantial database data (not just a few mappings)
        bool hasExistingData = hasExistingJsonData || hasExistingDatabaseData;

        _logger.LogInformation("Existing data check: JSON={HasJson} ({JsonCount} mappings), Database={HasDb} ({DbCount} mappings)",
            hasExistingJsonData, existingData?.DepotMappings?.Count ?? 0, hasExistingDatabaseData, estimatedDatabaseDepotCount);

        if (!incrementalOnly)
        {
            // Full rebuild - start fresh, don't load change number
            _logger.LogInformation("Starting full PICS generation (will use Web API for app enumeration)");
            _depotToAppMappings.Clear();
            _appNames.Clear();
            _storedOwners = new Dictionary<uint, uint>(_depotOwners);
            foreach (UndecidedDepot depot in existingData?.Metadata?.UndecidedDepots ?? [])
            {
                if (_storedOwners.GetValueOrDefault(depot.DepotId) == depot.OwnerAppId) _storedOwners.Remove(depot.DepotId);
            }
            // Owners and depot names are added with TryAdd during the crawl, so a value carried over
            // from the previous catalog would never be replaced and would be written back out as part
            // of the rebuilt mappings.
            _depotOwners.Clear();
            _depotNames.Clear();
            _appTypes.Clear();
            _lastChangeNumberSeen = 0; // Reset to ensure Web API enumeration is used
            // Downloads keep their names here; they are renamed only after the crawl's mappings are saved.
        }
        else if (incrementalOnly)
        {
            // For incremental updates, load existing mappings and change number
            _logger.LogInformation("Incremental update mode - loading existing data");
            _storedOwners = [];

            // Load existing mappings from database first
            await LoadDepotMappingsAsync(cancellationToken: cancellationToken);
            _logger.LogInformation("Loaded {Count} mappings from database into memory", _depotToAppMappings.Count);

            // Load change number from JSON if available
            if (hasExistingJsonData && existingData?.Metadata != null)
            {
                _lastChangeNumberSeen = baseline.LastChangeNumber;
                _logger.LogInformation("Loaded change number {ChangeNumber} from JSON metadata", _lastChangeNumberSeen);

                // Merge existing depot mappings from JSON (only if not already loaded from database)
                if (_depotToAppMappings.Count == 0)
                {
                    var (jsonMappingsMerged, _) = MergeDepotMappingsFromJson(existingData);
                    if (jsonMappingsMerged > 0)
                    {
                        _logger.LogInformation("Merged {Count} existing mappings from JSON (database was empty)", jsonMappingsMerged);
                    }
                }
            }

            _logger.LogInformation("Starting incremental update with {Count} existing depot mappings", _depotToAppMappings.Count);
        }

        // Enumerate every appid by crawling the PICS changelist
        List<uint> appIds = await GetAppIdsViaPicsAsync(cancellationToken, incrementalOnly);
        _pendingBefore = [.. existingData?.Metadata?.PendingAppIds ?? []];
        _undecidedInFile = [.. existingData?.Metadata?.UndecidedDepots ?? []];
        // The owner rule goes on with the listing an earlier run left, unless the table names another owner by now.
        foreach (UndecidedDepot depot in _undecidedInFile)
        {
            if (_depotOwners.GetOrAdd(depot.DepotId, depot.OwnerAppId) != depot.OwnerAppId) continue;
            _depotToAppMappings.GetOrAdd(depot.DepotId, _ => new HashSet<uint>()).UnionWith([depot.OwnerAppId, depot.GameAppId]);
            _scanDepotListings[depot.DepotId] = new ScanDepotListing(depot.GameAppId, depot.OwnerAppId, HasMultipleGames: false);
        }
        // The apps an earlier run could not read come first: Steam lists them again only after their next change. A run
        // canceled before its import can also have left a game whose name the table does not hold.
        IEnumerable<uint> namelessGames = _undecidedInFile
            .Select(depot => depot.GameAppId)
            .Where(appId => !_appNames.ContainsKey(appId));
        appIds = _pendingBefore.Union(namelessGames).Union(appIds).ToList();
        _logger.LogInformation("Retrieved {Count} app IDs from PICS", appIds.Count);

        return (appIds, incrementalOnly);
    }

    /// <summary>
    /// Process app batches: fetch product info, scan depots, and send progress updates
    /// </summary>
    private async Task ProcessAppBatchesAsync(List<uint> appIds, CancellationToken cancellationToken)
    {
        // The total counts the work actually scheduled for a batch: every id here is chunked into a batch below, and
        // the apps discovered mid-run are counted as they join a batch.
        List<uint[]> allBatches = appIds.Chunk(UseAnonymousSession() ? AppBatchSize : HashBatchSize).ToList();

        _totalAppsToProcess = appIds.Count;
        _processedApps = 0;
        _totalBatches = allBatches.Count;
        _processedBatches = 0;
        _failedPicsBatches = 0;
        _failedOrphanBatches = 0;
        _askedApps.Clear();
        _appsThisSession = 0;
        _tokenRefusedApps.Clear();
        _currentStatus = DepotScanPhase.Processing;

        // Reset session start count to track new mappings found
        _sessionStartDepotCount = _depotToAppMappings.Count;
        _logger.LogInformation("Session start depot count: {Count}", _sessionStartDepotCount);

        _logger.LogInformation("Processing {BatchCount} appinfo batches via PICS", allBatches.Count);

        foreach (var batch in allBatches)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Every id in the batch is finished work for this run once the run takes the batch on: Steam describes it,
            // reports it unknown, or leaves it for the next run. Crediting only the apps Steam described left
            // remainingApps parked above zero for the rest of the run.
            _processedApps += batch.Length;

            try
            {
                _logger.LogTrace("Processing batch {BatchNum}/{TotalBatches} with {AppCount} apps",
                    _processedBatches + 1, allBatches.Count, batch.Length);

                // Fetch product info (tokens + requests + product info) in one call
                IReadOnlyList<SteamApps.PICSProductInfoCallback> productCallbacks = await FetchProductInfoBatchAsync(batch, cancellationToken);

                int appsInThisBatch = 0, unknownInThisBatch = 0;
                var dlcAppsToScan = new List<uint>();

                foreach (var cb in productCallbacks)
                {
                    appsInThisBatch += cb.Apps.Count;
                    unknownInThisBatch += cb.UnknownApps.Count;

                    foreach (var app in cb.Apps.Values)
                    {
                        var dlcList = ProcessAppDepots(app);
                        dlcAppsToScan.AddRange(dlcList);
                    }
                }

                // Process DLC apps found in this batch
                if (dlcAppsToScan.Count > 0)
                {
                    _logger.LogInformation("Found {Count} DLC apps to scan in this batch", dlcAppsToScan.Count);

                    // A failed DLC fetch leaves this batch's DLC depots unmapped; it counts the batch once,
                    // so the warning's count stays within its total.
                    if (await FetchSubBatchAsync(dlcAppsToScan, cancellationToken)) _failedPicsBatches++;
                }

                _logger.LogTrace(
                    "Received product info for {Apps} apps, {Unknown} unknown across {Parts} parts",
                    appsInThisBatch, unknownInThisBatch, productCallbacks.Count);

                _processedBatches++;

                // Send SignalR progress updates EVERY batch to keep connection alive
                // This prevents SignalR/HTTP connection timeouts during long-running PICS scans
                double percentComplete = (_processedBatches * 100.0 / allBatches.Count);

                // Send progress via SignalR
                await SendDepotMappingProgressAsync();

                // Log progress every 50 batches (JSON save deferred to FinalizeAndNotifyAsync)
                if (_processedBatches % 50 == 0)
                {
                    _logger.LogInformation(
                        "Processed {Processed}/{Total} batches ({Percent:F1}%); depot mappings found={Mappings}",
                        _processedBatches,
                        allBatches.Count,
                        percentComplete,
                        _depotToAppMappings.Count);
                }

                // No adaptive delay - PostgreSQL MVCC handles concurrency; Steam API rate-limits via error responses
            }
            catch (OperationCanceledException)
            {
                // Cancellation is expected, just rethrow
                throw;
            }
            catch (Exception ex) when (!IsSessionFatal(ex))
            {
                // Session-fatal failures abort the crawl - the session could not be
                // re-established even after FetchProductInfoBatchAsync's retries, so every
                // later batch would fail the same way. Anything else is a per-batch hiccup.
                _failedPicsBatches++;
                _logger.LogWarning(ex, "Failed to process batch {Batch}/{Total}. Continuing...",
                    _processedBatches + 1, allBatches.Count);
            }
        }
    }

    /// <summary>
    /// Finalize depot index build: save to JSON/database, apply mappings, and send completion notification
    /// </summary>
    private async Task FinalizeAndNotifyAsync(bool incrementalOnly, CancellationToken cancellationToken)
    {
        _currentStatus = DepotScanPhase.Saving;
        _logger.LogInformation("Depot index built. Total depot mappings: {Count}", _depotToAppMappings.Count);

        HashSet<uint> queriedOwners = [];
        await ApplyOwnerRuleAsync(queriedOwners, cancellationToken);

        // Send progress update for post-processing phase
        await SendPostProcessingProgressAsync(
            80,
            _depotToAppMappings.Count,
            "signalr.depotMapping.saving");

        // Final save - use merge for incremental, full save for complete rebuild
        await SaveAllMappingsToJsonAsync(incrementalOnly, cancellationToken);

        // Resolve orphan depots BEFORE DB import: depots observed in Downloads but not found during PICS enumeration
        // This handles delisted/removed games whose depots are still served by the lancache
        // Must run while Steam connection is still active (before disconnect in RunAsync.finally)
        _currentStatus = DepotScanPhase.ResolvingOrphans;
        await SendPostProcessingProgressAsync(
            85,
            _depotToAppMappings.Count,
            "signalr.depotMapping.resolvingOrphans");
        List<uint> askedOrphanDepots = [];
        HashSet<uint> savedUnreadApps = UnreadApps();
        try
        {
            await ResolveOrphanDepotsAsync(askedOrphanDepots, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Orphan depot resolution failed (non-fatal)");
            _failedOrphanBatches++;
        }
        List<uint> orphanDepotIds = askedOrphanDepots.Where(_scanDepotListings.ContainsKey).ToList();
        if (orphanDepotIds.Count > 0)
        {
            _logger.LogInformation("Resolved {Count} orphan depots - saving updated mappings", orphanDepotIds.Count);
        }
        bool ownersUpdated = await ApplyOwnerRuleAsync(queriedOwners, cancellationToken);
        if (orphanDepotIds.Count > 0 || ownersUpdated || !UnreadApps().SetEquals(savedUnreadApps)) await SaveAllMappingsToJsonAsync(incrementalOnly, cancellationToken);

        _currentStatus = DepotScanPhase.Importing;
        await SendPostProcessingProgressAsync(
            90,
            _depotToAppMappings.Count,
            "signalr.depotMapping.importing");

        // Single DB import - includes both main scan results and any orphan-resolved mappings
        try
        {
            await ImportJsonToDatabaseAsync(cancellationToken);
            _logger.LogInformation("Database import completed successfully");

            // Tag orphan-resolved mappings with a distinct source so their rows say how they were found
            if (orphanDepotIds.Count > 0)
            {
                using var scopedDb = _scopeFactory.CreateScopedDbContext();
                var orphanDepotIdsLong = orphanDepotIds.Select(id => (long)id).ToList();
                await scopedDb.DbContext.SteamDepotMappings
                    .Where(m => orphanDepotIdsLong.Contains(m.DepotId))
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.Source, "orphan-resolved"), cancellationToken);
                _logger.LogInformation("Tagged {Count} orphan depot mapping(s) with source 'orphan-resolved'", orphanDepotIds.Count);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Database import failed");
            throw;
        }

        // Auto-apply depot mappings to downloads after PICS data is ready
        _currentStatus = DepotScanPhase.ApplyingMappings;
        await SendPostProcessingProgressAsync(
            95,
            _depotToAppMappings.Count,
            "signalr.depotMapping.applyingToDownloads");
        _logger.LogInformation("Automatically applying depot mappings after PICS completion");

        // A full crawl holds only what it found, while the table also holds every other source's
        // mappings; naming from the table renames a depot whose owner changed and keeps the names of
        // depots only another source maps.
        if (!incrementalOnly)
        {
            await LoadDepotMappingsAsync(replace: true, cancellationToken);
        }
        else
        {
            // An incremental pass keeps the app a download already has. While a depot was undecided, its downloads were
            // named after its first owner, so they go along when it goes to the game.
            using ScopedDbContext scopedDb = _scopeFactory.CreateScopedDbContext();
            foreach (UndecidedDepot depot in _undecidedInFile)
            {
                uint owner = _depotOwners[depot.DepotId];
                if (owner == depot.OwnerAppId) continue;

                string? ownerName = _appNames.GetValueOrDefault(owner);
                await scopedDb.DbContext.Downloads
                    .Where(d => d.DepotId == depot.DepotId && d.SteamAppId == depot.OwnerAppId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(d => d.SteamAppId, owner)
                        .SetProperty(d => d.GameName, ownerName)
                        .SetProperty(d => d.GameImageUrl, (string?)null), cancellationToken);
            }
        }
        var (downloadsUpdated, downloadsNotFound) = await ApplyDepotMappingsAsync(
            _currentMappingReporter,
            progressStart: 95,
            progressEnd: 99,
            replace: !incrementalOnly,
            cancellationToken: cancellationToken);

        // Capture the success metrics BY VALUE so the onTerminalEmit closure (which fires exactly
        // once inside CompleteOperation, after RunAsync sets success=true) builds the typed
        // DepotMappingComplete record with the same wire shape the old inline anon emitted here.
        var totalMappings = _depotToAppMappings.Count;
        _emitTotalMappings = totalMappings;
        _emitDownloadsUpdated = downloadsUpdated;
        var changeNumber = _lastChangeNumberSeen;
        var reporter = _currentMappingReporter
            ?? throw new InvalidOperationException("Depot mapping operation is not active");
        HashSet<uint> unreadApps = UnreadApps();
        List<UndecidedDepot> undecidedDepots = UndecidedDepots();
        if (!_pendingBefore.IsSubsetOf(unreadApps) || _undecidedInFile.Except(undecidedDepots).Any())
        {
            // The table and the downloads hold what this scan learned, so the file can stop listing it.
            await _picsDataService.SavePendingAsync(unreadApps.ToList(), undecidedDepots, cancellationToken);
        }
        if (unreadApps.Count > 0)
        {
            _logger.LogInformation("{Count} apps could not be read; the next scan asks for them again", unreadApps.Count);
        }
        if (_tokenRefusedApps.Count > 0)
        {
            _logger.LogInformation("Steam refused the access token of {Count} apps, so their depots are not known", _tokenRefusedApps.Count);
        }
        if (_failedPicsBatches > 0)
        {
            reporter.SetWarning(new RunWarning(
                "common.notifications.warnings.depotBatchesFailed",
                new Dictionary<string, object?> { ["failed"] = _failedPicsBatches, ["total"] = _totalBatches }));
        }
        // A failed batch leaves its apps unread, so the larger number names every lookup once.
        int failedLookups = Math.Max(_failedOrphanBatches, unreadApps.Except(_pendingBefore).Count());
        if (failedLookups > 0)
        {
            reporter.SetWarning(new RunWarning(
                "common.notifications.warnings.orphanDepotsNotResolved",
                new Dictionary<string, object?> { ["count"] = failedLookups }));
        }
        await reporter.CompleteAsync(
            success: true,
            stageKey: "signalr.depotMapping.finalized",
            context: CreateDepotContext(
                depotMappingsFound: _emitTotalMappings,
                totalMappings: _emitTotalMappings,
                mappingsApplied: _emitDownloadsUpdated),
            commit: () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                UpdateLastCrawlTime(changeNumber, fullScan: !incrementalOnly);
                _currentStatus = DepotScanPhase.Completed;
            });
    }

    /// <summary>The lowest game that lists a depot and the lowest app that is named as its owner, each 0 for none.</summary>
    private readonly record struct ScanDepotListing(uint FirstGameAppId, uint DefiningOwnerAppId, bool HasMultipleGames);

    private static bool IsGameAppType(string? appType) =>
        string.Equals(appType, "game", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether an app keeps a depot it lends to a single game. A tool, for one, does not.</summary>
    private bool KeepsLentDepots(uint appId)
    {
        _appTypes.TryGetValue(appId, out string? appType);
        return IsGameAppType(appType)
            || string.Equals(appType, "dlc", StringComparison.OrdinalIgnoreCase)
            || string.Equals(appType, "music", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The owner of a new depot after one more app listed it: the app named as its owner, else the lowest game that lists
    /// it, else the lowest app that does. The published depot list chooses the same way.
    /// </summary>
    private static uint SelectListedOwner(ScanDepotListing listing, uint currentOwner, uint appId) => listing switch
    {
        { DefiningOwnerAppId: not 0 } => listing.DefiningOwnerAppId,
        { FirstGameAppId: not 0 } => listing.FirstGameAppId,
        _ => Math.Min(currentOwner, appId)
    };

    private async Task<bool> FetchSubBatchAsync(List<uint> appsToScan, CancellationToken cancellationToken)
    {
        // Process follow-up apps (DLC and depot owners) in smaller sub-batches
        var appsToFetch = appsToScan.Distinct().ToList();
        var appBatches = appsToFetch.Chunk(50).ToList();

        // DLC and owner apps surface mid-run and the crawl fetches them, so the total has
        // to grow with them. Crediting them against a total that never contained them is
        // what pushed processedApps past totalApps and finished the bar early.
        _totalAppsToProcess += appsToFetch.Count;

        var batchFailed = false;
        foreach (var appBatch in appBatches)
        {
            _processedApps += appBatch.Length;

            try
            {
                IReadOnlyList<SteamApps.PICSProductInfoCallback> productCallbacks = await FetchProductInfoBatchAsync(appBatch, cancellationToken);

                foreach (var cb in productCallbacks)
                {
                    foreach (var app in cb.Apps.Values)
                    {
                        ProcessAppDepots(app);  // Do not scan nested DLCs recursively
                    }
                }

                // No delay between app batches - PostgreSQL MVCC handles concurrency without file locking
            }
            catch (OperationCanceledException)
            {
                // Cancellation is expected, just rethrow
                throw;
            }
            catch (Exception ex) when (!IsSessionFatal(ex))
            {
                // Session-fatal failures abort the crawl - the session could not be
                // re-established, so every later batch would fail the same way.
                // Anything else is a per-batch hiccup.
                batchFailed = true;
                _logger.LogWarning(ex, "Failed to process app sub-batch. Continuing...");
            }
        }

        return batchFailed;
    }

    private async Task<bool> ApplyOwnerRuleAsync(
        HashSet<uint> queriedOwners,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            List<uint> missingOwners = _scanDepotListings.Values
                .Where(listing => listing.DefiningOwnerAppId != 0
                    && listing.FirstGameAppId != 0
                    && !listing.HasMultipleGames
                    && !_appTypes.ContainsKey(listing.DefiningOwnerAppId)
                    && !queriedOwners.Contains(listing.DefiningOwnerAppId))
                .Select(listing => listing.DefiningOwnerAppId)
                .Distinct()
                .ToList();
            if (missingOwners.Count == 0)
            {
                break;
            }

            foreach (uint[] chunk in missingOwners.Chunk(50))
            {
                queriedOwners.UnionWith(chunk);
                try
                {
                    if (await FetchSubBatchAsync(chunk.ToList(), cancellationToken)) _failedOrphanBatches++;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to read type for {Count} depot owner app(s)", chunk.Length);
                    _failedOrphanBatches++;
                }
            }
        }

        bool updated = false;
        HashSet<uint> unreadApps = UnreadApps();
        List<UndecidedDepot> undecidedDepots = UndecidedDepots();
        HashSet<uint> undecidedDepotIds = [.. undecidedDepots.Select(depot => depot.DepotId)];
        foreach ((uint depotId, ScanDepotListing listing) in _scanDepotListings)
        {
            // An unread owner keeps its depot until a scan has read it (UndecidedDepots).
            if (listing.DefiningOwnerAppId == 0 || unreadApps.Contains(listing.DefiningOwnerAppId)) continue;

            // An unread app may list the depot too, so one the table held under its owner is not taken from it either.
            bool goesToItsGame = listing.FirstGameAppId != 0 && !listing.HasMultipleGames
                && !KeepsLentDepots(listing.DefiningOwnerAppId)
                && !undecidedDepotIds.Contains(depotId)
                && (_storedOwners.GetValueOrDefault(depotId) != listing.DefiningOwnerAppId
                    || unreadApps.All(appId => appId == listing.FirstGameAppId));
            uint desiredOwner = goesToItsGame ? listing.FirstGameAppId : listing.DefiningOwnerAppId;

            if (_depotOwners.TryGetValue(depotId, out uint currentOwner) && currentOwner != desiredOwner)
            {
                _depotToAppMappings.GetOrAdd(depotId, _ => new HashSet<uint>()).Add(desiredOwner);
                _depotOwners[depotId] = desiredOwner;
                updated = true;
            }
        }
        // The scan that gives such a depot to its game takes the game's name from this row.
        foreach (UndecidedDepot depot in undecidedDepots)
        {
            _depotToAppMappings[depot.DepotId].Add(depot.GameAppId);
        }

        return updated;
    }

    private List<uint> ProcessAppDepots(SteamApps.PICSProductInfoCallback.PICSProductInfo app)
    {
        var dlcAppIdsToScan = new List<uint>();
        // Nothing is known about an app without a text: it gets no type and stays unread.
        if (IsUnread(app)) return dlcAppIdsToScan;
        // Steam hides the depots of an app whose token it refused. Asking again gives the same answer, so the app counts as read.
        if (app.MissingToken) _tokenRefusedApps.Add(app.ID);

        try
        {
            var appId = app.ID;
            var kv = app.KeyValues;

            var appinfo = kv["appinfo"];
            var common = appinfo != KeyValue.Invalid ? appinfo["common"] : kv["common"];
            var depots = appinfo != KeyValue.Invalid ? appinfo["depots"] : kv["depots"];

            var appName = common?["name"]?.AsString();
            string? answeredType = common?["type"]?.AsString()?.ToLowerInvariant();
            if (answeredType != null)
            {
                _appTypes[appId] = answeredType;
            }
            // An answer without a type keeps the one an earlier answer gave.
            string appType = _appTypes.GetOrAdd(appId, "unknown");
            if (appName != null)
            {
                _appNames[appId] = appName;
            }

            // Extract DLC list for DLC depot discovery
            var listofdlc = common?["listofdlc"];
            if (listofdlc != KeyValue.Invalid && listofdlc?.Children != null)
            {
                foreach (var dlcChild in listofdlc.Children)
                {
                    if (uint.TryParse(dlcChild.AsString(), out var dlcAppId) && dlcAppId != 0)
                    {
                        // Add DLC to scan list if not already processed
                        if (!_appNames.ContainsKey(dlcAppId))
                        {
                            dlcAppIdsToScan.Add(dlcAppId);
                        }
                    }
                }
            }

            if (depots == KeyValue.Invalid || depots.Children == null)
            {
                // Fetched once: a nameless owner app with no depots is not added again by a later batch.
                _scannedApps.Add(appId);
                return dlcAppIdsToScan;
            }

            foreach (var child in depots.Children)
            {
                if (!uint.TryParse(child.Name, out var depotId) || depotId == 0)
                    continue;

                var ownerFromPics = AsUInt(child["depotfromapp"]);
                var ownerAppId = ownerFromPics ?? appId;
                uint definingOwner = ownerFromPics.HasValue && ownerFromPics.Value != appId ? ownerFromPics.Value : 0;

                // Self-referencing depots (depot ID = app ID) are valid owner depots
                // This includes both base games and DLCs
                var set = _depotToAppMappings.GetOrAdd(depotId, _ => new HashSet<uint>());
                set.Add(ownerAppId);

                // Store the owner app for this depot; record listing state only for depots that get
                // their first owner in this scan so an incremental scan keeps existing table owners.
                if (_depotOwners.TryAdd(depotId, ownerAppId))
                {
                    uint firstGame = IsGameAppType(appType) ? appId : 0;
                    _scanDepotListings[depotId] = new ScanDepotListing(firstGame, definingOwner, HasMultipleGames: false);
                }
                else if (_scanDepotListings.TryGetValue(depotId, out ScanDepotListing existing))
                {
                    uint firstGame = existing.FirstGameAppId;
                    bool hasMultipleGames = existing.HasMultipleGames;
                    if (IsGameAppType(appType))
                    {
                        if (firstGame == 0)
                        {
                            firstGame = appId;
                        }
                        else if (firstGame != appId)
                        {
                            hasMultipleGames = true;
                            firstGame = Math.Min(firstGame, appId);
                        }
                    }

                    uint newDefiningOwner = existing.DefiningOwnerAppId;
                    if (definingOwner != 0 && (newDefiningOwner == 0 || definingOwner < newDefiningOwner))
                    {
                        newDefiningOwner = definingOwner;
                    }

                    var listing = new ScanDepotListing(firstGame, newDefiningOwner, hasMultipleGames);
                    _scanDepotListings[depotId] = listing;
                    _depotOwners[depotId] = SelectListedOwner(listing, _depotOwners[depotId], appId);
                }

                // Extract and store depot name from PICS (e.g., "Ubisoft Connect PC Client Content")
                var depotName = child["name"]?.AsString();
                if (!string.IsNullOrEmpty(depotName))
                {
                    _depotNames.TryAdd(depotId, depotName);
                }

                // Queue owner app for scanning if we don't have its name yet
                // This handles redistributables/launchers (e.g., Ubisoft Connect, Rockstar Launcher)
                if (ownerFromPics.HasValue && !_appNames.ContainsKey(ownerAppId) && !_scannedApps.Contains(ownerAppId)
                    && !dlcAppIdsToScan.Contains(ownerAppId))
                {
                    dlcAppIdsToScan.Add(ownerAppId);
                }
            }

            _scannedApps.Add(appId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Warning: Error processing app {AppId}", app.ID);
        }

        return dlcAppIdsToScan;
    }

    /// <summary>
    /// Enumerate app IDs via PICS changes or Web API fallback.
    ///
    /// SECONDARY VIABILITY CHECK (during execution):
    /// - If incrementalOnly=true (automatic scans): Throws exception if Steam requires full scan
    /// - If incrementalOnly=false (manual scans): Lists every app through the Web API
    ///
    /// This is separate from the pre-flight check in the controller because:
    /// 1. Automatic scheduled scans don't go through the controller viability check
    /// 2. Provides a safety net if Steam conditions change during scan startup
    /// 3. For manual full scans, user has already been informed - just proceed with Web API
    /// </summary>
    private async Task<List<uint>> GetAppIdsViaPicsAsync(CancellationToken cancellationToken, bool incrementalOnly = false)
    {
        if (_steamApps is null)
        {
            throw new InvalidOperationException("SteamApps handler not ready.");
        }

        var allApps = new HashSet<uint>();

        // Check if we have existing data
        if (incrementalOnly && _lastChangeNumberSeen == 0)
        {
            throw new InvalidOperationException("A full scan or a committed depot snapshot is required before incremental updates");
        }

        // For full scans, use Web API to enumerate all apps first, then PICS for depot info
        if (!incrementalOnly)
        {
            _logger.LogInformation("Full scan requested - enumerating all apps via Web API V2/V1");
            try
            {
                List<uint> webApiAppIds = await GetAppIdsViaWebApiAsync(cancellationToken);

                // Success! Add all app IDs to our collection
                foreach (var appId in webApiAppIds)
                {
                    allApps.Add(appId);
                }

                _logger.LogInformation("Successfully enumerated {Count} apps via Web API - will now query PICS for depot information", webApiAppIds.Count);

                // IMPORTANT: Get and save current change number for future incremental updates
                // Even though we're using Web API for app enumeration, we still need the PICS change number
                uint latestChangeNumber = await GetPicsChangeNumberAsync(cancellationToken);

                if (latestChangeNumber > _lastChangeNumberSeen)
                {
                    _lastChangeNumberSeen = latestChangeNumber;
                    _logger.LogInformation("Initialized change number to {ChangeNumber} for future incremental updates", _lastChangeNumberSeen);
                }

                // Skip the PICS changes loop and go directly to processing the apps we got from Web API
                var appList = allApps.OrderBy(id => id).ToList();
                return appList;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The person canceled the run (X or force stop); wrapping the cancel would end the card red.
                throw;
            }
            catch (Exception webApiEx) when (webApiEx is SteamLogonException || RefusalReason(webApiEx) is not null)
            {
                throw;
            }
            catch (Exception webApiEx)
            {
                _logger.LogError(webApiEx, "Failed to enumerate via Web API for full scan");
                throw new ServiceUnavailableException(webApiEx.Message, webApiEx)
                {
                    StageKey = "errors.steam.connectionFailed"
                };
            }
        }

        // For incremental updates, use PICS changes
        uint since = _lastChangeNumberSeen;

        // Get current change number
        uint currentChangeNumber = await GetPicsChangeNumberAsync(cancellationToken);

        _logger.LogInformation("Incremental update from saved change #{FromChange} to #{CurrentChange}", since, currentChangeNumber);

        uint? emptySince = null;
        while (since < currentChangeNumber)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var currentSince = since;
            var changes = await RunPicsWithRecoveryAsync(async () =>
            {
                var job = _steamApps.PICSGetChangesSince(currentSince, true, true);
                return await WaitForCallbackAsync(job, cancellationToken);
            }, "PICS incremental changes", cancellationToken);

            // Steam knows the change number but refuses to list that many changed apps at once, and the
            // request takes no upper bound to split it by, so the changed apps come from their own change numbers.
            if (!changes.RequiresFullUpdate && changes.RequiresFullAppUpdate)
            {
                allApps.UnionWith(await GetAppsChangedSinceAsync(currentSince, currentChangeNumber, cancellationToken));
                since = currentChangeNumber;
                break;
            }

            if (changes.RequiresFullUpdate)
            {
                // Steam is requesting a full update - this means the change gap is too large, and an
                // incremental crawl stops here; only a full scan lists every app
                _logger.LogWarning("PICS requesting full update - change gap is too large for incremental scan.");
                _lastScanWasForced = true; // Mark that scan was forced to be full

                throw new InvalidOperationException("Steam requires a full scan - change gap is too large for incremental update. Please download the latest depot mappings by choosing 'Download from GitHub', or run a full scan instead.");
            }

            foreach (var change in changes.AppChanges)
            {
                allApps.Add(change.Key);
            }

            var last = changes.LastChangeNumber;
            if (last <= since)
            {
                if (changes.AppChanges.Count == 0)
                {
                    // Steam can leave changes out of one answer, so only a second empty one lets the scan go on past them.
                    if (emptySince == since) since += 500;
                    else emptySince = since;
                    await Task.Delay(100, cancellationToken);
                    continue;
                }
                last = (uint)Math.Min((long)currentChangeNumber, (long)since + Math.Max(1, changes.AppChanges.Count));
            }

            since = last;

            if (allApps.Count >= 500000)
                break;

            await Task.Delay(100, cancellationToken);
        }

        // The next scan starts at this number, so it is the last one read; the step over empty answers can end past the newest.
        uint lastRead = Math.Min(since, currentChangeNumber);
        if (lastRead > _lastChangeNumberSeen)
        {
            _lastChangeNumberSeen = lastRead;
            _logger.LogInformation("Updated change number to {ChangeNumber} for this crawl", _lastChangeNumberSeen);
        }

        var list = allApps.ToList();
        list.Sort();

        _logger.LogInformation("PICS enumeration complete. Found {Count} apps", list.Count);
        return list;
    }

    /// <summary>
    /// Lists the apps the depot mappings know whose PICS change number is past <paramref name="since"/>.
    /// A metadata-only request carries each app's change number without its app info and needs no access token.
    /// Apps the mappings do not know yet are listed by the next run in which they change, or by a full scan.
    /// </summary>
    private async Task<List<uint>> GetAppsChangedSinceAsync(uint since, uint currentChangeNumber, CancellationToken cancellationToken)
    {
        var knownApps = _depotToAppMappings.Values.SelectMany(apps => apps)
            .Concat(_depotOwners.Values)
            .Distinct()
            .Order()
            .ToList();

        var changedApps = new List<uint>();
        foreach (var batch in knownApps.Chunk(AppBatchSize))
        {
            var callbacks = await RunPicsWithRecoveryAsync(async () =>
            {
                var requests = batch.Select(appId => new SteamApps.PICSRequest(appId));
                var job = _steamApps!.PICSGetProductInfo(requests, Enumerable.Empty<SteamApps.PICSRequest>(), metaDataOnly: true);
                return await WaitForProductInfoAsync(job, cancellationToken);
            }, "PICS change number batch", cancellationToken);

            foreach (var callback in callbacks)
            {
                changedApps.AddRange(callback.Apps.Values
                    .Where(app => app.ChangeNumber > since)
                    .Select(app => app.ID));
            }
        }

        _logger.LogInformation(
            "Steam would not list the apps changed from #{FromChange} to #{CurrentChange}; {Changed} of {Known} known apps changed in that range",
            since, currentChangeNumber, changedApps.Count, knownApps.Count);
        return changedApps;
    }

    /// <summary>
    /// Enumerate all app IDs via Steam Web API V2/V1 for a full crawl
    /// Falls back from V2 (no auth) to V1 (with API key)
    /// </summary>
    private async Task<List<uint>> GetAppIdsViaWebApiAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Attempting to enumerate app IDs via Steam Web API (V2/V1 fallback)");

        // Check if Web API is operational (force refresh to ensure latest configuration)
        SteamWebApiService.ApiStatus status = await _steamWebApiService.GetApiStatusAsync(forceRefresh: true, cancellationToken);

        if (status.FailureReason is { } reason)
        {
            _logger.LogWarning("Steam Web API is not operational ({StageKey})", reason.StageKey);
            throw new ServiceUnavailableException("Steam Web API is not operational.")
            {
                StageKey = reason.StageKey,
                Context = new Dictionary<string, object?>(reason.Context)
            };
        }

        // Get app list from Web API (V2 or V1 with key)
        List<SteamWebApiService.SteamApp>? apps = await _steamWebApiService.GetAppListAsync(cancellationToken);

        if (apps == null || apps.Count == 0)
        {
            _logger.LogError("Steam Web API returned no apps");
            throw new ServiceUnavailableException("Steam Web API returned no apps")
            {
                StageKey = "errors.steam.connectionFailed"
            };
        }

        _logger.LogInformation("Steam Web API enumeration complete using {Version}. Found {Count} apps",
            status.Version, apps.Count);

        // Convert to app IDs only
        var appIds = apps.Select(a => (uint)a.AppId).OrderBy(id => id).ToList();
        return appIds;
    }

    private async Task<T> WaitForCallbackAsync<T>(AsyncJob<T> job, CancellationToken cancellationToken) where T : CallbackMsg
    {
        if (_manager is null)
        {
            throw new InvalidOperationException("Callback manager not initialized.");
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobId = job.JobID;

        Action<T>? handler = null;
        handler = callback =>
        {
            if (callback.JobID == jobId)
            {
                tcs.TrySetResult(callback);
            }
        };

        using var subscription = _manager.Subscribe(handler!);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Use longer timeout for PICS operations which can be slow with unreliable connections
        TimeSpan limit = TimeSpan.FromMinutes(5);
        linkedCts.CancelAfter(limit);
        // SteamKit2 stops tracking a job at its own 10 s default, and a failure Steam reports after that is lost.
        job.Timeout = limit;
        Task<T> outcome = job.ToTask();

        while (!tcs.Task.IsCompleted)
        {
            // A dropped connection kills the in-flight PICS job - waiting for the callback would
            // just burn the timeout. Fail fast so the caller (FetchProductInfoBatchAsync) can
            // re-establish the session and re-issue the job.
            if (!_isLoggedOn || _steamClient?.IsConnected != true)
            {
                throw new SteamConnectionLostException("Lost connection to Steam during PICS operation");
            }

            _manager.RunWaitCallbacks(TimeSpan.FromMilliseconds(50));
            // A job Steam reports as failed gets no callback; only its own task says so.
            if (outcome.IsFaulted && !tcs.Task.IsCompleted)
            {
                throw new AsyncJobFailedException("Steam dropped the PICS request");
            }
            // A job Steam answered in the same turn its limit fired was answered; the loop returns it.
            if (linkedCts.Token.IsCancellationRequested && !tcs.Task.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The limit ran out, not the run: Steam never answered this job, which is a failure, not a cancel.
                throw new TimeoutException($"Steam did not answer the PICS request within {limit.TotalMinutes:0} minutes");
            }
            await Task.Yield();
        }

        return await tcs.Task;
    }

    private async Task<IReadOnlyList<SteamApps.PICSProductInfoCallback>> WaitForProductInfoAsync(
        AsyncJobMultiple<SteamApps.PICSProductInfoCallback> job,
        CancellationToken cancellationToken)
    {
        if (_manager is null)
        {
            throw new InvalidOperationException("Callback manager not initialized.");
        }

        var callbacks = new List<SteamApps.PICSProductInfoCallback>();
        var jobId = job.JobID;
        var isCompleted = false;

        Action<SteamApps.PICSProductInfoCallback>? handler = null;
        handler = callback =>
        {
            if (callback.JobID == jobId)
            {
                callbacks.Add(callback);
                if (!callback.ResponsePending) // This is the final callback
                {
                    isCompleted = true;
                }
            }
        };

        using var subscription = _manager.Subscribe(handler!);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var limit = TimeSpan.FromMinutes(10);
        linkedCts.CancelAfter(limit); // batches can be slow, especially with reconnections
        // SteamKit2 stops tracking a job at its own 10 s default, and a failure Steam reports after that is lost.
        job.Timeout = limit;
        Task<AsyncJobMultiple<SteamApps.PICSProductInfoCallback>.ResultSet> outcome = job.ToTask();

        while (!isCompleted && !linkedCts.Token.IsCancellationRequested)
        {
            // Fail fast on a dropped connection - the in-flight job is dead and the caller
            // (FetchProductInfoBatchAsync) re-establishes the session and re-issues the batch.
            // Previously this loop had no connection check and burned the full 10-minute timeout.
            if (!_isLoggedOn || _steamClient?.IsConnected != true)
            {
                throw new SteamConnectionLostException("Lost connection to Steam during PICS operation");
            }

            _manager.RunWaitCallbacks(TimeSpan.FromMilliseconds(100));
            // A job Steam reports as failed gets no last callback. Its task faults when no part had arrived, and
            // ends with Failed set when some had.
            if (!isCompleted && (outcome.IsFaulted || (outcome.IsCompletedSuccessfully && (await outcome).Failed)))
            {
                throw new AsyncJobFailedException("Steam dropped the PICS request");
            }
            await Task.Yield();
        }

        // A job Steam answered in the same turn its limit fired was answered; the loop returns it.
        if (!isCompleted && linkedCts.Token.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The limit ran out, not the run: Steam never answered this job, which is a failure, not a cancel.
            throw new TimeoutException($"Steam did not answer the PICS request within {limit.TotalMinutes:0} minutes");
        }
        // Return a new list to avoid collection modification exceptions if late callbacks arrive
        return callbacks.ToList().AsReadOnly();
    }

    private static uint? AsUInt(KeyValue kv)
    {
        if (kv == KeyValue.Invalid || kv.Value == null) return null;
        if (uint.TryParse(kv.AsString() ?? string.Empty, out var v) && v != 0) return v;
        return null;
    }

    /// <summary>
    /// Send SignalR progress update for depot mapping operations.
    /// Centralizes the progress notification pattern used across Pics.cs, Mapping.cs, and Connection.cs.
    /// </summary>
    private async Task SendDepotMappingProgressAsync(bool isReconnecting = false, int? reconnectAttempt = null)
    {
        var reporter = _currentMappingReporter;
        if (reporter is null)
        {
            return;
        }

        var percent = _totalBatches > 0
            ? _processedBatches * 75.0 / _totalBatches
            : 0;
        await reporter.ReportAsync(
            percent,
            isReconnecting ? "signalr.depotMapping.reconnecting" : "signalr.depotMapping.batchProgress",
            CreateDepotContext(
                isReconnecting: isReconnecting,
                reconnectAttempt: reconnectAttempt));
    }

    /// <summary>
    /// Send SignalR progress update during post-processing phases (after batch loop)
    /// </summary>
    private async Task SendPostProcessingProgressAsync(
        double percentComplete,
        int depotMappingsFound,
        string stageKey)
    {
        var reporter = _currentMappingReporter;
        if (reporter is null)
        {
            return;
        }

        await reporter.ReportAsync(
            percentComplete,
            stageKey,
            CreateDepotContext(depotMappingsFound));
    }
}
