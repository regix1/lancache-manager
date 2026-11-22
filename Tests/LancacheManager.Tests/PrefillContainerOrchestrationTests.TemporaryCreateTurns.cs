using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // Temporary creates for one user take turns. A create that fails gives its turn back, so the user's Start
    // waiting behind it still builds a session instead of waiting forever.
    [Fact]
    public async Task CreateSession_TemporaryCreateThatFails_LetsTheNextCreateForTheSameUserRun()
    {
        var (_, database) = NewDatabase();
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway { HoldImageInspect = true };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.FullPersistence, steamEnabled: true)), gateway,
            () => new ScriptedLoginDaemonClient());
        var userId = Guid.NewGuid();
        gateway.FailNextCreateContainer(new InvalidOperationException("Injected create failure"));

        var failing = daemon.CreateSessionAsync(userId, sessionType: SessionType.Admin, isPersistent: false);
        await gateway.ImageInspectEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var waiting = daemon.CreateSessionAsync(userId, sessionType: SessionType.Admin, isPersistent: false);
        gateway.ReleaseImageInspect.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.WaitAsync(TimeSpan.FromSeconds(30)));
        var next = await waiting.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(DaemonSessionStatus.Active, next.Status);
        Assert.Equal(1, gateway.ContainerCount);
    }

    // A guest's second create waits for the first; a Stop ends the waiting one at once, while the first is still
    // in Docker, and the wait it canceled never held the turn, so a later Start gets its turn and builds one session.
    [Fact]
    public async Task CreateSession_GuestCreateWaitingForItsTurnIsStopped_LaterCreateStillRuns()
    {
        var (_, database) = NewDatabase();
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway { HoldCreateContainer = true };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.FullPersistence, steamEnabled: true)), gateway,
            () => new ScriptedLoginDaemonClient());
        var owner = await SeedGuestAsync(database);

        var first = daemon.CreateSessionAsync(owner, sessionType: SessionType.Guest, isPersistent: false);
        await gateway.CreateContainerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var waiting = daemon.CreateSessionAsync(owner, sessionType: SessionType.Guest, isPersistent: false);
        PrefillDaemonServiceBase.GuestGate.EnterStop(owner);
        try
        {
            var stopping = PrefillDaemonServiceBase.TerminateGuestSessionsAsync(
                [daemon], owner, "Guest stopped", "signalr.prefillSession.stoppedByAdmin");
            await Assert.ThrowsAsync<ForbiddenException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(first.IsCompleted);
            gateway.ReleaseCreateContainer.TrySetResult();
            await Assert.ThrowsAsync<ForbiddenException>(() => first.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.True((await stopping.WaitAsync(TimeSpan.FromSeconds(30))).Success);
        }
        finally { PrefillDaemonServiceBase.GuestGate.ExitStop(owner); }

        var later = await daemon.CreateSessionAsync(owner, sessionType: SessionType.Guest, isPersistent: false)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(DaemonSessionStatus.Active, later.Status);
        Assert.Equal(1, gateway.ContainerCount);
    }
}
