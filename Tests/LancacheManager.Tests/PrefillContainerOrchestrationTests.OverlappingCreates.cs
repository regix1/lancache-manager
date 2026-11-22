using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // A person's prefill hub drops while their session is being created, and their Start click opens a
    // second create before the first registered its session. The second create waits for the first and
    // returns its session, so the person ends with one session and one container. Each case lets the
    // second create in at a different step of the first: its image check, its container create, its
    // container start, or after it registered.
    [Theory]
    [InlineData(SessionType.Admin, "image")]
    [InlineData(SessionType.Admin, "create")]
    [InlineData(SessionType.Admin, "start")]
    [InlineData(SessionType.Admin, "registered")]
    [InlineData(SessionType.Guest, "image")]
    [InlineData(SessionType.Guest, "create")]
    [InlineData(SessionType.Guest, "start")]
    [InlineData(SessionType.Guest, "registered")]
    public async Task CreateSession_SecondCreateForTheSameUserBeforeTheFirstRegisters_EndsWithOneSessionAndOneContainer(
        SessionType type, string secondArrivesAt)
    {
        var (_, database) = NewDatabase();
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.FullPersistence, steamEnabled: true)), gateway,
            () => new ScriptedLoginDaemonClient());
        var userId = type == SessionType.Guest ? await SeedGuestAsync(database) : Guid.NewGuid();
        gateway.HoldImageInspect = secondArrivesAt == "image";
        gateway.HoldCreateContainer = secondArrivesAt == "create";
        gateway.HoldStartContainer = secondArrivesAt == "start";

        var first = daemon.CreateSessionAsync(userId, sessionType: type, isPersistent: false);
        Task<DaemonSession> second;
        switch (secondArrivesAt)
        {
            case "image":
                await gateway.ImageInspectEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                second = daemon.CreateSessionAsync(userId, sessionType: type, isPersistent: false);
                gateway.ReleaseImageInspect.TrySetResult();
                break;
            case "create":
                await gateway.CreateContainerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                second = daemon.CreateSessionAsync(userId, sessionType: type, isPersistent: false);
                gateway.ReleaseCreateContainer.TrySetResult();
                break;
            case "start":
                await gateway.StartContainerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                second = daemon.CreateSessionAsync(userId, sessionType: type, isPersistent: false);
                gateway.ReleaseStartContainer.TrySetResult();
                break;
            default:
                await first.WaitAsync(TimeSpan.FromSeconds(30));
                second = daemon.CreateSessionAsync(userId, sessionType: type, isPersistent: false);
                break;
        }

        var firstSession = await first.WaitAsync(TimeSpan.FromSeconds(30));
        var secondSession = await second.WaitAsync(TimeSpan.FromSeconds(30));

        var activeForUser = SessionsOf(daemon).Values
            .Where(session => session.UserId == userId && session.Status == DaemonSessionStatus.Active)
            .Select(session => session.Id)
            .ToList();
        Assert.True(activeForUser.Count == 1,
            $"two overlapping creates for one user left {activeForUser.Count} active sessions: {string.Join(", ", activeForUser)}");
        Assert.Equal(firstSession.Id, secondSession.Id);
        Assert.True(gateway.ContainerCount == 1,
            $"two overlapping creates for one user left {gateway.ContainerCount} containers");
    }
}
