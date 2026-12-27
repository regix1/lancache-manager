using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SteamKit2;
using SteamKit2.Internal;

namespace LancacheManager.Tests;

/// <summary>
/// An action that changes data, starts an operation or signs in must not stop when the browser goes away, so it
/// binds no request token. Only the actions that already followed the request's abort, the posts that only read, and
/// the two sign-ins whose token ends nothing but the wait before they begin may take one.
/// </summary>
public sealed class WriteActionRequestTokenTests
{
    private static readonly HashSet<string> WriteVerbs = new(StringComparer.OrdinalIgnoreCase) { "POST", "PUT", "PATCH", "DELETE" };

    // Each of these stopped with the request before it took a token parameter, or changes nothing. A saved-login
    // sign-in has no time limit of its own and holds the session's login lock, so the request going away is what
    // ends one nobody answers.
    private static readonly HashSet<string> MayTakeTheRequestToken = new(StringComparer.Ordinal)
    {
        "PersistentPrefillController.StartLoginAsync",
        "DaemonControllerBase.StartPrefillAsync",
        "ScheduleController.TriggerRunAsync",
        "ScheduleController.TriggerAllAsync",
        "ScheduledPrefillConfigController.RunService",
        "DaemonControllerBase.GetCacheStatusAsync",
        "DownloadsController.GetBatchEventsAsync",
        "DownloadsController.GetByIdsAsync",
        "DataMigrationController.ValidateConnectionAsync",
        "ClientHostnamesController.ResolveAddressesAsync",
        "SteamApiKeysController.TestKeyAsync",
        "SteamApiKeysController.RefreshStatusAsync",
        "DepotsController.CheckIncrementalAsync",
        "StatusCheckController.TestDomainAsync",
        // These two wait while a container or a token renewal holds the login. The token ends that wait only, so a page
        // that was closed meanwhile opens no sign-in that would keep everyone else out until its window ends.
        "EpicGameMappingController.StartLogin",
        "SteamAuthController.LoginAsync"
    };

    [Fact]
    public void AWriteActionTakesNoRequestToken()
    {
        List<string> bound = typeof(CacheController).Assembly.GetTypes()
            .Where(type => typeof(ControllerBase).IsAssignableFrom(type))
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(method => method.GetCustomAttributes<HttpMethodAttribute>()
                .Any(attribute => attribute.HttpMethods.Any(WriteVerbs.Contains)))
            .Where(method => method.GetParameters().Any(parameter => parameter.ParameterType == typeof(CancellationToken)))
            .Select(method => $"{ControllerName(method.DeclaringType!)}.{method.Name}")
            .Where(name => !MayTakeTheRequestToken.Contains(name))
            .Distinct()
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        Assert.True(bound.Count == 0,
            "these actions change data but stop when the browser goes away, because they bind the request token: "
            + string.Join(", ", bound));
    }

    // The browser goes away when the sign-in has just reached Steam, before the approval and the save.
    [Fact]
    public async Task ASteamSignInThatHasBegun_IsSavedWhenTheBrowserGoesAwayAsync()
    {
        using RSA rsa = RSA.Create(2048);
        using var fixture = new SteamSessionPolicyTests.Fixture();
        using var request = new CancellationTokenSource();
        using var server = new SteamSilentServerTests.LocalServer("127.0.0.1") { Accepted = request.Cancel };
        await using var steam = new SteamSilentServerTests.LocalSteam(fixture.Service, server);
        steam.SignIn = new SteamSignInRefusalTests.SteamAuthListener(steam.Client, rsa.ExportParameters(false),
            EResult.OK, EAuthSessionGuardType.k_EAuthSessionGuardType_DeviceConfirmation, EResult.OK);
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Security:EnableAuthentication"] = "false" }).Build())
            .BuildServiceProvider();
        var controller = new SteamAuthController(fixture.Service, null!, NullLogger<SteamAuthController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = services, RequestAborted = request.Token }
            }
        };

        IActionResult answer = await controller.LoginAsync(
            new SteamLoginRequest { Username = "steam-user", Password = "password", AllowMobileConfirmation = true }, request.Token)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(request.IsCancellationRequested);
        Assert.IsType<OkObjectResult>(answer);
        Assert.Equal("new-token", fixture.Storage.GetAuthData().RefreshToken);
    }

    [Fact]
    public async Task UpdateEvictionSettings_RemoveMode_QueuesRemovalWhenRequestCancelsAfterSaveAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "lm-eviction-setting-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            StateService state = StateTestMethods.CreateStateService(root);
            using var request = new CancellationTokenSource();
            ISignalRNotificationService notifications = CacheScanGateHarness.CreateProxy<ISignalRNotificationService>(
                (method, args) =>
                {
                    if (method.Name == nameof(ISignalRNotificationService.NotifyAllAsync)
                        && args?[0] is string eventName
                        && eventName == SignalREvents.EvictionSettingsChanged)
                    {
                        request.Cancel();
                    }

                    return Task.CompletedTask;
                });
            var tracker = new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            // Park the removal without starting a bulk remover against an uninitialized service.
            using var blockerCts = new CancellationTokenSource();
            Guid blocker = tracker.RegisterOperation(
                OperationType.EvictionRemoval,
                "Eviction Removal",
                blockerCts);
            try
            {
                var queue = new OperationWaitlistService(
                    tracker,
                    OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
                    NullLogger<OperationWaitlistService>.Instance);
                string cachePath = Path.Combine(root, "cache");
                string logPath = Path.Combine(root, "logs");
                Directory.CreateDirectory(cachePath);
                Directory.CreateDirectory(logPath);
                DatasourceService datasources = CacheScanGateHarness.DatasourceServiceWith(
                    ("alpha", cachePath, logPath, true, DatasourceSchemeOverrideValues.Monolithic));
                var controller = (StatsController)RuntimeHelpers.GetUninitializedObject(typeof(StatsController));
                CacheScanGateHarness.SetField(controller, "_stateRepository", state);
                CacheScanGateHarness.SetField(controller, "_notifications", notifications);
                CacheScanGateHarness.SetField(controller, "_operationQueue", queue);
                CacheScanGateHarness.SetField(controller, "_capabilityService", new DatasourceCapabilityService(datasources));
                controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

                MethodInfo action = typeof(StatsController).GetMethod(nameof(StatsController.UpdateEvictionSettingsAsync))!;
                var body = new UpdateEvictionSettingsRequest { EvictedDataMode = EvictedDataMode.Remove.ToWireString() };
                object?[] arguments = action.GetParameters()
                    .Select(parameter => parameter.ParameterType == typeof(CancellationToken) ? (object?)request.Token : body)
                    .ToArray();

                ActionResult<EvictionSettingsResponse> response =
                    await (Task<ActionResult<EvictionSettingsResponse>>)action.Invoke(controller, arguments)!;

                Assert.Equal(EvictedDataMode.Remove.ToWireString(), state.GetEvictedDataMode());
                AcceptedResult accepted = Assert.IsType<AcceptedResult>(response.Result);
                JsonElement responseBody = JsonSerializer.SerializeToElement(accepted.Value);
                Assert.Equal(EvictedDataMode.Remove.ToWireString(), responseBody.GetProperty("evictedDataMode").GetString());
                OperationInfo waiting = Assert.Single(tracker.GetWaitingOperations());
                Assert.Equal(OperationType.EvictionRemoval, waiting.Type);
            }
            finally
            {
                tracker.CompleteOperation(blocker, success: true);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string ControllerName(Type type)
    {
        int arity = type.Name.IndexOf('`');
        return arity < 0 ? type.Name : type.Name[..arity];
    }
}
