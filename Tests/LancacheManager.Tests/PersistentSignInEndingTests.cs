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
        DispatchedSendDropped,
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
            if (ending is LogInEnding.SendDropped or LogInEnding.DispatchedSendDropped)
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

            var start = ending == LogInEnding.SendDropped
                ? daemon.StartLoginAsync(session.Id)
                : daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid());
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
                LogInEnding.SendDropped or LogInEnding.DispatchedSendDropped => ended is not null,
                LogInEnding.ChallengeWaitFailed => scripted!.WaitForChallengeCallCount > 0 && ended is IOException,
                LogInEnding.StatusReadFailed or LogInEnding.SecondStatusReadFailed => readsWhileLoggingIn >= failingRead && ended is IOException,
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
