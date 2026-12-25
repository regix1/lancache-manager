using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using LancacheManager.Controllers;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using SteamKit2;
using SteamKit2.Internal;
using static LancacheManager.Tests.SteamSilentServerTests;

namespace LancacheManager.Tests;

public sealed class SteamSignInRefusalTests : IDisposable
{
    private readonly SteamLoginOperationLifetimeTests _lifetime = new();

    [Theory]
    [InlineData("begin")]
    [InlineData("poll")]
    public async Task ASteamRefusalDuringSignIn_DoesNotEndAsAnUnexpectedErrorAsync(string stage)
    {
        using RSA rsa = RSA.Create(2048);
        SteamKit2Service service = _lifetime.CreateService(SteamLoginOperationLifetimeTests.CreateTracker());
        CapturingLogger<SteamKit2Service> logger = new();
        SteamLoginOperationLifetimeTests.SetPrivateField(service, "_logger", logger);
        SteamClient client = AttachConnectedClient(service);
        EResult beginResult = stage == "begin" ? EResult.InvalidPassword : EResult.OK;
        EResult pollResult = EResult.AccessDenied;
        client.DebugNetworkListener = new SteamAuthListener(
            client,
            rsa.ExportParameters(false),
            beginResult,
            EAuthSessionGuardType.k_EAuthSessionGuardType_DeviceConfirmation,
            pollResult,
            EResult.OK);

        IntegrationCaller caller = new(Guid.NewGuid(), Guid.NewGuid(), true);
        try
        {
            SteamKit2Service.AuthenticationResult result = await service
                .AuthenticateAsync("steam-user", "wrong-password", allowMobileConfirmation: true, caller: caller)
                // AuthenticateAsync takes no token; WaitAsync bounds the wait.
                .WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None);

            Assert.False(result.Success);
            Guid attemptId = Assert.IsType<Guid>(result.AttemptId);
            IntegrationLoginEnding? ending = service.GetIntegrationLoginEnding(caller, attemptId);
            Assert.NotNull(ending);
            Assert.Equal(OperationStatus.Failed, ending.Status);
            Assert.False(string.IsNullOrWhiteSpace(result.StageKey));
            Assert.True(
                result.StageKey != "modals.steamAuth.errors.authenticationFailed",
                $"a Steam refusal during {stage} ended as {result.StageKey} instead of a refusal key");
            Assert.Equal(result.StageKey, ending.StageKey);
            Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Error);
        }
        finally
        {
            client.Disconnect();
        }
    }

    [Fact]
    public async Task ARefusedEmailCode_ReturnsAKeyedBadRequestChallengeAsync()
    {
        using RSA rsa = RSA.Create(2048);
        SteamKit2Service service = _lifetime.CreateService(SteamLoginOperationLifetimeTests.CreateTracker());
        SteamClient client = AttachConnectedClient(service);
        client.DebugNetworkListener = new SteamAuthListener(
            client,
            rsa.ExportParameters(false),
            EResult.OK,
            EAuthSessionGuardType.k_EAuthSessionGuardType_EmailCode,
            EResult.OK,
            EResult.InvalidLoginAuthCode);

        IntegrationCaller caller = new(Guid.NewGuid(), Guid.NewGuid(), true);
        SteamAuthStorageService storage =
            SteamLoginOperationLifetimeTests.GetPrivateField<SteamAuthStorageService>(service, "_steamAuthRepository");
        IntegrationLogin login = await storage.BeginIntegrationLoginAsync(caller);
        SteamLoginOperationLifetimeTests.SetPrivateField(service, "_hasPendingLoginOwner", true);
        SteamLoginOperationLifetimeTests.SetPrivateField<string?>(service, "_pendingLoginUsername", "steam-user");

        try
        {
            SteamKit2Service.AuthenticationResult result = await service
                .AuthenticateAsync(
                    "steam-user",
                    "password",
                    emailCode: "WRONG",
                    caller: caller,
                    attemptId: login.AttemptId)
                // AuthenticateAsync takes no token; WaitAsync bounds the wait.
                .WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None);

            Assert.False(result.Success);
            Assert.True(result.RequiresEmailCode);
            Assert.False(
                string.IsNullOrWhiteSpace(result.StageKey),
                "a refused email code carried no stage key, so the sign-in dialog clears the error and shows nothing");

            IActionResult? mapped = SteamLoginResponseMapper.MapChallengeOrFailure(result);
            Assert.True(
                mapped is BadRequestObjectResult { StatusCode: 400 },
                $"a refused email code mapped to {mapped?.GetType().Name} instead of a 400 BadRequestObjectResult");
            BadRequestObjectResult badRequest = Assert.IsType<BadRequestObjectResult>(mapped);
            SteamAuthChallengeResponse body = Assert.IsType<SteamAuthChallengeResponse>(badRequest.Value);
            Assert.Equal(result.StageKey, body.StageKey);
            Assert.Equal(result.AttemptId, body.AttemptId);
            Assert.Equal(result.ExpiresAtUtc, body.ExpiresAtUtc);
        }
        finally
        {
            client.Disconnect();
        }
    }

    public void Dispose() => _lifetime.Dispose();

    // Steam answers too many tries with one of two results, to the password or to the logon that follows it.
    [Theory]
    [InlineData(EResult.RateLimitExceeded, false)]
    [InlineData(EResult.AccountLoginDeniedThrottle, false)]
    [InlineData(EResult.RateLimitExceeded, true)]
    [InlineData(EResult.AccountLoginDeniedThrottle, true)]
    public async Task TooManyAttempts_AreSaidAsSuchAsync(EResult refusal, bool atLogon)
    {
        using RSA rsa = RSA.Create(2048);
        using SteamSessionPolicyTests.Fixture fixture = new();
        using LocalServer server = new("127.0.0.1") { Logon = refusal };
        await using LocalSteam steam = new(fixture.Service, server);
        steam.SignIn = new SteamAuthListener(
            steam.Client,
            rsa.ExportParameters(false),
            atLogon ? EResult.OK : refusal,
            EAuthSessionGuardType.k_EAuthSessionGuardType_None,
            EResult.OK);
        IntegrationCaller caller = new(fixture.Owner, Guid.NewGuid(), true);

        SteamKit2Service.AuthenticationResult result = await fixture.Service
            .AuthenticateAsync("steam-user", "password", caller: caller)
            // AuthenticateAsync takes no token; WaitAsync bounds the wait.
            .WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("errors.steam.tooManyAttempts", result.StageKey);
        IntegrationLoginEnding? ending = fixture.Service.GetIntegrationLoginEnding(caller, Assert.IsType<Guid>(result.AttemptId));
        Assert.Equal((OperationStatus.Failed, "errors.steam.tooManyAttempts"), (ending!.Status, ending.StageKey));
        Assert.Equal("token", fixture.Storage.GetSavedLogin(fixture.Owner)?.RefreshToken);
        Assert.True(LocaleKeys.TranslatedInBothLocales("errors.steam.tooManyAttempts"));
    }

    internal static SteamClient AttachConnectedClient(SteamKit2Service service)
    {
        SteamConfiguration configuration = SteamConfiguration.Create(config => config.WithDirectoryFetch(false));
        SteamClient client = new(configuration);
        FieldInfo connectedField = typeof(SteamKit2.Internal.CMClient)
            .GetField("<IsConnected>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!;
        connectedField.SetValue(client, true);
        SteamLoginOperationLifetimeTests.SetPrivateField(service, "_steamClient", client);
        SteamLoginOperationLifetimeTests.SetPrivateField(service, "_isLoggedOn", false);
        return client;
    }

    /// <summary>
    /// Steam's side of a sign-in. Each begun session has its own number, and the typed codes are answered with
    /// <paramref name="answersToCodes"/> in turn; the last one answers every code after it.
    /// </summary>
    internal sealed class SteamAuthListener(
        SteamClient client,
        RSAParameters rsaParameters,
        EResult beginResult,
        EAuthSessionGuardType guardType,
        EResult pollResult,
        params EResult[] answersToCodes) : IDebugNetworkListener
    {
        /// <summary>How many sessions a password began. Steam sends one email for each.</summary>
        public int Sessions { get; private set; }

        /// <summary>Each typed code, the session it went to and the kind of message it left as.</summary>
        public List<(string Code, ulong Session, EMsg Message)> Codes { get; } = [];

        /// <summary>The session whose poll finds it run out, in place of the common answer to a poll.</summary>
        public ulong? ExpiredAtPoll { get; set; }

        public void OnIncomingNetworkMessage(EMsg msgType, byte[] message)
        {
        }

        public void OnOutgoingNetworkMessage(EMsg msgType, byte[] message)
        {
            if (msgType is not EMsg.ServiceMethodCallFromClientNonAuthed
                and not EMsg.ServiceMethodCallFromClient)
            {
                return;
            }

            PacketClientMsgProtobuf request = new(msgType, message);
            MsgHdrProtoBuf header = new();
            using MemoryStream stream = new(message);
            header.Deserialize(stream);
            string jobName = header.Proto.target_job_name;
            switch (jobName)
            {
                case "Authentication.GetPasswordRSAPublicKey#1":
                    Reply(request.SourceJobID, jobName, EResult.OK, new CAuthentication_GetPasswordRSAPublicKey_Response
                    {
                        publickey_mod = Convert.ToHexString(rsaParameters.Modulus!),
                        publickey_exp = Convert.ToHexString(rsaParameters.Exponent!),
                        timestamp = 1
                    });
                    break;

                case "Authentication.BeginAuthSessionViaCredentials#1":
                    CAuthentication_BeginAuthSessionViaCredentials_Response beginBody = new();
                    if (beginResult == EResult.OK)
                    {
                        beginBody.client_id = (ulong)++Sessions;
                        beginBody.request_id = [1];
                        beginBody.interval = 0.01f;
                        beginBody.steamid = 76561198000000000;
                        beginBody.allowed_confirmations.Add(new CAuthentication_AllowedConfirmation
                        {
                            confirmation_type = guardType,
                            associated_message = guardType == EAuthSessionGuardType.k_EAuthSessionGuardType_EmailCode
                                ? "u***@example.com"
                                : string.Empty
                        });
                    }
                    Reply(request.SourceJobID, jobName, beginResult, beginBody);
                    break;

                case "Authentication.PollAuthSessionStatus#1":
                    ulong polled = new ClientMsgProtobuf<CAuthentication_PollAuthSessionStatus_Request>(request).Body.client_id;
                    Reply(
                        request.SourceJobID,
                        jobName,
                        polled == ExpiredAtPoll ? EResult.Expired : pollResult,
                        new CAuthentication_PollAuthSessionStatus_Response { account_name = "steam-user", refresh_token = "new-token" });
                    break;

                case "Authentication.UpdateAuthSessionWithSteamGuardCode#1":
                    CAuthentication_UpdateAuthSessionWithSteamGuardCode_Request typed =
                        new ClientMsgProtobuf<CAuthentication_UpdateAuthSessionWithSteamGuardCode_Request>(request).Body;
                    Codes.Add((typed.code, typed.client_id, msgType));
                    Reply(
                        request.SourceJobID,
                        jobName,
                        answersToCodes[Math.Min(Codes.Count, answersToCodes.Length) - 1],
                        new CAuthentication_UpdateAuthSessionWithSteamGuardCode_Response());
                    break;
            }
        }

        private readonly object _jobManager =
            typeof(SteamClient).GetField("jobManager", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;

        private void Reply<TBody>(JobID targetJobId, string jobName, EResult result, TBody body)
            where TBody : ProtoBuf.IExtensible, new()
        {
            ClientMsgProtobuf<TBody> response = new(EMsg.ServiceMethodResponse)
            {
                TargetJobID = targetJobId,
                Body = body
            };
            response.ProtoHeader.eresult = (int)result;
            response.ProtoHeader.target_job_name = jobName;
            PacketClientMsgProtobuf packet = new(EMsg.ServiceMethodResponse, response.Serialize());
            IDictionary jobs = (IDictionary)_jobManager.GetType()
                .GetField("asyncJobs", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(_jobManager)!;
            _ = Task.Run(() =>
            {
                if (SpinWait.SpinUntil(() => jobs.Contains(targetJobId), TimeSpan.FromSeconds(5)))
                {
                    client.GetHandler<SteamUnifiedMessages>()!.HandleMsg(packet);
                }
            });
        }
    }
}
