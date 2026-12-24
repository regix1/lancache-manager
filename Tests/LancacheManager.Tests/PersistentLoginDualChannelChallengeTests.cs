using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// Proves the fix for Bug #3 - the manager
/// serving the same login <c>password</c> challenge to the frontend TWICE.
///
/// The daemon delivers each credential challenge over TWO channels: the return value of
/// <c>WaitForChallengeAsync</c> AND the <c>OnCredentialChallenge</c> event
/// (<c>OnCredentialChallengeAsync</c>). Once the caller answers the challenge,
/// <c>ProvideCredentialAsync</c> clears <see cref="DaemonSession.PendingLoginChallenge"/> and records the
/// answered id in <see cref="DaemonSession.LastConsumedLoginChallengeId"/>. Before the fix, a late
/// duplicate of that SAME challenge arriving over the event channel re-cached the now-consumed challenge,
/// so the next read of the prompt replayed it - the doubled <c>challenge:password</c> that stalls
/// the login before device-confirmation.
///
/// PRE-FIX BEHAVIOR (verified by temporarily removing the LastConsumedLoginChallengeId guard in
/// <c>OnCredentialChallengeAsync</c> and re-running
/// <see cref="OnCredentialChallengeAsync_StaleReDeliveryOfConsumedChallenge_NotReCachedOrBroadcast"/>): the
/// stale event unconditionally set <c>PendingLoginChallenge = challenge</c> and broadcast it, so the
/// assertions that the cache stays null and nothing is broadcast both fail.
/// </summary>
public class PersistentLoginDualChannelChallengeTests
{
    private const string PasswordChallengeId = "chal-password";
    private const string DeviceConfirmationChallengeId = "chal-device-confirmation";

    /// <summary>
    /// The race repro: after the password credential is provided (cache cleared,
    /// LastConsumedLoginChallengeId = password's id), the daemon's OTHER delivery channel fires
    /// OnCredentialChallenge for the SAME password challenge. It must be dropped as a stale re-delivery -
    /// NOT re-cached (so a read of the prompt cannot re-serve it) and NOT broadcast, and it must not
    /// regress AuthState back to the consumed step.
    /// </summary>
    [Fact]
    public async Task OnCredentialChallengeAsync_StaleReDeliveryOfConsumedChallenge_NotReCachedOrBroadcast()
    {
        var (daemon, session) = TestableSteamDaemonService.CreateSessionWithClient(
            DispatchProxy.Create<IDaemonClient, NullReturningProxy>(),
            notifications: DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationsProxy>());
        var recorder = (RecordingNotificationsProxy)daemon.Notifications;

        var passwordChallenge = new CredentialChallenge
        {
            ChallengeId = PasswordChallengeId,
            CredentialType = "password"
        };

        // The poller served this challenge from the cache; the caller now answers it.
        session.PendingLoginChallenge = passwordChallenge;
        session.AuthState = DaemonAuthState.PasswordRequired;

        await daemon.ProvideCredentialAsync(session.Id, passwordChallenge, "pass1", CancellationToken.None);

        // Consuming the credential clears the cache and records the just-consumed id.
        Assert.Null(session.PendingLoginChallenge);
        Assert.Equal(PasswordChallengeId, session.LastConsumedLoginChallengeId);

        // Simulate the daemon having advanced the auth state (the real, genuinely-new device-confirmation
        // challenge would arrive over the other channel first). The stale password re-delivery below must
        // not regress this.
        session.AuthState = DaemonAuthState.DeviceConfirmationRequired;

        // The SECOND delivery channel fires the SAME password challenge id AFTER it was consumed.
        await daemon.InvokeOnCredentialChallengeAsync(session, new CredentialChallenge
        {
            ChallengeId = PasswordChallengeId,
            CredentialType = "password"
        });

        // Dropped: cache stays empty (a read of the prompt would NOT re-serve the stale password),
        // nothing was broadcast, and AuthState was not regressed to PasswordRequired.
        Assert.Null(session.PendingLoginChallenge);
        Assert.Empty(recorder.AdminCalls);
        Assert.Empty(recorder.RawClientSends);
        Assert.Equal(DaemonAuthState.DeviceConfirmationRequired, session.AuthState);
    }

