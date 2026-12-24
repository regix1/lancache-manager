using System.Reflection;
using System.Text;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.PersistentLoginSessionPinningTests;

namespace LancacheManager.Tests;

public sealed class DaemonLostConnectionRouteTests
{
    private const string FileSystemStageKey = "errors.http.fileSystem";

    [Fact]
    public async Task DroppedConnectionAcrossDaemonRoutesReturnsDaemonFailureNotFileSystemErrorAsync()
    {
        (IDaemonClient client, RecordingDaemonClientProxy recorder) = CreateRecordingClient(challenge: null);
        recorder.FailLoginDispatch = true;
        recorder.ProvideCredential = _ => throw new IOException("Connection closed");
        recorder.Games = () => throw new IOException("Connection closed");
        recorder.SetSelectedApps = (_, _) => throw new IOException("Connection closed");

        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"lost_connection_routes_{Guid.NewGuid():N}")
            .Options;
        var contexts = new TestDbContextFactory(dbOptions);
        (TestableSteamDaemonService daemon, DaemonSession persistentSession) = TestableSteamDaemonService.CreateSessionWithClient(
            client,
            isPersistent: true,
            contexts: contexts);
        using TestableSteamDaemonService disposedDaemon = daemon;

        Guid ownerId = Guid.NewGuid();
        var userSession = new DaemonSession
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            UserId = ownerId,
            Status = DaemonSessionStatus.Active,
            IsPersistent = false,
            AuthState = DaemonAuthState.NotAuthenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            Client = client
        };
        daemon.InjectSession(userSession);

        var caller = new UserSession
        {
            Id = ownerId,
            AccountId = Guid.NewGuid(),
            SessionType = SessionType.Admin
        };

        var sessionController = new SteamDaemonController(
            daemon,
            NullLogger<SteamDaemonController>.Instance,
            stateService: null!,
            userPreferencesService: null!)
        {
            ControllerContext = CreateControllerContext(caller)
        };

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:EnableAuthentication"] = "true"
            })
            .Build();
        await using ServiceProvider requestServices = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IDbContextFactory<AppDbContext>>(contexts)
            .BuildServiceProvider();
        var persistentController = new PersistentPrefillController(
            new SingleDaemonServiceProvider(daemon),
            DispatchProxy.Create<IStateService, NullReturningProxy>(),
            new PrefillCacheService(contexts, NullLogger<PrefillCacheService>.Instance),
            NullLogger<PersistentPrefillController>.Instance)
        {
            ControllerContext = CreateControllerContext(caller, requestServices)
        };

        CredentialChallenge passwordChallenge = NewChallenge("chal-password", "password");
        (string Name, string Path, Func<Task> Invoke)[] routes =
        [
            ("DaemonControllerBase.GetOwnedGamesAsync", "/api/steam-daemon/sessions/games",
                () => sessionController.GetOwnedGamesAsync(userSession.Id, CancellationToken.None)),
            ("DaemonControllerBase.SetSelectedAppsAsync", "/api/steam-daemon/sessions/selected-apps",
                () => sessionController.SetSelectedAppsAsync(userSession.Id, new SetSelectedAppsRequest { AppIds = ["10"] })),
            ("DaemonControllerBase.StartLoginAsync", "/api/steam-daemon/sessions/login",
                () => sessionController.StartLoginAsync(userSession.Id, new SessionLoginRequest { LoginId = Guid.NewGuid() })),
            ("DaemonControllerBase.ProvideCredentialAsync", "/api/steam-daemon/sessions/credential",
                () => sessionController.ProvideCredentialAsync(userSession.Id, new SessionCredentialRequest
                {
                    Challenge = passwordChallenge,
                    Credential = "secret"
                })),
            ("PersistentPrefillController.GetGamesAsync", "/api/system/prefill/persistent/games",
                () => persistentController.GetGamesAsync(PrefillPlatform.Steam, CancellationToken.None, expectedSessionId: persistentSession.Id)),
            ("PersistentPrefillController.SetSelectedAppsAsync", "/api/system/prefill/persistent/selected-apps",
                () => persistentController.SetSelectedAppsAsync(new PersistentSelectedAppsRequest
                {
                    Service = PrefillPlatform.Steam,
                    SessionId = persistentSession.Id,
                    AppIds = ["10"]
                })),
            ("PersistentPrefillController.StartLoginAsync", "/api/system/prefill/persistent/login",
                () => persistentController.StartLoginAsync(new PersistentLoginRequest
                {
                    Service = PrefillPlatform.Steam,
                    SessionId = persistentSession.Id,
                    LoginId = Guid.NewGuid()
                }, CancellationToken.None)),
            ("PersistentPrefillController.ProvideCredentialAsync", "/api/system/prefill/persistent/credential",
                () => persistentController.ProvideCredentialAsync(new PersistentProvideCredentialRequest
                {
                    Service = PrefillPlatform.Steam,
                    SessionId = persistentSession.Id,
                    Challenge = passwordChallenge,
                    Credential = "secret"
                }))
        ];

        Assert.NotEmpty(routes);
        var failures = new List<string>();
        foreach ((string name, string path, Func<Task> invoke) in routes)
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Path = path;
            using var body = new MemoryStream();
            httpContext.Response.Body = body;

            var middleware = new GlobalExceptionMiddleware(
                async _ => await invoke(),
                NullLogger<GlobalExceptionMiddleware>.Instance,
                new HostingEnvironment { EnvironmentName = Environments.Production });

            await middleware.InvokeAsync(httpContext);

            string responseJson = Encoding.UTF8.GetString(body.ToArray());
            string? stageKey = null;
            if (body.Length > 0)
            {
                using JsonDocument document = JsonDocument.Parse(responseJson);
                if (document.RootElement.TryGetProperty("stageKey", out JsonElement stageElement))
                {
                    stageKey = stageElement.GetString();
                }
            }

            if (httpContext.Response.StatusCode != StatusCodes.Status503ServiceUnavailable
                || string.Equals(stageKey, FileSystemStageKey, StringComparison.Ordinal)
                || stageKey?.StartsWith("errors.prefill.", StringComparison.Ordinal) != true)
            {
                failures.Add($"{name}: status={httpContext.Response.StatusCode}, stageKey={stageKey ?? "null"}, body={responseJson}");
            }
        }

        Assert.True(
            failures.Count == 0,
            "Dropped daemon connections answered with the wrong HTTP status or stage key:\n" + string.Join("\n", failures));
    }

    private static ControllerContext CreateControllerContext(UserSession caller, IServiceProvider? services = null)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["Session"] = caller;
        if (services is not null)
        {
            httpContext.RequestServices = services;
        }
        return new ControllerContext { HttpContext = httpContext };
    }
}
