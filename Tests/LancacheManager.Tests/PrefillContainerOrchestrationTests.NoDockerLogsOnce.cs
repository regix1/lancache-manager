using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // An install without Docker is checked every minute for as long as it runs, so only the start may warn. Docker that
    // answers later is still found by the next check.
    [Fact]
    public async Task ChecksWithoutDocker_WarnNoMoreThanTheStartAndStillFindDockerLaterAsync()
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway(available: false) { HoldGetVersion = true };
        var log = new global::LancacheManager.Tests.CapturingLogger<SteamDaemonService>();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, steamEnabled: true)), gateway, logger: log);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        string[] warnedAtTheStart = Warnings();
        Assert.Contains(warnedAtTheStart, (string message) => message.Contains("could not reach Docker", StringComparison.Ordinal));

        for (int check = 0; check < 3; check++)
        {
            await daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        }

        Assert.Equal(4, gateway.CountOf("Version"));
        Assert.Equal(warnedAtTheStart, Warnings());

        gateway.HoldGetVersion = false;
        await daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        Assert.True(gateway.IsAvailable);

        // Nothing is owed anymore, so the next check neither connects nor lists again.
        int lists = gateway.CountOf("List");
        await daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        Assert.Equal(5, gateway.CountOf("Version"));
        Assert.Equal(lists, gateway.CountOf("List"));

        string[] Warnings() => log.Entries
            .Where((LogEntry entry) => entry.Level >= LogLevel.Warning)
            .Select((LogEntry entry) => entry.Message)
            .ToArray();
    }
}
