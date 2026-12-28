// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;
using LancacheManager.Models;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Middleware;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;

namespace LancacheManager.Core.Services;

public abstract partial class PrefillDaemonServiceBase
{
    /// <summary>
    /// The most recent background headless self-auth attempt fired after an involuntary
    /// FullPersistence recreate, or null when none has been triggered this service lifetime. The
    /// task never faults (it is wrapped by <see cref="InvokeSafeAsync"/>). Internal so tests can
    /// await the fire-and-forget attempt deterministically instead of polling.
    /// </summary>
    internal Task? LastHeadlessSelfAuthAttempt { get; private set; }

    // Sessions whose row missed the last write of the login state. Memory stays the truth: the state is
    // written again in the background and at manager stop, and the next sign-in or Log in writes it again
    // even when it changes no mark.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _loginStateRowsOutOfDate = new();

    /// <summary>
    /// Headless self-auth for a fresh persistent session whose named auth volume still holds a
    /// previous life's login (the fresh-login guard preserved it): the daemon only reads that stored
    /// login when it receives a <c>login</c> command, so issue one on the admin's behalf. The whole
    /// transaction - the live-status preflight, the login, and any silent cancellation - runs while
    /// OWNING <see cref="DaemonSession.LoginLock"/>, so a concurrent interactive login either wins
    /// the try-acquire before this attempt begins or starts only after this attempt's cleanup
    /// finished; it can never observe or inherit this attempt's challenge. While the login runs,
    /// <see cref="DaemonSession.SuppressLoginChallengePublication"/> keeps a daemon challenge from
    /// being published (state write + broadcast) by the transport event handler - this attempt
    /// consumes it from the command return channel and silently cancels it. Outcomes: an
    /// authenticated daemon flips through the existing auth-state flows; a challenge or a
    /// no-response is canceled daemon-side, and only a CONFIRMED cancel presents the ordinary
    /// needs-login state (an unconfirmed cancel marks the session errored when the login is still
    /// in flight - see <see cref="CancelHeadlessLoginAsync"/>). Never pushes a modal, notification, or challenge
    /// broadcast. Runs fire-and-forget in the background (never blocks or fails startup); any
    /// exception is observed and logged by the <see cref="InvokeSafeAsync"/> wrapper. Returns the
    /// outcome, or null when it did not try. <paramref name="cancellationToken"/> stops the attempt, and ends a
    /// login it already sent (except on Xbox, where that login runs to its outcome), when a person's sign-in
    /// takes over from the retry that runs it.
    /// </summary>
    internal async Task<LoginAttemptOutcome?> AttemptHeadlessPersistentSelfAuthAsync(
        DaemonSession session, CancellationToken cancellationToken = default)
    {
        // The session was torn down (shutdown/terminate) between the trigger and this task running.
        if (!IsSessionLive(session))
        {
            return null;
        }

        CancellationToken sessionEnded = session.CancellationTokenSource.Token;
        // The retry's own token also stops this attempt, so a person's sign-in is not kept waiting behind it.
        using CancellationTokenSource attemptStop = CancellationTokenSource.CreateLinkedTokenSource(sessionEnded, cancellationToken);
        CancellationToken loginStop = attemptStop.Token;

        // Try-acquire like the interactive entry point, but bail silently instead of throwing: a
        // held lock means an interactive login is already in flight - the user got there first and
        // this attempt is unnecessary.
        if (!await session.LoginLock.WaitAsync(0, sessionEnded))
        {
            return null;
        }

        var abandonedLoginCleanup = new AbandonedLoginCleanupHolder();
        try
        {
            EnsureCurrentSession(session);

            // A cached challenge means an interactive login is mid-flow (paused/reopened modal), and a
            // set login operation means a person's sign-in is in progress; never cancel or restart
            // either out from under the user.
            if (session.PendingLoginChallenge is not null || session.LoginOperationId is not null)
            {
                return null;
            }

            // One live-status preflight, applied through the same handler every socket status push
            // uses, so an already-authenticated daemon (anonymous services, or a login-required
            // daemon that authenticated earlier) reconciles to Authenticated and broadcasts through
            // the existing flows instead of being skipped silently.
            var signOutCount = session.SignOutCount;
            DaemonStatus? preflight;
            try
            {
                preflight = await session.Client.GetStatusAsync(loginStop);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !sessionEnded.IsCancellationRequested)
            {
                // A person's sign-in took over before this try sent a login, so there is nothing to end.
                return null;
            }
            // The mark is read after the status round trip: a person's Cancel during it has to win.
            // A logged-in report while that mark is set stays signed out.
            if (preflight?.Status == "logged-in")
            {
                await ApplyStatusAsync(session, preflight, signOutCount);
                lock (session.PrefillLock)
                {
                    if (session.LoginCanceledByPerson)
                    {
                        return null;
                    }
                }

                return LoginAttemptOutcome.Authenticated;
            }

            bool settledBeforeTry;
            lock (session.PrefillLock)
            {
                // A person canceled the last sign-in, so the container stays signed out until someone signs in. Read
                // under the lock that marks this sign-in as automatic, so a person's cancel sees one or the other.
                // A sign-out the daemon reported without the drop code also leaves the saved login unused until a
                // person signs in.
                if (session.LoginCanceledByPerson || session.SignedOut)
                {
                    return null;
                }
                // Unsettled only once a sign-in is really sent: a try that returns before it leaves the session as it
                // found it, so a pending image update still applies. The login lock this try holds already keeps
                // the image update away until here.
                settledBeforeTry = session.LoginSettled;
                session.LoginSettled = false;
                session.SuppressLoginChallengePublication = true;
                session.SigningInAutomatically = true;
            }
            // Subscribed before the login is sent, so the wait below also sees a drop that came before it started.
            var socketDropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task OnSocketDropped()
            {
                socketDropped.TrySetResult();
                return Task.CompletedTask;
            }
            if (Platform == PrefillPlatform.Xbox)
            {
                session.Client.OnDisconnected += OnSocketDropped;
            }
            try
            {
                // The Xbox daemon erases its saved login when a cancel-login meets a login it is still running, so a
                // sent Xbox login runs to its outcome and a person's sign-in waits for it; the takeover stops only the
                // preflight read above.
                var authStateBeforeLogin = session.AuthState;
                LoginAttemptResult result;
                try
                {
                    result = await StartLoginCoreAsync(
                        session,
                        session.Id,
                        timeout: null,
                        abandonedLoginCleanup,
                        onCommandDispatched: null,
                        loginId: null,
                        statusReadSignedOut: preflight is not null,
                        signOutCount,
                        Platform == PrefillPlatform.Xbox ? sessionEnded : loginStop);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or ConflictException))
                {
                    // A login whose connect or send failed has no outcome, and a cancel-login over the same socket would
                    // fail the same way, so none is sent and no outcome is waited for. It ends signed out and settled, as
                    // every saved sign-in ending is, the next Log in cancels it first in case it reached the daemon, and
                    // the caller's retry runs.
                    _logger.LogWarning(ex,
                        "Headless self-auth for persistent {ServiceName} session {SessionId} could not send its login; ending it signed out",
                        ServiceName, session.Id);
                    await EndUnansweredLoginAsync(session, authStateBeforeLogin, settledBeforeLogin: true);
                    return LoginAttemptOutcome.NoResponse;
                }
                catch (ConflictException)
                {
                    // A cancel still running refused this try before it sent anything, so the session stays as it was
                    // found; the caller retries.
                    await EndUnansweredLoginAsync(session, authStateBeforeLogin, settledBeforeTry);
                    throw;
                }
                // The Xbox status read says only whether the daemon is signed in, so a saved-login sign-in that is still
                // running (up to six Microsoft calls of 20 s each) reads like no response, and canceling it would erase
                // the saved login. The daemon's own push of the outcome ends the wait; the bound is above that worst case.
                // The session token, not the takeover, keeps a person's Log in from stopping it.
                if (result.Outcome == LoginAttemptOutcome.NoResponse && Platform == PrefillPlatform.Xbox)
                {
                    var signInEnded = new TaskCompletionSource<DaemonStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Task OnSignInEnded(DaemonStatus status)
                    {
                        if (status.Status is "logged-in" or "awaiting-login")
                        {
                            signInEnded.TrySetResult(status);
                        }
                        return Task.CompletedTask;
                    }
                    session.Client.OnStatusUpdate += OnSignInEnded;
                    using var boundStop = new CancellationTokenSource(Timeout.InfiniteTimeSpan, CacheStatusClock);
                    using CancellationTokenSource boundedReads = CancellationTokenSource.CreateLinkedTokenSource(sessionEnded, boundStop.Token);
                    try
                    {
                        signOutCount = session.SignOutCount;
                        // Read after subscribing: an outcome pushed before the subscription would otherwise be missed.
                        DaemonStatus? ended = await session.Client.GetStatusAsync(sessionEnded);
                        // A preflight that failed leaves this read, made after the login was sent, to name its daemon.
                        var sentTo = preflight?.DaemonInstanceId ?? ended?.DaemonInstanceId;
                        if (ended is { Status: not "logged-in", IsLoggingIn: false }
                            && ended.DaemonInstanceId == sentTo)
                        {
                            // The daemon says no sign-in runs. An older Xbox daemon clears its sign-in flag just before it
                            // pushes the failure, so a read in that gap is followed by the push; the 5 s is the same pause
                            // the after-drop reads use. With no push the read stands and no branch below matches.
                            await Task.WhenAny(signInEnded.Task, Task.Delay(TimeSpan.FromSeconds(5), CacheStatusClock, sessionEnded));
                            sessionEnded.ThrowIfCancellationRequested();
                            if (signInEnded.Task.IsCompleted)
                            {
                                ended = signInEnded.Task.Result;
                            }
                        }
                        else if (ended?.Status != "logged-in")
                        {
                            var bound = TimeSpan.FromMinutes(2);
                            var started = CacheStatusClock.GetUtcNow();
                            boundStop.CancelAfter(bound);
                            // Task.WhenAny over TaskCompletionSource.Task values takes no cancellation token or timeout.
                            await Task.WhenAny(signInEnded.Task, socketDropped.Task).WaitAsync(bound, CacheStatusClock, sessionEnded);
                            if (!signInEnded.Task.IsCompleted)
                            {
                                // The socket dropped. Only the daemon the login went to can push its outcome, so a
                                // daemon that kept running is waited for. A restarted one has no sign-in left, and a
                                // cancel-login is never sent: it would erase a running one's saved login. A failed read
                                // says nothing about that daemon, so it is read again until it answers or the bound ends.
                                var afterDrop = await session.Client.GetStatusAsync(boundedReads.Token);
                                while (afterDrop is null && CacheStatusClock.GetUtcNow() - started < bound)
                                {
                                    await Task.WhenAny(signInEnded.Task, Task.Delay(TimeSpan.FromSeconds(5), CacheStatusClock, boundedReads.Token));
                                    // A session that ends during the pause stops here, as the waits above do.
                                    sessionEnded.ThrowIfCancellationRequested();
                                    if (signInEnded.Task.IsCompleted)
                                    {
                                        break;
                                    }
                                    afterDrop = await session.Client.GetStatusAsync(boundedReads.Token);
                                }
                                if (afterDrop?.Status == "logged-in")
                                {
                                    signInEnded.TrySetResult(afterDrop);
                                }
                                // A daemon that never answered before the bound ends signed out like a restarted one, and
                                // so does one that says no sign-in runs: its outcome went out while the socket was down.
                                // An older daemon does not say, so it is waited for.
                                else if (afterDrop is not null && afterDrop.IsLoggingIn != false
                                    && (sentTo is null || afterDrop.DaemonInstanceId == sentTo))
                                {
                                    var remaining = bound - (CacheStatusClock.GetUtcNow() - started);
                                    // TaskCompletionSource.Task (signInEnded.Task) takes no cancellation token or timeout.
                                    await signInEnded.Task.WaitAsync(
                                        remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, CacheStatusClock, sessionEnded);
                                }
                                else if (afterDrop is { IsLoggingIn: false } && (sentTo is null || afterDrop.DaemonInstanceId == sentTo))
                                {
                                    // An older Xbox daemon clears its sign-in flag just before it pushes the failure, so a
                                    // read in that gap is followed by the push; the 5 s is the same pause as between reads.
                                    await Task.WhenAny(signInEnded.Task, Task.Delay(TimeSpan.FromSeconds(5), CacheStatusClock, sessionEnded));
                                }
                            }
                            ended = signInEnded.Task.IsCompleted ? signInEnded.Task.Result : null;
                        }
                        if (ended is null)
                        {
                            // The daemon may still be in this sign-in or about to push its failure, so the next Log in
                            // cancels it first, as after a person's saved sign-in drops.
                            session.LoginLeftRunning = true;
                            await FailLoginFastAsync(session, session.Id, "The daemon disconnected during the saved sign-in.");
                            result = LoginAttemptResult.LoginFailed;
                        }
                        else if (ended.Status == "logged-in")
                        {
                            await ApplyStatusAsync(session, ended, signOutCount);
                            result = LoginAttemptResult.Authenticated;
                        }
                        else if (TryGetLoginFailureMessage(ended, out var failureMessage))
                        {
                            await FailLoginFastAsync(session, session.Id, failureMessage);
                            result = LoginAttemptResult.LoginFailed;
                        }
                    }
                    catch (Exception ex) when (ex is TimeoutException
                        || (ex is OperationCanceledException && boundStop.IsCancellationRequested && !sessionEnded.IsCancellationRequested))
                    {
                        // A logged-in push that landed as the bound ended a wait or a read still signed the daemon in.
                        if (signInEnded.Task.IsCompleted && signInEnded.Task.Result.Status == "logged-in")
                        {
                            await ApplyStatusAsync(session, signInEnded.Task.Result, signOutCount);
                            result = LoginAttemptResult.Authenticated;
                        }
                        else if (ex is OperationCanceledException)
                        {
                            // The bound ended a read made after the drop. Like a daemon that never answered before the
                            // bound, this ends signed out with no cancel-login, which would erase a running sign-in's
                            // saved login. The next Log in cancels it first.
                            session.LoginLeftRunning = true;
                            await FailLoginFastAsync(session, session.Id, "The daemon disconnected during the saved sign-in.");
                            result = LoginAttemptResult.LoginFailed;
                        }
                        // A wait past the daemon's worst case with no outcome is treated as unanswered and canceled below.
                    }
                    finally
                    {
                        session.Client.OnStatusUpdate -= OnSignInEnded;
                    }
                }
                switch (result.Outcome)
                {
                    case LoginAttemptOutcome.Authenticated:
                        // The daemon self-authenticated from its stored volume login; the login flow
                        // already flipped auth state and broadcast through the existing flows. Its status
                        // push skipped the settle while this attempt suppressed the challenge, so the
                        // attempt settles the session; a persistent container's image update waits for it.
                        // A person's cancel that landed while the command was in flight stays signed out,
                        // and an unconfirmed daemon cancel still has to be read before the session is left up.
                        // The daemon is signed in under that mark, so the witness records it for the next drop and
                        // for a later Log in.
                        bool personCanceledDuringAttempt;
                        lock (session.PrefillLock)
                        {
                            personCanceledDuringAttempt = session.LoginCanceledByPerson;
                            if (!personCanceledDuringAttempt)
                            {
                                session.LoginSettled = true;
                            }
                            else
                            {
                                session.LoggedInWhilePersonCanceled = true;
                            }
                        }
                        if (personCanceledDuringAttempt)
                        {
                            await SaveLoginStateAsync(session, CancellationToken.None);
                            await CancelHeadlessLoginAsync(session, result, sessionEnded);
                        }
                        return LoginAttemptOutcome.Authenticated;

                    case LoginAttemptOutcome.Failed:
                        // The daemon itself failed the attempt (fail-fast path): auth state was
                        // already reset to NotAuthenticated and notified, no login is left in
                        // flight, and the failure was already logged with the daemon's own text.
                        return LoginAttemptOutcome.Failed;

                    default:
                        // ChallengeIssued: the stored login is gone/invalid and the daemon wants
                        // credentials nobody is present to type. NoResponse: the daemon neither
                        // authenticated nor challenged within the bounded waits, and may still be
                        // processing the login command; it must not be left visibly LoggingIn.
                        // Both need a confirmed daemon-side cancellation.
                        await CancelHeadlessLoginAsync(session, result, sessionEnded);
                        return result.Outcome;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !sessionEnded.IsCancellationRequested)
            {
                // A person's sign-in takes over from the retry: end the login this attempt already sent,
                // so theirs starts clean, and free the lock for it. On Xbox the takeover does not reach the
                // sent login; this also catches the cancel an app-made cancel throws there while a takeover is set.
                await CancelHeadlessLoginAsync(session, null, sessionEnded);
                return null;
            }
            finally
            {
                session.Client.OnDisconnected -= OnSocketDropped;
                session.SuppressLoginChallengePublication = false;
                session.SigningInAutomatically = false;
            }
        }
        finally
        {
            // A fail-fast login leaves its cleanup holding the lock. This try ends only once the lock is free, so a
            // person's sign-in that waits on it is not then refused at the lock.
            if (abandonedLoginCleanup.Task is { } cleanup)
            {
                await cleanup;
            }
            session.LoginLock.Release();
        }
    }

    /// <summary>
    /// Runs one sign-in with the saved login, for a container start or for a scheduled run. It is published as
    /// <see cref="DaemonSession.StartupSignIn"/> and runs under the retry's stop token, so a drop during it reuses that
    /// token, and a person's Log in stops it and waits for its end. A person's Cancel of a Log in waiting behind it does
    /// not stop it; that Cancel's mark keeps the container signed out if it signs in. Returns the outcome, or null when
    /// it did not try or a person's sign-in took over.
    /// </summary>
    internal async Task<LoginAttemptOutcome?> SignInWithSavedLoginAsync(DaemonSession session)
    {
        var signIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource? installed = null;
        CancellationToken takeOver;
        lock (session.PrefillLock)
        {
            CancellationTokenSource? stop = session.SignInAgainCancel;
            // A person's Log in reads the token and this try once, before it waits for the lock, so none starts behind
            // one that is on its way. A retry that is being stopped still needs its own token to empty its place.
            if (session.StartupSignIn is { IsCompleted: false }
                || session.LoginRequests.Values.Any((DaemonSession.LoginRequest request) => request is { Canceled: false, Attempt: null })
                || (stop is { IsCancellationRequested: true } && session.SignInAgainAfterDrop is { IsCompleted: false }))
            {
                return null;
            }
            // A token an earlier Log in or Cancel used up would end this try at once.
            if (stop is null || stop.IsCancellationRequested)
            {
                installed = new CancellationTokenSource();
                session.SignInAgainCancel = installed;
                stop = installed;
            }
            takeOver = stop.Token;
            session.StartupSignIn = signIn.Task;
            session.SavedSignInOwed = false;
        }
        bool startAnother = false;
        LoginAttemptOutcome? outcome = null;
        try
        {
            // A person's sign-in that took over leaves no retry behind it; a refused log-on or no response
            // starts the Steam retry.
            outcome = await AttemptHeadlessPersistentSelfAuthAsync(session, takeOver);
            if (outcome is LoginAttemptOutcome.NoResponse or LoginAttemptOutcome.Failed
                && Platform == PrefillPlatform.Steam
                && !takeOver.IsCancellationRequested)
            {
                StartSignInAgain(session);
            }
            return outcome;
        }
        finally
        {
            lock (session.PrefillLock)
            {
                if (session.SavedSignInOwed)
                {
                    session.SavedSignInOwed = false;
                    startAnother = outcome is not null and not LoginAttemptOutcome.Authenticated
                        && !takeOver.IsCancellationRequested
                        && session.Status == DaemonSessionStatus.Active
                        && IsSessionLive(session)
                        && session.AuthState != DaemonAuthState.Authenticated
                        && session.LoginOperationId is null
                        && !session.SignedOut
                        && !session.LoginCanceledByPerson;
                }
                // Ended before the token is cleared, so a sign-in that reads this try as running also
                // reads its token.
                signIn.TrySetResult();
                // A drop during this try reuses this source for its retry. Clearing it
                // here would leave that retry with a token a person's Cancel cannot see.
                if (installed is not null
                    && ReferenceEquals(session.SignInAgainCancel, installed)
                    && session.SignInAgainAfterDrop is null)
                    session.SignInAgainCancel = null;
            }
            if (startAnother)
            {
                SignInWithSavedLoginInBackground(session);
            }
        }
    }

    // The first try waits 30 s so a short network blip, or a prefill run the drop cut off and that is
    // still stopping, clears first. The waits grow because each try is a full sign-in and a refused saved
    // login is retried with the same schedule as an unreachable Steam.
    private static readonly TimeSpan[] _signInAgainDelays =
    [
        TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(30)
    ];

