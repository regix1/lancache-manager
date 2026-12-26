using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class PersistentStartSocketFailureTests
{
    [Fact]
    public async Task StartPersistentRoute_UnreachableDaemonRemovesContainerAndReturnsDaemonFailureAsync()
    {
        (string Label, Func<CancellationToken, Task> Connect)[] cases =
        [
            ("missing socket", _ => throw new FileNotFoundException("The daemon socket is missing.", "daemon.sock")),
            ("lost first connection", _ => throw new IOException("Connection closed during handshake"))
        ];

        var failures = new List<string>();
        foreach ((string label, Func<CancellationToken, Task> connect) in cases)
        {
            using var orchestration = new PrefillContainerOrchestrationTests();
            (_, IDbContextFactory<AppDbContext> dbFactory) = PrefillContainerOrchestrationTests.NewDatabase();
            var sessionService = new PrefillSessionService(dbFactory, NullLogger<PrefillSessionService>.Instance);

            var gateway = new RecordingContainerGateway();
            ScheduledPrefillConfigDto config = PrefillContainerOrchestrationTests.Config(
                PersistenceMode.FullPersistence,
                steamEnabled: true);
            DaemonDeps deps = orchestration.MakeDeps(dbFactory, sessionService, config);
            using var daemon = new PrefillContainerOrchestrationTests.TestSteamDaemon(
                deps,
                gateway,
                () => new FakeReconnectDaemonClient { ConnectHandler = connect });
            // The app's start ends before the row is there, so only the Start below creates a container.
            await daemon.StartAsync(CancellationToken.None);
            await PrefillContainerOrchestrationTests.SeedActivePersistentRowAsync(
                sessionService,
                DateTime.UtcNow.AddDays(30));

            (int status, string? stageKey) = await PrefillContainerOrchestrationTests.StartRouteAsync(daemon, deps);

            Assert.Equal(1, gateway.CountOf("Create:"));
            string removedId = Assert.Single(gateway.Removals).Id;
            Assert.False(gateway.ContainsContainer(removedId));
            Assert.Empty(PrefillContainerOrchestrationTests.SessionsOf(daemon));

            if (status != StatusCodes.Status503ServiceUnavailable
                || string.Equals(stageKey, "errors.http.fileSystem", StringComparison.Ordinal)
                || stageKey?.StartsWith("errors.prefill.", StringComparison.Ordinal) != true)
            {
                failures.Add($"{label}: status={status}, stageKey={stageKey ?? "null"}");
            }
        }

        Assert.True(
            failures.Count == 0,
            "Unreachable persistent Start answered with the wrong HTTP status or stage key:\n"
            + string.Join("\n", failures));
    }
}
