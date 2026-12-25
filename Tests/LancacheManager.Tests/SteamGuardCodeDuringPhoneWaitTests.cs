using System.Reflection;
using System.Security.Cryptography;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using SteamKit2;
using SteamKit2.Internal;

namespace LancacheManager.Tests;

/// <summary>
/// While Steam waits for the phone approval, the sign-in window also offers a Steam Guard code. The code is typed into
/// the same sign-in attempt that is still waiting, so the server has to take it instead of refusing it, and the phone
/// approval has to keep waiting meanwhile.
/// </summary>
public sealed class SteamGuardCodeDuringPhoneWaitTests : IDisposable
{
    private readonly SteamLoginOperationLifetimeTests _lifetime = new();

    [Fact]
    public async Task ACodeTypedDuringThePhoneWaitIsTakenAndThePhoneWaitKeepsWaitingAsync()
    {
        var service = (HeldPhoneApprovalService)_lifetime.CreateService(
            SteamLoginOperationLifetimeTests.CreateTracker(), serviceType: typeof(HeldPhoneApprovalService));
        service.PhoneWait = new TaskCompletionSource<SteamKit2Service.CredentialsAuthPollOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = new IntegrationCaller(null, null, false);

        var phoneSignIn = service.AuthenticateAsync("steam-user", "password", allowMobileConfirmation: true, caller: caller);
        await SteamLoginOperationLifetimeTests.WaitForActiveSignInAsync(service);
        var attemptId = SteamLoginOperationLifetimeTests.GetPrivateField<IntegrationLogin>(service, "_loginAttempt").AttemptId;

        var codeSubmit = service.AuthenticateAsync(
            "steam-user", "password", twoFactorCode: "ABCDE", allowMobileConfirmation: false, caller: caller, attemptId: attemptId);
        var endingWhileWaiting = service.GetIntegrationLoginEnding(caller, attemptId);
        var arrived = await CodeHandedToTheLivePollAsync(service);

        // Steam's phone window runs out, which keeps the attempt for a code.
        service.PhoneWait.TrySetResult(new SteamKit2Service.CredentialsAuthPollOutcome
        {
            Success = false,
            Result = new SteamKit2Service.AuthenticationResult { Success = false, SessionExpired = true }
        });
        var refusal = await Record.ExceptionAsync(() => codeSubmit.WaitAsync(TimeSpan.FromSeconds(15)));
        await phoneSignIn.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.False(refusal is ApiException,
            $"the Steam Guard code typed during the phone wait was refused with {(refusal as ApiException)?.StageKey}, so it never reaches Steam");
        Assert.True(endingWhileWaiting is null,
            $"submitting the code ended the phone wait ({endingWhileWaiting?.Status}) instead of letting it keep waiting");
        Assert.True(arrived == "ABCDE",
            $"the code typed during the phone wait was not handed to the waiting Steam sign-in (it got [{arrived}])");
    }

