using Docker.DotNet.Models;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

// Upgrade adoption, install-id persistence, load-failed startup safety, and Start vs Clear volume
// serialization tests complementing PrefillContainerOrchestrationTests.SecondInstall.cs.
public sealed partial class PrefillContainerOrchestrationTests
{
    [Fact]
    public async Task UpgradedInstall_ReadoptsOldContainer_KeepsOldVolumeOnRecreate_AndSwitchesToIdVolumeAfterClear()
    {
        var docker = new RecordingContainerGateway { ResolvedImageId = "sha256:image-a" };
        var (_, contexts) = NewDatabase();
        var sessions = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        var stateRoot = NewTempRoot();
        var state = CreateStateService(stateRoot);
        var config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        state.SetScheduledPrefillConfig(config);

        var oldSessionId = await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(30));
        var oldContainer = RunningPersistentContainer(oldSessionId);
        oldContainer.ImageId = "sha256:image-a";
        oldContainer.Env.Add("PREFILL_MAX_REQUESTS=128");
        docker.AddContainer(new FakeContainer
        {
            Id = oldContainer.Id,
            Name = oldContainer.Name,
            Running = true,
            ImageId = oldContainer.ImageId,
            Labels = oldContainer.Labels,
            Env = oldContainer.Env,
            Mounts = [new MountPoint { Type = "volume", Name = SharedSteamLoginVolume, Destination = "/app/Config" }]
        });

        var daemonInstanceId = Guid.NewGuid().ToString();
        var clients = new Queue<IDaemonClient>(
        [
            new FakeReconnectDaemonClient { StatusHandler = _ => Task.FromResult<DaemonStatus?>(IdleStatus(daemonInstanceId)) },
            new FakeReconnectDaemonClient { StatusHandler = _ => Task.FromResult<DaemonStatus?>(IdleStatus(daemonInstanceId)) },
            new FakeReconnectDaemonClient { StatusHandler = _ => Task.FromResult<DaemonStatus?>(IdleStatus(daemonInstanceId)) }
        ]);
        using var daemon = new TestSteamDaemon(
            MakeDeps(contexts, sessions, config) with { StateService = state },
            docker,
            () => clients.Dequeue());

        // 1. Startup re-adopts the older unlabeled running container by its DB ContainerId.
        await daemon.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForHeadlessSignInAsync(daemon);
        var adopted = daemon.GetActivePersistentSession();
        Assert.NotNull(adopted);
        Assert.Equal(oldSessionId, adopted!.Id);
        Assert.Equal(0, docker.DestructiveCallCount);

        // 2. Recreating for a newer image creates the install-scoped container name + install label
        //    while keeping the adopted old shared login volume.
        docker.ResolvedImageId = "sha256:image-b";
        await daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForHeadlessSignInAsync(daemon);

        var installId = state.GetPrefillInstallId();
        Assert.False(string.IsNullOrWhiteSpace(installId));
        var expectedContainerName = $"steam-daemon-{installId}-persistent";
        var expectedScopedVolume = $"lancache-prefill-persistent-steam-{installId}";
        var recreated = daemon.GetActivePersistentSession();
        Assert.NotNull(recreated);
        Assert.Equal(expectedContainerName, recreated!.ContainerName);
        var recreatedParams = docker.CreatedParameters.Last();
        Assert.Equal(expectedContainerName, recreatedParams.Name);
        Assert.Equal(installId, recreatedParams.Labels["lancache.prefill.install"]);
        Assert.Equal(SharedSteamLoginVolume, LoginVolumeOf(docker, expectedContainerName));
        Assert.Equal(SharedSteamLoginVolume, state.GetPersistentPrefillVolume(PrefillPlatform.Steam));
        Assert.True((await sessions.GetSessionAsync(recreated.Id))!.IsPersistent);

