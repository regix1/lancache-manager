using LancacheManager.Controllers;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The persistent challenge read during a Steam phone wait the browser already confirmed: it answers the wait while
/// the sign-in still runs, never while a cancel ends it, and the confirm a reloaded page sends for it again never
/// reaches the daemon a second time.
/// </summary>
public class PersistentPhoneWaitReloadTests
{
    private const string SessionId = "session-A";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReadDuringACancelOfAConfirmedPhoneWaitDoesNotAnswerTheWaitAsync(bool cancelStarting)
    {
        var (controller, daemon, _) = PersistentLoginSessionPinningTests.CreateControllerWithActiveSession(SessionId);
        var session = daemon.GetSession(SessionId)!;
        await ConfirmPhoneWaitAsync(controller, daemon, session);
        Assert.Equal("device-confirmation",
            (await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId)).CredentialType);

        if (cancelStarting)
            session.LoginCanceling = true;
        else
            session.LoginCancelTask = Task.FromResult(true);

        Assert.IsType<NoContentResult>((await controller.GetChallengeAsync(PrefillPlatform.Steam, sessionId: SessionId)).Result);
    }

    [Fact]
    public async Task AConfirmOfTheReadBackPhoneWaitSendsNothingToTheDaemonAsync()
    {
        var (controller, daemon, client) = PersistentLoginSessionPinningTests.CreateControllerWithActiveSession(SessionId);
        var session = daemon.GetSession(SessionId)!;
        await ConfirmPhoneWaitAsync(controller, daemon, session);

        var answer = await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId);
        Assert.Equal("phone-wait", answer.ChallengeId);
        Assert.Equal(session.LoginAttempt, answer.LoginAttempt);
        Assert.Equal(SessionId, answer.SessionId);

        Assert.IsType<OkObjectResult>(
            (await PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, answer, "confirm")).Result);
        Assert.Equal(1, client.InvokedMethods.Count(name => name == nameof(IDaemonClient.ProvideCredentialAsync)));
    }

    [Fact]
    public async Task AfterACodeBesideThePhoneWaitTheReadAnswersTheWaitAndARepeatCodeStillReachesTheDaemonAsync()
    {
        var (controller, daemon, client) = PersistentLoginSessionPinningTests.CreateControllerWithActiveSession(SessionId);
        var session = daemon.GetSession(SessionId)!;
        session.Capabilities = new DaemonStatus
        {
            ProtocolVersion = 2,
            DaemonInstanceId = Guid.NewGuid().ToString(),
            MaxConcurrentRuns = 1,
            MaxConcurrentRequests = 1,
            Features = ["phoneApprovalCode"],
            ActiveOperations = [],
            RecentOperations = []
        };
        await ConfirmPhoneWaitAsync(controller, daemon, session);

        await daemon.InvokeOnCredentialChallengeAsync(session, new CredentialChallenge
        {
            ChallengeId = "code-ask",
            CredentialType = "2fa",
            ServerPublicKey = "k",
            ExpiresAt = DateTime.UtcNow.AddMinutes(2)
        });
        var codeAsk = await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId);
        Assert.True(codeAsk.DuringPhoneApproval);
        Assert.IsType<OkObjectResult>(
            (await PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, codeAsk, "12345")).Result);
        Assert.Equal(2, client.InvokedMethods.Count(name => name == nameof(IDaemonClient.ProvideCredentialAsync)));

        var wait = await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId);
        Assert.Equal("device-confirmation", wait.CredentialType);
        Assert.Equal("code-ask", wait.ChallengeId);

        Assert.IsType<OkObjectResult>(
            (await PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, wait, "confirm")).Result);
        Assert.Equal(2, client.InvokedMethods.Count(name => name == nameof(IDaemonClient.ProvideCredentialAsync)));

        Assert.IsType<OkObjectResult>(
            (await PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, codeAsk, "12345")).Result);
        Assert.Equal(3, client.InvokedMethods.Count(name => name == nameof(IDaemonClient.ProvideCredentialAsync)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConfirmWhoseSendTimedOutGoesOutAgainOnceAndThenNotAgainAsync(bool daemonTookTheFirstSend)
    {
        var (controller, daemon, client) = PersistentLoginSessionPinningTests.CreateControllerWithActiveSession(SessionId);
        var session = daemon.GetSession(SessionId)!;
        var sent = new List<CredentialChallenge>();
        client.ProvideCredential = challenge =>
        {
            sent.Add(challenge);
            if (sent.Count == 1)
                return Task.FromException(new TimeoutException("No reply from the daemon"));
            // A daemon that took the first send has dropped the challenge and refuses it again.
            return daemonTookTheFirstSend
                ? Task.FromException(new DaemonCredentialRejectedException("No matching login challenge is pending"))
                : Task.CompletedTask;
        };
        await daemon.InvokeOnCredentialChallengeAsync(session, new CredentialChallenge
        {
            ChallengeId = "phone-wait",
            CredentialType = "device-confirmation",
            ServerPublicKey = "k",
            ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        });
        var shown = await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId);
        await Assert.ThrowsAsync<TimeoutException>(
            () => PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, shown, "confirm"));

        var wait = await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId);
        Assert.Equal("k", wait.ServerPublicKey);
        Assert.IsType<OkObjectResult>(
            (await PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, wait, "confirm")).Result);
        Assert.Equal(2, sent.Count);

        var afterDelivery = await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId);
        Assert.Equal("device-confirmation", afterDelivery.CredentialType);
        Assert.Equal(string.Empty, afterDelivery.ServerPublicKey);
        Assert.IsType<OkObjectResult>(
            (await PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, afterDelivery, "confirm")).Result);
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task AFirstConfirmTheDaemonRefusesStillAnswersConflictAsync()
    {
        var (controller, daemon, client) = PersistentLoginSessionPinningTests.CreateControllerWithActiveSession(SessionId);
        var session = daemon.GetSession(SessionId)!;
        var sent = 0;
        client.ProvideCredential = _ =>
        {
            sent++;
            return Task.FromException(new DaemonCredentialRejectedException("No matching login challenge is pending"));
        };
        await daemon.InvokeOnCredentialChallengeAsync(session, new CredentialChallenge
        {
            ChallengeId = "phone-wait",
            CredentialType = "device-confirmation",
            ServerPublicKey = "k",
            ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        });
        var shown = await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId);
        Assert.IsType<ConflictObjectResult>(
            (await PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, shown, "confirm")).Result);

        var wait = await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId);
        Assert.Equal(string.Empty, wait.ServerPublicKey);
        Assert.IsType<OkObjectResult>(
            (await PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, wait, "confirm")).Result);
        Assert.Equal(1, sent);
    }

    private static async Task ConfirmPhoneWaitAsync(
        PersistentPrefillController controller, PersistentLoginSessionPinningTests.TestableSteamDaemonService daemon,
        DaemonSession session)
    {
        await daemon.InvokeOnCredentialChallengeAsync(session, new CredentialChallenge
        {
            ChallengeId = "phone-wait",
            CredentialType = "device-confirmation",
            ServerPublicKey = "k",
            ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        });
        var shown = await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId);
        Assert.IsType<OkObjectResult>(
            (await PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, shown, "confirm")).Result);
        Assert.Equal(DaemonAuthState.DeviceConfirmationRequired, session.AuthState);
    }
}
