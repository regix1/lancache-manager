using System.Reflection;
using Docker.DotNet;
using LancacheManager.Core.Services;

namespace LancacheManager.Tests;

/// <summary>
/// A Docker read of CACHE_DISK_SIZE that fails is not the configured size, so the fallback it resolves to is not
/// kept for five minutes: once the short failure window ends, the next read asks Docker again.
/// </summary>
public sealed class ConfiguredCacheSizeDockerFailureTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task AFailedDockerSizeReadIsNotKept_TheNextReadAsksDockerAgainAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "lm-cache-size-docker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using LancacheEnvironmentSourceCancelTests.FakeDockerEngine docker =
                await LancacheEnvironmentSourceCancelTests.FakeDockerEngine.StartAsync();
            docker.ContainersListJson = "this reply is not JSON";
            docker.Answer = true;

            CacheManagementService service = CacheFileCountContractTests.NewServiceForCountState(
                stateService: OperationRepairTests.CreateFailingStateService(root));
            typeof(CacheManagementService)
                .GetField("_dockerClient", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(service, new DockerClientConfiguration(docker.Address).CreateClient());

            await service.GetDatasourceCacheSizeResolutionsAsync(CancellationToken.None).WaitAsync(Bound);
            int requestsAfterFailedRead = docker.Requests.Count;
            Assert.True(requestsAfterFailedRead > 0, $"the first read never asked Docker (engine read: {docker.Received})");

            // The failed read is kept only for a short window; end that window.
            typeof(CacheManagementService)
                .GetField("_configuredCacheSizeExpiresAtUtc", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(service, DateTime.MinValue);

            await service.GetDatasourceCacheSizeResolutionsAsync(CancellationToken.None).WaitAsync(Bound);

            Assert.True(
                docker.Requests.Count > requestsAfterFailedRead,
                "after a failed Docker read of the cache size and the end of its failure window, the next read answered from the kept fallback "
                + $"instead of asking Docker again (engine read: {docker.Received})");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
