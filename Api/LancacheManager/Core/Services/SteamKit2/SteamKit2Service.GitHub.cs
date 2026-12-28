// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Globalization;
using System.Text.Json;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Middleware;

namespace LancacheManager.Core.Services.SteamKit2;

public partial class SteamKit2Service
{
    private readonly TimeSpan _downloadTimeout = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Downloads the published depot map and adds it to the database mappings, keeping every mapping
    /// another source found.
    /// </summary>
    public async Task<bool> ImportFromGitHubAsync(
        RunTrigger trigger = RunTrigger.Manual,
        RunNotice? notice = null,
        TaskCompletionSource<Guid?>? started = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryTakeDepotLock())
        {
            started?.TrySetResult(null);
            throw new ConflictException("A depot mapping operation is already running.")
            {
                StageKey = "errors.depot.mappingInProgress"
            };
        }
        // The progress answer must not carry the phase an earlier run ended on: a polled "completed"
        // reads as this run having finished.
        _currentStatus = DepotScanPhase.Importing;

        lock (_baselineLock) _baselineCommitted = false;

        var runNotice = notice ?? new RunNotice(EffectiveNotificationMode, trigger);
        _activeDepotScanMode = DepotScanMode.Github;
        _emitTotalMappings = 0;
        _emitDownloadsUpdated = 0;

