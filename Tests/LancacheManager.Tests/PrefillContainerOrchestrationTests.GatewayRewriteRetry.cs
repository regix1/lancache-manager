using System.Net;
using Docker.DotNet;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    /// <summary>
    /// The check that gives old bridge-mode runs the cache network's gateway runs when Docker first connects. When
    /// Docker errors while that check lists its networks, the check runs again on the next Start that reaches
    /// Docker, instead of waiting for the app to restart.
    /// </summary>
    [Fact]
    public async Task AnOldBridgeRunCheckThatFailsAtConnectRunsAgainOnTheNextStart()
    {
        var (_, contexts) = NewDatabase();
        var sessionService = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway(available: false);
        gateway.AddContainer(CacheContainer("lancache-monolithic-1", "cache_net", "172.22.0.5", "172.22.0.1", 16));
        gateway.AddNetwork("cache_net", "172.22.0.1");
        gateway.FailNextNetworkList(new DockerApiException(HttpStatusCode.InternalServerError, "daemon error"));
        using var daemon = new TestSteamDaemon(
            MakeDeps(contexts, sessionService, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true)), gateway);

        await daemon.StartAsync(CancellationToken.None);
        Assert.True(gateway.IsAvailable);
        Assert.Equal(1, gateway.CountOf("ListNetworks"));

        await daemon.CreateSessionAsync(ScheduledPrefillConstants.DeriveSystemUserId(), isPersistent: true);

        Assert.True(gateway.CountOf("ListNetworks") >= 2,
            "the old bridge-mode runs were never checked again after the check failed at connect");
    }
}
