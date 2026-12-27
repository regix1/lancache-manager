using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;

namespace LancacheManager.Tests;

public sealed class UnacknowledgedEndedLoginCancelTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(null, true, true)]
    [InlineData(null, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    public async Task AnUnacknowledgedCancelOfAnEndedLoginCancelsBeforeTheNextLogInUnlessIdleAsync(
        bool? isLoggingIn, bool statusMissing, bool expectsPreemptiveCancel)
    {
        var tracker = new UnifiedOperationTracker(
            null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<UnifiedOperationTracker>.Instance);
        IDaemonClient clientProxy = DispatchProxy.Create<IDaemonClient, PersistentLoginSessionPinningTests.RecordingDaemonClientProxy>();
        var client = (PersistentLoginSessionPinningTests.RecordingDaemonClientProxy)(object)clientProxy;
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(clientProxy, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        DaemonTestMethods.ApplyStatusPushes(daemon, session);

        client.HoldLoginResult = true;
        Task<CredentialChallenge?> firstLogin = daemon.StartPersistentLoginAsync(
            session.Id, TimeSpan.FromSeconds(30), () => { }, Guid.NewGuid());
        await client.LoginResultEntered.Task.WaitAsync(Bound);
        long attempt = session.LoginAttempt;
        await client.EmitStatusAsync(new DaemonStatus
        {
            Status = "awaiting-login",
            ErrorCode = "login-failed",
            Message = "Login failed: Credentials rejected."
        });
        client.ReleaseLoginResult.SetResult();
        Assert.Null(await firstLogin.WaitAsync(Bound));
        // Wait for the abandoned login's cleanup cancel to complete and release LoginLock before flipping AcknowledgeLoginCancel.
        await session.LoginLock.WaitAsync(Bound);
        session.LoginLock.Release();
        Assert.False(session.LoginCancelUnconfirmed);
        Assert.False(session.LoginLeftRunning);
        Assert.Null(session.PendingLoginChallenge);
        Assert.Equal(OperationStatus.Failed, session.LastLoginEnding?.Status);

        client.HoldLoginResult = false;
        client.AcknowledgeLoginCancel = false;
        client.StatusRead = () => Task.FromResult<DaemonStatus?>(
            statusMissing ? null : new DaemonStatus { Status = "awaiting-login", IsLoggingIn = isLoggingIn });

        Assert.True(await daemon.CancelLoginAsync(session.Id, loginAttempt: attempt).WaitAsync(Bound));
        Assert.False(session.LoginLeftRunning);
        Assert.Equal(expectsPreemptiveCancel, session.LoginCancelUnconfirmed);
        // Repeating Cancel must not turn into a refused cancel.
        Assert.True(await daemon.CancelLoginAsync(session.Id, loginAttempt: attempt).WaitAsync(Bound));

        client.InvokedMethods.Clear();
        client.AcknowledgeLoginCancel = true;
        client.StatusRead = () => Task.FromResult<DaemonStatus?>(
            new DaemonStatus { Status = "awaiting-login", IsLoggingIn = false });
        client.LoginChallenge = PersistentLoginSessionPinningTests.NewChallenge("next-chal", "username");

        CredentialChallenge? next = await daemon.StartPersistentLoginAsync(
            session.Id, TimeSpan.FromSeconds(30), () => { }, Guid.NewGuid()).WaitAsync(Bound);

        Assert.Equal("next-chal", next?.ChallengeId);
        int cancelIndex = client.InvokedMethods.IndexOf(nameof(IDaemonClient.CancelLoginWithOutcomeAsync));
        int loginIndex = client.InvokedMethods.IndexOf(nameof(IDaemonClient.StartLoginWithDispatchAsync));
        Assert.True(loginIndex >= 0);
        if (expectsPreemptiveCancel)
        {
            Assert.True(cancelIndex >= 0 && cancelIndex < loginIndex,
                $"Expected cancel-login before login, got: {string.Join(", ", client.InvokedMethods)}");
            Assert.False(session.LoginCancelUnconfirmed);
        }
        else
        {
            Assert.Equal(-1, cancelIndex);
        }
    }

    [Fact]
    public async Task AnUnacknowledgedCancelWhoseStatusReadsLoggedInLeavesNoPendingCancelAsync()
    {
        var tracker = new UnifiedOperationTracker(
            null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<UnifiedOperationTracker>.Instance);
        IDaemonClient clientProxy = DispatchProxy.Create<IDaemonClient, PersistentLoginSessionPinningTests.RecordingDaemonClientProxy>();
        var client = (PersistentLoginSessionPinningTests.RecordingDaemonClientProxy)(object)clientProxy;
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(clientProxy, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        DaemonTestMethods.ApplyStatusPushes(daemon, session);

        client.HoldLoginResult = true;
        Task<CredentialChallenge?> firstLogin = daemon.StartPersistentLoginAsync(
            session.Id, TimeSpan.FromSeconds(30), () => { }, Guid.NewGuid());
        await client.LoginResultEntered.Task.WaitAsync(Bound);
        long attempt = session.LoginAttempt;
        await client.EmitStatusAsync(new DaemonStatus
        {
            Status = "awaiting-login",
            ErrorCode = "login-failed",
            Message = "Login failed: Credentials rejected."
        });
        client.ReleaseLoginResult.SetResult();
        Assert.Null(await firstLogin.WaitAsync(Bound));
        await session.LoginLock.WaitAsync(Bound);
        session.LoginLock.Release();
        Assert.False(session.LoginCancelUnconfirmed);

        client.AcknowledgeLoginCancel = false;
        client.StatusRead = () => Task.FromResult<DaemonStatus?>(
            new DaemonStatus { Status = "logged-in", IsLoggingIn = null });

        Assert.True(await daemon.CancelLoginAsync(session.Id, loginAttempt: attempt).WaitAsync(Bound));
        Assert.False(session.LoginCancelUnconfirmed);
        Assert.False(session.LoginLeftRunning);
    }
}
