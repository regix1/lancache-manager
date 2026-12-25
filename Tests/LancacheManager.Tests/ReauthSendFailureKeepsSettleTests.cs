using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A Log in on a signed-in session whose status could not be read asks the daemon again without moving to LoggingIn.
/// When that login cannot be sent, the session keeps the sign-in state and the settle it had before the Log in: a
/// pending image update waits only for a session the daemon has not yet told its sign-in state.
/// </summary>
public sealed class ReauthSendFailureKeepsSettleTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task ALogInOnASignedInSessionWhoseSendFailsKeepsItsEarlierSettleAsync(bool settledBefore, bool persistentRoute)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = PrefillLoginRunTests.CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        session.Client = new ScriptedLoginDaemonClient { LoginSendFailure = new IOException("The daemon socket is down.") };
        session.AuthState = DaemonAuthState.Authenticated;
        session.LoginSettled = settledBefore;

        var start = persistentRoute
            ? daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid())
            : daemon.StartLoginAsync(session.Id);
        await Assert.ThrowsAsync<DaemonCommandException>(() => start.WaitAsync(TimeSpan.FromSeconds(60)));

        Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);
        Assert.Equal(settledBefore, session.LoginSettled);
    }
}
