// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using SteamKit2;
using SteamKit2.Authentication;
using System.Threading.Channels;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;

namespace LancacheManager.Core.Services.SteamKit2;

public partial class SteamKit2Service
{
    private readonly object _loginOwnerLock = new();
    private bool _hasPendingLoginOwner;
    private string? _pendingLoginUsername;
    private string? _pendingLoginPrompt;
    private IntegrationLogin? _loginAttempt;
    private PhoneApproval? _phoneApproval;
    private EmailSignIn? _emailSignIn;

    /// <summary>
    /// The Steam session that asked for a code by email. Steam sends an email for each session a password begins, so the
    /// code goes back into this one. It answers only through the client that began it.
    /// </summary>
    internal sealed record EmailSignIn(CredentialsAuthSession Session, WebAuthenticator Authenticator, SteamClient Client);

    /// <summary>
    /// A Steam Guard code typed while the phone approval waits, whether Steam took it, and whether the Steam session it
    /// went to (or was waiting for) ended while the sign-in goes on, so the code cannot finish the sign-in.
    /// </summary>
    internal sealed record PhoneApprovalCode(string Code, TaskCompletionSource<bool> Accepted, TaskCompletionSource Dropped);

    /// <summary>
    /// A sign-in waiting for the phone approval. Codes typed meanwhile go into its live Steam session, and their requests
    /// answer with the sign-in's own outcome.
    /// </summary>
    private sealed class PhoneApproval(IntegrationLogin login)
    {
        public IntegrationLogin Login { get; } = login;
        public Channel<PhoneApprovalCode> Codes { get; } = Channel.CreateUnbounded<PhoneApprovalCode>();
        public List<PhoneApprovalCode> Sent { get; } = [];
        public TaskCompletionSource<AuthenticationResult> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The codes typed during the running phone approval, read by the Steam session that waits for it.</summary>
    internal ChannelReader<PhoneApprovalCode>? PhoneApprovalCodes
    {
        get
        {
            lock (_loginOwnerLock) return _phoneApproval?.Codes.Reader;
        }
    }

