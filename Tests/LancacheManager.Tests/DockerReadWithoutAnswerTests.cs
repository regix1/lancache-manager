using System.Reflection;
using Docker.DotNet;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.StatusCheck;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A Docker engine that takes requests and never answers costs each reader of the LANCache containers one short wait,
/// not the Docker client's 100 s default per call, and the reads right after it answer without asking Docker again.
/// Otherwise every configured-size read, config load and Status Check env lookup waits out a hung Docker again.
/// </summary>
public sealed class DockerReadWithoutAnswerTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private const string ConfiguredSizeRead = "configured-size";
    private const string EnvLookup = "env-lookup";

    [Theory]
    [InlineData(ConfiguredSizeRead)]
    [InlineData(EnvLookup)]
    public async Task ADockerEngineThatNeverAnswersCostsOneShortWaitNotOneWaitPerReadAsync(string reader)
    {
        string root = Path.Combine(Path.GetTempPath(), "lm-docker-no-answer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using LancacheEnvironmentSourceCancelTests.FakeDockerEngine docker =
                await LancacheEnvironmentSourceCancelTests.FakeDockerEngine.StartAsync();
            using DockerClient dockerClient = new DockerClientConfiguration(docker.Address).CreateClient();
            Func<Task> read;
            if (reader == ConfiguredSizeRead)
            {
                CacheManagementService service = CacheFileCountContractTests.NewServiceForCountState(
                    stateService: OperationRepairTests.CreateFailingStateService(root));
                typeof(CacheManagementService)
                    .GetField("_dockerClient", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(service, dockerClient);
                read = () => service.GetDatasourceCacheSizeResolutionsAsync(CancellationToken.None);
            }
            else
            {
                var source = new LancacheEnvironmentSource(
                    NullLogger<LancacheEnvironmentSource>.Instance,
                    DispatchProxy.Create<ILancacheEnvFileReader, NullReturningProxy>());
                typeof(LancacheEnvironmentSource)
                    .GetField("_dockerClient", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(source, dockerClient);
                read = () => source.GetValueAsync("DISABLE_STEAM", CancellationToken.None);
            }

            Task first = read();
            Assert.True(
                await Task.WhenAny(first, Task.Delay(Bound)) == first,
                $"{reader}: with Docker taking requests and never answering, one read still waited on Docker after "
                + $"{Bound.TotalSeconds} s, because no Docker call has a limit of its own (engine read: {docker.Received})");
            await first;
            Assert.True(docker.Requests.Count > 0, $"{reader}: the first read never asked Docker, so this case proves nothing");
            int requestsAfterFirst = docker.Requests.Count;

            Task second = read();
            bool secondEnded = await Task.WhenAny(second, Task.Delay(Bound)) == second;
            Assert.True(
                secondEnded && docker.Requests.Count == requestsAfterFirst,
                $"{reader}: the read right after a Docker read that got no answer asked the hung Docker again, so every "
                + $"read waits on it once more (ended {secondEnded}, engine read: {docker.Received})");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