        // 3. Stop then Clear logins removes the stored legacy volume and switches state.json to the id volume.
        await daemon.StopPersistentSessionAsync(recreated.Id, "admin").WaitAsync(TimeSpan.FromSeconds(30));
        var clearResults = await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(
            new SingleDaemonServiceProvider(daemon), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(Assert.Single(clearResults).Success);
        Assert.Contains($"RemoveVolume:{SharedSteamLoginVolume}", docker.Calls);
        Assert.Equal(expectedScopedVolume, state.GetPersistentPrefillVolume(PrefillPlatform.Steam));

        // 4. The next Start mounts the new id-scoped login volume.
        var fresh = await daemon.StartPersistentSessionAsync(
            PrefillPlatform.Steam, ScheduledPrefillConstants.DeriveSystemUserId()).WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForHeadlessSignInAsync(daemon);
        Assert.Equal(expectedContainerName, fresh.ContainerName);
        Assert.Equal(expectedScopedVolume, LoginVolumeOf(docker, fresh.ContainerName));
    }

    [Fact]
    public async Task FreshInstall_NeverAdoptsOldSharedNames_AndLabelsGuestContainers()
    {
        var docker = new RecordingContainerGateway();
        var install = NewHostInstall(docker, PersistenceMode.FullPersistence);
        using var steam = install.Steam;

        var persistent = await steam.StartPersistentSessionAsync(
            PrefillPlatform.Steam, ScheduledPrefillConstants.DeriveSystemUserId()).WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForHeadlessSignInAsync(steam);

        var installId = StateOf(steam).GetPrefillInstallId();
        Assert.NotNull(installId);
        Assert.Matches("^[0-9a-f]{12}$", installId);
        Assert.Equal($"steam-daemon-{installId}-persistent", persistent.ContainerName);
        Assert.NotEqual(SteamPersistentContainerName, persistent.ContainerName);
        var persistentParams = docker.CreatedParameters.Single(p => p.Name == persistent.ContainerName);
        Assert.Equal(installId, persistentParams.Labels["lancache.prefill.install"]);
        Assert.Equal($"lancache-prefill-persistent-steam-{installId}", LoginVolumeOf(docker, persistent.ContainerName));

        var guest = await steam.CreateSessionAsync(
            await SeedGuestAsync(install.Contexts), sessionType: SessionType.Guest, isPersistent: false)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var guestParams = docker.CreatedParameters.Single(p => p.Name == guest.ContainerName);
        Assert.StartsWith("steam-daemon-", guest.ContainerName, StringComparison.Ordinal);
        Assert.DoesNotContain("-persistent", guest.ContainerName, StringComparison.Ordinal);
        Assert.Equal(installId, guestParams.Labels["lancache.prefill.install"]);
        Assert.False(guestParams.Labels.ContainsKey("lancache.prefill.persistent"));
    }

    [Fact]
    public void PrefillInstallId_IsMintedOnce_AndPersistsAcrossReloads()
    {
        var root = NewTempRoot();
        var first = CreateStateService(root);

        Assert.Null(first.GetPrefillInstallId());
        var minted = first.GetOrCreatePrefillInstallId();
        Assert.Matches("^[0-9a-f]{12}$", minted);
        Assert.Equal(minted, first.GetPrefillInstallId());
        Assert.Equal(minted, first.GetOrCreatePrefillInstallId());

        var reloaded = CreateStateService(root);
        Assert.Equal(minted, reloaded.GetPrefillInstallId());
        Assert.Equal(minted, reloaded.GetOrCreatePrefillInstallId());
    }

