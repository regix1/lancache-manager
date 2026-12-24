using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.DaemonClientConnectionLifecycleTests;
using static LancacheManager.Tests.PersistentLoginSessionPinningTests;

namespace LancacheManager.Tests;

/// <summary>
/// A daemon whose account was signed out refuses to store a game selection with the code <c>auth-lost</c>. Both save
/// routes, the Prefill page's and the always-on container's, answer that the account is signed out, so the game picker
/// can say it instead of "An unexpected error occurred".
/// </summary>
public sealed class DaemonSelectedAppsSignedOutTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveOfThePicksAfterASignOutAnswersThatTheAccountIsSignedOutAsync(bool persistent)
    {
        using var script = new ScriptedDaemon(_ => new Reply(false, "auth-lost"));
        var contexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"selected_apps_signed_out_{Guid.NewGuid():N}")
            .Options);
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(script.Client, persistent, contexts: contexts);
        using TestableSteamDaemonService disposedDaemon = daemon;
        using var body = new MemoryStream();
        var httpContext = new DefaultHttpContext();
        httpContext.Items["Session"] = new UserSession { Id = session.UserId, SessionType = SessionType.Admin };
        httpContext.Response.Body = body;
        var controllerContext = new ControllerContext { HttpContext = httpContext };

        Task SaveAsync() => persistent
            ? new PersistentPrefillController(
                new SingleDaemonServiceProvider(daemon),
                DispatchProxy.Create<IStateService, NullReturningProxy>(),
                new PrefillCacheService(contexts, NullLogger<PrefillCacheService>.Instance),
                NullLogger<PersistentPrefillController>.Instance)
            { ControllerContext = controllerContext }
                .SetSelectedAppsAsync(new PersistentSelectedAppsRequest
                {
                    Service = PrefillPlatform.Steam,
                    SessionId = session.Id,
                    AppIds = ["10"]
                })
            : new SteamDaemonController(
                daemon,
                NullLogger<SteamDaemonController>.Instance,
                stateService: null!,
                userPreferencesService: null!)
            { ControllerContext = controllerContext }
                .SetSelectedAppsAsync(session.Id, new SetSelectedAppsRequest { AppIds = ["10"] });

        var middleware = new GlobalExceptionMiddleware(
            _ => SaveAsync(),
            NullLogger<GlobalExceptionMiddleware>.Instance,
            new HostingEnvironment { EnvironmentName = Environments.Production });

        await middleware.InvokeAsync(httpContext).WaitAsync(Bound);

        Assert.Equal(["set-selected-apps"], script.Commands);
        using JsonDocument answer = JsonDocument.Parse(body.ToArray());
        Assert.Equal("errors.steam.signInLost", answer.RootElement.GetProperty("stageKey").GetString());
    }
}
