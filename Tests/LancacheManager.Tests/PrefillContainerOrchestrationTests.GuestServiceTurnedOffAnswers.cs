using System.Net;
using System.Reflection;
using Docker.DotNet;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // A Steam and an Epic prefill of one session, and the page that turns one of the two services off for it.
    private sealed record TwoServicePrefills(
        ServiceProvider App,
        AuthController Page,
        IDbContextFactory<AppDbContext> Contexts,
        PrefillDaemonServiceBase Steam,
        RecordingContainerGateway SteamGateway,
        DaemonSession SteamPrefill,
        RecordingContainerGateway EpicGateway,
        DaemonSession EpicPrefill,
        EventRecordingNotificationsProxy Pushes,
        Guid Owner)
    {
        public async Task<ActionResult?> TurnOffAsync(string service) =>
            (await Page.ToggleGuestPrefillAsync(Owner, new GuestPrefillToggleRequest { Enabled = false }, service)).Result;

        public async Task<UserSession> OwnerRowAsync()
        {
            await using AppDbContext context = await Contexts.CreateDbContextAsync();
            return await context.UserSessions.AsNoTracking().SingleAsync((UserSession session) => session.Id == Owner);
        }
    }

    private async Task<TwoServicePrefills> StartTwoPrefillsAsync(SessionType ownerType)
    {
        (_, IDbContextFactory<AppDbContext> contexts) = NewDatabase();
        var history = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        ISignalRNotificationService pushes = DispatchProxy.Create<ISignalRNotificationService, EventRecordingNotificationsProxy>();
        DaemonDeps deps = MakeDeps(contexts, history, Config(PersistenceMode.FullPersistence, true), notifications: pushes);
        Guid owner = await SeedGuestAsync(contexts, (UserSession session) => session.SessionType = ownerType);
        var steamGateway = new RecordingContainerGateway();
        var epicGateway = new RecordingContainerGateway();
        PrefillDaemonServiceBase steam = BuildDaemon(PrefillPlatform.Steam, deps, steamGateway);
        PrefillDaemonServiceBase epic = BuildDaemon(PrefillPlatform.Epic, deps, epicGateway);
        (ServiceProvider app, SessionService sessions, SessionsController sessionsPage) = CreateGuestControllers(contexts, deps,
        [
            steam, epic,
            BuildDaemon(PrefillPlatform.Xbox, deps, new RecordingContainerGateway()),
            BuildDaemon(PrefillPlatform.BattleNet, deps, new RecordingContainerGateway()),
            BuildDaemon(PrefillPlatform.Riot, deps, new RecordingContainerGateway())
        ]);
        HttpContext request = sessionsPage.HttpContext;
        request.RequestServices = app;
        var page = new AuthController(sessions, NullLogger<AuthController>.Instance, contexts, stateService: null!, deps.Notifications,
            apiKeyService: null!, passwordHasher: null!, accountLockout: null!, identityAuditService: null!)
        {
            ControllerContext = new ControllerContext { HttpContext = request }
        };
        return new TwoServicePrefills(app, page, contexts, steam, steamGateway, AddGuest(steam, steamGateway, owner),
            epicGateway, AddGuest(epic, epicGateway, owner), (EventRecordingNotificationsProxy)(object)pushes, owner);
    }

    // The container is still there, so the answer is an error that says where to stop it. The access is off, and the
    // session stays listed for that Stop.
    [Fact]
    public async Task TurningOffAServiceWhoseContainerStays_AnswersThatThePrefillStillRunsAsync()
    {
        TwoServicePrefills scene = await StartTwoPrefillsAsync(SessionType.Guest);
        await using ServiceProvider app = scene.App;
        scene.SteamGateway.FailNextRemoveContainer(new DockerApiException(HttpStatusCode.Conflict, "removal already in progress"));

        ObjectResult answer = Assert.IsType<ObjectResult>(await scene.TurnOffAsync("steam"));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, answer.StatusCode);
        Assert.Equal("errors.prefill.accessOffCleanupIncomplete", Assert.IsType<ErrorResponse>(answer.Value).StageKey);
        Assert.Null((await scene.OwnerRowAsync()).SteamPrefillExpiresAtUtc);
        Assert.Same(scene.SteamPrefill, Assert.Single(scene.Steam.GetAllSessions(includeTerminating: true)));
        Assert.True(scene.EpicGateway.ContainsContainer(scene.EpicPrefill.ContainerId));

        await scene.Steam.TerminateSessionAsync(scene.SteamPrefill.Id, force: true);

        Assert.Empty(scene.Steam.GetAllSessions(includeTerminating: true));
        Assert.False(scene.SteamGateway.ContainsContainer(scene.SteamPrefill.ContainerId));
    }

    // The access that is taken away and the prefill that ends belong to the same service, whatever name the caller uses.
    [Theory]
    [InlineData("epic")]
    [InlineData("epicgames")]
    [InlineData(" Epic ")]
    public async Task TurningOffEpicUnderAnyOfItsNames_LeavesSteamAloneAsync(string name)
    {
        TwoServicePrefills scene = await StartTwoPrefillsAsync(SessionType.Guest);
        await using ServiceProvider app = scene.App;
        scene.EpicPrefill.SubscribedConnections.Add("guest page");

        Assert.IsType<OkObjectResult>(await scene.TurnOffAsync(name));

        UserSession owner = await scene.OwnerRowAsync();
        Assert.Null(owner.EpicPrefillExpiresAtUtc);
        Assert.NotNull(owner.SteamPrefillExpiresAtUtc);
        Assert.False(scene.EpicGateway.ContainsContainer(scene.EpicPrefill.ContainerId));
        Assert.True(scene.SteamGateway.ContainsContainer(scene.SteamPrefill.ContainerId));
        // The guest's page says that the access ended, not that somebody pressed Stop.
        object ended = Assert.Single(scene.Pushes.Arguments, (object?[] call) => call is ["guest page", SignalREvents.EpicSessionEnded, _])[2]!;
        Assert.Equal("signalr.prefillSession.accessEnded", ended.GetType().GetProperty("reasonKey")!.GetValue(ended));
    }

    // An account needs no such access, so its prefill goes on.
    [Fact]
    public async Task TurningOffAServiceForAnAccountsSession_LeavesItsPrefillAloneAsync()
    {
        TwoServicePrefills scene = await StartTwoPrefillsAsync(SessionType.User);
        await using ServiceProvider app = scene.App;

        Assert.IsType<OkObjectResult>(await scene.TurnOffAsync("steam"));

        Assert.True(scene.SteamGateway.ContainsContainer(scene.SteamPrefill.ContainerId));
        Assert.True(scene.EpicGateway.ContainsContainer(scene.EpicPrefill.ContainerId));
    }
}
