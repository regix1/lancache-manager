using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // A sign-in whose account name cannot be saved (the database refuses the write) is still announced: the page is
    // told the container signed in. Otherwise no later status repeats the change, because memory already says signed in.
    [Fact]
    public async Task ASignInWhoseAccountNameWriteFailsIsStillAnnouncedAsync()
    {
        var failing = new FailingRowSave(entry => entry.Property(row => row.AccountUsername).IsModified);
        var recorder = DispatchProxy.Create<ISignalRNotificationService, EventRecordingNotificationsProxy>();
        var client = new ScriptedLoginDaemonClient();
        using var s = await StartSignedInSteamAsync(client, interceptors: [failing], notifications: recorder);
        await s.Client.RaiseStatusAsync(LogOffStatus(s.Instance));
        Assert.Equal(DaemonAuthState.NotAuthenticated, s.Session.AuthState);
        failing.Armed = true;
        int announced = ((EventRecordingNotificationsProxy)(object)recorder).EventNames
            .Count(name => name == SignalREvents.AuthStateChanged);

        DaemonStatus signedIn = SteamStatus(s.Instance, signedIn: true);
        signedIn.AccountDisplayName = "account-" + Guid.NewGuid().ToString("N");
        await s.Client.RaiseStatusAsync(signedIn);

        Assert.True(
            ((EventRecordingNotificationsProxy)(object)recorder).EventNames.Count(name => name == SignalREvents.AuthStateChanged) > announced,
            "the daemon reported signed in, the database refused the account name, and the page was never told the "
            + "container signed in");
    }
}
