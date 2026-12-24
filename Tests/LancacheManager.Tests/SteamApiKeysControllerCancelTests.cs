using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The Steam API status read forwards the request token, so a browser that goes away stops it.
/// </summary>
public sealed class SteamApiKeysControllerCancelTests
{
    // A forced refresh waits on the status lock first; a wait that ignores the token takes the lock and
    // goes on to the check.
    [Fact]
    public async Task ACanceledSteamApiStatusReadStopsAtTheStatusLockAsync()
    {
        var steamWebApi = (SteamWebApiService)RuntimeHelpers.GetUninitializedObject(typeof(SteamWebApiService));
        typeof(SteamWebApiService)
            .GetField("_statusCheckLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(steamWebApi, new SemaphoreSlim(1, 1));
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        SteamApiKeysController controller = NewController(steamWebApi);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.GetStatusAsync(forceRefresh: true, canceled.Token));
    }

    private const string ValidV1Body = """{"response":{"apps":[]}}""";
    private const string InvalidKeyMessage = "Steam refused this Steam Web API key. Check it at https://steamcommunity.com/dev/apikey";
    private const string PlaceholderKey = "placeholder-steam-key";

    [Theory]
    [InlineData("valid")]
    [InlineData("401")]
    [InlineData("403")]
    [InlineData("unreachable")]
    [InlineData("timeout")]
    [InlineData("500")]
    [InlineData("503")]
    [InlineData("429")]
    [InlineData("404")]
    [InlineData("200-html")]
    [InlineData("200-other-json")]
    public async Task TestKeyAndSaveKey_MapEveryV1OutcomeAsync(string mode)
    {
        using StubHttpMessageHandler handler = CreateV1Handler(mode);
        await WithControllerAsync(handler, storedKey: null, async (controller, _) =>
        {
            var testRequest = new TestApiKeyRequest { ApiKey = PlaceholderKey };
            var saveRequest = new SaveApiKeyRequest { ApiKey = PlaceholderKey };

            if (mode == "valid")
            {
                ActionResult<ApiKeyTestResponse> testAction = await controller.TestKeyAsync(testRequest, CancellationToken.None);
                OkObjectResult testOk = Assert.IsType<OkObjectResult>(testAction.Result);
                ApiKeyTestResponse testBody = Assert.IsType<ApiKeyTestResponse>(testOk.Value);
                Assert.True(testBody.Valid);

                ActionResult<ApiKeySaveResponse> saveAction = await controller.SaveKeyAsync(saveRequest);
                Assert.IsType<CreatedResult>(saveAction.Result);
                return;
            }

            if (mode is "401" or "403")
            {
                ActionResult<ApiKeyTestResponse> testAction = await controller.TestKeyAsync(testRequest, CancellationToken.None);
                OkObjectResult testOk = Assert.IsType<OkObjectResult>(testAction.Result);
                ApiKeyTestResponse testBody = Assert.IsType<ApiKeyTestResponse>(testOk.Value);
                Assert.False(testBody.Valid);

                ActionResult<ApiKeySaveResponse> saveAction = await controller.SaveKeyAsync(saveRequest);
                BadRequestObjectResult saveBadRequest = Assert.IsType<BadRequestObjectResult>(saveAction.Result);
                ErrorResponse error = Assert.IsType<ErrorResponse>(saveBadRequest.Value);
                Assert.Equal("errors.steam.apiKeyInvalid", error.StageKey);
                Assert.Equal(InvalidKeyMessage, error.Message);
                return;
            }

            string expectedStageKey = ExpectedV1StageKey(mode);

            ServiceUnavailableException testEx = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => controller.TestKeyAsync(testRequest, CancellationToken.None));
            AssertV1Exception(mode, expectedStageKey, testEx);

            ServiceUnavailableException saveEx = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => controller.SaveKeyAsync(saveRequest));
            AssertV1Exception(mode, expectedStageKey, saveEx);
        });
    }

    [Theory]
    [InlineData("unreachable", SteamWebApiService.SteamApiVersion.BothFailed, "errors.http.hostUnreachable", "api.steampowered.com")]
    [InlineData("timeout", SteamWebApiService.SteamApiVersion.BothFailed, "errors.http.hostUnreachable", "api.steampowered.com")]
    [InlineData("503", SteamWebApiService.SteamApiVersion.BothFailed, "errors.steam.serversBusy", null)]
    [InlineData("429", SteamWebApiService.SteamApiVersion.BothFailed, "errors.steam.serversBusy", null)]
    [InlineData("404", SteamWebApiService.SteamApiVersion.BothFailed, "errors.steam.connectionFailed", null)]
    [InlineData("200-html", SteamWebApiService.SteamApiVersion.BothFailed, "errors.steam.connectionFailed", null)]
    [InlineData("401", SteamWebApiService.SteamApiVersion.BothFailed, "errors.steam.apiKeyInvalid", null)]
    [InlineData("403", SteamWebApiService.SteamApiVersion.BothFailed, "errors.steam.apiKeyInvalid", null)]
    public async Task GetApiStatus_WithStoredKeyAndV2Unavailable_SetsFailureReasonAsync(
        string v1Mode,
        SteamWebApiService.SteamApiVersion expectedVersion,
        string expectedStageKey,
        string? expectedHost)
    {
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("ISteamApps/GetAppList/v2", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return SendV1ModeAsync(v1Mode);
        });

        await WithControllerAsync(handler, storedKey: PlaceholderKey, async (controller, service) =>
        {
            SteamWebApiService.ApiStatus status = await service.GetApiStatusAsync(forceRefresh: true, CancellationToken.None);

            Assert.Equal(expectedVersion, status.Version);
            Assert.False(status.IsFullyOperational);
            Assert.NotNull(status.FailureReason);
            Assert.Equal(expectedStageKey, status.FailureReason.StageKey);
            if (expectedHost is null)
            {
                Assert.Empty(status.FailureReason.Context);
            }
            else
            {
                Assert.Equal(expectedHost, status.FailureReason.Context["host"]);
                Assert.Single(status.FailureReason.Context);
            }

            ActionResult<SteamApiStatusResponse> wireAction = await controller.GetStatusAsync(forceRefresh: true, CancellationToken.None);
            OkObjectResult wireOk = Assert.IsType<OkObjectResult>(wireAction.Result);
            SteamApiStatusResponse wireResponse = Assert.IsType<SteamApiStatusResponse>(wireOk.Value);
            Assert.Equal(expectedVersion.ToString(), wireResponse.Version);
            Assert.Null(typeof(SteamApiStatusResponse).GetProperty("FailureReason"));
            string json = JsonSerializer.Serialize(wireResponse);
            Assert.DoesNotContain("FailureReason", json, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Theory]
    [InlineData("unreachable", "errors.http.hostUnreachable", "api.steampowered.com")]
    [InlineData("timeout", "errors.http.hostUnreachable", "api.steampowered.com")]
    [InlineData("200-html", "management.depotMapping.modes.fullWebApiRequiredHelp", null)]
    [InlineData("404", "management.depotMapping.modes.fullWebApiRequiredHelp", null)]
    [InlineData("503", "management.depotMapping.modes.fullWebApiRequiredHelp", null)]
    public async Task GetApiStatus_WithoutKeyAndV2Unavailable_SetsFailureReasonAsync(
        string v2Mode,
        string expectedStageKey,
        string? expectedHost)
    {
        using StubHttpMessageHandler handler = CreateV1Handler(v2Mode);

        await WithControllerAsync(handler, storedKey: null, async (_, service) =>
        {
            SteamWebApiService.ApiStatus status = await service.GetApiStatusAsync(forceRefresh: true, CancellationToken.None);

            Assert.Equal(SteamWebApiService.SteamApiVersion.V1NoKey, status.Version);
            Assert.False(status.IsFullyOperational);
            Assert.NotNull(status.FailureReason);
            Assert.Equal(expectedStageKey, status.FailureReason.StageKey);
            if (expectedHost is null)
            {
                Assert.Empty(status.FailureReason.Context);
            }
            else
            {
                Assert.Equal(expectedHost, status.FailureReason.Context["host"]);
                Assert.Single(status.FailureReason.Context);
            }
        });
    }

    [Fact]
    public async Task GetApiStatus_V2UnreachableWithWorkingV1Key_StaysOperationalWithNoFailureReasonAsync()
    {
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("ISteamApps/GetAppList/v2", StringComparison.Ordinal))
            {
                return SendV1ModeAsync("unreachable");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ValidV1Body) });
        });

        await WithControllerAsync(handler, storedKey: PlaceholderKey, async (_, service) =>
        {
            SteamWebApiService.ApiStatus status = await service.GetApiStatusAsync(forceRefresh: true, CancellationToken.None);

            Assert.Equal(SteamWebApiService.SteamApiVersion.V1WithKey, status.Version);
            Assert.True(status.IsFullyOperational);
            Assert.Null(status.FailureReason);
        });
    }

    private static StubHttpMessageHandler CreateV1Handler(string mode) =>
        new((_, _) => SendV1ModeAsync(mode));

    private static Task<HttpResponseMessage> SendV1ModeAsync(string mode) => mode switch
    {
        "valid" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ValidV1Body) }),
        "401" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)),
        "403" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)),
        "unreachable" => throw StubHttpMessageHandler.UnreachableException(timeout: false, "api.steampowered.com"),
        "timeout" => throw StubHttpMessageHandler.UnreachableException(timeout: true, "api.steampowered.com"),
        "500" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)),
        "503" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
        "429" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)),
        "404" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)),
        "200-html" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html><body>error</body></html>") }),
        "200-other-json" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"error":"unexpected"}""") }),
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unexpected test mode.")
    };

    private static string ExpectedV1StageKey(string mode) => mode switch
    {
        "unreachable" or "timeout" => "errors.http.hostUnreachable",
        "500" or "503" or "429" => "errors.steam.serversBusy",
        _ => "errors.steam.connectionFailed"
    };

    private static void AssertV1Exception(string mode, string expectedStageKey, ServiceUnavailableException ex)
    {
        Assert.Equal(expectedStageKey, ex.StageKey);
        Assert.DoesNotContain(PlaceholderKey, ex.Message, StringComparison.Ordinal);
        if (mode is "unreachable" or "timeout")
        {
            Assert.NotNull(ex.Context);
            Assert.Equal("api.steampowered.com", ex.Context["host"]);
            Assert.Single(ex.Context);
        }
        else
        {
            Assert.True(ex.Context is null || ex.Context.Count == 0);
        }
    }

    private static SteamApiKeysController NewController(
        SteamWebApiService service,
        ISignalRNotificationService? notifications = null) =>
        new(
            service,
            notifications ?? DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            NullLogger<SteamApiKeysController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = new ServiceCollection()
                        .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                            .AddInMemoryCollection(new Dictionary<string, string?> { ["Security:EnableAuthentication"] = "false" })
                            .Build())
                        .BuildServiceProvider()
                }
            }
        };

    [Fact]
    public async Task SaveKeyAndRemoveKey_AnnounceToAdminsOnlyAsync()
    {
        using StubHttpMessageHandler handler = CreateV1Handler("valid");
        ISignalRNotificationService notifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        RecordingNotificationProxy recorder = (RecordingNotificationProxy)(object)notifications;

        await WithControllerAsync(handler, storedKey: null, async (controller, _) =>
        {
            ActionResult<ApiKeySaveResponse> saved = await controller.SaveKeyAsync(new SaveApiKeyRequest { ApiKey = PlaceholderKey });
            Assert.IsType<CreatedResult>(saved.Result);
            Assert.Single(recorder.Invocations, call =>
                call.Method == nameof(ISignalRNotificationService.NotifyAdminAsync)
                && call.Args.Length >= 1
                && (string?)call.Args[0] == SignalREvents.SteamWebApiKeyChanged);
            Assert.Empty(recorder.Sent(SignalREvents.SteamWebApiKeyChanged));

            ActionResult<MessageResponse> removed = await controller.RemoveKey();
            Assert.IsType<OkObjectResult>(removed.Result);
            Assert.Equal(2, recorder.Invocations.Count(call =>
                call.Method == nameof(ISignalRNotificationService.NotifyAdminAsync)
                && call.Args.Length >= 1
                && (string?)call.Args[0] == SignalREvents.SteamWebApiKeyChanged));
            Assert.Empty(recorder.Sent(SignalREvents.SteamWebApiKeyChanged));
        }, notifications);
    }

    private static async Task WithControllerAsync(
        HttpMessageHandler handler,
        string? storedKey,
        Func<SteamApiKeysController, SteamWebApiService, Task> testBody,
        ISignalRNotificationService? notifications = null)
    {
        string root = Path.Combine(Path.GetTempPath(), "steam-api-keys-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            StateService state = StateTestMethods.CreateStateService(root);
            var storage = (SteamAuthStorageService)typeof(StateService)
                .GetField("_steamAuthStorage", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(state)!;
            if (storedKey is not null)
            {
                storage.UpdateAuthData(auth => auth.SteamApiKey = storedKey, saveSavedLogin: false);
            }

            var service = new SteamWebApiService(
                NullLogger<SteamWebApiService>.Instance,
                new SingleHandlerHttpClients(handler),
                storage);
            SteamApiKeysController controller = NewController(service, notifications);

            await testBody(controller, service);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
