using Docker.DotNet;
using LancacheManager.Core.Services.StatusCheck;

namespace LancacheManager.Tests;

/// <summary>
/// A quick Docker HTTP error must not suppress subsequent Docker reads for the 30-second
/// timeout window, so the Status Check retry can still query Docker for the DNS or cache container.
/// </summary>
public sealed class LancacheServerLocatorQuickErrorTests
{
    private const string DnsContainerListJson = """
        [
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
          }
        ]
        """;

    private const string DnsInspectJson = """
        {
          "Id": "dns1",
          "HostConfig": { "NetworkMode": "lancache" },
          "NetworkSettings": {
            "Networks": {
              "lancache": { "IPAddress": "172.20.0.11" }
            }
          }
        }
        """;

    [Theory]
    [InlineData("dns")]
    [InlineData("cache")]
    public async Task QuickDockerErrorDoesNotSuppressTheNextDockerReadAsync(string path)
    {
        await using LancacheEnvironmentSourceCancelTests.FakeDockerEngine docker =
            await LancacheEnvironmentSourceCancelTests.FakeDockerEngine.StartAsync();
        docker.ContainersListJson = DnsContainerListJson;
        docker.InspectJson = _ => DnsInspectJson;
        docker.FailFirstRequests = 1;
        docker.Answer = true;

        string resolverMode = path == "dns" ? StatusCheckResolverModes.Bridge : StatusCheckResolverModes.Host;

        using DockerClient dockerClient = new DockerClientConfiguration(docker.Address).CreateClient();
        LancacheServerLocator locator = LancacheServerLocatorDockerLimitTests.CreateLocator(dockerClient, resolverMode);

        if (path == "dns")
        {
            await locator.DetectDnsServerIpAsync(StatusCheckResolverModes.Bridge, knownCacheIps: null, CancellationToken.None);
            await locator.DetectDnsServerIpAsync(StatusCheckResolverModes.Bridge, knownCacheIps: null, CancellationToken.None);
        }
        else
        {
            await locator.LocateAsync(CancellationToken.None);
            await locator.LocateAsync(CancellationToken.None);
        }

        int listRequests = docker.Requests.Count(requestPath =>
            requestPath.EndsWith("/containers/json", StringComparison.Ordinal));

        Assert.True(
            listRequests == 2,
            $"after one quick Docker 500 on the {path} read, the next read skipped Docker "
            + $"(list requests: {listRequests}; engine read: {docker.Received})");
    }
}
