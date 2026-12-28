using Docker.DotNet;
using Docker.DotNet.Models;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A single simulated Docker container in the <see cref="RecordingContainerGateway"/> inventory. Only the
/// fields the prefill daemon startup reconcile reads are modeled (name, running state, labels, env).
/// </summary>
internal sealed class FakeContainer
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public bool Running { get; set; }
    public string ImageId { get; set; } = "sha256:testimageid0000";
    public Dictionary<string, string> Labels { get; init; } = new();
    public List<string> Env { get; init; } = new();
    public HostConfig HostConfig { get; init; } = new();
    public IList<MountPoint>? Mounts { get; init; }
    public IDictionary<string, EndpointSettings>? Networks { get; init; }

    public ContainerListResponse ToListResponse() => new()
    {
        ID = Id,
        Names = new List<string> { Name.StartsWith('/') ? Name : "/" + Name },
        Image = "test-image",
        ImageID = ImageId,
        State = Running ? "running" : "exited",
        Status = Running ? "Up 1 minute" : "Exited (0)",
        Labels = new Dictionary<string, string>(Labels),
        Mounts = Mounts,
        NetworkSettings = new SummaryNetworkSettings { Networks = Networks }
    };

    public ContainerInspectResponse ToInspectResponse() => new()
    {
        ID = Id,
        Image = ImageId,
        Name = Name.StartsWith('/') ? Name : "/" + Name,
        State = new ContainerState { Running = Running, Status = Running ? "running" : "exited", ExitCode = 0 },
        Config = new Config { Env = new List<string>(Env), Labels = new Dictionary<string, string>(Labels) },
        HostConfig = HostConfig,
        Mounts = Mounts,
        NetworkSettings = new NetworkSettings { Ports = HostConfig.PortBindings }
    };
}

/// <summary>
/// In-memory <see cref="IPrefillContainerGateway"/> that simulates a Docker container inventory so the
/// prefill daemon startup reconcile (cleanup -&gt; re-adopt -&gt; recreate) can be driven end-to-end
/// without a live Docker daemon. Records every container operation (a docker spy) and supports
/// per-operation failure injection. Inventory mutations are serialized while request barriers wait outside the lock.
/// </summary>
internal sealed class RecordingContainerGateway : IPrefillContainerGateway
{
    private readonly List<FakeContainer> _containers = new();
    private readonly object _sync = new();
    private Exception? _pendingCreateFailure;
    private Exception? _pendingStartFailure;
    private Exception? _pendingRemoveFailure;
    private Exception? _pendingKillFailure;
    private Exception? _pendingRemoveVolumeFailure;
    private Exception? _createdFailure;
    private Exception? _pendingNetworkListFailure;
    private Exception? _pendingListFailure;
    private readonly List<NetworkResponse> _networks = new();

    public RecordingContainerGateway(bool available = true)
    {
        IsAvailable = available;
    }

    /// <summary>Ordered op log: e.g. "Create:steam-daemon-persistent", "Stop:{id}", "Remove:{id}".</summary>
    public List<string> Calls { get; } = new();

    private bool _available;
    private int _unavailableReads;

    public bool IsAvailable
    {
        get => Interlocked.Exchange(ref _unavailableReads, 0) != 1 && _available;
        private set => _available = value;
    }

    /// <summary>The next read of <see cref="IsAvailable"/> answers false, as a read taken just before a connect finished.</summary>
    public void ReportUnavailableOnce() => Interlocked.Exchange(ref _unavailableReads, 1);

