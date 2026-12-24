using System.Text.Json;
using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Tests;

/// <summary>
/// During a Steam phone approval the daemon asks for a code too, and only after the phone wait was answered, so no
/// wait holds the client's slot: the ask is queued in the client as well as sent as an event. The person types the
/// code and the page sends it, then reads the prompt. That read must not hand back the ask the code just
/// answered, which the page reads as Steam refusing the code and clears the code box.
/// </summary>
public sealed class CodeAskAnsweredDuringPhoneWaitTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TheReadAfterTheCodeDoesNotHandBackTheCodeAskItAnsweredAsync()
    {
        await using var fixture = await RunFixture.CreateAsync();
        var daemon = (TestableSteamDaemonService)fixture.Daemon;
        var session = fixture.Session;
        fixture.Client.ExtraFeatures = ["phoneApprovalCode"];
        session.Capabilities = fixture.Client.Advertised();
        // The password was answered and the page holds the phone wait.
        session.AuthState = DaemonAuthState.DeviceConfirmationRequired;
        session.LoginExpiresAtUtc = DateTime.UtcNow.AddMinutes(5);
        using var steam = new DaemonClientConnectionLifecycleTests.ScriptedDaemon(
            _ => new DaemonClientConnectionLifecycleTests.Reply(true));
        session.Client = steam.Client;
        var asked = new TaskCompletionSource<CredentialChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
        steam.Client.OnCredentialChallenge += challenge =>
        {
            asked.TrySetResult(challenge);
            return Task.CompletedTask;
        };
        var serverPublicKey = DaemonCodedSignInRefusalTests.SavedLoginChallenge().GetProperty("serverPublicKey").GetString();
        ((DaemonClientBase)steam.Client).ProcessMessage(JsonSerializer.Serialize(new
        {
            type = "credential-challenge",
            data = new { challengeId = "code-ask", credentialType = "2fa", serverPublicKey }
        }));
        var codeAsk = await asked.Task.WaitAsync(Bound);
        // The session's event handler takes the ask, as it does for every challenge the client raises.
        await daemon.InvokeOnCredentialChallengeAsync(session, codeAsk);
        Assert.True(codeAsk.DuringPhoneApproval, "the code ask was not taken as part of the phone wait, so this case proves nothing");

        await daemon.ProvideCredentialAsync(session.Id, codeAsk, "12345").WaitAsync(Bound);
        (CredentialChallenge? read, _) = await daemon.ReadLoginChallengeAsync(session, loginAttempt: null).WaitAsync(Bound);

        string readType = read is null ? "no prompt" : read.CredentialType;
        Assert.True(read?.CredentialType == "device-confirmation",
            $"after the code was sent, the read of the prompt answered {readType} in place of the phone wait");
    }
}