    /// <summary>
    /// Companion proving the guard is specific to the immediate re-delivery, not a blanket block: after the
    /// password is consumed, a genuinely NEW follow-on challenge (device-confirmation, DIFFERENT id) must
    /// still be cached and broadcast so the login can advance.
    /// </summary>
    [Fact]
    public async Task OnCredentialChallengeAsync_NewFollowOnChallengeAfterConsumedPassword_CachedAndBroadcast()
    {
        var (daemon, session) = TestableSteamDaemonService.CreateSessionWithClient(
            DispatchProxy.Create<IDaemonClient, NullReturningProxy>(),
            notifications: DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationsProxy>());
        var recorder = (RecordingNotificationsProxy)daemon.Notifications;
        session.SubscribedConnections.Add("conn-1");

        var passwordChallenge = new CredentialChallenge
        {
            ChallengeId = PasswordChallengeId,
            CredentialType = "password"
        };
        session.PendingLoginChallenge = passwordChallenge;
        session.AuthState = DaemonAuthState.PasswordRequired;

        await daemon.ProvideCredentialAsync(session.Id, passwordChallenge, "pass1", CancellationToken.None);
        Assert.Null(session.PendingLoginChallenge);
        Assert.Equal(PasswordChallengeId, session.LastConsumedLoginChallengeId);

        var deviceConfirmation = new CredentialChallenge
        {
            ChallengeId = DeviceConfirmationChallengeId,
            CredentialType = "device-confirmation"
        };

        await daemon.InvokeOnCredentialChallengeAsync(session, deviceConfirmation);

        // A different id is a real follow-on: cached, auth state advanced, and broadcast over both paths.
        Assert.Same(deviceConfirmation, session.PendingLoginChallenge);
        Assert.Equal(DaemonAuthState.DeviceConfirmationRequired, session.AuthState);

        var pushed = Assert.Single(recorder.AdminCalls);
        Assert.Equal(SignalREvents.CredentialChallenge, pushed.EventName);
        Assert.Equal(DeviceConfirmationChallengeId, pushed.ChallengeId);

        var rawSend = Assert.Single(recorder.RawClientSends);
        Assert.Equal("conn-1", rawSend.ConnectionId);
        Assert.Equal(SignalREvents.CredentialChallenge, rawSend.EventName);
    }

    /// <summary>
    /// A fresh login attempt clears the just-consumed marker so it can never suppress a legitimate future
    /// challenge that (in a later attempt) could reuse an id - proving the reset side of the invariant.
    /// </summary>
    [Fact]
    public async Task ProvideCredentialAsync_ThenFreshStartLogin_ClearsLastConsumedMarker()
    {
        var client = new SingleChallengeDaemonClient();
        var (daemon, session) = TestableSteamDaemonService.CreateSessionWithClient(
            client,
            notifications: DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationsProxy>());

        var passwordChallenge = new CredentialChallenge
        {
            ChallengeId = PasswordChallengeId,
            CredentialType = "password"
        };
        session.PendingLoginChallenge = passwordChallenge;

        await daemon.ProvideCredentialAsync(session.Id, passwordChallenge, "pass1", CancellationToken.None);
        Assert.Equal(PasswordChallengeId, session.LastConsumedLoginChallengeId);

        // A brand-new attempt (no pending challenge, not authenticated) must reset the marker.
        session.AuthState = DaemonAuthState.NotAuthenticated;
        await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Null(session.LastConsumedLoginChallengeId);
    }

    /// <summary>
    /// A session's sign-in challenge and auth state reach only that session's own subscribed connection
    /// and the account holders' copy; a second session's subscriber, and every other browser, gets none.
    /// </summary>
    [Fact]
    public async Task SessionEventsReachOnlyTheirOwnConnectionsAndAccountHolders()
    {
        var (daemon, sessionA) = TestableSteamDaemonService.CreateSessionWithClient(
            DispatchProxy.Create<IDaemonClient, NullReturningProxy>(),
            notifications: DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationsProxy>());
        var recorder = (RecordingNotificationsProxy)daemon.Notifications;
        sessionA.SubscribedConnections.Add("conn-A");
        var sessionB = new DaemonSession
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            UserId = Guid.NewGuid(),
            Status = DaemonSessionStatus.Active,
            AuthState = DaemonAuthState.NotAuthenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(1),
            Client = (IDaemonClient)DispatchProxy.Create<IDaemonClient, NullReturningProxy>()
        };
        sessionB.SubscribedConnections.Add("conn-B");
        daemon.InjectSession(sessionB);

