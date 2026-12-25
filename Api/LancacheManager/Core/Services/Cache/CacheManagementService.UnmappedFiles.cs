using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Core.Services;

public partial class CacheManagementService
{
    /// <summary>
    /// Counts the unmapped cache files a removal would delete now, and deletes none of them.
    /// </summary>
    /// <remarks>
    /// Holds no cache lock: the pass only reads, runs for minutes, and the conflict checker already
    /// queues it behind an unmapped removal and every other full sweep. It may run beside a game or
    /// service removal, which deletes a file before its rows, so a file that removal took is not counted.
    /// </remarks>
    public async Task<int> CountUnmappedCacheFilesAsync(
        Guid operationId,
        Func<double, string, Task> onProgress,
        CancellationToken cancellationToken,
        string? service = null)
    {
        RequireUnambiguousKeyScheme();

        var walk = new ActiveCountWalk(
            service is null ? null : ServiceOf(ConflictScope.Service(service)));
        _activeCountWalks[operationId] = walk;
        try
        {
            for (var attempt = 0; attempt <= MaxStaleCountRetries; attempt++)
            {
                lock (_unreadCounts)
                {
                    walk.Reset();
                }

                if (service is not null)
                {
                    var mode = _stateService.GetCacheRemovalMode();
                    if (await RemovalPaths.DecideAsync(service, mode, cancellationToken) == ServiceRemovalPath.Logged)
                    {
                        throw new CountPathChangedException();
                    }
                }

                var logBoundary = await ReadNewestLogEntryIdAsync(cancellationToken);

                var pass = await _gameCacheDetectionService.RunUnmappedFilesPassAsync(
                    operationId,
                    null,
                    null,
                    async (percentComplete, stageKey, context) =>
                    {
                        PublishCount(new CacheFileCountState(operationId, context, null, null, null, StageKey: stageKey));
                        await onProgress(percentComplete, stageKey);
                    },
                    cancellationToken,
                    service);

                if (TryPublishWalkResult(
                    walk,
                    new CacheFileCountState(
                        operationId,
                        null,
                        pass.EligibleFiles,
                        pass.EligibleBytes,
                        pass.EligibleByService,
                        LogBoundary: logBoundary,
                        RemovalPath: service is not null ? ServiceRemovalPath.NoLog : null)))
                {
                    return pass.EligibleFiles;
                }

                if (attempt < MaxStaleCountRetries)
                {
                    _logger.LogInformation(
                        "[UnmappedCount] Cache changed during count attempt {Attempt}; recounting",
                        attempt + 1);
                }
            }

            throw new InvalidOperationException(
                $"Unmapped cache file count remained stale after {MaxStaleCountRetries} recount(s).");
        }
        finally
        {
            _activeCountWalks.TryRemove(new KeyValuePair<Guid, ActiveCountWalk>(operationId, walk));
        }
    }

    /// <summary>
    /// Refuses the request for an unmapped removal for the reasons the run refuses it, and while a
    /// log series read before is missing, naming that series. Lists each log folder.
    /// </summary>
    internal void EnsureUnmappedFileRemovalAllowed()
    {
        EnsureUnmappedRunAllowed();

        foreach (var datasource in _datasourceService.GetDatasources())
        {
            // The request waits on the listing no longer than the log mount answers.
            LogMount.Ask(() =>
            {
                datasource.RefreshLogSources();
                return true;
            }, datasource.LogPath);
            var missing = RustLogProcessorService.MissingSeriesPositions(
                _stateService.GetLogSourcePositions(datasource.Name), datasource.LogSourceStems);
            if (missing.Count > 0)
            {
                // The run itself names this case with a key that needs no values, since a card
                // message carries none.
                var series = string.Join(", ", missing.Keys.Order(StringComparer.Ordinal));
                throw new ConflictException(
                    $"Log series {series} of datasource '{datasource.Name}' was read before and is missing.")
                {
                    StageKey = "errors.unmappedRemoval.logSeriesMissing",
                    Context = new Dictionary<string, object?>
                    {
                        ["series"] = series,
                        ["datasource"] = datasource.Name
                    }
                };
            }
        }
    }

