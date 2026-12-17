using System.Reflection;
using Docker.DotNet;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies that Docker container auto-detection in <see cref="LancacheServerLocator"/> reads
/// container IPs directly from the list response without issuing per-container inspect requests.
/// </summary>
public sealed class LancacheServerLocatorDockerListTests
{
    private const string FourContainerListJson = """
        [
          {
            "Id": "cache1",
            "Names": ["/lancache-monolithic"],
            "Image": "lancachenet/monolithic:latest",
            "State": "running",
            "NetworkSettings": {
              "Networks": {
                "lancache": { "IPAddress": "172.20.0.10" }
              }
            }
          },
          {
            "Id": "dns1",
            "Names": ["/lancache-dns"],
            "Image": "lancachenet/lancache-dns:latest",
            "State": "running",
            "NetworkSettings": {
              "Networks": {
                "lancache": { "IPAddress": "172.20.0.11" }
              }
            }
          },
          {
            "Id": "host1",
            "Names": ["/plex"],
            "Image": "lscr.io/linuxserver/plex:latest",
            "State": "running",
            "NetworkSettings": {
              "Networks": {
                "host": { "IPAddress": "" }
              }
            }
          },
          {
            "Id": "sidecar1",
            "Names": ["/vpn-sidecar"],
            "Image": "alpine:latest",
            "State": "running",
            "NetworkSettings": {
              "Networks": {}
            }
          }
        ]
        """;

    [Fact]
    public async Task LocateAsync_ListsContainersOnceAndSendsNoPerContainerInspectsAsync()
    {
        await using LancacheEnvironmentSourceCancelTests.FakeDockerEngine docker =
            await LancacheEnvironmentSourceCancelTests.FakeDockerEngine.StartAsync();
        docker.ContainersListJson = FourContainerListJson;
        docker.Answer = true;

        IOptionsMonitor<PrefillNetworkOptions> networkOptions =
            CacheScanGateHarness.CreateProxy<IOptionsMonitor<PrefillNetworkOptions>>((method, _) =>
                method.Name == "get_CurrentValue" ? new PrefillNetworkOptions() : null);

        ILancacheEnvironmentSource environmentSource =
            CacheScanGateHarness.CreateProxy<ILancacheEnvironmentSource>((method, _) =>
                method.Name == nameof(ILancacheEnvironmentSource.GetValueAsync)
                    ? Task.FromResult(new EnvValueResult { Value = null, Source = EnvValueSource.EnvFile })
                    : null);

        // Host mode keeps the DNS-answer tier from inspecting the DNS container before DetectAsync runs.
        IStateService stateService =
            CacheScanGateHarness.CreateProxy<IStateService>((method, _) =>
                method.Name == nameof(IStateService.GetStatusCheckResolverMode)
                    ? StatusCheckResolverModes.Host
                    : null);

        var locator = new LancacheServerLocator(
            NullLogger<LancacheServerLocator>.Instance,
            networkOptions,
            environmentSource,
            stateService);

        using DockerClient dockerClient = new DockerClientConfiguration(docker.Address).CreateClient();
        typeof(LancacheServerLocator)
            .GetField("_dockerClient", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(locator, dockerClient);

        await locator.LocateAsync(CancellationToken.None);

        int listRequests = docker.Requests.Count(path =>
            path.EndsWith("/containers/json", StringComparison.Ordinal));
        int inspectRequests = docker.Requests.Count(path =>
            path.Contains("/containers/", StringComparison.Ordinal) &&
            path.EndsWith("/json", StringComparison.Ordinal) &&
            !path.EndsWith("/containers/json", StringComparison.Ordinal));

        Assert.Equal(1, listRequests);
        Assert.Equal(0, inspectRequests);
    }
}
