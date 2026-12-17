using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;

namespace LancacheManager.Core.Services.SteamKit2;

public partial class SteamKit2Service
{
    public string ScheduleServiceKey => "depotMapping";

    // The depot-mapping pipeline already emits Started/Progress/Complete lifecycle events; opting in
    // lets the Schedules UI expose the Notifications control and lets a run be gated to silent.
    protected override bool SupportsNotifications => true;

    // Routine background chore: scheduled runs stay quiet by default; manually triggered runs
    // still notify.
    protected override NotificationMode DefaultNotificationMode => NotificationMode.Manual;

    /// <summary>Terminal stage keys for a scheduled run that stopped before doing any depot work.</summary>
    private const string SteamUnreachableSkipStageKey = "signalr.depotMapping.skippedSteamUnreachable";
    private const string FullScanRequiredSkipStageKey = "signalr.depotMapping.scan.skippedFullRequired";

    /// <summary>
    /// Reports a run that stopped before starting any depot work. Epic and Xbox already terminate
    /// this way when their own preconditions are not met, so Run Now on this service says what
    /// happened instead of returning in silence. No progress is reported first, so the run ends at 0%
    /// rather than claiming work it never did, and the notification mode still gates the card - an
    /// automatic tick on the Manual default stays quiet.
    /// </summary>
    private async Task ReportRunSkippedAsync(string stageKey, CancellationToken cancellationToken)
    {
        // The notice carries the Hidden flag too, so a Hidden schedule draws nothing here.
        await using MappingOperationReporter reporter = CreateDepotMappingReporter(CurrentRunNotice, cancellationToken);
        reporter.SuppressProgress();
        await reporter.StartAsync(CreateDepotContext());
        await reporter.CompleteSkippedAsync(stageKey, CreateDepotContext());
    }

    /// <summary>
    /// Reports a run that could not begin its depot work at all. Kept separate from
    /// <see cref="ReportRunSkippedAsync"/> because nothing here is a normal "nothing to do" - calling
    /// these skipped would hide a real failure behind the same wording a signed-out mapping run uses.
    /// </summary>
    private async Task ReportRunFailedAsync(string error, CancellationToken cancellationToken)
    {
        await using MappingOperationReporter reporter = CreateDepotMappingReporter(CurrentRunNotice, cancellationToken);
        reporter.SuppressProgress();
        await reporter.StartAsync(CreateDepotContext());
        await reporter.CompleteAsync(
            success: false,
            error: error,
            context: CreateDepotContext(errorDetail: error));
    }

    /// <summary>
    /// Reports a run that could not start because something it needs is missing (Steam not reachable).
    /// Red, named by its key; a run with nothing to do still reports skipped. The stage key
    /// rides as the error too, so the run row, another browser and Schedule History keep the reason in the
    /// reader's language.
    /// </summary>
    private async Task ReportRunNotStartedAsync(string stageKey, CancellationToken cancellationToken)
    {
        await using MappingOperationReporter reporter = CreateDepotMappingReporter(CurrentRunNotice, cancellationToken);
        reporter.SuppressProgress();
        await reporter.StartAsync(CreateDepotContext());
        await reporter.CompleteAsync(success: false, stageKey: stageKey, error: stageKey, context: CreateDepotContext());
    }

