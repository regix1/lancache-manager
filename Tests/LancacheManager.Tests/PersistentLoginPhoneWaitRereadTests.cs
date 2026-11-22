using System.Globalization;
using System.Text.Json;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// A persistent Steam sign-in that waits on the phone approval. The browser acknowledges the wait's
/// <c>device-confirmation</c> challenge, and the daemon goes on waiting. A daemon without the
/// <c>phoneApprovalCode</c> feature sends nothing more until the phone answers, so when the page is
/// reloaded during that wait, its one read of the challenge is all it has to show the sign-in by.
/// That read has to still answer the phone wait with its deadline, as it did before the ack.
/// </summary>
public class PersistentLoginPhoneWaitRereadTests
{
    private const string SessionId = "session-A";

    [Fact]
    public async Task AReloadAfterThePhoneWaitWasAcknowledgedStillReadsThePhoneWaitAndItsDeadlineAsync()
    {
        var (controller, daemon, _) = PersistentLoginSessionPinningTests.CreateControllerWithActiveSession(SessionId);
        var session = daemon.GetSession(SessionId)!;
        var now = DateTime.UtcNow;
        var deadline = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc).AddMinutes(5);
        await daemon.InvokeOnCredentialChallengeAsync(session, new CredentialChallenge
        {
            ChallengeId = "phone-wait",
            CredentialType = "device-confirmation",
            ServerPublicKey = "k",
            ExpiresAt = deadline
        });

        var shown = await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId);
        Assert.Equal("device-confirmation", shown.CredentialType);

        var ack = await PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, shown, "confirm");
        Assert.IsType<OkObjectResult>(ack.Result);
        Assert.Equal(DaemonAuthState.DeviceConfirmationRequired, session.AuthState);

        var afterReload = await controller.GetChallengeAsync(PrefillPlatform.Steam, sessionId: SessionId);

        if (afterReload.Result is not OkObjectResult { Value: { } answer })
        {
            Assert.Fail(
                $"the reread after the ack answered {afterReload.Result?.GetType().Name}, so the reloaded window shows no " +
                "sign-in running while the daemon still waits on the phone");
            return;
        }
        var body = JsonSerializer.Serialize(answer, answer.GetType(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("\"logged-in\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ended\"", body, StringComparison.Ordinal);
        Assert.True(body.Contains(deadline.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), StringComparison.Ordinal),
            $"the reread after the ack does not carry the phone wait's deadline {deadline:O}: {body}");
    }
}
