// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;

namespace LancacheManager.Core.Services.EpicMapping;

public partial class EpicMappingService
{
    private IntegrationLogin? _loginAttempt;
    private IntegrationLogin? _processingLogin;

    /// <summary>How long the library read after a saved sign-in may take.</summary>
    internal TimeSpan SignInMappingLimit { get; set; } = TimeSpan.FromHours(2);

    public IntegrationAccess GetIntegrationAccess(IntegrationCaller caller) => _authStorage.GetIntegrationAccess(caller);
    // A sign-in's mapping holds the session lock until it ends, so a prefill with the saved login is refused at once
    // instead of waiting on that lock while it holds the store's admission gate.
    public string? GetIntegrationLoginReason(IntegrationCaller caller) =>
        _processingLogin is not null ? "login-in-progress" : _authStorage.GetIntegrationLoginReason(caller);

    public Task<IntegrationLease> AcquireIntegrationLoginAsync(IntegrationCaller caller, CancellationToken cancellationToken = default)
    {
        if (_processingLogin is not null) IntegrationLease.Refuse("login-in-progress");
        return _authStorage.AcquireIntegrationLoginAsync(caller, cancellationToken);
    }

    public bool TryGetSavedLoginAccount(Guid? accountId, out string? account, IntegrationCaller? caller = null)
    {
        caller ??= new IntegrationCaller(accountId, Guid.Empty, true);
        account = null;
        if (GetIntegrationLoginReason(caller) is not null) return false;
        var auth = _authStorage.GetIntegrationLogin(caller);
        account = string.IsNullOrWhiteSpace(auth.RefreshToken) ? null : auth.DisplayName;
        return !string.IsNullOrWhiteSpace(auth.RefreshToken);
    }

