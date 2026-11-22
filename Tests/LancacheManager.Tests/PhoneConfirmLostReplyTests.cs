using LancacheManager.Controllers;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// A Steam phone-approval confirm the daemon took but whose reply never came back. The page reads the wait back and
/// confirms it again; the daemon, which already took the first confirm, refuses the second. The person still sees a
/// live phone wait, never a credential error.
/// </summary>
public class PhoneConfirmLostReplyTests
{
    private const string SessionId = "session-A";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AConfirmSentAgainAfterTheDaemonTookTheFirstShowsNoErrorAsync(
        bool resendWhileFirstIsInFlight, bool socketDropped)
    {
        var (controller, daemon, client) = PersistentLoginSessionPinningTests.CreateControllerWithActiveSession(SessionId);
        var session = daemon.GetSession(SessionId)!;
        var firstSendTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstReplyLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        client.ProvideCredential = async _ =>
        {
            // A daemon that took the first confirm has dropped the challenge and refuses every later one.
            if (Interlocked.Increment(ref sends) > 1)
                throw new DaemonCredentialRejectedException("No matching login challenge is pending for this credential");
            firstSendTaken.TrySetResult();
            await firstReplyLost.Task;
            throw socketDropped
                ? new IOException("The daemon socket closed before its reply")
                : new TimeoutException("No reply from the daemon");
        };
        await daemon.InvokeOnCredentialChallengeAsync(session, new CredentialChallenge
        {
            ChallengeId = "phone-wait",
            CredentialType = "device-confirmation",
            ServerPublicKey = "k",
            ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        });
        var shown = await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId);

        var first = PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, shown, "confirm");
        await firstSendTaken.Task;
        Task<ActionResult<MessageOnlyResponse>> resend;
        if (resendWhileFirstIsInFlight)
        {
            resend = PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, await ReadWaitAsync(controller), "confirm");
            firstReplyLost.SetResult();
            await Record.ExceptionAsync(() => first);
        }
        else
        {
            firstReplyLost.SetResult();
            await Record.ExceptionAsync(() => first);
            resend = PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, await ReadWaitAsync(controller), "confirm");
        }

        var resendAnswer = (await resend).Result;
        Assert.IsNotType<ConflictObjectResult>(resendAnswer);
        Assert.IsType<OkObjectResult>(resendAnswer);

        // The next reconnect reads the wait again and confirms it once more: still no error.
        var laterAnswer = (await PersistentLoginSessionPinningTests.ProvideAsync(
            controller, SessionId, await ReadWaitAsync(controller), "confirm")).Result;
        Assert.IsNotType<ConflictObjectResult>(laterAnswer);
        Assert.IsType<OkObjectResult>(laterAnswer);
    }

    private static async Task<CredentialChallenge> ReadWaitAsync(PersistentPrefillController controller)
    {
        var wait = await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId);
        Assert.Equal("device-confirmation", wait.CredentialType);
        Assert.Equal("phone-wait", wait.ChallengeId);
        return wait;
    }
}