    /// <summary>
    /// The phone approves while a code typed during the wait is still on its way to Steam. The code's request belongs to
    /// the same sign-in, so it answers with that sign-in's own outcome, never with a refusal of the attempt. Without a
    /// Steam client the logon after the approval cannot finish here, so the sign-in's outcome is the one it records.
    /// </summary>
    [Fact]
    public async Task ACodeStillUnreadWhenThePhoneApprovesAnswersWithTheSignInsOutcomeAsync()
    {
        var service = (HeldPhoneApprovalService)_lifetime.CreateService(
            SteamLoginOperationLifetimeTests.CreateTracker(), serviceType: typeof(HeldPhoneApprovalService));
        service.PhoneWait = new TaskCompletionSource<SteamKit2Service.CredentialsAuthPollOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = new IntegrationCaller(null, null, false);

        var phoneSignIn = service.AuthenticateAsync("steam-user", "password", allowMobileConfirmation: true, caller: caller);
        await SteamLoginOperationLifetimeTests.WaitForActiveSignInAsync(service);
        var attemptId = SteamLoginOperationLifetimeTests.GetPrivateField<IntegrationLogin>(service, "_loginAttempt").AttemptId;
        var codeSubmit = service.AuthenticateAsync(
            "steam-user", "password", twoFactorCode: "ABCDE", allowMobileConfirmation: false, caller: caller, attemptId: attemptId);

        // Steam reports the phone approval before the live session read the code.
        service.PhoneWait.TrySetResult(new SteamKit2Service.CredentialsAuthPollOutcome
        {
            Success = true,
            AccountName = "steam-user",
            RefreshToken = "refresh-token"
        });
        var phoneResult = await phoneSignIn.WaitAsync(TimeSpan.FromSeconds(15));
        SteamKit2Service.AuthenticationResult? codeResult = null;
        var codeFailure = await Record.ExceptionAsync(async () => codeResult = await codeSubmit.WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.False(codeFailure is ApiException,
            $"the code typed during the phone wait was refused with {(codeFailure as ApiException)?.StageKey} although the phone approved the same sign-in");
        Assert.True(codeFailure is null,
            $"the code request never answered after the phone approved the sign-in: {codeFailure?.GetType().Name}");
        Assert.True(codeResult!.StageKey != "errors.integration.attemptExpired"
                && (codeResult.Success || codeResult.StageKey == phoneResult.StageKey),
            $"the code request answered {codeResult.Success}/{codeResult.StageKey} while the sign-in it belongs to answered " +
            $"{phoneResult.Success}/{phoneResult.StageKey}");
    }

    /// <summary>
    /// A code goes into the live Steam session, then the connection drops and the phone leg starts a new Steam session,
    /// which never saw the code. The code's request must end (asking for a code again, or with the sign-in's ending), not
    /// wait on the new session for an answer that cannot come.
    /// </summary>
    [Fact]
    public async Task ACodeSentIntoASessionThatDroppedDoesNotWaitOnTheNextSessionAsync()
    {
        var service = (HeldPhoneApprovalService)_lifetime.CreateService(
            SteamLoginOperationLifetimeTests.CreateTracker(), serviceType: typeof(HeldPhoneApprovalService));
        service.PhoneWait = new TaskCompletionSource<SteamKit2Service.CredentialsAuthPollOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.NextSession = new TaskCompletionSource<SteamKit2Service.CredentialsAuthPollOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = new IntegrationCaller(null, null, false);

        var phoneSignIn = service.AuthenticateAsync("steam-user", "password", allowMobileConfirmation: true, caller: caller);
        await SteamLoginOperationLifetimeTests.WaitForActiveSignInAsync(service);
        var attemptId = SteamLoginOperationLifetimeTests.GetPrivateField<IntegrationLogin>(service, "_loginAttempt").AttemptId;
        var codeSubmit = service.AuthenticateAsync(
            "steam-user", "password", twoFactorCode: "ABCDE", allowMobileConfirmation: false, caller: caller, attemptId: attemptId);

        // The live session takes the code, then Steam drops the connection; the sign-in retries on a new session.
        await CodeHandedToTheLivePollAsync(service);
        service.PhoneWait.TrySetException(new SteamConnectionLostException("Steam connection dropped during sign-in"));
        SteamKit2Service.AuthenticationResult? codeResult = null;
        var codeFailure = await Record.ExceptionAsync(async () => codeResult = await codeSubmit.WaitAsync(TimeSpan.FromSeconds(20)));
        var newSessions = service.Polls - 1;
        var ending = service.GetIntegrationLoginEnding(caller, attemptId);
        service.CancelLogin();
        await Record.ExceptionAsync(() => phoneSignIn.WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.False(codeFailure is ApiException,
            $"the code typed during the phone wait was refused with {(codeFailure as ApiException)?.StageKey}, so it never reaches Steam");
        Assert.True(codeFailure is null,
            $"the code request was still waiting 20 s after the session it went into dropped ({newSessions} new session(s) started): " +
            codeFailure?.GetType().Name);
        Assert.True(codeResult!.RequiresTwoFactor || ending is not null,
            $"the code request ended with {codeResult.Success}/{codeResult.StageKey}, neither asking for a code again nor with the sign-in's ending");
    }

    /// <summary>
    /// Steam sends nothing for an authenticator code, so each request with one begins a Steam session of its own.
    /// </summary>
    [Fact]
    public async Task AnAuthenticatorCodeBeginsItsOwnSessionAsync()
    {
        using RSA rsa = RSA.Create(2048);
        using var fixture = new SteamSessionPolicyTests.Fixture();
        SteamClient client = SteamSignInRefusalTests.AttachConnectedClient(fixture.Service);
        var steam = new SteamSignInRefusalTests.SteamAuthListener(client, rsa.ExportParameters(false), EResult.OK,
            EAuthSessionGuardType.k_EAuthSessionGuardType_DeviceCode, EResult.OK, EResult.TwoFactorCodeMismatch);
        client.DebugNetworkListener = steam;
        var caller = new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true);

        SteamKit2Service.AuthenticationResult question = await fixture.Service
            .AuthenticateAsync("steam-user", "password", caller: caller).WaitAsync(TimeSpan.FromSeconds(15));
        SteamKit2Service.AuthenticationResult refused = await fixture.Service.AuthenticateAsync(
            "steam-user", "password", twoFactorCode: "12345", caller: caller, attemptId: question.AttemptId)
            .WaitAsync(TimeSpan.FromSeconds(15));
        client.Disconnect();

        Assert.True(question.RequiresTwoFactor, question.StageKey);
        Assert.Equal((true, "modals.steamAuth.errors.codeRejected"), (refused.RequiresTwoFactor, refused.StageKey));
        Assert.Equal(2, steam.Sessions);
        Assert.Equal([("12345", 2ul)], steam.Codes.Select(code => (code.Code, code.Session)));
    }

    /// <summary>
    /// A daemon that asks for a code during the phone wait sends a <c>2fa</c> challenge with its own expiry. The sign-in's
    /// deadline is the one the phone wait's <c>device-confirmation</c> challenge stored, and the code ask must leave it.
    /// </summary>
    [Fact]
    public async Task ACodeAskDuringThePhoneWaitLeavesTheStoredSignInDeadlineAsync()
    {
        var (daemon, session, _) = PrefillCacheChangeTests.NewDaemon(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"code-during-phone-wait-{Guid.NewGuid():N}").Options);
        var phoneDeadline = DateTime.UtcNow.AddMinutes(2);
        await daemon.InvokeOnCredentialChallengeAsync(session, new CredentialChallenge
        {
            ChallengeId = "phone-wait",
            CredentialType = "device-confirmation",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = phoneDeadline
        });
        Assert.Equal(phoneDeadline, session.LoginExpiresAtUtc);

        var codeAsk = new CredentialChallenge
        {
            ChallengeId = "code-during-phone-wait",
            CredentialType = "2fa",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        };
        typeof(CredentialChallenge).GetProperty("DuringPhoneApproval")?.SetValue(codeAsk, true);
        await daemon.InvokeOnCredentialChallengeAsync(session, codeAsk);

        Assert.True(session.LoginExpiresAtUtc == phoneDeadline,
            $"the code ask during the phone wait moved the sign-in's deadline from {phoneDeadline:O} to {session.LoginExpiresAtUtc:O}");
    }

