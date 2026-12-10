using Docker.DotNet.Models;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

// Two copies of the app on one Docker host: each has its own database and its own state folder, and both
// talk to the same Docker. One install's Clear logins, startup or Start must never adopt, log out, stop or
// remove the other install's prefill containers, and never delete or mount the other install's login volume.
public sealed partial class PrefillContainerOrchestrationTests
{
    // The login volume name every install on a host used before installs had names of their own.
    private const string SharedSteamLoginVolume = "lancache-prefill-persistent-steam";

    [Theory]
    [InlineData(PersistenceMode.KillOnRestart, true)]
    [InlineData(PersistenceMode.KeepAcrossRestart, true)]
    [InlineData(PersistenceMode.FullPersistence, true)]
    [InlineData(PersistenceMode.KillOnRestart, false)]
    [InlineData(PersistenceMode.KeepAcrossRestart, false)]
    [InlineData(PersistenceMode.FullPersistence, false)]
    public async Task ClearLoginsOnASecondInstall_LeavesTheFirstInstallsContainerAndLoginVolume(PersistenceMode mode, bool firstRunning)
    {
        var docker = new RecordingContainerGateway();
        var first = NewHostInstall(docker, mode);
        using var firstSteam = first.Steam;
        var (firstContainer, firstVolume) = await StartFirstInstallsLoginAsync(first, docker, firstRunning);
        var second = NewHostInstall(docker, mode);
        using var secondSteam = second.Steam;
        var callsBefore = docker.Calls.Count;

        await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(
            new SingleDaemonServiceProvider(second.Steam), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        var secondCalls = docker.Calls.Skip(callsBefore).ToList();
        Assert.False(secondCalls.Contains($"RemoveVolume:{firstVolume}"),
            $"the second install's Clear logins deleted the first install's login volume {firstVolume}");
        AssertFirstContainerKept(docker, secondCalls, firstContainer, firstRunning, "Clear logins");
        Assert.All(second.Clients, client => Assert.Equal(0, client.LogoutCount));
    }

    [Theory]
    [InlineData(PersistenceMode.KillOnRestart, true)]
    [InlineData(PersistenceMode.KeepAcrossRestart, true)]
    [InlineData(PersistenceMode.FullPersistence, true)]
    [InlineData(PersistenceMode.KillOnRestart, false)]
    [InlineData(PersistenceMode.KeepAcrossRestart, false)]
    [InlineData(PersistenceMode.FullPersistence, false)]
    public async Task StartupOfASecondInstall_LeavesTheFirstInstallsGuestAndPersistentContainers(PersistenceMode mode, bool firstRunning)
    {
        var docker = new RecordingContainerGateway();
        var first = NewHostInstall(docker, mode);
        using var firstSteam = first.Steam;
        var guest = await first.Steam.CreateSessionAsync(
            await SeedGuestAsync(first.Contexts), sessionType: SessionType.Guest, isPersistent: false)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var firstGuestContainer = docker.FindByName(guest.ContainerName)!;
        var (firstContainer, _) = await StartFirstInstallsLoginAsync(first, docker, firstRunning);
        var second = NewHostInstall(docker, mode);
        using var secondSteam = second.Steam;
        var callsBefore = docker.Calls.Count;

        await second.Steam.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForHeadlessSignInAsync(second.Steam);

        var secondCalls = docker.Calls.Skip(callsBefore).ToList();
        Assert.True(docker.ContainsContainer(firstGuestContainer.Id),
            "the second install's startup removed the first install's guest prefill container");
        Assert.True(firstGuestContainer.Running, "the second install's startup stopped the first install's guest prefill container");
        AssertFirstContainerKept(docker, secondCalls, firstContainer, firstRunning, "startup");
        Assert.True(firstContainer.Id != second.Steam.GetActivePersistentSession()?.ContainerId,
            "the second install's startup adopted the first install's persistent container");
    }

    [Theory]
    [InlineData(PersistenceMode.KillOnRestart, true)]
    [InlineData(PersistenceMode.KeepAcrossRestart, true)]
    [InlineData(PersistenceMode.FullPersistence, true)]
    [InlineData(PersistenceMode.KillOnRestart, false)]
    [InlineData(PersistenceMode.KeepAcrossRestart, false)]
    [InlineData(PersistenceMode.FullPersistence, false)]
    public async Task StartOnASecondInstall_CreatesItsOwnContainerAndLoginVolume(PersistenceMode mode, bool firstRunning)
    {
        var docker = new RecordingContainerGateway();
        var first = NewHostInstall(docker, mode);
        using var firstSteam = first.Steam;
        var (firstContainer, firstVolume) = await StartFirstInstallsLoginAsync(first, docker, firstRunning);
        var second = NewHostInstall(docker, mode);
        using var secondSteam = second.Steam;
        var callsBefore = docker.Calls.Count;

        var started = await second.Steam.StartPersistentSessionAsync(
            PrefillPlatform.Steam, ScheduledPrefillConstants.DeriveSystemUserId()).WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForHeadlessSignInAsync(second.Steam);

        var secondCalls = docker.Calls.Skip(callsBefore).ToList();
        AssertFirstContainerKept(docker, secondCalls, firstContainer, firstRunning, "Start");
        Assert.True(firstContainer.Id != started.ContainerId,
            "the second install's Start adopted the first install's persistent container");
        Assert.True(firstContainer.Name != started.ContainerName,
            $"the second install's Start created its container under the first install's name {firstContainer.Name}");
        Assert.NotEqual(firstVolume, LoginVolumeOf(docker, started.ContainerName));
    }

    // An install that never used the old shared names, or one whose old container is gone, finds another
    // install's running container under the old shared name, mounting the old shared login volume. It must
    // not adopt or remove that container, and its own container must not mount that volume.
    [Theory]
    [InlineData(PersistenceMode.KillOnRestart, false)]
    [InlineData(PersistenceMode.KeepAcrossRestart, false)]
    [InlineData(PersistenceMode.FullPersistence, false)]
    [InlineData(PersistenceMode.KillOnRestart, true)]
    [InlineData(PersistenceMode.KeepAcrossRestart, true)]
    [InlineData(PersistenceMode.FullPersistence, true)]
    public async Task InstallBesideAnotherInstallsSharedNameContainer_NeverAdoptsItOrItsLoginVolume(PersistenceMode mode, bool hasOwnOldRow)
    {
        var docker = new RecordingContainerGateway();
        var labeled = RunningPersistentContainer(Guid.NewGuid().ToString("N")[..16]);
        var other = docker.AddContainer(new FakeContainer
        {
            Id = labeled.Id,
            Name = labeled.Name,
            Running = true,
            Labels = labeled.Labels,
            Env = labeled.Env,
            Mounts = [new MountPoint { Type = "volume", Name = SharedSteamLoginVolume, Destination = "/app/Config" }]
        });
        var install = NewHostInstall(docker, mode);
        using var steam = install.Steam;
        if (hasOwnOldRow)
        {
            // This install ran under the old shared names too; its own container is gone.
            await SeedActivePersistentRowAsync(install.Sessions, DateTime.UtcNow.AddDays(30));
        }

        await install.Steam.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForHeadlessSignInAsync(install.Steam);
        var started = await install.Steam.StartPersistentSessionAsync(
            PrefillPlatform.Steam, ScheduledPrefillConstants.DeriveSystemUserId()).WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForHeadlessSignInAsync(install.Steam);

        AssertFirstContainerKept(docker, docker.Calls.ToList(), other, firstRunning: true, "startup and Start");
        Assert.True(other.Id != started.ContainerId,
            $"this install adopted another install's container {other.Name}");
        Assert.True(other.Name != started.ContainerName,
            $"this install created its container under the old shared name {other.Name}");
        Assert.All(docker.CreatedParameters, created => Assert.DoesNotContain(
            created.HostConfig.Binds, bind => bind.StartsWith($"{SharedSteamLoginVolume}:", StringComparison.Ordinal)));
    }

    private sealed record HostInstall(
        IDbContextFactory<AppDbContext> Contexts,
        PrefillSessionService Sessions,
        TestSteamDaemon Steam,
        List<FakeReconnectDaemonClient> Clients);

    // One install: its own database, its own state folder and its own Steam daemon, on the shared Docker.
    private HostInstall NewHostInstall(RecordingContainerGateway docker, PersistenceMode mode)
    {
        var (_, contexts) = NewDatabase();
        var sessions = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        var config = Config(mode, steamEnabled: true);
        var state = CreateStateService(NewTempRoot());
        state.SetScheduledPrefillConfig(config);
        var clients = new List<FakeReconnectDaemonClient>();
        var steam = new TestSteamDaemon(MakeDeps(contexts, sessions, config) with { StateService = state }, docker, () =>
        {
            var client = new FakeReconnectDaemonClient();
            clients.Add(client);
            return client;
        });
        return new HostInstall(contexts, sessions, steam, clients);
    }

    // The first install's persistent Start, as its admin ran it. A stopped container is one that exited while
    // that install was down.
    private static async Task<(FakeContainer Container, string Volume)> StartFirstInstallsLoginAsync(
        HostInstall first, RecordingContainerGateway docker, bool running)
    {
        var session = await first.Steam.StartPersistentSessionAsync(
            PrefillPlatform.Steam, ScheduledPrefillConstants.DeriveSystemUserId()).WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForHeadlessSignInAsync(first.Steam);
        var container = docker.FindByName(session.ContainerName)!;
        container.Running = running;
        return (container, LoginVolumeOf(docker, session.ContainerName));
    }

    // The named volume a created container mounts, as the fake Docker recorded it from the container's binds.
    private static string LoginVolumeOf(RecordingContainerGateway docker, string containerName)
        => docker.FindByName(containerName)!.Mounts!.Single(mount => mount.Type == "volume").Name;

    private static async Task WaitForHeadlessSignInAsync(PrefillDaemonServiceBase daemon)
    {
        if (daemon.LastHeadlessSelfAuthAttempt is { } attempt)
        {
            await attempt.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private static void AssertFirstContainerKept(
        RecordingContainerGateway docker, List<string> calls, FakeContainer container, bool firstRunning, string action)
    {
        Assert.True(docker.ContainsContainer(container.Id),
            $"the second install's {action} removed the first install's persistent container {container.Name}");
        Assert.Equal(firstRunning, container.Running);
        Assert.DoesNotContain(calls, call => call == $"Stop:{container.Id}" || call == $"Kill:{container.Id}");
    }
}
