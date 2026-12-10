using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // "Clear stored logins" with no session running, while the database read that checks whether a stopped,
    // unlabeled container belongs to this install fails. The sweep of stopped containers is meant never to
    // throw, so the stored login's volume removal still runs and reports its own result.
    [Fact]
    public async Task ClearAllPersistentLogins_OwnershipReadFails_StillRemovesTheLoginVolume()
    {
        var (_, database) = NewDatabase();
        // Only the session lookups reach the database that is down.
        var sessionService = new PrefillSessionService(new ThrowingDbContextFactory(), NullLogger<PrefillSessionService>.Instance);
        var deps = MakeDeps(database, sessionService, Config(PersistenceMode.FullPersistence, steamEnabled: true));
        deps.StateService.SetPersistentPrefillVolume(PrefillPlatform.Steam, "lancache-prefill-persistent-steam-a1b2c3d4e5f6");
        var gateway = new RecordingContainerGateway();
        using var steam = new TestSteamDaemon(deps, gateway);
        // An older stopped container under this install's name carries no install label, so its owner is read
        // from the sessions table.
        gateway.AddContainer(new FakeContainer { Id = "steam-stopped-unlabeled", Name = ScopedSteamContainerName, Running = false });
        var services = new ServiceCollection().AddSingleton<SteamDaemonService>(steam).BuildServiceProvider();

        var results = await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(services, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(25));

        var row = Assert.Single(results);
        Assert.True(gateway.CountOf("RemoveVolume:") == 1 && row.Detail != "remove-failed",
            $"clear stored logins, whose ownership read of a stopped container failed, reported {row.Detail} after "
            + $"{gateway.CountOf("RemoveVolume:")} login volume removals, instead of trying the volume removal and "
            + "reporting its result");
    }
}