        CancellationTokenSource runCts;
        try
        {
            runCts = CancellationTokenSource.CreateLinkedTokenSource(
                _cancellationTokenSource.Token,
                cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        _currentRebuildCts = runCts;
        await using var reporter = CreateTrackedRebuildReporter(runCts, runNotice);
        var committed = false;
        // Set while the table can hold rows the maps do not: from the table write until the reload after it.
        var mapsBehindTable = false;
        var runToken = reporter.Token;
        FileStream? downloadFile = null;

        // The stage key rides as the error too, so the run row, another browser and Schedule History keep
        // the reason in the reader's language; the values its sentence names ride in the context.
        async Task<bool> FailAsync(string stageKey, string? errorDetail = null)
        {
            await reporter.CompleteAsync(
                success: false,
                error: stageKey,
                stageKey: stageKey,
                context: CreateDepotContext(errorDetail: errorDetail));
            return false;
        }

        try
        {
            await reporter.StartAsync(
                new Dictionary<string, object?>
                {
                    ["scanMode"] = DepotScanMode.Github,
                },
                "signalr.depotMapping.github.downloading");
            _currentPicsOperationId = reporter.OperationId;
            // Lets a caller hold the queue lock until this run is registered, and no longer.
            started?.TrySetResult(reporter.OperationId);
            RaiseExecutionStateChanged();

            _logger.LogInformation(
                "[GitHub Mode] Starting depot data download (operationId: {OperationId})",
                reporter.OperationId);
            await NotifyGitHubProgressAsync(reporter, 2);

            const string githubUrl =
                "https://github.com/regix1/lancache-pics/releases/latest/download/pics_depot_mappings.json";
            using var httpClient = _httpClientFactory.CreateClient(GitHubMappingHttpClient.ClientName);
            httpClient.DefaultRequestHeaders.Add("User-Agent", "LancacheManager/1.0");
            httpClient.Timeout = Timeout.InfiniteTimeSpan;

            string downloadPath = _picsDataService.GetPicsJsonFilePath() + ".download.tmp";

            await NotifyGitHubProgressAsync(reporter, 5);
            using (CancellationTokenSource downloadTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(runToken))
            {
                downloadTimeoutCts.CancelAfter(_downloadTimeout);
                try
                {
                    using HttpResponseMessage response = await httpClient.GetAsync(
                        githubUrl,
                        HttpCompletionOption.ResponseHeadersRead,
                        downloadTimeoutCts.Token);
                    if (!response.IsSuccessStatusCode)
                    {
                        var message = $"Depot mapping download failed with HTTP {(int)response.StatusCode}";
                        _logger.LogWarning("[GitHub Mode] {Message}", message);
                        return await FailAsync(
                            "signalr.depotMapping.github.httpFailed",
                            ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
                    }

                    await NotifyGitHubProgressAsync(reporter, 8);
                    // No internal buffer: the loop writes blocks up to 80 KB, so a failed
                    // write leaves no buffered bytes for DisposeAsync to flush again.
                    downloadFile = new FileStream(
                        downloadPath,
                        FileMode.Create,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        bufferSize: 0,
                        FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                    Stream responseStream;
                    try
                    {
                        responseStream = await response.Content.ReadAsStreamAsync(downloadTimeoutCts.Token);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException && !downloadTimeoutCts.IsCancellationRequested)
                    {
                        _logger.LogError(ex, "[GitHub Mode] Network error downloading depot mappings");
                        return await FailAsync("signalr.depotMapping.github.networkError");
                    }

                    await using (responseStream)
                    {
                        byte[] buffer = new byte[81920];
                        while (true)
                        {
                            int bytesRead;
                            try
                            {
                                bytesRead = await responseStream.ReadAsync(buffer, downloadTimeoutCts.Token);
                            }
                            catch (Exception ex) when (ex is HttpRequestException or IOException && !downloadTimeoutCts.IsCancellationRequested)
                            {
                                _logger.LogError(ex, "[GitHub Mode] Network error downloading depot mappings");
                                return await FailAsync("signalr.depotMapping.github.networkError");
                            }

                            if (bytesRead == 0)
                            {
                                break;
                            }

                            await downloadFile.WriteAsync(buffer.AsMemory(0, bytesRead), downloadTimeoutCts.Token);
                        }
                    }
                }
                catch (OperationCanceledException ex) when (downloadTimeoutCts.IsCancellationRequested && !runToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "[GitHub Mode] Depot mapping download timed out");
                    return await FailAsync("signalr.depotMapping.github.timedOut");
                }
            }

            await downloadFile.FlushAsync(runToken);
            if (downloadFile.Length == 0)
            {
                return await FailAsync("signalr.depotMapping.github.emptyFile");
            }

            downloadFile.Position = 0;
            await NotifyGitHubProgressAsync(reporter, 10);
            PicsJsonData? downloadedData;
            try
            {
                downloadedData = await JsonSerializer.DeserializeAsync<PicsJsonData>(
                    downloadFile,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
                    runToken);
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "[GitHub Mode] Downloaded file is not valid JSON");
                return await FailAsync("signalr.depotMapping.github.invalidJson");
            }

            if (downloadedData?.DepotMappings is not { Count: > 0 })
            {
                return await FailAsync("signalr.depotMapping.github.noMappings");
            }

            PicsDataService.ValidateSnapshot(downloadedData, reporter.Token);
            var baseline = await GetDepotBaselineAsync();
            reporter.Token.ThrowIfCancellationRequested();
            if (downloadedData.Metadata!.LastChangeNumber < baseline.LastChangeNumber)
                return await FailAsync("signalr.depotMapping.github.olderSnapshot");
            reporter.Token.ThrowIfCancellationRequested();
            await PinBaselineAsync(runToken);

            async Task ImportProgressCallback(int importPercent)
            {
                var overallPercent = 22 + (int)(0.68 * importPercent);
                await NotifyGitHubProgressAsync(reporter, overallPercent);
            }

            // The restore runs inside the import's transaction, so no detection sees the import
            // without the prefill-only depots. Assigned per attempt, since a retried attempt reruns it.
            var restoreFailed = false;
            mapsBehindTable = true;
            await _picsDataService.ImportToDatabaseAsync(downloadedData, reporter.Token, ImportProgressCallback,
                async (AppDbContext db) => restoreFailed = await _prefillCache.RestoreDepotMappingsAsync(db, runToken) > 0);
            // Naming the downloads below can take minutes. A run canceled then must not leave an older file, whose list of
            // undecided depots the next scan would apply to the new table.
            downloadFile.Position = 0;
            _picsDataService.WritePicsJsonFile(downloadFile);
            if (restoreFailed)
            {
                // The PICS rows are committed; names for prefill-only depots return with the next GitHub import.
                _logger.LogWarning("[GitHub Mode] Could not restore prefill depot mappings after the import");
            }
            await reporter.ReportAsync(90, "signalr.depotMapping.applyingToDownloads", CreateDepotContext());
            await ManuallyApplyDepotMappingsCoreAsync(reporter, reporter.Token, replace: true);
            mapsBehindTable = false;
            await NotifyGitHubProgressAsync(reporter, 98);

            _emitTotalMappings = _depotToAppMappings.Count;
            if (restoreFailed)
            {
                // The import committed, so the checkpoint stands and the next crawl does not redo it.
                runToken.ThrowIfCancellationRequested();
                UpdateLastCrawlTime(downloadedData.Metadata.LastChangeNumber);
                committed = true;
                const string message = "Prefill depot names could not be restored after the import";
                await reporter.CompleteAsync(
                    success: false,
                    error: "signalr.depotMapping.github.prefillNamesNotRestored",
                    stageKey: "signalr.depotMapping.github.prefillNamesNotRestored",
                    context: CreateDepotContext(errorDetail: message));
                return false;
            }
            await reporter.CompleteAsync(
                success: true,
                stageKey: "signalr.depotMapping.github.complete",
                context: CreateDepotContext(
                    depotMappingsFound: _emitTotalMappings,
                    totalMappings: _emitTotalMappings,
                    mappingsApplied: _emitDownloadsUpdated),
                commit: () =>
                {
                    runToken.ThrowIfCancellationRequested();
                    UpdateLastCrawlTime(downloadedData.Metadata.LastChangeNumber);
                    committed = true;
                });
            return true;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "[GitHub Mode] Network error downloading depot mappings");
            return await FailAsync("signalr.depotMapping.github.networkError");
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("[GitHub Mode] Depot mapping download canceled");
            await reporter.CompleteAsync(
                success: false,
                canceled: true,
                stageKey: "signalr.depotMapping.canceled",
                context: CreateDepotContext());
            throw;
        }
        catch (LockBusyException ex)
        {
            _logger.LogError(ex, "[GitHub Mode] Another depot mapping write still holds the mapping table");
            return await FailAsync("signalr.depotMapping.mappingWriteBusy");
        }
        catch (Exception ex)
        {
            if (committed)
            {
                _logger.LogWarning(ex, "Depot mappings committed but completion notification failed");
                return true;
            }
            _logger.LogError(ex, "[GitHub Mode] Error downloading depot mappings");
            if (RefusalReason(ex) is { } reason)
            {
                await reporter.CompleteFailedAsync(reason, CreateDepotContext());
                return false;
            }
            return await FailAsync("signalr.depotMapping.github.failed");
        }
        finally
        {
            if (downloadFile is not null)
            {
                try
                {
                    await downloadFile.DisposeAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[GitHub Mode] Could not close temporary depot mapping download file");
                }
            }
            // Canceled or failed after its table write began: the rows it may have committed reach the maps.
            if (mapsBehindTable) await ReadMappingsBackAsync("a GitHub import that ended before its reload");
            started?.TrySetResult(null);
            // Before the flag frees, so the next run's phase is never overwritten. Not "completed": the setup's crawl step
            // reads that as a finished crawl.
            _currentStatus = DepotScanPhase.Idle;
            // Unpublished before it is disposed, so a sign-out never finds a disposed source to cancel.
            ReleaseDepotLock();
            runCts.Dispose();
        }
    }

