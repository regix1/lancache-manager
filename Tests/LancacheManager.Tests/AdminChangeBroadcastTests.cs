using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// A change to a shared admin list (prefill bans, the Steam Web API key, or a sign-in service)
/// must broadcast a SignalR event registered in both <see cref="SignalREvents"/> and
/// <c>Web/src/contexts/SignalRContext/types.ts</c> so other open admin windows refresh.
/// </summary>
public sealed class AdminChangeBroadcastTests : IDisposable
{
    private const string ValidV1Body = """{"response":{"apps":[]}}""";
    private const string PlaceholderKey = "placeholder-steam-key";
    private const string SeedPassword = "Seeded-Walrus-7";

    private readonly string _root;

    public AdminChangeBroadcastTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"lcm-admin-broadcast-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task EverySharedAdminListChangeBroadcastsARegisteredEventAsync()
    {
        HashSet<string> serverEvents = ReadServerEventNames();
        HashSet<string> clientEvents = ReadClientEventNames();
        List<string> failures = new();
        int membersChecked = 0;

        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"admin_broadcast_{Guid.NewGuid():N}")
            .Options;

        (PrefillAdminController banController, RecordingNotificationProxy banRecorder) =
            PrefillCacheChangeTests.NewController(options);
        banController.HttpContext.Items["Session"] = new UserSession
        {
            Id = Guid.NewGuid(),
            SessionType = SessionType.Admin
        };
        banController.HttpContext.RequestServices = new DaemonLookup();

        // 1. Ban by username (200 OK)
        membersChecked++;
        ActionResult<BannedPrefillUserDto> byUsername = await banController.BanByUsernameAsync(
            new BanByUsernameRequest { Username = "broadcast-user", Reason = "test" });
        BannedPrefillUserDto createdBan = Assert.IsType<BannedPrefillUserDto>(
            Assert.IsType<OkObjectResult>(byUsername.Result).Value);
        CheckBroadcast("PrefillAdminController.BanByUsernameAsync", banRecorder, serverEvents, clientEvents, failures);

        // 2. Lift ban (200 OK)
        membersChecked++;
        banRecorder.Invocations.Clear();
        ActionResult<MessageOnlyResponse> lifted = await banController.LiftBanAsync(createdBan.Id);
        Assert.IsType<OkObjectResult>(lifted.Result);
        CheckBroadcast("PrefillAdminController.LiftBanAsync", banRecorder, serverEvents, clientEvents, failures);

        // 3. Ban by session (200 OK)
        string okSessionId = Guid.NewGuid().ToString("N")[..16];
        await SeedPrefillSessionAsync(options, okSessionId, "broadcast-session-ok");
        membersChecked++;
        banRecorder.Invocations.Clear();
        ActionResult<BannedPrefillUserDto> bySessionOk = await banController.BanBySessionAsync(
            okSessionId, new BanRequest { Reason = "test" });
        Assert.IsType<OkObjectResult>(bySessionOk.Result);
        CheckBroadcast("PrefillAdminController.BanBySessionAsync (200)", banRecorder, serverEvents, clientEvents, failures);

        // 4. Ban by session (503 cleanup incomplete after saving the ban)
        string failingSessionId = Guid.NewGuid().ToString("N")[..16];
        Guid failingUserId = await SeedPrefillSessionAsync(options, failingSessionId, "broadcast-session-503");
        (TestableSteamDaemonService failingDaemon, _, _) = PrefillCacheChangeTests.NewDaemon(options);
        failingDaemon.InjectSession(new DaemonSession
        {
            Id = failingSessionId,
            UserId = failingUserId,
            ContainerId = "container-cleanup-fail",
            ContainerName = "steam-daemon-cleanup-fail",
            IsTemporary = true,
            Status = DaemonSessionStatus.Active,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        });
        banController.HttpContext.RequestServices = new DaemonLookup { Daemons = { failingDaemon } };
        membersChecked++;
        banRecorder.Invocations.Clear();
        ActionResult<BannedPrefillUserDto> bySessionFail = await banController.BanBySessionAsync(
            failingSessionId, new BanRequest { Reason = "test" });
        ObjectResult bySessionFailObj = Assert.IsAssignableFrom<ObjectResult>(bySessionFail.Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, bySessionFailObj.StatusCode);
        CheckBroadcast("PrefillAdminController.BanBySessionAsync (503)", banRecorder, serverEvents, clientEvents, failures);

