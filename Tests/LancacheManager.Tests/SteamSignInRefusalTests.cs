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

    private static SteamClient AttachConnectedClient(SteamKit2Service service)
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

    private sealed class SteamAuthListener(
        SteamClient client,
        RSAParameters rsaParameters,
        EResult beginResult,
        EAuthSessionGuardType guardType,
        EResult pollResult,
        EResult guardCodeResult) : IDebugNetworkListener
    {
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
                        beginBody.client_id = 1;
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
                    Reply(request.SourceJobID, jobName, pollResult, new CAuthentication_PollAuthSessionStatus_Response());
                    break;

                case "Authentication.UpdateAuthSessionWithSteamGuardCode#1":
                    Reply(
                        request.SourceJobID,
                        jobName,
                        guardCodeResult,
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
