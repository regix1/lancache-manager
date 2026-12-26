using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // An administrator turns one prefill service off for a guest who has a prefill running on every service. The page
    // takes that service away from the guest, so nobody but the administrator could stop its download anymore: it ends
    // with the switch. The guest's other services stay on, and another guest keeps the same service.
    [Fact]
    public async Task TurningOffOneServiceOfAGuest_StopsOnlyThatServicesPrefillAsync()
    {
        PrefillPlatform[] platforms = Enum.GetValues<PrefillPlatform>();
        Assert.NotEmpty(platforms);
        var wrong = new List<string>();
        foreach (PrefillPlatform turnedOff in platforms)
        {
            var (_, contexts) = NewDatabase();
            var history = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
            DaemonDeps deps = MakeDeps(contexts, history, Config(PersistenceMode.FullPersistence, true));
            Guid guest = await SeedGuestAsync(contexts);
            Guid otherGuest = await SeedGuestAsync(contexts);
            var gateways = new Dictionary<PrefillPlatform, RecordingContainerGateway>();
            var daemons = new Dictionary<PrefillPlatform, PrefillDaemonServiceBase>();
            var prefills = new List<(PrefillPlatform Platform, bool Others, DaemonSession Session)>();
            foreach (PrefillPlatform platform in platforms)
            {
                gateways[platform] = new RecordingContainerGateway();
                daemons[platform] = BuildDaemon(platform, deps, gateways[platform]);
                foreach (Guid owner in new[] { guest, otherGuest })
                {
                    DaemonSession session = AddGuest(daemons[platform], gateways[platform], owner);
                    session.Platform = platform.ToString();
                    await history.CreateSessionAsync(
                        session.Id, owner, session.ContainerId, session.ContainerName, session.ExpiresAt, DateTime.UtcNow, session.Platform);
                    prefills.Add((platform, owner == otherGuest, session));
                }
            }
            (ServiceProvider services, SessionService sessions, SessionsController page) = CreateGuestControllers(contexts, deps,
            [
                daemons[PrefillPlatform.Steam], daemons[PrefillPlatform.Epic], daemons[PrefillPlatform.Xbox],
                daemons[PrefillPlatform.BattleNet], daemons[PrefillPlatform.Riot]
            ]);
            await using ServiceProvider app = services;
            HttpContext request = page.HttpContext;
            request.RequestServices = app;
            var controller = new AuthController(
                sessions,
                NullLogger<AuthController>.Instance,
                contexts,
                stateService: null!,
                deps.Notifications,
                apiKeyService: null!,
                passwordHasher: null!,
                accountLockout: null!,
                identityAuditService: null!)
            {
                ControllerContext = new ControllerContext { HttpContext = request }
            };

            ActionResult<GuestPrefillToggleResponse> answer = await controller.ToggleGuestPrefillAsync(
                guest, new GuestPrefillToggleRequest { Enabled = false }, turnedOff.ToString().ToLowerInvariant());

            GuestPrefillToggleResponse saved = Assert.IsType<GuestPrefillToggleResponse>(
                Assert.IsType<OkObjectResult>(answer.Result).Value);
            Assert.Null(saved.PrefillExpiresAt);
            foreach ((PrefillPlatform platform, bool others, DaemonSession session) in prefills)
            {
                bool runs = gateways[platform].ContainsContainer(session.ContainerId);
                bool ends = platform == turnedOff && !others;
                if (runs == ends)
                {
                    wrong.Add($"{turnedOff} turned off: {(others ? "another" : "the")} guest's {platform} prefill "
                        + (runs ? "still runs" : "was stopped too"));
                }
            }
        }
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }
}