        // 5 & 6. Steam Web API key save (201) and remove (200)
        using StubHttpMessageHandler handler = new((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ValidV1Body)
            }));
        (SteamApiKeysController keyController, RecordingNotificationProxy keyRecorder) =
            BuildSteamApiKeysController(handler);

        membersChecked++;
        ActionResult<ApiKeySaveResponse> savedKey = await keyController.SaveKeyAsync(
            new SaveApiKeyRequest { ApiKey = PlaceholderKey });
        Assert.IsType<CreatedResult>(savedKey.Result);
        CheckBroadcast("SteamApiKeysController.SaveKeyAsync", keyRecorder, serverEvents, clientEvents, failures);

        membersChecked++;
        keyRecorder.Invocations.Clear();
        ActionResult<MessageResponse> removedKey = await keyController.RemoveKey();
        Assert.IsType<OkObjectResult>(removedKey.Result);
        CheckBroadcast("SteamApiKeysController.RemoveKey", keyRecorder, serverEvents, clientEvents, failures);

        // 7. Remove sign-in connection (204)
        await using TestDatabase database = await TestDatabase.CreateAsync();
        (AccessController accessController, RecordingNotificationProxy accessRecorder, string apiKey) =
            await BuildAccessControllerWithOidcLoginAsync(database);

        membersChecked++;
        IActionResult removedLogin = await accessController.RemoveLoginAsync(
            "customOidc", new RemoveLoginRequest { ApiKey = apiKey });
        Assert.IsType<NoContentResult>(removedLogin);
        CheckBroadcast("AccessController.RemoveLoginAsync", accessRecorder, serverEvents, clientEvents, failures);

        Assert.True(membersChecked == 7, $"Expected 7 family members checked, got {membersChecked}");
        Assert.True(failures.Count == 0, string.Join(" | ", failures));
    }

    private (SteamApiKeysController Controller, RecordingNotificationProxy Recorder)
        BuildSteamApiKeysController(HttpMessageHandler handler)
    {
        string stateDir = Path.Combine(_root, "steam-key-state");
        Directory.CreateDirectory(stateDir);
        StateService state = StateTestMethods.CreateStateService(stateDir);
        SteamAuthStorageService storage = (SteamAuthStorageService)typeof(StateService)
            .GetField("_steamAuthStorage", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(state)!;

        ISignalRNotificationService notifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:EnableAuthentication"] = "false"
            })
            .Build();
        ServiceProvider services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton(notifications)
            .AddSingleton<IHttpClientFactory>(new SingleHandlerHttpClients(handler))
            .AddSingleton(storage)
            .AddSingleton<ILogger<SteamWebApiService>>(NullLogger<SteamWebApiService>.Instance)
            .AddSingleton<ILogger<SteamApiKeysController>>(NullLogger<SteamApiKeysController>.Instance)
            .BuildServiceProvider();

        SteamWebApiService webApi = ActivatorUtilities.CreateInstance<SteamWebApiService>(services);
        ServiceProvider controllerServices = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton(notifications)
            .AddSingleton(webApi)
            .AddSingleton<ILogger<SteamApiKeysController>>(NullLogger<SteamApiKeysController>.Instance)
            .BuildServiceProvider();

        SteamApiKeysController controller = ActivatorUtilities.CreateInstance<SteamApiKeysController>(controllerServices);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestServices = controllerServices }
        };
        return (controller, (RecordingNotificationProxy)(object)notifications);
    }

    private async Task<(AccessController Controller, RecordingNotificationProxy Recorder, string ApiKey)>
        BuildAccessControllerWithOidcLoginAsync(TestDatabase database)
    {
        string accessDir = Path.Combine(_root, "access-state");
        Directory.CreateDirectory(accessDir);
        StateService state = StateTestMethods.CreateStateService(accessDir);

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:ApiKeyPath"] = Path.Combine(accessDir, "api_key.txt"),
                ["Security:EnableAuthentication"] = "true"
            })
            .Build();

        UserAccount owner = new()
        {
            Id = Guid.NewGuid(),
            Username = "owner",
            Role = SessionType.Admin,
            IsMainAdmin = true,
            CreatedAtUtc = DateTime.UtcNow
        };
        owner.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(owner, SeedPassword);
        UserSession session = new()
        {
            Id = Guid.NewGuid(),
            SessionTokenHash = Guid.NewGuid().ToString("N"),
            SessionType = SessionType.Admin,
            AccountId = owner.Id,
            CreatedAtUtc = DateTime.UtcNow,
            LastSeenAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddDays(1)
        };
        await using (AppDbContext context = database.Factory.CreateDbContext())
        {
            context.UserAccounts.Add(owner);
            context.UserSessions.Add(session);
            await context.SaveChangesAsync();
        }

        ApiKeyService apiKeyService = new(
            NullLogger<ApiKeyService>.Instance,
            configuration,
            pathResolver: null!);
        string apiKey = apiKeyService.GetApiKey();

        ISignalRNotificationService notifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        ServiceProvider services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IDbContextFactory<AppDbContext>>(database.Factory)
            .AddSingleton(state)
            .AddSingleton(apiKeyService)
            .AddSingleton(notifications)
            .AddSingleton(new AccountClaimWindow(NullLogger<AccountClaimWindow>.Instance))
            .AddSingleton(new OidcChallengeStore(TimeProvider.System))
            .AddSingleton<IOptionsMonitorCache<OpenIdConnectOptions>>(new OptionsCache<OpenIdConnectOptions>())
            .AddSingleton<IOptionsMonitorCache<OAuthOptions>>(new OptionsCache<OAuthOptions>())
            .AddSingleton<ILogger<AccessController>>(NullLogger<AccessController>.Instance)
            .AddSingleton(resolvedServices => ActivatorUtilities.CreateInstance<AccessService>(resolvedServices))
            .BuildServiceProvider();

        AccessService access = services.GetRequiredService<AccessService>();
        access.Apply(new AccessSetupRequest
        {
            Mode = AccountMode.Oidc,
            ApiKey = apiKey,
            Login = new LoginSetupRequest
            {
                Kind = LoginKind.CustomOidc,
                Authority = "https://login.example.test",
                ClientId = "client",
                ClientSecret = "secret"
            }
        }, null);
        OidcSettings pending = Assert.IsType<OidcSettings>(access.GetLoginSettings("customOidc", setup: true));
        Assert.True(access.PromotePendingLogin("customOidc", pending.Revision, "https://login.example.test", "owner"));
        access.Apply(new AccessSetupRequest { Mode = AccountMode.Password, ApiKey = apiKey }, null);

        AccessController controller = ActivatorUtilities.CreateInstance<AccessController>(services);
        DefaultHttpContext httpContext = new() { RequestServices = services };
        httpContext.Items["Session"] = session;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        return (controller, (RecordingNotificationProxy)(object)notifications, apiKey);
    }

    private static async Task<Guid> SeedPrefillSessionAsync(
        DbContextOptions<AppDbContext> options,
        string sessionId,
        string username)
    {
        Guid userId = Guid.NewGuid();
        await using var context = new AppDbContext(options);
        context.PrefillSessions.Add(new PrefillSession
        {
            SessionId = sessionId,
            CreatedBySessionId = userId,
            AccountUsername = username,
            Status = PrefillSessionStatus.Active,
            IsPersistent = false,
            CreatedAtUtc = DateTime.UtcNow.AddMinutes(-10),
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
            LastLoginAtUtc = DateTime.UtcNow.AddMinutes(-10)
        });
        await context.SaveChangesAsync();
        return userId;
    }

    internal static void CheckBroadcast(
        string actionName,
        RecordingNotificationProxy recorder,
        HashSet<string> serverEvents,
        HashSet<string> clientEvents,
        List<string> failures)
    {
        List<string> sentEvents = recorder.Invocations
            .Select(ExtractEventName)
            .OfType<string>()
            .ToList();

        if (sentEvents.Count == 0)
        {
            failures.Add($"{actionName} sent no SignalR notification");
            return;
        }

        foreach (string eventName in sentEvents)
        {
            if (!serverEvents.Contains(eventName))
            {
                failures.Add($"{actionName} sent unregistered SignalREvents name '{eventName}'");
            }
            if (!clientEvents.Contains(eventName))
            {
                failures.Add($"{actionName} sent event '{eventName}' missing from SIGNALR_EVENTS in types.ts");
            }
        }
    }

    internal static string? ExtractEventName((string Method, object?[] Args) call)
    {
        if (call.Method == nameof(ISignalRNotificationService.NotifyGroupAsync))
        {
            return call.Args.Length >= 2 ? call.Args[1] as string : null;
        }

        if (call.Method.StartsWith("Notify", StringComparison.Ordinal))
        {
            return call.Args.Length >= 1 ? call.Args[0] as string : null;
        }

        return null;
    }

    internal static HashSet<string> ReadServerEventNames() =>
        typeof(SignalREvents)
            .GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .Where(field => field.IsLiteral && !field.IsInitOnly && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToHashSet(StringComparer.Ordinal);

    internal static HashSet<string> ReadClientEventNames()
    {
        string repoRoot = FindRepoRoot();
        string typesPath = Path.Combine(repoRoot, "Web", "src", "contexts", "SignalRContext", "types.ts");
        string content = File.ReadAllText(typesPath);
        Match arrayMatch = Regex.Match(
            content,
            @"export const SIGNALR_EVENTS = \[(?<body>[\s\S]*?)\] as const;",
            RegexOptions.CultureInvariant);
        Assert.True(arrayMatch.Success, $"Could not locate SIGNALR_EVENTS in {typesPath}");
        return Regex.Matches(arrayMatch.Groups["body"].Value, @"'([^']+)'", RegexOptions.CultureInvariant)
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "lancache-manager.sln")))
            {
                return current.FullName;
            }
            current = current.Parent;
        }

        throw new InvalidOperationException($"Could not locate lancache-manager.sln above {AppContext.BaseDirectory}");
    }
}