    public bool Disposed { get; private set; }
    public Queue<Exception> ImagePullFailures { get; } = new();
    public List<JSONMessage> ImagePullMessages { get; } = new();
    public Action<JSONMessage>? OnImagePullMessage { get; set; }
    public bool ImageExists { get; set; } = true;
    public string ResolvedImageId { get; set; } = "sha256:testimageid0000";
    /// <summary>True answers as Docker Desktop; the default answers as a native engine.</summary>
    public bool IsDockerDesktop { get; set; }
    public Action? OnImagePull { get; set; }
    public Action? OnImageInspect { get; set; }
    public bool HoldImagePull { get; set; }
    public TaskCompletionSource ImagePullEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseImagePull { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool HoldImageInspect { get; set; }
    public TaskCompletionSource ImageInspectEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseImageInspect { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool HoldStartContainer { get; set; }
    // A started container that exits at once, as one whose image crashes on start.
    public bool ExitOnStart { get; set; }
    public bool CompleteStartAfterCancellation { get; set; }
    public bool HoldCreateContainer { get; set; }
    public bool HoldCreateUntilCanceled { get; set; }
    public bool HoldRemoveContainer { get; set; }
    public bool HoldStopContainer { get; set; }
    /// <summary>Runs inside every container stop before it answers, so a test can hold, delay or fail the stop.</summary>
    public Func<Task>? OnStop { get; set; }
    public bool HoldGetVersion { get; set; }
    /// <summary>Holds the version answer until <see cref="ReleaseVersion"/>; <see cref="HoldGetVersion"/> then decides whether it answers.</summary>
    public bool HoldVersionAnswer { get; set; }
    public TaskCompletionSource VersionEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseVersion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool HoldListContainers { get; set; }
    /// <summary>While set, every container list is refused with this error, as an engine that answers but cannot list.</summary>
    public Exception? ListRefusal { get; set; }
    /// <summary>Runs inside every container list before it answers, so a test can hold the list.</summary>
    public Func<Task>? OnList { get; set; }
    /// <summary>Holds every network list until <see cref="ReleaseNetworkList"/>.</summary>
    public bool HoldNetworkList { get; set; }
    public TaskCompletionSource ReleaseNetworkList { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool HoldRemoveVolume { get; set; }
    public Func<Task>? OnRemoveVolume { get; set; }
    /// <summary>
    /// The named volumes the engine holds. A remove the engine carries out takes the name off, and a volume read
    /// answers from this list. A remove the engine finishes after the caller stopped waiting takes it off through
    /// <see cref="OnRemoveVolume"/> before the failure set by <see cref="FailNextRemoveVolume"/> is thrown.
    /// </summary>
    public HashSet<string> Volumes { get; } = new(StringComparer.Ordinal);
    public bool HoldInspectContainer { get; set; }
    /// <summary>The inspect of this container id waits until its caller cancels.</summary>
    public string? HoldInspectUntilCanceled { get; set; }
    public TaskCompletionSource InspectContainerEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool HoldKillContainer { get; set; }
    public TaskCompletionSource KillContainerEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseKillContainer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>How many next creates fail because another container still holds the requested name.</summary>
    public int CreateConflicts { get; set; }
    public TaskCompletionSource CreateContainerEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseCreateContainer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<(string Id, ContainerRemoveParameters Parameters)> Removals { get; } = new();
    public List<(string Id, ContainerStopParameters Parameters)> Stops { get; } = new();
    public List<CreateContainerParameters> CreatedParameters { get; } = new();
    public List<ImagesCreateParameters> ImagePulls { get; } = new();
    public TaskCompletionSource StartContainerEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseStartContainer { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int CountOf(string opPrefix) { lock (_sync) return Calls.Count(c => c.StartsWith(opPrefix, StringComparison.Ordinal)); }
    public int DestructiveCallCount
    {
        get
        {
            lock (_sync) return Calls.Count(c => c.StartsWith("Stop:", StringComparison.Ordinal)
                      || c.StartsWith("Kill:", StringComparison.Ordinal)
                      || c.StartsWith("Remove:", StringComparison.Ordinal)
                      || c.StartsWith("RemoveVolume:", StringComparison.Ordinal));
        }
    }

    public FakeContainer AddContainer(FakeContainer container)
    {
        lock (_sync) _containers.Add(container);
        return container;
    }

    public bool ContainsContainer(string id) { lock (_sync) return _containers.Any(c => c.Id == id); }
    public int ContainerCount { get { lock (_sync) return _containers.Count; } }
    public FakeContainer? FindByName(string name)
    {
        lock (_sync) return _containers.FirstOrDefault(c => c.Name.TrimStart('/') == name.TrimStart('/'));
    }

    /// <summary>Injects a failure on the next <see cref="CreateContainerAsync"/> call (cleared after it fires).</summary>
    public void FailNextCreateContainer(Exception failure) { lock (_sync) _pendingCreateFailure = failure; }
    public void FailNextStartContainer(Exception failure) { lock (_sync) _pendingStartFailure = failure; }
    public void FailCreatedContainer(Exception failure) { lock (_sync) _createdFailure = failure; }
    public void FailNextKillContainer(Exception failure) { lock (_sync) _pendingKillFailure = failure; }

    /// <summary>Injects a failure on the next <see cref="ListNetworksAsync"/> call (cleared after it fires).</summary>
    public void FailNextNetworkList(Exception failure) { lock (_sync) _pendingNetworkListFailure = failure; }

    /// <summary>Adds a Docker network whose IPAM config holds this gateway; no container needs to sit on it.</summary>
    public void AddNetwork(string name, string gateway)
    {
        lock (_sync) _networks.Add(new NetworkResponse
        {
            Name = name,
            IPAM = new IPAM { Config = new List<IPAMConfig> { new() { Gateway = gateway } } }
        });
    }

    /// <summary>Injects a failure on the next <see cref="RemoveContainerAsync"/> call (cleared after it fires). The
    /// op is still logged to <see cref="Calls"/> before it throws, matching a real Docker call that reached the daemon.</summary>
    public void FailNextRemoveContainer(Exception failure) { lock (_sync) _pendingRemoveFailure = failure; }
    public void FailNextRemoveVolume(Exception failure) { lock (_sync) _pendingRemoveVolumeFailure = failure; }

    /// <summary>Injects a failure on the next <see cref="ListContainersAsync"/> call (cleared after it fires), for
    /// example the caller's cancel that a real Docker call answers with.</summary>
    public void FailNextListContainers(Exception failure) { lock (_sync) _pendingListFailure = failure; }

    /// <summary>Drops the client, as a Docker the manager never reached leaves it.</summary>
    public void Reset() => IsAvailable = false;
    public void Dispose() => Disposed = true;

    // A Docker engine that never answers: the production gateway gives up on the call at its limit.
    internal static DockerTimeoutException NoAnswer() => new("Docker did not answer within 10 seconds.", new OperationCanceledException());

    // The production gateway refuses every call on a client that was never connected or was dropped.
    private void EnsureConnected()
    {
        if (!IsAvailable)
            throw new InvalidOperationException("Docker client is not connected. Check IsAvailable before invoking container operations.");
    }

    public async Task<Docker.DotNet.Models.VersionResponse> ConnectAsync(Uri dockerUri, CancellationToken cancellationToken)
    {
        lock (_sync) Calls.Add("Version");
        if (HoldVersionAnswer)
        {
            VersionEntered.TrySetResult();
            await ReleaseVersion.Task;
        }
        if (HoldGetVersion)
            throw NoAnswer();
        IsAvailable = true;
        return new Docker.DotNet.Models.VersionResponse { Version = "test-engine" };
    }

    public async Task<IList<NetworkResponse>> ListNetworksAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        lock (_sync) Calls.Add("ListNetworks");
        if (HoldNetworkList)
        {
            await ReleaseNetworkList.Task;
        }
        lock (_sync)
        {
            if (_pendingNetworkListFailure is { } listFailure)
            {
                _pendingNetworkListFailure = null;
                throw listFailure;
            }
            return _networks.ToList();
        }
    }

    public async Task<IList<ContainerListResponse>> ListContainersAsync(ContainersListParameters parameters, CancellationToken cancellationToken)
    {
        EnsureConnected();
        lock (_sync) Calls.Add("List");
        if (OnList is { } onList)
            await onList();
        if (HoldListContainers)
            throw NoAnswer();
        if (ListRefusal is { } refusal)
            throw refusal;
        lock (_sync)
        {
            if (_pendingListFailure != null)
            {
                Exception failure = _pendingListFailure;
                _pendingListFailure = null;
                throw failure;
            }

            IEnumerable<FakeContainer> query = _containers;

            if (parameters.All == false)
            {
                query = query.Where(c => c.Running);
            }

            if (parameters.Filters != null)
            {
                if (parameters.Filters.TryGetValue("name", out var nameFilters) && nameFilters.Count > 0)
                {
                    // Docker's name filter is a substring match.
                    query = query.Where(c => nameFilters.Keys.Any(n => c.Name.Contains(n, StringComparison.Ordinal)));
                }

                if (parameters.Filters.TryGetValue("label", out var labelFilters) && labelFilters.Count > 0)
                {
                    query = query.Where(c => labelFilters.Keys.All(l => MatchesLabel(c, l)));
                }
            }

            return query.Select(c => c.ToListResponse()).ToList();
        }
    }

    private static bool MatchesLabel(FakeContainer container, string labelFilter)
    {
        var eq = labelFilter.IndexOf('=');
        if (eq < 0)
        {
            return container.Labels.ContainsKey(labelFilter);
        }

        var key = labelFilter[..eq];
        var value = labelFilter[(eq + 1)..];
        return container.Labels.TryGetValue(key, out var actual) && actual == value;
    }

    public async Task<CreateContainerResponse> CreateContainerAsync(CreateContainerParameters parameters, CancellationToken cancellationToken)
    {
        EnsureConnected();
        string id;
        Exception? failure;
        lock (_sync)
        {
            if (CreateConflicts > 0)
            {
                CreateConflicts--;
                throw new DockerApiException(System.Net.HttpStatusCode.Conflict,
                    $"Conflict. The container name \"/{parameters.Name}\" is already in use by another container.");
            }
            Calls.Add($"Create:{parameters.Name}");
            CreatedParameters.Add(parameters);
            if (_pendingCreateFailure != null)
            {
                var rejected = _pendingCreateFailure;
                _pendingCreateFailure = null;
                throw rejected;
            }
            id = Guid.NewGuid().ToString("N");
            var volumeMounts = parameters.HostConfig?.Binds?
                .Select(bind =>
                {
                    var colon = bind.IndexOf(':');
                    if (colon <= 0) return null;
                    var source = bind[..colon];
                    if (source.Contains('/') || source.Contains('\\')) return null;
                    var rest = bind[(colon + 1)..];
                    var targetEnd = rest.IndexOf(':');
                    var destination = targetEnd >= 0 ? rest[..targetEnd] : rest;
                    return new MountPoint { Type = "volume", Name = source, Destination = destination };
                })
                .OfType<MountPoint>()
                .ToList();
            _containers.Add(new FakeContainer
            {
                Id = id,
                Name = parameters.Name ?? id,
                Running = false,
                ImageId = parameters.Image,
                Labels = parameters.Labels != null ? new Dictionary<string, string>(parameters.Labels) : new(),
                Env = parameters.Env != null ? new List<string>(parameters.Env) : new(),
                HostConfig = parameters.HostConfig ?? new HostConfig(),
                Mounts = volumeMounts is { Count: > 0 } ? volumeMounts : null
            });
            failure = _createdFailure;
            _createdFailure = null;
        }
        CreateContainerEntered.TrySetResult();
        if (HoldCreateUntilCanceled)
        {
            // TaskCompletionSource.Task takes no token
            await ReleaseCreateContainer.Task.WaitAsync(cancellationToken);
        }
        else if (HoldCreateContainer)
        {
            await ReleaseCreateContainer.Task;
        }
        if (failure != null)
            throw failure;
        return new CreateContainerResponse { ID = id };
    }

    public async Task<bool> StartContainerAsync(
        string id, ContainerStartParameters? parameters, CancellationToken cancellationToken)
    {
        EnsureConnected();
        lock (_sync)
        {
            Calls.Add($"Start:{id}");
            if (_pendingStartFailure is not null)
            {
                var failure = _pendingStartFailure;
                _pendingStartFailure = null;
                throw failure;
            }
            if (!CompleteStartAfterCancellation && !ExitOnStart)
            {
                var container = _containers.FirstOrDefault(c => c.Id == id);
                if (container != null)
                    container.Running = true;
            }
        }
        StartContainerEntered.TrySetResult();
        if (CompleteStartAfterCancellation)
        {
            await ReleaseStartContainer.Task;
            lock (_sync)
            {
                var container = _containers.FirstOrDefault(c => c.Id == id);
                if (container != null)
                    container.Running = true;
                Calls.Add($"StartCompleted:{id}");
            }
        }
        else if (HoldStartContainer)
        {
            // TaskCompletionSource.Task takes no token
            await ReleaseStartContainer.Task.WaitAsync(cancellationToken);
        }
        return true;
    }

    public async Task<bool> StopContainerAsync(string id, ContainerStopParameters parameters, CancellationToken cancellationToken)
    {
        EnsureConnected();
        Func<Task>? onStop;
        lock (_sync)
        {
            Calls.Add($"Stop:{id}");
            Stops.Add((id, new ContainerStopParameters
            {
                WaitBeforeKillSeconds = parameters.WaitBeforeKillSeconds
            }));
            onStop = OnStop;
        }
        if (onStop is not null)
        {
            await onStop();
        }
        lock (_sync)
        {
            if (HoldStopContainer)
                throw NoAnswer();
            var container = _containers.FirstOrDefault(c => c.Id == id);
            if (container != null)
            {
                container.Running = false;
            }

            return true;
        }
    }

    public async Task KillContainerAsync(string id, ContainerKillParameters parameters, CancellationToken cancellationToken)
    {
        EnsureConnected();
        if (HoldKillContainer)
        {
            KillContainerEntered.TrySetResult();
            await ReleaseKillContainer.Task;
        }
        lock (_sync)
        {
            Calls.Add($"Kill:{id}");
            if (_pendingKillFailure != null)
            {
                var failure = _pendingKillFailure;
                _pendingKillFailure = null;
                throw failure;
            }
            var container = _containers.FirstOrDefault(c => c.Id == id);
            if (container != null)
                container.Running = false;
        }
    }

    public Task RemoveContainerAsync(string id, ContainerRemoveParameters parameters, CancellationToken cancellationToken)
    {
        EnsureConnected();
        lock (_sync)
        {
            Calls.Add($"Remove:{id}");
            Removals.Add((id, new ContainerRemoveParameters
            {
                Force = parameters.Force,
                RemoveVolumes = parameters.RemoveVolumes
            }));
            if (HoldRemoveContainer)
                return Task.FromException(NoAnswer());
            if (_pendingRemoveFailure != null)
            {
                var failure = _pendingRemoveFailure;
                _pendingRemoveFailure = null;
                return Task.FromException(failure);
            }
            _containers.RemoveAll(c => c.Id == id);
            return Task.CompletedTask;
        }
    }

    public async Task<ContainerInspectResponse> InspectContainerAsync(string id, CancellationToken cancellationToken)
    {
        EnsureConnected();
        lock (_sync) Calls.Add($"Inspect:{id}");
        if (id == HoldInspectUntilCanceled)
        {
            InspectContainerEntered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        lock (_sync)
        {
            if (HoldInspectContainer)
                throw NoAnswer();
            var container = _containers.FirstOrDefault(c => c.Id == id)
                ?? throw new DockerContainerNotFoundException(System.Net.HttpStatusCode.NotFound, $"No such container: {id}");
            return container.ToInspectResponse();
        }
    }

    public Task<MultiplexedStream> GetContainerLogsAsync(string id, bool tty, ContainerLogsParameters parameters, CancellationToken cancellationToken)
    {
        // Only reached on a socket-connect failure diagnostic path, which the orchestration fakes never hit.
        EnsureConnected();
        lock (_sync) Calls.Add($"Logs:{id}");
        throw new NotSupportedException("Container log streaming is not simulated by the recording gateway.");
    }

    public async Task RemoveVolumeAsync(string name, bool force, CancellationToken cancellationToken)
    {
        EnsureConnected();
        Func<Task>? onRemove;
        Exception? failure = null;
        lock (_sync)
        {
            Calls.Add($"RemoveVolume:{name}");
            if (HoldRemoveVolume)
                throw NoAnswer();
            if (_pendingRemoveVolumeFailure != null)
            {
                failure = _pendingRemoveVolumeFailure;
                _pendingRemoveVolumeFailure = null;
            }
            onRemove = OnRemoveVolume;
        }
        if (onRemove != null)
            await onRemove();
        if (failure != null)
            throw failure;
        lock (_sync) Volumes.Remove(name);
    }

    public Task<VolumeResponse> InspectVolumeAsync(string name, CancellationToken cancellationToken)
    {
        EnsureConnected();
        lock (_sync)
        {
            Calls.Add($"InspectVolume:{name}");
            if (HoldRemoveVolume)
                throw NoAnswer();
            if (!Volumes.Contains(name))
                throw new DockerApiException(System.Net.HttpStatusCode.NotFound, $"No such volume: {name}");
            return Task.FromResult(new VolumeResponse { Name = name });
        }
    }

    public async Task CreateImageAsync(ImagesCreateParameters parameters, AuthConfig? authConfig, IProgress<JSONMessage> progress, CancellationToken cancellationToken)
    {
        EnsureConnected();
        Exception? failure;
        JSONMessage[] messages;
        Action<JSONMessage>? onMessage;
        lock (_sync)
        {
            Calls.Add("CreateImage");
            ImagePulls.Add(parameters);
            ImagePullFailures.TryDequeue(out failure);
            messages = ImagePullMessages.ToArray();
            onMessage = OnImagePullMessage;
        }
        OnImagePull?.Invoke();
        ImagePullEntered.TrySetResult();
        foreach (JSONMessage message in messages)
        {
            progress.Report(message);
            onMessage?.Invoke(message);
        }
        if (HoldImagePull)
        {
            // TaskCompletionSource.Task takes no token
            await ReleaseImagePull.Task.WaitAsync(cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (failure != null) throw failure;
    }

    public async Task<ImageInspectResponse> InspectImageAsync(string name, CancellationToken cancellationToken)
    {
        EnsureConnected();
        string imageId;
        lock (_sync)
        {
            Calls.Add($"InspectImage:{name}");
            imageId = ResolvedImageId;
        }
        if (!ImageExists) throw new DockerImageNotFoundException(System.Net.HttpStatusCode.NotFound, "Image is not cached");
        ImageInspectEntered.TrySetResult();
        if (HoldImageInspect)
        {
            // TaskCompletionSource.Task takes no token
            await ReleaseImageInspect.Task.WaitAsync(cancellationToken);
        }
        OnImageInspect?.Invoke();
        return new ImageInspectResponse { ID = imageId };
    }

    // The inspected image carries no repo digest, so this digest never matches it and every check pulls.
    public Task<string> GetDistributionDigestAsync(string name, CancellationToken cancellationToken)
    {
        EnsureConnected();
        lock (_sync)
        {
            Calls.Add($"DistributionDigest:{name}");
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult("sha256:registry");
    }

    /// <summary>
    /// When set, exec create, start, and inspect throw it after <see cref="ExecSuccessesBeforeFailure"/>
    /// of them have succeeded. Unset, those calls stay unsupported.
    /// </summary>
    public Exception? ExecFailure { get; set; }

    public int ExecSuccessesBeforeFailure { get; set; }

    /// <summary>Exit code returned by an exec inspect that did not throw.</summary>
    public long ExecExitCode { get; set; }

    public bool HoldExec { get; set; }
    public TaskCompletionSource ExecEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseExec { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _execSuccesses;

    private Exception? NextExecFailure(string call)
    {
        if (ExecFailure is null)
        {
            return new NotSupportedException("Container exec is not simulated by the recording gateway.");
        }

        lock (_sync)
        {
            Calls.Add(call);
            if (_execSuccesses < ExecSuccessesBeforeFailure)
            {
                _execSuccesses++;
                return null;
            }

            return ExecFailure;
        }
    }

    public async Task<ContainerExecCreateResponse> ExecCreateContainerAsync(string id, ContainerExecCreateParameters parameters, CancellationToken cancellationToken)
    {
        if (HoldExec)
        {
            ExecEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await ReleaseExec.Task.WaitAsync(cancellationToken);
        }

        Exception? failure = NextExecFailure("ExecCreate");
        if (failure is not null)
        {
            throw failure;
        }

        return new ContainerExecCreateResponse { ID = "exec-1" };
    }

    public Task<MultiplexedStream> StartAndAttachContainerExecAsync(string execId, bool tty, CancellationToken cancellationToken)
    {
        var failure = NextExecFailure("ExecStart");
        if (failure is not null)
        {
            throw failure;
        }

        return Task.FromResult(new MultiplexedStream(Stream.Null, false));
    }

    public Task<ContainerExecInspectResponse> InspectContainerExecAsync(string execId, CancellationToken cancellationToken)
    {
        var failure = NextExecFailure("ExecInspect");
        if (failure is not null)
        {
            throw failure;
        }

        return Task.FromResult(new ContainerExecInspectResponse { ExitCode = ExecExitCode });
    }
}

/// <summary>
/// <see cref="IPrefillContainerGatewayFactory"/> that always hands back one specific gateway instance, so a
/// test can seed and assert against it directly.
/// </summary>
internal sealed class SingleContainerGatewayFactory : IPrefillContainerGatewayFactory
{
    private readonly IPrefillContainerGateway _gateway;

    public SingleContainerGatewayFactory(IPrefillContainerGateway gateway)
    {
        _gateway = gateway;
    }

    public IPrefillContainerGateway Create() => _gateway;
}

/// <summary>
/// <see cref="IPrefillContainerGatewayFactory"/> that hands back a gateway reporting Docker as
/// unavailable, so a daemon constructed with it behaves exactly like the previous
/// <c>_dockerClient == null</c> state (every container operation is skipped by its availability guard).
/// The default for daemon-service tests that never drive a container operation.
/// </summary>
internal sealed class UnavailableContainerGatewayFactory : IPrefillContainerGatewayFactory
{
    // The version check fails too, so a Start that connects again still finds Docker unavailable.
    public IPrefillContainerGateway Create() => new RecordingContainerGateway(available: false) { HoldGetVersion = true };
}

/// <summary>
/// Fake <see cref="IDaemonClient"/> used as the reconnect/create-path client in the orchestration tests.
/// It "connects" successfully so <see cref="PrefillDaemonServiceBase.ConnectAndRegisterSessionAsync"/>
/// can register/reactivate the session, records logout attempts (to prove re-adopt leaves the login
/// intact), and fails loudly on any member a startup-reconcile flow should never touch.
/// </summary>
internal sealed class FakeReconnectDaemonClient : IDaemonClient
{
    private Func<Task>? _disconnected;

    public event Func<CredentialChallenge, Task>? OnCredentialChallenge;
    public event Func<DaemonStatus, Task>? OnStatusUpdate;
    public event Func<SocketPrefillProgress, Task>? OnProgressUpdate;
    public event Func<string, Task>? OnError { add { } remove { } }
    public event Func<Task>? OnDisconnected { add => _disconnected += value; remove => _disconnected -= value; }

    public Task DisconnectAsync() => _disconnected?.Invoke() ?? Task.CompletedTask;

    public Task RaiseCredentialChallengeAsync(CredentialChallenge challenge)
        => OnCredentialChallenge?.Invoke(challenge) ?? Task.CompletedTask;

    public Task RaiseStatusAsync(DaemonStatus status)
        => OnStatusUpdate?.Invoke(status) ?? Task.CompletedTask;

    public Task RaiseProgressAsync(SocketPrefillProgress progress)
        => OnProgressUpdate?.Invoke(progress) ?? Task.CompletedTask;

    public bool Connected { get; private set; }
    public bool Disposed { get; private set; }
    public int LogoutCount { get; private set; }
    public Func<CancellationToken, Task<List<OwnedGame>>>? OwnedGamesHandler { get; set; }
    public Func<CancellationToken, Task<DaemonStatus?>>? StatusHandler { get; set; }
    public Func<List<string>, CancellationToken, Task>? SelectionHandler { get; set; }
    public Func<CancellationToken, Task>? ShutdownHandler { get; set; }
    public Func<CancellationToken, Task<bool>>? LogoutHandler { get; set; }
    public Func<CancellationToken, Task>? ConnectHandler { get; set; }
    public int SelectionCount { get; private set; }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (ConnectHandler is not null)
        {
            await ConnectHandler(cancellationToken);
        }
        Connected = true;
    }

    // The reconnect flow reconciles once with live status; returning null leaves the conservative default.
    public Task<DaemonStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
        => StatusHandler is null ? Task.FromResult<DaemonStatus?>(null) : StatusHandler(cancellationToken);

    public Task<bool> LogoutAsync(CancellationToken cancellationToken = default)
    {
        LogoutCount++;
        return LogoutHandler is null ? Task.FromResult(true) : LogoutHandler(cancellationToken);
    }

    public void Dispose() => Disposed = true;

    public Task<CommandResponse> SendCommandAsync(string type, Dictionary<string, string>? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task ProvideCredentialAsync(CredentialChallenge challenge, string credential, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<bool> ProvideAutoLoginAsync(string sessionId, string username, string refreshToken, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<bool> ProvideEpicAutoLoginAsync(string sessionId, string refreshToken, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<bool> ProvideXboxAutoLoginAsync(string sessionId, string refreshToken, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<CredentialChallenge?> WaitForChallengeAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task CancelLoginAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<List<OwnedGame>> GetOwnedGamesAsync(CancellationToken cancellationToken = default)
        => OwnedGamesHandler is null ? throw new NotSupportedException() : OwnedGamesHandler(cancellationToken);
    public Task<CdnInfoResult> GetCdnInfoAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task SetSelectedAppsAsync(List<string> appIds, CancellationToken cancellationToken = default)
    {
        SelectionCount++;
        return SelectionHandler is null ? throw new NotSupportedException() : SelectionHandler(appIds, cancellationToken);
    }
    public Task<ClearCacheResult> ClearCacheAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<SelectedAppsStatus> GetSelectedAppsStatusAsync(List<string>? operatingSystems, List<CachedAppInput> cachedApps, List<CachedDepotInput> cachedDepots, IReadOnlyList<string>? languages, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task ShutdownAsync(CancellationToken cancellationToken = default)
        => ShutdownHandler is null ? throw new NotSupportedException() : ShutdownHandler(cancellationToken);
    public void ClearPendingChallenges() { }
}

/// <summary>
/// Scripted login surface for the headless self-auth orchestration scenarios. Three shapes:
/// already-logged-in (anonymous daemons report logged-in on the first status poll - no login command
/// expected), self-auth (default: a login command flips the reported status to logged-in, no
/// challenge - the stored volume login was intact), and challenge (the login command answers with a
/// credential challenge - the stored login is missing/invalid). Challenge delivery is
/// PRODUCTION-shaped: the real transports deliver every challenge over BOTH channels - the
/// <see cref="OnCredentialChallenge"/> event (raised from the read loop) AND the command return
/// value - so this fake raises the event before returning; a fake with no-op event accessors would
/// hide a challenge-publication leak. The login and cancel commands can be held on barriers and the
/// cancel outcome scripted, for the concurrency and confirmed-cancel scenarios. Members the
/// recreate + login path never touches fail loudly.
/// </summary>
internal sealed class ScriptedLoginDaemonClient : IDaemonClient
{
    private readonly bool _alreadyLoggedIn;
    private readonly CredentialChallenge? _challengeOnLogin;

    public ScriptedLoginDaemonClient(bool alreadyLoggedIn = false, CredentialChallenge? challengeOnLogin = null)
    {
        _alreadyLoggedIn = alreadyLoggedIn;
        _challengeOnLogin = challengeOnLogin;
    }

    public int StartLoginCallCount { get; private set; }
    public int CancelLoginCallCount { get; private set; }
    public int GetStatusCallCount { get; private set; }
    public int LogoutCount { get; private set; }
    public bool Disposed { get; private set; }
    public DaemonStatus? StatusOverride { get; set; }
    public Func<CancellationToken, Task<DaemonStatus?>>? StatusHandler { get; set; }

    /// <summary>Whether the daemon acknowledges a cancel-login command (the outcome the service reads).</summary>
    public bool CancelAcknowledged { get; set; } = true;

    /// <summary>When true, a login command waits on <see cref="ReleaseStartLogin"/> before completing.</summary>
    public bool HoldStartLogin { get; set; }

    /// <summary>When true with <see cref="HoldStartLogin"/>, only the first login command waits.</summary>
    public bool HoldFirstStartLoginOnly { get; set; }

    /// <summary>Completed when a login command has been entered (barrier for concurrency tests).</summary>
    public TaskCompletionSource StartLoginEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completed by the test to let a held login command finish.</summary>
    public TaskCompletionSource ReleaseStartLogin { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>When true, a cancel-login command waits on <see cref="ReleaseCancelLogin"/> before completing.</summary>
    public bool HoldCancelLogin { get; set; }

    /// <summary>Completed when a cancel-login command has been entered (barrier for concurrency tests).</summary>
    public TaskCompletionSource CancelLoginEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completed by the test to let a held cancel-login command finish.</summary>
    public TaskCompletionSource ReleaseCancelLogin { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The daemon's own login already finished: like the real daemons, a cancel-login is acknowledged and announces nothing.</summary>
    public bool LoginFinished { get; set; }

    /// <summary>
    /// When true, only the FIRST login command yields the scripted challenge; a later one behaves
    /// like a fresh self-auth. Lets a concurrency test prove a post-cleanup manual login starts a
    /// genuinely new daemon attempt instead of inheriting the earlier challenge.
    /// </summary>
    public bool ChallengeOnlyOnFirstLogin { get; set; }

    /// <summary>
    /// When true, a challenge-less login command does NOT flip the daemon to logged-in: the daemon
    /// neither authenticates, nor challenges, nor fails - the no-response shape.
    /// </summary>
    public bool NeverAuthenticates { get; set; }

    /// <summary>
    /// When set with <see cref="NeverAuthenticates"/>, the daemon announces the unfinished sign-in with a
    /// signed-out push that carries this code, as the Steam daemon does when Steam does not answer.
    /// </summary>
    public string? NoAnswerErrorCode { get; set; }

    /// <summary>
    /// The code the signed-out push for an acknowledged cancel-login carries. The Steam daemon writes
    /// <c>auth-lost</c> for a cancel of a sign-in that has no prompt open.
    /// </summary>
    public string? CancelErrorCode { get; set; }

    /// <summary>When set, a login command fails with this, as a connect or send to a daemon whose socket is down does.</summary>
    public Exception? LoginSendFailure { get; set; }

    /// <summary>When set, a challenge wait fails with this, as one on a socket that dropped does.</summary>
    public Exception? ChallengeWaitFailure { get; set; }

    /// <summary>Raises a status push as the daemon's socket would.</summary>
    public Task RaiseStatusAsync(DaemonStatus status) => DaemonEventDispatch.InvokeAllAsync(OnStatusUpdate, status, null);

    /// <summary>When true, the login's challenge dispatch waits on <see cref="ReleaseChallengeDispatch"/>.</summary>
    public bool HoldChallengeDispatch { get; set; }

    /// <summary>Completed when the login command has installed its waiter and reached the dispatch point.</summary>
    public TaskCompletionSource ChallengeDispatchReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completed by the test to let a held challenge dispatch proceed.</summary>
    public TaskCompletionSource ReleaseChallengeDispatch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int WaitForChallengeCallCount { get; private set; }

    private bool _selfAuthenticated;

    // Shared challenge-waiter slot, mirroring the production transports' shape.
    private readonly object _challengeWaiterLock = new();
    private TaskCompletionSource<CredentialChallenge>? _challengeWaiter;
    private bool _challengeDelivered;

    public event Func<CredentialChallenge, Task>? OnCredentialChallenge;
    public event Func<DaemonStatus, Task>? OnStatusUpdate;
    public event Func<SocketPrefillProgress, Task>? OnProgressUpdate { add { } remove { } }
    public event Func<string, Task>? OnError { add { } remove { } }
    public event Func<Task>? OnDisconnected;

    /// <summary>Raises the socket drop as the daemon's transport would.</summary>
    public Task RaiseDisconnectedAsync() => DaemonEventDispatch.InvokeAllAsync(OnDisconnected, null);

    public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public async Task<DaemonStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        GetStatusCallCount++;
        if (StatusHandler is not null)
        {
            return await StatusHandler(cancellationToken);
        }
        if (StatusOverride is not null)
        {
            return StatusOverride;
        }
        return new DaemonStatus
        {
            Type = "status",
            Status = _alreadyLoggedIn || _selfAuthenticated ? "logged-in" : "awaiting-login",
            Timestamp = DateTime.UtcNow
        };
    }

    public Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => StartLoginWithDispatchAsync(timeout, () => { }, cancellationToken);

    // Reports the command as sent before its answer, as the production transport does: a cancel waits for that report.
    public async Task<CredentialChallenge?> StartLoginWithDispatchAsync(
        TimeSpan? timeout,
        Action onCommandDispatched,
        CancellationToken cancellationToken = default)
    {
        StartLoginCallCount++;
        StartLoginEntered.TrySetResult();
        if (LoginSendFailure is null)
        {
            onCommandDispatched();
        }
        if (HoldStartLogin && (!HoldFirstStartLoginOnly || StartLoginCallCount == 1))
        {
            // TaskCompletionSource.Task takes no token
            await ReleaseStartLogin.Task.WaitAsync(cancellationToken);
        }
        if (LoginSendFailure is not null)
        {
            throw LoginSendFailure;
        }

        var challenge = _challengeOnLogin;
        if (challenge is not null && ChallengeOnlyOnFirstLogin && StartLoginCallCount > 1)
        {
            challenge = null;
        }

        if (challenge is null)
        {
            if (!NeverAuthenticates)
            {
                _selfAuthenticated = true;
            }
            else if (NoAnswerErrorCode is not null)
            {
                await DaemonEventDispatch.InvokeAllAsync(OnStatusUpdate, new DaemonStatus
                {
                    Type = "status",
                    Status = "awaiting-login",
                    ErrorCode = NoAnswerErrorCode,
                    Timestamp = DateTime.UtcNow
                }, null);
            }
            return null;
        }

        // Mirror the production transports' SHARED challenge-waiter shape, so the orchestration tests prove the
        // SERVICE-level suppression gate protects the flow on its own: the login installs the shared
        // waiter, a later poll REPLACES it, and the daemon's challenge completes whoever holds the
        // slot at dispatch, before the event is raised.
        var loginWaiter = new TaskCompletionSource<CredentialChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_challengeWaiterLock)
        {
            _challengeWaiter = loginWaiter;
        }

        try
        {
            ChallengeDispatchReached.TrySetResult();
            if (HoldChallengeDispatch)
            {
                // TaskCompletionSource.Task takes no token
                await ReleaseChallengeDispatch.Task.WaitAsync(cancellationToken);
            }

            TaskCompletionSource<CredentialChallenge>? current;
            lock (_challengeWaiterLock)
            {
                current = _challengeWaiter;
                _challengeWaiter = null;
                _challengeDelivered = true;
            }
            current?.TrySetResult(challenge);

            // Production transports deliver every challenge over BOTH channels: the event (from the
            // read loop) and the command return value.
            if (OnCredentialChallenge is { } handlers)
            {
                foreach (var handler in handlers.GetInvocationList().Cast<Func<CredentialChallenge, Task>>())
                {
                    await handler(challenge);
                }
            }

            // The login command returns what its OWN waiter observed: the challenge when it still
            // held the slot at dispatch; null (the production timeout shape) when a poll stole it.
            return loginWaiter.Task.IsCompleted ? await loginWaiter.Task : null;
        }
        finally
        {
            lock (_challengeWaiterLock)
            {
                if (ReferenceEquals(_challengeWaiter, loginWaiter))
                {
                    _challengeWaiter = null;
                }
            }
        }
    }

    public async Task<CredentialChallenge?> WaitForChallengeAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        WaitForChallengeCallCount++;
        if (ChallengeWaitFailure is not null)
        {
            throw ChallengeWaitFailure;
        }

        // Nothing scripted, or the scripted challenge already went out: report no-challenge fast so
        // the login flow's own pending-challenge check never stalls a test.
        if (_challengeOnLogin is null || _challengeDelivered)
        {
            return null;
        }

        var pollWaiter = new TaskCompletionSource<CredentialChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_challengeWaiterLock)
        {
            _challengeWaiter = pollWaiter; // unconditional replace, like the production transports
        }

        try
        {
            var completed = await Task.WhenAny(pollWaiter.Task, Task.Delay(timeout ?? TimeSpan.FromMilliseconds(250), cancellationToken));
            return completed == pollWaiter.Task ? await pollWaiter.Task : null;
        }
        finally
        {
            lock (_challengeWaiterLock)
            {
                if (ReferenceEquals(_challengeWaiter, pollWaiter))
                {
                    _challengeWaiter = null;
                }
            }
        }
    }

    public Task CancelLoginAsync(CancellationToken cancellationToken = default) => CancelCoreAsync(cancellationToken);

    public async Task<bool> CancelLoginWithOutcomeAsync(CancellationToken cancellationToken = default)
        => await CancelCoreAsync(cancellationToken);

    private async Task<bool> CancelCoreAsync(CancellationToken cancellationToken)
    {
        CancelLoginCallCount++;
        CancelLoginEntered.TrySetResult();
        if (HoldCancelLogin)
        {
            // TaskCompletionSource.Task takes no token
            await ReleaseCancelLogin.Task.WaitAsync(cancellationToken);
        }

        // The daemons announce the ended sign-in before they answer an acknowledged cancel-login
        // (epic-prefill-daemon SocketCommandInterface.HandleCancelLoginAsync); a refused cancel announces nothing.
        if (CancelAcknowledged && !LoginFinished)
        {
            await DaemonEventDispatch.InvokeAllAsync(OnStatusUpdate, new DaemonStatus
            {
                Status = "awaiting-login",
                Message = "Login canceled - ready for new attempt",
                ErrorCode = CancelErrorCode,
                Timestamp = DateTime.UtcNow
            }, null);
        }

        return CancelAcknowledged;
    }

    public Task<bool> LogoutAsync(CancellationToken cancellationToken = default)
    {
        LogoutCount++;
        return Task.FromResult(true);
    }

    public void ClearPendingChallenges() { }

    public void Dispose() => Disposed = true;

    public Task<CommandResponse> SendCommandAsync(string type, Dictionary<string, string>? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task ProvideCredentialAsync(CredentialChallenge challenge, string credential, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<bool> ProvideAutoLoginAsync(string sessionId, string username, string refreshToken, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<bool> ProvideEpicAutoLoginAsync(string sessionId, string refreshToken, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<bool> ProvideXboxAutoLoginAsync(string sessionId, string refreshToken, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<List<OwnedGame>> GetOwnedGamesAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<CdnInfoResult> GetCdnInfoAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    /// <summary>Answers the prefill command, and lets the selection a scheduled run sends first through.</summary>
    public Func<CancellationToken, Task<PrefillResult>>? PrefillHandler { get; set; }

    public Task SetSelectedAppsAsync(List<string> appIds, CancellationToken cancellationToken = default)
        => PrefillHandler is null ? throw new NotSupportedException() : Task.CompletedTask;
    public Task<PrefillResult> PrefillAsync(Guid runId, string daemonInstanceId, DaemonRunOptions options,
        List<CachedDepotInput>? cachedDepots = null, CancellationToken cancellationToken = default)
        => PrefillHandler is null ? throw new NotSupportedException() : PrefillHandler(cancellationToken);
    public Task<ClearCacheResult> ClearCacheAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<SelectedAppsStatus> GetSelectedAppsStatusAsync(List<string>? operatingSystems, List<CachedAppInput> cachedApps, List<CachedDepotInput> cachedDepots, IReadOnlyList<string>? languages, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task ShutdownAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}

internal abstract class TestDaemonClientBase : IDaemonClient
{
    public event Func<CredentialChallenge, Task>? OnCredentialChallenge { add { } remove { } }
    public virtual event Func<DaemonStatus, Task>? OnStatusUpdate { add { } remove { } }
    public event Func<SocketPrefillProgress, Task>? OnProgressUpdate { add { } remove { } }
    public event Func<string, Task>? OnError { add { } remove { } }
    public event Func<Task>? OnDisconnected { add { } remove { } }

    public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public virtual Task<DaemonStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Unexpected GetStatusAsync in this scenario.");

    public Task<CommandResponse> SendCommandAsync(
        string type, Dictionary<string, string>? parameters = null, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"Unexpected SendCommandAsync({type}) in this test.");

    public virtual Task<CredentialChallenge?> StartLoginAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Unexpected StartLoginAsync in an erase-on-stop scenario.");

    public virtual Task ProvideCredentialAsync(
        CredentialChallenge challenge,
        string credential,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<bool> ProvideAutoLoginAsync(
        string sessionId,
        string username,
        string refreshToken,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<bool> ProvideEpicAutoLoginAsync(
        string sessionId,
        string refreshToken,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<bool> ProvideXboxAutoLoginAsync(
        string sessionId,
        string refreshToken,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public virtual Task<CredentialChallenge?> WaitForChallengeAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public virtual Task CancelLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public abstract Task<bool> LogoutAsync(CancellationToken cancellationToken = default);

    public virtual async Task<LogoutOutcome> LogoutWithReasonAsync(
        CancellationToken cancellationToken = default)
    {
        var success = await LogoutAsync(cancellationToken);
        return new LogoutOutcome(success, RequiresLogin: false);
    }

    public Task<List<OwnedGame>> GetOwnedGamesAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<CdnInfoResult> GetCdnInfoAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task SetSelectedAppsAsync(List<string> appIds, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<ClearCacheResult> ClearCacheAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<SelectedAppsStatus> GetSelectedAppsStatusAsync(
        List<string>? operatingSystems,
        List<CachedAppInput> cachedApps,
        List<CachedDepotInput> cachedDepots,
        IReadOnlyList<string>? languages,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task ShutdownAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public virtual void ClearPendingChallenges() { }

    public virtual Task DrainEventsAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public virtual void Dispose() { }
}

internal abstract class LoginDaemonClientBase : TestDaemonClientBase
{
    // A status the daemon did not answer, as the real client returns it: a Log in reads it before it signs in.
    public override Task<DaemonStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<DaemonStatus?>(null);

    public abstract override Task<CredentialChallenge?> StartLoginAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    public override Task<bool> LogoutAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Unexpected LogoutAsync in this scenario.");
}

internal sealed class ScriptedLogoutDaemonClient : TestDaemonClientBase
{
    private readonly bool _succeeds;

    public ScriptedLogoutDaemonClient(bool succeeds)
    {
        _succeeds = succeeds;
    }

    public int LogoutCallCount { get; private set; }

    public override Task<bool> LogoutAsync(CancellationToken cancellationToken = default)
    {
        LogoutCallCount++;
        return Task.FromResult(_succeeds);
    }
}

internal sealed class ThrowingLogoutDaemonClient : TestDaemonClientBase
{
    public override Task<bool> LogoutAsync(CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Simulated daemon logout round-trip failure.");
}

internal sealed class PreLoginRejectionDaemonClient : TestDaemonClientBase
{
    public override Task<bool> LogoutAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    public override Task<LogoutOutcome> LogoutWithReasonAsync(
        CancellationToken cancellationToken = default)
        => Task.FromResult(new LogoutOutcome(false, RequiresLogin: true));
}