        await daemon.InvokeOnCredentialChallengeAsync(sessionA, new CredentialChallenge
        {
            ChallengeId = "chal-device-code",
            CredentialType = "device-code"
        });
        sessionA.AuthState = DaemonAuthState.Authenticated;
        await daemon.InvokeNotifyAuthStateChangeAsync(sessionA);

        Assert.NotEmpty(recorder.Invocations);
        Assert.All(recorder.Invocations, call => Assert.True(
            call.Method == nameof(ISignalRNotificationService.SendToPrefillClientRawAsync) && call.Args[0] as string == "conn-A"
                || call.Method == nameof(ISignalRNotificationService.NotifyAdminAsync),
            $"{call.Method}({call.Args.FirstOrDefault()})"));
        Assert.DoesNotContain(recorder.Invocations, call => call.Args.Contains("conn-B"));
        Assert.Contains(recorder.RawClientSends, send => send.ConnectionId == "conn-A" && send.EventName == SignalREvents.CredentialChallenge);
        Assert.Contains(recorder.RawClientSends, send => send.ConnectionId == "conn-A" && send.EventName == SignalREvents.AuthStateChanged);
        Assert.Single(recorder.AdminCalls, call => call.EventName == SignalREvents.CredentialChallenge);
        Assert.Contains(recorder.AdminCalls, call => call.EventName == SignalREvents.AuthStateChanged);
    }

    /// <summary>
    /// Returns a real challenge exactly once from StartLoginAsync - lets the reset test issue a fresh
    /// daemon login after the earlier challenge was consumed.
    /// </summary>
    private sealed class SingleChallengeDaemonClient : LoginDaemonClientBase
    {
        public override Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => Task.FromResult<CredentialChallenge?>(new CredentialChallenge
            {
                ChallengeId = "chal-fresh-username",
                CredentialType = "username"
            });

        public override Task ProvideCredentialAsync(CredentialChallenge challenge, string credential, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed record HubCall(string EventName, string SessionId, string ChallengeId);

    private sealed record RawClientSend(string ConnectionId, string EventName);

    /// <summary>
    /// Records every call (the shared <see cref="RecordingNotificationProxy.Invocations"/>), plus
    /// NotifyAdminAsync (the account holders' copy) and SendToPrefillClientRawAsync (the per-connection
    /// broadcast) so a test can assert whether a challenge was broadcast and to whom (mirrors the
    /// recorder in PersistentLoginChallengePushTests.cs).
    /// </summary>
    private class RecordingNotificationsProxy : RecordingNotificationProxy
    {
        public List<HubCall> AdminCalls { get; } = new();
        public List<RawClientSend> RawClientSends { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ISignalRNotificationService.NotifyAdminAsync) && args is { Length: >= 2 })
            {
                var eventName = args[0] as string ?? string.Empty;
                var data = args[1];
                var sessionId = data?.GetType().GetProperty("sessionId")?.GetValue(data) as string ?? string.Empty;
                var challenge = data?.GetType().GetProperty("challenge")?.GetValue(data) as CredentialChallenge;
                AdminCalls.Add(new HubCall(eventName, sessionId, challenge?.ChallengeId ?? string.Empty));
            }
            else if (targetMethod?.Name == nameof(ISignalRNotificationService.SendToPrefillClientRawAsync) && args is { Length: >= 2 })
            {
                var connectionId = args[0] as string ?? string.Empty;
                var eventName = args[1] as string ?? string.Empty;
                RawClientSends.Add(new RawClientSend(connectionId, eventName));
            }

            return base.Invoke(targetMethod, args);
        }
    }
}
