using System.Reflection;
using Docker.DotNet;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// A Docker engine that takes requests and never answers must not hold a Status Check locate for Docker.DotNet's
/// 100-second default per call: the first Docker read ends at its own short limit, and the reads after it in the
/// same sweep skip Docker while that failure is remembered.
/// </summary>
public sealed class LancacheServerLocatorDockerLimitTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task ADockerThatNeverAnswersCostsOneShortWaitPerLocateAsync()
    {
        await using LancacheEnvironmentSourceCancelTests.FakeDockerEngine docker =
            await LancacheEnvironmentSourceCancelTests.FakeDockerEngine.StartAsync();
        using DockerClient dockerClient = new DockerClientConfiguration(docker.Address).CreateClient();
        // Bridge mode reads the lancache-dns container from Docker and probes no host-side DNS candidate.
        LancacheServerLocator locator = CreateLocator(dockerClient, StatusCheckResolverModes.Bridge);

        Task<LancacheServerLocation> locate = locator.LocateAsync(CancellationToken.None);
        Task finished = await Task.WhenAny(locate, Task.Delay(Bound));

        Assert.True(
            finished == locate,
            $"with Docker taking requests and never answering, the locate still waited on Docker after {Bound.TotalSeconds:0} s "
            + $"(engine read: {docker.Received})");
        LancacheServerLocation location = await locate;
        Assert.Equal("none", location.Source);
        Assert.True(
            docker.Requests.Count == 1,
            "after the first Docker read got no answer, the same locate asked Docker again "
            + $"(engine read: {docker.Received})");
    }

    [Fact]
    public async Task ADockerThatRefusesAtOnceIsAskedAgainByTheNextReadAsync()
    {
        await using LancacheEnvironmentSourceCancelTests.FakeDockerEngine docker =
            await LancacheEnvironmentSourceCancelTests.FakeDockerEngine.StartAsync();
        docker.Answer = true;
        docker.ContainersListJson = "not json";
        using DockerClient dockerClient = new DockerClientConfiguration(docker.Address).CreateClient();
        LancacheServerLocator locator = CreateLocator(dockerClient, StatusCheckResolverModes.Bridge);

        await locator.DetectDnsServerIpAsync(StatusCheckResolverModes.Bridge, knownCacheIps: null, CancellationToken.None).WaitAsync(Bound);
        await locator.DetectDnsServerIpAsync(StatusCheckResolverModes.Bridge, knownCacheIps: null, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(2, docker.Requests.Count);

        int requestsBeforeLocate = docker.Requests.Count;
        await locator.LocateAsync(CancellationToken.None).WaitAsync(Bound);
        Assert.True(
            docker.Requests.Count >= requestsBeforeLocate + 2,
            $"after a quick error on the list read, LocateAsync skipped Docker instead of issuing both cache and DNS reads (engine read: {docker.Received})");
    }

    internal static LancacheServerLocator CreateLocator(
        DockerClient dockerClient,
        string resolverMode,
        ILancacheEnvironmentSource? environmentSource = null)
    {
        IOptionsMonitor<PrefillNetworkOptions> networkOptions =
            CacheScanGateHarness.CreateProxy<IOptionsMonitor<PrefillNetworkOptions>>((method, _) =>
                method.Name == "get_CurrentValue" ? new PrefillNetworkOptions() : null);

        ILancacheEnvironmentSource resolvedEnvironmentSource = environmentSource ??
            CacheScanGateHarness.CreateProxy<ILancacheEnvironmentSource>((method, _) =>
                method.Name == nameof(ILancacheEnvironmentSource.GetValueAsync)
                    ? Task.FromResult(new EnvValueResult { Value = null, Source = EnvValueSource.EnvFile })
                    : null);

        IStateService stateService =
            CacheScanGateHarness.CreateProxy<IStateService>((method, _) =>
                method.Name == nameof(IStateService.GetStatusCheckResolverMode)
                    ? resolverMode
                    : null);

        var locator = new LancacheServerLocator(
            NullLogger<LancacheServerLocator>.Instance,
            networkOptions,
            resolvedEnvironmentSource,
            stateService);

        typeof(LancacheServerLocator)
            .GetField("_dockerClient", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(locator, dockerClient);
        return locator;
    }
}
