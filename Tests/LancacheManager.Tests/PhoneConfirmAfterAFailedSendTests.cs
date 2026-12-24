using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// A Steam phone-approval confirm whose first send never reaches the daemon (a dropped socket). The browser reads the
/// challenge again when its hub comes back and confirms that wait once more; the daemon still waits for its confirm, so
/// that second confirm has to reach it, with the wait's key, or approving on the phone does nothing.
/// </summary>
public class PhoneConfirmAfterAFailedSendTests
{
    private const string SessionId = "session-A";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConfirmSentAgainAfterItsFirstSendFailedReachesTheDaemonAsync(bool readWhileTheFirstSendIsOpen)
    {
        var (controller, daemon, client) = PersistentLoginSessionPinningTests.CreateControllerWithActiveSession(SessionId);
        var session = daemon.GetSession(SessionId)!;
        var sent = new List<CredentialChallenge>();
        var firstSendOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ProvideCredential = challenge =>
        {
            sent.Add(challenge);
            if (sent.Count > 1)
                return Task.CompletedTask;
            firstSendOpen.SetResult();
            return firstSend.Task;
        };

        await daemon.InvokeOnCredentialChallengeAsync(session, new CredentialChallenge
        {
            ChallengeId = "phone-wait",
            CredentialType = "device-confirmation",
            ServerPublicKey = "k",
            ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        });
        var shown = await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId);

        var confirm = PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, shown, "confirm");
        await firstSendOpen.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var readDuringTheSend = readWhileTheFirstSendIsOpen
            ? await controller.GetChallengeAsync(PrefillPlatform.Steam, sessionId: SessionId)
            : null;
        firstSend.SetException(new IOException("Not connected to daemon"));
        await Assert.ThrowsAsync<DaemonCommandException>(() => confirm);
        Assert.Equal(DaemonAuthState.DeviceConfirmationRequired, session.AuthState);

        var reread = readDuringTheSend ?? await controller.GetChallengeAsync(PrefillPlatform.Steam, sessionId: SessionId);
        Assert.True(reread.Result is OkObjectResult { Value: CredentialChallenge },
            $"the reread after the failed confirm answered {reread.Result?.GetType().Name}, so the page has no phone wait to confirm again");
        var wait = (CredentialChallenge)((OkObjectResult)reread.Result!).Value!;

        var resend = await PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, wait, "confirm");

        Assert.True(sent.Count == 2,
            $"the confirm sent again answered {resend.Result?.GetType().Name} \"Credential sent\" but the daemon got {sent.Count} " +
            "confirm(s), so it still waits and approving on the phone does nothing");
        Assert.Equal("phone-wait", sent[1].ChallengeId);
        Assert.True(sent[1].ServerPublicKey == "k",
            $"the confirm sent again carries server key '{sent[1].ServerPublicKey}', not the phone wait's 'k', so the daemon client cannot encrypt it");
        Assert.IsType<OkObjectResult>(resend.Result);
    }
}