    private void StartSignInAgain(DaemonSession session)
    {
        lock (session.PrefillLock)
        {
            // An errored session is replaced at its next start; it gets no more sign-in commands.
            if (session.Status == DaemonSessionStatus.Failed)
            {
                return;
            }
            if (session.SignInAgainAfterDrop is not null)
            {
                return;
            }
            // The daemon also writes the drop code for a sign-in a person canceled; that stays signed out. A
            // later connection drop clears the mark before it calls here. Read under the same lock that starts
            // the retry, so a cancel cannot land between the two.
            if (session.LoginCanceledByPerson)
            {
                return;
            }
            var signInCount = session.SignInCount;
            // A startup headless try already holds this token. Replacing it would leave that try
            // running after a person's Cancel, which only cancels the source stored here.
            var takeOver = session.SignInAgainCancel;
            if (takeOver is null || takeOver.IsCancellationRequested)
            {
                takeOver = new CancellationTokenSource();
                session.SignInAgainCancel = takeOver;
            }
            session.SignInAgainAfterDrop = InvokeSafeAsync(
                () => SignInAgainAfterDropAsync(session, signInCount, takeOver.Token),
                nameof(SignInAgainAfterDropAsync));
        }
    }

    // Called under the session lock. The mark is the keep, and any logged-in seen before this cancel does
    // not turn the cancel's own auth-lost into a later drop. Only an always-on container keeps the mark: a page
    // session has no saved login that could sign it in later, and nothing logs its account out, so a sign-in its
    // daemon finishes beside the cancel counts.
    private void RememberPersonCancel(DaemonSession session)
    {
        session.LoginCanceledByPerson = session.IsPersistent;
        session.LoggedInWhilePersonCanceled = false;
    }

    // Stores the session's login state on its row: the cancel mark, the logged-in witness, the log-off mark,
    // the last sign-in time and the re-login date. Each write reads all five when it runs, one write at a
    // time, so the last write stores the latest state whatever order the callers arrive in. The write is
    // tried once more after a failure. If it still fails, memory stays the truth: the session is recorded
    // as out of date and the state is written again until a write lands.
    private async Task SaveLoginStateAsync(DaemonSession session, CancellationToken cancellationToken = default)
    {
        await session.LoginStateWrites.WaitAsync(cancellationToken);
        try
        {
            const int attempts = 2;
            for (var attempt = 1; ; attempt++)
            {
                var canceled = false;
                var loggedInWhileCanceled = false;
                var signedOut = false;
                try
                {
                    DateTime lastLoginAt;
                    DateTime expiresAt;
                    lock (session.PrefillLock)
                    {
                        canceled = session.LoginCanceledByPerson;
                        loggedInWhileCanceled = session.LoggedInWhilePersonCanceled;
                        signedOut = session.SignedOut;
                        lastLoginAt = session.LastLoginAt;
                        expiresAt = session.ExpiresAt;
                    }

                    await _sessionService.SetLoginStateAsync(session.Id, canceled, loggedInWhileCanceled, signedOut,
                        lastLoginAt, expiresAt, cancellationToken);
                    _loginStateRowsOutOfDate.TryRemove(session.Id, out _);
                    return;
                }
                catch (Exception ex) when (attempt < attempts && ex is not OperationCanceledException)
                {
                    _logger.LogError(ex,
                        "Could not store the login state (canceled {Canceled}, logged in while canceled {LoggedInWhileCanceled}, signed out {SignedOut}) for session {SessionId}; retrying the write",
                        canceled, loggedInWhileCanceled, signedOut, session.Id);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var firstMiss = _loginStateRowsOutOfDate.TryAdd(session.Id, 0);
                    _logger.LogError(ex,
                        "Could not store the login state (canceled {Canceled}, logged in while canceled {LoggedInWhileCanceled}, signed out {SignedOut}) for session {SessionId}; it is written again until a write lands",
                        canceled, loggedInWhileCanceled, signedOut, session.Id);
                    if (firstMiss)
                    {
                        FireAndForgetAsync(() => RewriteLoginStateAsync(session), nameof(RewriteLoginStateAsync));
                    }
                    return;
                }
            }
        }
        finally
        {
            session.LoginStateWrites.Release();
        }
    }

    // A row that missed its login state would let a manager restart sign the container back in or keep an old
    // re-login date, so it is written again every 30 s while the session lives, until one write lands.
    private async Task RewriteLoginStateAsync(DaemonSession session)
    {
        var sessionEnded = session.CancellationTokenSource.Token;
        try
        {
            while (_loginStateRowsOutOfDate.ContainsKey(session.Id))
            {
                await Task.Delay(TimeSpan.FromSeconds(30), CacheStatusClock, sessionEnded);
                await SaveLoginStateAsync(session);
            }
        }
        catch (OperationCanceledException) when (sessionEnded.IsCancellationRequested)
        {
            // The session ended. A container that replaces it copies the marks from this session's memory.
        }
    }

    // Empties the retry's place when it still holds this retry's; a newer retry has its own token source.
    private static void EmptyRetryPlace(DaemonSession session, CancellationToken cancellationToken)
    {
        lock (session.PrefillLock)
        {
            if (session.SignInAgainCancel is { } current && current.Token == cancellationToken)
            {
                session.SignInAgainAfterDrop = null;
            }
        }
    }

    private async Task SignInAgainAfterDropAsync(DaemonSession session, int signInCount, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Steam sign-in for persistent session {SessionId} was lost; signing in again with the saved login",
            session.Id);
        for (var attempt = 0; ; attempt++)
        {
            var delay = _signInAgainDelays[Math.Min(attempt, _signInAgainDelays.Length - 1)];
            LoginAttemptOutcome? outcome;
            try
            {
                using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(session.CancellationTokenSource.Token, cancellationToken);
                await Task.Delay(delay, CacheStatusClock, stop.Token);
                bool signedInMeanwhile;
                lock (session.PrefillLock)
                {
                    // An errored session gets no more sign-in commands, even from a retry it started before it errored.
                    if (session.Status == DaemonSessionStatus.Failed)
                    {
                        return;
                    }
                    signedInMeanwhile = session.SignInCount != signInCount;
                }
                if (signedInMeanwhile)
                {
                    // Signed in some other way while this waited. A reply the daemon sent before a drop can be
                    // applied after it and look like that, so read the daemon once: if it is still signed out
                    // this read applies the drop and starts the next retry in this one's place.
                    await GetSessionStatusAsync(session.Id, stop.Token);
                    return;
                }
                outcome = await AttemptHeadlessPersistentSelfAuthAsync(session, cancellationToken);
                if (outcome == LoginAttemptOutcome.Authenticated)
                {
                    lock (session.PrefillLock)
                    {
                        // No sign-in was applied since this retry started, so this try only confirmed a
                        // signed-in state the session may hold from an old reply. Free this retry's place
                        // so the read below can start a new one.
                        if (session.SignInCount == signInCount)
                        {
                            EmptyRetryPlace(session, cancellationToken);
                        }
                    }
                    // A drop pushed while this sign-in's own status reply was in flight can be applied
                    // before that reply. One more read applies the daemon's current state, so that drop
                    // starts a new retry.
                    await GetSessionStatusAsync(session.Id, stop.Token);
                    return;
                }
            }
            catch (ConflictException)
            {
                // A person's cancel of an earlier sign-in is still finishing.
                continue;
            }
            catch (OperationCanceledException) when (session.CancellationTokenSource.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            {
                // The session was stopped, or a person's sign-in took over, while this waited or tried.
                if (cancellationToken.IsCancellationRequested)
                {
                    EmptyRetryPlace(session, cancellationToken);
                }
                return;
            }
            catch (OperationCanceledException)
            {
                // Something else canceled the sign-in this try was making, not the retry itself; try again
                // at the next wait.
                continue;
            }
            catch (ObjectDisposedException)
            {
                // The service was disposed at shutdown while this waited.
                return;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                EmptyRetryPlace(session, cancellationToken);
                return;
            }
            if (outcome == LoginAttemptOutcome.ChallengeIssued
                || !IsSessionLive(session)
                || session.Status == DaemonSessionStatus.Failed)
            {
                return;
            }
            _logger.LogInformation(
                "Persistent session {SessionId} is not signed in to Steam yet; trying again after {Delay}",
                session.Id, _signInAgainDelays[Math.Min(attempt + 1, _signInAgainDelays.Length - 1)]);
        }
    }

    /// <summary>
    /// Silently cancels a headless login attempt that ended in a challenge or in no response, while
    /// the caller still owns <see cref="DaemonSession.LoginLock"/>. Only a cancel the daemon
    /// ACKNOWLEDGED may present the ordinary needs-login state - the daemon answers a repeat
    /// <c>login</c> command for an attempt it still considers in flight with "already in progress"
    /// WITHOUT re-emitting a challenge, so claiming needs-login after an unconfirmed cancel would
    /// wedge the admin's next interactive attempt. An unconfirmed cancel marks the session errored
    /// so the next start replaces it, unless a person's cancel finds the daemon logged in (the mark
    /// rule leaves it signed out) or gets a later cancel through and finds the daemon idle.
    /// </summary>
    private async Task CancelHeadlessLoginAsync(DaemonSession session, LoginAttemptResult? result, CancellationToken cancellationToken)
    {
        // Publication was suppressed, so nothing should be cached - clear defensively anyway, plus
        // the client's own held copy, before the daemon round-trip.
        ClearPendingLoginChallenge(session);
        session.Client.ClearPendingChallenges();

        var cancelConfirmed = await session.Client.CancelLoginWithOutcomeAsync(cancellationToken);

        if (cancelConfirmed)
        {
            session.AuthState = DaemonAuthState.NotAuthenticated;
            session.LoginSettled = true;
            await NotifyAuthStateChangeAsync(session);

            // A person's sign-in took over before the attempt had an outcome, so there is nothing to report.
            if (result is null)
            {
                return;
            }

            if (result.Outcome == LoginAttemptOutcome.ChallengeIssued)
            {
                _logger.LogWarning(
                    "Headless self-auth for persistent {ServiceName} session {SessionId} found no usable stored login (daemon answered with a {CredentialType} challenge); attempt canceled - awaiting interactive login",
                    ServiceName, session.Id, result.Challenge!.CredentialType);
            }
            else if (result.Outcome == LoginAttemptOutcome.Authenticated)
            {
                _logger.LogInformation(
                    "Headless self-auth for persistent {ServiceName} session {SessionId} signed in after a person canceled; the container stays signed out until they log in",
                    ServiceName, session.Id);
            }
            else
            {
                _logger.LogWarning(
                    "Headless self-auth for persistent {ServiceName} session {SessionId} got no response from the daemon (neither authenticated nor challenged); attempt canceled - awaiting interactive login",
                    ServiceName, session.Id);
            }

            return;
        }

        bool personCanceled;
        lock (session.PrefillLock)
        {
            personCanceled = session.LoginCanceledByPerson;
        }

        if (personCanceled)
        {
            // The person stopped this startup try. A logged-in daemon stays on the mark rule. A login
            // that is still in flight is canceled again until the daemon is idle. Error is only the
            // replacement path when that login never becomes idle, not the cancel by itself.
            if (await TrySettleUnconfirmedPersonCancelAsync(session, cancellationToken))
            {
                return;
            }
        }

        _logger.LogError(
            "Headless self-auth for persistent {ServiceName} session {SessionId} could not confirm daemon-side login cancellation; marking the session errored so the next start replaces the daemon cleanly",
            ServiceName, session.Id);
        await MarkLoginCancelUnconfirmedAsync(session, "errors.prefill.loginCancelUnconfirmed");
    }

    // A daemon that left a cancel unanswered may still hold that sign-in and refuse or ignore every later one, so
    // the session gets no more sign-in commands. A persistent session is errored and the next start replaces its
    // container; a temporary one keeps no saved login and no sweep ends an errored session, so it is ended here.
    // The session list words errorKey in the reader's language.
    private async Task MarkLoginCancelUnconfirmedAsync(DaemonSession session, string errorKey)
    {
        session.Status = DaemonSessionStatus.Failed;
        session.LoginSettled = false;
        session.ErrorMessage = errorKey;
        try
        {
            await NotifyHubAsync(session, EventSessionUpdated, DaemonSessionDto.FromSession(session));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Failed to broadcast session update after headless cancel recovery for session {SessionId}", session.Id);
        }
        if (!session.IsPersistent)
        {
            await TerminateSessionAsync(session.Id, "Login cancel was not confirmed", force: true, terminatedBy: "system",
                reasonKey: "signalr.prefillSession.loginCancelUnconfirmed");
        }
    }

    // The refusal of a request that met an unanswered cancel: the session was marked for replacement, or a
    // temporary one ended, so only a new session can sign in.
    private static ConflictException CancelUnconfirmedRefusal(DaemonSession session)
        => new($"The sign-in on session {session.Id} could not be canceled.")
        {
            StageKey = "errors.prefill.loginCancelUnconfirmed",
            Context = new() { ["sessionId"] = session.Id }
        };

    private static void ThrowIfSessionErrored(DaemonSession session)
    {
        lock (session.PrefillLock)
        {
            // An unconfirmed cancel, a dropped socket or a teardown errored this daemon; it gets no more sign-in commands.
            if (session.Status == DaemonSessionStatus.Failed)
            {
                throw new ConflictException($"Persistent session {session.Id} needs to be started again.")
                {
                    StageKey = "prefill.errors.sessionErrored",
                    Context = new() { ["sessionId"] = session.Id }
                };
            }
        }
    }

    // True when the daemon is logged in, or a later cancel is acknowledged. False when three
    // reads were thrown or returned no status, and when three reads returned a signed-out status
    // the cancel never acknowledged. The caller replaces the daemon on either false.
    private async Task<bool> TrySettleUnconfirmedPersonCancelAsync(DaemonSession session, CancellationToken cancellationToken)
    {
        const int finishedReads = 3;
        var signedOutReads = 0;
        var unknownReads = 0;
        while (signedOutReads < finishedReads)
        {
            DaemonStatus? live = null;
            var readFailed = false;
            var signOutCount = session.SignOutCount;
            try
            {
                live = await session.Client.GetStatusAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Could not read the daemon after an unconfirmed sign-in cancel for session {SessionId}",
                    session.Id);
                readFailed = true;
            }

            if (!readFailed && live is { Status: "logged-in" })
            {
                await ApplyStatusAsync(session, live, signOutCount);
                await PresentPersonCancelSignedOutAsync(session);
                return true;
            }

            // A thrown read, or a call that returned no status, is not a finished signed-out attempt.
            // Three of them still leave the login unconfirmed, so the caller replaces the daemon.
            if (readFailed || live is null)
            {
                unknownReads++;
                if (unknownReads >= finishedReads)
                {
                    return false;
                }

                continue;
            }

            signedOutReads++;
            if (signedOutReads == finishedReads)
            {
                return false;
            }

            bool acknowledged;
            try
            {
                acknowledged = await session.Client.CancelLoginWithOutcomeAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Retrying cancel-login failed for session {SessionId}",
                    session.Id);
                acknowledged = false;
            }

