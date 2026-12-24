using System.Reflection;
using Docker.DotNet;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.StatusCheck;

namespace LancacheManager.Tests;

/// <summary>
/// A Status Check sweep skips Docker for 30 seconds after a Docker read reaches its time limit.
/// A prefill start must still query Docker right away so it does not create a container without
/// the cache address when Docker has recovered.
/// </summary>
public sealed class PrefillStartDockerTimeoutTests
{
    private const string CacheOnlyListJson = """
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
          }
        ]
        """;

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(45);

    [Theory]
    [InlineData("cacheContainer")]
    [InlineData("dockerInspectEnv")]
    public async Task APrefillStartReadsDockerAgainRightAfterATimeoutWhileStatusCheckStillSkipsItAsync(string path)
    {
        await using LancacheEnvironmentSourceCancelTests.FakeDockerEngine docker =
            await LancacheEnvironmentSourceCancelTests.FakeDockerEngine.StartAsync();
        docker.ContainersListJson = CacheOnlyListJson;
        docker.InspectJson = path == "dockerInspectEnv"
            ? _ => """{"Id":"cache1","Config":{"Env":["LANCACHE_IP=172.20.0.10"]}}"""
            : _ => """{"Id":"cache1","Config":{"Env":[]}}""";

        using DockerClient dockerClient = new DockerClientConfiguration(docker.Address).CreateClient();
        using DockerClient? envDockerClient = path == "dockerInspectEnv"
            ? new DockerClientConfiguration(docker.Address).CreateClient()
            : null;
        ILancacheEnvironmentSource? environmentSource = null;
        if (envDockerClient is not null)
        {
            var envSource = new LancacheEnvironmentSource(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<LancacheEnvironmentSource>.Instance,
                DispatchProxy.Create<ILancacheEnvFileReader, NullReturningProxy>());
            typeof(LancacheEnvironmentSource)
                .GetField("_dockerClient", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(envSource, envDockerClient);
            environmentSource = envSource;
        }

        LancacheServerLocator locator = LancacheServerLocatorDockerLimitTests.CreateLocator(
            dockerClient,
            StatusCheckResolverModes.Bridge,
            environmentSource);

        // Trigger the real 10-second Docker read timeout on Status Check so the 30-second pause starts.
        await locator.LocateAsync(CancellationToken.None).WaitAsync(Bound);
        docker.Answer = true;

        int requestsBeforeStatusCheck = docker.Requests.Count;
        await locator.LocateAsync(CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(requestsBeforeStatusCheck, docker.Requests.Count);

        int requestsBeforePrefill = docker.Requests.Count;
        LancacheServerLocation prefillLocation =
            await locator.LocateAsync(includeHostSideCandidates: true, CancellationToken.None).WaitAsync(Bound);

        int prefillListRequests = docker.Requests
            .Skip(requestsBeforePrefill)
            .Count(requestPath => requestPath.EndsWith("/containers/json", StringComparison.Ordinal));

        if (path == "dockerInspectEnv")
        {
            Assert.True(
                prefillLocation.Source == "dockerInspect" && prefillLocation.CacheIps.Contains("172.20.0.10"),
                $"prefill start after a Docker timeout did not read LANCACHE_IP from Docker inspect "
                + $"(source: '{prefillLocation.Source}', ips: [{string.Join(", ", prefillLocation.CacheIps)}], "
                + $"list requests during prefill: {prefillListRequests}, engine read: {docker.Received})");
        }
        else
        {
            Assert.True(
                prefillListRequests >= 2,
                $"prefill start after a Docker timeout skipped Docker reads "
                + $"(expected DNS and cache container list reads, got {prefillListRequests}, engine read: {docker.Received})");
        }
    }
}
