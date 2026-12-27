using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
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
    // An admin bans a game account by its name while that account prefills. The prefill ends with the ban, on every
    // service that signs in with a name, and the prefill of another name goes on.
    [Theory]
    [InlineData(PrefillPlatform.Steam)]
    [InlineData(PrefillPlatform.Epic)]
    [InlineData(PrefillPlatform.Xbox)]
    public async Task ABanByNameEndsTheRunningPrefillOfThatNameAsync(PrefillPlatform service)
    {
        (DbContextOptions<AppDbContext> options, IDbContextFactory<AppDbContext> contexts) = NewDatabase();
        var history = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        var containers = new RecordingContainerGateway();
        using PrefillDaemonServiceBase daemon = BuildDaemon(
            service, MakeDeps(contexts, history, Config(PersistenceMode.FullPersistence, true)), containers);
        DaemonSession banned = await SignedInAsync("Banned-Player");
        DaemonSession other = await SignedInAsync("other-player");
        DaemonSession alwaysOn = await SignedInAsync("Banned-Player", persistent: true);
        (PrefillAdminController controller, _) = PrefillCacheChangeTests.NewController(options);
        controller.HttpContext.Items["Session"] = new UserSession { Id = Guid.NewGuid(), SessionType = SessionType.Admin };
        controller.HttpContext.RequestServices = new DaemonLookup { Daemons = { daemon } };

        ActionResult<BannedPrefillUserDto> answer =
            await controller.BanByUsernameAsync(new BanByUsernameRequest { Username = "banned-player" });

        Assert.IsType<OkObjectResult>(answer.Result);
        Assert.False(
            containers.ContainsContainer(banned.ContainerId!),
            $"the {service} prefill of the banned name still runs after the ban was saved");
        Assert.True(containers.ContainsContainer(other.ContainerId!), $"the ban stopped the {service} prefill of another name");
        Assert.True(containers.ContainsContainer(alwaysOn.ContainerId!), $"the ban stopped the always-on {service} container");

        async Task<DaemonSession> SignedInAsync(string username, bool persistent = false)
        {
            DaemonSession session = AddGuest(
                daemon, containers, await SeedGuestAsync(contexts), temporary: !persistent, persistent: persistent);
            session.Username = username;
            session.AuthState = DaemonAuthState.Authenticated;
            session.Platform = service.ToString();
            await history.CreateSessionAsync(
                session.Id, session.UserId, session.ContainerId, session.ContainerName, session.ExpiresAt, DateTime.UtcNow, service.ToString());
            await history.SetUsernameAsync(session.Id, username);
            return session;
        }
    }

    // One account prefills from two services in one browser and from a third on another device. The admin bans it by the
    // Riot prefill. The other two end with the ban, and no open page is handed its running prefill back.
    [Fact]
    public async Task ABannedAccountKeepsNoOtherRunningPrefillAsync()
    {
        (DbContextOptions<AppDbContext> options, IDbContextFactory<AppDbContext> contexts) = NewDatabase();
        var containers = new RecordingContainerGateway();
        (ServiceProvider app, _, _) = await NewGuestStartAppAsync(contexts, authenticationEnabled: true, containers);
        await using ServiceProvider services = app;
        var account = new UserAccount
        {
            Id = Guid.NewGuid(), Username = "member", Role = SessionType.User, CreatedAtUtc = DateTime.UtcNow, PasswordHash = "not-used-here"
        };
        await using (AppDbContext context = await contexts.CreateDbContextAsync())
        {
            context.UserAccounts.Add(account);
            await context.SaveChangesAsync();
        }
        SessionService sessions = app.GetRequiredService<SessionService>();
        Guid browser = (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account)).Session.Id;
        Guid device = (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account)).Session.Id;
        string named = await StartedAsync(app, PrefillPlatform.Riot, browser);
        await StartedAsync(app, PrefillPlatform.BattleNet, browser);
        await StartedAsync(app, PrefillPlatform.Epic, device);

        await BanAsync(options, app, named);

        var wrong = new List<string>();
        foreach ((PrefillPlatform service, Guid person) in new[]
        {
            (PrefillPlatform.Riot, browser), (PrefillPlatform.BattleNet, browser), (PrefillPlatform.Epic, device)
        })
        {
            if (PrefillDaemonServiceBase.ResolveDaemon(app, service)!.GetUserSessions(person).Any())
                wrong.Add($"the {service} prefill still runs");
            CreateSessionResult opened = await OpenPrefillAsync(app, service, person);
            if (opened.StageKey != "errors.prefill.banned")
                wrong.Add($"opening {service} again was {(opened.Session is null ? $"refused with {opened.StageKey}" : "allowed")}");
        }
        Assert.True(wrong.Count == 0, "after the ban of the account: " + string.Join("; ", wrong));
    }

    // With sign-in off every browser is the same shared session, so a ban of that session would ban everybody.
    [Fact]
    public async Task WithSignInOffABanLocksNobodyElseOutAsync()
    {
        (DbContextOptions<AppDbContext> options, IDbContextFactory<AppDbContext> contexts) = NewDatabase();
        var containers = new RecordingContainerGateway();
        (ServiceProvider app, _, _) = await NewGuestStartAppAsync(contexts, authenticationEnabled: false, containers);
        await using ServiceProvider services = app;
        Guid everybody = (await app.GetRequiredService<SessionService>()
            .GetOrCreateAuthDisabledAdminSessionAsync(new DefaultHttpContext()))!.Value.Session.Id;
        DaemonSession alwaysOn = AddGuest(
            app.GetRequiredService<BattleNetDaemonService>(), containers, ScheduledPrefillConstants.DeriveSystemUserId(),
            temporary: false, persistent: true);
        string named = await StartedAsync(app, PrefillPlatform.BattleNet, everybody);

        await BanAsync(options, app, named);

        foreach (PrefillPlatform service in Enum.GetValues<PrefillPlatform>())
        {
            CreateSessionResult opened = await OpenPrefillAsync(app, service, everybody);
            Assert.True(opened.Session is not null, $"after one ban nobody can open a {service} prefill: {opened.StageKey}");
        }
        Assert.True(containers.ContainsContainer(alwaysOn.ContainerId), "the ban stopped the always-on container");
    }

    private static async Task<string> StartedAsync(IServiceProvider app, PrefillPlatform service, Guid person)
    {
        CreateSessionResult opened = await OpenPrefillAsync(app, service, person);
        Assert.True(opened.Session is not null, $"the {service} prefill did not start: {opened.StageKey}");
        return opened.Session.Id;
    }

    /// <summary>The admin bans the person of this prefill on the Prefill Sessions page.</summary>
    private static async Task BanAsync(DbContextOptions<AppDbContext> options, IServiceProvider app, string prefillId)
    {
        (PrefillAdminController controller, _) = PrefillCacheChangeTests.NewController(options);
        controller.HttpContext.Items["Session"] = new UserSession { Id = Guid.NewGuid(), SessionType = SessionType.Admin };
        controller.HttpContext.RequestServices = app;
        await controller.BanBySessionAsync(prefillId, new BanRequest());
    }
}
