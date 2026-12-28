// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Docker.DotNet;
using Docker.DotNet.Models;
using LancacheManager.Core.Interfaces;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Production <see cref="IPrefillContainerGateway"/> backed by a Docker.DotNet <see cref="DockerClient"/>.
/// Every member delegates one-to-one to the matching <c>DockerClient</c> call, except
/// <see cref="GetDistributionDigestAsync"/>, which sends its one Engine request itself. Short calls, including the
/// open step of logs and exec, fail with <see cref="DockerTimeoutException"/> after <c>_shortCallLimit</c>
/// instead of Docker.DotNet's 100-second default; a pull fails after <c>_pullSilenceLimit</c> without a
/// progress message. A cancel of the caller's own token stays a cancel. <see cref="ConnectAsync"/> keeps a
/// client only after its version call answers.
/// </summary>
public sealed class DockerPrefillContainerGateway : IPrefillContainerGateway
{
    private static readonly TimeSpan _shortCallLimit = TimeSpan.FromSeconds(10);

    // Docker sends no pull message while it resolves the manifest or waits on a slow registry or disk, and
    // nothing promises a message every 10 seconds, so a pull ends only after a minute without one.
    private static readonly TimeSpan _pullSilenceLimit = TimeSpan.FromSeconds(60);

    private DockerClient? _client;
    private HttpClient? _engine;
    private bool _disposed;

    public bool IsAvailable => _client != null;

    public bool IsDockerDesktop { get; private set; }

