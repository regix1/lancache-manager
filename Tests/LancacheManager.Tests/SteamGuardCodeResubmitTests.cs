using System.Security.Cryptography;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Models;
using SteamKit2;
using SteamKit2.Internal;
using static LancacheManager.Tests.SteamSignInRefusalTests;
using static LancacheManager.Tests.SteamSilentServerTests;

namespace LancacheManager.Tests;

/// <summary>
/// SteamKit2 asks the authenticator for a guard code in a loop: it sends the code, and if Steam
/// rejects it the loop calls back with previousCodeWasIncorrect set, expecting a different code.
/// A submitted code is single-use, so handing the same one back gives that loop nothing to change
/// and it resubmits immediately, forever, with no delay and no exit. The sign-in then never returns,
/// which leaves the caller's in-progress flag set and refuses every later attempt.
///
/// The first tests pin the only behavior that prevents it: once a code has been rejected, the
/// authenticator fails instead of repeating itself. The ones after them count the sessions a sign-in
/// begins, because Steam sends an email with a new code for each.
/// </summary>
public class SteamGuardCodeResubmitTests
{
    private const string RefusedCodeKey = "modals.steamAuth.errors.emailCodeRejected";

    [Fact]
    public async Task EveryCodeOfASignInGoesToTheSessionThatAskedForItAsync()
    {
        using var lifetime = new SteamLoginOperationLifetimeTests();
        var service = (OneClientService)lifetime.CreateService(
            SteamLoginOperationLifetimeTests.CreateTracker(), serviceType: typeof(OneClientService));
        await using var signIn = new KeptSignIn(
            service, new IntegrationCaller(null, null, false), EResult.InvalidLoginAuthCode, EResult.OK);
        service.Client = signIn.Steam.Client;

        SteamKit2Service.AuthenticationResult question = await signIn.SendPasswordAsync();
        // An app that has started gives each sign-in a client of its own.
        SteamLoginOperationLifetimeTests.SetPrivateField(service, "_initialized", true);
        SteamKit2Service.AuthenticationResult refused = await signIn.SendCodeAsync("WRONG");
        SteamKit2Service.AuthenticationResult accepted = await signIn.SendCodeAsync("RIGHT");

        Assert.True(question.RequiresEmailCode, question.StageKey);
        Assert.Equal((true, RefusedCodeKey), (refused.RequiresEmailCode, refused.StageKey));
        Assert.True(accepted.Success, accepted.StageKey);
        Assert.Equal(1, signIn.Auth.Sessions);
        Assert.Equal([("WRONG", 1ul), ("RIGHT", 1ul)], signIn.Auth.Codes.Select(code => (code.Code, code.Session)));
    }

    // Steam answers a code for a session that ran out with Expired, and the poll after a code it took as well.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASessionThatRanOutIsFollowedByOneNewOneAsync(bool atPoll)
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();
        await using var signIn = new KeptSignIn(
            fixture, atPoll ? EResult.OK : EResult.Expired, EResult.InvalidLoginAuthCode, EResult.OK);
        if (atPoll) signIn.Auth.ExpiredAtPoll = 1;

        await signIn.SendPasswordAsync();
        SteamKit2Service.AuthenticationResult late = await signIn.SendCodeAsync("OLD");
        int sessionsAfterLateCode = signIn.Auth.Sessions;
        SteamKit2Service.AuthenticationResult accepted = await signIn.SendCodeAsync("NEW");

