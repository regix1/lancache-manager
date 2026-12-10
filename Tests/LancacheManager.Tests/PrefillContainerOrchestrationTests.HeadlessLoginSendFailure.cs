using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // A container's automatic sign-in whose login command cannot reach the daemon (its socket is down) made no sign-in,
    // so the session must not stay LoggingIn or unsettled, and the Steam retry after a drop must keep its next try.
    [Fact]
    public async Task AnAutomaticSignInWhoseLoginSendFailsSignsOutAndKeepsRetryingAsync()
    {
        var client = new ScriptedLoginDaemonClient();
        using var s = await StartSignedInSteamAsync(client);
        client.LoginSendFailure = new IOException("The daemon socket is down.");
        var timers = s.Clock.ActiveTimerCount;

        await s.RaiseDropAsync();
        var retry = s.Session.SignInAgainAfterDrop;
        Assert.NotNull(retry);
        await s.Clock.WaitForActiveTimersAsync(timers + 1);

        // The first try's login send fails. The retry either schedules its next try or ends.
        s.Clock.Advance(SignInAgainFirstWait);
        await Task.WhenAny(retry!, s.Clock.WaitForActiveTimersAsync(timers + 1));
        Assert.Equal(s.StartsBeforeDrop + 1, client.StartLoginCallCount);

        Assert.Equal(DaemonAuthState.NotAuthenticated, s.Session.AuthState);
        Assert.True(s.Session.LoginSettled,
            "the session stays unsettled after a sign-in that never reached the daemon, so a pending image update waits");
        Assert.False(retry!.IsCompleted,
            "the retry after the drop ended when one try's login send failed, so the container stays signed out until a person signs in");

        s.Clock.Advance(TimeSpan.FromMinutes(1));
        await s.Clock.WaitForActiveTimersAsync(timers + 1);
        Assert.Equal(s.StartsBeforeDrop + 2, client.StartLoginCallCount);
    }

    // A cancel the app started still runs when the retry's next try begins. The try is refused before it sends a login,
    // so the session stays settled as it was, and a pending image update is not held by a try that never signed in.
    [Fact]
    public async Task AnAutomaticSignInRefusedByARunningCancelLeavesTheSessionSettledAsync()
    {
        var client = new ScriptedLoginDaemonClient();
        using var s = await StartSignedInSteamAsync(client);
        var timers = s.Clock.ActiveTimerCount;

        await s.RaiseDropAsync();
        var retry = s.Session.SignInAgainAfterDrop;
        Assert.NotNull(retry);
        await s.Clock.WaitForActiveTimersAsync(timers + 1);
        Assert.True(s.Session.LoginSettled);
        // A cancel the app made (no person's mark) is still running when the try starts.
        s.Session.LoginCanceling = true;

        s.Clock.Advance(SignInAgainFirstWait);
        await Task.WhenAny(retry!, s.Clock.WaitForActiveTimersAsync(timers + 1));
        s.Session.LoginCanceling = false;

        Assert.Equal(s.StartsBeforeDrop, client.StartLoginCallCount);
        Assert.True(s.Session.LoginSettled,
            "a saved sign-in try that a running cancel refused before it sent anything left the session unsettled");
        Assert.False(retry!.IsCompleted);
    }
}