    public async Task<VersionResponse> ConnectAsync(Uri dockerUri, CancellationToken cancellationToken)
    {
        var client = new DockerClientConfiguration(dockerUri).CreateClient();
        VersionResponse version;
        try
        {
            version = await WithinLimitAsync(cancellationToken => client.System.GetVersionAsync(cancellationToken), cancellationToken);
            // Read before the client is kept, so no caller sees the gateway available with the engine kind unset.
            try
            {
                SystemInfoResponse system = await WithinLimitAsync(cancellationToken => client.System.GetSystemInfoAsync(cancellationToken), cancellationToken);
                IsDockerDesktop = system.OperatingSystem?.StartsWith("Docker Desktop", StringComparison.Ordinal) == true;
            }
            catch (Exception ex) when (ex is DockerApiException or DockerTimeoutException)
            {
                // An engine that answered the version check but refuses or ignores this read (a socket proxy may
                // allow only the container calls) still runs prefill. It is counted as Docker Desktop, where a
                // gateway stands for every LAN client, so no old run is given a gateway on a guess.
                IsDockerDesktop = true;
            }
        }
        catch
        {
            // A connect that fails keeps no client, so it closes the one it built.
            client.Dispose();
            throw;
        }
        _client = client;
        // Docker.DotNet has no distribution call, so that one request goes over the same endpoint directly.
        _engine = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = (_, cancellationToken) => OpenEngineStreamAsync(dockerUri, cancellationToken)
        })
        {
            BaseAddress = new Uri("http://localhost")
        };
        return version;
    }

    private static async ValueTask<Stream> OpenEngineStreamAsync(Uri dockerUri, CancellationToken cancellationToken)
    {
        if (dockerUri.Scheme == "npipe")
        {
            // npipe://./pipe/docker_engine: the server is the host and the pipe is the last segment.
            var pipe = new NamedPipeClientStream(dockerUri.Host, dockerUri.Segments[^1], PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(cancellationToken);
            }
            catch
            {
                // The handler owns only a stream this method returns, so a connect that fails closes its own.
                await pipe.DisposeAsync();
                throw;
            }
            return pipe;
        }

        Socket socket;
        EndPoint endpoint;
        if (dockerUri.Scheme == "unix")
        {
            socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            endpoint = new UnixDomainSocketEndPoint(dockerUri.LocalPath);
        }
        else
        {
            socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            endpoint = new DnsEndPoint(dockerUri.Host, dockerUri.Port);
        }
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        return new NetworkStream(socket, ownsSocket: true);
    }

    private DockerClient Client => _client
        ?? throw new InvalidOperationException("Docker client is not connected. Check IsAvailable before invoking container operations.");

    private HttpClient Engine => _engine
        ?? throw new InvalidOperationException("Docker client is not connected. Check IsAvailable before invoking container operations.");

    private static async Task<T> WithinLimitAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_shortCallLimit);
        try
        {
            return await call(limit.Token);
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new DockerTimeoutException($"Docker did not answer within {_shortCallLimit.TotalSeconds:0} seconds.", ex);
        }
    }

    private static async Task WithinLimitAsync(Func<CancellationToken, Task> call, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_shortCallLimit);
        try
        {
            await call(limit.Token);
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new DockerTimeoutException($"Docker did not answer within {_shortCallLimit.TotalSeconds:0} seconds.", ex);
        }
    }

    public Task<IList<ContainerListResponse>> ListContainersAsync(ContainersListParameters parameters, CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Containers.ListContainersAsync(parameters, cancellationToken), cancellationToken);

    public Task<IList<NetworkResponse>> ListNetworksAsync(CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Networks.ListNetworksAsync(new NetworksListParameters(), cancellationToken), cancellationToken);

    public Task<CreateContainerResponse> CreateContainerAsync(CreateContainerParameters parameters, CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Containers.CreateContainerAsync(parameters, cancellationToken), cancellationToken);

    public Task<bool> StartContainerAsync(string id, ContainerStartParameters? parameters, CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Containers.StartContainerAsync(id, parameters, cancellationToken), cancellationToken);

    public Task<bool> StopContainerAsync(string id, ContainerStopParameters parameters, CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Containers.StopContainerAsync(id, parameters, cancellationToken), cancellationToken);

    public Task KillContainerAsync(string id, ContainerKillParameters parameters, CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Containers.KillContainerAsync(id, parameters, cancellationToken), cancellationToken);

    public Task RemoveContainerAsync(string id, ContainerRemoveParameters parameters, CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Containers.RemoveContainerAsync(id, parameters, cancellationToken), cancellationToken);

    public Task<ContainerInspectResponse> InspectContainerAsync(string id, CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Containers.InspectContainerAsync(id, cancellationToken), cancellationToken);

    public Task<MultiplexedStream> GetContainerLogsAsync(string id, bool tty, ContainerLogsParameters parameters, CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Containers.GetContainerLogsAsync(id, tty, parameters, cancellationToken), cancellationToken);

    public Task RemoveVolumeAsync(string name, bool force, CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Volumes.RemoveAsync(name, force, cancellationToken), cancellationToken);

    public Task<VolumeResponse> InspectVolumeAsync(string name, CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Volumes.InspectAsync(name, cancellationToken), cancellationToken);

    public async Task CreateImageAsync(ImagesCreateParameters parameters, AuthConfig? authConfig, IProgress<JSONMessage> progress, CancellationToken cancellationToken)
    {
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        silence.CancelAfter(_pullSilenceLimit);
        try
        {
            await Client.Images.CreateImageAsync(parameters, authConfig, new PullProgress(silence, progress), silence.Token);
        }
        catch (OperationCanceledException ex) when (silence.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new DockerTimeoutException($"Docker reported no pull progress for {_pullSilenceLimit.TotalSeconds:0} seconds.", ex);
        }
    }

    // Docker.DotNet reports each pull message from its own read loop, so the limit restarts before the next
    // read and no report arrives after the pull has ended.
    private sealed class PullProgress(CancellationTokenSource silence, IProgress<JSONMessage> progress) : IProgress<JSONMessage>
    {
        public void Report(JSONMessage value)
        {
            silence.CancelAfter(_pullSilenceLimit);
            progress.Report(value);
        }
    }

    public Task<ImageInspectResponse> InspectImageAsync(string name, CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Images.InspectImageAsync(name, cancellationToken), cancellationToken);

    public async Task<string> GetDistributionDigestAsync(string name, CancellationToken cancellationToken)
    {
        // The registry lookup is the step of a pull that sends no progress message, so it gets the same limit.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_pullSilenceLimit);
        try
        {
            using var response = await Engine.GetAsync($"/distribution/{name}/json", limit.Token);
            var body = await response.Content.ReadAsStringAsync(limit.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw new DockerApiException(response.StatusCode, body);
            }

            using var document = JsonDocument.Parse(body);
            var digest = document.RootElement.GetProperty("Descriptor").GetProperty("digest").GetString();
            if (string.IsNullOrWhiteSpace(digest))
            {
                throw new InvalidOperationException($"Docker returned no registry digest for {name}.");
            }
            return digest;
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new DockerTimeoutException($"Docker did not answer the registry lookup within {_pullSilenceLimit.TotalSeconds:0} seconds.", ex);
        }
    }

    public Task<ContainerExecCreateResponse> ExecCreateContainerAsync(string id, ContainerExecCreateParameters parameters, CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Exec.ExecCreateContainerAsync(id, parameters, cancellationToken), cancellationToken);

    public Task<MultiplexedStream> StartAndAttachContainerExecAsync(string execId, bool tty, CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Exec.StartAndAttachContainerExecAsync(execId, tty, cancellationToken), cancellationToken);

    public Task<ContainerExecInspectResponse> InspectContainerExecAsync(string execId, CancellationToken cancellationToken)
        => WithinLimitAsync(cancellationToken => Client.Exec.InspectContainerExecAsync(execId, cancellationToken), cancellationToken);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _client?.Dispose();
        _client = null;
        _engine?.Dispose();
        _engine = null;
    }
}
