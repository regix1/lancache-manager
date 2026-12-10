using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // A container's automatic sign-in whose login command cannot reach the daemon (its socket is down) made no sign-in.
    // The cancel that follows cannot reach the daemon either, yet the session must end signed out, settled and still
    // usable, with the Steam retry after a drop keeping its next try, instead of being marked for replacement.
    [Fact]
    public async Task AnAutomaticSignInWhoseLoginAndCancelBothFailToSendEndsSignedOutAsync()
    {
        var client = new ScriptedLoginDaemonClient();
        using var s = await StartSignedInSteamAsync(client);
        client.LoginSendFailure = new IOException("The daemon socket is down.");
        client.CancelAcknowledged = false;
        var timers = s.Clock.ActiveTimerCount;

        await s.RaiseDropAsync();
        var retry = s.Session.SignInAgainAfterDrop;
        Assert.NotNull(retry);
        await s.Clock.WaitForActiveTimersAsync(timers + 1);

        // The first try's login send fails. The retry either schedules its next try or ends.
        s.Clock.Advance(SignInAgainFirstWait);
        await Task.WhenAny(retry!, s.Clock.WaitForActiveTimersAsync(timers + 1));
        Assert.Equal(s.StartsBeforeDrop + 1, client.StartLoginCallCount);

        Assert.True(
            s.Session.Status == DaemonSessionStatus.Active && s.Session.ErrorMessage is null
                && s.Session.AuthState == DaemonAuthState.NotAuthenticated && s.Session.LoginSettled,
            $"a sign-in whose login never reached the daemon ended {s.Session.Status} with error '{s.Session.ErrorMessage}', "
                + $"{s.Session.AuthState} and settled {s.Session.LoginSettled}, so the container is marked for replacement");
        Assert.False(retry!.IsCompleted,
            "the retry after the drop ended when one try's login send failed, so the container stays signed out until a person signs in");
    }

    // On Xbox the same send failure has no sign-in running at the daemon to wait for, so the try ends at once instead
    // of holding LoggingIn and the login lock through the 2-minute wait for the daemon's outcome. The clock is never
    // advanced, so only a try that skips that wait ends.
    [Fact]
    public async Task AnXboxAutomaticSignInWhoseLoginFailsToSendEndsWithoutWaitingForAnOutcomeAsync()
    {
        var instance = Guid.NewGuid().ToString("D");
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        var client = new ScriptedLoginDaemonClient
        {
            LoginSendFailure = new IOException("The daemon socket is down."),
            CancelAcknowledged = false
        };
        // Reads before the login answer; once the socket is down a read fails, which the client reports as null.
        client.StatusHandler = _ => Task.FromResult<DaemonStatus?>(client.StartLoginCallCount > 0 ? null : XboxSignedOut(instance));
        var (daemon, _, session) = await StartXboxSigningInAsync(client, clock: clock);
        using var ownedDaemon = daemon;
        var attempt = daemon.LastHeadlessSelfAuthAttempt!;

        Assert.True(await Task.WhenAny(attempt, Task.Delay(TestTimeout)) == attempt,
            $"an Xbox sign-in whose login never reached the daemon still waits for an outcome, reading {session.AuthState} "
                + "and holding the login lock, so a person's Log in waits up to 2 minutes");
        Assert.True(
            session.Status == DaemonSessionStatus.Active && session.ErrorMessage is null
                && session.AuthState == DaemonAuthState.NotAuthenticated && session.LoginSettled,
            $"an Xbox sign-in whose login never reached the daemon ended {session.Status} with error '{session.ErrorMessage}', "
                + $"{session.AuthState} and settled {session.LoginSettled}");
        Assert.Equal(1, session.LoginLock.CurrentCount);
    }
}
