using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.TestableSteamDaemonService;

namespace LancacheManager.Tests;

/// <summary>
/// Proves the manager-side pending-login-challenge cache
/// on <see cref="DaemonSession.PendingLoginChallenge"/> that fixes the double-start bug from
/// diagnostic.md §5 - a second <c>StartLoginAsync</c> call arriving while a challenge is still pending
/// (e.g. the frontend closed/reopened the login modal) now resumes the SAME challenge instead of
/// issuing a second daemon <c>login</c> command, which the daemon answers "already in progress" without
/// re-emitting a challenge while the client destroys its own pending copy - the exact "No challenge
/// received" / 400 chain the diagnostic reproduced.
///
/// PRE-FIX BEHAVIOR (verified by temporarily reverting the resume check in
/// <c>PrefillDaemonServiceBase.StartLoginCoreAsync</c> and re-running
/// <see cref="StartLoginAsync_SecondCallWhilePending_ResumesSameChallengeWithoutDaemonCall"/>): the
/// second call falls through to the normal flow and invokes the daemon client's
/// <c>StartLoginAsync</c> a second time, which this test's fake client treats as a protocol violation
/// (throws) - mirroring the daemon's real "already in progress" reply racing against the client's own
/// queue-clearing.
/// </summary>
public class PersistentLoginChallengeResumeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartLoginAsync_CancelAfterChallengeLog_DoesNotRestoreChallenge(bool waitingChallenge)
    {
        using var logger = new HeldChallengeLogger(waitingChallenge);
        var client = waitingChallenge ? (IDaemonClient)new WaitingChallengeDaemonClient() : new SingleChallengeDaemonClient();
        var (daemon, session) = CreateSessionWithClient(client, logger: logger);

        var login = Task.Run(() => daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None));
        try
        {
            await logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await daemon.CancelLoginAsync(session.Id, session.LoginAttempt, cancellationToken: CancellationToken.None));
        }
        finally
        {
            logger.Release.Set();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await login.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(session.PendingLoginChallenge);
    }

    [Fact]
    public async Task OnCredentialChallenge_AfterConfirmedCancel_DoesNotChangeLoginState()
    {
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: PersistentLoginSessionPinningTests.NewChallenge("chal-1", "username"));
        var notifications = DispatchProxy.Create<ISignalRNotificationService, HeldNotificationProxy>();
        var (daemon, session) = CreateSessionWithClient(client, notifications: notifications);
        await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.True(await daemon.CancelLoginAsync(session.Id, session.LoginAttempt, cancellationToken: CancellationToken.None));
        var authState = session.AuthState;
        var settled = session.LoginSettled;
        var expires = session.LoginExpiresAtUtc;

        await daemon.InvokeOnCredentialChallengeAsync(session,
            new CredentialChallenge
            {
                ChallengeId = "late-challenge",
                CredentialType = "password",
                ExpiresAt = DateTime.UtcNow.AddMinutes(5)
            });

        Assert.Null(session.PendingLoginChallenge);
        Assert.Equal(authState, session.AuthState);
        Assert.Equal(settled, session.LoginSettled);
        Assert.Equal(expires, session.LoginExpiresAtUtc);
        Assert.Equal(0, ((HeldNotificationProxy)notifications).ChallengeAdminCalls);
    }

    [Fact]
    public async Task OnCredentialChallenge_DuringFailedCancel_CachesNoFollowOnChallenge()
    {
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: PersistentLoginSessionPinningTests.NewChallenge("chal-1", "username"))
        {
            HoldCancelLogin = true,
            CancelAcknowledged = false
        };
        var (daemon, session) = CreateSessionWithClient(client);
        await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Task<bool> cancel = daemon.CancelLoginAsync(session.Id, session.LoginAttempt, cancellationToken: CancellationToken.None);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var authState = session.AuthState;
        var settled = session.LoginSettled;

        await daemon.InvokeOnCredentialChallengeAsync(session,
            new CredentialChallenge { ChallengeId = "during-cancel", CredentialType = "password" });
        Assert.Null(session.PendingLoginChallenge);
        Assert.Equal(authState, session.AuthState);
        Assert.Equal(settled, session.LoginSettled);

        client.ReleaseCancelLogin.TrySetResult();
        await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(
            async () => await cancel.WaitAsync(TimeSpan.FromSeconds(5)));
        // The daemon is marked for replacement, so a challenge it still sends is not offered to anyone.
        Assert.Equal(DaemonSessionStatus.Failed, session.Status);
        var followOn = new CredentialChallenge { ChallengeId = "after-failed-cancel", CredentialType = "password" };
        await daemon.InvokeOnCredentialChallengeAsync(session, followOn);
        Assert.Null(session.PendingLoginChallenge);
    }

    [Fact]
    public async Task OnCredentialChallenge_NewAttemptRejectsStampedOldChallenge()
    {
        var (daemon, session) = CreateSessionWithClient(new MultiCallChallengeDaemonClient());
        await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        var oldAttempt = session.LoginAttempt;
        Assert.True(await daemon.CancelLoginAsync(session.Id, oldAttempt, cancellationToken: CancellationToken.None));
        await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);

        var current = new CredentialChallenge { ChallengeId = "current", CredentialType = "password" };
        await daemon.InvokeOnCredentialChallengeAsync(session, current);
        Assert.Same(current, session.PendingLoginChallenge);
        Assert.Equal(session.LoginAttempt, current.LoginAttempt);

        await daemon.InvokeOnCredentialChallengeAsync(session,
            new CredentialChallenge { ChallengeId = "old", CredentialType = "username", LoginAttempt = oldAttempt });
        Assert.Same(current, session.PendingLoginChallenge);
        Assert.Equal(DaemonAuthState.PasswordRequired, session.AuthState);
    }

    [Fact]
    public async Task OnCredentialChallenge_CancelDuringSubscriberSend_SkipsAdminMirror()
    {
        var notifications = DispatchProxy.Create<ISignalRNotificationService, HeldNotificationProxy>();
        var proxy = (HeldNotificationProxy)notifications;
        var (daemon, session) = CreateSessionWithClient(new SingleChallengeDaemonClient(), notifications: notifications);
        await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        session.SubscribedConnections.Add("test-connection");

        var challenge = new CredentialChallenge { ChallengeId = "fanout", CredentialType = "password" };
        var delivery = daemon.InvokeOnCredentialChallengeAsync(session, challenge);
        await proxy.SendEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await daemon.CancelLoginAsync(session.Id, session.LoginAttempt, cancellationToken: CancellationToken.None));
        proxy.ReleaseSend.TrySetResult();
        await delivery.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, proxy.ChallengeAdminCalls);
        Assert.Null(session.PendingLoginChallenge);
    }

    [Fact]
    public async Task OnCredentialChallenge_CurrentChallenge_ReachesSubscriberAndAdmin()
    {
        var notifications = DispatchProxy.Create<ISignalRNotificationService, HeldNotificationProxy>();
        var proxy = (HeldNotificationProxy)notifications;
        var (daemon, session) = CreateSessionWithClient(new SingleChallengeDaemonClient(), notifications: notifications);
        await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        session.SubscribedConnections.Add("test-connection");
        proxy.ReleaseSend.TrySetResult();

        var challenge = new CredentialChallenge { ChallengeId = "current", CredentialType = "password" };
        await daemon.InvokeOnCredentialChallengeAsync(session, challenge);

        Assert.Equal(1, proxy.ChallengeSubscriberCalls);
        Assert.Equal(1, proxy.ChallengeAdminCalls);
        Assert.Same(challenge, session.PendingLoginChallenge);
    }

    [Fact]
    public async Task StartLoginAsync_SecondCallWhilePending_ResumesSameChallengeWithoutDaemonCall()
    {
        var client = new SingleChallengeDaemonClient();
        var (daemon, session) = CreateSessionWithClient(client);

        var first = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.NotNull(first);
        Assert.Equal(SingleChallengeDaemonClient.Challenge.ChallengeId, first!.ChallengeId);
        Assert.Equal(1, client.StartLoginCallCount);

        var second = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.NotNull(second);
        Assert.Equal(SingleChallengeDaemonClient.Challenge.ChallengeId, second!.ChallengeId);
        Assert.Equal(1, client.StartLoginCallCount);
    }

    [Fact]
    public async Task CancelLoginAsync_ClearsPendingChallenge_NextStartIssuesFreshDaemonLogin()
    {
        var client = new MultiCallChallengeDaemonClient();
        var (daemon, session) = CreateSessionWithClient(client);

        var first = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal("chal-1", first!.ChallengeId);
        Assert.NotNull(session.PendingLoginChallenge);

        await daemon.CancelLoginAsync(session.Id, cancellationToken: CancellationToken.None);

        Assert.Null(session.PendingLoginChallenge);

        var second = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal("chal-2", second!.ChallengeId);
        Assert.Equal(2, client.StartLoginCallCount);
    }

    /// <summary>
    /// A failed daemon-side cancel round-trip
    /// (socket error, unresponsive daemon) must NOT be treated as a successful cancel. Before this fix,
    /// <c>CancelLoginAsync</c> cleared <see cref="DaemonSession.PendingLoginChallenge"/> and flipped
    /// <see cref="DaemonSession.AuthState"/> to <see cref="DaemonAuthState.NotAuthenticated"/>
    /// unconditionally, even when the try/catch around the daemon round-trip caught an exception - so
    /// the next <c>StartLoginAsync</c> would issue a brand-new daemon login while the daemon might still
    /// believe the original attempt is in progress, reproducing the duplicate-login race the resume
    /// cache exists to prevent. The fix restores the captured challenge and rethrows on failure instead.
    /// </summary>
    [Fact]
    public async Task CancelLoginAsync_DaemonCancelFails_ChallengeStaysResumable_NextStartDoesNotIssueFreshDaemonLogin()
    {
        var client = new ThrowingCancelDaemonClient();
        var (daemon, session) = CreateSessionWithClient(client);

        var first = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal("chal-1", first!.ChallengeId);
        Assert.NotNull(session.PendingLoginChallenge);
        var authStateBeforeCancel = session.AuthState;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => daemon.CancelLoginAsync(session.Id, cancellationToken: CancellationToken.None));

        // Failure must not be swallowed into a successful cancel: the cached challenge stays in place
        // and auth state is left untouched (not reset as if the cancel had actually gone through).
        Assert.NotNull(session.PendingLoginChallenge);
        Assert.Equal("chal-1", session.PendingLoginChallenge!.ChallengeId);
        Assert.Equal(authStateBeforeCancel, session.AuthState);

        var second = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);

        // Resumed the SAME cached challenge - no second daemon login command was issued.
        Assert.Equal("chal-1", second!.ChallengeId);
        Assert.Equal(1, client.StartLoginCallCount);
    }

    /// <summary>
    /// The production client answers false both when the daemon refuses cancel-login and when the command
    /// times out or never reaches it (<c>DaemonClientBase.CancelLoginWithOutcomeAsync</c>).
    /// </summary>
    [Fact]
    public async Task CancelLoginAsync_DaemonDoesNotAcknowledgeCancel_ThrowsTypedConflictAndMarksSessionForReplacement()
    {
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: PersistentLoginSessionPinningTests.NewChallenge("chal-1", "username")) { CancelAcknowledged = false };
        var (daemon, session) = CreateSessionWithClient(client);

        var first = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);

        var error = await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(
            () => daemon.CancelLoginAsync(session.Id, first!.LoginAttempt, cancellationToken: CancellationToken.None));

        // The daemon may still hold that sign-in, so nothing resumes it: the next start replaces the daemon.
        Assert.Equal("errors.prefill.loginCancelUnconfirmed", error.StageKey);
        Assert.Null(session.PendingLoginChallenge);
        Assert.Equal(DaemonSessionStatus.Failed, session.Status);
        Assert.False(session.LoginCanceling);
        var refusal = await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(
            () => daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None));
        Assert.Equal("prefill.errors.sessionErrored", refusal.StageKey);
        Assert.Equal(1, client.StartLoginCallCount);
    }

    // An earlier sign-in whose cleanup cancel went unconfirmed is canceled again before a Log in; when that
    // cancel also goes unanswered, the session is marked for replacement instead of refusing every Log in.
    [Fact]
    public async Task StartLoginAsync_UnansweredRepeatCancelMarksSessionForReplacement()
    {
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: PersistentLoginSessionPinningTests.NewChallenge("chal-1", "username")) { CancelAcknowledged = false };
        var (daemon, session) = CreateSessionWithClient(client);
        session.LoginCancelUnconfirmed = true;

        var refusal = await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(
            () => daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None));

        Assert.Equal("errors.prefill.loginCancelUnconfirmed", refusal.StageKey);
        Assert.Equal(DaemonSessionStatus.Failed, session.Status);
        Assert.Equal(0, client.StartLoginCallCount);
    }

    /// <summary>
    /// A sign-in that finishes while a person's cancel is still waiting on the daemon stays signed out under their
    /// mark; when the daemon then leaves the cancel unanswered, the cancel still ends, and the session owes no
    /// challenge and is settled.
    /// </summary>
    [Fact]
    public async Task AnUnansweredCancelOfASignInThatFinishedRestoresNoChallengeAsync()
    {
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: PersistentLoginSessionPinningTests.NewChallenge("chal-1", "username"))
        {
            CancelAcknowledged = false,
            HoldCancelLogin = true
        };
        var (daemon, session) = CreateSessionWithClient(client);

        var first = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Task<bool> cancel = daemon.CancelLoginAsync(session.Id, first!.LoginAttempt, cancellationToken: CancellationToken.None);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        client.StatusOverride = new DaemonStatus
        {
            ProtocolVersion = 2,
            DaemonInstanceId = Guid.NewGuid().ToString(),
            MaxConcurrentRuns = 1,
            MaxConcurrentRequests = 1,
            Features = ["concurrentPrefill", "operationProgress", "targetedCancel", "inlineSelection", "activeOperations"],
            ActiveOperations = [],
            RecentOperations = [],
            Status = "logged-in"
        };
        client.LoginFinished = true;
        await daemon.GetSessionStatusAsync(session.Id);
        client.ReleaseCancelLogin.SetResult();

        await cancel;

        Assert.Null(session.PendingLoginChallenge);
        Assert.True(session.LoginSettled);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        Assert.True(session.LoginCanceledByPerson);
    }

    /// <summary>
    /// A sign-in that ends signed out while the cancel is still waiting on the daemon (the daemon reports
    /// "awaiting-login") owes no challenge either; the session is settled so the image update does not wait.
    /// </summary>
    [Fact]
    public async Task AnUnansweredCancelOfASignInThatEndedSignedOutRestoresNoChallengeAsync()
    {
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: PersistentLoginSessionPinningTests.NewChallenge("chal-1", "username"))
        {
            CancelAcknowledged = false,
            HoldCancelLogin = true
        };
        var (daemon, session) = CreateSessionWithClient(client);

        var first = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Task<bool> cancel = daemon.CancelLoginAsync(session.Id, first!.LoginAttempt, cancellationToken: CancellationToken.None);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        client.StatusOverride = new DaemonStatus
        {
            ProtocolVersion = 2,
            DaemonInstanceId = Guid.NewGuid().ToString(),
            MaxConcurrentRuns = 1,
            MaxConcurrentRequests = 1,
            Features = ["concurrentPrefill", "operationProgress", "targetedCancel", "inlineSelection", "activeOperations"],
            ActiveOperations = [],
            RecentOperations = [],
            Status = "awaiting-login"
        };
        client.LoginFinished = true;
        await daemon.GetSessionStatusAsync(session.Id);
        client.ReleaseCancelLogin.SetResult();

        await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(() => cancel);

        Assert.Null(session.PendingLoginChallenge);
        Assert.True(session.LoginSettled);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
    }

    [Fact]
    public async Task CancelLoginAsync_UnacknowledgedCancelKeepsSettledSessionReady()
    {
        var client = new ScriptedLoginDaemonClient { CancelAcknowledged = false };
        var (daemon, session) = CreateSessionWithClient(client);

        Assert.True(session.LoginSettled);
        // Nobody signs in and no prompt is open, so there is nothing the unanswered cancel could have left running.
        Assert.True(await daemon.CancelLoginAsync(session.Id, cancellationToken: CancellationToken.None));

        Assert.True(session.LoginSettled);
        Assert.False(session.LoginCanceling);
    }

    [Fact]
    public async Task CancelLoginAsync_ForOlderAttempt_ChangesNothing()
    {
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: PersistentLoginSessionPinningTests.NewChallenge("chal-1", "username"));
        var (daemon, session) = CreateSessionWithClient(client);

        var first = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal(1, first!.LoginAttempt);
        var authStateBeforeCancel = session.AuthState;

        Assert.False(await daemon.CancelLoginAsync(session.Id, first.LoginAttempt - 1, cancellationToken: CancellationToken.None));

        Assert.Equal(0, client.CancelLoginCallCount);
        Assert.Equal("chal-1", session.PendingLoginChallenge?.ChallengeId);
        Assert.Equal(authStateBeforeCancel, session.AuthState);
    }

    [Fact]
    public async Task CancelLoginAsync_NewLoginWaitsUntilCancelSettles()
    {
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: PersistentLoginSessionPinningTests.NewChallenge("chal-1", "username")) { HoldCancelLogin = true };
        var (daemon, session) = CreateSessionWithClient(client);

        var first = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Task<bool> cancel = daemon.CancelLoginAsync(session.Id, first!.LoginAttempt, cancellationToken: CancellationToken.None);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task<CredentialChallenge?> secondTask = daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        await Task.Delay(50);
        Assert.False(secondTask.IsCompleted);
        Assert.Equal(1, client.StartLoginCallCount);

        client.ReleaseCancelLogin.SetResult();
        Assert.True(await cancel.WaitAsync(TimeSpan.FromSeconds(5)));

        var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, client.StartLoginCallCount);
        Assert.Equal(2, second!.LoginAttempt);
        Assert.NotNull(session.PendingLoginChallenge);
        Assert.NotEqual(DaemonAuthState.NotAuthenticated, session.AuthState);
    }

    [Fact]
    public async Task CancelLoginAsync_ConcurrentCallSharesDaemonRefusal()
    {
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: PersistentLoginSessionPinningTests.NewChallenge("chal-1", "username"))
        {
            HoldCancelLogin = true,
            CancelAcknowledged = false
        };
        var (daemon, session) = CreateSessionWithClient(client);
        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);

        Task<bool> first = daemon.CancelLoginAsync(session.Id, challenge!.LoginAttempt, cancellationToken: CancellationToken.None);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<bool> second = daemon.CancelLoginAsync(session.Id, challenge.LoginAttempt, cancellationToken: CancellationToken.None);
        Assert.False(second.IsCompleted);

        client.ReleaseCancelLogin.SetResult();
        var firstError = await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(() => first);
        var secondError = await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(() => second);
        Assert.Same(firstError, secondError);
        // The first cancel and the two tries that settle a person's unanswered cancel; the joiner sends none.
        Assert.Equal(3, client.CancelLoginCallCount);
    }

    [Fact]
    public async Task CancelLoginAsync_ConcurrentCallSharesDaemonSuccess()
    {
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: PersistentLoginSessionPinningTests.NewChallenge("chal-1", "username"))
        {
            HoldCancelLogin = true
        };
        var (daemon, session) = CreateSessionWithClient(client);
        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);

        Task<bool> first = daemon.CancelLoginAsync(session.Id, challenge!.LoginAttempt, cancellationToken: CancellationToken.None);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<bool> second = daemon.CancelLoginAsync(session.Id, challenge.LoginAttempt, cancellationToken: CancellationToken.None);
        Assert.False(second.IsCompleted);
        client.ReleaseCancelLogin.SetResult();

        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, client.CancelLoginCallCount);
        Assert.True(await daemon.CancelLoginAsync(session.Id, challenge.LoginAttempt, cancellationToken: CancellationToken.None));
        Assert.Equal(1, client.CancelLoginCallCount);
    }

    [Fact]
    public async Task CancelLoginAsync_JoinerCancellationDoesNotCancelOwner()
    {
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: PersistentLoginSessionPinningTests.NewChallenge("chal-1", "username"))
        {
            HoldCancelLogin = true
        };
        var (daemon, session) = CreateSessionWithClient(client);
        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Task<bool> first = daemon.CancelLoginAsync(session.Id, challenge!.LoginAttempt, cancellationToken: CancellationToken.None);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var waiting = new CancellationTokenSource();
        Task<bool> second = daemon.CancelLoginAsync(session.Id, challenge.LoginAttempt, cancellationToken: waiting.Token);
        await waiting.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.False(first.IsCompleted);
        client.ReleaseCancelLogin.SetResult();
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, client.CancelLoginCallCount);
    }

    [Fact]
    public async Task CancelLoginAsync_ConcurrentCallSharesDaemonException()
    {
        var client = new ThrowingCancelDaemonClient { HoldCancelLogin = true };
        var (daemon, session) = CreateSessionWithClient(client);
        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Task<bool> first = daemon.CancelLoginAsync(session.Id, challenge!.LoginAttempt, cancellationToken: CancellationToken.None);
        await client.CancelEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<bool> second = daemon.CancelLoginAsync(session.Id, challenge.LoginAttempt, cancellationToken: CancellationToken.None);
        client.ReleaseCancel.SetResult();
        var firstError = await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        var secondError = await Assert.ThrowsAsync<InvalidOperationException>(() => second);
        Assert.Same(firstError, secondError);
        Assert.Equal(1, client.CancelLoginCallCount);
    }

    [Fact]
    public async Task CancelLoginAsync_UnacknowledgedOlderCancelDoesNotRestoreChallenge()
    {
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: PersistentLoginSessionPinningTests.NewChallenge("chal-1", "username"))
        {
            HoldCancelLogin = true,
            CancelAcknowledged = false
        };
        var (daemon, session) = CreateSessionWithClient(client);

        var first = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Task<bool> cancel = daemon.CancelLoginAsync(session.Id, first!.LoginAttempt, cancellationToken: CancellationToken.None);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task<CredentialChallenge?> waitingStart = daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        await Task.Delay(50);
        Assert.False(waitingStart.IsCompleted);
        Assert.Null(session.PendingLoginChallenge);

        client.ReleaseCancelLogin.SetResult();
        var error = await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(
            () => cancel.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal("errors.prefill.loginCancelUnconfirmed", error.StageKey);
        Assert.Null(session.PendingLoginChallenge);

        var refusal = await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(
            () => waitingStart.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("prefill.errors.sessionErrored", refusal.StageKey);
        Assert.Equal(1, client.StartLoginCallCount);
    }

    [Fact]
    public async Task CancelLoginAsync_UnacknowledgedCancelKeepsFollowOnChallenge()
    {
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: PersistentLoginSessionPinningTests.NewChallenge("chal-1", "username"))
        {
            HoldCancelLogin = true,
            CancelAcknowledged = false
        };
        var (daemon, session) = CreateSessionWithClient(client);

        var first = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Task<bool> cancel = daemon.CancelLoginAsync(session.Id, first!.LoginAttempt, cancellationToken: CancellationToken.None);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var followOn = PersistentLoginSessionPinningTests.NewChallenge("chal-1", "username");
        followOn.ChallengeId = "chal-2";
        session.PendingLoginChallenge = followOn;
        client.ReleaseCancelLogin.SetResult();

        await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(
            () => cancel.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(followOn, session.PendingLoginChallenge);
    }

    [Fact]
    public async Task NotifyAuthStateChangeAsync_TransitionToAuthenticated_ClearsPendingChallenge()
    {
        var client = new SingleChallengeDaemonClient();
        var (daemon, session) = CreateSessionWithClient(client);

        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.NotNull(challenge);
        Assert.NotNull(session.PendingLoginChallenge);

        session.AuthState = DaemonAuthState.Authenticated;
        await daemon.InvokeNotifyAuthStateChangeAsync(session);

        Assert.Null(session.PendingLoginChallenge);
    }

    [Fact]
    public async Task FailLoginFastAsync_ClearsPendingChallenge()
    {
        var client = new SingleChallengeDaemonClient();
        var (daemon, session) = CreateSessionWithClient(client);

        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.NotNull(challenge);
        Assert.NotNull(session.PendingLoginChallenge);

        var result = await daemon
            .InvokeFailLoginFastAsync(session, session.Id, "Login failed: some daemon error.");

        Assert.Null(result);
        Assert.Null(session.PendingLoginChallenge);
        Assert.Equal("Login failed: some daemon error.", session.LastLoginFailureMessage);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
    }

    /// <summary>
    /// Edge case: the daemon reports the session authenticated (e.g. via a live status broadcast) in
    /// the window between two StartLoginAsync calls, while a (now stale) pending challenge from before
    /// that transition is still sitting on the session. The resume check must defer to AuthState and
    /// NOT hand back the stale challenge - it must send the daemon a new login command instead, which this
    /// daemon answers with no question.
    /// </summary>
    [Fact]
    public async Task StartLoginAsync_PendingChallengeButNowAuthenticated_DoesNotResumeStaleChallenge()
    {
        var client = new SingleChallengeDaemonClient();
        var (daemon, session) = CreateSessionWithClient(client);

        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.NotNull(challenge);

        // Simulate the daemon having authenticated out-of-band (e.g. self-auth from its own volume)
        // without going through the normal clearing funnel, leaving a stale challenge in place on
        // purpose so the resume guard itself (not the clearing logic) is what's under test here.
        session.AuthState = DaemonAuthState.Authenticated;
        client.NextStartLoginReturnsNull = true;

        var result = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(2, client.StartLoginCallCount);
    }

    // A question nobody answered in its own time is not handed out again. The next Log in, also another person's, ends the
    // old sign-in at the container under its own card and starts a new one with its own card and end time.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ALogInAfterTheQuestionRanOutStartsANewSignInAsync(bool samePerson, bool reread)
    {
        TimeSpan bound = TimeSpan.FromSeconds(30);
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var client = new NewQuestionDaemonClient(clock);
        (TestableSteamDaemonService daemon, DaemonSession session) =
            CreateSessionWithClient(client, cacheStatusClock: clock, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        client.Asked = question => daemon.InvokeOnCredentialChallengeAsync(session, question);
        Guid firstPerson = Guid.NewGuid();
        CredentialChallenge? first = await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, firstPerson);
        Guid firstRun = Assert.IsType<Guid>(session.LoginOperationId);
        clock.Advance(NewQuestionDaemonClient.QuestionLifetime + TimeSpan.FromSeconds(1));

        if (reread)
        {
            (CredentialChallenge? shown, _) = await daemon.ReadLoginChallengeAsync(session, loginAttempt: null);
            Assert.Null(shown);
        }
        client.HoldQuestion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CredentialChallenge?> start = daemon.StartPersistentLoginAsync(
            session.Id, null, () => { }, samePerson ? firstPerson : Guid.NewGuid());
        Assert.Same(client.QuestionHeld.Task, await Task.WhenAny(client.QuestionHeld.Task, start).WaitAsync(bound));

        // The minute check between the new login command and its first question.
        Guid secondRun = Assert.IsType<Guid>(session.LoginOperationId);
        await daemon.ProcessSessionExpiryAsync(clock.GetUtcNow().UtcDateTime).WaitAsync(bound);
        Assert.NotEqual(firstRun, secondRun);
        Assert.NotEqual(OperationStatus.Running, tracker.GetOperation(firstRun)!.Status);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(secondRun)!.Status);
        Assert.Equal(DaemonAuthState.LoggingIn, session.AuthState);

        client.HoldQuestion.SetResult();
        CredentialChallenge? second = await start.WaitAsync(bound);

        Assert.Equal("question-1", first!.ChallengeId);
        Assert.Equal("question-2", second!.ChallengeId);
        Assert.Equal(["login", "cancel-login", "login"], client.Commands);
        Assert.Equal(second.ExpiresAt, session.LoginExpiresAtUtc);
        Assert.Equal(secondRun.ToString(), second.OperationId);
        (CredentialChallenge? afterReload, _) = await daemon.ReadLoginChallengeAsync(session, second.LoginAttempt);
        Assert.Equal("question-2", afterReload?.ChallengeId);
    }

    // A banned Steam name leaves the name question open at the container. The person who typed it can open that question
    // again, but only until its own end time: after that a Log in from another person ends it and starts a new sign-in.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AfterABannedNameTheOpenQuestionEndsAtItsOwnTimeForEveryoneAsync(bool openedAgain, bool reread)
    {
        const string bannedUsername = "banned-player";
        TimeSpan bound = TimeSpan.FromSeconds(30);
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var contexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"banned_name_question_{Guid.NewGuid():N}")
            .Options);
        await new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance)
            .BanUserAsync(bannedUsername, "blocked account");
        var client = new NewQuestionDaemonClient(clock);
        (TestableSteamDaemonService daemon, DaemonSession session) = CreateSessionWithClient(
            client, contexts: contexts, cacheStatusClock: clock, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        client.Asked = question => daemon.InvokeOnCredentialChallengeAsync(session, question);
        Guid firstPerson = Guid.NewGuid();
        CredentialChallenge? first = await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, firstPerson);
        await Assert.ThrowsAsync<ForbiddenException>(() => daemon.ProvideCredentialAsync(session.Id, first!, bannedUsername));
        Assert.Null(session.LoginOperationId);
        if (openedAgain)
        {
            CredentialChallenge? reopened = await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, firstPerson);
            Assert.Same(first, reopened);
            Assert.Equal(first!.ExpiresAt, session.LoginExpiresAtUtc);
        }
        clock.Advance(NewQuestionDaemonClient.QuestionLifetime + TimeSpan.FromSeconds(1));

        if (reread)
        {
            (CredentialChallenge? shown, _) = await daemon.ReadLoginChallengeAsync(session, loginAttempt: null);
            Assert.Null(shown);
        }
        CredentialChallenge? second = await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid())
            .WaitAsync(bound);

        Assert.Equal("question-2", second?.ChallengeId);
        Assert.Equal(["login", "cancel-login", "login"], client.Commands);
        Assert.Equal(second!.ExpiresAt, session.LoginExpiresAtUtc);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(session.LoginOperationId!.Value)!.Status);
    }

    // A code asked for while Steam waits for the phone approval belongs to that wait and stays open as long as it does.
    [Fact]
    public async Task ACodeAskedDuringAPhoneApprovalStaysOpenAsLongAsTheApprovalAsync()
    {
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        DateTime now = clock.GetUtcNow().UtcDateTime;
        (TestableSteamDaemonService daemon, DaemonSession session) =
            CreateSessionWithClient(new NewQuestionDaemonClient(clock), cacheStatusClock: clock);
        using TestableSteamDaemonService ownedDaemon = daemon;
        session.AuthState = DaemonAuthState.DeviceConfirmationRequired;
        session.LoginExpiresAtUtc = now.AddMinutes(5);
        session.PendingLoginChallenge = new CredentialChallenge
        {
            ChallengeId = "code-during-approval",
            CredentialType = "2fa",
            DuringPhoneApproval = true,
            ExpiresAt = now.AddMinutes(1)
        };

        clock.Advance(TimeSpan.FromMinutes(2));
        (CredentialChallenge? duringApproval, _) = await daemon.ReadLoginChallengeAsync(session, loginAttempt: null);
        clock.Advance(TimeSpan.FromMinutes(4));
        (CredentialChallenge? afterApproval, _) = await daemon.ReadLoginChallengeAsync(session, loginAttempt: null);

        Assert.Equal("code-during-approval", duringApproval?.ChallengeId);
        Assert.Null(afterApproval);
    }

    [Fact]
    public async Task ReadLoginChallengeAsync_ServesCachedChallenge_WithoutCallingClient()
    {
        var client = new SingleChallengeDaemonClient();
        var (daemon, session) = CreateSessionWithClient(client);

        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.NotNull(challenge);

        // The fake client's status read says "not-logged-in", so only the cached challenge can be the answer.
        (CredentialChallenge? polled, _) = await daemon.ReadLoginChallengeAsync(session, loginAttempt: null, CancellationToken.None);

        Assert.NotNull(polled);
        Assert.Equal(SingleChallengeDaemonClient.Challenge.ChallengeId, polled!.ChallengeId);
    }

    /// <summary>
    /// A multi-step login
    /// (username -> password) must never resume the STALE first-step challenge after the caller has
    /// already submitted credentials for it. Before this fix, <c>ProvideCredentialAsync</c> never
    /// cleared <see cref="DaemonSession.PendingLoginChallenge"/> and the follow-on challenge dispatch
    /// (<c>OnCredentialChallengeAsync</c>) never updated it either, so a GET-challenge poll (or the
    /// reopen reconcile) kept returning the already-answered username challenge forever.
    /// </summary>
    [Fact]
    public async Task ProvideCredentialAsync_ClearsCache_FollowOnChallengeReplacesIt_NeverServesStaleChallenge()
    {
        var client = new MultiStepLoginDaemonClient();
        var (daemon, session) = CreateSessionWithClient(client);
        client.AttachDaemon(daemon, session);

        var usernameChallenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal("chal-username", usernameChallenge!.ChallengeId);
        Assert.Same(usernameChallenge, session.PendingLoginChallenge);

        await daemon.ProvideCredentialAsync(session.Id, usernameChallenge, "user1", CancellationToken.None);

        // The follow-on (password) challenge must be what a poll/GET now serves - never the
        // already-answered username challenge that was cached before submission.
        (CredentialChallenge? polled, _) = await daemon.ReadLoginChallengeAsync(session, loginAttempt: null, CancellationToken.None);
        Assert.NotNull(polled);
        Assert.Equal("chal-password", polled!.ChallengeId);
        Assert.NotEqual(usernameChallenge.ChallengeId, polled.ChallengeId);
        Assert.Same(polled, session.PendingLoginChallenge);
    }

    /// <summary>
    /// Drives the full Steam-shaped multi-step
    /// flow (username -> password -> 2FA -> authenticated) purely through the REST-facing service
    /// methods (<c>StartPersistentLoginAsync</c>/<c>ProvideCredentialAsync</c>/<c>ReadLoginChallengeAsync</c>) with
    /// no SignalR hub assertions at all, proving the flow completes correctly on REST alone (i.e. it
    /// does not depend on the SignalR push mirror to advance) and that no step ever observes a stale
    /// challenge from an earlier step.
    /// </summary>
    [Fact]
    public async Task MultiStepLogin_CompletesViaRestAlone_NeverServesStaleChallengeAtAnyStep()
    {
        var client = new MultiStepLoginDaemonClient();
        var (daemon, session) = CreateSessionWithClient(client);
        client.AttachDaemon(daemon, session);

        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal("username", challenge!.CredentialType);

        await daemon.ProvideCredentialAsync(session.Id, challenge, "user1", CancellationToken.None);
        (challenge, _) = await daemon.ReadLoginChallengeAsync(session, loginAttempt: null, CancellationToken.None);
        Assert.Equal("password", challenge!.CredentialType);

        await daemon.ProvideCredentialAsync(session.Id, challenge, "pass1", CancellationToken.None);
        (challenge, _) = await daemon.ReadLoginChallengeAsync(session, loginAttempt: null, CancellationToken.None);
        Assert.Equal("2fa", challenge!.CredentialType);

        await daemon.ProvideCredentialAsync(session.Id, challenge, "123456", CancellationToken.None);

        // Last step consumed with no further challenge pending: the cache must be empty (not the
        // stale 2fa challenge), matching the daemon having moved on to logged-in.
        Assert.Null(session.PendingLoginChallenge);
        Assert.True(client.LoggedIn);

        // The daemon's own "logged-in" status broadcast flips AuthState and clears the cache via the
        // existing auth-success funnel (proven independently by
        // NotifyAuthStateChangeAsync_TransitionToAuthenticated_ClearsPendingChallenge above) -
        // simulated here to close the loop end-to-end for this scenario.
        session.AuthState = DaemonAuthState.Authenticated;
        await daemon.InvokeNotifyAuthStateChangeAsync(session);
        Assert.Null(session.PendingLoginChallenge);
    }

    [Fact]
    public async Task TerminateSessionAsync_ClearsPendingChallengeOnTheSessionObject()
    {
        var client = new SingleChallengeDaemonClient();
        var (daemon, session) = CreateSessionWithClient(client);

        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.NotNull(challenge);
        Assert.NotNull(session.PendingLoginChallenge);

        await daemon.TerminateSessionAsync(session.Id, "test cleanup", force: true);

        Assert.Null(session.PendingLoginChallenge);
    }

    /// <summary>
    /// Scenario: returns a real challenge exactly once. A second <c>StartLoginAsync</c> call throws,
    /// mirroring the daemon's real "already in progress" reply combined with the client's own
    /// queue-clearing destroying the challenge - i.e. what happens today if a resume is NOT taken.
    /// <see cref="NextStartLoginReturnsNull"/> lets a later call simulate the daemon confirming
    /// already-authenticated (returns null) instead of throwing, for the stale-challenge edge case.
    /// </summary>
    private sealed class HeldChallengeLogger(bool waitingChallenge) : ILogger<SteamDaemonService>, IDisposable
    {
        private readonly string _prefix = waitingChallenge ? "Received waiting challenge" : "Received challenge";
        private int _held;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(false);

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Information &&
                formatter(state, exception).StartsWith(_prefix, StringComparison.Ordinal) &&
                Interlocked.Exchange(ref _held, 1) == 0)
            {
                Entered.TrySetResult();
                Release.Wait(TimeSpan.FromSeconds(10));
            }
        }

        public void Dispose() => Release.Dispose();

        private sealed class NullScope : IDisposable
        {
            public static NullScope Instance { get; } = new();
            public void Dispose() { }
        }
    }

    private class HeldNotificationProxy : DispatchProxy
    {
        public TaskCompletionSource SendEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ChallengeSubscriberCalls { get; private set; }
        public int ChallengeAdminCalls { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ISignalRNotificationService.SendToPrefillClientRawAsync) &&
                args?[1] is string eventName && eventName == "CredentialChallenge")
            {
                ChallengeSubscriberCalls++;
                SendEntered.TrySetResult();
                return ReleaseSend.Task;
            }

            if (targetMethod?.Name == nameof(ISignalRNotificationService.NotifyGroupAsync) &&
                args?[1] is string adminEvent && adminEvent == "CredentialChallenge")
            {
                ChallengeAdminCalls++;
            }

            return targetMethod?.ReturnType == typeof(Task) ? Task.CompletedTask : null;
        }
    }

    private sealed class WaitingChallengeDaemonClient : LoginDaemonClientBase
    {
        public override Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null,
            CancellationToken cancellationToken = default) => Task.FromResult<CredentialChallenge?>(null);

        public override Task<CredentialChallenge?> WaitForChallengeAsync(TimeSpan? timeout = null,
            CancellationToken cancellationToken = default) => Task.FromResult<CredentialChallenge?>(
                new CredentialChallenge { ChallengeId = "waiting-challenge", CredentialType = "username" });
    }

    private sealed class SingleChallengeDaemonClient : LoginDaemonClientBase
    {
        public static readonly CredentialChallenge Challenge = new()
        {
            ChallengeId = "chal-pending",
            CredentialType = "username"
        };

        public int StartLoginCallCount { get; private set; }
        public bool NextStartLoginReturnsNull { get; set; }

        public override Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            StartLoginCallCount++;
            if (StartLoginCallCount == 1)
            {
                return Task.FromResult<CredentialChallenge?>(Challenge);
            }
            if (NextStartLoginReturnsNull)
            {
                return Task.FromResult<CredentialChallenge?>(null);
            }
            throw new InvalidOperationException(
                "StartLoginAsync should not be called again while a challenge is pending (resume expected).");
        }

        // Without a question of its own the daemon has nothing to hand to a Log in that goes on waiting for one.
        public override Task<CredentialChallenge?> WaitForChallengeAsync(TimeSpan? timeout = null,
            CancellationToken cancellationToken = default) => Task.FromResult<CredentialChallenge?>(null);

        public override Task<DaemonStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "not-logged-in" });
    }

    /// <summary>
    /// Asks a new name question with its own end time for each login command, over both ways a question arrives, and
    /// records the sign-in commands in the order they came.
    /// </summary>
    private sealed class NewQuestionDaemonClient(TimeProvider clock) : LoginDaemonClientBase
    {
        public static readonly TimeSpan QuestionLifetime = TimeSpan.FromMinutes(5);

        private int _questions;

        public List<string> Commands { get; } = [];

        /// <summary>Hands a question to the session, as the daemon's event does.</summary>
        public Func<CredentialChallenge, Task> Asked { get; set; } = _ => Task.CompletedTask;

        /// <summary>When set, a login command waits on this before its question goes out.</summary>
        public TaskCompletionSource? HoldQuestion { get; set; }

        public TaskCompletionSource QuestionHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Commands.Add("login");
            if (HoldQuestion is { } hold)
            {
                QuestionHeld.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await hold.Task.WaitAsync(cancellationToken);
            }
            var question = new CredentialChallenge
            {
                ChallengeId = $"question-{++_questions}",
                CredentialType = "username",
                ExpiresAt = clock.GetUtcNow().UtcDateTime + QuestionLifetime
            };
            await Asked(question);
            return question;
        }

        public override Task<DaemonStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "awaiting-login" });

        public override Task CancelLoginAsync(CancellationToken cancellationToken = default)
        {
            Commands.Add("cancel-login");
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Scenario: returns a fresh, distinct challenge on every call - used to prove a NEW daemon login is
    /// issued once the pending-challenge cache has been cleared (cancel-login).
    /// </summary>
    internal sealed class MultiCallChallengeDaemonClient : LoginDaemonClientBase
    {
        public int StartLoginCallCount { get; private set; }

        public override Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            StartLoginCallCount++;
            return Task.FromResult<CredentialChallenge?>(new CredentialChallenge
            {
                ChallengeId = $"chal-{StartLoginCallCount}",
                CredentialType = "username"
            });
        }
    }

    /// <summary>
    /// Scenario: returns a single real challenge, but the daemon-side cancel command itself throws -
    /// simulating a socket error or unresponsive daemon during <c>CancelLoginAsync</c>'s round-trip.
    /// <see cref="MultiCallChallengeDaemonClient.StartLoginCallCount"/>-style counting distinguishes a
    /// resumed cached challenge (count stays 1) from a fresh daemon login being issued (count reaches 2).
    /// </summary>
    internal sealed class ThrowingCancelDaemonClient : LoginDaemonClientBase
    {
        public int StartLoginCallCount { get; private set; }
        public int CancelLoginCallCount { get; private set; }
        public bool HoldCancelLogin { get; set; }
        public TaskCompletionSource CancelEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCancel { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            StartLoginCallCount++;
            return Task.FromResult<CredentialChallenge?>(new CredentialChallenge
            {
                ChallengeId = $"chal-{StartLoginCallCount}",
                CredentialType = "username"
            });
        }

        public override async Task CancelLoginAsync(CancellationToken cancellationToken = default)
        {
            CancelLoginCallCount++;
            CancelEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            if (HoldCancelLogin) await ReleaseCancel.Task.WaitAsync(cancellationToken);
            throw new InvalidOperationException("Simulated daemon cancel-login round-trip failure.");
        }
    }

    /// <summary>
    /// Scenario: a Steam-shaped three-step login (username -> password -> 2fa -> logged-in).
    /// <see cref="AttachDaemon"/> wires this fake to the same
    /// <see cref="TestableSteamDaemonService.InvokeOnCredentialChallengeAsync"/> seam production uses
    /// (<c>daemonClient.OnCredentialChallenge += ...</c> at session-creation time), so
    /// <see cref="ProvideCredentialAsync"/> can dispatch each follow-on challenge exactly the way the
    /// real socket event loop would - proving the manager-side cache tracks whichever challenge the
    /// daemon most recently emitted, not just the first one of the attempt.
    /// </summary>
    private sealed class MultiStepLoginDaemonClient : LoginDaemonClientBase
    {
        private static readonly string[] Steps = { "username", "password", "2fa" };
        private TestableSteamDaemonService? _daemon;
        private DaemonSession? _session;
        private int _stepIndex;

        public int StartLoginCallCount { get; private set; }
        public bool LoggedIn { get; private set; }

        public void AttachDaemon(TestableSteamDaemonService daemon, DaemonSession session)
        {
            _daemon = daemon;
            _session = session;
        }

        public override Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            StartLoginCallCount++;
            return Task.FromResult<CredentialChallenge?>(MakeChallenge(_stepIndex));
        }

        public override async Task ProvideCredentialAsync(CredentialChallenge challenge, string credential, CancellationToken cancellationToken = default)
        {
            _stepIndex++;
            if (_stepIndex < Steps.Length)
            {
                // Simulate the daemon's async follow-on challenge dispatch (the real
                // IDaemonClient.OnCredentialChallenge event) synchronously so the test can assert
                // immediately after ProvideCredentialAsync returns.
                await _daemon!.InvokeOnCredentialChallengeAsync(_session!, MakeChallenge(_stepIndex));
            }
            else
            {
                LoggedIn = true;
            }
        }

        public override Task<DaemonStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = LoggedIn ? "logged-in" : "awaiting-login" });

        private static CredentialChallenge MakeChallenge(int stepIndex) => new()
        {
            ChallengeId = $"chal-{Steps[stepIndex]}",
            CredentialType = Steps[stepIndex]
        };
    }
}
