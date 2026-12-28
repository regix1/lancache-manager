// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Net.Sockets;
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
    private bool _lastDockerEnvReadFailed;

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

    public Task<EnvValueResult> GetValueAsync(string key, CancellationToken cancellationToken)
        => GetValueAsync(key, rereadAfterFailure: false, cancellationToken);

    public async Task<EnvValueResult> GetValueAsync(string key, bool rereadAfterFailure, CancellationToken cancellationToken)
    {
        (string? dockerValue, bool readFailed) = await TryGetFromDockerAsync(key, rereadAfterFailure, cancellationToken);
        if (dockerValue != null)
        {
            return new EnvValueResult { Value = dockerValue, Source = EnvValueSource.DockerInspect };
        }

        string? fileValue = _envReader.TryGetValue(key);
        return new EnvValueResult
        {
            Value = fileValue,
            Source = EnvValueSource.EnvFile,
            DockerUnread = readFailed && fileValue == null
        };
    }

    private async Task<(string? Value, bool ReadFailed)> TryGetFromDockerAsync(string key, bool rereadAfterFailure, CancellationToken cancellationToken)
    {
        if (_dockerClient == null)
        {
            return (null, false);
        }

        (Dictionary<string, string> env, bool readFailed) = await GetMergedDockerEnvAsync(rereadAfterFailure, cancellationToken);
        return (env.GetValueOrDefault(key), readFailed);
    }

    private async Task<(Dictionary<string, string> Env, bool ReadFailed)> GetMergedDockerEnvAsync(bool rereadAfterFailure, CancellationToken cancellationToken)
    {
        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedDockerEnv != null && DateTime.UtcNow < _cachedDockerEnvExpiresAtUtc
                && !(rereadAfterFailure && _lastDockerEnvReadFailed))
            {
                return (_cachedDockerEnv, _lastDockerEnvReadFailed);
            }

            var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool anyContainerFailed = false;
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
                if (cacheContainer != null && !await MergeContainerEnvAsync(merged, cacheContainer.ID, limit.Token))
                {
                    anyContainerFailed = true;
                }

                var dnsContainer = containers.FirstOrDefault(c => DockerContainerMatching.IsDnsContainer(c.Names ?? new List<string>()));
                if (dnsContainer != null && !await MergeContainerEnvAsync(merged, dnsContainer.ID, limit.Token))
                {
                    anyContainerFailed = true;
                    // The DNS container's values win over the cache container's, so without them the cache
                    // container's value may be the wrong one.
                    merged.Clear();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // A canceled read is not the containers' env: leave the cache as it was.
                throw;
            }
            catch (Exception ex)
            {
                // A failed or timed-out read is not the containers' env either: drop what was read, because the
                // DNS container comes last, and keep the empty answer only for the short failure window. A socket
                // the manager may not open is an install without Docker, so nothing is left unread there.
                bool socketRefused = ex is HttpRequestException { InnerException: SocketException { SocketErrorCode: SocketError.AccessDenied } };
                _logger.LogDebug(ex, "Status Check: failed to read Docker container env for tiered env lookup");
                merged.Clear();
                _cachedDockerEnv = merged;
                _cachedDockerEnvExpiresAtUtc = DateTime.UtcNow + _failedDockerEnvCacheTtl;
                _lastDockerEnvReadFailed = !socketRefused;
                return (merged, _lastDockerEnvReadFailed);
            }

            _cachedDockerEnv = merged;
            _cachedDockerEnvExpiresAtUtc = DateTime.UtcNow + (anyContainerFailed ? _failedDockerEnvCacheTtl : _dockerEnvCacheTtl);
            _lastDockerEnvReadFailed = anyContainerFailed;
            return (merged, anyContainerFailed);
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    // Returns false when inspecting this container fails while the read's time limit is still open, so the other
    // container's env is still merged and the caller keeps the partial result only for the short failure window.
    private async Task<bool> MergeContainerEnvAsync(Dictionary<string, string> merged, string containerId, CancellationToken cancellationToken)
    {
        ContainerInspectResponse inspect;
        try
        {
            // InspectContainerAsync opens the Docker socket with a connect that takes no token, so it may ignore its token when the daemon hangs.
            inspect = await _dockerClient!.Containers.InspectContainerAsync(containerId, cancellationToken).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Status Check: failed to inspect Docker container {ContainerId} for tiered env lookup", containerId);
            return false;
        }

        IList<string>? envList = inspect.Config?.Env;
        if (envList == null)
        {
            return true;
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

        return true;
    }
}
