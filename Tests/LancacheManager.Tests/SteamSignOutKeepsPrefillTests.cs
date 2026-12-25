using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A person on the Prefill page signs in to Steam with an account of their own. Log Out on the Steam card signs out the
/// card's account only, so that person's prefill goes on. The reset that signs everyone out still ends it.
/// </summary>
public sealed class SteamSignOutKeepsPrefillTests
{
    [Fact]
    public async Task LogOutOnTheSteamCard_LeavesAPrefillSignedInWithItsOwnAccountRunningAsync()
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();
        (TestableSteamDaemonService daemon, DaemonSession session) = TestableSteamDaemonService.CreateSessionWithClient(
            DispatchProxy.Create<IDaemonClient, NullReturningProxy>(), isPersistent: false);
        session.AuthState = DaemonAuthState.Authenticated;
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(daemon)
            .BuildServiceProvider();
        CacheScanGateHarness.SetField(fixture.Service, "_scopeFactory", services.GetRequiredService<IServiceScopeFactory>());

        await fixture.Service.LogoutAsync(new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true))
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(fixture.Service.IsSteamAuthenticated);
        Assert.True(session.Status == DaemonSessionStatus.Active && daemon.GetAllSessions().Contains(session),
            $"Log Out on the Steam card ended a prefill session that is signed in with its own Steam account (status {session.Status})");

        await fixture.Service.ClearAllSteamAuthAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(session.Status == DaemonSessionStatus.Canceled && !daemon.GetAllSessions().Contains(session),
            $"The reset that signs everyone out of Steam left a prefill session running (status {session.Status})");
    }

    /// <summary>A page reads the status when the event arrives, so the sign-out has to be over by then.</summary>
    [Fact]
    public async Task LogOutOnTheSteamCard_IsOverWhenItsStatusEventArrivesAsync()
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var recorder = (RecordingNotificationProxy)(object)notifications;
        CacheScanGateHarness.SetField(fixture.Service, "_notifications", notifications);
        var owner = new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true);
        IntegrationAccess? atSend = null;
        recorder.OnInvoked = (_, args) =>
        {
            if ((string?)args[0] == "SteamAuthStatusChanged") atSend = fixture.Storage.GetIntegrationAccess(owner);
        };

        await fixture.Service.LogoutAsync(owner).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.NotNull(atSend);
        Assert.Null(atSend.OwnershipReason);
        Assert.True(atSend.CanSignIn);
    }
}
