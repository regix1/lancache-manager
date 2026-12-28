using System.Net;
using System.Reflection;
using Docker.DotNet;
using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    /// <summary>
    /// A Docker call made after the old bridge-mode run check failed at connect starts the check again but never
    /// waits for it, the container kill at a stop included. Once the check succeeds, no later call runs it again.
    /// </summary>
    [Fact]
    public async Task ADockerCallNeverWaitsForTheRetriedOldBridgeRunCheck()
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
        Assert.Equal(1, gateway.CountOf("ListNetworks"));

        gateway.HoldNetworkList = true;
        var call = DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "ConnectDockerAsync", CancellationToken.None);

        Assert.True(call.IsCompleted, "the Docker call waited for the old bridge-mode run check");
        Assert.Equal(2, gateway.CountOf("ListNetworks"));

        gateway.ReleaseNetworkList.SetResult();
        var retry = (Task)typeof(PrefillDaemonServiceBase)
            .GetField("_dockerConnect", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(daemon)!;
        await retry.WaitAsync(TimeSpan.FromSeconds(10));
        await DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "ConnectDockerAsync", CancellationToken.None);

        Assert.Equal(2, gateway.CountOf("ListNetworks"));
    }
}
