using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.DaemonClientConnectionLifecycleTests;

namespace LancacheManager.Tests;

/// <summary>
/// A person's Log in on a persistent container, or a Log out, that ends without the daemon's answer must leave the
/// session in a finished state: not LoggingIn, with no sign-in card still running, and settled exactly as it was
/// unless the daemon said otherwise. A persistent container's pending image update waits while the session is
/// unsettled, and the page shows LoggingIn for as long as the session reads it.
/// </summary>
public sealed class PersistentSignInEndingTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    /// <summary>The ways a Log in ends after the session moved to LoggingIn without the daemon's answer.</summary>
    private enum LogInEnding
    {
        SendDropped,
        ChallengeWaitFailed,
        StatusReadFailed,
        SecondStatusReadFailed,
        NoAnswer
    }

    [Fact]
    public async Task EveryLogInThatEndsWithoutTheDaemonsAnswerLeavesLoggingInAndEndsItsCardAsync()
    {
        var endings = Enum.GetValues<LogInEnding>();
        Assert.NotEmpty(endings);
        var broken = new List<string>();
        foreach (var ending in endings)
        {
            var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
            var (daemon, session) = PrefillLoginRunTests.CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
            ScriptedDaemon? socket = null;
            ScriptedLoginDaemonClient? scripted = null;
            var readsWhileLoggingIn = 0;
            var failingRead = ending switch
            {
                LogInEnding.StatusReadFailed => 1,
                LogInEnding.SecondStatusReadFailed => 2,
                _ => 0
            };
            if (ending == LogInEnding.SendDropped)
            {
                // The daemon goes away once the login command reaches it, before it answers.
                socket = new ScriptedDaemon(type =>
                {
                    if (type == "login")
                        socket!.Drop();
                    return new Reply(true);
                });
                session.Client = socket.Client;
            }
            else
            {
                scripted = new ScriptedLoginDaemonClient { NeverAuthenticates = true };
                if (ending == LogInEnding.ChallengeWaitFailed)
                    scripted.ChallengeWaitFailure = new IOException("The daemon closed the connection.");
                scripted.StatusHandler = _ =>
                    session.AuthState == DaemonAuthState.LoggingIn && ++readsWhileLoggingIn == failingRead
                        ? Task.FromException<DaemonStatus?>(new IOException("The daemon closed the connection."))
                        : Task.FromResult<DaemonStatus?>(new DaemonStatus { Type = "status", Status = "awaiting-login", Timestamp = DateTime.UtcNow });
                session.Client = scripted;
            }

            Task<CredentialChallenge?> start = daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid());
            // The browser shows that the sign-in step failed; what is checked is the session the server keeps.
            var ended = await Record.ExceptionAsync(() => start.WaitAsync(Bound));
            socket?.Dispose();
            if (ended is TimeoutException)
            {
                broken.Add($"{ending}: the Log in did not end within {Bound.TotalSeconds} s");
                continue;
            }

            var loginSent = scripted is null
                ? socket!.Commands.Contains("login")
                : scripted.StartLoginCallCount == 1;
            if (!loginSent)
                broken.Add($"{ending}: the Log in never sent its login command, so this ending was not reached");
            // Each ending proves its own fault fired, so a fault that stops being injected does not pass as a second no-answer.
            var faultFired = ending switch
            {
                LogInEnding.SendDropped => ended is not null,
                LogInEnding.ChallengeWaitFailed => scripted!.WaitForChallengeCallCount > 0 && ended is DaemonCommandException,
                LogInEnding.StatusReadFailed or LogInEnding.SecondStatusReadFailed => readsWhileLoggingIn >= failingRead && ended is DaemonCommandException,
                _ => ended is null
            };
            if (!faultFired)
                broken.Add($"{ending}: the Log in ended with {(ended is null ? "no exception" : ended.GetType().Name)}, so its injected fault did not end it");
            if (session.AuthState == DaemonAuthState.LoggingIn)
                broken.Add($"{ending}: the session still reads LoggingIn after the Log in ended");
            if (tracker.GetActiveOperations(OperationType.PrefillLogin).Any())
                broken.Add($"{ending}: the sign-in card is still running after the Log in ended");
            if (!session.LoginSettled)
                broken.Add($"{ending}: the session stays unsettled, so a pending image update waits for a sign-in nobody is making");
        }

        Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
    }

    [Fact]
    public async Task EveryLogInNobodyCanceledEndsFailedWithItsReasonAsync()
    {
        const string timedOut = "prefill.persistent.loginTimedOut";
        const string connectionLost = "errors.prefill.requestFailed";
        var endings = new (string Name, ScriptedLoginDaemonClient Client, string ExpectedKey)[]
        {
            ("the daemon never answered", new ScriptedLoginDaemonClient { NeverAuthenticates = true }, timedOut),
            ("the challenge wait lost the connection", new ScriptedLoginDaemonClient
            {
                NeverAuthenticates = true,
                ChallengeWaitFailure = new IOException("The daemon closed the connection.")
            }, connectionLost),
            ("the login could not be sent", new ScriptedLoginDaemonClient
            {
                LoginSendFailure = new IOException("The daemon socket is down.")
            }, connectionLost),
            ("the connect got no answer", new ScriptedLoginDaemonClient
            {
                LoginSendFailure = new OperationCanceledException("The daemon did not answer auth in time.", new TimeoutException())
            }, timedOut)
        };
        var broken = new List<string>();
        foreach ((string name, ScriptedLoginDaemonClient client, string expectedKey) in endings)
        {
            var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
            (TestableSteamDaemonService daemon, DaemonSession session) = PrefillLoginRunTests.CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
            session.Client = client;

            await Record.ExceptionAsync(() =>
                daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid()).WaitAsync(Bound));

            Assert.Equal(1, client.StartLoginCallCount);
            PrefillLoginEnding? ending = session.LastLoginEnding;
            if (ending?.LoginAttempt != session.LoginAttempt || ending.Status != OperationStatus.Failed || ending.StageKey != expectedKey)
                broken.Add($"{name}: the sign-in ended {ending?.Status} with {ending?.StageKey} instead of Failed with {expectedKey}");
            if (session.LastLoginFailureKey != expectedKey)
                broken.Add($"{name}: the session keeps the reason {session.LastLoginFailureKey} instead of {expectedKey}");
            if (tracker.GetActiveOperations(OperationType.PrefillLogin).Any())
                broken.Add($"{name}: the sign-in card is still running");
        }

        var statusTimeoutTracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService statusTimeoutDaemon, DaemonSession statusTimeoutSession) =
            PrefillLoginRunTests.CreateSessionWithClient(statusTimeoutTracker, Guid.NewGuid(), isPersistent: true);
        var statusTimeoutClient = new ScriptedLoginDaemonClient { NeverAuthenticates = true };
        statusTimeoutClient.StatusHandler = _ =>
            statusTimeoutSession.AuthState == DaemonAuthState.LoggingIn
                ? Task.FromException<DaemonStatus?>(new OperationCanceledException("The daemon did not answer status in time.", new TimeoutException()))
                : Task.FromResult<DaemonStatus?>(new DaemonStatus { Type = "status", Status = "awaiting-login", Timestamp = DateTime.UtcNow });
        statusTimeoutSession.Client = statusTimeoutClient;

        await Record.ExceptionAsync(() =>
            statusTimeoutDaemon.StartPersistentLoginAsync(statusTimeoutSession.Id, null, () => { }, Guid.NewGuid()).WaitAsync(Bound));

        Assert.Equal(1, statusTimeoutClient.StartLoginCallCount);
        PrefillLoginEnding? statusTimeoutEnding = statusTimeoutSession.LastLoginEnding;
        if (statusTimeoutEnding?.LoginAttempt != statusTimeoutSession.LoginAttempt
            || statusTimeoutEnding.Status != OperationStatus.Failed
            || statusTimeoutEnding.StageKey != timedOut)
            broken.Add($"the status read timed out: the sign-in ended {statusTimeoutEnding?.Status} with {statusTimeoutEnding?.StageKey} instead of Failed with {timedOut}");
        if (statusTimeoutSession.LastLoginFailureKey != timedOut)
            broken.Add($"the status read timed out: the session keeps the reason {statusTimeoutSession.LastLoginFailureKey} instead of {timedOut}");
        if (statusTimeoutSession.AuthState == DaemonAuthState.LoggingIn)
            broken.Add("the status read timed out: the session still reads LoggingIn");
        if (statusTimeoutTracker.GetActiveOperations(OperationType.PrefillLogin).Any())
            broken.Add("the status read timed out: the sign-in card is still running");

        Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
    }

    // A non-timeout cancel before dispatch (such as shutdown or session cancel) is not classified as a login timeout.
    [Fact]
    public async Task ANonTimeoutCancelBeforeDispatchRecordsNoFailureAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) =
            PrefillLoginRunTests.CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        var client = new ScriptedLoginDaemonClient
        {
            LoginSendFailure = new OperationCanceledException("The session shut down before sending login.")
        };
        session.Client = client;

        await Record.ExceptionAsync(() =>
            daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid()).WaitAsync(Bound));

        Assert.Null(session.LastLoginFailureKey);
        Assert.Null(session.LastLoginFailureMessage);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
    }

    // The cancel waits for the login to be sent. When that send then fails, the person's cancel is still what ended it.
    [Fact]
    public async Task ACancelBeforeAFailedSendStaysCanceledAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) = PrefillLoginRunTests.CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        var client = new ScriptedLoginDaemonClient
        {
            HoldStartLogin = true,
            LoginSendFailure = new IOException("The daemon socket is down.")
        };
        session.Client = client;

        Task<CredentialChallenge?> start = daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid());
        await client.StartLoginEntered.Task.WaitAsync(Bound);
        Task<bool> cancel = daemon.CancelLoginAsync(session.Id);
        client.ReleaseStartLogin.SetResult();
        await Record.ExceptionAsync(() => start.WaitAsync(Bound));
        await cancel.WaitAsync(Bound);

        Assert.Equal(OperationStatus.Canceled, session.LastLoginEnding?.Status);
        Assert.Null(session.LastLoginFailureMessage);
    }

    [Fact]
    public async Task AFailedLogOutOfAnUnsettledSessionLeavesItUnsettledAsync()
    {
        var failures = new (string Name, TestDaemonClientBase Client)[]
        {
            ("the daemon refused the logout", new ScriptedLogoutDaemonClient(succeeds: false)),
            ("the daemon refused the logout before its sign-in finished", new PreLoginRejectionDaemonClient()),
            ("the logout command failed to send", new ThrowingLogoutDaemonClient())
        };
        var broken = new List<string>();
        foreach (var (name, client) in failures)
        {
            var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
            var (daemon, session) = PrefillLoginRunTests.CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
            session.Client = client;
            // A reconnect to a container that is not signed in leaves the session unsettled until the daemon says
            // its sign-in state (PrefillDaemonServiceBase.SessionLifecycle.cs).
            session.LoginSettled = false;

            var result = await daemon.LogoutPersistentSessionAsync(session.Id, CancellationToken.None);

            Assert.False(result.LoggedOut);
            if (session.LoginSettled)
                broken.Add($"{name}: the failed Log out settled the session, so a pending image update may replace the container before the daemon said its sign-in state");
        }

        Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
    }
}