    /// <summary>
    /// Imports the depot map already on disk as a tracked depot run, so it takes the single-run flag,
    /// draws a card and is refused while another depot run is active, like the GitHub import. It does
    /// not replace the committed baseline or stamp a crawl: the file carries no change number this
    /// run can vouch for.
    /// </summary>
    public async Task ImportFromLocalFileAsync(
        RunNotice notice,
        TaskCompletionSource<Guid?> started,
        CancellationToken cancellationToken)
    {
        if (!TryTakeDepotLock())
        {
            started.TrySetResult(null);
            throw new ConflictException("A depot mapping operation is already running.")
            {
                StageKey = "errors.depot.mappingInProgress"
            };
        }
        // The progress answer must not carry the phase an earlier run ended on: a polled "completed"
        // reads as this run having finished.
        _currentStatus = DepotScanPhase.Importing;

        // An earlier crawl's committed baseline would refuse this run's cancel.
        lock (_baselineLock) _baselineCommitted = false;
        // Not a GitHub download; labeled like the other run that only writes mappings (apply to downloads).
        _activeDepotScanMode = DepotScanMode.Incremental;

        CancellationTokenSource runCts;
        try
        {
            runCts = CancellationTokenSource.CreateLinkedTokenSource(
                _cancellationTokenSource.Token,
                cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        _currentRebuildCts = runCts;
        await using var reporter = CreateTrackedRebuildReporter(runCts, notice);
        // Set while the table can hold rows the maps do not: from the table write until the reload after it.
        var mapsBehindTable = false;

        try
        {
            await reporter.StartAsync(stageKey: "signalr.depotMapping.importing");
            _currentPicsOperationId = reporter.OperationId;
            // Lets a caller hold the queue lock until this run is registered, and no longer.
            started.TrySetResult(reporter.OperationId);
            RaiseExecutionStateChanged();

            mapsBehindTable = true;
            await _picsDataService.ImportToDatabaseAsync(reporter.Token);
            // The depot card and readiness count the maps, which hold none of the rows just added.
            await LoadDepotMappingsAsync(replace: true, reporter.Token);
            mapsBehindTable = false;
            await reporter.CompleteAsync(
                success: true,
                stageKey: "signalr.depotMapping.completed",
                context: CreateDepotContext());
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Local depot mapping import canceled");
            await reporter.CompleteAsync(
                success: false,
                canceled: true,
                stageKey: "signalr.depotMapping.canceled",
                context: CreateDepotContext());
            throw;
        }
        catch (LockBusyException ex)
        {
            _logger.LogError(ex, "Another depot mapping write still holds the mapping table");
            await reporter.CompleteAsync(
                success: false,
                error: "signalr.depotMapping.mappingWriteBusy",
                stageKey: "signalr.depotMapping.mappingWriteBusy",
                context: CreateDepotContext());
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error importing local depot mappings");
            if (RefusalReason(ex) is { } reason)
            {
                await reporter.CompleteFailedAsync(reason, CreateDepotContext());
                throw;
            }
            await reporter.CompleteAsync(
                success: false,
                error: "signalr.depotMapping.github.failed",
                stageKey: "signalr.depotMapping.github.failed",
                context: CreateDepotContext());
            throw;
        }
        finally
        {
            // Canceled or failed after its table write began: the rows it may have committed reach the maps.
            if (mapsBehindTable) await ReadMappingsBackAsync("a local import that ended before its reload");
            started.TrySetResult(null);
            // Before the flag frees, so the next run's phase is never overwritten. Not "completed": the setup's crawl step
            // reads that as a finished crawl.
            _currentStatus = DepotScanPhase.Idle;
            // Unpublished before it is disposed, so a sign-out never finds a disposed source to cancel.
            ReleaseDepotLock();
            runCts.Dispose();
        }
    }

    private Task NotifyGitHubProgressAsync(
        MappingOperationReporter reporter,
        int percentComplete) =>
        reporter.ReportAsync(
            percentComplete,
            "signalr.depotMapping.github.downloading",
            CreateDepotContext());
}
