using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

// A volume removal the client stops waiting for at its limit is not a removal that failed: Docker keeps working on
// the delete it accepted, and it can be done by the time the client looks again.
public sealed partial class PrefillContainerOrchestrationTests
{
    [Fact]
    public async Task ClearLogins_WhenDockerFinishesTheVolumeRemovalAfterTheCutOff_ReportsItClearedAndMovesToTheInstallVolume()
    {
        var docker = new RecordingContainerGateway();
        var (_, contexts) = NewDatabase();
        var sessions = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        var state = CreateStateService(NewTempRoot());
        var config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        state.SetScheduledPrefillConfig(config);
        state.SetPersistentPrefillVolume(PrefillPlatform.Steam, SharedSteamLoginVolume);
        using var daemon = new TestSteamDaemon(MakeDeps(contexts, sessions, config) with { StateService = state }, docker);

        // Docker takes the delete; the client gives up at its limit; Docker then finishes it, so the volume is gone.
        docker.Volumes.Add(SharedSteamLoginVolume);
        docker.OnRemoveVolume = () =>
        {
            docker.Volumes.Remove(SharedSteamLoginVolume);
            return Task.CompletedTask;
        };
        docker.FailNextRemoveVolume(RecordingContainerGateway.NoAnswer());

        var results = await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(
            new SingleDaemonServiceProvider(daemon), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Contains($"RemoveVolume:{SharedSteamLoginVolume}", docker.Calls);
        Assert.DoesNotContain(SharedSteamLoginVolume, docker.Volumes);
        var steam = Assert.Single(results, result => result.Service == PrefillPlatform.Steam);
        var expectedScopedVolume = $"lancache-prefill-persistent-steam-{state.GetPrefillInstallId()}";
        Assert.True(
            steam.Success && state.GetPersistentPrefillVolume(PrefillPlatform.Steam) == expectedScopedVolume,
            $"Docker finished removing the stored login volume {SharedSteamLoginVolume} after the client's 10 s cut-off, so "
            + $"the login is gone, yet clear stored logins reported Success={steam.Success} ({steam.Detail}) and "
            + $"state.json still names {state.GetPersistentPrefillVolume(PrefillPlatform.Steam)} instead of moving to "
            + $"{expectedScopedVolume}, so the person is told Docker is unavailable and the next start mounts the old name");
    }
}
