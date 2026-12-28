// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Middleware;

namespace LancacheManager.Core.Services.EpicMapping;

public partial class EpicMappingService
{
    public string ScheduleServiceKey => "epicMapping";

    protected override bool SupportsNotifications => true;
    protected override NotificationMode DefaultNotificationMode => NotificationMode.Manual;

    /// <summary>Terminal stage key for a run that collected nothing because Epic is signed out.</summary>
    private const string EpicSignInSkipStageKey = "signalr.epicMapping.skippedNotSignedIn";

    /// <summary>
    /// Terminal stage key for a signed-out run that still named downloads from the stored patterns.
    /// It cannot use the ordinary completed terminal, which says the catalog was refreshed.
    /// </summary>
    private const string EpicResolvedWithoutSignInStageKey = "signalr.epicMapping.resolvedWithoutSignIn";

    protected override async Task ExecuteWorkAsync(CancellationToken cancellationToken)
    {
        if (_cancellationTokenSource.Token.IsCancellationRequested || Volatile.Read(ref _isRunning) == 0)
        {
            return;
        }

        await WaitForAutoReconnectAsync(cancellationToken);
        // A saved login that failed to renew at startup or after a network drop gets one more try before the run
        // settles for the signed-out path.
        RunWarning? renewalFailure = null;
        if ((!_isAuthenticated || _currentTokens is null) && _processingLogin is null)
        {
            try
            {
                // A cancel of this run, as well as a shutdown, stops the renew.
                using CancellationTokenSource renew = CancellationTokenSource.CreateLinkedTokenSource(_cancellationTokenSource.Token, cancellationToken);
                renewalFailure = await TryAutoReconnectAsync(renew.Token);
            }
            // A shutdown cancel or an unexpected error before the token call still lets the run finish without throwing;
            // a client timeout arrives as a keyed RunWarning from TryAutoReconnectAsync.
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Epic saved login could not be renewed before the scheduled run");
            }
        }
        if (!_isAuthenticated || _currentTokens is null)
        {
            await RunWithoutSignInAsync(cancellationToken, CurrentRunNotice, renewalFailure);
            return;
        }