    /// <summary>
    /// Refuses an unmapped removal before a full detection scan has measured the cache, while no
    /// download tracker child reports, or while a client download is writing to it. Memory reads only.
    /// </summary>
    private void EnsureUnmappedRunAllowed()
    {
        if (_stateService.GetGameDetectionLastFullScan() == null)
        {
            throw new ConflictException("Run a full detection scan before removing unmapped files.")
            {
                StageKey = "errors.unmappedRemoval.noFullScan"
            };
        }

        // A tracker with no reporting child has no answer, which is not a client download.
        if (_cacheScanGate.StartDownloadWatch() == null)
        {
            throw CacheScanGate.TrackerStopped();
        }

        if (_cacheScanGate.CheckDownloadRefusal() is { } downloadRefusal)
        {
            throw downloadRefusal;
        }
    }

    /// <summary>
    /// Registers the unmapped removal and runs it in the background; returns its operation id. The card
    /// always ends Completed, Failed with a reason key, or Canceled.
    /// </summary>
    internal Task<Guid?> StartUnmappedFileRemovalAsync(UnmappedFilesLimits limits, string? service = null)
    {
        var cts = new CancellationTokenSource();
        var metrics = new RemovalMetrics();
        var operationId = _operationTracker.RegisterOperation(
            OperationType.UnmappedFileRemoval,
            "Unmapped File Removal",
            cts,
            metadata: metrics,
            target: service);
        _operationTracker.UpdateProgress(operationId, 0, "signalr.unmappedRemove.running");
        // A force stop ends the card at once while the removal may still be deleting; the hold keeps every conflict
        // check seeing it until its code ends, so a job asked for meanwhile waits on a card.
        var hold = _conflictChecker.HoldRun(OperationType.UnmappedFileRemoval, [ConflictScope.Bulk()], () => operationId);

        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            var lockTaken = false;
            var removalStarted = false;
            var success = false;
            try
            {
                // Inside the try so a Stop while another removal holds the lock ends this card.
                await _cacheLock.WaitAsync(token);
                lockTaken = true;

                EnsureUnmappedRunAllowed();
                _operationStateService.SetUnmappedRemovalRunning(true);

                // A removal decides what is unclaimed from the Downloads table. Every line nginx
                // wrote before these passes start is in that table once the importer says it read
                // every log to the end; a client download from then on stops the removal, here and
                // in the pass below, so no line the table is missing can cost a file. A download
                // shows up in the watch up to about 7 seconds after its request ends, and the
                // removal also stops when the download tracker stops reporting.
                var watchStart = _cacheScanGate.StartDownloadWatch();
                using (var watch = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    var download = _cacheScanGate.WaitForDownloadAsync(watchStart, watch.Token);
                    try
                    {
                        foreach (var datasource in _datasourceService.GetDatasources())
                        {
                            token.ThrowIfCancellationRequested();
                            var read = _logProcessor.ReadToEndAsync(datasource, token);
                            if (await Task.WhenAny(read, download) == download)
                            {
                                // The read keeps going after the run stops waiting on it, so a
                                // later fault is logged here rather than lost.
                                _ = read.ContinueWith(
                                    (Task<LogReadOutcome> abandoned) => _logger.LogWarning(
                                        abandoned.Exception,
                                        "[UnmappedRemoval] Log import failed after a download stopped the run"),
                                    token,
                                    TaskContinuationOptions.OnlyOnFaulted,
                                    TaskScheduler.Default);
                                throw await download;
                            }

                            // This removal deletes every file no download names, so a log the app may not open
                            // refuses it too: its lines can name files.
                            if (await read != LogReadOutcome.EveryLogRead)
                            {
                                // A missing log is named apart from an unread one: resetting the
                                // position forgets the missing series and does not bring it back.
                                await LogMount.AskAsync(() =>
                                {
                                    datasource.RefreshLogSources();
                                    return true;
                                }, datasource.LogPath, token);
                                throw RustLogProcessorService.LogsOutOfSight(
                                    _stateService.GetLogSourcePositions(datasource.Name),
                                    datasource.LogSourceStems)
                                    ? new ConflictException(
                                        $"A log series of datasource '{datasource.Name}' is missing; mount or restore its log folder.")
                                    {
                                        StageKey = "errors.unmappedRemoval.logsMissing"
                                    }
                                    : LogsBehind(datasource.Name);
                            }
                        }
                    }
                    finally
                    {
                        await watch.CancelAsync();
                    }
                }

                if (service is not null && await RemovalPaths.HasLoggedServiceUrlsAsync(service, token))
                {
                    throw new ConflictException(
                        $"Service '{service}' was logged while the removal waited.")
                    {
                        StageKey = "signalr.serviceRemove.loggedWhileQueued"
                    };
                }

                await MarkRemovalStartAsync();
                removalStarted = true;

                var pass = await _gameCacheDetectionService.RunUnmappedFilesPassAsync(
                    operationId,
                    limits,
                    watchStart,
                    (percentComplete, _, _) =>
                    {
                        _operationTracker.UpdateProgress(operationId, percentComplete, "signalr.unmappedRemove.running");
                        return Task.CompletedTask;
                    },
                    token,
                    service);

                if (pass.OverLimit)
                {
                    _operationTracker.CompleteOperation(operationId, false, "errors.unmappedRemoval.moreThanConfirmed");
                }
                else if (pass.RemoveFailures > 0)
                {
                    _operationTracker.CompleteOperation(operationId, false, "errors.unmappedRemoval.deleteFailed");
                }
                else
                {
                    if (service is not null)
                    {
                        await DeleteDetectionAfterRemovalAsync("[UnmappedRemoval]", () => DeleteServiceDetectionAsync(service, requireNoLoggedUrls: true));
                    }

                    _operationTracker.UpdateProgress(operationId, 100, "signalr.unmappedRemove.complete");
                    _operationTracker.CompleteOperation(
                        operationId,
                        true,
                        onCompleting: _ =>
                        {
                            metrics.FilesDeleted = checked((int)pass.RemovedFiles);
                            metrics.BytesFreed = pass.RemovedBytes;
                        });
                    success = true;
                }
            }
            catch (ApiException refusal)
            {
                // A refusal is an expected answer, not a fault.
                _logger.LogInformation(
                    "[UnmappedRemoval] Run refused with {StageKey}: {Reason}", refusal.StageKey, refusal.Message);
                _operationTracker.CompleteOperation(operationId, false, refusal.StageKey);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _logger.LogInformation("[UnmappedRemoval] Run canceled");
                _operationTracker.CompleteOperation(operationId, false, canceled: true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[UnmappedRemoval] Run failed");
                _operationTracker.CompleteOperation(operationId, false, "errors.unmappedRemoval.failed");
            }
            finally
            {
                if (lockTaken)
                {
                    _operationStateService.SetUnmappedRemovalRunning(false);
                    _cacheLock.Release();
                }
                hold.Dispose();

                // The figure was marked at the start; the generation changes again for the files this run deleted
                // since then. A run refused before it started deleted nothing.
                if (removalStarted)
                {
                    try
                    {
                        await _stateService.BumpCacheGenerationAsync();
                    }
                    catch (ServiceUnavailableException ex)
                    {
                        // The files are gone whether or not the new generation reached disk, so the page is still told
                        // the run ended and drops them from its list.
                        _logger.LogWarning(ex, "[UnmappedRemoval] Could not save the cache generation after the run");
                    }

                    try
                    {
                        await _gameCacheDetectionService.RefreshDiskSummaryAndInvalidateAsync(CancellationToken.None);
                    }
                    catch (Exception error)
                    {
                        _logger.LogWarning(error, "[UnmappedRemoval] Disk summary refresh after the run failed");
                    }
                }

                await _notifications.NotifyAllAsync(
                    SignalREvents.UnmappedFileRemovalComplete,
                    new { operationId, success });
            }
        }, CancellationToken.None);

        return Task.FromResult<Guid?>(operationId);
    }

    private static ConflictException LogsBehind(string datasourceName) =>
        new($"Log ingestion is behind for datasource '{datasourceName}'; wait for it to catch up.")
        {
            StageKey = "errors.unmappedRemoval.logsBehind"
        };

    internal static ServiceUnavailableException LogCountFailed(string datasourceName) =>
        new($"The log count for datasource '{datasourceName}' could not be read.")
        {
            StageKey = "errors.logs.countFailed",
            Context = new Dictionary<string, object?> { ["datasource"] = datasourceName }
        };
}