            if (acknowledged)
            {
                await PresentPersonCancelSignedOutAsync(session);
                return true;
            }
        }

        return false;
    }

    private async Task PresentPersonCancelSignedOutAsync(DaemonSession session)
    {
        DaemonAuthState previous;
        lock (session.PrefillLock)
        {
            previous = session.AuthState;
            // A page session has no mark, so a sign-in its daemon finished has signed it in already and stays.
            if (session.AuthState != DaemonAuthState.Authenticated)
            {
                session.AuthState = DaemonAuthState.NotAuthenticated;
            }

            session.LoginSettled = true;
            // A container whose daemon is logged in, or a cancel the daemon acknowledged, stays up and signed out. The
            // session keeps its status: one a dropped socket or a teardown errored meanwhile is replaced at its next start.
            // Three signed-out reads never reach here, and neither do three thrown or empty reads.
            // Those paths replace the daemon.
        }

        if (session.AuthState != previous)
        {
            await NotifyAuthStateChangeAsync(session);
        }
    }

    /// <summary>
    /// Gets the current status of a daemon session
    /// </summary>
    public async Task<DaemonStatus?> GetSessionStatusAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return null;
        }

        int signInCount;
        int signOutCount;
        long? sentLoginAttempt;
        lock (session.PrefillLock)
        {
            signInCount = session.SignInCount;
            signOutCount = session.SignOutCount;
            sentLoginAttempt = SentLoginAttempt(session);
        }
        var status = await session.Client.GetStatusAsync(cancellationToken);
        if (status is not null)
        {
            // A sign-in in flight reads the daemon's idle "awaiting-login" until the daemon itself reports
            // the result, so only a logged-in reply, or one that says no sign-in runs, may change the session's
            // sign-in state from here.
            if (session.LoginOperationId is null || status.Status == "logged-in")
                await ApplyStatusAsync(session, status, signOutCount, signInCount);
            else
                await EndLoginNotRunningAsync(session, status, sentLoginAttempt);
            await RecoverRunsAsync(session, status, cancellationToken);
        }
        else if (!session.Runs.IsEmpty)
        {
            MarkSessionRecovering(session);
            foreach (var run in session.Runs.Values.Where(run => run.TerminalCompletedFlag == 0))
                MarkRunRecovering(session, run);
            await SendRecoveryUpdateAsync(session, CacheStatusClock.GetUtcNow().UtcDateTime);
        }
        return status;
    }

    /// <summary>
    /// Login entry point shared by the persistent session's and a daemon session's Log in routes. Calls
    /// <paramref name="onCommandDispatched"/> once a fresh daemon login command has been sent, which picks the
    /// route's "Logged in" or "Already logged in" answer. Cached challenge resumes do not invoke the callback
    /// because they start no new daemon work.
    /// </summary>
    /// <param name="ownerSessionId">The auth session that started this sign-in; only its browser
    /// draws the sign-in's card. A persistent session belongs to the system owner, so its own
    /// <see cref="DaemonSession.UserId"/> cannot name the caller.</param>
    internal Task<CredentialChallenge?> StartPersistentLoginAsync(
        string sessionId,
        TimeSpan? timeout,
        Action onCommandDispatched,
        Guid ownerSessionId,
        Guid? loginId = null,
        CancellationToken cancellationToken = default)
    {
        return StartLoginEntryAsync(
            sessionId,
            timeout,
            accountId: null,
            onCommandDispatched,
            reuseIntegration: false,
            ownerSessionId,
            cancellationToken,
            loginId: loginId);
    }

    /// <summary>
    /// Imports the server-side integration login into the exact persistent daemon session, and calls
    /// <paramref name="onCommandDispatched"/> once the login command has been sent.
    /// </summary>
    /// <param name="ownerSessionId">See <see cref="StartPersistentLoginAsync"/>.</param>
    internal Task<CredentialChallenge?> ReusePersistentIntegrationLoginAsync(
        string sessionId,
        Guid? accountId,
        Action onCommandDispatched,
        Guid ownerSessionId,
        IntegrationLease? lease = null,
        Guid? loginId = null,
        CancellationToken cancellationToken = default)
    {
        return StartLoginEntryAsync(
            sessionId,
            timeout: null,
            accountId,
            onCommandDispatched,
            reuseIntegration: true,
            ownerSessionId,
            cancellationToken,
            lease,
            loginId);
    }

    /// <summary>
    /// Reports whether this platform can currently prepare a server-side integration login.
    /// Returned values are safe for the browser and never contain credentials.
    /// </summary>
    public virtual IntegrationLoginAvailability GetIntegrationLoginAvailability(Guid? accountId, IntegrationCaller? caller = null)
        => new(false, null, "not-supported");

    public virtual Task<IntegrationLease> AcquireIntegrationLoginAsync(
        IntegrationCaller caller, CancellationToken cancellationToken = default)
    {
        IntegrationLease.Refuse("not-supported");
        throw new InvalidOperationException("Unsupported integration login.");
    }

    /// <summary>
    /// Imports this platform's integration login into the exact session client.
    /// </summary>
    protected virtual Task<bool> ReuseIntegrationLoginAsync(
        DaemonSession session,
        Guid? accountId,
        Action onCommandDispatched,
        CancellationToken cancellationToken,
        IntegrationLease? lease = null)
        => Task.FromResult(false);

    /// <summary>
    /// Rejects a login handoff when the session was replaced while credentials were being prepared.
    /// </summary>
    protected void EnsureCurrentSession(DaemonSession session)
    {
        lock (session.PrefillLock)
        {
            var live = _sessions.TryGetValue(session.Id, out var current) && ReferenceEquals(current, session);
            if (live && session.LoggingOut)
                throw LogoutInProgressRefusal();
            if (!live || session.AdmissionClosed)
            {
                throw new ConflictException($"Persistent session {session.Id} was replaced.")
                {
                    StageKey = "errors.prefill.sessionReplaced",
                    Context = new() { ["sessionId"] = session.Id }
                };
            }
        }
    }

    /// <summary>
    /// The refusal for work that arrives while this platform's persistent session is logging out.
    /// </summary>
    private ConflictException LogoutInProgressRefusal() => new($"The persistent {Platform} container is busy.")
    {
        StageKey = "errors.prefill.persistentContainerBusy",
        Context = new() { ["service"] = Platform }
    };

    /// <summary>
    /// Raises the tracked operation behind a login's notification card, so the card carries a real id
    /// and its X ends up in <see cref="CancelLoginAsync"/> rather than in a second cancel of its own.
    /// Lives here, above <see cref="StartLoginCoreAsync"/>, because the headless self-auth path enters
    /// the core directly: it runs with nobody present, so it must raise no card. The suppression flag is
    /// checked as well, since it is what marks a headless attempt while it owns this session's login.
    /// A resumed login (the modal closed and reopened, so the core answers with the cached challenge)
    /// keeps the card it already has instead of raising a second one for the same attempt.
    /// </summary>
    private void RegisterLoginOperation(DaemonSession session, Guid ownerSessionId, SessionAudience? audience = null)
    {
        if (_operationTracker is null ||
            session.LoginOperationId is not null ||
            session.SuppressLoginChallengePublication)
        {
            return;
        }

        // The tracker takes ownership of this source and is its single disposer, so nothing here keeps
        // a second handle on it: a cancel arrives through the token callback below, not through the
        // session. Deliberately NOT the session's own CancellationTokenSource - that one is canceled
        // and disposed by teardown, and a source is one-shot, so a session that survives a canceled
        // login could never start a second one.
        var loginCancellation = new CancellationTokenSource();
        // Set before the operation id: a push between the two would otherwise compare with an earlier sign-in's count.
        lock (session.PrefillLock)
        {
            session.SignInCountAtLoginStart = session.SignInCount;
        }
        session.LoginOperationId = _operationTracker.RegisterOperation(
            OperationType.PrefillLogin,
            $"{ServiceName} Prefill Sign-In",
            loginCancellation,
            metadata: Platform,
            notice: new RunNotice(NotificationMode.All, RunTrigger.Manual) { Audience = audience },
            ownerSessionId: ownerSessionId);
        session.LoginExpiresAtUtc = DateTime.UtcNow.AddSeconds(GetAbandonedLoginTimeoutSeconds());
        // A new sign-in starts with no stop reason and no failure, so one an ended sign-in left never colors this one.
        session.LoginStopReason = null;
        session.LastLoginFailureMessage = null;
        session.LastLoginFailure = null;

        // Canceling the operation only cancels a token; ending the login is real work, and it has one
        // tested implementation whose clear-before-round-trip ordering must not be bypassed by a second
        // cancel route. Detached, so the tracker's synchronous cancel is not held behind the daemon
        // round-trip that CancelLoginAsync awaits.
        loginCancellation.Token.Register(() =>
            FireAndForgetAsync(() => CancelLoginAsync(session.Id), nameof(CancelLoginAsync)));
    }

    /// <summary>
    /// Ends the tracked operation raised for this session's login, if there is one, and clears the
    /// session's handle on it. The terminal mirrors the auth state the attempt landed on: authenticated
    /// is a success, a fail-fast carries the daemon's own failure text, a sign-in the daemon never answered
    /// or whose connection was lost, and one the app ended (the sweep
    /// giving up on it, an expired or shutting-down session), are failures that name why, and every other
    /// ending (the user canceling, a logout) ends as a canceled run, which shows a gray card that leaves
    /// on its own unless Keep Notifications Visible holds it; the login modal shows the refusal itself.
    /// Idempotent: the handle is cleared before the tracker is called, so two terminal paths racing on
    /// one session cannot both hand the tracker the same id. It also keeps that ending on the session by attempt number.
    /// </summary>
    private void CompleteLoginOperation(DaemonSession session)
    {
        EndLoginOperation(session, signedIn: true);
    }

    private void EndLoginOperation(DaemonSession session, bool signedIn)
    {
        if (_operationTracker is null || session.LoginOperationId is not { } operationId)
        {
            return;
        }

        session.LoginOperationId = null;
        session.LoginExpiresAtUtc = null;

        bool authenticated = signedIn && session.AuthState == DaemonAuthState.Authenticated;
        var stoppedByApp = !authenticated && session.LoginStopReason is not null;
        // Kept by attempt for a browser that missed this ending: a guest reads it on its next subscribe, and a
        // persistent login reads it from the session's pushed update or its one read after a reconnect.
        var (endingStatus, endingKey) = authenticated ? (OperationStatus.Completed, "prefill.persistent.status.loggedIn")
            : stoppedByApp ? (OperationStatus.Failed, session.LoginStopReason!)
            : session.LastLoginFailureKey is { } failureKey ? (OperationStatus.Failed, failureKey)
            : session.LastLoginFailureMessage is not null ? (OperationStatus.Failed, "prefill.auth.signInRefused")
            : (OperationStatus.Canceled, "errors.integration.signInCanceled");
        // A run refused before it took an attempt number of its own never replaces the ending of the attempt before it.
        if (session.LastLoginEnding?.LoginAttempt != session.LoginAttempt)
        {
            session.LastLoginEnding = new PrefillLoginEnding(
                session.LoginAttempt,
                endingStatus,
                endingKey,
                authenticated || stoppedByApp ? null : session.LastLoginFailure?.Context);
        }
        if (stoppedByApp)
        {
            _operationTracker.SetWarning(operationId, new RunWarning(session.LoginStopReason!, new Dictionary<string, object?>()));
        }
        session.LoginStopReason = null;
        bool failedByFailure = !authenticated && !stoppedByApp && session.LastLoginFailureMessage is not null;
        // A refused sign-in ends on the same key its kept ending names, never on the failure text the daemon sent.
        _operationTracker.CompleteOperation(
            operationId,
            success: authenticated,
            error: failedByFailure ? endingKey : null,
            canceled: !authenticated && !stoppedByApp && session.LastLoginFailureMessage is null,
            onCompleting: failedByFailure
                ? operation => operation.FailureReason = session.LastLoginFailure ?? RunWarning.FromKey(endingKey)
                : null);

        // A guest's browser has no notification bar and cannot reach the close route, so a kept ending
        // would stay until restart with nobody able to see or close it. A persistent container's failed
        // sign-in already shows as the red line on its container card, so a kept run card would repeat it.
        if (session.IsTemporary || (session.IsPersistent && !authenticated && session.LastLoginFailureMessage is not null))
            _operationTracker.CloseRun(operationId);
    }

    private async Task<CredentialChallenge?> StartLoginEntryAsync(
        string sessionId,
        TimeSpan? timeout,
        Guid? accountId,
        Action onCommandDispatched,
        bool reuseIntegration,
        Guid ownerSessionId,
        CancellationToken cancellationToken,
        IntegrationLease? lease = null,
        Guid? loginId = null)
    {
        if (reuseIntegration)
        {
            if (lease is null) IntegrationLease.Refuse("attempt-required");
            lease!.Validate();
        }
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        }

        // Refused before its request is recorded, so a later cancel of it finds nothing it could stop.
        if (session.Runs.Values.Any(run => run.IsActive))
            throw new ConflictException("Wait for active prefill runs to finish before signing in.")
            { StageKey = "errors.prefill.prefillRunning" };

        if (loginId is { } id)
        {
            lock (session.PrefillLock)
            {
                if (session.LoginRequests.TryGetValue(id, out var request))
                {
                    if (request.Canceled || request.Attempt is not null)
                        throw new ConflictException("This login request is no longer active.")
                        { StageKey = "errors.prefill.loginInProgress" };
                }
                else
                {
                    session.LoginRequests.Add(id, new DaemonSession.LoginRequest());
                }
            }
        }

        // A person's sign-in takes over from the automatic retry: stop it, and wait until an attempt it has
        // in flight has ended its daemon-side login and freed the lock.
        Task? signInAgain;
        Task? startupSignIn;
        CancellationTokenSource? takeOver;
        lock (session.PrefillLock)
        {
            signInAgain = session.SignInAgainAfterDrop;
            startupSignIn = session.StartupSignIn;
            takeOver = session.SignInAgainCancel;
        }
        // Both waits sit before the try that ends a request whose sign-in never began. An abort here has to
        // end the request too, or a later cancel still reads it as a Log in on its way to a sign-in.
        var loginWaitsFinished = false;
        // On Xbox the saved-login sign-in is left to finish, which can take minutes, so the dialog says what it waits for.
        var waitsOnSavedSignIn = Platform == PrefillPlatform.Xbox
            && (startupSignIn is { IsCompleted: false } || signInAgain is { IsCompleted: false });
        if (waitsOnSavedSignIn)
        {
            lock (session.PrefillLock)
            {
                session.LoginWaitKey = "prefill.persistent.finishingSavedSignIn";
                session.LoginWaitCount++;
            }
            await NotifyHubAsync(session, EventSessionUpdated, DaemonSessionDto.FromSession(session));
        }
        try
        {
            // A startup or scheduled try holds the retry's token while it runs (the two are published under one lock).
            if (startupSignIn is { IsCompleted: false })
            {
                takeOver!.Cancel();
                // session.StartupSignIn is an already-running Task that takes no cancellation token.
                await startupSignIn.WaitAsync(cancellationToken);
            }
            if (signInAgain is not null)
            {
                try
                {
                    if (!signInAgain.IsCompleted)
                    {
                        takeOver!.Cancel();
                        // session.SignInAgainAfterDrop is an already-running Task that takes no cancellation token.
                        await signInAgain.WaitAsync(cancellationToken);
                    }
                }
                finally
                {
                    // However this request ends, a finished retry (it stopped on a challenge, or the wait ended) must
                    // not stay in its place: it would block every later retry, while an empty place lets the daemon's
                    // next drop code start a new one. A retry still ending its login keeps its place, so a second
                    // Log in waits for it. Some of the retry's own exits leave the place set; an applied sign-in, or a
                    // later Log in that finds it finished, empties it.
                    lock (session.PrefillLock)
                    {
                        if (signInAgain.IsCompleted && ReferenceEquals(session.SignInAgainAfterDrop, signInAgain))
                        {
                            session.SignInAgainAfterDrop = null;
                        }
                    }
                }
            }

            Task? runningCancel;
            lock (session.PrefillLock)
            {
                runningCancel = session.LoginCancelTask;
            }
            if (runningCancel is { IsCompleted: false })
            {
                // session.LoginCancelTask (TaskCompletionSource.Task) takes no cancellation token.
                // A cancel that failed still ended its attempt at cancellation; the next start goes on.
                await Task.WhenAny(runningCancel).WaitAsync(cancellationToken);
            }

            // Serializes login attempts on this session: overlapping calls would race the
            // daemon's single challenge/status stream and clobber each other's failure text/auth state.
            // A short bounded wait absorbs the common case where another attempt holds the lock only
            // briefly. An attempt still blocked after that is rejected rather than held, so the caller
            // gets a bounded, unambiguous error instead of silently waiting behind one it doesn't know
            // about.
            if (!await session.LoginLock.WaitAsync(_loginLockWaitTimeout, cancellationToken))
            {
                // A refused Log in ends its request, as the finally below does for every later exit.
                lock (session.PrefillLock)
                {
                    if (loginId is { } refusedId) session.LoginRequests[refusedId].Canceled = true;
                }
                throw new ConflictException($"A login attempt is already in progress for session {sessionId}.")
                {
                    StageKey = "errors.prefill.loginInProgress",
                    Context = new() { ["sessionId"] = sessionId }
                };
            }

            loginWaitsFinished = true;
        }
        finally
        {
            if (!loginWaitsFinished && loginId is { } abortedId)
            {
                lock (session.PrefillLock)
                {
                    if (session.LoginRequests.TryGetValue(abortedId, out var aborted) && aborted.Attempt is null)
                        aborted.Canceled = true;
                }
            }
            if (waitsOnSavedSignIn)
            {
                async Task ClearLoginWaitKeyAsync()
                {
                    // Another Log in can still wait on a sign-in that started after this one's, so the line goes with
                    // the last waiting request's sign-in.
                    bool cleared;
                    lock (session.PrefillLock)
                    {
                        cleared = --session.LoginWaitCount == 0;
                        if (cleared)
                        {
                            session.LoginWaitKey = null;
                        }
                    }
                    // A session that ended while this waited already told its pages so.
                    if (cleared && IsSessionLive(session))
                    {
                        await NotifyHubAsync(session, EventSessionUpdated, DaemonSessionDto.FromSession(session));
                    }
                }
                // The line belongs to the saved sign-in, not to this request: one that leaves while that sign-in still
                // runs (its page closed) leaves the line for the next Log in behind it, and the sign-in's end clears it.
                // The request itself does not wait, so it frees the container's change slot at once.
                var savedSignIn = Task.WhenAll(startupSignIn ?? Task.CompletedTask, signInAgain ?? Task.CompletedTask);
                if (savedSignIn.IsCompleted)
                {
                    await ClearLoginWaitKeyAsync();
                }
                else
                {
                    FireAndForgetAsync(async () =>
                    {
                        // Never throws: a faulted sign-in must still release this request's hold on the line.
                        await Task.WhenAny(savedSignIn);
                        await ClearLoginWaitKeyAsync();
                    }, nameof(StartLoginEntryAsync));
                }
            }
        }

        var abandonedLoginCleanup = new AbandonedLoginCleanupHolder();
        var loginRegistered = false;
        bool refused = false;
        try
        {
            EnsureCurrentSession(session);
            ThrowIfSessionErrored(session);
            lock (session.PrefillLock)
            {
                if (session.LoginCanceling)
                {
                    throw new ConflictException("Wait for login cancellation to finish.")
                    {
                        StageKey = "errors.prefill.loginInProgress"
                    };
                }
                ThrowIfLoginRevoked(session, loginId);
            }
            // A run ended here after its cancel went unanswered can still run on the daemon, which refuses a login
            // while it does, and the login command's reply is not read; asked first, the refusal is not a lost sign-in.
            if ((await session.Client.GetStatusAsync(cancellationToken))?.ActiveOperations is { Count: > 0 })
                throw new ConflictException("Wait for active prefill runs to finish before signing in.")
                { StageKey = "errors.prefill.prefillRunning" };
            // A sign-in whose prompt was answered but which never ended (its browser's cancel was lost) still runs on the
            // daemon, and the daemon names no attempt when it refuses one. Its owner's new start ends it here, before this
            // start takes a new attempt number, so a late refusal ends that sign-in and never the one starting now. Its ending
            // is announced under its own attempt number, which the dialog that started this sign-in does not take as its own.
            bool unfinished;
            long unfinishedAttempt;
            Guid? unfinishedRun;
            bool unfinishedTimeOver;
            lock (session.PrefillLock)
            {
                // A prompt whose own time has passed is not resumed, so the sign-in it belongs to is unfinished too.
                ClearExpiredLoginChallenge(session);
                unfinishedTimeOver = session.LoginExpiresAtUtc is { } deadline
                    && deadline <= CacheStatusClock.GetUtcNow().UtcDateTime;
                unfinished = session.LoginOperationId is not null
                    && session.PendingLoginChallenge is null
                    && session.AuthState is not (DaemonAuthState.Authenticated or DaemonAuthState.NotAuthenticated);
                unfinishedAttempt = session.LoginAttempt;
                unfinishedRun = session.LoginOperationId;
            }
            if (unfinished)
            {
                // Another person's sign-in on a shared container is theirs to finish or cancel until its time is over; the
                // minute check would end it then anyway. A run the tracker no longer holds was ended on its card, so no
                // holder is left whose sign-in this start would take.
                if (!unfinishedTimeOver
                    && _operationTracker?.GetOperation(unfinishedRun!.Value) is { } existingRun
                    && existingRun.OwnerSessionId != ownerSessionId)
                {
                    throw new ConflictException($"A login attempt is already in progress for session {sessionId}.")
                    {
                        StageKey = "errors.prefill.loginInProgress",
                        Context = new() { ["sessionId"] = sessionId }
                    };
                }
                bool markedBeforeCancel;
                lock (session.PrefillLock)
                {
                    markedBeforeCancel = session.LoginCanceledByPerson;
                }
                try
                {
                    await CancelLoginAsync(sessionId, loginAttempt: unfinishedAttempt, cancellationToken: cancellationToken);
                }
                catch when (!markedBeforeCancel)
                {
                    // This Log in made the cancel, not a press of Cancel. One the daemon did not answer leaves the earlier
                    // sign-in running, and a mark left behind would keep it signed out once it finishes. A person who
                    // canceled this Log in meanwhile did press Cancel, so their mark stays.
                    var cleared = false;
                    lock (session.PrefillLock)
                    {
                        if (loginId is not { } ownId || !session.LoginRequests[ownId].Canceled)
                        {
                            session.LoginCanceledByPerson = false;
                            session.LoggedInWhilePersonCanceled = false;
                            cleared = true;
                        }
                    }
                    if (cleared) await SaveLoginStateAsync(session, CancellationToken.None);
                    throw;
                }
                // The session can be replaced, ended or errored while that cancel ran.
                EnsureCurrentSession(session);
                ThrowIfSessionErrored(session);
            }
            // A person's cancel can keep a logged-in daemon shown as signed out; the witness records it. This Log in
            // signs in the account the person chooses now, so the account the daemon still holds is logged out while
            // the mark still keeps its logged-in reports from signing the container in.
            bool keptLoggedIn;
            lock (session.PrefillLock)
            {
                keptLoggedIn = session.LoginCanceledByPerson && session.LoggedInWhilePersonCanceled;
            }
            // A logout that did not land leaves that account on the daemon, so the mark and the witness stay and this
            // Log in is refused instead of letting the held account sign the container in.
            if (keptLoggedIn
                && !await TryBestEffortLogoutAsync(session, "Log in while a person's cancel kept the daemon signed out"))
            {
                throw new ConflictException($"The account held on session {sessionId} could not be logged out.")
                {
                    StageKey = "errors.prefill.heldAccountNotLoggedOut",
                    Context = new() { ["sessionId"] = sessionId }
                };
            }
            // A sign-in whose cleanup cancel the daemon did not acknowledge may still be running there, and the daemon
            // would refuse this one or answer it with that sign-in's prompt. It is ended first, before any operation is
            // registered; the saved login cancels its own way.
            if (!reuseIntegration && (session.LoginCancelUnconfirmed || session.LoginLeftRunning))
            {
                if (!await session.Client.CancelLoginWithOutcomeAsync(cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // After a drop no cancel was sent, so this is the first one the daemon left unanswered: it is
                    // retried next time, as the saved login retries its first.
                    if (!session.LoginCancelUnconfirmed)
                    {
                        session.LoginCancelUnconfirmed = true;
                        throw new ConflictException("A login attempt is already in progress for this session.")
                        {
                            StageKey = "errors.prefill.loginInProgress"
                        };
                    }
                    _logger.LogError(
                        "Daemon for {ServiceName} session {SessionId} again left an earlier sign-in's cancel unanswered; marking the session for replacement",
                        ServiceName, session.Id);
                    await MarkLoginCancelUnconfirmedAsync(session, "errors.prefill.earlierSignInNotCanceled");
                    throw CancelUnconfirmedRefusal(session);
                }
                session.LoginCancelUnconfirmed = false;
                session.LoginLeftRunning = false;
            }
            // Read before the marks below are cleared and stored: a failed read ends this Log in and leaves them.
            SessionAudience loginAudience = await _sessionService.GetAudienceAsync(ownerSessionId);
            // This sign-in is the person's new attempt: an earlier cancel no longer speaks for it.
            bool marksCleared;
            lock (session.PrefillLock)
            {
                // A cancel of this Log in that landed while the unfinished sign-in above ended set the mark; it stays.
                ThrowIfLoginRevoked(session, loginId);
                marksCleared = session.LoginCanceledByPerson || session.LoggedInWhilePersonCanceled
                    || session.SignedOut || _loginStateRowsOutOfDate.ContainsKey(session.Id);
                session.LoginCanceledByPerson = false;
                session.LoggedInWhilePersonCanceled = false;
                session.SignedOut = false;
            }
            if (marksCleared)
            {
                await SaveLoginStateAsync(session, CancellationToken.None);
            }
            // A signed-in daemon answers a login command without a prompt, so this Log in would hold the login lock for
            // the command's whole wait. The status is read again, because a cancel sent above can be newer than the read
            // at the top. A saved login has its own refusal for a signed-in daemon.
            bool statusReadSignedOut = false;
            if (!reuseIntegration && session.AuthState == DaemonAuthState.Authenticated)
            {
                DaemonStatus? held = await session.Client.GetStatusAsync(cancellationToken);
                if (held?.Status == "logged-in")
                {
                    return null;
                }
                statusReadSignedOut = held is not null;
            }
            session.PreserveLoginExpiry = false;
            var settledBeforeLogin = session.LoginSettled;
            int signOutCountBeforeLogin = session.SignOutCount;
            long attemptBeforeLogin = session.LoginAttempt;
            session.LoginSettled = false;
            RegisterLoginOperation(session, ownerSessionId, audience: loginAudience);
            loginRegistered = true;

            CredentialChallenge? challenge;
            var authStateBeforeLogin = session.AuthState;
            // A saved Log in that ends before its sign-in begins leaves a session that was held as signed in signed out,
            // when its container read signed out or reported that account refused meanwhile. True when that state still
            // has to be announced, which ends the card, so the reason is recorded first. The caller holds the lock.
            bool SavedLoginEndsSignedOut()
            {
                if (!reuseIntegration
                    || session.LoginAttempt != attemptBeforeLogin
                    || authStateBeforeLogin != DaemonAuthState.Authenticated)
                {
                    return false;
                }
                if (session.AuthState == DaemonAuthState.Authenticated && session.SignOutCount != signOutCountBeforeLogin)
                {
                    session.AuthState = DaemonAuthState.NotAuthenticated;
                }
                return session.AuthState == DaemonAuthState.NotAuthenticated;
            }
            try
            {
                if (reuseIntegration)
                {
                    challenge = await ReuseIntegrationLoginCoreAsync(
                        session,
                        accountId,
                        onCommandDispatched,
                        lease!,
                        loginId,
                        cancellationToken);
                }
                else
                {
                    // Public interactive behavior remains unchanged: callers receive the challenge
                    // (or null for authenticated / failed-fast / no-response).
                    LoginAttemptResult result;
                    try
                    {
                        result = await StartLoginCoreAsync(
                            session,
                            sessionId,
                            timeout,
                            abandonedLoginCleanup,
                            onCommandDispatched,
                            loginId,
                            statusReadSignedOut,
                            signOutCountBeforeLogin,
                            cancellationToken);
                    }
                    catch (OperationCanceledException ex) when (ex.InnerException is TimeoutException && !cancellationToken.IsCancellationRequested)
                    {
                        await EndUnansweredLoginAsync(session, authStateBeforeLogin, settledBeforeLogin, LoginTimedOut());
                        throw;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        await EndUnansweredLoginAsync(session, authStateBeforeLogin, settledBeforeLogin, new DaemonCommandException());
                        throw;
                    }
                    if (result.Outcome == LoginAttemptOutcome.NoResponse)
                    {
                        await EndUnansweredLoginAsync(session, authStateBeforeLogin, settledBeforeLogin, LoginTimedOut());
                    }
                    challenge = result.Challenge;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && session.LoginCancelTask is null)
            {
                refused = true;
                // The caller's request went away and no cancel of this sign-in is running to end it, so it ends like one
                // the daemon never answered.
                bool signedOut;
                lock (session.PrefillLock)
                {
                    signedOut = SavedLoginEndsSignedOut();
                }
                await EndUnansweredLoginAsync(session, authStateBeforeLogin, settledBeforeLogin);
                if (signedOut)
                {
                    await NotifyAuthStateChangeAsync(session);
                }
                throw;
            }
            catch (Exception ex)
            {
                refused = true;
                bool signedOut;
                // Refused or canceled with no sign-in left open, so the session is as settled as it was. A session
                // marked for replacement, or one the daemon moved to a prompt meanwhile, stays unsettled.
                lock (session.PrefillLock)
                {
                    signedOut = SavedLoginEndsSignedOut();
                    if (settledBeforeLogin && session is
                        {
                            Status: DaemonSessionStatus.Active,
                            AuthState: DaemonAuthState.NotAuthenticated or DaemonAuthState.Authenticated
                        })
                    {
                        session.LoginSettled = true;
                    }
                    // A saved login refused before its attempt began has named no reason yet, and a run with no reason
                    // ends as canceled. A cancel owns its own ending; one that carries a TimeoutException is the
                    // daemon's missing answer.
                    if (session is
                        {
                            LoginOperationId: not null,
                            AuthState: DaemonAuthState.NotAuthenticated or DaemonAuthState.Authenticated,
                            LastLoginFailureMessage: null,
                            LoginCanceling: false
                        }
                        && (session.AuthState != DaemonAuthState.Authenticated || session.SignInCount == session.SignInCountAtLoginStart)
                        && ex is not OperationCanceledException { InnerException: not TimeoutException })
                    {
                        ApiException failure = ex is OperationCanceledException
                            ? LoginTimedOut()
                            : ex as ApiException ?? new DaemonCommandException();
                        session.LastLoginFailure = ScheduledServiceBase.RefusalReason(failure);
                        session.LastLoginFailureMessage = failure.Message;
                    }
                }
                if (signedOut)
                {
                    await NotifyAuthStateChangeAsync(session);
                }
                throw;
            }

            // The challenge is the one object both interactive entry paths already hand the browser,
            // so it carries the login operation id out. Integration reuse never returns a challenge.
            if (challenge is not null)
            {
                challenge.OperationId = session.LoginOperationId?.ToString();
                challenge.LoginAttempt = session.LoginAttempt;
            }

            return challenge;
        }
        // Outside the sign-in's own endings above, which read the lost connection first.
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            throw DaemonConnectionLost(ex, sessionId);
        }
        finally
        {
            lock (session.PrefillLock)
            {
                session.LoginDispatch?.TrySetResult(false);
                // A Log in that ends before its sign-in began (refused, failed, or with nothing to sign in) leaves
                // nothing running, so a later cancel of it is not a person's cancel of a sign-in.
                if (loginId is { } endedId && session.LoginRequests[endedId] is { Attempt: null } ended) ended.Canceled = true;
            }
            // Only a signed-in or signed-out session has finished its sign-in. LoggingIn and the prompt
            // states (a username, password, code or link the person still has to answer) are mid-flow, and
            // the auth-state funnel closes the card when they finish.
            bool endLogin;
            bool signedIn;
            lock (session.PrefillLock)
            {
                endLogin = loginRegistered && session.AuthState is (DaemonAuthState.Authenticated or DaemonAuthState.NotAuthenticated);
                // A sign-in counted since this Log in started did succeed, also when its caller failed.
                signedIn = !refused || session.SignInCount != session.SignInCountAtLoginStart;
            }
            if (endLogin)
            {
                EndLoginOperation(session, signedIn);
            }

            ReleaseLoginLockAfterCleanup(session, abandonedLoginCleanup);
        }
    }

    private async Task<CredentialChallenge?> ReuseIntegrationLoginCoreAsync(
        DaemonSession session,
        Guid? accountId,
        Action onCommandDispatched,
        IntegrationLease lease,
        Guid? loginId,
        CancellationToken cancellationToken)
    {
        lease.Validate();
        var availability = GetIntegrationLoginAvailability(accountId, lease.Caller);
        if (!availability.Available) IntegrationLease.Refuse(availability.Reason);
        var integrationDisplayName = availability.Account;
        lock (session.PrefillLock)
        {
            ThrowIfLoginRevoked(session, loginId);
            session.LastLoginFailureMessage = null;
            session.LastLoginFailure = null;
            session.LastConsumedLoginChallengeId = null;
            session.LastConsumedPhoneApproval = false;
            ClearPendingLoginChallenge(session);
        }

        var signOutCount = session.SignOutCount;
        var currentStatus = await session.Client.GetStatusAsync(cancellationToken);
        lock (session.PrefillLock)
        {
            ThrowIfLoginRevoked(session, loginId);
        }
        if (currentStatus?.Status == "logged-in")
        {
            await ApplyStatusAsync(session, currentStatus, signOutCount);
            throw new ConflictException("Log out the current account before using a saved login.")
            {
                StageKey = "errors.prefill.logoutBeforeSavedLogin"
            };
        }

        lock (session.PrefillLock)
        {
            // A session held as signed in is accepted only when the status just read says its container is not.
            if (session.AuthState == DaemonAuthState.Authenticated && currentStatus is null)
            {
                throw new ConflictException("The daemon disconnected during the saved sign-in.")
                {
                    StageKey = "prefill.persistent.loginDisconnected"
                };
            }
            if (session.AuthState is not (DaemonAuthState.NotAuthenticated or DaemonAuthState.Authenticated)
                || session.PendingLoginChallenge is not null
                || string.Equals(currentStatus?.Status, "logging-in", StringComparison.OrdinalIgnoreCase)
                || string.Equals(currentStatus?.Status, "authenticating", StringComparison.OrdinalIgnoreCase)
                || string.Equals(currentStatus?.Status, "login-in-progress", StringComparison.OrdinalIgnoreCase))
            {
                throw new ConflictException("A login attempt is already in progress for this session.")
                {
                    StageKey = "errors.prefill.loginInProgress"
                };
            }
            // Signed out before the cancel below: the daemon announces "awaiting-login" for that cancel, and on a session
            // still held as signed in that announcement would end this sign-in's card. The state is announced with the
            // sign-in's start, or by the caller when this ends before it.
            if (session.AuthState == DaemonAuthState.Authenticated)
            {
                session.AuthState = DaemonAuthState.NotAuthenticated;
                session.SignOutCount++;
            }
        }

        var challengePublicationWasSuppressed = session.SuppressLoginChallengePublication;
        session.SuppressLoginChallengePublication = true;
        try
        {
            lease.Validate();
            lock (session.PrefillLock)
            {
                if (session.LoginCanceling)
                {
                    throw new ConflictException("Wait for login cancellation to finish.")
                    {
                        StageKey = "errors.prefill.loginInProgress"
                    };
                }
                ThrowIfLoginRevoked(session, loginId);
            }
            if (!await session.Client.CancelLoginWithOutcomeAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Canceled meanwhile, so it ends as canceled; the next Log in meets the unanswered cancel again.
                lock (session.PrefillLock)
                {
                    ThrowIfLoginRevoked(session, loginId);
                }
                // A second cancel in a row the daemon leaves unanswered means the earlier sign-in still holds it, so
                // the session is marked for replacement, as a typed Log in does; the first one is retried next time.
                if (session.LoginCancelUnconfirmed)
                {
                    _logger.LogError(
                        "Daemon for {ServiceName} session {SessionId} again left a cancel unanswered before a saved login; marking the session for replacement",
                        ServiceName, session.Id);
                    session.LastLoginFailure = RunWarning.FromKey("errors.prefill.loginCancelUnconfirmed");
                    session.LastLoginFailureMessage = "errors.prefill.earlierSignInNotCanceled";
                    await MarkLoginCancelUnconfirmedAsync(session, session.LastLoginFailureMessage);
                    throw CancelUnconfirmedRefusal(session);
                }
                session.LoginCancelUnconfirmed = true;
                throw new ConflictException("A login attempt is already in progress for this session.")
                {
                    StageKey = "errors.prefill.loginInProgress"
                };
            }
            session.LoginCancelUnconfirmed = false;
            session.LoginLeftRunning = false;
            EnsureCurrentSession(session);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
        finally
        {
            session.SuppressLoginChallengePublication = challengePublicationWasSuppressed;
        }

        challengePublicationWasSuppressed = session.SuppressLoginChallengePublication;
        session.SuppressLoginChallengePublication = true;
        try
        {
            lock (session.PrefillLock)
            {
                if (session.LoginCanceling)
                {
                    throw new ConflictException("Wait for login cancellation to finish.")
                    {
                        StageKey = "errors.prefill.loginInProgress"
                    };
                }
                BindLoginRequest(session, loginId, session.LoginAttempt + 1);
                session.LoginAttempt++;
                session.LoginCancelTask = null;
                session.LoginDispatch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            session.AuthState = DaemonAuthState.LoggingIn;
            await NotifyAuthStateChangeAsync(session);
        }
        catch
        {
            session.SuppressLoginChallengePublication = challengePublicationWasSuppressed;
            lease.Dispose();
            throw;
        }

        var completion = new TaskCompletionSource<DaemonStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatched = false;
        var authenticated = false;
        Task OnLoginStatus(DaemonStatus status)
        {
            // The Steam daemon sends the reason beside auth-lost too, which alone does not end this wait.
            if (status.Status == "logged-in" || status.ReasonCode == "login-file-unreadable"
                || TryGetLoginFailureMessage(status, out _))
            {
                completion.TrySetResult(status);
            }
            return Task.CompletedTask;
        }
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var socketDropped = false;
        using var boundStop = new CancellationTokenSource(Timeout.InfiniteTimeSpan, CacheStatusClock);
        Task OnLoginDisconnected()
        {
            dropped.TrySetResult();
            return Task.CompletedTask;
        }
        session.Client.OnStatusUpdate += OnLoginStatus;
        session.Client.OnDisconnected += OnLoginDisconnected;

        try
        {
            EnsureCurrentSession(session);
            bool accepted;
            try
            {
                lease.Validate();
                lock (session.PrefillLock)
                {
                    ThrowIfLoginRevoked(session, loginId);
                }
                accepted = await ReuseIntegrationLoginAsync(
                    session,
                    accountId,
                    () =>
                    {
                        dispatched = true;
                        lock (session.PrefillLock)
                        {
                            session.LoginDispatch?.TrySetResult(true);
                        }
                        onCommandDispatched();
                    },
                    cancellationToken,
                    lease);
            }
            finally
            {
                lease.Dispose();
            }
            // The Steam daemon answers every failed login the same way; only its status names a lost connection or why the
            // sign-in failed. A status that cannot be read leaves the refused sign-in.
            DaemonStatus? rejectedStatus = null;
            if (!accepted && Platform == PrefillPlatform.Steam)
            {
                try
                {
                    rejectedStatus = await session.Client.GetStatusAsync(cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not read why the daemon rejected the saved login for session {SessionId}", session.Id);
                }
            }
            lock (session.PrefillLock)
            {
                ThrowIfLoginRevoked(session, loginId);
                if (rejectedStatus is not null)
                {
                    RecordSignInFailure(session, rejectedStatus);
                    if (rejectedStatus.ErrorCode == "auth-lost" && session.LastLoginFailureKey is null)
                    {
                        session.LastLoginFailure = RunWarning.FromKey("errors.steam.connectionFailed");
                    }
                }
            }
            if (!accepted)
            {
                await FailLoginFastAsync(session, session.Id, "Integration login was rejected by the daemon.");
                return null;
            }

            EnsureCurrentSession(session);
            signOutCount = session.SignOutCount;
            var finalStatus = await session.Client.GetStatusAsync(cancellationToken);
            // Epic and Xbox acknowledge admission before their background authentication finishes.
            if (finalStatus?.Status != "logged-in")
            {
                // One 2-minute limit for the whole wait, reads after a drop included.
                boundStop.CancelAfter(TimeSpan.FromMinutes(2));
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, boundStop.Token);
                // Task.WhenAny over TaskCompletionSource.Task values takes no cancellation token.
                await Task.WhenAny(completion.Task, dropped.Task).WaitAsync(wait.Token);
                if (!completion.Task.IsCompleted)
                {
                    // The socket dropped while the daemon may still be signing in. Read its status as the saved sign-in
                    // does after a drop: again every 5 s while a read fails, then wait for the pushed end while the
                    // daemon may still sign in (an older container sends no IsLoggingIn, so null counts as maybe).
                    socketDropped = true;
                    DaemonStatus? afterDrop;
                    while ((afterDrop = await session.Client.GetStatusAsync(wait.Token)) is null && !completion.Task.IsCompleted)
                    {
                        await Task.WhenAny(completion.Task, Task.Delay(TimeSpan.FromSeconds(5), CacheStatusClock, wait.Token));
                        // The bound or the session's end stops the reads here, as the waits above do.
                        wait.Token.ThrowIfCancellationRequested();
                    }
                    if (!completion.Task.IsCompleted && afterDrop is { Status: not "logged-in", IsLoggingIn: not false })
                    {
                        // TaskCompletionSource.Task (completion.Task) takes no cancellation token.
                        await completion.Task.WaitAsync(wait.Token);
                    }
                    finalStatus = completion.Task.IsCompleted ? completion.Task.Result : afterDrop;
                }
                else
                {
                    finalStatus = completion.Task.Result;
                }
            }
            lock (session.PrefillLock)
            {
                ThrowIfLoginRevoked(session, loginId);
            }
            EnsureCurrentSession(session);
            if (finalStatus?.Status == "logged-in")
            {
                authenticated = true;
                if (Platform == PrefillPlatform.Xbox
                    && string.IsNullOrWhiteSpace(finalStatus.AccountDisplayName)
                    && string.IsNullOrWhiteSpace(finalStatus.DisplayName)
                    && !string.IsNullOrWhiteSpace(integrationDisplayName))
                {
                    finalStatus.AccountDisplayName = integrationDisplayName;
                }
                await ApplyStatusAsync(session, finalStatus, signOutCount);
                return null;
            }

            if (finalStatus is not null)
            {
                lock (session.PrefillLock)
                {
                    RecordSignInFailure(session, finalStatus);
                }
            }
            await FailLoginFastAsync(
                session,
                session.Id,
                finalStatus is not null && TryGetLoginFailureMessage(finalStatus, out var message)
                    ? message
                    : "Integration login completed without authenticating the daemon.");
            return null;
        }
        // Above the caller's cancel: the bound ends the wait by canceling it, and a daemon reply limit ends it with a
        // cancel that carries a TimeoutException; both are a timeout, not a cancel.
        catch (Exception ex) when (ex is TimeoutException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested
                && (boundStop.IsCancellationRequested || ex.InnerException is TimeoutException)))
        {
            // A logged-in push that landed as the bound ended the wait still signed the daemon in.
            if (completion.Task.IsCompleted && completion.Task.Result.Status == "logged-in")
            {
                lock (session.PrefillLock)
                {
                    ThrowIfLoginRevoked(session, loginId);
                }
                EnsureCurrentSession(session);
                authenticated = true;
                var pushed = completion.Task.Result;
                if (Platform == PrefillPlatform.Xbox
                    && string.IsNullOrWhiteSpace(pushed.AccountDisplayName)
                    && string.IsNullOrWhiteSpace(pushed.DisplayName)
                    && !string.IsNullOrWhiteSpace(integrationDisplayName))
                {
                    pushed.AccountDisplayName = integrationDisplayName;
                }
                await ApplyStatusAsync(session, pushed, signOutCount);
                return null;
            }
            // This sign-in cleared the key when it started, so a key set now came from an older daemon's drop, which
            // already ended the sign-in and kept that key as its ending; the answer names the same key.
            if (socketDropped)
            {
                // The drop ended it, as a saved sign-in whose daemon drops reports.
                if (session.LastLoginFailureKey is null)
                {
                    session.LastLoginFailure = RunWarning.FromKey("prefill.persistent.loginDisconnected");
                }
                await FailLoginFastAsync(session, session.Id, "The daemon disconnected during the saved sign-in.");
                return null;
            }
            if (session.LastLoginFailureKey is null)
            {
                session.LastLoginFailure = RunWarning.FromKey("prefill.persistent.loginTimedOut");
            }
            await FailLoginFastAsync(session, session.Id, "Saved login timed out before the daemon authenticated.");
            return null;
        }
        catch (OperationCanceledException)
        {
            session.LastLoginFailureMessage = null;
            session.LastLoginFailure = null;
            lock (session.PrefillLock)
            {
                session.AuthState = DaemonAuthState.NotAuthenticated;
                ClearPendingLoginChallenge(session);
            }
            await NotifyAuthStateChangeAsync(session);
            throw;
        }
        catch (Exception ex)
        {
            // This sign-in cleared the key when it started, so a key set now is the reason the daemon gave before the call
            // failed. It already ended the sign-in, and the answer names the same key.
            if (session.LastLoginFailureKey is not null)
            {
                await FailLoginFastAsync(session, session.Id, "Integration login failed.");
                return null;
            }
            // A keyed refusal (a daemon command code or another keyed ApiException such as an unreachable host) ends
            // on that reason's key and context rather than the generic refused sign-in. An uncoded
            // DaemonCommandException stays unkeyed so it keeps the refused sign-in ending.
            if (ex is not DaemonCommandException { ErrorCode: null }
                && ScheduledServiceBase.RefusalReason(ex) is { } reason)
            {
                session.LastLoginFailure = reason;
            }
            await FailLoginFastAsync(session, session.Id, "Integration login failed.");
            throw;
        }
        finally
        {
            session.Client.OnStatusUpdate -= OnLoginStatus;
            session.Client.OnDisconnected -= OnLoginDisconnected;
            // A cancel the daemon does not acknowledge may leave this sign-in running, so the next Log in ends it first.
            // After a drop the daemon may still be signing in, and an Xbox cancel-login erases the saved login, so a drop
            // never sends one, as the saved sign-in does, and leaves the next Log in to end it.
            if (dispatched && !authenticated && socketDropped)
                session.LoginLeftRunning = true;
            else if (dispatched && !authenticated && !await session.Client.CancelLoginWithOutcomeAsync(CancellationToken.None))
                session.LoginCancelUnconfirmed = true;
            session.SuppressLoginChallengePublication = challengePublicationWasSuppressed;
        }
    }

    /// <summary>
    /// Releases a session's <see cref="DaemonSession.LoginLock"/> after a login attempt. Normally
    /// releases immediately. But when a fail-fast completion abandoned a still-running daemon task,
    /// <see cref="AwaitChallengeOrLoginFailureAsync"/> stashed its cleanup task in the holder instead
    /// of awaiting it inline - that cleanup's CancelLoginAsync clears the pending challenge wait
    /// synchronously but then also awaits its own "cancel-login" command round-trip to the daemon (up
    /// to that command's own timeout), so it must never be awaited on the hot fail-fast return path.
    /// The lock is released only once that cleanup finishes, so a later login attempt on this session
    /// can never overlap with the abandoned one. Used by the interactive entry point, which owns the lock
    /// for its whole attempt.
    /// </summary>
    private static void ReleaseLoginLockAfterCleanup(DaemonSession session, AbandonedLoginCleanupHolder abandonedLoginCleanup)
    {
        if (abandonedLoginCleanup.Task is { } cleanupTask)
        {
            _ = cleanupTask.ContinueWith(_ => session.LoginLock.Release(), TaskScheduler.Default);
        }
        else
        {
            session.LoginLock.Release();
        }
    }

    /// <summary>
    /// Single-slot holder used to pass an abandoned-login-task cleanup <see cref="Task"/> out of
    /// <see cref="AwaitChallengeOrLoginFailureAsync"/> to <see cref="StartLoginEntryAsync"/>'s <c>finally</c>
    /// without adding permanent state to <see cref="DaemonSession"/> - it only exists for the lifetime
    /// of one <see cref="StartLoginEntryAsync"/> call.
    /// </summary>
    private sealed class AbandonedLoginCleanupHolder
    {
        public Task? Task;
    }

    private async Task<LoginAttemptResult> StartLoginCoreAsync(
        DaemonSession session,
        string sessionId,
        TimeSpan? timeout,
        AbandonedLoginCleanupHolder abandonedLoginCleanup,
        Action? onCommandDispatched,
        Guid? loginId,
        bool statusReadSignedOut,
        int signOutCountBeforeLogin,
        CancellationToken cancellationToken)
    {
        // A Steam daemon with a saved login asks no question, and its sign-in can take 105 seconds.
        if (Platform == PrefillPlatform.Steam) timeout = TimeSpan.FromMinutes(2);
        long loginAttempt;
        CredentialChallenge? openLoginChallenge;
        lock (session.PrefillLock)
        {
            if (session.LoginCanceling)
            {
                throw new ConflictException("Wait for login cancellation to finish.")
                {
                    StageKey = "errors.prefill.loginInProgress"
                };
            }
            ThrowIfLoginRevoked(session, loginId);
            ClearExpiredLoginChallenge(session);
            openLoginChallenge = session.AuthState != DaemonAuthState.Authenticated ? session.PendingLoginChallenge : null;
        }
        // Resume path: a challenge from an earlier Log in on this session is still
        // pending (e.g. the frontend closed/reopened the login modal, or a second request raced in
        // before the first one's challenge was consumed). Answer with the SAME challenge and issue NO
        // daemon command at all - the daemon would only reply "already in progress" without
        // re-emitting it, and the client's own StartLoginAsync destroys its held copy the moment
        // it's invoked again, so this check must run before anything touches session.Client.
        if (openLoginChallenge is { } pendingLoginChallenge)
        {
            bool reopened;
            lock (session.PrefillLock)
            {
                ThrowIfLoginRevoked(session, loginId);
                if (!ReferenceEquals(session.PendingLoginChallenge, pendingLoginChallenge))
                    throw new OperationCanceledException("Login challenge was canceled.");
                BindLoginRequest(session, loginId, session.LoginAttempt);
                if (session.LastLoginEnding?.LoginAttempt == session.LoginAttempt)
                {
                    session.LastLoginEnding = null;
                }
                session.LastLoginFailureMessage = null;
                session.LastLoginFailure = null;
                reopened = session.AuthState == DaemonAuthState.NotAuthenticated;
                if (reopened)
                {
                    session.AuthState = AuthStateForChallenge(pendingLoginChallenge, session.AuthState);
                    pendingLoginChallenge.OperationId = session.LoginOperationId?.ToString();
                    // The card this Log in raised ends with the prompt it opened again, as with a prompt that just came.
                    if (pendingLoginChallenge.ExpiresAt != default && !pendingLoginChallenge.DuringPhoneApproval)
                    {
                        session.LoginExpiresAtUtc = pendingLoginChallenge.ExpiresAt;
                    }
                }
            }
            _logger.LogInformation(
                "Session {SessionId} has a pending login challenge - resuming it instead of starting a new daemon login",
                sessionId);
            // The refused name ended this sign-in in every tab, so the other tabs learn from this push that it runs again.
            if (reopened)
            {
                await NotifyCredentialChallengeAsync(session, pendingLoginChallenge);
            }
            return LoginAttemptResult.ForChallenge(pendingLoginChallenge);
        }

        _logger.LogInformation("Starting login for session {SessionId}. ResponsesDir: {ResponsesDir}",
            sessionId, session.ResponsesDir);

        lock (session.PrefillLock)
        {
            if (session.LoginCanceling)
            {
                throw new ConflictException("Wait for login cancellation to finish.")
                {
                    StageKey = "errors.prefill.loginInProgress"
                };
            }
            ThrowIfLoginRevoked(session, loginId);
            BindLoginRequest(session, loginId, session.LoginAttempt + 1);
            session.LastLoginFailureMessage = null;
            session.LastLoginFailure = null;
            session.LastConsumedLoginChallengeId = null;
            session.LastConsumedPhoneApproval = false;
            session.LoginAttempt++;
            loginAttempt = session.LoginAttempt;
            session.LoginCancelTask = null;
            session.LoginDispatch = onCommandDispatched is null
                ? null
                : new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // The daemon broadcasts a failure with the "login-failed" error code (status "awaiting-login") within
        // milliseconds when it can't proceed (e.g. an undecryptable stored token). Racing that
        // broadcast against the blind challenge waits below lets a doomed login fail in seconds
        // with the daemon's real error text instead of burning the full 30s/10s wait chain.
        // A push ends the waits in three ways: with the "login-failed" error code, with a failure the session's own
        // handler recorded for the same push just before, or with any other state that says the sign-in is over. The
        // last way sends no cancel-login, which would sign out an Xbox daemon that is signed in.
        bool signInOver = false;
        var loginFailureTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<DaemonStatus, Task> onDaemonStatusUpdate = status =>
        {
            if (status != null && TryGetLoginFailureMessage(status, out var failureMessage))
            {
                loginFailureTcs.TrySetResult(failureMessage);
            }
            else if (session.LastLoginFailureMessage is { } recordedFailure)
            {
                loginFailureTcs.TrySetResult(recordedFailure);
            }
            else if (status?.Status is "logged-in" or "awaiting-login")
            {
                signInOver = true;
                session.Client.ClearPendingChallenges();
            }
            return Task.CompletedTask;
        };

        session.Client.OnStatusUpdate += onDaemonStatusUpdate;
        try
        {
            // A session held as signed in whose container's status could not be read keeps that state until the daemon
            // asks a question or reports the sign-in's end: the container may well be signed in.
            DaemonAuthState authStateBeforeLogin = session.AuthState;
            bool keepsSignedIn = authStateBeforeLogin == DaemonAuthState.Authenticated && !statusReadSignedOut;

            void KeepLoginChallenge(CredentialChallenge received)
            {
                lock (session.PrefillLock)
                {
                    ThrowIfLoginRevoked(session, loginId);
                    if (session.LoginAttempt != loginAttempt || session.LoginCancelTask is not null)
                        throw new OperationCanceledException("Login request was canceled.");
                    // A headless attempt consumes and cancels its challenge without publishing it, so the
                    // resume cache must not hold a challenge that is about to be revoked (an unlocked REST
                    // challenge poll could otherwise serve it mid-attempt). One the browser already answered from the
                    // event is not kept either, and a newer one the event cached since stays.
                    if (session.SuppressLoginChallengePublication
                        || string.Equals(received.ChallengeId, session.LastConsumedLoginChallengeId, StringComparison.Ordinal))
                        return;
                    session.PendingLoginChallenge = received;
                    // The event that moves the session to this prompt can come after the command's answer, and a state
                    // still held as signed in would end the card.
                    if (keepsSignedIn && session.AuthState == DaemonAuthState.Authenticated)
                        session.AuthState = AuthStateForChallenge(received, DaemonAuthState.LoggingIn);
                }
            }

            // Log what files exist in the responses directory
            if (Directory.Exists(session.ResponsesDir))
            {
                var files = Directory.GetFiles(session.ResponsesDir);
                _logger.LogInformation("Files in responses dir before login: {Files}",
                    files.Length > 0 ? string.Join(", ", files.Select(Path.GetFileName)) : "(empty)");
            }
            else
            {
                _logger.LogWarning("Responses directory does not exist: {ResponsesDir}", session.ResponsesDir);
            }

            if (!keepsSignedIn)
            {
                session.AuthState = DaemonAuthState.LoggingIn;
                await NotifyAuthStateChangeAsync(session);
            }

            lock (session.PrefillLock)
            {
                ThrowIfLoginRevoked(session, loginId);
            }
            var loginTask = onCommandDispatched is null
                ? session.Client.StartLoginAsync(timeout, cancellationToken)
                : StartLoginWithDispatchTrackingAsync(
                    session,
                    timeout,
                    onCommandDispatched,
                    authStateBeforeLogin == DaemonAuthState.Authenticated
                        ? DaemonAuthState.Authenticated
                        : DaemonAuthState.NotAuthenticated,
                    signOutCountBeforeLogin,
                    cancellationToken);
            var challenge = await AwaitChallengeOrLoginFailureAsync(
                session,
                loginTask,
                loginFailureTcs,
                abandonedLoginCleanup);
            lock (session.PrefillLock)
            {
                ThrowIfLoginRevoked(session, loginId);
            }
            if (loginFailureTcs.Task.IsCompleted)
            {
                await FailLoginFastAsync(session, sessionId, loginFailureTcs.Task.Result);
                return LoginAttemptResult.LoginFailed;
            }

            // Log result
            if (challenge != null)
            {
                _logger.LogInformation("Received challenge for session {SessionId}: Type={Type}, Id={ChallengeId}",
                    sessionId, challenge.CredentialType, challenge.ChallengeId);
                KeepLoginChallenge(challenge);
                return LoginAttemptResult.ForChallenge(challenge);
            }

            // If login is already in progress, a challenge might already be waiting. A sign-in that is over sends none:
            // a push said so, or the session was signed out since, as a status read that finds no sign-in running does.
            CredentialChallenge? pendingChallenge = signInOver || session.AuthState == DaemonAuthState.NotAuthenticated
                ? null
                : await AwaitChallengeOrLoginFailureAsync(
                    session, session.Client.WaitForChallengeAsync(TimeSpan.FromSeconds(10), cancellationToken), loginFailureTcs, abandonedLoginCleanup);
            lock (session.PrefillLock)
            {
                ThrowIfLoginRevoked(session, loginId);
            }
            if (loginFailureTcs.Task.IsCompleted)
            {
                await FailLoginFastAsync(session, sessionId, loginFailureTcs.Task.Result);
                return LoginAttemptResult.LoginFailed;
            }
            if (pendingChallenge != null)
            {
                _logger.LogInformation("Received waiting challenge for session {SessionId}: Type={Type}, Id={ChallengeId}",
                    sessionId, pendingChallenge.CredentialType, pendingChallenge.ChallengeId);
                KeepLoginChallenge(pendingChallenge);
                return LoginAttemptResult.ForChallenge(pendingChallenge);
            }

            var signOutCount = session.SignOutCount;
            var status = await session.Client.GetStatusAsync(cancellationToken);
            if (status?.Status == "logged-in")
            {
                // Route through ApplyStatusAsync so username capture, ban re-enforcement, and
                // SessionUpdated run exactly once - do not also fire OnSessionAuthenticated here.
                await ApplyStatusAsync(session, status, signOutCount);

                _logger.LogInformation("Session {SessionId} already authenticated - no challenge needed", sessionId);
                return LoginAttemptResult.Authenticated;
            }

            if (Directory.Exists(session.ResponsesDir))
            {
                var files = Directory.GetFiles(session.ResponsesDir);
                _logger.LogWarning("No challenge received. Files in responses dir: {Files}",
                    files.Length > 0 ? string.Join(", ", files.Select(Path.GetFileName)) : "(empty)");
            }

            // Defensive guard: a persistent container may already be authenticated from its own named auth
            // volume (the daemon self-authenticates; the manager never injects a token). In that case the
            // daemon emits no challenge. Re-check the live daemon status before failing - if it reports
            // logged-in, treat this as an already-authenticated result (no challenge needed) rather than
            // throwing, so a stray login attempt on an already-logged-in container does not error.
            signOutCount = session.SignOutCount;
            var finalStatus = await session.Client.GetStatusAsync(cancellationToken);
            if (finalStatus?.Status == "logged-in")
            {
                // Same single-path rule as the earlier already-logged-in branch.
                await ApplyStatusAsync(session, finalStatus, signOutCount);
                _logger.LogInformation(
                    "Session {SessionId} already authenticated per daemon status - no challenge needed", sessionId);
                return LoginAttemptResult.Authenticated;
            }

            // A failure pushed while either status read above was out is still the daemon's answer to this login, unless
            // a cancel owns its ending.
            if (loginFailureTcs.Task.IsCompleted)
            {
                lock (session.PrefillLock)
                {
                    ThrowIfLoginRevoked(session, loginId);
                }
                await FailLoginFastAsync(session, sessionId, loginFailureTcs.Task.Result);
                return LoginAttemptResult.LoginFailed;
            }

            // The push of a failure can be lost with the connection; the daemon's status then still names it. The automatic
            // sign-in has no operation and stays silent.
            if (finalStatus is { IsLoggingIn: false }
                && LoginFailureReasonKey(finalStatus.SignInFailure) is not null
                && session.LoginOperationId is not null)
            {
                lock (session.PrefillLock)
                {
                    ThrowIfLoginRevoked(session, loginId);
                    RecordSignInFailure(session, finalStatus);
                }
                await FailLoginFastAsync(session, sessionId, "The daemon no longer runs the sign-in.");
                return LoginAttemptResult.LoginFailed;
            }

            _logger.LogWarning(
                "Session {SessionId} login started but no challenge was received from the daemon",
                sessionId);
            return LoginAttemptResult.NoResponse;
        }
        catch (DaemonCommandException ex) when (ex.ErrorCode is not null)
        {
            // The daemon refused the login for a known reason, so the sign-in ends now on that reason's key.
            session.LastLoginFailure = ScheduledServiceBase.RefusalReason(ex);
            await FailLoginFastAsync(session, sessionId, ex.Message);
            return LoginAttemptResult.LoginFailed;
        }
        finally
        {
            session.Client.OnStatusUpdate -= onDaemonStatusUpdate;
        }
    }

    private async Task<CredentialChallenge?> StartLoginWithDispatchTrackingAsync(
        DaemonSession session,
        TimeSpan? timeout,
        Action onCommandDispatched,
        DaemonAuthState restoreAuthState,
        int signOutCountBeforeLogin,
        CancellationToken cancellationToken)
    {
        var commandDispatched = false;
        try
        {
            return await session.Client.StartLoginWithDispatchAsync(
                timeout,
                () =>
                {
                    commandDispatched = true;
                    lock (session.PrefillLock)
                    {
                        session.LoginDispatch?.TrySetResult(true);
                    }
                    onCommandDispatched();
                },
                cancellationToken);
        }
        catch (Exception ex)
        {
            if (!commandDispatched)
            {
                // The state was moved to LoggingIn immediately before the transport call. If no
                // command reached the daemon, restore the pre-attempt state; the dispatch callback
                // never ran. A sign-in whose caller went away ends canceled; otherwise the request
                // failed and records its failure, even when the session stays signed in. A connect
                // the daemon never answered arrives as a cancel carrying a TimeoutException; other
                // cancels (shutdown, session cancel) record no failure.
                lock (session.PrefillLock)
                {
                    // The container refused the held account meanwhile, or a person canceled this Log in, so it does not
                    // go back to signed in.
                    if (session.SignOutCount != signOutCountBeforeLogin || session.LoginCanceledByPerson)
                    {
                        restoreAuthState = DaemonAuthState.NotAuthenticated;
                    }
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        if (ex is OperationCanceledException { InnerException: TimeoutException })
                        {
                            RecordUnansweredLogin(session, LoginTimedOut());
                        }
                        else if (ex is not OperationCanceledException)
                        {
                            RecordUnansweredLogin(session, new DaemonCommandException());
                        }
                    }
                    session.AuthState = restoreAuthState;
                }
                await NotifyAuthStateChangeAsync(session, signInFinished: false);
            }

            throw;
        }
    }

    // A Log in or saved sign-in whose login could not be sent, or that the daemon never answered, must not stay
    // LoggingIn: the auth-state funnel ends its card only on a finished state, and a pending image update waits
    // while the session reads LoggingIn or unsettled. A session held as signed in whose status could not be read
    // stays Authenticated until the login ends, so an open operation that has not signed in since it started must
    // end here too instead of completing as logged in. A login that may have reached the daemon can still run
    // there, so the next Log in cancels it first. A state the daemon moved the session to during the wait is its
    // answer and stays.
    // A sign-in nobody canceled passes the failure it ends with; one whose caller went away, or an automatic one, none.
    private async Task EndUnansweredLoginAsync(
        DaemonSession session, DaemonAuthState authStateBeforeLogin, bool settledBeforeLogin, ApiException? failure = null)
    {
        bool mayBeRunning;
        lock (session.PrefillLock)
        {
            mayBeRunning = session.AuthState == DaemonAuthState.LoggingIn
                || (session.AuthState == DaemonAuthState.Authenticated
                    && session.LoginOperationId is not null
                    && session.SignInCount == session.SignInCountAtLoginStart);
            if (!mayBeRunning && session.AuthState != authStateBeforeLogin)
            {
                // A state the daemon moved the session to is its answer. The session is settled as it was before,
                // unless that answer settled it.
                session.LoginSettled = settledBeforeLogin || session.LoginSettled;
                return;
            }
            if (mayBeRunning)
            {
                if (failure is not null)
                {
                    RecordUnansweredLogin(session, failure);
                }
                // The same state a login that never reached the daemon goes back to.
                session.AuthState = DaemonAuthState.NotAuthenticated;
                session.LoginLeftRunning = true;
            }
            session.LoginSettled = settledBeforeLogin;
        }
        if (mayBeRunning)
        {
            await NotifyAuthStateChangeAsync(session);
        }
    }

    /// <summary>
    /// Names why a sign-in the daemon never answered ended, before its signed-out state is announced: that announcement
    /// ends the run, and a run with no reason ends as canceled. A cancel owns its own Canceled ending. The caller holds
    /// <see cref="DaemonSession.PrefillLock"/>.
    /// </summary>
    private static void RecordUnansweredLogin(DaemonSession session, ApiException failure)
    {
        if (session.LoginCancelTask is not null)
        {
            return;
        }
        session.LastLoginFailure = ScheduledServiceBase.RefusalReason(failure);
        session.LastLoginFailureMessage = failure.Message;
    }

    private static ServiceUnavailableException LoginTimedOut() => new("Login timeout - daemon may not be ready")
    {
        StageKey = "prefill.persistent.loginTimedOut"
    };

    /// <summary>
    /// Races a daemon challenge-producing call against <paramref name="loginFailureTcs"/>. Returns the
    /// daemon's result when it wins the race; returns null when the failure broadcast wins - the
    /// caller checks <c>loginFailureTcs.Task.IsCompleted</c> to distinguish "daemon said no challenge
    /// yet" from "daemon reported a login failure".
    /// </summary>
    /// <remarks>
    /// When the failure broadcast wins, <paramref name="daemonTask"/> (the daemon client's
    /// StartLoginAsync/WaitForChallengeAsync call) is still running. Returning immediately here -
    /// rather than awaiting its cleanup inline - preserves the fail-fast latency guarantee: the real
    /// <see cref="IDaemonClient.CancelLoginAsync"/> clears the pending challenge wait synchronously but
    /// then also awaits its own "cancel-login" command round-trip to the daemon, which can itself take
    /// up to that command's own timeout - awaiting it here would reintroduce the exact blind-wait
    /// latency this fix eliminates. Instead the cancel+observe work is stashed on
    /// <paramref name="abandonedLoginCleanup"/> for <see cref="StartLoginEntryAsync"/> to await before
    /// releasing <see cref="DaemonSession.LoginLock"/>: a later login attempt
    /// on this session is rejected by the lock until the abandoned task is fully resolved, so it can
    /// never overlap with it.
    /// </remarks>
    private async Task<CredentialChallenge?> AwaitChallengeOrLoginFailureAsync(
        DaemonSession session,
        Task<CredentialChallenge?> daemonTask,
        TaskCompletionSource<string> loginFailureTcs,
        AbandonedLoginCleanupHolder abandonedLoginCleanup)
    {
        var completed = await Task.WhenAny(daemonTask, loginFailureTcs.Task);
        if (completed != loginFailureTcs.Task)
        {
            return await daemonTask;
        }

        abandonedLoginCleanup.Task = ObserveAbandonedLoginTaskAsync(session, daemonTask);
        return null;
    }

    /// <summary>
    /// Best-effort cancels the daemon's in-flight login wait and then awaits it to completion,
    /// swallowing any resulting exception so it is never left unobserved. Always uses
    /// <see cref="CancellationToken.None"/> for the cancel command itself - this cleanup must run to
    /// completion regardless of whether the original caller's request/token has since been canceled
    /// or disposed.
    /// </summary>
    private async Task ObserveAbandonedLoginTaskAsync(DaemonSession session, Task<CredentialChallenge?> daemonTask)
    {
        // A cancel the daemon does not acknowledge may leave this sign-in running, so the next Log in ends it first.
        if (!await session.Client.CancelLoginWithOutcomeAsync(CancellationToken.None))
            session.LoginCancelUnconfirmed = true;

        try
        {
            await daemonTask;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex,
                "Abandoned login task for session {SessionId} completed with an exception after fail-fast cancellation (expected)",
                session.Id);
        }
    }

    /// <summary>
    /// Reads a refused sign-in from the daemon's typed <c>login-failed</c> error code; the push's message is the text the
    /// session shows. The Xbox and Epic daemons set the code on every push that ends a login with an error. The Steam
    /// daemon sets it when Steam refuses the sign-in, not when an approval or a prompt ran out of time, and an older
    /// Steam daemon never sets it.
    /// </summary>
    private static bool TryGetLoginFailureMessage(DaemonStatus status, out string failureMessage)
    {
        if (status.ErrorCode == "login-failed" && !string.IsNullOrEmpty(status.Message))
        {
            failureMessage = status.Message;
            return true;
        }
        failureMessage = string.Empty;
        return false;
    }

    /// <summary>
    /// The text key of a reason the Steam, Epic and Xbox daemons give for a failed sign-in, or null for a reason this app
    /// does not know and for none.
    /// </summary>
    private static string? LoginFailureReasonKey(string? reason) => reason switch
    {
        "login-file-unreadable" => "errors.prefill.loginFileUnreadable",
        "too-many-attempts" => "errors.steam.tooManyAttempts",
        _ => null
    };

    /// <summary>
    /// Keeps the reason a status answer gives for a sign-in that just failed, unless the daemon's push already gave one.
    /// Only for a sign-in that ends as failed: the answer may still describe the sign-in before one the daemon has not
    /// started yet. The caller holds <see cref="DaemonSession.PrefillLock"/>.
    /// </summary>
    private static void RecordSignInFailure(DaemonSession session, DaemonStatus status)
    {
        if (session.LastLoginFailureKey is null && LoginFailureReasonKey(status.SignInFailure) is { } reasonKey)
        {
            session.LastLoginFailure = RunWarning.FromKey(reasonKey);
        }
    }

    /// <summary>
    /// Terminal handler for a fail-fast login: records the daemon's real error text on the session
    /// (read by <see cref="ResolveStartWithoutChallengeAsync"/>), resets auth state since the
    /// login definitively failed, and broadcasts the state change so the "authenticating" UI clears.
    /// </summary>
    protected async Task<CredentialChallenge?> FailLoginFastAsync(DaemonSession session, string sessionId, string failureMessage)
    {
        EnsureCurrentSession(session);
        lock (session.PrefillLock)
        {
            // A cancel owns its Canceled ending, so a failure that meets one leaves no reason, the caller's key included.
            if (session.LoginCanceling) session.LastLoginFailure = null;
            session.LastLoginFailureMessage = session.LoginCanceling ? null : failureMessage;
            session.AuthState = DaemonAuthState.NotAuthenticated;
            session.LoginSettled = true;
            // A stale pending challenge must never be handed to a resume after the daemon has reported a
            // failure for this attempt.
            ClearPendingLoginChallenge(session);
        }
        // After the state, which the woken request reads: a Log in that still waits for its first question ends here too.
        session.Client.ClearPendingChallenges();
        _logger.LogWarning("Session {SessionId} login failed fast: {FailureMessage}", sessionId, failureMessage);
        await NotifyAuthStateChangeAsync(session);
        return null;
    }

    /// <summary>
    /// Clears a session's cached resumable login challenge (<see cref="DaemonSession.PendingLoginChallenge"/>),
    /// returning whatever it held. A stale challenge must never be served to a later resume, so every
    /// transition that invalidates it - a fail-fast failure, a credential being consumed, a canceled
    /// login, an auth-state move to Authenticated, or session termination - goes through this single
    /// place rather than a direct <c>PendingLoginChallenge = null</c> write at each call site.
    /// </summary>
    private static CredentialChallenge? ClearPendingLoginChallenge(DaemonSession session)
    {
        var previous = session.PendingLoginChallenge;
        session.PendingLoginChallenge = null;
        return previous;
    }

    /// <summary>
    /// Clears the cached login challenge when its own end time has passed; one without an end time never runs out. A code
    /// asked for during a phone approval lasts as long as that approval, whose deadline is the sign-in's. When no sign-in
    /// is registered (a banned name ended it and left the prompt open) the daemon may still wait at the prompt, so the
    /// next Log in cancels it first. The caller holds <see cref="DaemonSession.PrefillLock"/>.
    /// </summary>
    private void ClearExpiredLoginChallenge(DaemonSession session)
    {
        if (session.PendingLoginChallenge is not { } prompt || prompt.ExpiresAt == default)
        {
            return;
        }
        DateTime expiresAt = prompt.DuringPhoneApproval && session.LoginExpiresAtUtc is { } approvalEnd
            ? approvalEnd
            : prompt.ExpiresAt;
        if (expiresAt > CacheStatusClock.GetUtcNow().UtcDateTime)
        {
            return;
        }
        ClearPendingLoginChallenge(session);
        if (session.LoginOperationId is null)
        {
            session.LoginLeftRunning = true;
        }
    }

    /// <summary>
    /// The attempt number of the tracked sign-in whose login command has gone out, or null when there is none. A sign-in
    /// that is registered but has no attempt of its own yet still shows the attempt before it, which has ended. A status
    /// read takes this before the read. The caller holds <see cref="DaemonSession.PrefillLock"/>.
    /// </summary>
    private static long? SentLoginAttempt(DaemonSession session)
        => session.LoginOperationId is not null
            && session.LoginDispatch?.Task is { IsCompletedSuccessfully: true, Result: true }
            && session.LastLoginEnding?.LoginAttempt != session.LoginAttempt
                ? session.LoginAttempt
                : null;

    /// <summary>
    /// Ends the tracked sign-in, as a refused one, when a status read says the daemon is neither signed in nor signing in:
    /// it refused that sign-in while the connection was down, so its push never came. A daemon that does not say whether a
    /// sign-in runs ends nothing.
    /// </summary>
    /// <param name="session">The session the status was read for.</param>
    /// <param name="status">The status read.</param>
    /// <param name="sentLoginAttempt"><see cref="SentLoginAttempt"/> before the read: a status read before the login went
    /// out speaks of the time before it.</param>
    private async Task EndLoginNotRunningAsync(DaemonSession session, DaemonStatus status, long? sentLoginAttempt)
    {
        lock (session.PrefillLock)
        {
            if (status is not { Status: not "logged-in", IsLoggingIn: false }
                || sentLoginAttempt is null
                || sentLoginAttempt != SentLoginAttempt(session)
                // A sign-in that finished while this read was out is newer than its answer, and a cancel owns its ending.
                || session.SignInCount != session.SignInCountAtLoginStart
                || session.LoginCanceling
                || !IsSessionLive(session)
                || session.AdmissionClosed)
            {
                return;
            }
            RecordSignInFailure(session, status);
        }
        await FailLoginFastAsync(session, session.Id, "The daemon no longer runs the sign-in.");
    }

    private static void ThrowIfLoginRevoked(DaemonSession session, Guid? loginId)
    {
        if (session.LoginCanceling ||
            (loginId is { } id &&
             session.LoginRequests.TryGetValue(id, out var request) &&
             request.Canceled &&
             (request.Attempt is null || session.LoginCancelTask is not null)))
        {
            throw new OperationCanceledException("Login request was canceled.");
        }
    }

    private static void BindLoginRequest(DaemonSession session, Guid? loginId, long attempt)
    {
        if (loginId is not { } id) return;
        var request = session.LoginRequests[id];
        if (request.Canceled || (request.Attempt is { } bound && bound != attempt))
            throw new OperationCanceledException("Login request was canceled.");
        request.Attempt = attempt;
    }

    /// <summary>
    /// How the session's sign-in with this attempt number ended, once it ended. Null while it runs, and when a newer
    /// sign-in on the session has ended since.
    /// </summary>
    public PrefillLoginEnding? GetLoginEnding(DaemonSession session, long loginAttempt)
    {
        lock (session.PrefillLock)
        {
            return session.LastLoginEnding is { } ending && ending.LoginAttempt == loginAttempt ? ending : null;
        }
    }

    /// <summary>
    /// Builds the start-login response when no credential challenge was returned: either the session is
    /// already logged in, or a refusal naming the failure key or timeout.
    /// </summary>
    internal async Task<(PersistentLoginStatusResponse? LoggedIn, ErrorResponse? Refusal)> ResolveStartWithoutChallengeAsync(
        DaemonSession session,
        bool loginCommandDispatched,
        CancellationToken cancellationToken = default)
    {
        // No challenge means either already logged in, a fail-fast daemon failure, or a genuine timeout.
        var status = await GetSessionStatusAsync(session.Id, cancellationToken);
        if (status?.Status == "logged-in")
        {
            // Every successful login response (logged in or a challenge) carries the resolved sessionId so the frontend can pin the session this flow belongs to.
            return (new PersistentLoginStatusResponse
            {
                SessionId = session.Id,
                Status = "logged-in",
                Message = loginCommandDispatched ? "Logged in" : "Already logged in"
            }, null);
        }

        // The answer names its reason by the key the run's ending picks for the same state (the failure's own key,
        // else the refused sign-in), so the card words it in the reader's language; the text stays as its error.
        if (!string.IsNullOrEmpty(session.LastLoginFailureMessage))
        {
            return (null, new ErrorResponse
            {
                Error = session.LastLoginFailureMessage,
                StageKey = session.LastLoginFailureKey is { } failureKey ? failureKey : "prefill.auth.signInRefused",
                Context = session.LastLoginFailure is { } failure ? new Dictionary<string, object?>(failure.Context) : null
            });
        }

        ServiceUnavailableException timedOut = LoginTimedOut();
        return (null, new ErrorResponse { Error = timedOut.Message, StageKey = timedOut.StageKey });
    }

    /// <summary>
    /// Reads the current credential challenge or login state for a session without waiting.
    /// Returns both values null when no challenge is open and the session is not logged in.
    /// </summary>
    internal async Task<(CredentialChallenge? Challenge, PersistentLoginStatusResponse? Status)> ReadLoginChallengeAsync(
        DaemonSession session,
        long? loginAttempt,
        CancellationToken cancellationToken = default)
    {
        // A refused or stopped sign-in sends no further challenge, so the reader of that attempt is told how it ended. A
        // sign-in that succeeded answers "logged-in" below.
        if (loginAttempt is { } attempt
            && GetLoginEnding(session, attempt) is { Status: not OperationStatus.Completed } ending)
        {
            return (null, new PersistentLoginStatusResponse { SessionId = session.Id, Status = "ended", LoginEnding = ending });
        }

        CredentialChallenge? challenge;
        lock (session.PrefillLock)
        {
            ClearExpiredLoginChallenge(session);
            challenge = session.AuthState != DaemonAuthState.Authenticated ? session.PendingLoginChallenge : null;

            // The browser's confirm consumes the phone-approval challenge while Steam goes on waiting for the phone, so
            // until the sign-in ends a reread is answered with that wait and its deadline. Only a challenge of the wait
            // rebuilds it: another credential answered while it runs is not a phone approval. A wait past its deadline is
            // not shown again; the minute check ends it.
            if (challenge == null && session.AuthState == DaemonAuthState.DeviceConfirmationRequired
                && !session.LoginCanceling && session.LoginCancelTask is null && !session.SuppressLoginChallengePublication
                && session.LoginExpiresAtUtc is { } deadline && deadline > CacheStatusClock.GetUtcNow().UtcDateTime
                && session.LastConsumedLoginChallengeId is { } waitId
                && session.LastConsumedPhoneApproval)
            {
                challenge = new CredentialChallenge
                {
                    ChallengeId = waitId,
                    CredentialType = "device-confirmation",
                    // A confirm whose send failed is sent again with the wait's own key.
                    ServerPublicKey = session.UndeliveredPhoneWait is { } kept && kept.ChallengeId == waitId
                        ? kept.ServerPublicKey
                        : string.Empty,
                    ExpiresAt = deadline,
                    OperationId = session.LoginOperationId?.ToString(),
                    LoginAttempt = session.LoginAttempt
                };
            }
        }

        if (challenge == null)
        {
            // Answers from the same state the session list shows, so a person's cancel that holds the
            // container signed out is not read back as signed in
            var status = await GetSessionStatusAsync(session.Id, cancellationToken);
            if (status?.Status == "logged-in" && !ScheduledPrefillRunGates.PersonCanceledSignIn(session))
            {
                return (null, new PersistentLoginStatusResponse { SessionId = session.Id, Status = "logged-in" });
            }
            return (null, null);
        }

        // Stamp the resolved sessionId onto the challenge so the frontend can (re-)pin the flow.
        challenge.SessionId = session.Id;
        return (challenge, null);
    }

    /// <summary>
    /// Provides an encrypted credential in response to a challenge.
    /// Override in derived class to add service-specific credential handling (e.g., ban checking).
    /// </summary>
    public virtual async Task ProvideCredentialAsync(
        string sessionId,
        CredentialChallenge challenge,
        string credential,
        CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        }

        EnsureCurrentSession(session);

        bool resend;
        lock (session.PrefillLock)
        {
            // A page that reloads during the phone wait reads that wait back and confirms it again. Once that confirm has
            // reached the daemon it is not sent twice; one whose send failed is still undelivered and goes out again.
            if (challenge.CredentialType == "device-confirmation"
                && string.Equals(challenge.ChallengeId, session.LastConsumedLoginChallengeId, StringComparison.Ordinal)
                && !string.Equals(challenge.ChallengeId, session.UndeliveredPhoneWait?.ChallengeId, StringComparison.Ordinal))
            {
                return;
            }

            // The caller is answering the session's current pending challenge - drop the cache here so
            // no concurrent resume/poll (GET /challenge, the reopen reconcile, a SignalR-down poll
            // fallback) can serve this now-consumed challenge as if it were still live. If the daemon
            // needs another step, OnCredentialChallengeAsync re-populates the cache with that follow-on
            // challenge. An answer to an older challenge, from another tab, changes neither the cache nor the
            // record below: it goes to the daemon, which refuses it.
            resend = string.Equals(session.UndeliveredPhoneWait?.ChallengeId, challenge.ChallengeId, StringComparison.Ordinal);
            if (string.Equals(session.PendingLoginChallenge?.ChallengeId, challenge.ChallengeId, StringComparison.Ordinal))
            {
                CredentialChallenge? consumed = ClearPendingLoginChallenge(session);
                if (challenge.CredentialType == "device-confirmation")
                {
                    session.UndeliveredPhoneWait = consumed;
                }

                // Record the id of the challenge we are answering so a concurrent stale re-delivery of this
                // SAME challenge over the daemon's OTHER delivery channel (the OnCredentialChallenge event,
                // handled by OnCredentialChallengeAsync) cannot re-cache the now-consumed challenge after this
                // clear - that late duplicate would otherwise be replayed to the next GET
                // poll (the "challenge:password twice" race). Only a genuinely NEW follow-on challenge (a
                // different ChallengeId) is allowed to repopulate the cache; a matching id is dropped as the
                // stale second copy of the challenge just answered. Reset on the next fresh login attempt.
                session.LastConsumedLoginChallengeId = challenge.ChallengeId;
                session.LastConsumedPhoneApproval = challenge.CredentialType == "device-confirmation" || challenge.DuringPhoneApproval;
            }
        }

        // If this is the username credential, capture it
        if (challenge.CredentialType.Equals("username", StringComparison.OrdinalIgnoreCase))
        {
            EnsureCurrentSession(session);
            session.AccountUsername = credential;
            session.Username = credential;

            // Update the database record with the username
            await _sessionService.SetUsernameAsync(sessionId, credential);

            // Do not log the username at Information level - it is PII. The value is
            // persisted via SetUsernameAsync above; keep only the session id in the log.
            _logger.LogDebug("Captured username for session {SessionId}", sessionId);

            // Send the session update to its own tabs and the account holders for real-time updates
            var updatedDto = DaemonSessionDto.FromSession(session);
            await NotifyHubAsync(session, EventSessionUpdated, updatedDto);
        }

        _logger.LogInformation("Providing encrypted {CredentialType} for session {SessionId}",
            challenge.CredentialType, sessionId);

        try
        {
            await session.Client.ProvideCredentialAsync(challenge, credential, cancellationToken);
        }
        catch (DaemonCredentialRejectedException) when (!resend)
        {
            // The daemon answered, so this confirm is never sent again; only a refusal of its first send is reported.
            lock (session.PrefillLock)
            {
                if (string.Equals(session.UndeliveredPhoneWait?.ChallengeId, challenge.ChallengeId, StringComparison.Ordinal))
                {
                    session.UndeliveredPhoneWait = null;
                }
            }
            throw;
        }
        catch (DaemonCredentialRejectedException)
        {
            // An earlier send of this confirm reached the daemon and only its reply was lost, so the daemon no longer
            // holds the challenge and the phone wait goes on.
            _logger.LogInformation(
                "Daemon already took the {CredentialType} confirm for session {SessionId}; its earlier reply was lost",
                challenge.CredentialType, sessionId);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            throw DaemonConnectionLost(ex, sessionId);
        }

        lock (session.PrefillLock)
        {
            if (string.Equals(session.UndeliveredPhoneWait?.ChallengeId, challenge.ChallengeId, StringComparison.Ordinal))
            {
                session.UndeliveredPhoneWait = null;
            }
        }
    }

    /// <summary>
    /// Cancels a pending login attempt and resets auth state.
    /// Sends cancel-login command to the daemon to abort any pending credential waits.
    /// </summary>
    /// <param name="loginAttempt">
    /// The <see cref="DaemonSession.LoginAttempt"/> a browser cancel belongs to; null for a caller that ends
    /// whatever login is current. A cancel for an older attempt changes nothing.
    /// </param>
    /// <param name="stopReason">
    /// The reason an app-made cancel names. Set before the daemon round trip, because the daemon announces the
    /// ended sign-in before it answers; cleared when this call fails, never set by a call that joins another cancel,
    /// and ignored (nothing is canceled) when the sign-in already ended.
    /// </param>
    /// <returns>False when nothing was canceled: <paramref name="loginAttempt"/> names an older attempt, an app-made cancel found the sign-in already ended, or the sign-in finished while the cancel was on its way.</returns>
    public async Task<bool> CancelLoginAsync(string sessionId,
        long? loginAttempt = null, Guid? loginId = null, string? stopReason = null,
        CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        }
        if (loginId is { } startId)
        {
            // A person's cancel of a Log in that has not begun its sign-in. An automatic sign-in it waits behind
            // keeps running, and the mark keeps the container signed out if that finishes. The attempt token stays
            // so a login command already in flight still reports its status. A Log in the server has not seen, or
            // one already ended, starts nothing: its id is kept only to refuse a late start.
            bool startPending;
            var startMarked = false;
            lock (session.PrefillLock)
            {
                EnsureCurrentSession(session);
                startPending = !session.LoginRequests.TryGetValue(startId, out var startRequest) || startRequest.Attempt is null;
                if (startPending)
                {
                    if (startRequest is null)
                    {
                        session.LoginRequests.Add(startId, new DaemonSession.LoginRequest { Canceled = true });
                    }
                    else
                    {
                        // A named reason is the browser's sign-in clock (or the sweep), not the person's Cancel.
                        startMarked = stopReason is null
                            && !startRequest.Canceled
                            && session.AuthState != DaemonAuthState.Authenticated;
                        startRequest.Canceled = true;
                    }
                    if (startMarked)
                    {
                        RememberPersonCancel(session);
                    }
                }
            }
            if (startPending)
            {
                if (startMarked) await SaveLoginStateAsync(session, CancellationToken.None);
                return false;
            }
        }

        var client = session.Client;
        long attempt;
        bool settledBeforeCancel;
        TaskCompletionSource<bool>? completion = null;
        Task<bool>? joined = null;
        Task<bool>? dispatch = null;
        bool personCanceled;
        CancellationTokenSource? retryStop = null;
        lock (session.PrefillLock)
        {
            EnsureCurrentSession(session);
            attempt = session.LoginAttempt;
            if (loginId is { } id)
            {
                // A request with no attempt yet was answered above, and a bound attempt is never unbound.
                var request = session.LoginRequests[id];
                if (request.Attempt != attempt)
                {
                    request.Canceled = true;
                    return false;
                }
                if (loginAttempt is not null && loginAttempt != request.Attempt)
                {
                    return false;
                }
            }
            if (loginAttempt is not null && loginAttempt != attempt)
            {
                _logger.LogInformation(
                    "Ignoring cancel-login for session {SessionId}: attempt {Expected} is no longer current (current {Actual})",
                    sessionId, loginAttempt, attempt);
                return false;
            }
            // An app-made cancel ends only a sign-in that still waits: one that ended between the sweep's check and this
            // lock (signed in, or refused) is left as it is, so the app neither signs it out nor leaves a reason behind.
            if (stopReason is not null &&
                session.AuthState is DaemonAuthState.Authenticated or DaemonAuthState.NotAuthenticated)
            {
                return false;
            }
            // The daemon writes the drop code for any cancel of a sign-in with no prompt open, so a person's cancel
            // (no reason) is marked: that code must not start the automatic sign-in, and a retry already waiting
            // stops. A sign-in that already finished keeps no mark, so its next drop still retries, and
            // a cancel the automatic sign-in meets is not a person's. A person's "Use my saved login" also suppresses
            // challenges, so the suppress flag cannot tell the two apart.
            personCanceled = stopReason is null
                && session.AuthState != DaemonAuthState.Authenticated
                && !session.SigningInAutomatically;
            if (personCanceled)
            {
                RememberPersonCancel(session);
                retryStop = session.SignInAgainCancel;
            }
            if (session.LoginCancelTask is { } running)
            {
                // A person's cancel that joins one the app started is still theirs.
                joined = running;
                settledBeforeCancel = session.LoginSettled;
            }
            else
            {
                foreach (var request in session.LoginRequests.Values)
                {
                    if (request.Attempt == attempt) request.Canceled = true;
                }
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                session.LoginCancelTask = completion.Task;
                session.LoginCanceling = true;
                // The daemon announces the ended sign-in before it answers the cancel, so the reason has to be
                // on the session before the round trip for that announcement to end the sign-in with it.
                if (stopReason is not null) session.LoginStopReason = stopReason;
                settledBeforeCancel = session.LoginSettled;
                session.LoginSettled = false;
                dispatch = session.LoginDispatch?.Task;
            }
        }

        retryStop?.Cancel();
        if (joined is not null)
        {
            if (personCanceled) await SaveLoginStateAsync(session, CancellationToken.None);
            // session.LoginCancelTask (TaskCompletionSource.Task) takes no cancellation token.
            return await joined.WaitAsync(cancellationToken);
        }

        Exception? failure = null;
        var signedInMeanwhile = false;
        try
        {
            _logger.LogInformation("Canceling login for session {SessionId}", sessionId);

            // Clear the resume cache and any waiting daemon-side challenge FIRST, before the (possibly
            // slow) daemon cancel round-trip below. CancelLoginAsync takes no lock, so a concurrent
            // resume/poll landing during that await would otherwise be able to serve a challenge that is
            // being canceled out from under it - a canceled login must never be resumable, not even for
            // the few ms the daemon round-trip takes. Captured first so it can be restored if the daemon
            // round-trip itself fails below - a failed cancel must not be treated as a successful one.
            CredentialChallenge? capturedPendingChallenge;
            lock (session.PrefillLock)
            {
                capturedPendingChallenge = ClearPendingLoginChallenge(session);
            }
            session.Client.ClearPendingChallenges();

            // The daemon did not confirm the cancel, so it may still believe this login is in progress.
            // Restore the cached challenge so a later Log in resumes it instead of racing a
            // brand-new daemon login against the one that was never actually canceled - the exact
            // duplicate-login race the resume cache exists to prevent.
            void RestorePendingChallenge()
            {
                lock (session.PrefillLock)
                {
                    if (session.LoginAttempt == attempt
                        && IsSessionLive(session)
                        && ReferenceEquals(session.Client, client)
                        && !session.AdmissionClosed)
                    {
                        // A sign-in that ended while the cancel went unanswered, signed in or not, owes no challenge and is
                        // settled.
                        if (session.AuthState is DaemonAuthState.Authenticated or DaemonAuthState.NotAuthenticated)
                        {
                            session.LoginSettled = true;
                        }
                        else
                        {
                            if (session.PendingLoginChallenge is null)
                            {
                                session.PendingLoginChallenge = capturedPendingChallenge;
                            }
                            session.LoginSettled = settledBeforeCancel;
                        }
                    }
                }
            }

            bool acknowledged;
            try
            {
                // Stored before the daemon writes its drop code for this cancel, so a manager restart in between
                // still finds the mark. A write that still fails after its retry leaves the mark in memory, and
                // the cancel still reaches the daemon.
                if (personCanceled)
                {
                    await SaveLoginStateAsync(session, CancellationToken.None);
                }
                // Send cancel-login command to daemon - this will abort any pending credential waits
                acknowledged = dispatch is null || await dispatch.WaitAsync(cancellationToken)
                    ? await session.Client.CancelLoginWithOutcomeAsync(cancellationToken)
                    : true;
            }
            catch (Exception ex)
            {
                RestorePendingChallenge();
                // The caller's own cancel is not a failed cancel-login; the challenge is restored either way.
                if (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Error sending cancel-login to daemon for session {SessionId}; login was not canceled", sessionId);
                }
                throw;
            }
            // The session ended while the cancel was out and took the sign-in with it, as canceled.
            if (!IsSessionLive(session) && GetLoginEnding(session, attempt)?.Status == OperationStatus.Canceled)
            {
                return true;
            }
            // A refused or timed-out cancel of a container login is a failed cancel, not a successful one;
            // the scheduled prefill dialog reports it. Guest sessions keep their best-effort cancel. A person's
            // cancel that met a sign-in the daemon already finished is done: the mark holds the container signed
            // out and the witness lets the next real drop sign in, so the daemon has nothing left to answer. The same
            // holds for a sign-in that was over before: nobody signs in, no prompt was open, and none was left running at
            // the daemon.
            bool finishedUnderMark;
            bool stillSigningIn;
            bool alreadyOver;
            lock (session.PrefillLock)
            {
                finishedUnderMark = personCanceled && session.LoggedInWhilePersonCanceled;
                // The automatic sign-in settles its own unanswered cancel (CancelHeadlessLoginAsync).
                stillSigningIn = !session.SigningInAutomatically
                    && session.AuthState is not (DaemonAuthState.Authenticated or DaemonAuthState.NotAuthenticated);
                alreadyOver = !stillSigningIn
                    && !session.SigningInAutomatically
                    && ((capturedPendingChallenge is null && !session.LoginLeftRunning)
                        // The kept ending says canceled, so the answer says so too, whatever the daemon still runs.
                        || GetLoginEnding(session, attempt)?.Status == OperationStatus.Canceled);
            }
            if (!acknowledged && alreadyOver)
            {
                _logger.LogWarning(
                    "Daemon did not acknowledge cancel-login for session {SessionId}; the sign-in has ended, but the daemon may still work on that login",
                    sessionId);
            }
            // A sign-in still running behind an unanswered cancel holds the daemon, which then refuses or never
            // answers the next one, so a new sign-in could not start. A person's cancel is tried again first; an
            // app-made one reads the daemon once. A daemon still signing in afterwards is replaced.
            if (!acknowledged && !finishedUnderMark && stillSigningIn)
            {
                if (personCanceled)
                {
                    acknowledged = await TrySettleUnconfirmedPersonCancelAsync(session, cancellationToken);
                }
                else
                {
                    var signOutCount = session.SignOutCount;
                    DaemonStatus? live = null;
                    try
                    {
                        // 30 s connect + 10 s send + 10 s reply on the status clock rather than the caller's request token.
                        using var statusBound = new CancellationTokenSource(TimeSpan.FromSeconds(50), CacheStatusClock);
                        live = await session.Client.GetStatusAsync(statusBound.Token);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Could not read the daemon after an unanswered cancel-login for session {SessionId}", sessionId);
                    }
                    if (live is { Status: "logged-in" })
                    {
                        await ApplyStatusAsync(session, live, signOutCount);
                        acknowledged = true;
                    }
                }
                if (!acknowledged)
                {
                    _logger.LogError(
                        "Daemon did not acknowledge cancel-login for session {SessionId} and is still signing in; marking the session for replacement",
                        sessionId);
                    // The run ends as a failed sign-in, not a canceled one: the cancel did not land. A sweep's stop
                    // reason already ends it failed and names why.
                    if (session.LoginStopReason is null)
                    {
                        session.LastLoginFailure = RunWarning.FromKey("errors.prefill.loginCancelUnconfirmed");
                        session.LastLoginFailureMessage = "errors.prefill.loginCancelUnconfirmed";
                    }
                    CompleteLoginOperation(session);
                    await MarkLoginCancelUnconfirmedAsync(session, "errors.prefill.loginCancelUnconfirmed");
                    throw CancelUnconfirmedRefusal(session);
                }
            }
            if (!acknowledged && session.IsPersistent && !finishedUnderMark && !alreadyOver)
            {
                RestorePendingChallenge();
                _logger.LogWarning("Daemon did not acknowledge cancel-login for session {SessionId}; login was not canceled", sessionId);
                throw new ConflictException($"Login for session {session.Id} was not canceled.")
                {
                    StageKey = "prefill.persistent.loginNotCanceled",
                    Context = new() { ["sessionId"] = session.Id }
                };
            }

            // A newer attempt started while the daemon answered; it owns the auth state now.
            bool newerAttempt;
            lock (session.PrefillLock)
            {
                newerAttempt = session.LoginAttempt != attempt;
            }
            if (newerAttempt)
            {
                _logger.LogInformation(
                    "Login canceled for session {SessionId}; a newer attempt started meanwhile, auth state left to it",
                    sessionId);
            }
            else
            {
                // Reset auth state to allow a new login attempt
                EnsureCurrentSession(session);
                if (!ReferenceEquals(session.Client, client))
                {
                    throw new ConflictException($"Persistent session {session.Id} was replaced.")
                    {
                        StageKey = "errors.prefill.sessionReplaced",
                        Context = new() { ["sessionId"] = session.Id }
                    };
                }
                // A daemon whose sign-in finished in the same instant can answer the cancel before its logged-in
                // announcement; its status already reads signed in by then, so a session not yet signed in asks once.
                bool signedInBeforeAnswer;
                lock (session.PrefillLock)
                {
                    signedInBeforeAnswer = session.AuthState == DaemonAuthState.Authenticated;
                }
                DaemonStatus? daemonStatus = null;
                if (!signedInBeforeAnswer)
                {
                    var signOutCount = session.SignOutCount;
                    try
                    {
                        // 30 s connect + 10 s send + 10 s reply on the status clock rather than the caller's request token.
                        using var statusBound = new CancellationTokenSource(TimeSpan.FromSeconds(50), CacheStatusClock);
                        daemonStatus = await session.Client.GetStatusAsync(statusBound.Token);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Could not read the daemon status after cancel-login for session {SessionId}", sessionId);
                    }

                    if (daemonStatus is { Status: "logged-in" })
                    {
                        await ApplyStatusAsync(session, daemonStatus, signOutCount);
                        // A cancel cannot undo a sign-in the daemon already finished, so no drop code for this cancel
                        // follows. The person's mark keeps the container signed out, and the next real drop signs in once.
                        var witnessArmed = false;
                        lock (session.PrefillLock)
                        {
                            if (session.LoginCanceledByPerson && !session.LoggedInWhilePersonCanceled)
                            {
                                session.LoggedInWhilePersonCanceled = true;
                                witnessArmed = true;
                            }
                        }
                        if (witnessArmed)
                        {
                            await SaveLoginStateAsync(session, CancellationToken.None);
                        }
                    }
                }
                // A daemon whose sign-in finished during the round trip leaves a finished sign-in alone when the cancel
                // reaches it, so a cancel the app made leaves the session signed in instead of disagreeing with the
                // daemon, and a person's mark keeps it signed out. Either way the sign-in is over, so the session is
                // settled.
                lock (session.PrefillLock)
                {
                    signedInMeanwhile = session.AuthState == DaemonAuthState.Authenticated;
                    if (!signedInMeanwhile)
                    {
                        session.AuthState = DaemonAuthState.NotAuthenticated;
                        // An unacknowledged cancel whose status read did not prove the daemon is idle or already signed in
                        // leaves the next Log in to cancel first, without setting LoginLeftRunning (which refuses a repeat Cancel).
                        if (!acknowledged && !finishedUnderMark && daemonStatus is not ({ IsLoggingIn: false } or { Status: "logged-in" }))
                        {
                            session.LoginCancelUnconfirmed = true;
                        }
                    }
                    session.LoginSettled = true;
                }
                if (!signedInMeanwhile)
                {
                    await NotifyAuthStateChangeAsync(session);
                    _logger.LogInformation("Login canceled for session {SessionId}, ready for new attempt", sessionId);
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            lock (session.PrefillLock)
            {
                session.LoginCanceling = false;
                // A cancel that failed did not end the sign-in, so its reason must not end a later one.
                if (failure is not null && stopReason is not null) session.LoginStopReason = null;
                // A person's cancel mark stays: they canceled a running sign-in, and only their accepted Log in or a
                // real connection drop after the daemon reached signed-in clears it.
                if (failure is not null && ReferenceEquals(session.LoginCancelTask, completion!.Task))
                    session.LoginCancelTask = null;
            }
            if (failure is null) completion!.TrySetResult(!signedInMeanwhile);
            else completion!.TrySetException(failure);
        }
        return await completion!.Task;
    }

    /// <summary>
    /// Attempts to log a RUNNING persistent session out in place via the daemon's <c>logout</c>
    /// command, without tearing the container down. IsPersistent-gated defense in depth, mirroring
    /// the other persistent-only operations in this class. On daemon success, the session is put
    /// through the SAME auth-state funnel every other login/logout transition uses
    /// (<see cref="NotifyAuthStateChangeAsync"/>) so subscribers see the account was forgotten, its
    /// cached resume challenge is cleared, and <see cref="DaemonSession.NeedsRelogin"/> is reset. On
    /// failure - the daemon reports failure, or the round-trip itself throws (socket error, timeout)
    /// - this performs no teardown and returns a not-forgotten result while the container keeps its
    /// last confirmed authentication state. A logout the daemon confirms stores the log-off mark
    /// (<see cref="DaemonSession.SignedOut"/>), so a manager restart or a recreate does not sign the account in
    /// again, also when an older steam/epic daemon image reported success while keeping its stored account file.
    /// The pending login challenge / resume wait is cleared BEFORE the daemon round-trip, same
    /// ordering as <see cref="CancelLoginAsync"/> - a logout must not leave a stale challenge
    /// resumable while the (possibly slow) daemon call is in flight. Unlike
    /// <see cref="CancelLoginAsync"/>, that clear is NOT restored if the round-trip fails: logout
    /// intent is terminal, so there is nothing to resume even on failure.
    /// </summary>
    public async Task<PersistentLogoutResult> LogoutPersistentSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        }

        if (!session.IsPersistent)
        {
            _logger.LogWarning("LogoutPersistentSessionAsync called for non-persistent session {SessionId}", sessionId);
            return new PersistentLogoutResult(false);
        }

        var client = session.Client;
        bool settledBeforeLogout;
        lock (session.PrefillLock)
        {
            EnsureCurrentSession(session);
            settledBeforeLogout = session.LoginSettled;
            session.LoginSettled = false;
            session.AdmissionClosed = true;
            session.LoggingOut = true;
        }

        // A logout that did not finish reopens what it closed, under the lock its readers hold, so none of them
        // sees admission closed without the logout that closed it. A session the daemon had not yet told its sign-in
        // state stays unsettled; a status the daemon reported during the logout keeps the settle it made.
        void ReopenAdmission()
        {
            lock (session.PrefillLock)
            {
                if (!IsSessionLive(session) || !ReferenceEquals(session.Client, client)) return;
                session.AdmissionClosed = false;
                session.LoggingOut = false;
                session.LoginSettled = settledBeforeLogout || session.LoginSettled;
            }
        }

        if (!session.Runs.IsEmpty)
        {
            try
            {
                foreach (var run in session.Runs.Values.Where(run => run.IsActive))
                {
                    try { await CancelPrefillRunAsync(session.Id, run.PrefillRunId, true, cancellationToken: cancellationToken); }
                    // A reset removes only finished runs, so a listed run that is gone has ended.
                    catch (DaemonCommandException ex) when (ex.ErrorCode == "operation-not-found"
                        && !session.Runs.ContainsKey(run.PrefillRunId)) { }
                }
                // The stall pass skips a run with a recorded cancel (SessionExpiry.cs), and this logout recorded one, so
                // for a live, non-recovering session whose run never reports an end (a daemon stuck "canceling", a
                // terminal save whose answer was lost) nothing else ends this wait. The stall timeout is the time this
                // app already treats as "a run that made no progress is dead", measured the same way, from the last
                // progress, and from this point for a run that reported none since. Worst case: the logout answers
                // "not confirmed" one stall timeout (180 s by default) after the later of the cancel calls returning and
                // the runs' last progress report. Each cancel call is bounded (its cancel-prefill send and each
                // get-operation page wait at most 10 s, DaemonClientBase.cs), and a command that hits its limit
                // throws to the second catch below, which answers "not confirmed" at once. The container keeps
                // running on that path.
                var startedUtc = CacheStatusClock.GetUtcNow().UtcDateTime;
                var waited = session.Runs.Values.Where(run => run.IsActive)
                    .Select(run => (Run: run, StallTimeout: GetRunStallTimeout(run)))
                    .ToArray();
                var all = Task.WhenAll(waited.Select(entry => entry.Run.Completion.Task));
                while (!all.IsCompleted)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var nowUtc = CacheStatusClock.GetUtcNow().UtcDateTime;
                    var unended = 0;
                    var allSilent = true;
                    var allEnding = true;
                    foreach (var (run, stallTimeout) in waited)
                    {
                        if (run.Completion.Task.IsCompleted) continue;
                        unended++;
                        // Progress is read before the end marks: a pass that finds no mark read the progress before the
                        // end reset it.
                        var progressTicks = Volatile.Read(ref run.LastProgressTicksUtc);
                        var ending = Volatile.Read(ref run.TerminalSavePending) != 0
                            || Volatile.Read(ref run.TerminalCompletedFlag) != 0
                            || run.PrefillState is PrefillState.Completed or PrefillState.Canceled or PrefillState.Failed;
                        allEnding &= ending;
                        var lastProgressUtc = new DateTime(Math.Max(progressTicks, startedUtc.Ticks), DateTimeKind.Utc);
                        allSilent &= nowUtc - lastProgressUtc >= stallTimeout;
                    }
                    // A recovering session's runs end only after the daemon is back, and runs that all stayed silent
                    // past their stall timeout are not ending, so in both cases the logout cannot be confirmed. Runs
                    // whose ends are all being saved or published are waited for.
                    if (session.Recovering || unended > 0 && allSilent && !allEnding)
                    {
                        _logger.LogInformation(
                            "Daemon did not confirm the prefill cancel before logout for persistent session {SessionId}; the container remains running",
                            sessionId);
                        ReopenAdmission();
                        return new PersistentLogoutResult(false);
                    }
                    await Task.WhenAny(all, Task.Delay(_logoutRecoveryCheckSlice, cancellationToken));
                }
                await all;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ReopenAdmission();
                throw;
            }
            catch (Exception ex)
            {
                // A run whose end the daemon has not confirmed may still be downloading, so the logout is not sent.
                _logger.LogInformation(ex,
                    "Daemon did not confirm the prefill cancel before logout for persistent session {SessionId}; the container remains running",
                    sessionId);
                ReopenAdmission();
                return new PersistentLogoutResult(false);
            }
        }

        ClearPendingLoginChallenge(session);
        client.ClearPendingChallenges();

        LogoutOutcome outcome;
        try
        {
            outcome = await client.LogoutWithReasonAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ReopenAdmission();
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex,
                "Daemon logout command failed for persistent session {SessionId}; the container remains running",
                sessionId);
            ReopenAdmission();
            return new PersistentLogoutResult(false);
        }

        if (!outcome.Success)
        {
            ReopenAdmission();
            if (outcome.RequiresLogin)
            {
                // Older daemon image's pre-login command gate rejected "logout" outright because this
                // session hasn't finished authenticating - not a genuine failure. Still returns
                // forgotten=false so the caller can report that the daemon did not confirm logout.
                _logger.LogInformation(
                    "Daemon declined logout for persistent session {SessionId} before authentication completed " +
                    "(older daemon image); nothing to log out",
                    sessionId);
            }
            else
            {
                _logger.LogInformation(
                    "Daemon reported logout failed for persistent session {SessionId}; the container remains running",
                    sessionId);
            }
            return new PersistentLogoutResult(false);
        }

        // Logout closed admission up front before checking runs, so no run could start during the logout.
        // An image replacement needs LoginSettled, which this logout cleared first and clears again here, since a
        // daemon status applied during the logout may have set it, so reopening admission leaves
        // EnsureCurrentSession testing replacement.
        lock (session.PrefillLock)
        {
            session.LoginSettled = false;
            session.AdmissionClosed = false;
            session.LoggingOut = false;
        }
        EnsureCurrentSession(session);
        if (!ReferenceEquals(session.Client, client))
        {
            return new PersistentLogoutResult(false);
        }
        lock (session.PrefillLock)
        {
            session.SignOutCount++;
            session.AuthState = DaemonAuthState.NotAuthenticated;
        }
        session.NeedsRelogin = false;
        CancellationTokenSource? retryStop;
        lock (session.PrefillLock)
        {
            session.SignedOut = true;
            retryStop = session.SignInAgainCancel;
        }
        // A sign-in retry still waiting after a lost connection has nothing left to sign in with.
        retryStop?.Cancel();
        await SaveLoginStateAsync(session, CancellationToken.None);
        session.LoginSettled = true;
        await NotifyAuthStateChangeAsync(session);

        _logger.LogInformation("Session {SessionId} logged out in place; daemon forgot its stored account", sessionId);
        return new PersistentLogoutResult(true);
    }

    /// <summary>
    /// Removes this service's persistent auth volume when no session is currently running for it -
    /// used by the admin "clear all logins" endpoint (<c>POST .../persistent/clear-logins</c>) to
    /// forget a STOPPED service's stored login even though there is no live session/socket to send a
    /// <c>logout</c> command to. Returns a typed result when the volume is missing, still attached to a
    /// container, or Docker does not answer in time; throws on any other Docker error, and throws
    /// <see cref="ServiceUnavailableException"/> when state.json cannot be written while the volume name
    /// is resolved.
    /// </summary>
    // virtual: the escalation in ForgetRunningPersistentLoginAsync calls this, and unit tests override
    // it to exercise the hard-remove path without a live Docker daemon.
    public virtual async Task<PersistentVolumeClearResult> ClearPersistentAuthVolumeAsync(CancellationToken cancellationToken = default)
    {
        await ConnectDockerAsync(cancellationToken);
        if (!_containerGateway.IsAvailable)
        {
            return PersistentVolumeClearResult.DockerUnavailable;
        }

        string volumeName;
        try
        {
            volumeName = await ResolvePersistentConfigVolumeNameAsync(cancellationToken);
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(ex, "Docker did not answer while resolving persistent {ServiceName} auth volume", ServiceName);
            return PersistentVolumeClearResult.DockerUnavailable;
        }

        // With deterministic naming a STOPPED persistent container keeps this service's named auth
        // volume ATTACHED, so the force:false remove below 409s -> InUse and "clear stored logins"
        // silently no-ops. Reap the lingering stopped container owned by this install first so the
        // volume can actually be removed. A still-RUNNING container is left untouched: the remove
        // below then reports InUse, preserving the existing refuse-while-running behavior instead of
        // tearing down a live login.
        await RemoveStoppedPersistentContainersAsync(cancellationToken);

        try
        {
            await _containerGateway.RemoveVolumeAsync(volumeName, force: false, cancellationToken);
            SwitchStoredPersistentVolumeToScoped();
            _logger.LogInformation("Cleared persistent {ServiceName} auth volume {Volume}", ServiceName, volumeName);
            return PersistentVolumeClearResult.Removed;
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            SwitchStoredPersistentVolumeToScoped();
            _logger.LogInformation("Persistent {ServiceName} auth volume {Volume} does not exist; nothing to clear", ServiceName, volumeName);
            return PersistentVolumeClearResult.NotFound;
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            _logger.LogWarning("Persistent {ServiceName} auth volume {Volume} is still attached to a container; not removed", ServiceName, volumeName);
            return PersistentVolumeClearResult.InUse;
        }
        catch (TimeoutException ex)
        {
            try
            {
                await _containerGateway.InspectVolumeAsync(volumeName, cancellationToken);
            }
            catch (DockerApiException inspectEx) when (inspectEx.StatusCode == HttpStatusCode.NotFound)
            {
                SwitchStoredPersistentVolumeToScoped();
                _logger.LogInformation("Persistent {ServiceName} auth volume {Volume} is gone after remove timed out", ServiceName, volumeName);
                return PersistentVolumeClearResult.Removed;
            }
            catch (Exception inspectEx) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(inspectEx, "Docker did not answer while checking persistent {ServiceName} auth volume {Volume} after remove timed out", ServiceName, volumeName);
                return PersistentVolumeClearResult.DockerUnavailable;
            }

            _logger.LogWarning(ex, "Docker did not answer the removal of persistent {ServiceName} auth volume {Volume}", ServiceName, volumeName);
            return PersistentVolumeClearResult.DockerUnavailable;
        }
    }

    /// <summary>
    /// Clears the login of the RUNNING persistent session for this service during the admin "clear
    /// stored logins" sweep, with a HARD guarantee that holds even against an un-updated daemon image.
    ///
    /// WHY the verify-then-escalate: the daemon's in-place <c>logout</c> command is not trustworthy on
    /// an old steam/epic image - it reports <c>Success=true</c> WITHOUT deleting the account file that
    /// lives in the container's named auth volume (documented on <see cref="LogoutPersistentSessionAsync"/>
    /// and the LogoutAsync endpoint), so the container keeps self-authenticating from that volume and
    /// the next login click just dismisses again. A soft logout alone therefore cannot make
    /// "clear stored logins" deterministic. This method:
    ///   1. tries the least-disruptive in-place logout first (on an UPDATED image this genuinely forgets
    ///      the account and the container keeps running);
    ///   2. VERIFIES it against the daemon's LIVE status - trusting the socket, not the logout's own
    ///      success flag - so the old-image "lied about success" case is caught;
    ///   3. only when the logout did not verifiably take (reported failure, still "logged-in", or the
    ///      status could not be read), ESCALATES to <see cref="TerminateSessionAsync"/> (which detaches
    ///      the named volume by removing the container) followed by <see cref="ClearPersistentAuthVolumeAsync"/>
    ///      (which deletes that volume outright, after reaping any lingering stopped container) - the
    ///      only image-version-independent hard remove.
    ///
    /// Terminating a persistent container is permitted here because this runs only from a person's order or
    /// the database reset, through <see cref="ClearAllPersistentLoginsAsync(IServiceProvider, CancellationToken)"/>
    /// (Clear stored logins in PersistentPrefillController.cs), Wipe all accounts (AccountsController.cs), the
    /// database reset (DatabaseService.cs), or startup finishing an owed login clear in
    /// <see cref="FinishOwedLoginClearAsync"/>. Background reapers still never terminate a persistent container.
    /// Because the logout gives up once a run stays silent past its stall timeout, a stuck run's container is
    /// removed here once that timeout passes. The escalated container is left stopped/removed with no stored
    /// login - exactly the clean state requested. The soft-logout-verified path leaves the container running
    /// and merely logged out, unchanged from before.
    /// </summary>
    public async Task<PersistentRunningLoginClearOutcome> ForgetRunningPersistentLoginAsync(
        string sessionId, CancellationToken cancellationToken = default)
    {
        // (1) Least-disruptive first: in-place logout.
        var logoutResult = await LogoutPersistentSessionAsync(sessionId, cancellationToken);

        // (2) Verify against the LIVE socket. Do NOT trust logoutResult.LoggedOut on its own: an old
        // image reports success while the volume token survives. Verified-clean == the daemon
        // acknowledged the logout AND no longer reports "logged-in".
        bool verifiedLoggedOut;
        try
        {
            var status = await GetSessionStatusAsync(sessionId, cancellationToken);
            // A status the client could not read verifies nothing.
            verifiedLoggedOut = logoutResult.LoggedOut && status is { Status: not "logged-in" };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Could not confirm the logout took effect - refuse to stand behind an unverified success;
            // escalate to the hard remove instead (mirrors the list endpoint's resilient status catch).
            _logger.LogInformation(ex,
                "Could not verify in-place logout for persistent session {SessionId}; escalating to hard remove",
                sessionId);
            verifiedLoggedOut = false;
        }

        if (verifiedLoggedOut)
        {
            _logger.LogInformation(
                "Persistent session {SessionId} logged out in place and verified clear; container left running",
                sessionId);
            return PersistentRunningLoginClearOutcome.LoggedOut;
        }

        // (3) Escalate: terminate so the named auth volume detaches, then delete the volume.
        // ClearPersistentAuthVolumeAsync also reaps a lingering stopped container first, so the delete
        // succeeds instead of returning InUse.
        _logger.LogWarning(
            "In-place logout did not verifiably clear persistent session {SessionId}; terminating the container " +
            "and deleting its named auth volume so the stored login cannot survive",
            sessionId);

        return await HardRemovePersistentLoginAsync(sessionId, cancellationToken);
    }

    private async Task<PersistentRunningLoginClearOutcome> HardRemovePersistentLoginAsync(
        string sessionId, CancellationToken cancellationToken)
    {
        // A Start, adopt or image pass waits until the container is gone and its volume cleared, so it never
        // removes the container under this teardown or mounts the volume this is erasing. The caller runs
        // after its adopt released the lock, and neither call below takes it.
        await _persistentStartLock.WaitAsync(cancellationToken);
        try
        {
            try
            {
                await TerminateSessionAsync(
                    sessionId,
                    reason: "Clear stored logins: hard-remove stale persistent login",
                    force: true,
                    terminatedBy: "admin");
            }
            catch (Exception ex)
            {
                // The container still holds the volume, so this service's login survives; the caller reports it
                // and goes on to the next service.
                _logger.LogWarning(ex,
                    "Could not terminate persistent session {SessionId} while clearing its stored login", sessionId);
                return PersistentRunningLoginClearOutcome.HardRemoveFailed;
            }

            var volumeResult = await ClearPersistentAuthVolumeAsync(cancellationToken);
            return volumeResult is PersistentVolumeClearResult.Removed or PersistentVolumeClearResult.NotFound
                ? PersistentRunningLoginClearOutcome.HardRemoved
                : PersistentRunningLoginClearOutcome.HardRemoveFailed;
        }
        finally
        {
            _persistentStartLock.Release();
        }
    }

    /// <summary>
    /// Force-removes any STOPPED
    /// <c>{ContainerPrefix}persistent</c> container that still holds this service's named auth volume
    /// attached, so <see cref="ClearPersistentAuthVolumeAsync"/> can actually delete the volume. A
    /// RUNNING container is deliberately skipped (the caller's <c>GetActivePersistentSession()==null</c>
    /// precondition means there is no live session, but a zombie could still be running - leave it so
    /// the volume remove reports InUse rather than killing it). A failed list/remove is logged and
    /// swallowed, leaving the volume remove to report its own honest result; only a canceled
    /// <paramref name="cancellationToken"/> lets its exception through.
    /// <paramref name="cancellationToken"/> bounds the docker calls. RemoveVolumes stays false - the
    /// named volume is removed separately by the caller, and this reaps only the container shell.
    /// </summary>
    private async Task RemoveStoppedPersistentContainersAsync(CancellationToken cancellationToken)
    {
        if (!_containerGateway.IsAvailable)
        {
            return;
        }

        IList<ContainerListResponse> matches;
        try
        {
            // A list Docker does not answer in time is logged below like any failed list.
            matches = await _containerGateway.ListContainersAsync(
                new ContainersListParameters
                {
                    All = true,
                    Filters = new Dictionary<string, IDictionary<string, bool>>
                    {
                        ["name"] = new Dictionary<string, bool> { [ContainerPrefix] = true }
                    }
                },
                cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex,
                "Failed to list persistent {ServiceName} containers while clearing auth volume; leaving the volume remove to report its own result",
                ServiceName);
            return;
        }

        // Docker's name filter is a substring match, so re-assert an EXACT name match against this
        // install's persistent container name (or the legacy name for an upgraded install) and verify
        // ownership before touching any container.
        foreach (var match in matches.Where(c => (c.Names ?? new List<string>()).Any(n => IsPersistentContainerNameForThisInstall(n.TrimStart('/')))))
        {
            try
            {
                if (!await IsOwnedContainerAsync(match, cancellationToken))
                {
                    continue;
                }

                var matchedName = match.Names?.FirstOrDefault()?.TrimStart('/') ?? GetLegacyPersistentContainerName();
                if (string.Equals(match.State, "running", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning(
                        "Persistent {ServiceName} container {Name} is still running; not removing it before clearing its auth volume",
                        ServiceName, matchedName);
                    continue;
                }

                if (await RemoveContainerForceAsync(match.ID, cancellationToken) == ContainerRemovalOutcome.Removed)
                {
                    _logger.LogInformation(
                        "Removed stopped persistent {ServiceName} container {Id} so its auth volume can be cleared",
                        ServiceName, ShortContainerId(match.ID));
                }
            }
            catch (ServiceUnavailableException)
            {
                // Logged by the helper; the volume remove reports whether the container still holds the volume.
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex,
                    "Failed to verify or remove stopped persistent {ServiceName} container {Id} while clearing auth volume; leaving the volume remove to report its own result",
                    ServiceName, ShortContainerId(match.ID));
            }
        }
    }

    // Guards the open clear-order count, the prior owed record, and the state write for this platform.
    // Never acquire _dockerStartWorkSync or read LoginClearOwed while holding this lock.
    private readonly object _loginClearSync = new();
    private int _loginClearOrders;
    private PersistentLoginClearOrder? _loginClearBefore;
    private bool _loginClearPaid;

    private void TryClearOwedMarkLocked()
    {
        try
        {
            _stateService.SetPersistentLoginClearOrder(Platform, null);
            _loginClearPaid = false;
        }
        catch (Exception ex)
        {
            _loginClearPaid = true;
            _logger.LogWarning(
                ex, "Could not clear the owed persistent {Platform} login clear mark", Platform);
        }
    }

    private void RetryOwedLoginClearMark()
    {
        lock (_loginClearSync)
        {
            if (!_loginClearPaid || _loginClearOrders > 0)
            {
                return;
            }
            TryClearOwedMarkLocked();
        }
    }

    internal static List<PrefillDaemonServiceBase> OrderPersistentLoginClear(
        IServiceProvider services, Guid? wipeCallerAccountId = null)
    {
        var ordered = new List<PrefillDaemonServiceBase>();
        foreach (PrefillPlatform platform in Enum.GetValues<PrefillPlatform>().Where(candidate => candidate.RequiresLogin()))
        {
            PrefillDaemonServiceBase? daemon;
            try
            {
                daemon = ResolveDaemon(services, platform);
            }
            catch (Exception ex)
            {
                services.GetRequiredService<ILogger<PrefillDaemonServiceBase>>().LogWarning(
                    ex, "Could not resolve the {Platform} daemon while ordering persistent login clear", platform);
                continue;
            }

            if (daemon is null)
            {
                continue;
            }

            lock (daemon._loginClearSync)
            {
                PersistentLoginClearOrder? existing = daemon._loginClearPaid
                    ? null
                    : daemon._stateService.GetPersistentLoginClearOrder(daemon.Platform);
                if (daemon._loginClearOrders == 0)
                {
                    daemon._loginClearBefore = existing;
                }
                daemon._loginClearPaid = false;
                daemon._loginClearOrders++;
                DateTime orderedAtUtc = DateTime.UtcNow;
                if (daemon.GetActivePersistentSession()?.LastLoginAt is { } activeLoginAt && activeLoginAt > orderedAtUtc)
                {
                    orderedAtUtc = activeLoginAt;
                }
                Guid? callerId = wipeCallerAccountId is null
                    ? null
                    : existing is not null ? existing.WipeCallerAccountId : wipeCallerAccountId;
                try
                {
                    daemon._stateService.SetPersistentLoginClearOrder(
                        daemon.Platform, new PersistentLoginClearOrder(orderedAtUtc, callerId));
                }
                catch (Exception ex)
                {
                    daemon._logger.LogWarning(
                        ex, "Could not record that a persistent {Platform} login clear is owed", daemon.Platform);
                }
            }

            ordered.Add(daemon);
        }

        return ordered;
    }

    internal static void SettlePersistentLoginClear(
        IReadOnlyList<PrefillDaemonServiceBase> ordered, bool clearStarted, Guid? unknownWipeCallerId = null)
    {
        foreach (PrefillDaemonServiceBase daemon in ordered)
        {
            lock (daemon._loginClearSync)
            {
                PersistentLoginClearOrder? stored = daemon._stateService.GetPersistentLoginClearOrder(daemon.Platform);
                // A paid mark proves this service signed out after the newest order, so shutdown must not re-owe it.
                if (!daemon._loginClearPaid && stored is not null)
                {
                    if (clearStarted && (daemon._stopping || daemon._daemonStopBudget.CanBeCanceled))
                    {
                        daemon._loginClearBefore = stored;
                    }
                    else if (!clearStarted && unknownWipeCallerId is { } callerId)
                    {
                        daemon._loginClearBefore ??= stored with { WipeCallerAccountId = callerId };
                    }
                }
                daemon._loginClearOrders--;
                if (daemon._loginClearOrders == 0)
                {
                    if (daemon._loginClearBefore is null)
                    {
                        daemon.TryClearOwedMarkLocked();
                    }
                    else if (stored != daemon._loginClearBefore)
                    {
                        try
                        {
                            daemon._stateService.SetPersistentLoginClearOrder(daemon.Platform, daemon._loginClearBefore);
                        }
                        catch (Exception ex)
                        {
                            daemon._logger.LogWarning(
                                ex, "Could not restore the owed persistent {Platform} login clear mark", daemon.Platform);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Forgets the persistent login of every registered service that has one, with a HARD guarantee and one
    /// result row per resolvable daemon. Battle.net and Riot have no login, so their containers and volumes,
    /// which hold only their settings and finished games, are left alone. A RUNNING session goes through <see cref="ForgetRunningPersistentLoginAsync"/>,
    /// which logs out in place, verifies that against the daemon's live status, and escalates to
    /// terminating the container + deleting its named auth volume when the logout did not verifiably
    /// take. With no session running, the service's persistent auth volume is removed outright so a
    /// STOPPED service's stored login is forgotten too. Never throws for a failed logout: the honest
    /// per-service outcome rides in <see cref="ClearPersistentLoginServiceResultDto.Success"/> and
    /// <see cref="ClearPersistentLoginServiceResultDto.Detail"/> so a caller can report what survived.
    /// </summary>
    public static async Task<List<ClearPersistentLoginServiceResultDto>> ClearAllPersistentLoginsAsync(
        IServiceProvider provider,
        CancellationToken cancellationToken)
    {
        List<PrefillDaemonServiceBase> ordered = OrderPersistentLoginClear(provider);
        var results = new List<ClearPersistentLoginServiceResultDto>();
        try
        {
            await ClearAllPersistentLoginsAsync(provider, signedOut: null, results, cancellationToken);
        }
        finally
        {
            SettlePersistentLoginClear(ordered, clearStarted: true);
        }
        return results;
    }

    internal static async Task ClearAllPersistentLoginsAsync(
        IServiceProvider services,
        ICollection<PrefillPlatform>? signedOut,
        List<ClearPersistentLoginServiceResultDto> results,
        CancellationToken cancellationToken)
    {
        // Every service's gateway talks to the same Docker, so after one connect times out the later services
        // report it instead of waiting for the same timeout again.
        bool dockerUnavailable = false;

        foreach (PrefillPlatform service in Enum.GetValues<PrefillPlatform>().Where(platform => platform.RequiresLogin()))
        {
            PrefillDaemonServiceBase? daemon = ResolveDaemon(services, service);
            if (daemon is null)
            {
                continue;
            }

            dockerUnavailable = await daemon.ClearPersistentLoginAsync(signedOut, results, dockerUnavailable, cancellationToken);
        }
    }

    private async Task<bool> ClearPersistentLoginAsync(
        ICollection<PrefillPlatform>? signedOut,
        List<ClearPersistentLoginServiceResultDto> results,
        bool dockerUnavailable,
        CancellationToken cancellationToken)
    {
        PrefillPlatform service = Platform;
        DaemonSession? session = GetActivePersistentSession();
        bool cleared = false;
        try
        {
            // A container kept running after a startup Docker timeout has no session until it is adopted,
            // so its login is cleared through the daemon like any running container's.
            if (session is null && !dockerUnavailable)
            {
                try
                {
                    await ConnectDockerAsync(cancellationToken);
                    session = await AdoptRunningPersistentSessionCoreAsync(cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Docker unreachable or slow, a refused removal, or a pending image update whose new
                    // container failed: the adopt's failure is logged and the volume clear below answers
                    // for this service. A Docker that never connected answers here instead, since the
                    // volume clear would wait for another connect.
                    _logger.LogWarning(ex,
                        "Could not adopt the running {Service} container while clearing its stored login", service);
                    dockerUnavailable = !_containerGateway.IsAvailable;
                }
            }

            if (session is null && dockerUnavailable)
            {
                results.Add(new ClearPersistentLoginServiceResultDto
                {
                    Service = service,
                    WasRunning = false,
                    Success = false,
                    Detail = PersistentVolumeClearResult.DockerUnavailable.ToString()
                });
                return dockerUnavailable;
            }

            if (session is not null)
            {
                if (session.AuthState != DaemonAuthState.NotAuthenticated)
                {
                    signedOut?.Add(service);
                }
                // The daemon's logout is tried first and checked against its live status. When the login
                // survived (an older image that reports success anyway, or a failed logout), the container
                // is removed with its auth volume. The result says which happened.
                PersistentRunningLoginClearOutcome outcome = await ForgetRunningPersistentLoginAsync(session.Id, cancellationToken);
                cleared = outcome is PersistentRunningLoginClearOutcome.LoggedOut
                    or PersistentRunningLoginClearOutcome.HardRemoved;
                if (!cleared)
                {
                    signedOut?.Remove(service);
                }
                results.Add(new ClearPersistentLoginServiceResultDto
                {
                    Service = service,
                    WasRunning = true,
                    Success = cleared,
                    Detail = outcome switch
                    {
                        PersistentRunningLoginClearOutcome.LoggedOut => "logged-out",
                        PersistentRunningLoginClearOutcome.HardRemoved => "hard-removed",
                        _ => "hard-remove-failed"
                    }
                });
            }
            else
            {
                // A person's Stop whose teardown failed is finished first, so its session ends with the
                // Stop's own reason and the card that kept that Stop's error hears it end.
                if (GetFailedStopSession() is { } failedStop)
                {
                    await TerminateSessionAsync(failedStop.Id);
                }

                PersistentVolumeClearResult volumeResult;
                await _persistentStartLock.WaitAsync(cancellationToken);
                try
                {
                    // A concurrent Start may have registered a live persistent session while this clear waited
                    // for the start lock; report InUse instead of clearing or switching its volume out from under it.
                    if (GetActivePersistentSession() is not null)
                    {
                        volumeResult = PersistentVolumeClearResult.InUse;
                    }
                    else
                    {
                        signedOut?.Add(service);
                        volumeResult = await ClearPersistentAuthVolumeAsync(cancellationToken);
                        if (volumeResult != PersistentVolumeClearResult.Removed)
                        {
                            signedOut?.Remove(service);
                        }
                    }
                }
                finally
                {
                    _persistentStartLock.Release();
                }

                cleared = volumeResult is PersistentVolumeClearResult.Removed or PersistentVolumeClearResult.NotFound;
                results.Add(new ClearPersistentLoginServiceResultDto
                {
                    Service = service,
                    WasRunning = false,
                    Success = cleared,
                    Detail = volumeResult.ToString()
                });
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            signedOut?.Remove(service);
            // One service's Docker failure must not stop the others from being cleared.
            _logger.LogWarning(ex, "Could not clear the stored {Service} login", service);
            results.Add(new ClearPersistentLoginServiceResultDto
            {
                Service = service,
                WasRunning = session is not null,
                Success = false,
                Detail = "remove-failed"
            });
        }

        if (cleared)
        {
            lock (_loginClearSync)
            {
                _loginClearBefore = null;
                // The login is already cleared; a failed write records the mark as paid and keeps the cleared result.
                TryClearOwedMarkLocked();
            }
        }

        return dockerUnavailable;
    }
}