    /// <summary>
    /// Called by the ConfigurableScheduledService base class on each interval tick.
    /// Checks preconditions and triggers a PICS crawl if appropriate.
    /// </summary>
    protected override async Task ExecuteWorkAsync(CancellationToken cancellationToken)
    {
        // If initialization failed (e.g. DB was unavailable), retry it before doing any work
        if (!_initialized)
        {
            _logger.LogInformation("SteamKit2Service was not initialized - retrying initialization");
            await InitializeAsync(cancellationToken);
            if (!_initialized)
            {
                _logger.LogWarning("SteamKit2Service initialization retry failed - will try again on next tick");
                await ReportRunFailedAsync(
                    "Depot mapping could not start: the service failed to initialize", cancellationToken);
                return;
            }
            _logger.LogInformation("SteamKit2Service initialization succeeded on retry");
        }

        if (_cancellationTokenSource.Token.IsCancellationRequested || !_isRunning)
        {
            return;
        }

        // A fresh install's setup wizard runs the first depot mapping itself, so a tick before setup is
        // finished waits without a card.
        if (!_stateService.GetSetupCompleted())
        {
            return;
        }

        // Use configured scan mode for automatic scheduled scans
        if (!IsRebuildRunning)
        {
            var scanType = CrawlModeLabel(_crawlIncrementalMode);
            _logger.LogInformation("Starting scheduled {ScanType} PICS update", scanType);

            // Check if GitHub mode - download from GitHub instead of connecting to Steam
            if (IsGithubMode(_crawlIncrementalMode))
            {
                _logger.LogInformation("[GitHub Mode] Downloading depot data from GitHub (no Steam connection)");
                // Pass the trigger this loop iteration actually resolved (matching the non-GitHub
                // dispatch below). Hardcoding Scheduled here made a Run Now look automatic, so the
                // Manual notification mode gated every event of a user-requested import away.
                var notice = CurrentRunNotice;
                var trigger = CurrentRunTrigger;
                IOperationWaitlist queue;
                using (var scope = _scopeFactory.CreateScope())
                {
                    queue = scope.ServiceProvider.GetRequiredService<IOperationWaitlist>();
                }

                Task<bool>? import = null;

                // The import never joins a crawl, nor a crawl the import: each is other work.
                var conflict = await queue.StartUnlessBusyAsync(
                    OperationType.DepotMapping, ConflictScope.Bulk(),
                    async () =>
                    {
                        (Guid? operationId, Task<bool> startedImport) = await StartGitHubImportAsync(trigger, notice, cancellationToken);
                        import = startedImport;
                        return operationId;
                    },
                    new DepotMappingRequestKey(DepotMappingWork.GitHubImport), cancellationToken);
                if (conflict != null)
                {
                    // An import blocked by another job waits on the queue's card and starts when that job ends.
                    // The caller's token belongs to a request or schedule tick that has ended by the time a
                    // waiting import starts; the import's own card cancels it from then on.
                    var queueResponse = await queue.EnqueueAsync(
                        OperationType.DepotMapping, ConflictScope.Bulk(), "Depot Mapping",
                        async () =>
                        {
                            (Guid? operationId, Task<bool> startedImport) = await StartGitHubImportAsync(trigger, notice, CancellationToken.None);
                            import = startedImport;
                            return operationId;
                        },
                        new DepotMappingRequestKey(DepotMappingWork.GitHubImport),
                        reportRefusal: false, notice: notice, target: null, cancellationToken);
                    // The queue's re-check starts the import at once when the blocker ended meanwhile; this
                    // tick then ends with that import, as an unblocked one does.
                    if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
                    {
                        return;
                    }
                }

                var success = await import!;

                if (success)
                {
                    _logger.LogInformation("[GitHub Mode] Depot data updated successfully and last crawl time persisted");
                }
                else
                {
                    _logger.LogWarning("[GitHub Mode] Failed to download depot data - will retry on next scheduled check");
                }

                return;
            }

            // Resolve the run once. Hybrid picks incremental or full from the clock, so asking twice
            // could have the viability gate judge one run and TryStartRebuild start the other, which
            // is how an incremental crawl would get past the gate that exists to stop it.
            var incremental = IsIncrementalMode(
                _crawlIncrementalMode, _stateService.GetLastFullPicsCrawl(), DateTime.UtcNow);

            // For automatic incremental scans, check viability first
            if (incremental)
            {
                try
                {
                    _logger.LogInformation("Checking incremental scan viability before starting scheduled scan");
                    long version;
                    lock (_baselineLock) version = _baselineVersion;
                    IncrementalViabilityCheck viability = await CheckViabilityAsync(cancellationToken);
                    lock (_baselineLock)
                    {
                        if (version != _baselineVersion || IsRebuildRunning) return;
                    }

                    // Check if there was a connection/network error during viability check
                    if (!string.IsNullOrEmpty(viability.Error))
                    {
                        _logger.LogWarning("Scheduled incremental scan skipped - failed to connect to Steam: {Error}", viability.Error);
                        _logger.LogInformation("Will retry on next scheduled check. If this persists, check network connectivity and Steam service status.");
                        await ReportRunNotStartedAsync(SteamUnreachableSkipStageKey, cancellationToken);
                        return;
                    }

                    // Hybrid runs the full crawl it owns when the Steam Web API can list every app. Without
                    // that list a full crawl would clear the loaded mappings and fail on every tick, so
                    // Hybrid skips and asks for a full scan as the other modes do.
                    var hybrid = viability.WillTriggerFullScan && IsHybridMode(_crawlIncrementalMode);
                    if (hybrid && (await _steamWebApiService.GetApiStatusAsync(cancellationToken: cancellationToken)).IsFullyOperational)
                    {
                        lock (_baselineLock)
                        {
                            if (version != _baselineVersion || IsRebuildRunning) return;
                        }

                        _logger.LogInformation("Steam requires a full scan - Hybrid mode runs the full crawl now");
                        incremental = false;
                    }
                    // Check if Steam requires a full scan (change gap too large)
                    else if (viability.WillTriggerFullScan)
                    {
                        _logger.LogWarning("Scheduled incremental scan skipped - Steam requires full scan (change gap: {ChangeGap}). User must manually trigger a full scan.", viability.ChangeGap);
                        lock (_baselineLock)
                        {
                            if (version != _baselineVersion || IsRebuildRunning) return;
                            _automaticScanSkipped = true;
                            // Keep the same two figures the event below carries, so the schedules list can
                            // reopen the prompt with them after a reload has thrown the event away.
                            _skippedScanChangeGap = viability.ChangeGap;
                            _skippedScanEstimatedApps = viability.EstimatedAppsToScan;
                        }

                        // Carry the measured gap and app estimate so the client can report what was
                        // actually found instead of standing in a fixed number of its own.
                        await _notifications.NotifyAllAsync(SignalREvents.AutomaticScanSkipped, new
                        {
                            stageKey = "signalr.depotMapping.scan.skippedFullRequired",
                            context = new Dictionary<string, object?>
                            {
                                ["changeGap"] = viability.ChangeGap,
                                ["estimatedAppsToScan"] = viability.EstimatedAppsToScan
                            },
                            timestamp = DateTime.UtcNow
                        });

                        // The event above drives the full-scan prompt; this terminal is what the
                        // Schedules card reads, so a Run Now here reports the same outcome the other
                        // mapping services do rather than appearing to have done nothing.
                        await ReportRunSkippedAsync(FullScanRequiredSkipStageKey, cancellationToken);
                        return;
                    }
                    else
                    {
                        // Viability check passed - reset the flag since incremental is now viable
                        _logger.LogInformation("Incremental scan is viable, proceeding with scheduled scan");
                    }
                }
                // A shutdown or a canceled run is not a failed run; the base class reports it as such.
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Unexpected exception during viability check, skipping scheduled scan");
                    await ReportRunFailedAsync(ex.Message, cancellationToken);
                    return;
                }
            }

            if (await StartRebuildThroughQueueAsync(incremental, CurrentRunNotice, cancellationToken))
            {
                // Await the background task so the base class sets LastRunUtc and fires the run-end
                // ServiceExecutionStateChanged broadcast only after the actual PICS crawl finishes -
                // not immediately after TryStartRebuild returns.
                if (_currentBuildTask is not null)
                {
                    await _currentBuildTask;
                }

            }
        }
    }

    internal async Task<(Guid? OperationId, Task<bool> ImportTask)> StartGitHubImportAsync(
        RunTrigger trigger,
        RunNotice notice,
        CancellationToken cancellationToken)
    {
        TaskCompletionSource<Guid?> registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> import = ImportFromGitHubAsync(trigger, notice, started: registered, cancellationToken: cancellationToken);
        await Task.WhenAny(registered.Task, import);
        Guid? operationId = registered.Task.IsCompleted ? await registered.Task : null;
        return (operationId, import);
    }

    /// <summary>
    /// Check if crawl mode is Hybrid (incremental runs with a weekly full crawl)
    /// </summary>
    private static bool IsHybridMode(object mode)
    {
        // Handle JsonElement (from JSON deserialization when target type is object)
        if (mode is JsonElement jsonElement)
        {
            return jsonElement.ValueKind == JsonValueKind.String && jsonElement.GetString() == "hybrid";
        }

        return mode?.ToString() == "hybrid";
    }

    /// <summary>
    /// Enable periodic PICS crawls after initial depot data has been set up.
    /// Now simply ensures the scheduling interval is non-zero so the base class loop runs.
    /// </summary>
    public void EnablePeriodicCrawls()
    {
        if (ConfiguredInterval.TotalHours > 0)
        {
            _logger.LogInformation("Periodic crawls already enabled (interval: {Hours} hour(s))", ConfiguredInterval.TotalHours);
            return;
        }

        // Re-enable with default interval if currently disabled
        var savedInterval = _stateService.GetCrawlIntervalHours();
        var interval = savedInterval > 0 ? savedInterval : 1.0;
        _logger.LogInformation("Enabling periodic PICS crawls with interval: {Hours} hour(s)", interval);
        UpdateInterval(TimeSpan.FromHours(interval));
    }

    /// <summary>
    /// Update the last crawl time to now (used after manual data imports like GitHub downloads)
    /// </summary>
    public void UpdateLastCrawlTime(uint changeNumber, bool fullScan = false)
    {
        if (changeNumber == 0) throw new InvalidOperationException("A successful depot checkpoint requires a positive change number");
        lock (_baselineLock)
        {
            var completedAt = DateTime.UtcNow;
            _stateService.UpdateState(state =>
            {
                state.LastPicsChangeNumber = changeNumber;
                state.LastPicsCrawl = completedAt;
                state.HasDataLoaded = true;
                if (fullScan) state.LastFullPicsCrawl = completedAt;
                state.RequiresFullScan = false;
                state.LastViabilityCheck = null;
                state.LastViabilityCheckChangeNumber = 0;
                state.ViabilityChangeGap = 0;
            });
            _lastChangeNumberSeen = changeNumber;
            _lastCrawlTime = completedAt;
            _baselineVersion++;
            _baselineCommitted = true;
            ClearScanSkippedFlag();
        }
    }

    /// <summary>
    /// Clear the automatic scan skipped flag (used after manual actions like GitHub downloads or forced scans)
    /// </summary>
    public void ClearScanSkippedFlag()
    {
        lock (_baselineLock)
        {
            _automaticScanSkipped = false;
            _skippedScanChangeGap = 0;
            _skippedScanEstimatedApps = 0;
        }
    }
}