    public void Dispose() => _lifetime.Dispose();

    /// <summary>Reads the next code the service hands the Steam sign-in that is waiting for the phone approval, through the
    /// service's <c>PhoneApprovalCodes</c> reader, or null when none arrives within ten seconds.</summary>
    private static async Task<string?> CodeHandedToTheLivePollAsync(SteamKit2Service service)
    {
        var reader = typeof(SteamKit2Service)
            .GetProperty("PhoneApprovalCodes", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(service);
        if (reader is null) return null;
        using CancellationTokenSource wait = new();
        wait.CancelAfter(TimeSpan.FromSeconds(10));
        var read = reader.GetType().GetMethod("ReadAsync", [typeof(CancellationToken)])!.Invoke(reader, [wait.Token])!;
        var next = (Task)read.GetType().GetMethod("AsTask")!.Invoke(read, null)!;
        try
        {
            await next;
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested)
        {
            return null;
        }

        var code = next.GetType().GetProperty("Result")!.GetValue(next)!;
        return (string?)code.GetType().GetProperty("Code")!.GetValue(code);
    }

    /// <summary>Never constructed: the sign-in harness builds the service uninitialized, so the base arguments are unused.
    /// The first poll is the phone wait, held until the test answers it. With <see cref="NextSession"/> set, every later
    /// poll (a new Steam session after a dropped connection) waits on it instead.</summary>
    internal sealed class HeldPhoneApprovalService()
        : SteamKit2Service(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!)
    {
        private int _polls;

        public TaskCompletionSource<CredentialsAuthPollOutcome> PhoneWait { get; set; } = null!;

        public TaskCompletionSource<CredentialsAuthPollOutcome>? NextSession { get; set; }

        /// <summary>How many Steam sessions the sign-in has polled.</summary>
        public int Polls => Volatile.Read(ref _polls);

        internal override Task<CredentialsAuthPollOutcome> PollCredentialsAuthAsync(
            string username, string password, string? twoFactorCode, string? emailCode,
            bool allowMobileConfirmation, CancellationToken cancellationToken) =>
            // TaskCompletionSource.Task takes no token
            (Interlocked.Increment(ref _polls) > 1 && NextSession is { } next ? next : PhoneWait).Task.WaitAsync(cancellationToken);
    }
}
