using Docker.DotNet.Models;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    private const int FullHours = 3;

    public static TheoryData<PrefillPlatform> GuestServices() => new(Enum.GetValues<PrefillPlatform>());

    // A guest's prefill ends when the first of three times is over: the full duration, the guest's right for that
    // service, and the guest's session. The container's own limit stays the full duration, because it cannot be
    // changed once the container runs and an admin may extend the right.
    [Theory]
    [MemberData(nameof(GuestServices))]
    public async Task AGuestsPrefillEndsWithTheFirstOfItsThreeTimesAsync(PrefillPlatform service)
    {
        var wrong = new List<string>();
        foreach ((string first, int rightMinutes, int sessionMinutes, int endMinutes) in new[]
        {
            ("the right", 30, 600, 30),
            ("the guest session", 120, 30, 30),
            ("the full duration", 600, 600, FullHours * 60)
        })
        {
            GuestPrefillScene scene = await OpenGuestPrefillAsync(service, rightMinutes, sessionMinutes);
            await using ServiceProvider app = scene.App;

            string? limit = (await scene.Containers.InspectContainerAsync(scene.ContainerId, CancellationToken.None))
                .Config.Env.SingleOrDefault(line => line.StartsWith("PREFILL_MAX_LIFETIME_SECONDS=", StringComparison.Ordinal));
            if (limit != $"PREFILL_MAX_LIFETIME_SECONDS={FullHours * 3600}")
                wrong.Add($"{first} ends first: the container's own limit is '{limit}', not the full duration");
            if (!await scene.RunsAfterAsync(endMinutes - 2))
                wrong.Add($"{first} ends first, after {endMinutes} minutes: the prefill was stopped before that");
            if (await scene.RunsAfterAsync(endMinutes + 2))
                wrong.Add($"{first} ends first, after {endMinutes} minutes: the prefill still runs after that");
        }

        Assert.True(wrong.Count == 0, $"{service}: " + string.Join("; ", wrong));
    }

    // The guest's right ends after 30 minutes and an admin turns it on again, which gives it the full duration from
    // then. The guest session ends after 60 minutes, so the prefill ends there. The three steps are the guest's
    // start, the admin's extension and the passing of the old end, in each order they can happen in.
    [Theory]
    [MemberData(nameof(GuestServices))]
    public async Task AnExtendedRightMovesTheEndOfARunningPrefillAsync(PrefillPlatform service)
    {
        var wrong = new List<string>();

        GuestPrefillScene running = await OpenGuestPrefillAsync(service, rightMinutes: 30, sessionMinutes: 60);
        await using (running.App)
        {
            await running.ExtendRightAsync();
            if (!await running.RunsAfterAsync(32))
                wrong.Add("extended while it runs: the prefill was stopped at the old end of the right");
            if (await running.RunsAfterAsync(62))
                wrong.Add("extended while it runs: the prefill still runs after the guest session ended");
        }

        GuestPrefillScene before = await OpenGuestPrefillAsync(service, rightMinutes: 30, sessionMinutes: 60, extendFirst: true);
        await using (before.App)
        {
            if (!await before.RunsAfterAsync(32))
                wrong.Add("extended before the start: the prefill was stopped at the old end of the right");
            if (await before.RunsAfterAsync(62))
                wrong.Add("extended before the start: the prefill still runs after the guest session ended");
        }

        GuestPrefillScene late = await OpenGuestPrefillAsync(service, rightMinutes: 30, sessionMinutes: 60);
        await using (late.App)
        {
            bool stopped = !await late.RunsAfterAsync(32);
            await late.ExtendRightAsync();
            if (!stopped || late.Containers.ContainsContainer(late.ContainerId))
                wrong.Add("extended after the old end: the prefill still runs although its time was over");
        }

        Assert.True(wrong.Count == 0, $"{service}: " + string.Join("; ", wrong));
    }

    // The guest session goes on and the right for Epic too, but the right for Steam is over. The open Steam page may do
    // nothing more with its prefill, also before the next clean-up has stopped it.
    [Fact]
    public async Task AnOpenPageOfAnEndedRightControlsNoPrefillAsync()
    {
        GuestPrefillScene scene = await OpenGuestPrefillAsync(PrefillPlatform.Steam, rightMinutes: 30, sessionMinutes: 600);
        await using ServiceProvider app = scene.App;
        SteamDaemonHub hub = ActivatorUtilities.CreateInstance<SteamDaemonHub>(app);
        hub.Context = new GuestHubContext(new DefaultHttpContext(), scene.Guest);
        string prefill = Assert.Single(app.GetRequiredService<SteamDaemonService>().GetUserSessions(scene.Guest)).Id;
        await using (AppDbContext context = await app.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            UserSession guest = await context.UserSessions.SingleAsync(row => row.Id == scene.Guest);
            guest.SteamPrefillExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
            guest.EpicPrefillExpiresAtUtc = DateTime.UtcNow.AddHours(1);
            await context.SaveChangesAsync();
        }

        Exception? cleared = await Record.ExceptionAsync(() => hub.ClearCacheAsync(prefill));
        Exception? read = await Record.ExceptionAsync(() => hub.GetSelectedAppsStatusAsync(prefill));

        Assert.True(cleared is HubException, "the guest's right for Steam is over, but the open page still cleared the prefill's cache");
        Assert.True(read is HubException, "the guest's right for Steam is over, but the open page still read the selected games");
    }

    private sealed record GuestPrefillScene(
        ServiceProvider App, RecordingContainerGateway Containers, PrefillPlatform Service, Guid Guest, UserSession Admin,
        DateTime StartedAtUtc)
    {
        public string ContainerId { get; set; } = string.Empty;

        /// <summary>Lets the time move to this many minutes after the start and says whether the prefill still runs.</summary>
        public async Task<bool> RunsAfterAsync(int minutes)
        {
            await PrefillDaemonServiceBase.ResolveDaemon(App, Service)!
                .ProcessSessionExpiryAsync(StartedAtUtc.AddMinutes(minutes), CancellationToken.None);
            return Containers.ContainsContainer(ContainerId);
        }

        /// <summary>The admin turns the guest's right on again on the Users page.</summary>
        public async Task ExtendRightAsync()
        {
            var request = new DefaultHttpContext { RequestServices = App };
            request.Items["Session"] = Admin;
            AuthController controller = ActivatorUtilities.CreateInstance<AuthController>(App);
            controller.ControllerContext = new ControllerContext { HttpContext = request };
            ActionResult<GuestPrefillToggleResponse> answer = await controller.ToggleGuestPrefillAsync(
                Guest, new GuestPrefillToggleRequest { Enabled = true }, Service.ToString().ToLowerInvariant());
            Assert.IsType<OkObjectResult>(answer.Result);
        }
    }

    /// <summary>
    /// Opens a prefill for this session through the hub method the Prefill page calls. The connection carries
    /// <paramref name="cookies"/>, the browser's cookie header, when there is one.
    /// </summary>
    internal static Task<CreateSessionResult> OpenPrefillAsync(
        IServiceProvider app, PrefillPlatform service, Guid person, string? cookies = null)
    {
        return service switch
        {
            PrefillPlatform.Steam => HubOf<SteamDaemonHub>().OpenSessionAsync(),
            PrefillPlatform.Epic => HubOf<EpicPrefillDaemonHub>().OpenSessionAsync(),
            PrefillPlatform.BattleNet => HubOf<BattleNetDaemonHub>().OpenSessionAsync(),
            PrefillPlatform.Riot => HubOf<RiotDaemonHub>().OpenSessionAsync(),
            PrefillPlatform.Xbox => HubOf<XboxPrefillDaemonHub>().OpenSessionAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(service))
        };

        T HubOf<T>() where T : Hub
        {
            T hub = ActivatorUtilities.CreateInstance<T>(app);
            var request = new DefaultHttpContext();
            request.Request.Headers.Cookie = cookies;
            hub.Context = new GuestHubContext(request, person);
            return hub;
        }
    }

    /// <summary>A guest whose right and session end after these minutes opens a prefill as the Prefill page does.</summary>
    private async Task<GuestPrefillScene> OpenGuestPrefillAsync(
        PrefillPlatform service, int rightMinutes, int sessionMinutes, bool extendFirst = false)
    {
        (_, IDbContextFactory<AppDbContext> contexts) = NewDatabase();
        var containers = new RecordingContainerGateway();
        (ServiceProvider app, StateService state, UserAccount owner) =
            await NewGuestStartAppAsync(contexts, authenticationEnabled: true, containers);
        state.SetGuestPrefillDurationHours(FullHours);
        state.SetEpicGuestPrefillDurationHours(FullHours);
        state.SetBattleNetGuestPrefillDurationHours(FullHours);
        state.SetRiotGuestPrefillDurationHours(FullHours);
        state.SetXboxGuestPrefillDurationHours(FullHours);
        DateTime now = DateTime.UtcNow;
        Guid guest = await SeedGuestAsync(contexts, row =>
        {
            row.ExpiresAtUtc = now.AddMinutes(sessionMinutes);
            FailedGuestPrefillSaveGivesNoRightTests.SetRight(row, service, now.AddMinutes(rightMinutes));
        });
        UserSession admin = (await app.GetRequiredService<SessionService>()
            .CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
        var scene = new GuestPrefillScene(app, containers, service, guest, admin, now);
        if (extendFirst)
            await scene.ExtendRightAsync();

        CreateSessionResult opened = await OpenPrefillAsync(app, service, guest);

        Assert.True(opened.Session is not null, $"the guest's {service} prefill did not start: {opened.StageKey}");
        IList<ContainerListResponse> started = await containers.ListContainersAsync(
            new ContainersListParameters { All = true }, CancellationToken.None);
        scene.ContainerId = Assert.Single(started).ID;
        return scene;
    }
}