        _logger.LogInformation("Starting scheduled Epic catalog refresh");
        if (TryStartRefresh(CurrentRunTrigger, CurrentRunNotice, cancellationToken) && _currentRefreshTask is not null)
        {
            await _currentRefreshTask;
        }
    }

    public bool TryStartRefresh(
        RunTrigger trigger = RunTrigger.Manual,
        RunNotice? notice = null,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _isProcessingInt, 1, 0) != 0)
        {
            return false;
        }

        if (!_isAuthenticated || _currentTokens is null)
        {
            Interlocked.Exchange(ref _isProcessingInt, 0);
            return false;
        }

        var runNotice = notice ?? new RunNotice(EffectiveNotificationMode, trigger);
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

        _currentRefreshCts = runCts;
        _currentProgressPercent = 0;
        _lastNewGames = 0;
        _lastUpdatedGames = 0;

        _currentRefreshTask = Task.Run(async () =>
        {
            await using MappingOperationReporter reporter = CreateEpicMappingReporter(runNotice, runCts.Token);
            // Disposed after the finally below frees the flag, so a request waiting on this run starts once its code ends.
            using var hold = HoldEpicRun(reporter);
            _currentMappingReporter = reporter;

            try
            {
                await reporter.StartAsync(CreateEpicContext());
                _currentOperationId = reporter.OperationId;
                _currentStatus = EpicMappingStatus.RefreshingCatalog;

                await RefreshCatalogAsync(reporter, reporter.Token);


                await reporter.CompleteAsync(
                    success: true,
                    context: CreateEpicContext());
                _logger.LogInformation("Epic catalog refresh completed successfully");
            }
            catch (OperationCanceledException ex) when (ex.InnerException is not TimeoutException)
            {
                _logger.LogInformation("Epic catalog refresh canceled");
                await reporter.CompleteAsync(
                    success: false,
                    canceled: true,
                    context: CreateEpicContext());
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Epic catalog refresh failed");
                RunWarning? refusal = RefusalReason(ex);
                if (refusal is not null)
                {
                    await reporter.CompleteFailedAsync(refusal, CreateEpicContext());
                }
                else
                {
                    await reporter.CompleteAsync(
                        success: false,
                        error: ex.Message,
                        context: CreateEpicContext(ex.Message));
                }
            }
            finally
            {
                // The run is freed here, at the end of its own code, and not when a force stop ends its card: the flag
                // is this run's until this line, so no other run can have replaced the fields it clears.
                runCts.Dispose();
                _currentRefreshCts = null;
                _currentMappingReporter = null;
                _currentOperationId = null;
                _currentProgressPercent = 0;
                _currentStatus = EpicMappingStatus.Idle;
                Interlocked.Exchange(ref _isProcessingInt, 0);
            }
        }, CancellationToken.None);

        return true;
    }

    /// <summary>
    /// Runs the part of a refresh that needs no Epic account. Being signed in only decides whether a
    /// NEW catalog can be fetched; matching already-ingested downloads against the patterns already
    /// stored is pure database work, so it runs either way and rows stop waiting for the next log
    /// pass to get their names. When <paramref name="renewalFailure"/> is set, the run still names
    /// downloads and then ends failed with that reason. A naming pass that failed ends the run failed
    /// too. Otherwise it reports skipped when it resolved nothing, or resolved-without-sign-in when it
    /// named downloads.
    /// </summary>
    private async Task RunWithoutSignInAsync(
        CancellationToken cancellationToken,
        RunNotice? notice = null,
        RunWarning? renewalFailure = null)
    {
        _logger.LogInformation(
            "Epic catalog refresh: no Epic account is signed in, so no new catalog is collected - resolving downloads against the stored patterns instead");
        // No catalog is collected on this path, so the counts a signed-in run left behind are not
        // this run's. The two signed-in paths clear them at the top of their own run for the same
        // reason; without this the terminal carries the previous run's numbers.
        _lastNewGames = 0;
        _lastUpdatedGames = 0;
        await using MappingOperationReporter reporter = CreateEpicMappingReporter(notice ?? CurrentRunNotice, cancellationToken);
        // This pass may finish having changed nothing, so it stays quiet either way rather than
        // claiming progress it might then report as skipped.
        reporter.SuppressProgress();
        await reporter.StartAsync(CreateEpicContext());

        var resolved = 0;
        string? namingError = null;
        try
        {
            resolved = await ResolveDownloadsAsync(reporter.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            namingError = ex.Message;
            _logger.LogWarning(ex, "Failed to resolve Epic downloads while signed out");
        }

        if (renewalFailure is not null)
        {
            await reporter.CompleteFailedAsync(renewalFailure, CreateEpicContext());
            return;
        }

        if (namingError is not null)
        {
            await reporter.CompleteAsync(
                success: false,
                error: "signalr.epicMapping.failed",
                stageKey: "signalr.epicMapping.failed",
                context: CreateEpicContext(namingError));
            return;
        }

        var changedNothing = resolved == 0;
        // Neither outcome refreshed a catalog, so neither may fall back to the completed terminal,
        // which says it did. One says the run found nothing to name, the other says what it named
        // from the patterns already stored.
        await reporter.CompleteAsync(
            success: true,
            stageKey: changedNothing ? EpicSignInSkipStageKey : EpicResolvedWithoutSignInStageKey,
            context: CreateEpicContext(),
            skipped: changedNothing);
    }

    private MappingOperationReporter CreateEpicMappingReporter(
        RunNotice notice,
        CancellationToken cancellationToken) =>
        new(
            _notifications,
            _operationTracker,
            MappingOperations.Epic,
            notice,
            _logger,
            cancellationToken: cancellationToken);

    /// <summary>
    /// Keeps an Epic mapping run visible to every conflict check until the run's own code ends. A force stop ends the
    /// card at once; without this a database reset or cache clear could start while the run still writes.
    /// </summary>
    private IDisposable HoldEpicRun(MappingOperationReporter reporter)
    {
        // The checker is a singleton (Program.cs registration), so every conflict check reads this hold.
        using var scope = _scopeFactory.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IOperationConflictChecker>().HoldRun(
            OperationType.EpicMapping, [ConflictScope.Bulk()], () => reporter.OperationId);
    }

    private Dictionary<string, object?> CreateEpicContext(string? errorDetail = null) =>
        new()
        {
            ["gamesDiscovered"] = _gamesDiscovered,
            ["newGames"] = _lastNewGames,
            ["updatedGames"] = _lastUpdatedGames,
            ["errorDetail"] = errorDetail,
        };

    private Func<int, int, Task> ProgressReport(MappingOperationReporter reporter, string stageKey, double fromPercent, double toPercent) =>
        reporter.ProgressReport(stageKey, fromPercent, toPercent, () => CreateEpicContext());

    private async Task WaitForAutoReconnectAsync(CancellationToken cancellationToken)
    {
        if (!_startupAutoReconnectCompleted.Task.IsCompleted)
        {
            _logger.LogInformation("Waiting for Epic startup auto-reconnect to finish before scheduled refresh");
            // TaskCompletionSource.Task takes no token
            await _startupAutoReconnectCompleted.Task.WaitAsync(cancellationToken);
        }
    }

    public Task<bool> CancelRefreshAsync(IntegrationCaller? caller = null, Guid? attemptId = null)
    {
        // The save clears the pending login, so the storage call below refuses a cancel after it with attempt-expired;
        // a cancel naming the attempt whose mapping is running stops that mapping instead.
        if (caller is not null && attemptId is { } id && _processingLogin is { } processing &&
            processing.AttemptId == id && !_authStorage.IsIntegrationLoginCurrent(processing))
        {
            IntegrationLease.ValidateCaller(processing, caller);
            _currentMappingReporter?.RequestCancellation();
            try
            {
                _currentRefreshCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // A sign-in that ended between the read and the cancel has nothing left to stop.
            }
            return Task.FromResult(true);
        }
        // An attempt that ran out stays in _loginAttempt, so only one that still counts asks for its id. A sign-in whose
        // code was submitted is stopped by its own id alone, also after the save ended its pending login.
        if (caller is not null && (attemptId is not null || _processingLogin is not null
            || (_loginAttempt is { } waiting && _authStorage.IsIntegrationLoginCurrent(waiting))))
        {
            IntegrationLogin matched = _authStorage.ContinueIntegrationLogin(caller, attemptId);
            IntegrationLogin? kept = null;
            _authStorage.CancelIntegrationLogin(caller, attemptId, () => kept = CancelPendingSignIn(matched));
            if (kept is not null) _ = NotifyLoginEndedAsync(kept);
            return Task.FromResult(true);
        }
        // The source and the card's reporter are read as one pair. A pair whose source is no longer the current refresh
        // belongs to a refresh that ended, and a successor started since is never touched.
        var refresh = _currentRefreshCts;
        var reporter = _currentMappingReporter;
        if (_isProcessingInt == 0 || refresh is null || reporter is null || !ReferenceEquals(_currentRefreshCts, refresh))
        {
            return Task.FromResult(false);
        }

        // A refresh whose card has not registered yet has no run for the tracker to cancel; its reporter cancels its own
        // source, and the run it registers next starts canceled.
        if (reporter.OperationId == Guid.Empty)
        {
            return Task.FromResult(reporter.RequestCancellation());
        }

        _logger.LogInformation(
            "Canceling active Epic catalog refresh (operationId: {OperationId})",
            reporter.OperationId);
        // The tracker answers whether the run was still going, so a refresh that completed during this call is not
        // reported canceled.
        return Task.FromResult(_operationTracker.CancelOperation(reporter.OperationId)
            is not (OperationCancelResult.NotFound or OperationCancelResult.AlreadyFinished));
    }

    public void CancelLoginOfSession(Guid sessionId)
    {
        IntegrationLogin? kept = null;
        _authStorage.CancelIntegrationLogin(sessionId, login => kept = CancelPendingSignIn(login));
        if (kept is not null) _ = NotifyLoginEndedAsync(kept);
    }

    private void CancelDroppedLogin(IntegrationLogin dropped)
    {
        if (_loginAttempt?.AttemptId != dropped.AttemptId && _processingLogin?.AttemptId != dropped.AttemptId)
            return;
        IntegrationLogin? kept = CancelPendingSignIn(dropped);
        if (kept is not null) _ = NotifyLoginEndedAsync(kept);
    }

    private IntegrationLogin? CancelPendingSignIn(IntegrationLogin login)
    {
        IntegrationLogin? kept = null;
        if (_processingLogin?.AttemptId == login.AttemptId)
        {
            _currentMappingReporter?.RequestCancellation();
            try
            {
                _currentRefreshCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // A sign-in that ended between the read and the cancel has nothing left to stop.
            }
        }
        else
        {
            // An attempt waiting for its code has no running sign-in whose end announces or records the cancel.
            _authStorage.RecordIntegrationLoginEnding(login, new IntegrationLoginEnding(
                login.AttemptId, OperationStatus.Canceled, "errors.integration.signInCanceled"));
            kept = _loginAttempt?.AttemptId == login.AttemptId ? _loginAttempt : null;
        }
        if (_loginAttempt?.AttemptId == login.AttemptId) _loginAttempt = null;
        return kept;
    }

    private async Task RefreshCatalogAsync(
        MappingOperationReporter reporter,
        CancellationToken cancellationToken)
    {
        if (_authStorage.GetCurrentIntegrationSnapshot() is not (long version, EpicAuthData login))
            throw new OperationCanceledException();
        var releaseVersion = _authStorage.IntegrationReleaseVersion;
        var activeTokens = _currentTokens;
        void EnsureCurrent()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_authStorage.IsIntegrationCurrent(version)) return;
            // Every saved-login write moves the version, so a token rotation of this same login keeps the run going;
            // a logout, a pending sign-in or a different account still stops it.
            if (_authStorage.GetCurrentIntegrationSnapshot() is not { } current
                || _authStorage.IntegrationReleaseVersion != releaseVersion
                || current.Auth.AccountId != login.AccountId)
            {
                throw new OperationCanceledException();
            }
            version = current.Version;
        }
        EnsureCurrent();
        _lastNewGames = 0;
        _lastUpdatedGames = 0;
        _currentProgressPercent = 0;

        if (activeTokens is not null && activeTokens.ExpiresAt <= DateTime.UtcNow)
        {
            _logger.LogInformation("Access token expired, refreshing before catalog update...");
            try
            {
                activeTokens = await TakeLoginAndRenewAsync(
                    releaseVersion,
                    login.AccountId,
                    waits => reporter.ReportAsync(
                        0,
                        waits ? "common.notifications.operationWaiting" : "signalr.epicMapping.starting",
                        CreateEpicContext()),
                    null,
                    cancellationToken) ?? throw new OperationCanceledException();
            }
            catch (ConflictException)
            {
                // A sign-in started meanwhile; it brings its own tokens and maps its games itself.
                throw new OperationCanceledException();
            }
            catch (ValidationException ex) when (ex.StageKey is null)
            {
                throw new InvalidOperationException("Epic access token refresh failed", ex);
            }
        }

        if (activeTokens is null)
        {
            throw new InvalidOperationException("No valid Epic token is available for catalog refresh");
        }

        _currentProgressPercent = 15;
        await reporter.ReportAsync(
            15,
            "signalr.epicMapping.fetchingGames",
            CreateEpicContext());
        (List<OwnedGame> games, int failedGames) = await _epicApiClient.GetOwnedGamesAsync(
            activeTokens.AccessToken,
            ProgressReport(reporter, "signalr.epicMapping.readingLibrary", 15, 40),
            cancellationToken);
        EnsureCurrent();
        if (games.Count > 0)
        {
            var sessionHash = CryptoUtils.ComputeAnonymousHash("mapping-session");
            var result = await MergeOwnedGamesAsync(
                games,
                sessionHash,
                "scheduled-refresh",
                cancellationToken);
            EnsureCurrent();
            // The release check refuses the write once a logout began, so a cleared record is never re-created and the
            // in-memory values a logout reset are never set again. saveSavedLogin: false moves no version, so the later
            // EnsureCurrent calls and a prefill's lease-checked token write still pass; the per-account saved copy keeps
            // its older count until the next credential save, and a restart reads the main record.
            try
            {
                _authStorage.UpdateAuthData(auth =>
                {
                    // Stored first: when this write fails, the running service keeps the stored time and count.
                    DateTime now = DateTime.UtcNow;
                    _stateService.SetEpicMappingLastCollection(now);
                    _lastCollectionUtc = now;
                    auth.GamesDiscovered = result.TotalGames;
                    _gamesDiscovered = result.TotalGames;
                    _lastNewGames += result.NewGames;
                    _lastUpdatedGames += result.UpdatedGames;
                }, saveSavedLogin: false, expectedReleaseVersion: releaseVersion);
            }
            catch (ConflictException)
            {
                throw new OperationCanceledException();
            }
        }

        int failedSteps = failedGames > 0 ? 1 : 0;

        _currentProgressPercent = 40;
        await reporter.ReportAsync(
            40,
            "signalr.epicMapping.refreshingCdn",
            CreateEpicContext());
        try
        {
            (List<CdnInfo> cdnInfos, int failedPaths) = await _epicApiClient.GetCdnInfoAsync(
                activeTokens.AccessToken,
                new HashSet<string>(),
                ProgressReport(reporter, "signalr.epicMapping.resolvingPaths", 40, 60),
                cancellationToken);
            EnsureCurrent();
            if (cdnInfos.Count > 0)
            {
                await MergeCdnPatternsAsync(cdnInfos, cancellationToken);
            }
            // Last in the step, so a merge that throws counts the step once.
            if (failedPaths > 0) failedSteps++;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ex.InnerException is TimeoutException)
        {
            failedSteps++;
            _logger.LogWarning(ex, "Failed to refresh Epic CDN patterns");
        }

        _currentProgressPercent = 60;
        await reporter.ReportAsync(
            60,
            "signalr.epicMapping.checkingFreeGames",
            CreateEpicContext());
        try
        {
            var freeGames = await _epicApiClient.GetFreeGamesAsync(cancellationToken);
            EnsureCurrent();
            if (freeGames.Count > 0)
            {
                var sessionHash = CryptoUtils.ComputeAnonymousHash("free-games-discovery");
                var result = await MergeOwnedGamesAsync(
                    freeGames,
                    sessionHash,
                    "free-games",
                    cancellationToken);
                EnsureCurrent();
                _lastNewGames += result.NewGames;
                _lastUpdatedGames += result.UpdatedGames;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ex.InnerException is TimeoutException)
        {
            failedSteps++;
            _logger.LogWarning(ex, "Epic free-game discovery skipped");
        }

        _currentProgressPercent = 85;
        await reporter.ReportAsync(
            85,
            "signalr.epicMapping.applyingMappings",
            CreateEpicContext());
        try
        {
            await ResolveDownloadsAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ex.InnerException is TimeoutException)
        {
            failedSteps++;
            _logger.LogWarning(ex, "Failed to resolve Epic downloads");
        }

        if (failedSteps > 0)
        {
            reporter.SetWarning(new RunWarning(
                "common.notifications.warnings.epicStepsFailed",
                new Dictionary<string, object?> { ["count"] = failedSteps }));
        }

        EnsureCurrent();
        // Release-checked like the count write: a prefill holding its lease must not end this run as canceled, and a
        // logout must not get a login or a refresh time back.
        try
        {
            _authStorage.UpdateAuthData(auth =>
            {
                var now = DateTime.UtcNow;
                auth.LastAuthenticated = now;
                _lastRefreshTime = now;
            }, saveSavedLogin: false, expectedReleaseVersion: releaseVersion);
        }
        catch (ConflictException)
        {
            throw new OperationCanceledException();
        }
        _currentProgressPercent = 99;
        await _notifications.NotifyAllAsync(SignalREvents.EpicGameMappingsUpdated, new
        {
            totalGames = _gamesDiscovered,
            newGames = _lastNewGames,
            updatedGames = _lastUpdatedGames,
            lastUpdatedUtc = DateTime.UtcNow,
            source = "scheduled-refresh"
        });
    }
}
