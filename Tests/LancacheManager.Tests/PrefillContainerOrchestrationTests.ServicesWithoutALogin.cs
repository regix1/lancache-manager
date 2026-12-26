using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Battle.net and Riot have no login. The volume of their always-on container holds the finished games and the selected
/// games, so an action about logins leaves the container and its volume alone and never asks for a sign-in.
/// </summary>
public sealed partial class PrefillContainerOrchestrationTests
{
    private static readonly PrefillPlatform[] _platforms = Enum.GetValues<PrefillPlatform>();

    // A stopped container is gone, and only its volume is left for the clear to delete.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearStoredLogins_LeavesAServiceWithoutALoginAloneAsync(bool running)
    {
        Assert.Contains(_platforms, platform => !platform.RequiresLogin());
        var (_, database) = NewDatabase();
        var history = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        DaemonDeps deps = MakeDeps(database, history, Config(PersistenceMode.FullPersistence, steamEnabled: true));
        var gateways = new Dictionary<PrefillPlatform, RecordingContainerGateway>();
        var services = new DaemonLookup();
        foreach (PrefillPlatform platform in _platforms)
        {
            gateways[platform] = new RecordingContainerGateway();
            PrefillDaemonServiceBase daemon = BuildDaemon(platform, deps, gateways[platform]);
            services.Daemons.Add(daemon);
            if (running) AddAlwaysOn(platform, daemon, gateways[platform]);
        }

        await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(services, CancellationToken.None);

        var wrong = new List<string>();
        foreach ((PrefillPlatform platform, RecordingContainerGateway gateway) in gateways)
        {
            bool cleared = gateway.CountOf("RemoveVolume:") > 0;
            bool containerGone = running && gateway.ContainerCount == 0;
            if (cleared != platform.RequiresLogin() || containerGone != (running && platform.RequiresLogin()))
                wrong.Add($"{platform} (has a login: {platform.RequiresLogin()}): container removed: {containerGone}, volume deleted: {cleared}");
        }
        Assert.True(wrong.Count == 0, "Clear stored logins: " + string.Join("; ", wrong));
    }

    // The update waits because Docker refused to remove the old container, or to create the new one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStopWhileAnImageUpdateWaits_KeepsTheVolumeOfAServiceWithoutALoginAsync(bool oldContainerStays)
    {
        var wrong = new List<string>();
        foreach (PrefillPlatform platform in _platforms)
        {
            var (_, database) = NewDatabase();
            var history = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
            var gateway = new RecordingContainerGateway { ResolvedImageId = "sha256:image-b" };
            using PrefillDaemonServiceBase daemon = BuildDaemon(
                platform, MakeDeps(database, history, Config(PersistenceMode.FullPersistence, steamEnabled: true)), gateway);
            DaemonStatus status = IdleStatus(Guid.NewGuid().ToString());
            DaemonSession session = AddAlwaysOn(platform, daemon, gateway);
            ((FakeReconnectDaemonClient)session.Client).StatusHandler = _ => Task.FromResult<DaemonStatus?>(status);
            session.ConfiguredImage = $"ghcr.io/regix1/{platform.ToString().ToLowerInvariant()}-prefill-daemon:latest";
            session.ImageId = "sha256:image-a";
            session.Capabilities = status;
            session.LoginSettled = true;
            gateway.FindByName(session.ContainerName)!.ImageId = session.ImageId;
            var refusal = new IOException("Docker refused");
            if (oldContainerStays) gateway.FailNextRemoveContainer(refusal);
            else gateway.FailNextCreateContainer(refusal);
            Assert.NotNull(await Record.ExceptionAsync(() => daemon.ReconcilePersistentImageAsync(CancellationToken.None)));

            await daemon.StopPersistentSessionAsync(session.Id, "admin");

            Assert.Equal(0, gateway.ContainerCount);
            bool cleared = gateway.CountOf("RemoveVolume:") > 0;
            if (cleared != platform.RequiresLogin())
                wrong.Add($"{platform} (has a login: {platform.RequiresLogin()}): volume deleted: {cleared}");
        }
        Assert.True(wrong.Count == 0, "Stop while an image update waits: " + string.Join("; ", wrong));
    }

    [Fact]
    public async Task AnAlwaysOnContainerWithoutALogin_NeverNeedsASignInAsync()
    {
        var (_, database) = NewDatabase();
        var history = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        DaemonDeps deps = MakeDeps(database, history, Config(PersistenceMode.FullPersistence, steamEnabled: true));
        var wrong = new List<string>();
        foreach (PrefillPlatform platform in _platforms)
        {
            var gateway = new RecordingContainerGateway();
            using PrefillDaemonServiceBase daemon = BuildDaemon(platform, deps, gateway);
            DaemonSession session = AddAlwaysOn(platform, daemon, gateway);

            await daemon.ProcessSessionExpiryAsync(session.ExpiresAt.AddMinutes(1), CancellationToken.None);

            DaemonSessionDto shown = DaemonSessionDto.FromSession(session);
            bool asksForSignIn = shown.NeedsRelogin || shown.Health == DaemonSessionHealth.NeedsSignIn;
            if (asksForSignIn != platform.RequiresLogin())
                wrong.Add($"{platform} (has a login: {platform.RequiresLogin()}): needs a new sign-in: {shown.NeedsRelogin}, shown as {shown.Health}");
        }
        Assert.True(wrong.Count == 0, "A container whose login validity days are over: " + string.Join("; ", wrong));
    }

    // The sweep over the services breaks off before any of them answered, so the reset names the logins that may be left.
    [Fact]
    public async Task AResetWhoseLoginClearBreaksOff_NamesOnlyServicesWithALoginAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        var history = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        DaemonDeps deps = MakeDeps(database.Factory, history, Config(PersistenceMode.FullPersistence, steamEnabled: true));
        bool breaksOff = true;
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton(_ =>
            {
                if (!breaksOff) return (SteamDaemonService)BuildDaemon(PrefillPlatform.Steam, deps, new RecordingContainerGateway());
                breaksOff = false;
                throw new InvalidOperationException("The Steam prefill service could not start");
            })
            .BuildServiceProvider();
        await using AppDbContext context = await database.Factory.CreateDbContextAsync();
        var (service, tracker, operationId) = DatabaseResetSessionsClearedTests.NewReset(
            database, context, services, DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>());

        await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, ["UserSessions"], CancellationToken.None);

        Assert.False(breaksOff);
        RunWarning left = Assert.Single(tracker.GetOperation(operationId)!.Warnings,
            warning => warning.StageKey == "common.notifications.warnings.prefillSignInsNotReset");
        Assert.Equal(string.Join(", ", _platforms.Where(platform => platform.RequiresLogin())), left.Context["platforms"]);
    }

    /// <summary>A signed-in always-on container that does not confirm a log out.</summary>
    private static DaemonSession AddAlwaysOn(PrefillPlatform platform, PrefillDaemonServiceBase daemon, RecordingContainerGateway gateway)
    {
        DaemonSession session = AddGuest(
            daemon, gateway, ScheduledPrefillConstants.DeriveSystemUserId(), temporary: false, persistent: true);
        session.Platform = platform.ToString();
        session.AuthState = DaemonAuthState.Authenticated;
        return session;
    }
}
