using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// Proves that a credential challenge received for a
/// session (the same event that populates <see cref="DaemonSession.PendingLoginChallenge"/> - see
/// PersistentLoginChallengeResumeTests.cs) is also pushed to the group of the role Admin, and
/// to the main admin's group alone for the main admin's own session. This is what lets the persistent-container config modal -
/// which never calls <c>SubscribeToSessionAsync</c>, unlike the mapping-flow live login - receive
/// the challenge instantly instead of waiting on the REST challenge poll.
/// </summary>
public class PersistentLoginChallengePushTests
{
    [Theory]
    [InlineData(false, DownloadHub.AdminRoleGroup)]
    [InlineData(true, DownloadHub.MainAdminGroup)]
    public async Task OnCredentialChallengeAsync_PushesChallengeToDownloadHub(bool ownedByMainAdmin, string group)
    {
        var (daemon, session) = TestableSteamDaemonService.CreateSessionWithClient(
            DispatchProxy.Create<IDaemonClient, NullReturningProxy>(),
            notifications: DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationsProxy>());
        var recorder = (RecordingNotificationsProxy)daemon.Notifications;
        session.OwnedByMainAdmin = ownedByMainAdmin;

        var challenge = new CredentialChallenge
        {
            ChallengeId = "chal-push-1",
            CredentialType = "username"
        };

        await daemon.InvokeOnCredentialChallengeAsync(session, challenge);

        var pushed = Assert.Single(recorder.AdminCalls);
        Assert.Equal(group, pushed.Group);
        Assert.Equal(SignalREvents.CredentialChallenge, pushed.EventName);
        Assert.Equal(session.Id, pushed.SessionId);
        Assert.Equal("chal-push-1", pushed.ChallengeId);
    }

    [Fact]
    public async Task OnCredentialChallengeAsync_StillBroadcastsToSubscribedConnections()
    {
        // The pre-existing per-connection broadcast (used by the mapping-flow live login, which
        // DOES call SubscribeToSessionAsync) must keep working unchanged alongside the new hub
        // mirror - this is an additive push, not a replacement.
        var (daemon, session) = TestableSteamDaemonService.CreateSessionWithClient(
            DispatchProxy.Create<IDaemonClient, NullReturningProxy>(),
            notifications: DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationsProxy>());
        var recorder = (RecordingNotificationsProxy)daemon.Notifications;
        session.SubscribedConnections.Add("conn-1");

        var challenge = new CredentialChallenge { ChallengeId = "chal-push-2", CredentialType = "password" };

        await daemon.InvokeOnCredentialChallengeAsync(session, challenge);

        var rawSend = Assert.Single(recorder.RawClientSends);
        Assert.Equal("conn-1", rawSend.ConnectionId);
        Assert.Equal(SignalREvents.CredentialChallenge, rawSend.EventName);
        // Both delivery paths fire for the same challenge.
        Assert.Single(recorder.AdminCalls);
    }

    // The Xbox container names why it asks with a new code. The pages get that reason with the pushed question, and again
    // when they read the question after a reload.
    [Theory]
    [InlineData(""", "reasonCode": "account-refused" """, "account-refused")]
    [InlineData(""", "reasonCode": "something-newer" """, "something-newer")]
    [InlineData("", null)]
    public async Task AnXboxCodeReachesThePagesWithTheReasonTheContainerSentAsync(string reasonField, string? reason)
    {
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationsProxy>();
        var recorder = (RecordingNotificationsProxy)(object)notifications;
        using SocketDaemonClient client = DaemonTestMethods.NewSocketClient();
        (_, DaemonSession session) = TestableSteamDaemonService.CreateSessionWithClient(client);
        session.Platform = nameof(PrefillPlatform.Xbox);
        session.AuthState = DaemonAuthState.LoggingIn;
        using var daemon = new TestXboxDaemon(
            PrefillLoginRunTests.NewDeps(notifications: notifications), new RecordingContainerGateway());
        daemon.InjectSession(session);
        client.OnCredentialChallenge += challenge =>
            DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "OnCredentialChallengeAsync", session, challenge);

        client.ProcessMessage(
            """{"type":"credential-challenge","data":{"challengeId":"new-code","credentialType":"device-code","userCode":"WXYZ-9876","expiresAt":"2099-01-01T00:00:00Z" """
            + reasonField + "}}");
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => recorder.AdminCalls.Count > 0);

        HubCall pushed = Assert.Single(recorder.AdminCalls);
        Assert.Equal(SignalREvents.XboxCredentialChallenge, pushed.EventName);
        Assert.Equal("new-code", pushed.ChallengeId);
        Assert.Equal(reason, pushed.ReasonCode);
        (CredentialChallenge? reread, _) = await daemon.ReadLoginChallengeAsync(session, session.LoginAttempt);
        Assert.Equal("new-code", reread?.ChallengeId);
        Assert.Equal(reason, JsonSerializer.SerializeToElement(reread).GetProperty("reasonCode").GetString());
    }

    private sealed record HubCall(string Group, string EventName, string SessionId, string ChallengeId, string? ReasonCode);

    private sealed record RawClientSend(string ConnectionId, string EventName);

    /// <summary>
    /// Records calls to NotifyGroupAsync (the mirror this test proves fires) and
    /// SendToPrefillClientRawAsync (the pre-existing per-connection broadcast), reading the
    /// sessionId/challenge fields off the anonymous payload by reflection (mirrors the `stage`
    /// property pattern in ScheduledPrefillAnonymousRunPathTests.RecordingNotificationsProxy).
    /// </summary>
    private class RecordingNotificationsProxy : DispatchProxy
    {
        public List<HubCall> AdminCalls { get; } = new();
        public List<RawClientSend> RawClientSends { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ISignalRNotificationService.NotifyGroupAsync) && args is { Length: >= 3 })
            {
                var eventName = args[1] as string ?? string.Empty;
                object? body = args[2];
                var sessionId = body?.GetType().GetProperty("sessionId")?.GetValue(body) as string ?? string.Empty;
                var challenge = body?.GetType().GetProperty("challenge")?.GetValue(body) as CredentialChallenge;
                AdminCalls.Add(new HubCall(args[0] as string ?? string.Empty, eventName, sessionId, challenge?.ChallengeId ?? string.Empty, challenge?.ReasonCode));
            }
            else if (targetMethod?.Name == nameof(ISignalRNotificationService.SendToPrefillClientRawAsync) && args is { Length: >= 2 })
            {
                var connectionId = args[0] as string ?? string.Empty;
                var eventName = args[1] as string ?? string.Empty;
                RawClientSends.Add(new RawClientSend(connectionId, eventName));
            }

            return DefaultReturnValue(targetMethod);
        }
    }

    private static object? DefaultReturnValue(MethodInfo? targetMethod)
    {
        var returnType = targetMethod?.ReturnType;

        if (returnType is null || returnType == typeof(void))
        {
            return null;
        }

        if (returnType == typeof(Task))
        {
            return Task.CompletedTask;
        }

        if (returnType.IsValueType && Nullable.GetUnderlyingType(returnType) is null)
        {
            return Activator.CreateInstance(returnType);
        }

        return null;
    }
}
