using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A person's Log in on a persistent container that ends before the daemon answers it must leave the session in a
/// finished state: not LoggingIn, with no sign-in card still running, and settled as it was before the Log in. A
/// persistent container's pending image update waits while the session is unsettled.
/// </summary>
public sealed class PersistentLogInUnfinishedEndTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    /// <summary>The steps of a Log in at which the browser's request for it goes away.</summary>
    private enum RequestAbort
    {
        BeforeTheLoginIsSent,
        DuringTheChallengeWait,
        DuringTheFirstStatusRead,
        DuringTheSecondStatusRead
    }

    // The browser closes while its Log in runs. Nobody canceled the sign-in, and this daemon never answers it, the same
    // daemon a Log in that ends without its answer meets, so nothing later moves the session on.
    [Fact]
    public async Task ALogInWhoseRequestGoesAwayLeavesLoggingInAndEndsItsCardAsync()
    {
        var aborts = Enum.GetValues<RequestAbort>();
        Assert.NotEmpty(aborts);
        var broken = new List<string>();
        foreach (var abort in aborts)
        {
            var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
            var (daemon, session) = PrefillLoginRunTests.CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
            using var request = new CancellationTokenSource();
            var client = new ScriptedLoginDaemonClient
            {
                NeverAuthenticates = true,
                HoldStartLogin = abort == RequestAbort.BeforeTheLoginIsSent
            };
            if (abort == RequestAbort.DuringTheChallengeWait)
                client.ChallengeWaitFailure = new OperationCanceledException(request.Token);
            var abortingRead = abort switch
            {
                RequestAbort.DuringTheFirstStatusRead => 1,
                RequestAbort.DuringTheSecondStatusRead => 2,
                _ => 0
            };
            var readsAfterLogin = 0;
            client.StatusHandler = cancellationToken =>
            {
                if (client.StartLoginCallCount > 0 && ++readsAfterLogin == abortingRead)
                    request.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult<DaemonStatus?>(
                    new DaemonStatus { Type = "status", Status = "awaiting-login", Timestamp = DateTime.UtcNow });
            };
            session.Client = client;

            var start = daemon.StartPersistentLoginAsync(session.Id, null, () =>
            {
                // The login reached the daemon; the request goes away while the Log in waits for a challenge.
                if (abort == RequestAbort.DuringTheChallengeWait)
                    request.Cancel();
            }, Guid.NewGuid(), cancellationToken: request.Token);
            if (abort == RequestAbort.BeforeTheLoginIsSent)
            {
                await client.StartLoginEntered.Task.WaitAsync(Bound);
                await request.CancelAsync();
            }
            var ended = await Record.ExceptionAsync(() => start.WaitAsync(Bound));
            if (ended is TimeoutException)
            {
                broken.Add($"{abort}: the Log in did not end within {Bound.TotalSeconds} s");
                continue;
            }

            if (ended is not OperationCanceledException)
                broken.Add($"{abort}: the Log in ended with {ended?.GetType().Name} instead of the request's cancel, so this ending was not reached");
            if (session.AuthState == DaemonAuthState.LoggingIn)
                broken.Add($"{abort}: the session still reads LoggingIn after the request for its Log in went away");
            if (tracker.GetActiveOperations(OperationType.PrefillLogin).Any())
                broken.Add($"{abort}: the sign-in card is still running after the request for its Log in went away");
            if (!session.LoginSettled)
                broken.Add($"{abort}: the session stays unsettled, so a pending image update waits for a sign-in nobody is making");
        }

        Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
    }

    // A signed-in session whose daemon asks for the sign-in again, and whose next login command then fails before it
    // reaches the daemon, ends signed out with no sign-in running. It was settled before the Log in, so it ends settled.
    [Fact]
    public async Task ASignedInLogInWhoseSecondLoginFailsToSendEndsSettledAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = PrefillLoginRunTests.CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        session.AuthState = DaemonAuthState.Authenticated;
        Assert.True(session.LoginSettled);
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.HoldChallengeDispatch = true;

        var start = daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid());
        // The first login reaches the daemon, which asks for the sign-in again; then the socket goes down.
        await client.ChallengeDispatchReached.Task.WaitAsync(Bound);
        client.LoginSendFailure = new IOException("The daemon socket is down.");
        client.ReleaseChallengeDispatch.SetResult();
        var ended = await Record.ExceptionAsync(() => start.WaitAsync(Bound));

        Assert.IsType<DaemonCommandException>(ended);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        Assert.False(tracker.GetActiveOperations(OperationType.PrefillLogin).Any());
        Assert.True(session.LoginSettled,
            "a Log in whose second login never reached the daemon left the session unsettled, so a pending image update waits for an auth change that never comes");
    }
}