    [Fact]
    public async Task StartupCleanup_WithUnreadableStateFile_WritesNothingAndLeavesFileUntouched()
    {
        var root = NewTempRoot();
        var stateDir = Path.Combine(root, "data", "state");
        Directory.CreateDirectory(stateDir);
        var statePath = Path.Combine(stateDir, "state.json");
        await File.WriteAllTextAsync(statePath, "{corrupt json that fails load");
        var bytesBefore = await File.ReadAllBytesAsync(statePath);

        var state = CreateStateService(root);
        var (_, contexts) = NewDatabase();
        var sessions = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        var docker = new RecordingContainerGateway();
        var foreign = docker.AddContainer(new FakeContainer
        {
            Id = "foreign-guest-id",
            Name = "steam-daemon-abcdef1234567890",
            Running = true,
            Labels = { ["lancache.prefill.install"] = "ffffffffffff" }
        });
        var unlabeled = docker.AddContainer(new FakeContainer
        {
            Id = "other-unlabeled-id",
            Name = "steam-daemon-1234567890abcdef",
            Running = true
        });

        using var daemon = new TestSteamDaemon(
            MakeDeps(contexts, sessions, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true)) with { StateService = state },
            docker);

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(File.Exists(statePath));
        Assert.Equal(bytesBefore, await File.ReadAllBytesAsync(statePath));
        Assert.Empty(Directory.GetFiles(stateDir, "*.unreadable-*"));
        Assert.Null(state.GetPrefillInstallId());
        Assert.True(docker.ContainsContainer(foreign.Id));
        Assert.True(docker.ContainsContainer(unlabeled.Id));
    }

    [Fact]
    public async Task ConcurrentStartAndNoSessionClear_AreSerialized_AndStoredVolumeMatchesMountedVolume()
    {
        var docker = new RecordingContainerGateway();
        var install = NewHostInstall(docker, PersistenceMode.FullPersistence);
        using var daemon = install.Steam;
        var state = StateOf(daemon);
        await SeedActivePersistentRowAsync(install.Sessions, DateTime.UtcNow.AddDays(30));

        // Block Clear inside RemoveVolume (which holds _persistentStartLock at Login.cs:3338) while Start runs.
        var removeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRemove = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        docker.OnRemoveVolume = () =>
        {
            removeEntered.TrySetResult();
            return releaseRemove.Task;
        };

        var clearTask = PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(
            new SingleDaemonServiceProvider(daemon), CancellationToken.None);
        await removeEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var startTask = daemon.StartPersistentSessionAsync(
            PrefillPlatform.Steam, ScheduledPrefillConstants.DeriveSystemUserId());
        await Task.WhenAny(startTask, Task.Delay(TimeSpan.FromMilliseconds(200)));
        Assert.False(startTask.IsCompleted);
        Assert.Empty(docker.CreatedParameters);

        releaseRemove.TrySetResult();
        var clearResults = await clearTask.WaitAsync(TimeSpan.FromSeconds(30));
        var started = await startTask.WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForHeadlessSignInAsync(daemon);

        Assert.True(Assert.Single(clearResults).Success);
        Assert.Contains($"RemoveVolume:{SharedSteamLoginVolume}", docker.Calls);
        var expectedScopedVolume = $"lancache-prefill-persistent-steam-{state.GetPrefillInstallId()}";
        Assert.Equal(expectedScopedVolume, state.GetPersistentPrefillVolume(PrefillPlatform.Steam));
        Assert.Equal(expectedScopedVolume, LoginVolumeOf(docker, started.ContainerName));
    }

    [Fact]
    public async Task CreateConflictRetry_ForceRemoveLeavesForeignContainerUntouched()
    {
        var docker = new RecordingContainerGateway { CreateConflicts = 4 };
        var install = NewHostInstall(docker, PersistenceMode.FullPersistence);
        using var steam = install.Steam;
        var installId = StateOf(steam).GetOrCreatePrefillInstallId();
        var foreignOccupant = docker.AddContainer(new FakeContainer
        {
            Id = "foreign-occupant-id",
            Name = $"steam-daemon-{installId}-persistent",
            Running = true,
            Labels = { ["lancache.prefill.install"] = "ffffffffffff" }
        });

        await Assert.ThrowsAsync<Docker.DotNet.DockerApiException>(() =>
            steam.StartPersistentSessionAsync(
                PrefillPlatform.Steam, ScheduledPrefillConstants.DeriveSystemUserId())
                .WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.True(docker.ContainsContainer(foreignOccupant.Id));
        Assert.DoesNotContain($"Remove:{foreignOccupant.Id}", docker.Calls);
    }
}
