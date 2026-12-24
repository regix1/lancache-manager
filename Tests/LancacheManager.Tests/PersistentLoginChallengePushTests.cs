using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// Proves that a credential challenge received for a
/// session (the same event that populates <see cref="DaemonSession.PendingLoginChallenge"/> - see
/// PersistentLoginChallengeResumeTests.cs) is also pushed to the account holders via
/// <c>NotifyAdminAsync</c>, mirroring the existing AuthStateChanged mirror in
/// <c>NotifyAuthStateChangeAsync</c>. This is what lets the persistent-container config modal -
/// which never calls <c>SubscribeToSessionAsync</c>, unlike the mapping-flow live login - receive
/// the challenge instantly instead of waiting on the REST challenge poll.
/// </summary>
public class PersistentLoginChallengePushTests
{
    [Fact]
    public async Task OnCredentialChallengeAsync_PushesChallengeToDownloadHub()
    {
        var (daemon, session) = TestableSteamDaemonService.CreateSessionWithClient(
            DispatchProxy.Create<IDaemonClient, NullReturningProxy>(),
            notifications: DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationsProxy>());
        var recorder = (RecordingNotificationsProxy)daemon.Notifications;

        var challenge = new CredentialChallenge
        {
            ChallengeId = "chal-push-1",
            CredentialType = "username"
        };

        await daemon.InvokeOnCredentialChallengeAsync(session, challenge);

        var pushed = Assert.Single(recorder.AdminCalls);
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

    private sealed record HubCall(string EventName, string SessionId, string ChallengeId);

    private sealed record RawClientSend(string ConnectionId, string EventName);

    /// <summary>
    /// Records calls to NotifyAdminAsync (the mirror this test proves fires) and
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