    /// <summary>
    /// Authenticate with Steam using username and password. Authentication remains separate from
    /// depot mapping; a successful result may start the mapper at the controller boundary.
    ///
    /// The poll no longer takes the login request's abort signal. A mobile confirmation can wait
    /// minutes for a phone tap, and killing it because the browser went away meant the sign-in the
    /// user had already approved on their phone was thrown out. Only the tracked operation's own
    /// token ends the poll early now, which is what the card's cancel and shutdown both go through.
    /// <paramref name="cancellationToken"/>, the request's own, ends only the wait for the turn to sign in;
    /// a sign-in that has begun goes on without it.
    /// The response still carries the outcome, because the Steam Guard challenge has no other route
    /// to the browser.
    /// </summary>
    public async Task<AuthenticationResult> AuthenticateAsync(
        string username,
        string password,
        string? twoFactorCode = null,
        string? emailCode = null,
        bool allowMobileConfirmation = false,
        IntegrationCaller? caller = null,
        Guid? attemptId = null,
        bool recover = false,
        CancellationToken cancellationToken = default)
    {
        // Trusted internal callers name nobody. HTTP callers supply the server-resolved identity,
        // including the initiating LANCache session.
        caller ??= new(null, null, false);
        if (!string.IsNullOrWhiteSpace(twoFactorCode) && attemptId is not null)
        {
            PhoneApproval? phone = null;
            PhoneApprovalCode? sent = null;
            lock (_loginOwnerLock)
            {
                if (_phoneApproval is { } waiting && waiting.Login.AttemptId == attemptId)
                {
                    _steamAuthRepository.ContinueIntegrationLogin(caller, attemptId);
                    if (!string.Equals(_pendingLoginUsername, username, StringComparison.OrdinalIgnoreCase))
                        IntegrationLease.Refuse("attempt-expired");
                    phone = waiting;
                    sent = new PhoneApprovalCode(twoFactorCode,
                        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                    phone.Sent.Add(sent);
                    phone.Codes.Writer.TryWrite(sent);
                }
            }
            if (phone is not null && await AnswerPhoneApprovalCodeAsync(phone, sent!) is { } answer) return answer;
        }
        lock (_loginOwnerLock)
            if (_loginReporter is not null) IntegrationLease.Refuse("login-in-progress");
        var access = _steamAuthRepository.GetIntegrationAccess(caller);
        var continuation = !string.IsNullOrWhiteSpace(twoFactorCode)
            || !string.IsNullOrWhiteSpace(emailCode)
            || (attemptId is not null && access.AttemptId == attemptId);
        var login = continuation
            ? _steamAuthRepository.ContinueIntegrationLogin(caller, attemptId)
            : await _steamAuthRepository.BeginIntegrationLoginAsync(caller, attemptId, recover, cancellationToken);

        MappingOperationReporter? reporter = null;
        var admitted = false;
        var keepPendingLoginOwner = false;
        PhoneApproval? phoneApproval = null;
        AuthenticationResult? outcome = null;
        // The sign-in window has its own timer, so a cancel is the window running out exactly when that timer fired;
        // a wall-clock check can read a moment early, because the timer counts whole milliseconds on a monotonic clock.
        using var window = new CancellationTokenSource();
        try
        {
            lock (_loginOwnerLock)
            {
                if (!_steamAuthRepository.RunIntegrationLogin(login, () =>
                {
                    if (_loginReporter is not null) IntegrationLease.Refuse("login-in-progress");
                    if (continuation && !string.Equals(_pendingLoginUsername, username, StringComparison.OrdinalIgnoreCase))
                        IntegrationLease.Refuse("attempt-expired");
                    _hasPendingLoginOwner = true;
                    _pendingLoginUsername = username;
                    _pendingLoginPrompt = null;
                    // Only a code by email goes on in the kept Steam session; any other request begins its own.
                    if (string.IsNullOrWhiteSpace(emailCode)) _emailSignIn = null;
                    _loginAttempt = login;
                    if (allowMobileConfirmation && string.IsNullOrWhiteSpace(twoFactorCode) && string.IsNullOrWhiteSpace(emailCode))
                        _phoneApproval = phoneApproval = new PhoneApproval(login);
                    Interlocked.Exchange(ref _loginActive, 1);
                    // Never started: the reporter is only the sign-in's cancellation handle, so the
                    // sign-in has no run of its own and draws nothing.
                    reporter = CreateDepotMappingReporter(
                        new RunNotice(EffectiveNotificationMode, RunTrigger.Manual),
                        _cancellationTokenSource.Token);
                    _loginReporter = reporter;
                    admitted = true;
                })) IntegrationLease.Refuse("attempt-expired");
            }

            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(reporter!.Token, window.Token);
            window.CancelAfter(login.ExpiresAtUtc > DateTime.UtcNow ? login.ExpiresAtUtc - DateTime.UtcNow : TimeSpan.Zero);
            using var canceled = lifetime.Token.Register(() =>
            {
                lock (_loginOwnerLock)
                    if (_loginAttempt == login) CancelLogin();
            });
            lifetime.Token.ThrowIfCancellationRequested();
            if (!_steamAuthRepository.IsIntegrationLoginCurrent(login)) throw new OperationCanceledException();
            // Held from the first question to Steam through the logon. Given back in between, it would go to a check or a
            // depot scan that waits for it, and the sign-in Steam has just approved would wait out that job's own logon.
            await _sessionGate.WaitAsync(lifetime.Token);
            try
            {
                CredentialsAuthPollOutcome pollResult = await PollCredentialsWithRetryAsync(
                    login, username, password, twoFactorCode, emailCode, allowMobileConfirmation,
                    "Steam authentication", lifetime.Token);
                lifetime.Token.ThrowIfCancellationRequested();
                if (!_steamAuthRepository.IsIntegrationLoginCurrent(login)) throw new OperationCanceledException();

                if (!pollResult.Success)
                {
                    // Every unsuccessful poll keeps the attempt: a code prompt, a mobile confirmation, or Steam's
                    // phone-approval window running out, whose answer opens the code box. An email code that follows
                    // goes into the Steam session kept here; any other code starts a new one on this attempt.
                    keepPendingLoginOwner = true;
                    if (pollResult.Result.RequiresTwoFactor || pollResult.Result.RequiresEmailCode || pollResult.Result.SessionExpired)
                        lock (_loginOwnerLock)
                            if (_loginAttempt == login)
                            {
                                _pendingLoginPrompt = pollResult.Result.RequiresEmailCode ? "email" : "twoFactor";
                                _emailSignIn = pollResult.EmailSignIn;
                            }
                    return outcome = await CompleteLoginAsync(login, pollResult.Result);
                }

                await LogonLockedAsync(new SteamUser.LogOnDetails
                {
                    Username = pollResult.AccountName!,
                    AccessToken = pollResult.RefreshToken!,
                    ShouldRememberPassword = true,
                    LoginID = _steamLoginId
                }, lifetime.Token, logonTimeout: TimeSpan.FromMinutes(2));

                lifetime.Token.ThrowIfCancellationRequested();
                if (!await _steamAuthRepository.IsLoginSessionCurrentAsync(login, lifetime.Token))
                    throw new OperationCanceledException();

                lock (_loginOwnerLock)
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (!_isLoggedOn) throw new SteamConnectionLostException("Steam ended the connection before sign-in completed. Please try again.");
                    var auth = new SteamAuthData
                    {
                        Mode = SteamAuthMode.Authenticated.ToWireString(),
                        Username = pollResult.AccountName,
                        RefreshToken = pollResult.RefreshToken,
                        LastAuthenticated = DateTime.UtcNow,
                        OwnerAccountId = login.AccountId
                    };
                    if (!_steamAuthRepository.CompleteIntegrationLogin(login, auth, () =>
                    {
                        _sessionReplaced = false;
                        // Before the gate is free, so the job that gets it next goes on in this session.
                        _hasPendingLoginOwner = false;
                        _sessionCredential = (login.AccountId, pollResult.RefreshToken!);
                        _sessionAuthVersion = _steamAuthRepository.GetIntegrationSnapshot().Version;
                        // Recorded with the save, under the same lock, so no status read finds the attempt over without it.
                        _steamAuthRepository.RecordIntegrationLoginEnding(login, new IntegrationLoginEnding(
                            login.AttemptId, OperationStatus.Completed, "modals.steamAuth.success.authenticatedAs",
                            new Dictionary<string, object?> { ["username"] = pollResult.AccountName }));
                    })) throw new OperationCanceledException();
                }
            }
            finally { _sessionGate.Release(); }

            return outcome = await CompleteLoginAsync(login,
                new AuthenticationResult { Success = true, Message = "Authentication successful" });
        }
        // The window ran out: its own timer fired, or a check that reads the clock found it over before the timer's
        // callback ran. A person's cancel lands earlier.
        catch (OperationCanceledException) when (window.IsCancellationRequested || DateTime.UtcNow >= login.ExpiresAtUtc)
        {
            // The sign-in window ran out, not a person: say it expired, as a late code is told.
            _logger.LogInformation("Steam sign-in expired");
            return outcome = await EndLoginAsync(login, OperationStatus.Failed, "errors.integration.attemptExpired", new AuthenticationResult
            {
                Success = false,
                Message = "This sign-in has ended or expired. Start a new sign-in."
            });
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Steam sign-in canceled");
            return outcome = await EndLoginAsync(login, OperationStatus.Canceled, "errors.steam.signInCanceled", new AuthenticationResult
            {
                Success = false, Message = "Sign-in was canceled."
            });
        }
        catch (ServiceUnavailableException ex) when (ex.StageKey == HttpClientExtensions.HostUnreachableStageKey)
        {
            _logger.LogWarning(ex, "Steam authentication could not reach Steam");
            return outcome = await EndLoginAsync(login, OperationStatus.Failed, HttpClientExtensions.HostUnreachableStageKey, new AuthenticationResult
            {
                Success = false, Message = ex.Message
            }, ex.Context);
        }
        catch (LancacheManager.Middleware.ApiException)
        {
            throw;
        }
        catch (Exception ex) when (ex is AsyncJobFailedException or SteamConnectionLostException)
        {
            _logger.LogWarning(ex, "Steam authentication could not reach a usable connection");
            return outcome = await EndLoginAsync(login, OperationStatus.Failed, "errors.steam.serversBusy", new AuthenticationResult
            {
                Success = false, Message = "Steam's servers are busy right now. Please try again."
            });
        }
        catch (SteamLogonException ex)
        {
            if (_steamAuthRepository.IsIntegrationLoginCurrent(login)) NotifySessionError(ex);
            return outcome = await EndLoginAsync(login, OperationStatus.Failed, ex.StageKey, new AuthenticationResult
            {
                Success = false, Message = ex.Message
            }, new Dictionary<string, object?> { ["result"] = ex.Result });
        }
        // Steam refused the sign-in, a wrong password most often, or ended it while it waited for an approval.
        catch (AuthenticationException ex)
        {
            _logger.LogWarning("Steam refused the sign-in: {Result}", ex.Result);
            bool tooMany = IsTooManyAttempts(ex.Result);
            string refusalKey = tooMany ? "errors.steam.tooManyAttempts" : "prefill.auth.signInRefused";
            return outcome = await EndLoginAsync(login, OperationStatus.Failed, refusalKey, new AuthenticationResult
            {
                Success = false,
                Message = tooMany
                    ? "Too many login attempts. Please wait a few minutes before trying again."
                    : "That sign-in did not go through. Check your details and try again."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Steam authentication failed");
            return outcome = await EndLoginAsync(login, OperationStatus.Failed, "modals.steamAuth.errors.authenticationFailed", new AuthenticationResult
            {
                Success = false, Message = "Steam sign-in could not be completed. Please try again."
            });
        }
        finally
        {
            lock (_loginOwnerLock)
            {
                if (admitted && ReferenceEquals(_loginReporter, reporter))
                {
                    _loginReporter = null;
                    Interlocked.Exchange(ref _loginActive, 0);
                    if (!keepPendingLoginOwner) ReleaseLoginOwner(login);
                }
                if (phoneApproval is not null && ReferenceEquals(_phoneApproval, phoneApproval)) _phoneApproval = null;
            }
            if (phoneApproval is not null)
            {
                // A code nobody answered waits for the sign-in's outcome; with no outcome its request starts over.
                phoneApproval.Codes.Writer.TryComplete();
                lock (_loginOwnerLock)
                    foreach (PhoneApprovalCode code in phoneApproval.Sent) code.Accepted.TrySetCanceled(CancellationToken.None);
                if (outcome is not null) phoneApproval.Outcome.TrySetResult(outcome);
                else phoneApproval.Outcome.TrySetCanceled(CancellationToken.None);
            }
            if (reporter is not null) await reporter.DisposeAsync();
            // A browser that lost this sign-in's answer reads how it ended, or the code prompt it was kept for, when this arrives.
            if (admitted) await NotifyLoginEndedAsync(login);
            // A kept attempt no request ends when nobody sends its code, so its window end is announced on its own. Only
            // the request that began the attempt starts it, so the codes that follow add no second announcement.
            if (admitted && keepPendingLoginOwner && !continuation) _ = AnnounceLoginWindowEndAsync(login);
        }
    }

    // A browser that lost this sign-in's answer, or another browser showing it as in progress, reads its ending when this
    // arrives.
    private async Task NotifyLoginEndedAsync(IntegrationLogin login)
    {
        try
        {
            await _notifications.NotifyAllAsync(SignalREvents.IntegrationLoginEnded, new IntegrationLoginEnded(login.AttemptId));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to send the Steam sign-in ending for {AttemptId}", login.AttemptId);
        }
    }

    // The delay runs on a monotonic timer while the attempt's window is judged by the wall clock, so a host clock that
    // stepped back meanwhile is waited out: the push goes only once the wall clock is past the window's end. The added
    // second keeps the loop from waking just short of it.
    private async Task AnnounceLoginWindowEndAsync(IntegrationLogin login)
    {
        TimeSpan remaining;
        // Task.Delay refuses more than about 49.7 days, so a clock stepped back further than that is waited out a day at a time.
        while ((remaining = login.ExpiresAtUtc - DateTime.UtcNow) >= TimeSpan.Zero)
            await Task.Delay(TimeSpan.FromTicks(Math.Min((remaining + TimeSpan.FromSeconds(1)).Ticks, TimeSpan.FromDays(1).Ticks)));
        await NotifyLoginEndedAsync(login);
    }

    /// <summary>
    /// Answers a code typed while <paramref name="phone"/> waits: Steam refused it, its Steam session ended before it
    /// could finish the sign-in, or the sign-in's own outcome once the code went in. Null when no Steam session read the
    /// code and the sign-in was kept for a code, so the request goes on as a code for that kept attempt.
    /// </summary>
    private static async Task<AuthenticationResult?> AnswerPhoneApprovalCodeAsync(PhoneApproval phone, PhoneApprovalCode sent)
    {
        bool? accepted = null;
        var dropped = false;
        try
        {
            dropped = await Task.WhenAny(sent.Accepted.Task, sent.Dropped.Task) == sent.Dropped.Task;
            if (!dropped) accepted = await sent.Accepted.Task;
        }
        catch (OperationCanceledException)
        {
            // The sign-in ended before a Steam session answered the code.
        }
        if (accepted == false)
        {
            return await CompleteLoginAsync(phone.Login, new AuthenticationResult
            {
                Success = false,
                RequiresTwoFactor = true,
                StageKey = "modals.steamAuth.errors.codeRejected",
                Message = "Steam did not accept that two-factor code. Codes expire quickly and each one works once, so open your authenticator and enter the current code."
            });
        }
        // A code Steam took finishes the sign-in only in its own Steam session; a later session never saw it.
        if (accepted == true) dropped = await Task.WhenAny(phone.Outcome.Task, sent.Dropped.Task) == sent.Dropped.Task;
        if (dropped)
        {
            return await CompleteLoginAsync(phone.Login, new AuthenticationResult
            {
                Success = false,
                RequiresTwoFactor = true,
                StageKey = "modals.steamAuth.errors.codeNotUsed",
                Message = "The connection to Steam dropped before that code could finish signing you in. Enter the current code from your authenticator."
            });
        }
        AuthenticationResult outcome;
        try
        {
            outcome = await phone.Outcome.Task;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        return accepted is null && (outcome.SessionExpired || outcome.RequiresTwoFactor) ? null : outcome;
    }

    /// <summary>
    /// A Steam session of <paramref name="login"/> ended without an answer and a new one starts, so the first
    /// <paramref name="count"/> codes, the ones typed before it ended, cannot finish the sign-in: each one is dropped, and
    /// its request asks for the current code. A code Steam refused already has its answer.
    /// </summary>
    private void RefusePhoneApprovalCodes(IntegrationLogin login, int count)
    {
        lock (_loginOwnerLock)
        {
            if (_phoneApproval is not { } phone || phone.Login != login) return;
            foreach (var code in phone.Sent.Take(count)) code.Dropped.TrySetResult();
        }
    }

    /// <summary>Trusted shutdown cancellation; HTTP callers use the actor-bound overload.</summary>
    public void CancelLogin()
    {
        IntegrationLogin? kept;
        lock (_loginOwnerLock) kept = CancelLoginLocked();
        if (kept is not null) _ = NotifyLoginEndedAsync(kept);
    }

    public void CancelLogin(IntegrationCaller caller, Guid? attemptId)
    {
        IntegrationLogin? kept = null;
        lock (_loginOwnerLock)
            _steamAuthRepository.CancelIntegrationLogin(caller, attemptId, () => kept = CancelLoginLocked());
        if (kept is not null) _ = NotifyLoginEndedAsync(kept);
    }

    public void CancelLoginOfSession(Guid sessionId)
    {
        IntegrationLogin? kept = null;
        lock (_loginOwnerLock)
            _steamAuthRepository.CancelIntegrationLogin(sessionId, _ => kept = CancelLoginLocked());
        if (kept is not null) _ = NotifyLoginEndedAsync(kept);
    }

    private void CancelDroppedLogin(IntegrationLogin dropped)
    {
        IntegrationLogin? kept = null;
        lock (_loginOwnerLock)
            if (_loginAttempt?.AttemptId == dropped.AttemptId)
                kept = CancelLoginLocked();
        if (kept is not null) _ = NotifyLoginEndedAsync(kept);
    }

    /// <summary>
    /// Cancels the current attempt. Returns the attempt when it was kept between requests, since no request's end then
    /// announces it; a running request announces its own end. The caller holds <c>_loginOwnerLock</c> and sends the
    /// announcement after releasing it.
    /// </summary>
    private IntegrationLogin? CancelLoginLocked()
    {
        var kept = _loginReporter is null ? _loginAttempt : null;
        if (_loginAttempt is { } login)
        {
            // Recorded before the attempt stops counting as running, so a status read in between reads the cancel.
            _steamAuthRepository.RecordIntegrationLoginEnding(login, new IntegrationLoginEnding(
                login.AttemptId, OperationStatus.Canceled, "errors.steam.signInCanceled"));
            _steamAuthRepository.FinishIntegrationLogin(login);
        }
        _hasPendingLoginOwner = false;
        _pendingLoginUsername = null;
        _pendingLoginPrompt = null;
        _emailSignIn = null;
        _loginAttempt = null;
        var reporter = _loginReporter;
        _loginReporter = null;
        Interlocked.Exchange(ref _loginActive, 0);
        reporter?.RequestCancellation();
        return kept;
    }

    /// <summary>
    /// Ends <paramref name="login"/>'s hold on the Steam session: the attempt stops counting as pending and the session
    /// stops waiting for its owner. The caller holds <c>_loginOwnerLock</c>.
    /// </summary>
    private void ReleaseLoginOwner(IntegrationLogin login)
    {
        _steamAuthRepository.FinishIntegrationLogin(login);
        _hasPendingLoginOwner = false;
        _pendingLoginUsername = null;
        _pendingLoginPrompt = null;
        _emailSignIn = null;
        _loginAttempt = null;
    }

    /// <summary>
    /// The code an attempt waits for after its answer said so: "twoFactor" or "email". Null while it runs or once it ended.
    /// </summary>
    public string? GetPendingLoginPrompt(Guid attemptId)
    {
        lock (_loginOwnerLock)
            return _loginAttempt?.AttemptId == attemptId ? _pendingLoginPrompt : null;
    }

    /// <summary>
    /// Stamps the owned attempt lifetime onto the outcome the caller returns. Mapping operation ids
    /// are deliberately absent because authentication has not started a mapping run.
    /// </summary>
    private static Task<AuthenticationResult> CompleteLoginAsync(
        IntegrationLogin login,
        AuthenticationResult result)
    {
        result.AttemptId = login.AttemptId;
        result.ExpiresAtUtc = login.ExpiresAtUtc;
        return Task.FromResult(result);
    }

    /// <summary>
    /// Ends the attempt with <paramref name="result"/>. How it ended is recorded by its attempt id before
    /// <see cref="AuthenticateAsync"/>'s finally stops counting it as running, so a browser that lost this answer reads
    /// the ending; the outcome is then stamped as <see cref="CompleteLoginAsync"/> does.
    /// </summary>
    private Task<AuthenticationResult> EndLoginAsync(
        IntegrationLogin login, OperationStatus status, string stageKey, AuthenticationResult result,
        Dictionary<string, object?>? context = null)
    {
        result.StageKey = stageKey;
        result.Context = context;
        _steamAuthRepository.RecordIntegrationLoginEnding(login, new IntegrationLoginEnding(login.AttemptId, status, stageKey, context));
        return CompleteLoginAsync(login, result);
    }

    /// <summary>
    /// Runs the credentials auth poll, retrying on a different CM server when the current one drops
    /// the auth job (AsyncJobFailedException) or the connection. Must be called while holding
    /// _sessionGate, also through the minutes a mobile confirmation can take, so no other flow can
    /// log the shared client into a different mode mid-authentication.
    /// </summary>
    private async Task<CredentialsAuthPollOutcome> PollCredentialsWithRetryAsync(
        IntegrationLogin login,
        string username,
        string password,
        string? twoFactorCode,
        string? emailCode,
        bool allowMobileConfirmation,
        string stepName,
        CancellationToken cancellationToken)
    {
        bool leaveLogon;
        lock (_loginOwnerLock)
        {
            if (!_steamAuthRepository.IsIntegrationLoginCurrent(login)) throw new OperationCanceledException();
            if (_emailSignIn is { } kept && !ReferenceEquals(kept.Client, _steamClient)) _emailSignIn = null;
            if (_emailSignIn is null && _initialized)
            {
                _steamClient?.Disconnect();
                InitializeSteamClient();
                _isLoggedOn = false;
            }
            leaveLogon = _emailSignIn is not null && _isLoggedOn;
        }
        // A check of the depots can log the kept client on without an account while the code is out. Steam takes the
        // code only from a connection that nobody is logged on to.
        if (leaveLogon) await ResetConnectionLockedAsync(cancellationToken);
        // A guard code the user just typed is single-use. Re-running the poll starts a fresh
        // auth session carrying a code Steam has already spent, so the retry cannot succeed and
        // the user is told the servers are busy when the real answer is that the code is gone.
        // Retry only the legs that carry no code (first password submit, mobile confirmation),
        // where rotating to another CM server is free.
        if (!string.IsNullOrEmpty(twoFactorCode) || !string.IsNullOrEmpty(emailCode))
        {
            return await PollCredentialsAuthAsync(
                username,
                password,
                twoFactorCode,
                emailCode,
                allowMobileConfirmation,
                cancellationToken);
        }

        // Codes typed before the last Steam session ended; the retry's new session never saw them.
        var codesBeforeDrop = 0;
        return await RetryOnBusyCmLockedAsync(
            async () =>
            {
                if (codesBeforeDrop > 0) RefusePhoneApprovalCodes(login, codesBeforeDrop);
                try
                {
                    return await PollCredentialsAuthAsync(
                        username,
                        password,
                        twoFactorCode,
                        emailCode,
                        allowMobileConfirmation,
                        cancellationToken);
                }
                catch
                {
                    // Dropped only once a new session starts: a last attempt ends the sign-in, which answers them.
                    lock (_loginOwnerLock)
                        codesBeforeDrop = _phoneApproval is { } phone && phone.Login == login ? phone.Sent.Count : 0;
                    throw;
                }
            },
            stepName,
            cancellationToken);
    }

    /// <summary>
    /// Logout from Steam and clear stored credentials
    /// </summary>
    /// <summary>Trusted installation invalidation; request paths supply their resolved caller.</summary>
    public Task LogoutAsync() => LogoutAsync((IntegrationCaller?)null);

    public async Task LogoutAsync(IntegrationCaller? caller)
    {
        IntegrationLease release = await _steamAuthRepository.BeginIntegrationReleaseAsync(caller);
        try
        {
            await using (release) await LogoutAsync(release);
        }
        finally
        {
            // Sent once the release has ended, so a page that reads the status on it finds the sign-out over.
            await _notifications.NotifyAdminAsync(SignalREvents.SteamAuthStatusChanged);
        }
    }

    // The caller sends the status event after it has ended the release.
    private async Task LogoutAsync(IntegrationLease release)
    {
        _steamAuthRepository.ValidateIntegrationLease(release);
        CancelLogin();
        // An import or a mapping apply holds the depot flag too, but does not use the Steam session.
        if (_picsCrawlRunning && _currentRebuildCts is { } rebuild)
        {
            try
            {
                _currentMappingReporter?.RequestCancellation();
                rebuild.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // A run that ended between the read and the cancel has nothing left to stop.
            }
            if (_currentBuildTask is { } build) await Task.WhenAny(build, Task.Delay(3000));
        }

        // Queued before the session requests end, so none that begins now gets the gate first.
        Task gate = _sessionGate.WaitAsync(_cancellationTokenSource.Token);
        CancellationTokenSource ended;
        Task requestsEnded;
        lock (_loginOwnerLock)
        {
            ended = _signOut;
            _signOut = new CancellationTokenSource();
            requestsEnded = ended.CancelAsync();
        }
        using (ended) await requestsEnded;
        await gate;
        try
        {
            _intentionalDisconnect = true;
            await DisconnectAsync();
            // The session signs out even when the file write fails, so a kept file never lets the old
            // credential log back on until a restart.
            try
            {
                _steamAuthRepository.CompleteIntegrationRelease(release, auth =>
                {
                    auth.OwnerAccountId = null;
                    auth.RefreshToken = null;
                    auth.Username = null;
                    auth.LastAuthenticated = null;
                    auth.Mode = SteamAuthMode.Anonymous.ToWireString();
                });
            }
            finally
            {
                lock (_loginOwnerLock)
                {
                    _sessionCredential = null;
                    _isLoggedOn = false;
                }
            }
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    internal sealed class CredentialsAuthPollOutcome
    {
        public bool Success { get; init; }
        public AuthenticationResult Result { get; init; } = new();
        public string? AccountName { get; init; }
        public string? RefreshToken { get; init; }

        /// <summary>The Steam session to keep for a code by email; null when the next code needs a new one.</summary>
        public EmailSignIn? EmailSignIn { get; init; }
    }

    // Virtual so a test can make Steam's poll answer without a live Steam client.
    internal virtual async Task<CredentialsAuthPollOutcome> PollCredentialsAuthAsync(
        string username,
        string password,
        string? twoFactorCode,
        string? emailCode,
        bool allowMobileConfirmation,
        CancellationToken cancellationToken)
    {
        await ConnectToSteamAsync(TimeSpan.FromSeconds(30), cancellationToken);

        EmailSignIn? kept;
        lock (_loginOwnerLock) kept = _emailSignIn;
        WebAuthenticator authenticator;
        CredentialsAuthSession authSession;
        if (kept is not null)
        {
            authSession = kept.Session;
            authenticator = kept.Authenticator;
            authenticator.TakeEmailCode(emailCode!);
        }
        else
        {
            authenticator = new WebAuthenticator(twoFactorCode, emailCode, allowMobileConfirmation);
            try
            {
                authSession = await _steamClient!.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
                {
                    Username = username,
                    Password = password,
                    IsPersistentSession = true,
                    Authenticator = authenticator
                });
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // SteamKit2 cancels the pending job when the connection drops or does not answer locally;
                // map it so the retry and sign-in ending treat it as a busy-server connection loss.
                throw new SteamConnectionLostException("Steam connection dropped during sign-in");
            }
        }

        global::SteamKit2.Authentication.AuthPollResult pollResponse;
        // While Steam waits for the phone approval it also takes a Steam Guard code into the same session; the next poll
        // then returns the tokens.
        using CancellationTokenSource codesDone = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var codes = allowMobileConfirmation && string.IsNullOrEmpty(twoFactorCode) ? PhoneApprovalCodes : null;
        var sendingCodes = codes is null ? Task.CompletedTask : SendPhoneApprovalCodesAsync(authSession, codes, codesDone.Token);
        try
        {
            pollResponse = await authSession.PollingWaitForResultAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // SteamKit2 fails in-flight jobs with TaskCanceledException on a LOCAL failure (the
            // connection dropped mid-poll) - distinct from AsyncJobFailedException (the remote CM
            // dropped the job) and from a genuine caller cancellation (cancellationToken). Map it so the
            // CM-rotation retry treats it like any other transient connection loss.
            throw new SteamConnectionLostException("Steam connection dropped during sign-in");
        }
        catch (AuthenticationException authEx) when (kept is not null && authEx.Result == EResult.Expired)
        {
            // The session that asked for the code ran out meanwhile. A new one makes Steam send the next email; it is not a
            // kept one, so this request begins no further session.
            _logger.LogInformation("The Steam session that asked for the email code ran out - starting a new one");
            cancellationToken.ThrowIfCancellationRequested();
            lock (_loginOwnerLock) _emailSignIn = null;
            return await PollCredentialsAuthAsync(
                username, password, twoFactorCode, emailCode, allowMobileConfirmation, cancellationToken);
        }
        catch (AuthenticationException authEx) when (authEx.Result == EResult.Expired
            && !authenticator.NeedsTwoFactor && !authenticator.NeedsEmailCode)
        {
            _logger.LogWarning("Authentication session expired - user did not confirm in time");
            return new CredentialsAuthPollOutcome
            {
                Success = false,
                Result = new AuthenticationResult
                {
                    Success = false,
                    SessionExpired = true,
                    Message =
                        "Authentication session expired. Please try again and confirm on your Steam Mobile App within 2 minutes, or use a 2FA code instead."
                }
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or AuthenticationException { Result: EResult.Expired })
        {
            // Expired here answers a typed code in a session this request began, so that code is refused like a wrong one.
            bool codeRefused = authenticator.CodeWasRejected || ex is AuthenticationException;
            if (authenticator.NeedsMobileConfirmation)
            {
                return new CredentialsAuthPollOutcome
                {
                    Success = false,
                    Result = new AuthenticationResult
                    {
                        Success = false,
                        RequiresMobileConfirmation = true,
                        Message = "Mobile confirmation required",
                        StageKey = "errors.steam.mobileConfirmationRequired"
                    }
                };
            }

            if (authenticator.NeedsTwoFactor)
            {
                return new CredentialsAuthPollOutcome
                {
                    Success = false,
                    Result = new AuthenticationResult
                    {
                        Success = false,
                        RequiresTwoFactor = true,
                        Message = codeRefused
                            ? "Steam did not accept that two-factor code. Codes expire quickly and each one works once, so open your authenticator and enter the current code."
                            : "Two-factor authentication code required",
                        StageKey = codeRefused ? "modals.steamAuth.errors.codeRejected" : null
                    }
                };
            }

            if (authenticator.NeedsEmailCode)
            {
                return new CredentialsAuthPollOutcome
                {
                    Success = false,
                    Result = new AuthenticationResult
                    {
                        Success = false,
                        RequiresEmailCode = true,
                        Message = codeRefused
                            ? "Steam did not accept that email code. Check the latest message from Steam and enter the code it contains."
                            : "Email verification code required",
                        StageKey = codeRefused ? "modals.steamAuth.errors.emailCodeRejected" : null
                    },
                    // A session that ran out takes no further code.
                    EmailSignIn = ex is AuthenticationException ? null : new EmailSignIn(authSession, authenticator, _steamClient!)
                };
            }

            throw;
        }
        finally
        {
            await codesDone.CancelAsync();
            await sendingCodes;
        }

        if (pollResponse == null)
        {
            throw new InvalidOperationException("Authentication failed - no poll response received");
        }

        return new CredentialsAuthPollOutcome
        {
            Success = true,
            AccountName = pollResponse.AccountName,
            RefreshToken = pollResponse.RefreshToken
        };
    }

    /// <summary>
    /// Sends each code typed during the phone approval into <paramref name="session"/> and answers whether Steam took it,
    /// until the poll ends.
    /// </summary>
    private static async Task SendPhoneApprovalCodesAsync(
        CredentialsAuthSession session, ChannelReader<PhoneApprovalCode> codes, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var code in codes.ReadAllAsync(cancellationToken))
            {
                // Answered already: dropped when an earlier session ended, or its sign-in is over.
                if (code.Accepted.Task.IsCompleted || code.Dropped.Task.IsCompleted) continue;
                try
                {
                    await session.SendSteamGuardCodeAsync(code.Code, global::SteamKit2.Internal.EAuthSessionGuardType.k_EAuthSessionGuardType_DeviceCode);
                    code.Accepted.TrySetResult(true);
                }
                // Steam refused the code (a wrong or spent code, or a session that takes none).
                catch (AuthenticationException)
                {
                    code.Accepted.TrySetResult(false);
                }
                // The send's job failed the way the poll's own jobs do (see the poll's catches above), so Steam gave no
                // answer about the code.
                catch (Exception ex) when (ex is AsyncJobFailedException
                    || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    code.Dropped.TrySetResult();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The poll ended.
        }
    }

    /// <summary>
    /// Simple authenticator for web-based authentication
    /// </summary>
    // Internal rather than private, with InternalsVisibleTo("LancacheManager.Tests"), so a test can
    // prove a rejected code is never handed back. Resubmitting one spins SteamKit2's guard loop with
    // no delay and no exit, and nothing else in the stack can catch that.
    internal class WebAuthenticator : IAuthenticator
    {
        private readonly string? _twoFactorCode;
        private string? _emailCode;
        private readonly bool _allowMobileConfirmation;

        public bool NeedsTwoFactor { get; private set; }
        public bool NeedsEmailCode { get; private set; }
        public bool NeedsMobileConfirmation { get; private set; }

        /// <summary>
        /// Set when Steam rejected the code that was submitted, as opposed to never having been
        /// given one. The two need different wording: the first prompt asks for a code, a rejection
        /// has to say the code did not work or the user retypes the same one.
        /// </summary>
        public bool CodeWasRejected { get; private set; }

        public WebAuthenticator(string? twoFactorCode, string? emailCode, bool allowMobileConfirmation = false)
        {
            _twoFactorCode = twoFactorCode;
            _emailCode = emailCode;
            _allowMobileConfirmation = allowMobileConfirmation;
        }

        /// <summary>Takes the next code for the session this authenticator belongs to, which SteamKit2 cannot exchange.</summary>
        public void TakeEmailCode(string emailCode)
        {
            _emailCode = emailCode;
            CodeWasRejected = false;
        }

        public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect)
        {
            NeedsTwoFactor = true;
            // Steam sets previousCodeWasIncorrect after rejecting the last code and asks again for a
            // NEW one. A submitted code is single-use, so returning the same one leaves SteamKit2's
            // resubmit loop with nothing to change: it sends, gets TwoFactorCodeMismatch, and asks
            // again immediately, with no delay and no exit. Failing here ends the poll, and the
            // InvalidOperationException catch turns it into RequiresTwoFactor so the modal asks for
            // a fresh code.
            if (previousCodeWasIncorrect)
            {
                CodeWasRejected = true;
                throw new InvalidOperationException("Two-factor code was rejected");
            }
            if (!string.IsNullOrEmpty(_twoFactorCode))
            {
                return Task.FromResult(_twoFactorCode);
            }
            throw new InvalidOperationException("Two-factor code required");
        }

        public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect)
        {
            NeedsEmailCode = true;
            // Same single-use rule as the device code above.
            if (previousCodeWasIncorrect)
            {
                CodeWasRejected = true;
                throw new InvalidOperationException("Email code was rejected");
            }
            if (!string.IsNullOrEmpty(_emailCode))
            {
                return Task.FromResult(_emailCode);
            }
            throw new InvalidOperationException("Email code required");
        }

        public Task<bool> AcceptDeviceConfirmationAsync()
        {
            // If user provided a 2FA code, don't wait for mobile confirmation
            // Return false so SteamKit2 will call GetDeviceCodeAsync instead
            if (!string.IsNullOrEmpty(_twoFactorCode))
            {
                return Task.FromResult(false);
            }

            // If mobile confirmation is not allowed and no code provided, throw error
            if (!_allowMobileConfirmation)
            {
                NeedsMobileConfirmation = true;
                throw new InvalidOperationException("Mobile confirmation required");
            }

            // Return true to tell SteamKit2 to wait for the user to confirm via Steam Mobile App
            // This enables the mobile push notification flow
            return Task.FromResult(true);
        }
    }

}