    public async Task<string> CreatePrefillRefreshTokenAsync(
        Guid? accountId,
        IntegrationLease? lease = null,
        CancellationToken cancellationToken = default)
    {
        await using var acquired = lease is null
            ? await AcquireIntegrationLoginAsync(new(accountId, Guid.Empty, true), cancellationToken)
            : null;
        lease ??= acquired!;
        _authStorage.ValidateIntegrationLease(lease);
        if (lease.Caller?.AccountId != accountId) IntegrationLease.Refuse("owned-by-another-account");
        // A caller-passed lease skips the check in AcquireIntegrationLoginAsync.
        if (_processingLogin is not null) IntegrationLease.Refuse("login-in-progress");
        await _sessionLock.WaitAsync(cancellationToken);
        try
        {
            // A sign-in can start while this request waits for the lock; refusing inside the try releases the lock.
            if (_processingLogin is not null) IntegrationLease.Refuse("login-in-progress");
            var savedAuth = _authStorage.GetIntegrationLogin(lease);
            if (string.IsNullOrWhiteSpace(savedAuth.RefreshToken)) IntegrationLease.Refuse("no-saved-login");
            EpicOAuthTokens tokens = await RenewTokensAsync(lease, null, cancellationToken)
                ?? throw new OperationCanceledException();
            var exchangeCode = await _epicApiClient.GetExchangeCodeAsync(tokens.AccessToken, cancellationToken);
            lease.Validate();
            var tokensForPrefill = await _epicApiClient.ExchangeCodeAsync(exchangeCode, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            lease.Validate();
            return tokensForPrefill.RefreshToken;
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    /// <summary>
    /// Sends the saved login for new tokens and puts them in force. The caller holds the login and the session lock, so no
    /// other request sends the same token. <paramref name="signedIn"/> runs with the new tokens, also when their save fails.
    /// Null when a sign-out or another account replaced the login. A refused token ends the saved login.
    /// </summary>
    private async Task<EpicOAuthTokens?> RenewTokensAsync(
        IntegrationLease lease, Action? signedIn, CancellationToken cancellationToken)
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        long version = _authStorage.IntegrationVersion;
        try
        {
            return await _authStorage.RenewIntegrationLoginAsync(
                lease,
                scope.ServiceProvider.GetRequiredService<IHostApplicationLifetime>(),
                auth => auth.AccountId,
                (auth, cancellationToken) => _epicApiClient.RefreshTokenAsync(auth.RefreshToken!, cancellationToken),
                (stored, tokens) =>
                {
                    stored.RefreshToken = tokens.RefreshToken;
                    stored.DisplayName = tokens.DisplayName;
                    stored.AccountId = tokens.AccountId;
                    stored.LastAuthenticated = DateTime.UtcNow;
                },
                tokens =>
                {
                    _currentTokens = tokens;
                    _displayName = tokens.DisplayName;
                    _loginUnchecked = false;
                    signedIn?.Invoke();
                },
                cancellationToken);
        }
        catch (ValidationException)
        {
            bool invalidated;
            try
            {
                invalidated = _authStorage.TryInvalidateAuth(version, DropSignIn, lease);
            }
            catch (Exception storageEx) when (storageEx is IOException or UnauthorizedAccessException)
            {
                // The login files stay until a later refusal or sign-out can write the folder again, so still drop
                // the in-memory sign-in, notify status listeners, and let the refusal reach the caller.
                _logger.LogError(storageEx, "Epic refused the saved sign-in, but the login files could not be cleared");
                DropSignIn();
                invalidated = true;
            }
            if (invalidated)
                PushOrder.Send(() => _notifications.NotifyAdminAsync(SignalREvents.EpicAuthStatusChanged));
            throw;
        }
    }

    /// <summary>
    /// The app's own renewal. It takes the login first and then the session lock, the order of a container's request and a
    /// sign-out, and gives both back before the caller reads the library. Null when the login was signed out since
    /// <paramref name="releaseVersion"/> or belongs to another account than <paramref name="accountId"/>, and refused while
    /// a sign-in is pending or maps its games.
    /// </summary>
    private async Task<EpicOAuthTokens?> TakeLoginAndRenewAsync(
        long releaseVersion, string? accountId, Func<bool, Task> onLoginWait, Action? signedIn, CancellationToken cancellationToken)
    {
        await using IntegrationLease lease = await _authStorage.WaitForIntegrationLoginAsync(onLoginWait, cancellationToken);
        (long Version, EpicAuthData Auth) snapshot = _authStorage.GetIntegrationSnapshot();
        if (_authStorage.IntegrationReleaseVersion != releaseVersion || snapshot.Auth.AccountId != accountId) return null;
        // A container or a sign-in that had the login before can have brought a good token.
        if (_currentTokens is { } current && current.ExpiresAt > DateTime.UtcNow)
        {
            signedIn?.Invoke();
            return current;
        }
        // A sign-in holds the session lock until its mapping ends, and the login must not be held that long. One saved since
        // the snapshot moved the version, and one saved before it still shows here.
        if (_processingLogin is not null || !_authStorage.IsIntegrationCurrent(snapshot.Version))
            IntegrationLease.Refuse("login-in-progress");
        await _sessionLock.WaitAsync(cancellationToken);
        try
        {
            return await RenewTokensAsync(lease, signedIn, cancellationToken);
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<EpicLoginUrlResponse> GetAuthorizationUrl(
        IntegrationCaller caller, Guid? attemptId = null, bool recover = false, CancellationToken cancellationToken = default)
    {
        // Refused before the store is touched, so the attempt id is not spent and the store's version does not move.
        if (_processingLogin is not null) throw AuthInProgress();
        IntegrationLogin login = await _authStorage.BeginIntegrationLoginAsync(caller, attemptId, recover, cancellationToken);
        var signInRunning = false;
        var started = _authStorage.RunIntegrationLogin(login, () =>
        {
            // A begin that passed the check above before a code submit marked its sign-in processing is undone here,
            // under the store's lock, so its pending login never blocks refreshes and prefills.
            if (_processingLogin is not null)
            {
                signInRunning = true;
                _authStorage.FinishIntegrationLogin(login);
            }
            else
            {
                _loginAttempt = login;
            }
        });
        if (signInRunning) throw AuthInProgress();
        if (!started) throw new OperationCanceledException();
        _ = AnnounceLoginWindowEndAsync(login);
        return new EpicLoginUrlResponse
        {
            AuthorizationUrl = _epicApiClient.GetAuthorizationUrl(),
            AttemptId = login.AttemptId,
            ExpiresAtUtc = login.ExpiresAtUtc
        };
    }

    /// <summary>
    /// Exchanges the one-time auth code and saves the sign-in, then returns. The owned game/CDN mapping
    /// runs afterwards in the background and enters the tracked lifecycle before the save, so its card exists
    /// when the browser gets its answer.
    /// </summary>
    public async Task OnAuthCodeReceivedAsync(string authorizationCode,
        IntegrationCaller? caller = null, Guid? attemptId = null)
    {
        caller ??= new(null, null, false);
        var login = _authStorage.ContinueIntegrationLogin(caller, attemptId);
        // Taken before the wait below, so a second submit of the code is refused while the first one waits.
        if (Interlocked.CompareExchange(ref _processingLogin, login, null) is not null)
        {
            throw AuthInProgress();
        }

        CancellationTokenSource authCts;
        try
        {
            authCts = CancellationTokenSource.CreateLinkedTokenSource(_cancellationTokenSource.Token);
        }
        catch (ObjectDisposedException)
        {
            authCts = new CancellationTokenSource();
        }

        // Only a library refresh can hold the flag here. The pending sign-in ends it anyway, but it notices that only after
        // it read every game, so it is canceled. A cancel, a sign-out or the window's end ends the wait; a shutdown ends
        // the refresh.
        bool holdsFlag;
        while (!(holdsFlag = Interlocked.CompareExchange(ref _isProcessingInt, 1, 0) == 0)
            && _authStorage.IsIntegrationLoginCurrent(login))
        {
            try
            {
                _currentRefreshCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // A refresh that ended between the read and the cancel has nothing left to stop.
            }
            await Task.Delay(100);
        }

        if (!holdsFlag || !_authStorage.RunIntegrationLogin(login, () => _currentRefreshCts = authCts))
        {
            authCts.Dispose();
            if (holdsFlag) Interlocked.Exchange(ref _isProcessingInt, 0);
            _processingLogin = null;
            // A cancel or the window's end that came between the continue check and this call ends the sign-in here. The
            // window's end is the app's limit, so it ends failed and is refused as the later steps refuse it.
            bool windowEnded = DateTime.UtcNow >= login.ExpiresAtUtc;
            _authStorage.RecordIntegrationLoginEnding(login, new IntegrationLoginEnding(
                login.AttemptId,
                windowEnded ? OperationStatus.Failed : OperationStatus.Canceled,
                windowEnded ? "errors.integration.attemptExpired" : "errors.integration.signInCanceled"));
            await NotifyLoginEndedAsync(login);
            if (windowEnded) IntegrationLease.Refuse("attempt-expired");
            throw new OperationCanceledException();
        }

        await _sessionLock.WaitAsync();
        // The sign-in window has its own timer, counted from after the session lock is taken. It bounds the steps before the
        // save; a person's cancel, a logout or a shutdown cancels the sign-in's own source.
        var window = new CancellationTokenSource();
        var remaining = login.ExpiresAtUtc - DateTime.UtcNow;
        window.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        // Every step before the save waits on this token, so the window ends the code exchange. The library read after the
        // save has its own limit.
        var attempt = CancellationTokenSource.CreateLinkedTokenSource(authCts.Token, window.Token);
        MappingOperationReporter? reporter = null;
        // Null until the mapping's card exists: a sign-in that fails before it has no run to hold.
        IDisposable? hold = null;
        long releaseVersion = 0;
        var handedOff = false;
        try
        {
            _currentStatus = EpicMappingStatus.Authenticating;
            _logger.LogInformation("Exchanging Epic authorization code for tokens...");
            var tokens = await _epicApiClient.ExchangeAuthCodeAsync(
                authorizationCode,
                attempt.Token);
            attempt.Token.ThrowIfCancellationRequested();
            if (!_authStorage.IsIntegrationLoginCurrent(login)) throw new OperationCanceledException();
            if (!await _authStorage.IsLoginSessionCurrentAsync(login, attempt.Token)) throw new OperationCanceledException();

            // Authentication is an explicit user action, so it gets a fresh manual notice rather than
            // the last scheduled refresh's (which may have been silent under Manual mode).
            reporter = CreateEpicMappingReporter(
                new RunNotice(EffectiveNotificationMode, RunTrigger.Manual),
                authCts.Token);
            hold = HoldEpicRun(reporter);
            _currentMappingReporter = reporter;
            await reporter.StartAsync(CreateEpicContext(), login: login);
            _currentOperationId = reporter.OperationId;
            _currentStatus = EpicMappingStatus.RefreshingCatalog;

            // The card's X before the save still cancels the sign-in, as it did when the card's source was part of every step.
            attempt.Token.ThrowIfCancellationRequested();
            reporter.Token.ThrowIfCancellationRequested();
            // The games are counted after the save; the same account keeps its last count until then.
            int keptCount = _currentTokens?.AccountId == tokens.AccountId ? _gamesDiscovered : 0;
            if (!_authStorage.CompleteIntegrationLogin(login, new EpicAuthData
            {
                OwnerAccountId = login.AccountId,
                RefreshToken = tokens.RefreshToken,
                DisplayName = tokens.DisplayName,
                AccountId = tokens.AccountId,
                LastAuthenticated = DateTime.UtcNow,
                GamesDiscovered = keptCount
            }, () =>
            {
                _gamesDiscovered = keptCount;
                // A collection time belongs to the Epic account whose mapping finished; a different account starts without one.
                if (_currentTokens?.AccountId != tokens.AccountId)
                {
                    ClearCollectionTime();
                }
                // Read under the save's lock, so an account reset right after the save refuses this sign-in's count write.
                releaseVersion = _authStorage.IntegrationReleaseVersion;
                _currentTokens = tokens;
                _isAuthenticated = true;
                _loginUnchecked = false;
                _displayName = tokens.DisplayName;
                // Recorded with the save, under the store's lock, so no status read finds the attempt over without
                // it and a later cancel of the banner pass cannot replace it.
                _authStorage.RecordIntegrationLoginEnding(login, new IntegrationLoginEnding(
                    login.AttemptId, OperationStatus.Completed, "signalr.epicMapping.completed"));
            })) throw new OperationCanceledException();
            _ = Task.Run(() => RunSignInMappingAsync(reporter, tokens, login, authCts, window, attempt, releaseVersion, hold));
            handedOff = true;
        }
        // A person's cancel, a logout or a shutdown: the window's timer had not fired and the clock had not passed its end.
        // A check that reads the clock can find the window over a moment before the timer's callback runs.
        catch (OperationCanceledException ex) when (ex.InnerException is not TimeoutException &&
                                                    !window.IsCancellationRequested && DateTime.UtcNow < login.ExpiresAtUtc)
        {
            _logger.LogInformation("Epic mapping auth canceled");
            if (reporter is not null)
            {
                await reporter.CompleteAsync(
                    success: false,
                    canceled: true,
                    context: CreateEpicContext());
            }
            // The request this cancel ends answers 499, so a browser reads how its sign-in ended by its attempt id.
            _authStorage.RecordIntegrationLoginEnding(login, new IntegrationLoginEnding(
                login.AttemptId, OperationStatus.Canceled, "errors.integration.signInCanceled"));
            throw;
        }
        catch (OperationCanceledException ex) when (ex.InnerException is not TimeoutException)
        {
            // The sign-in window ran out before the account was saved: the app's limit, so the run ends red.
            _logger.LogInformation("Epic mapping sign-in window ran out before the account was saved");
            if (reporter is not null)
            {
                await reporter.CompleteAsync(
                    success: false,
                    error: "errors.integration.attemptExpired",
                    stageKey: "errors.integration.attemptExpired",
                    context: CreateEpicContext());
            }
            _authStorage.RecordIntegrationLoginEnding(login, new IntegrationLoginEnding(
                login.AttemptId, OperationStatus.Failed, "errors.integration.attemptExpired"));
            // The sign-in dialog shows this refusal; a rethrown cancel would reach it as a silent aborted request.
            IntegrationLease.Refuse("attempt-expired");
        }
        catch (Exception ex)
        {
            if (reporter is not null)
            {
                await reporter.CompleteAsync(
                    success: false,
                    error: ex.Message,
                    context: CreateEpicContext(ex.Message));
            }

            _authStorage.RecordIntegrationLoginEnding(login, ex is ApiException { StageKey: { } failureKey } refusal
                ? new IntegrationLoginEnding(login.AttemptId, OperationStatus.Failed, failureKey, refusal.Context)
                : new IntegrationLoginEnding(login.AttemptId, OperationStatus.Failed, "modals.epicAuth.errors.loginFailed"));

            throw;
        }
        finally
        {
            if (!handedOff)
            {
                await ReleaseSignInAsync(login, reporter, authCts, window, attempt, hold);
            }
        }
    }

    // The mapping after the save. It owns every release of the sign-in, so the session lock, the processing flag and the
    // sign-in's cancel source stay held until it ends.
    private async Task RunSignInMappingAsync(
        MappingOperationReporter reporter,
        EpicOAuthTokens tokens,
        IntegrationLogin login,
        CancellationTokenSource authCts,
        CancellationTokenSource window,
        CancellationTokenSource attempt,
        long releaseVersion,
        IDisposable? hold)
    {
        var games = new List<OwnedGame>();
        var cdnPaths = new List<CdnInfo>();
        MergeResult? gamesMerge = null;
        var cdnMerged = false;
        var failedSteps = 0;
        // The account is saved, so the sign-in's window no longer counts. The read has its own limit, so a catalog that
        // stops answering cannot hold the sign-in locks for good.
        using CancellationTokenSource steps = CancellationTokenSource.CreateLinkedTokenSource(authCts.Token, reporter.Token);
        steps.CancelAfter(SignInMappingLimit);
        try
        {
            _lastNewGames = 0;
            _lastUpdatedGames = 0;
            await reporter.ReportAsync(
                5,
                "signalr.epicMapping.codeAccepted",
                CreateEpicContext());

            await reporter.ReportAsync(
                15,
                "signalr.epicMapping.fetchingGames",
                CreateEpicContext());
            (games, int failedGames) = await _epicApiClient.GetOwnedGamesAsync(
                tokens.AccessToken,
                ProgressReport(reporter, "signalr.epicMapping.readingLibrary", 15, 55),
                steps.Token);
            steps.Token.ThrowIfCancellationRequested();
            if (failedGames > 0) failedSteps++;

            if (games.Count > 0)
            {
                gamesMerge = await MergeOwnedGamesAsync(
                    games,
                    CryptoUtils.ComputeAnonymousHash("mapping-session"),
                    "mapping-login",
                    steps.Token);
                StoreMappedCount(gamesMerge, complete: false, releaseVersion);
            }

            await reporter.ReportAsync(
                55,
                "signalr.epicMapping.refreshingCdn",
                CreateEpicContext());
            try
            {
                // A game whose build moved to a new CDN path is not re-read at sign-in; the next scheduled refresh reads every game.
                HashSet<string> mappedAppIds;
                using (var db = _dbContextFactory.CreateDbContext())
                {
                    mappedAppIds = await db.EpicCdnPatterns.AsNoTracking().Select(p => p.AppId).ToHashSetAsync(steps.Token);
                }
                (cdnPaths, int failedPaths) = await _epicApiClient.GetCdnInfoAsync(
                    tokens.AccessToken,
                    mappedAppIds,
                    ProgressReport(reporter, "signalr.epicMapping.resolvingPaths", 55, 85),
                    steps.Token);
                steps.Token.ThrowIfCancellationRequested();
                if (cdnPaths.Count > 0)
                {
                    await MergeCdnPatternsAsync(cdnPaths, steps.Token);
                    cdnMerged = true;
                }
                // Last in the step, so a merge that throws counts the step once.
                if (failedPaths > 0) failedSteps++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || ex.InnerException is TimeoutException)
            {
                failedSteps++;
                _logger.LogWarning(ex, "Failed to collect Epic CDN patterns from mapping login");
            }

            await reporter.ReportAsync(
                85,
                "signalr.epicMapping.applyingMappings",
                CreateEpicContext());
            try
            {
                await ResolveDownloadsAsync(steps.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failedSteps++;
                _logger.LogWarning(ex, "Failed to resolve Epic downloads after login");
            }

            // Only a finished mapping sets the collection time: it means "a mapping finished", and the wizard shows Done
            // after a restart from it. A canceled mapping keeps the sign-in and the count it reached, never the time.
            StoreMappedCount(null, complete: true, releaseVersion);
            await _notifications.NotifyAllAsync(SignalREvents.EpicGameMappingsUpdated, new
            {
                totalGames = _gamesDiscovered,
                newGames = _lastNewGames,
                updatedGames = _lastUpdatedGames,
                lastUpdatedUtc = DateTime.UtcNow,
                source = "mapping-login"
            });
            // A follow-up step that failed after the account was saved leaves the sign-in done with a warning, as the
            // scheduled refresh counts it.
            if (failedSteps > 0)
            {
                reporter.SetWarning(new RunWarning(
                    "common.notifications.warnings.epicStepsFailed",
                    new Dictionary<string, object?> { ["count"] = failedSteps }));
            }
            var done = CreateEpicContext();
            done["count"] = _gamesDiscovered;
            await reporter.CompleteAsync(success: true, stageKey: "signalr.epicMapping.mappingDone", context: done);

            _logger.LogInformation(
                "Epic mapping login complete: {DisplayName}, {Games} games",
                tokens.DisplayName,
                _gamesDiscovered);
        }
        // A person's cancel, a logout, a shutdown or the read's limit. What was read before it is kept; the asset in flight
        // is left out. The read's limit is the app's own, not a cancel, so that run ends red.
        catch (OperationCanceledException ex) when (ex.InnerException is not TimeoutException)
        {
            bool limitReached = steps.IsCancellationRequested && !authCts.IsCancellationRequested && !reporter.Token.IsCancellationRequested;
            if (limitReached)
                _logger.LogWarning("Epic library read after the sign-in stopped at its limit of {Limit}", SignInMappingLimit);
            else
                _logger.LogInformation("Epic sign-in mapping canceled");
            try
            {
                if (gamesMerge is null && games.Count > 0)
                {
                    StoreMappedCount(
                        await MergeOwnedGamesAsync(
                            games,
                            CryptoUtils.ComputeAnonymousHash("mapping-session"),
                            "mapping-login",
                            CancellationToken.None),
                        complete: false,
                        releaseVersion);
                }
                if (!cdnMerged && cdnPaths.Count > 0)
                {
                    await MergeCdnPatternsAsync(cdnPaths, CancellationToken.None);
                }
            }
            catch (Exception mergeEx)
            {
                _logger.LogWarning(mergeEx, "Failed to keep the Epic games read before the sign-in mapping was canceled");
            }
            if (limitReached)
            {
                await reporter.CompleteAsync(
                    success: false,
                    error: "signalr.epicMapping.failed",
                    stageKey: "signalr.epicMapping.failed",
                    context: CreateEpicContext());
            }
            else
            {
                await reporter.CompleteAsync(
                    success: false,
                    canceled: true,
                    context: CreateEpicContext());
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Epic sign-in mapping failed after the sign-in was saved");
            RunWarning? refusal = RefusalReason(ex);
            if (refusal is not null)
            {
                await reporter.CompleteFailedAsync(refusal, CreateEpicContext());
            }
            else
            {
                await reporter.CompleteAsync(
                    success: false,
                    error: "signalr.epicMapping.failed",
                    stageKey: "signalr.epicMapping.failed",
                    context: CreateEpicContext(ex.Message));
            }
        }
        finally
        {
            await ReleaseSignInAsync(login, reporter, authCts, window, attempt, hold);
        }
    }

    // Writes the merged count to the stored sign-in; the tokens come from the stored record. A complete mapping also
    // sets the collection time. A release since the save (a logout or an account reset) refuses the write and ends the
    // mapping as canceled, since the account it counts for is gone.
    private void StoreMappedCount(MergeResult? merge, bool complete, long releaseVersion)
    {
        try
        {
            _authStorage.UpdateAuthData(stored =>
            {
                if (merge is not null)
                {
                    stored.GamesDiscovered = merge.TotalGames;
                    _gamesDiscovered = merge.TotalGames;
                    _lastNewGames = merge.NewGames;
                    _lastUpdatedGames = merge.UpdatedGames;
                }
                if (!complete) return;
                var now = DateTime.UtcNow;
                // Stored first: a time that could not be stored is not in force either, and the run ends failed.
                _stateService.SetEpicMappingLastCollection(now);
                _lastCollectionUtc = now;
                _lastRefreshTime = now;
            }, expectedReleaseVersion: releaseVersion);
        }
        catch (ConflictException)
        {
            _logger.LogInformation("Epic sign-in was released during its mapping; the stored count was not written");
            throw new OperationCanceledException();
        }
    }

    private async Task ReleaseSignInAsync(
        IntegrationLogin login,
        MappingOperationReporter? reporter,
        CancellationTokenSource authCts,
        CancellationTokenSource window,
        CancellationTokenSource attempt,
        IDisposable? hold)
    {
        if (reporter is not null)
        {
            await reporter.DisposeAsync();
        }

        authCts.Dispose();
        window.Dispose();
        attempt.Dispose();
        if (ReferenceEquals(_currentRefreshCts, authCts))
        {
            _currentRefreshCts = null;
        }

        if (ReferenceEquals(_currentMappingReporter, reporter))
        {
            _currentMappingReporter = null;
            _currentOperationId = null;
            _currentStatus = EpicMappingStatus.Idle;
        }
        _authStorage.FinishIntegrationLogin(login);
        if (_loginAttempt == login) _loginAttempt = null;
        // The flag a begin reads first goes last: with the other order a begin between the two lines passes both checks
        // and its code submit then loses the compare-exchange.
        Interlocked.Exchange(ref _isProcessingInt, 0);
        if (_processingLogin == login) _processingLogin = null;
        _sessionLock.Release();
        // Last, after the flag and the lock: a request that waited on this mapping starts once its code has ended.
        hold?.Dispose();
        await NotifyLoginEndedAsync(login);
    }

    private static ConflictException AuthInProgress() =>
        new("Epic auth is already in progress") { StageKey = "errors.epic.authInProgress" };

    // A browser that lost this sign-in's answer reads its ending when this arrives.
    private async Task NotifyLoginEndedAsync(IntegrationLogin login)
    {
        try
        {
            await _notifications.NotifyAllAsync(SignalREvents.IntegrationLoginEnded, new IntegrationLoginEnded(login.AttemptId));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to send the Epic sign-in ending for {AttemptId}", login.AttemptId);
        }
    }

    // A code that never reached the server leaves no submit to end its attempt, so the attempt's window end is announced
    // here: a dialog waiting on it reads once and finds the attempt gone. The delay runs on a monotonic timer while the
    // attempt's window is judged by the wall clock, so a host clock that stepped back meanwhile is waited out: the push
    // goes only once the wall clock is past the window's end. The added second keeps the loop from waking just short of it.
    private async Task AnnounceLoginWindowEndAsync(IntegrationLogin login)
    {
        TimeSpan remaining;
        // Task.Delay refuses more than about 49.7 days, so a clock stepped back further than that is waited out a day at a time.
        while ((remaining = login.ExpiresAtUtc - DateTime.UtcNow) >= TimeSpan.Zero)
            await Task.Delay(TimeSpan.FromTicks(Math.Min((remaining + TimeSpan.FromSeconds(1)).Ticks, TimeSpan.FromDays(1).Ticks)));
        await NotifyLoginEndedAsync(login);
    }

    public async Task LogoutAsync(IntegrationCaller? caller = null)
    {
        // Read before the access check: a sign-in is pending before it sets this field, so a source read ahead of a
        // check that saw no pending sign-in is never a later sign-in's.
        var runningRefresh = _currentRefreshCts;
        // Canceled before the release waits, so the release does not wait out a running refresh; a refused logout
        // stops nothing.
        if (caller is null || _authStorage.GetIntegrationAccess(caller).CanLogout)
        {
            try
            {
                runningRefresh?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // A sign-in that ended between the read and the cancel has nothing left to stop.
            }
        }
        IntegrationLease release = await _authStorage.BeginIntegrationReleaseAsync(caller);
        try
        {
            await using (release)
            {
                await _sessionLock.WaitAsync();
                try
                {
                    _authStorage.CompleteIntegrationRelease(release);
                    _logger.LogInformation("Epic mapping session logged out and credentials cleared");
                }
                finally { _sessionLock.Release(); }
            }
        }
        finally
        {
            // Sent once the release has ended, so a page that reads the status on it finds the sign-out over.
            await _notifications.NotifyAdminAsync(SignalREvents.EpicAuthStatusChanged);
        }
    }

    // Called under the store's lock when a sign-out or an account delete removed the login, so it takes no lock of its own.
    private void ClearSession()
    {
        DropSignIn();
        ClearCollectionTime();
    }

    // A refused sign-in runs only this, so it keeps the time of the last collection.
    private void DropSignIn()
    {
        _isAuthenticated = false;
        _loginUnchecked = false;
        _displayName = null;
        _gamesDiscovered = 0;
        _currentTokens = null;
    }

    // The login is saved or removed by the time this runs, so a failed write is logged and the caller goes on to its end.
    private void ClearCollectionTime()
    {
        _lastCollectionUtc = null;
        try
        {
            _stateService.SetEpicMappingLastCollection(null);
        }
        catch (ServiceUnavailableException ex)
        {
            _logger.LogWarning(ex, "Failed to clear the stored Epic collection time");
        }
    }

    private async Task<RunWarning?> TryAutoReconnectAsync(CancellationToken cancellationToken)
    {
        long releaseVersion = _authStorage.IntegrationReleaseVersion;
        if (_authStorage.GetCurrentIntegrationSnapshot() is not { } snapshot || string.IsNullOrEmpty(snapshot.Auth.RefreshToken)) return null;
        bool statusChanged = false;
        try
        {
            await TakeLoginAndRenewAsync(
                releaseVersion,
                snapshot.Auth.AccountId,
                waits =>
                {
                    if (waits) _logger.LogInformation("The Epic reconnect waits for another process that uses the saved login");
                    return Task.CompletedTask;
                },
                () =>
                {
                    statusChanged = true;
                    _isAuthenticated = true;
                    _gamesDiscovered = _authStorage.GetAuthData().GamesDiscovered;
                    _lastCollectionUtc = _stateService.GetEpicMappingCollectedAt();
                },
                cancellationToken);
            return null;
        }
        catch (OperationCanceledException) { throw; }
        // A sign-in is pending or maps its games; it brings its own tokens.
        catch (ConflictException) { return null; }
        catch (ValidationException ex)
        {
            _logger.LogWarning(ex, "Epic refresh token was rejected");
            return RefusalReason(ex);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh Epic mapping session");
            // Kept tokens whose save failed moved the version, so they stay in force here.
            statusChanged |= _authStorage.RunIfCurrent(snapshot.Version, () =>
            {
                _isAuthenticated = false;
                _loginUnchecked = true;
                _currentTokens = null;
            });
            return RefusalReason(ex) ?? new RunWarning(
                "signalr.epicMapping.failed",
                new Dictionary<string, object?> { ["errorDetail"] = ex.Message });
        }
        finally
        {
            if (statusChanged) PushOrder.Send(() => _notifications.NotifyAdminAsync(SignalREvents.EpicAuthStatusChanged));
        }
    }
}
