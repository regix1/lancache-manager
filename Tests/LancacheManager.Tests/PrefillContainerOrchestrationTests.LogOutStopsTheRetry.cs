using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // Logging an always-on Steam container out ends the sign-in retry a dropped connection started, whether the retry
    // waits for its first try, is making a try, or waits after a try Steam did not answer.
    [Theory]
    [InlineData("before the first try")]
    [InlineData("during a try")]
    [InlineData("after a try")]
    public async Task ALogOutEndsTheSignInRetryAsync(string logOut)
    {
        var client = new ScriptedLoginDaemonClient();
        var logger = new CapturingLogger<SteamDaemonService>();
        using var s = await StartSignedInSteamAsync(client, logger);
        client.NeverAuthenticates = true;
        var timers = s.Clock.ActiveTimerCount;
        await s.RaiseDropAsync();
        var retry = s.Session.SignInAgainAfterDrop;
        Assert.NotNull(retry);
        await s.Clock.WaitForActiveTimersAsync(timers + 1);
        if (logOut != "before the first try")
        {
            client.HoldStartLogin = logOut == "during a try";
            s.Clock.Advance(SignInAgainFirstWait);
            await WaitUntilAsync(() => client.StartLoginCallCount == s.StartsBeforeDrop + 1);
            if (logOut == "after a try") await s.Clock.WaitForActiveTimersAsync(timers + 1);
        }
        Assert.False(retry.IsCompleted);

        // The daemon forgets the account, so it reads signed out with no drop code from here on.
        client.StatusHandler = _ => Task.FromResult<DaemonStatus?>(LogOffStatus(s.Instance));
        Assert.True((await s.Daemon.LogoutPersistentSessionAsync(s.Session.Id).WaitAsync(TestTimeout)).LoggedOut);
        var startsAtLogOut = client.StartLoginCallCount;
        var linesAtLogOut = logger.Entries.Count;
        client.ReleaseStartLogin.TrySetResult();

        // Every wait between two tries has passed, so a retry that goes on makes its next try now.
        if (logOut != "during a try") s.Clock.Advance(TimeSpan.FromMinutes(30));
        await Task.WhenAny(retry, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.True(retry.IsCompleted,
            $"log out {logOut}: the sign-in retry went on after the log-out and logged: "
                + string.Join(" | ", logger.Entries.Skip(linesAtLogOut).Select(entry => entry.Message)));
        Assert.Equal(startsAtLogOut, client.StartLoginCallCount);
    }
}
