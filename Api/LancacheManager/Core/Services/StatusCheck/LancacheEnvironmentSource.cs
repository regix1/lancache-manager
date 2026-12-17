using Docker.DotNet;
using Docker.DotNet.Models;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Core.Services.StatusCheck;

/// <summary>
/// Docker-inspect-first, <c>.env</c>-file-second tiered environment value lookup (contract
/// amendment v1.2). Merges <c>Config.Env</c> from the running lancache-dns container with the
/// cache/monolithic container as a per-key fallback (DNS wins on overlap - these variables
/// typically live on the DNS container's compose service), cached briefly to avoid a Docker API
/// round trip per key per sweep/dropdown request.
/// </summary>
public sealed class LancacheEnvironmentSource : ILancacheEnvironmentSource
{
    private static readonly TimeSpan _dockerEnvCacheTtl = TimeSpan.FromSeconds(60);

    // A failed read is kept for less time than an answer, so a Docker that does not answer costs one
    // wait per window instead of one per lookup, and a recovered Docker is read again soon.
    private static readonly TimeSpan _failedDockerEnvCacheTtl = TimeSpan.FromSeconds(30);

    private readonly ILogger<LancacheEnvironmentSource> _logger;
    private readonly ILancacheEnvFileReader _envReader;
    private readonly DockerClient? _dockerClient;

    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private Dictionary<string, string>? _cachedDockerEnv;
    private DateTime _cachedDockerEnvExpiresAtUtc = DateTime.MinValue;

    public LancacheEnvironmentSource(
        ILogger<LancacheEnvironmentSource> logger,
        ILancacheEnvFileReader envReader)
    {
        _logger = logger;
        _envReader = envReader;

        try
        {
            if (!OperatingSystemDetector.IsWindows && File.Exists("/var/run/docker.sock"))
            {
                _dockerClient = new DockerClientConfiguration(new Uri("unix:///var/run/docker.sock")).CreateClient();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Status Check: Docker client not available for tiered env lookup - falling back to .env file only");
        }
    }

    public async Task<EnvValueResult> GetValueAsync(string key, CancellationToken cancellationToken)
    {
        var dockerValue = await TryGetFromDockerAsync(key, cancellationToken);
        if (dockerValue != null)
        {
            return new EnvValueResult { Value = dockerValue, Source = EnvValueSource.DockerInspect };
        }

        return new EnvValueResult { Value = _envReader.TryGetValue(key), Source = EnvValueSource.EnvFile };
    }

    private async Task<string?> TryGetFromDockerAsync(string key, CancellationToken cancellationToken)
    {
        if (_dockerClient == null)
        {
            return null;
        }

        Dictionary<string, string> env = await GetMergedDockerEnvAsync(cancellationToken);
        return env.TryGetValue(key, out var value) ? value : null;
    }

    private async Task<Dictionary<string, string>> GetMergedDockerEnvAsync(CancellationToken cancellationToken)
    {
        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedDockerEnv != null && DateTime.UtcNow < _cachedDockerEnvExpiresAtUtc)
            {
                return _cachedDockerEnv;
            }

            var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(DockerContainerMatching.DockerReadLimit);
            try
            {
                // ListContainersAsync opens the Docker socket with a connect that takes no token, so it may ignore its token when the daemon hangs.
                IList<ContainerListResponse> containers = await _dockerClient!.Containers.ListContainersAsync(new ContainersListParameters { All = false }, limit.Token).WaitAsync(limit.Token);

                // Cache/monolithic container merged FIRST (lower priority - fills gaps); the
                // lancache-dns container merged SECOND so its values win on any key overlap.
                var cacheContainer = containers.FirstOrDefault(c =>
                    !DockerContainerMatching.IsManagerContainer(c.Names ?? new List<string>(), c.Image ?? string.Empty) &&
                    !DockerContainerMatching.IsDnsContainer(c.Names ?? new List<string>()) &&
                    DockerContainerMatching.IsLancacheCacheContainer(c.Image ?? string.Empty, c.Names ?? new List<string>()));
                if (cacheContainer != null)
                {
                    await MergeContainerEnvAsync(merged, cacheContainer.ID, limit.Token);
                }

                var dnsContainer = containers.FirstOrDefault(c => DockerContainerMatching.IsDnsContainer(c.Names ?? new List<string>()));
                if (dnsContainer != null)
                {
                    await MergeContainerEnvAsync(merged, dnsContainer.ID, limit.Token);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // A canceled read is not the containers' env: leave the cache as it was.
                throw;
            }
            catch (Exception ex)
            {
                // A failed or timed-out read is not the containers' env either: answer from what was read, and keep
                // it only for the short failure window.
                _logger.LogDebug(ex, "Status Check: failed to read Docker container env for tiered env lookup");
                _cachedDockerEnv = merged;
                _cachedDockerEnvExpiresAtUtc = DateTime.UtcNow + _failedDockerEnvCacheTtl;
                return merged;
            }

            _cachedDockerEnv = merged;
            _cachedDockerEnvExpiresAtUtc = DateTime.UtcNow + _dockerEnvCacheTtl;
            return merged;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    // A failed inspect ends the whole read in GetMergedDockerEnvAsync, so a partial env is kept only for the short
    // failure window.
    private async Task MergeContainerEnvAsync(Dictionary<string, string> merged, string containerId, CancellationToken cancellationToken)
    {
        // InspectContainerAsync opens the Docker socket with a connect that takes no token, so it may ignore its token when the daemon hangs.
        ContainerInspectResponse inspect = await _dockerClient!.Containers.InspectContainerAsync(containerId, cancellationToken).WaitAsync(cancellationToken);
        IList<string>? envList = inspect.Config?.Env;
        if (envList == null)
        {
            return;
        }

        foreach (string entry in envList)
        {
            int separatorIndex = entry.IndexOf('=');
            if (separatorIndex <= 0)
            {
                continue;
            }

            merged[entry[..separatorIndex]] = entry[(separatorIndex + 1)..];
        }
    }
}
