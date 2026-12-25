using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Models;
using SteamKit2;

namespace LancacheManager.Tests;

/// <summary>
/// A Steam Guard code typed while Steam waits for the phone approval goes into the live Steam session. When that
/// session's connection drops, the sign-in retries on a new Steam session that waits for a new phone approval and never
/// saw the code. The code's request must not be left waiting on that new session, and a code Steam never saw must not
/// be answered as one Steam refused.
/// </summary>
public sealed class SteamGuardCodeAfterDroppedSessionTests : IDisposable
{
    private const string RefusedCodeKey = "modals.steamAuth.errors.codeRejected";

    private readonly SteamLoginOperationLifetimeTests _lifetime = new();

    /// <summary>
    /// Steam takes the code, then the connection drops before the next poll returns the tokens. The poll waits for a
    /// code send in flight before its failure reaches the retry, so the service always records the code as taken before
    /// it sees the drop, whichever of the two happened first at Steam.
    /// </summary>
    [Fact]
    public async Task ACodeSteamTookIsNotLeftWaitingOnTheSessionThatReplacedTheDroppedOneAsync()
    {
        var (service, caller, phoneSignIn, attemptId) = await StartPhoneWaitAsync();
        var codeSubmit = service.AuthenticateAsync(
            "steam-user", "password", twoFactorCode: "ABCDE", allowMobileConfirmation: false, caller: caller, attemptId: attemptId);

        // The live session reads the code and Steam takes it, as the session's code sender does.
        using (CancellationTokenSource read = new())
        {
            read.CancelAfter(TimeSpan.FromSeconds(10));
            var code = await service.PhoneApprovalCodes!.ReadAsync(read.Token);
            code.Accepted.TrySetResult(true);
        }
        service.PhoneWait.TrySetException(new SteamConnectionLostException("Steam connection dropped during sign-in"));

        // The retried session waits for a new phone tap that never comes during this check.
        SteamKit2Service.AuthenticationResult? codeResult = null;
        var codeFailure = await Record.ExceptionAsync(async () => codeResult = await codeSubmit.WaitAsync(TimeSpan.FromSeconds(15)));
        var retriedSessions = service.Polls - 1;
        var ending = service.GetIntegrationLoginEnding(caller, attemptId);
        service.CancelLogin();
        await Record.ExceptionAsync(() => phoneSignIn.WaitAsync(TimeSpan.FromSeconds(15)));
        await Record.ExceptionAsync(() => codeSubmit.WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.True(codeFailure is null,
            $"the request of a code Steam took was still waiting 15 s after its session dropped, on {retriedSessions} " +
            $"retried session(s) that never saw it: {codeFailure?.GetType().Name}");
        Assert.True(codeResult!.RequiresTwoFactor || ending is not null,
            $"the request of a code Steam took answered {codeResult.Success}/{codeResult.StageKey} after its session " +
            "dropped, neither asking for a new code nor with the sign-in's ending");
    }

    /// <summary>
    /// A code still queued, which no Steam session has read yet, when the connection drops. Steam never saw it, so its
    /// answer asks for a code with its own key, not the refusal of a code Steam saw.
    /// </summary>
    [Fact]
    public async Task ACodeNoSessionSentIsNotAnsweredAsRefusedWhenTheSessionDropsAsync()
    {
        var (service, caller, phoneSignIn, attemptId) = await StartPhoneWaitAsync();
        var codeSubmit = service.AuthenticateAsync(
            "steam-user", "password", twoFactorCode: "ABCDE", allowMobileConfirmation: false, caller: caller, attemptId: attemptId);

        // No session reads the code before the connection drops.
        service.PhoneWait.TrySetException(new SteamConnectionLostException("Steam connection dropped during sign-in"));
        SteamKit2Service.AuthenticationResult? codeResult = null;
        var codeFailure = await Record.ExceptionAsync(async () => codeResult = await codeSubmit.WaitAsync(TimeSpan.FromSeconds(15)));
        service.CancelLogin();
        await Record.ExceptionAsync(() => phoneSignIn.WaitAsync(TimeSpan.FromSeconds(15)));
        await Record.ExceptionAsync(() => codeSubmit.WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.True(codeFailure is null,
            $"the request of a code no session sent did not answer after its session dropped: {codeFailure?.GetType().Name}");
        Assert.True(codeResult!.StageKey != RefusedCodeKey,
            $"a code Steam never saw was answered {codeResult.StageKey}, which tells the person Steam did not accept it");
        Assert.True(codeResult.RequiresTwoFactor && !string.IsNullOrEmpty(codeResult.StageKey),
            $"a code Steam never saw was answered {codeResult.Success}/{codeResult.StageKey}, not a request for the current " +
            "code with its own key");
    }

    /// <summary>
    /// Steam asked for the code it sent by email. Before the person types it, the line drops, or a check of the depots
    /// logs the same client on without an account. The code still goes to the session that asked, on a line that nobody
    /// is logged on to.
    /// </summary>
    [Theory]
    [InlineData("dropped")]
    [InlineData("check")]
    public async Task AnEmailCodeGoesToItsSessionOverANewLineAsync(string between)
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();
        await using var signIn = new SteamGuardCodeResubmitTests.KeptSignIn(fixture, EResult.OK);
        SteamKit2Service.AuthenticationResult question = await signIn.SendPasswordAsync();
        Assert.True(question.RequiresEmailCode, question.StageKey);

        if (between == "dropped")
        {
            // The service fails an open wait for a connection when it learns of the drop, which shows that it has.
            var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            DepotImportTests.Set(fixture.Service, "_connectedTcs", open);
            signIn.First.HangUp();
            await Assert.ThrowsAsync<SteamConnectionLostException>(() => open.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        else
        {
            await signIn.Steam.EnsureSessionAsync();
            Assert.Equal(EAccountType.AnonUser, signIn.Steam.Client.SteamID?.AccountType);
        }
        SteamKit2Service.AuthenticationResult accepted = await signIn.SendCodeAsync("ABCDE");

        Assert.True(accepted.Success, accepted.StageKey);
        Assert.Equal(1, signIn.Auth.Sessions);
        Assert.Equal([("ABCDE", 1ul, EMsg.ServiceMethodCallFromClientNonAuthed)], signIn.Auth.Codes);
        Assert.Equal(2, signIn.First.Connections + signIn.Second.Connections);
    }

    /// <summary>A Steam session answers only through the client that began it, so a new client needs a new session.</summary>
    [Fact]
    public async Task AnEmailCodeAfterAReplacedClientBeginsANewSessionAsync()
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();
        await using var signIn = new SteamGuardCodeResubmitTests.KeptSignIn(fixture, EResult.OK);
        await signIn.SendPasswordAsync();

        SteamClient replacement = SteamSignInRefusalTests.AttachConnectedClient(fixture.Service);
        SteamSignInRefusalTests.SteamAuthListener steam =
            SteamGuardCodeResubmitTests.KeptSignIn.NewAuth(replacement, EResult.InvalidLoginAuthCode);
        replacement.DebugNetworkListener = steam;
        SteamKit2Service.AuthenticationResult refused = await signIn.SendCodeAsync("ABCDE");
        replacement.Disconnect();

        Assert.True(refused.RequiresEmailCode, refused.StageKey);
        Assert.Empty(signIn.Auth.Codes);
        Assert.Equal(1, steam.Sessions);
        Assert.Equal([("ABCDE", 1ul)], steam.Codes.Select(code => (code.Code, code.Session)));
    }

    public void Dispose() => _lifetime.Dispose();

    /// <summary>A sign-in waiting for the phone approval, whose retried sessions wait until the test cancels it.</summary>
    private async Task<(SteamGuardCodeDuringPhoneWaitTests.HeldPhoneApprovalService Service, IntegrationCaller Caller,
        Task<SteamKit2Service.AuthenticationResult> PhoneSignIn, Guid AttemptId)> StartPhoneWaitAsync()
    {
        var service = (SteamGuardCodeDuringPhoneWaitTests.HeldPhoneApprovalService)_lifetime.CreateService(
            SteamLoginOperationLifetimeTests.CreateTracker(),
            serviceType: typeof(SteamGuardCodeDuringPhoneWaitTests.HeldPhoneApprovalService));
        service.PhoneWait = new TaskCompletionSource<SteamKit2Service.CredentialsAuthPollOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.NextSession = new TaskCompletionSource<SteamKit2Service.CredentialsAuthPollOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = new IntegrationCaller(null, null, false);
        var phoneSignIn = service.AuthenticateAsync("steam-user", "password", allowMobileConfirmation: true, caller: caller);
        await SteamLoginOperationLifetimeTests.WaitForActiveSignInAsync(service);
        var attemptId = SteamLoginOperationLifetimeTests.GetPrivateField<IntegrationLogin>(service, "_loginAttempt").AttemptId;
        return (service, caller, phoneSignIn, attemptId);
    }
}