        Assert.Equal((true, RefusedCodeKey), (late.RequiresEmailCode, late.StageKey));
        Assert.Equal(accepted.AttemptId, late.AttemptId);
        Assert.True(accepted.Success, accepted.StageKey);
        Assert.Equal((2, 2), (sessionsAfterLateCode, signIn.Auth.Sessions));
        Assert.Equal([("OLD", 1ul), ("OLD", 2ul), ("NEW", 2ul)], signIn.Auth.Codes.Select(code => (code.Code, code.Session)));
    }

    [Fact]
    public async Task ARequestBeginsNoMoreThanOneNewSessionAsync()
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();
        await using var signIn = new KeptSignIn(fixture, EResult.Expired, EResult.Expired, EResult.OK);

        await signIn.SendPasswordAsync();
        SteamKit2Service.AuthenticationResult late = await signIn.SendCodeAsync("OLD");
        int sessionsAfterLateCode = signIn.Auth.Sessions;
        SteamKit2Service.AuthenticationResult accepted = await signIn.SendCodeAsync("NEW");

        Assert.Equal((true, RefusedCodeKey), (late.RequiresEmailCode, late.StageKey));
        Assert.True(accepted.Success, accepted.StageKey);
        Assert.Equal((2, 3), (sessionsAfterLateCode, signIn.Auth.Sessions));
        Assert.Equal(("NEW", 3ul), signIn.Auth.Codes.Select(code => (code.Code, code.Session)).Last());
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("signOut")]
    [InlineData("windowEnded")]
    public async Task ASignInThatWasLeftGetsNoCodeAsync(string left)
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();
        await using var signIn = new KeptSignIn(fixture, EResult.OK);

        await signIn.SendPasswordAsync();
        if (left == "cancel") fixture.Service.CancelLogin();
        else if (left == "signOut") await fixture.Service.LogoutAsync();
        else fixture.Storage.SetIntegrationLoginExpiry(
            DepotImportTests.Get<IntegrationLogin>(fixture.Service, "_loginAttempt"), DateTime.UtcNow.AddSeconds(-1));
        signIn.Username = "other-user";
        SteamKit2Service.AuthenticationResult question = await signIn.SendPasswordAsync();
        SteamKit2Service.AuthenticationResult accepted = await signIn.SendCodeAsync("RIGHT");

        Assert.True(question.RequiresEmailCode, question.StageKey);
        Assert.True(accepted.Success, accepted.StageKey);
        Assert.Equal(2, signIn.Auth.Sessions);
        Assert.Equal([("RIGHT", 2ul)], signIn.Auth.Codes.Select(code => (code.Code, code.Session)));
    }

    /// <summary>
    /// A sign-in that Steam asks for a code, over two servers of the test. The fake Steam counts the sessions it begins
    /// and answers the typed codes in turn.
    /// </summary>
    internal sealed class KeptSignIn : IAsyncDisposable
    {
        private readonly SteamKit2Service _service;
        private readonly IntegrationCaller _caller;
        private Guid? _attemptId;

        public KeptSignIn(SteamSessionPolicyTests.Fixture fixture, params EResult[] codeResults)
            : this(fixture.Service, new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true), codeResults)
        {
        }

        public KeptSignIn(SteamKit2Service service, IntegrationCaller caller, params EResult[] codeResults)
        {
            _service = service;
            _caller = caller;
            Steam = new LocalSteam(service, First, Second);
            Steam.SignIn = Auth = NewAuth(Steam.Client, codeResults);
        }

        public LocalServer First { get; } = new("127.0.0.1");
        public LocalServer Second { get; } = new("127.0.0.2");
        public LocalSteam Steam { get; }
        public SteamAuthListener Auth { get; }
        public string Username { get; set; } = "steam-user";

        public async Task<SteamKit2Service.AuthenticationResult> SendPasswordAsync()
        {
            SteamKit2Service.AuthenticationResult result = await _service
                .AuthenticateAsync(Username, "password", caller: _caller).WaitAsync(TimeSpan.FromSeconds(30));
            _attemptId = result.AttemptId;
            return result;
        }

        public Task<SteamKit2Service.AuthenticationResult> SendCodeAsync(string code) => _service
            .AuthenticateAsync(Username, "password", emailCode: code, caller: _caller, attemptId: _attemptId)
            .WaitAsync(TimeSpan.FromSeconds(30));

        /// <summary>The fake Steam behind <paramref name="client"/>, for an account whose codes come by email.</summary>
        public static SteamAuthListener NewAuth(SteamClient client, params EResult[] codeResults)
        {
            using RSA rsa = RSA.Create(2048);
            return new SteamAuthListener(client, rsa.ExportParameters(false), EResult.OK,
                EAuthSessionGuardType.k_EAuthSessionGuardType_EmailCode, EResult.OK, codeResults);
        }

        public async ValueTask DisposeAsync()
        {
            await Steam.DisposeAsync();
            First.Dispose();
            Second.Dispose();
        }
    }

    /// <summary>
    /// Never constructed: the sign-in harness builds the service uninitialized, so the base arguments are unused. A client
    /// the service made for itself would look for Steam's own servers, so a request on one ends here.
    /// </summary>
    private sealed class OneClientService()
        : SteamKit2Service(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!)
    {
        public SteamClient Client { get; set; } = null!;

        internal override Task<CredentialsAuthPollOutcome> PollCredentialsAuthAsync(
            string username, string password, string? twoFactorCode, string? emailCode,
            bool allowMobileConfirmation, CancellationToken cancellationToken) =>
            ReferenceEquals(DepotImportTests.Get<SteamClient>(this, "_steamClient"), Client)
                ? base.PollCredentialsAuthAsync(username, password, twoFactorCode, emailCode, allowMobileConfirmation, cancellationToken)
                : throw new InvalidOperationException("The sign-in went on with a new client.");
    }

    [Fact]
    public async Task DeviceCodeIsHandedOverOnceWhenSteamHasNotRejectedIt()
    {
        var authenticator = new SteamKit2Service.WebAuthenticator("123456", emailCode: null);

        var code = await authenticator.GetDeviceCodeAsync(previousCodeWasIncorrect: false);

        Assert.Equal("123456", code);
        Assert.False(authenticator.CodeWasRejected);
    }

    [Fact]
    public async Task RejectedDeviceCodeIsNotHandedBack()
    {
        var authenticator = new SteamKit2Service.WebAuthenticator("123456", emailCode: null);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => authenticator.GetDeviceCodeAsync(previousCodeWasIncorrect: true));

        Assert.True(
            authenticator.CodeWasRejected,
            "a rejection has to be recorded, or the caller cannot tell it apart from a first prompt");
    }

    [Fact]
    public async Task EmailCodeIsHandedOverOnceWhenSteamHasNotRejectedIt()
    {
        var authenticator = new SteamKit2Service.WebAuthenticator(twoFactorCode: null, emailCode: "ABCDE");

        var code = await authenticator.GetEmailCodeAsync("user@example.com", previousCodeWasIncorrect: false);

        Assert.Equal("ABCDE", code);
        Assert.False(authenticator.CodeWasRejected);
    }

    [Fact]
    public async Task RejectedEmailCodeIsNotHandedBack()
    {
        var authenticator = new SteamKit2Service.WebAuthenticator(twoFactorCode: null, emailCode: "ABCDE");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => authenticator.GetEmailCodeAsync("user@example.com", previousCodeWasIncorrect: true));

        Assert.True(authenticator.CodeWasRejected);
    }

    [Fact]
    public async Task MissingDeviceCodeStillFailsSoTheModalCanPrompt()
    {
        var authenticator = new SteamKit2Service.WebAuthenticator(twoFactorCode: null, emailCode: null);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => authenticator.GetDeviceCodeAsync(previousCodeWasIncorrect: false));

        Assert.True(authenticator.NeedsTwoFactor);
        Assert.False(
            authenticator.CodeWasRejected,
            "never having been given a code is not the same as Steam rejecting one");
    }
}
