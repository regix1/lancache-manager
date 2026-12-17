using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LancacheManager.Models;

namespace LancacheManager.Core.Services.SteamPrefill;

/// <summary>
/// Shared client for communicating with a prefill daemon over a stream transport.
/// Uses length-prefixed JSON protocol for reliable bidirectional communication.
/// Protocol: 4-byte little-endian length prefix + JSON message body
/// </summary>
/// <remarks>
/// Owns framing, the pending-command registry, the receive loop and every daemon command. A transport
/// supplies only the socket it speaks over and the policy for waiting until the daemon is reachable
/// (<see cref="SocketDaemonClient"/> waits for the socket file to appear; <see cref="TcpDaemonClient"/>
/// retries the connect). Keeping the protocol in one place is what makes the two transports provably
/// interchangeable behind <see cref="IDaemonClient"/>.
/// </remarks>
public abstract class DaemonClientBase : IDaemonClient
{
    // Non-generic ILogger so the owning daemon service's real logger flows through unchanged: the caller
    // holds an ILogger<TSomeDaemonService>, and a generic-typed field here would force a category cast
    // that silently yields null (dropping every drain timeout/fault warning this client emits).
    protected readonly ILogger? _logger;
    private readonly string? _sharedSecret;
    private Socket? _socket;
    private NetworkStream? _stream;
    private Task? _receiveTask;
    private CancellationTokenSource? _receiveCts;
    private bool _disposed;
    private static long _nextAuthenticatedConnection;
    private volatile bool _isAuthenticated;
    private long _lastAuthenticatedConnection;
    private long _statusGeneration;
    private DaemonStatus? _status;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly object _transportSync = new();
    private readonly DaemonClientConnectionLifecycle _connectionLifecycle = new();
    internal TimeProvider CacheStatusClock { get; set; } = TimeProvider.System;

    // Tracks fire-and-forget ProcessEventAsync tasks so teardown can drain in-flight event callbacks
    // before disposal (see DaemonEventDrainTracker / DrainEventsAsync).
    private readonly DaemonEventDrainTracker _eventDrain;

    // Pending command responses keyed by request ID
    private readonly ConcurrentDictionary<string, PendingDaemonCommand> _pendingCommands = new();

    // Queue for credential challenges received via socket
    private readonly ConcurrentQueue<CredentialChallenge> _challengeQueue = new();
    private TaskCompletionSource<CredentialChallenge>? _challengeWaiter;

    // True while the CURRENT _challengeWaiter belongs to an in-flight StartLoginAsync login command.
    // The slot is shared between the login command and the challenge poll; without ownership a poll
    // could take over the slot and receive the login's challenge while the login orphans to its
    // timeout. Guarded by _challengeLock; set and cleared only by StartLoginAsync.
    private bool _challengeWaiterOwnedByLogin;
    private readonly object _challengeLock = new();

    /// <summary>
    /// Event raised when a credential challenge is received.
    /// </summary>
    public event Func<CredentialChallenge, Task>? OnCredentialChallenge;

    /// <summary>
    /// Event raised when daemon status changes.
    /// </summary>
    public event Func<DaemonStatus, Task>? OnStatusUpdate;

    /// <summary>
    /// Event raised when a progress update is received.
    /// </summary>
    public event Func<SocketPrefillProgress, Task>? OnProgressUpdate;

    /// <summary>
    /// Event raised when an error occurs.
    /// </summary>
    public event Func<string, Task>? OnError;

    /// <summary>
    /// Event raised when connection is lost.
    /// </summary>
    public event Func<Task>? OnDisconnected;

    /// <summary>
    /// Event raised after a connection is established and authenticated.
    /// </summary>
    internal event Func<Task>? OnConnected;

    /// <summary>
    /// Whether currently connected to the daemon.
    /// </summary>
    public bool IsConnected => _connectionLifecycle.IsConnected;

    /// <summary>
    /// Whether the client has been authenticated with the daemon.
    /// </summary>
    public bool IsAuthenticated => IsConnected && _isAuthenticated;

    /// <summary>
    /// Monotonic identity of the last connection on this client that completed authentication, or 0 if none has.
    /// </summary>
    internal long LastAuthenticatedConnection => Volatile.Read(ref _lastAuthenticatedConnection);

    /// <summary>
    /// HKDF info string for credential encryption. Must match the daemon's implementation.
    /// </summary>
    public string HkdfInfo { get; set; } = "SteamPrefill-Credential-Encryption";

    /// <summary>
    /// Stage key for a command the daemon refused because its account is signed out. Only the Steam
    /// text names its service, so each platform's daemon service sets its own.
    /// </summary>
    public required string SignInLostStageKey { get; init; }

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    protected DaemonClientBase(string? sharedSecret, ILogger? logger)
    {
        _logger = logger;
        _eventDrain = new DaemonEventDrainTracker(_logger);

        // Read shared secret for socket authentication
        _sharedSecret = sharedSecret;
        if (!string.IsNullOrEmpty(_sharedSecret))
        {
            _logger?.LogInformation("Socket authentication enabled for daemon client");
        }
    }

    /// <summary>
    /// Wording this transport contributes to connection diagnostics.
    /// </summary>
    protected abstract DaemonTransportLabels TransportLabels { get; }

    /// <summary>
    /// Creates the unconnected socket for this transport's address family.
    /// </summary>
    protected abstract Socket CreateSocket();

    /// <summary>
    /// Connects <paramref name="socket"/> to this transport's endpoint.
    /// </summary>
    protected abstract Task ConnectSocketAsync(Socket socket, CancellationToken cancellationToken);

    /// <summary>
    /// Waits until the daemon endpoint is reachable and establishes a live connection through
    /// <see cref="EstablishConnectionAsync"/>. Called under the connect lock with the previous
    /// connection already torn down by the implementation's opening <see cref="DisconnectCoreAsync"/>.
    /// </summary>
    protected abstract Task ConnectCoreAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Called on a failed connection attempt before the half-built transport is torn down, so a
    /// transport can log its own endpoint detail. Not called when the attempt is canceled.
    /// </summary>
    protected virtual void OnConnectAttemptFailed(Exception exception)
    {
    }

    /// <summary>
    /// Connects to the daemon.
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await EnsureConnectedAsync(cancellationToken);
    }

    /// <summary>
    /// Ensure connected to the daemon.
    /// </summary>
    private async Task EnsureConnectedAsync(CancellationToken cancellationToken = default)
    {
        if (IsConnected)
            return;

        await _connectLock.WaitAsync(cancellationToken);
        try
        {
            // Double-check after acquiring lock
            if (IsConnected)
                return;

            await ConnectCoreAsync(cancellationToken);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    /// <summary>
    /// Performs one connection attempt: connects the transport socket, publishes it with a fresh
    /// connection generation, starts the receive loop and authenticates. Any failure tears the
    /// half-built attempt back down before the exception propagates, so a caller may retry.
    /// </summary>
    protected async Task EstablishConnectionAsync(CancellationToken cancellationToken)
    {
        var generation = _connectionLifecycle.CreateGeneration();
        var socket = CreateSocket();
        NetworkStream? stream = null;
        CancellationTokenSource? receiveCts = null;
        var published = false;

        try
        {
            await ConnectSocketAsync(socket, cancellationToken);
            stream = new NetworkStream(socket, ownsSocket: false);
            receiveCts = new CancellationTokenSource();

            lock (_transportSync)
            {
                _socket = socket;
                _stream = stream;
                _receiveCts = receiveCts;
                _isAuthenticated = false;
                _connectionLifecycle.MarkConnected(generation);
                _receiveTask = Task.Run(
                    () => ReceiveLoopAsync(stream, generation, receiveCts.Token),
                    CancellationToken.None);
                published = true;
            }

            _logger?.LogInformation("Connected to daemon {Endpoint}", TransportLabels.Endpoint);

            if (!string.IsNullOrEmpty(_sharedSecret))
            {
                await AuthenticateAsync(cancellationToken);
            }
            else
            {
                _isAuthenticated = true; // No auth required
            }

            Volatile.Write(ref _lastAuthenticatedConnection, Interlocked.Increment(ref _nextAuthenticatedConnection));
        }
        catch (OperationCanceledException)
        {
            await AbandonAttemptAsync(published, receiveCts, stream, socket);
            throw;
        }
        catch (Exception ex)
        {
            OnConnectAttemptFailed(ex);
            await AbandonAttemptAsync(published, receiveCts, stream, socket);
            throw;
        }

        _eventDrain.TryTrack(() => DaemonEventDispatch.InvokeAllAsync(OnConnected, _logger));
    }

    private async Task AbandonAttemptAsync(
        bool published,
        CancellationTokenSource? receiveCts,
        NetworkStream? stream,
        Socket socket)
    {
        if (published)
        {
            await DisconnectCoreAsync();
        }
        else
        {
            receiveCts?.Dispose();
            stream?.Dispose();
            socket.Dispose();
        }
    }

    /// <summary>
    /// Authenticates with the daemon using the shared secret.
    /// </summary>
    private async Task AuthenticateAsync(CancellationToken cancellationToken)
    {
        _logger?.LogDebug("Authenticating with daemon...");

        var response = await SendCoreAsync("auth", new Dictionary<string, string>
        {
            ["secret"] = _sharedSecret!
        }, TimeSpan.FromSeconds(10), cancellationToken);

        if (!response.Success)
        {
            _isAuthenticated = false;
            throw new UnauthorizedAccessException($"Socket authentication failed: {response.Error}");
        }

        _isAuthenticated = true;
        _logger?.LogInformation("Socket authentication successful");
    }

    protected async Task DisconnectCoreAsync()
    {
        var generation = _connectionLifecycle.MarkDisconnected();
        Socket? socket;
        NetworkStream? stream;
        Task? receiveTask;
        CancellationTokenSource? receiveCts;
        lock (_transportSync)
        {
            _isAuthenticated = false;
            socket = _socket;
            stream = _stream;
            receiveTask = _receiveTask;
            receiveCts = _receiveCts;
            _socket = null;
            _stream = null;
            _receiveTask = null;
            _receiveCts = null;
        }

        receiveCts?.Cancel();
        stream?.Dispose();
        socket?.Dispose();

        if (receiveTask != null)
        {
            try
            {
                await receiveTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        receiveCts?.Dispose();
        if (generation != 0)
        {
            DaemonPendingCommandRegistry.FailGeneration(
                _pendingCommands,
                generation,
                new IOException(DisconnectedWhileWaitingMessage));
        }
    }

    private string DisconnectedWhileWaitingMessage
        => $"Daemon {TransportLabels.Connection} disconnected while waiting for response";

    private async Task ReceiveLoopAsync(
        NetworkStream stream,
        long generation,
        CancellationToken cancellationToken)
    {
        var lengthBuffer = new byte[4];

        try
        {
            while (!cancellationToken.IsCancellationRequested
                   && _connectionLifecycle.CurrentGeneration == generation)
            {
                var bytesRead = await ReadExactlyAsync(stream, lengthBuffer, cancellationToken);
                if (bytesRead == 0)
                {
                    _logger?.LogWarning(
                        "Daemon {Connection} disconnected (remote closed connection)",
                        TransportLabels.Connection);
                    break;
                }

                var length = BitConverter.ToInt32(lengthBuffer, 0);
                if (length <= 0 || length > 10 * 1024 * 1024) // Max 10MB
                {
                    _logger?.LogWarning("Invalid message length from daemon: {Length}", length);
                    break;
                }

                var messageBuffer = new byte[length];
                bytesRead = await ReadExactlyAsync(stream, messageBuffer, cancellationToken);
                if (bytesRead == 0)
                {
                    _logger?.LogWarning(
                        "Daemon {Connection} disconnected while reading message body",
                        TransportLabels.Connection);
                    break;
                }

                var json = Encoding.UTF8.GetString(messageBuffer);
                // Do NOT log the raw JSON body: daemon messages can carry credential challenges
                // (device userCode + verification URL) and tokens. Log only the size.
                _logger?.LogDebug("Received {Bytes}-byte message from daemon", json.Length);

                if (_connectionLifecycle.CurrentGeneration == generation)
                {
                    ProcessMessage(json);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected on shutdown
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Transport disposal can surface as ObjectDisposedException instead of cancellation.
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error receiving from daemon {Connection}", TransportLabels.Connection);
        }
        finally
        {
            if (_connectionLifecycle.TryMarkDisconnected(generation))
            {
                Socket? socket = null;
                CancellationTokenSource? receiveCts = null;
                lock (_transportSync)
                {
                    _isAuthenticated = false;
                    if (ReferenceEquals(_stream, stream))
                    {
                        socket = _socket;
                        receiveCts = _receiveCts;
                        _socket = null;
                        _stream = null;
                        _receiveTask = null;
                        _receiveCts = null;
                    }
                }

                stream.Dispose();
                socket?.Dispose();
                receiveCts?.Dispose();

                var pendingCount = DaemonPendingCommandRegistry.FailGeneration(
                    _pendingCommands,
                    generation,
                    new IOException(DisconnectedWhileWaitingMessage));
                if (pendingCount > 0)
                {
                    _logger?.LogWarning(
                        "Failing {Count} pending commands due to {Connection} disconnection",
                        pendingCount,
                        TransportLabels.Connection);
                }

                _eventDrain.TryTrack(() => DaemonEventDispatch.InvokeAllAsync(OnDisconnected, _logger));
            }
        }
    }

    internal void ProcessMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // Check if it's an event (has "type" at root level for socket events)
            if (root.TryGetProperty("type", out var typeElement))
            {
                var messageType = JsonSerializer.Deserialize<DaemonMessageType>(typeElement.GetRawText(), _jsonOptions);

                // Socket events from daemon: credential-challenge, progress, auth-state, status-update
                if (messageType != DaemonMessageType.Unknown)
                {
                    // Atomic admission: TryTrack starts + tracks the callback under the drain lock, or
                    // rejects it (callback never runs) once teardown has begun draining - so no event can
                    // slip past DrainAsync's snapshot and run after this client is disposed.
                    _eventDrain.TryTrack(() => ProcessEventAsync(messageType, root));
                    return;
                }
            }

            // Check if it's a command response (has "id" property)
            if (root.TryGetProperty("id", out _))
            {
                var response = JsonSerializer.Deserialize<CommandResponse>(json, _jsonOptions);
                if (response != null && _pendingCommands.TryRemove(response.Id, out var pending))
                {
                    pending.Completion.TrySetResult(response);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to process message from daemon");
        }
    }

    private async Task ProcessEventAsync(DaemonMessageType messageType, JsonElement root)
    {
        try
        {
            switch (messageType)
            {
                case DaemonMessageType.CredentialChallenge:
                    if (root.TryGetProperty("data", out var challengeData))
                    {
                        var challenge = JsonSerializer.Deserialize<CredentialChallenge>(challengeData.GetRawText(), _jsonOptions);
                        if (challenge != null)
                        {
                            _logger?.LogInformation("Received credential challenge: {Type}", challenge.CredentialType);
                            await DispatchChallengeAsync(challenge);
                        }
                    }
                    break;

                case DaemonMessageType.Progress:
                    if (root.TryGetProperty("data", out var progressData))
                    {
                        var progress = JsonSerializer.Deserialize<SocketPrefillProgress>(progressData.GetRawText(), _jsonOptions);
                        if (progress != null)
                        {
                            await DaemonEventDispatch.InvokeAllAsync(OnProgressUpdate, progress, _logger);
                        }
                    }
                    break;

                case DaemonMessageType.AuthState:
                    if (root.TryGetProperty("data", out var authData))
                    {
                        var state = authData.TryGetProperty("state", out var stateElem) ? stateElem.GetString() : null;
                        var message = authData.TryGetProperty("message", out var msgElem) ? msgElem.GetString() : null;
                        var errorCode = authData.TryGetProperty("errorCode", out var codeElem) ? codeElem.GetString() : null;
                        // Mirror onto both properties so ApplyStatusAsync can resolve either ingest path.
                        var accountName = DaemonStatus.ParseAccountDisplayName(authData);
                        _logger?.LogInformation("Auth state changed: {State} - {Message}", state, message);
                        // Convert auth state to DaemonStatus for the status event
                        await DaemonEventDispatch.InvokeAllAsync(OnStatusUpdate, new DaemonStatus
                        {
                            Status = state ?? "unknown",
                            Message = message,
                            ErrorCode = errorCode,
                            DisplayName = accountName,
                            AccountDisplayName = accountName,
                            Timestamp = DateTime.UtcNow
                        }, _logger);
                    }
                    break;

                case DaemonMessageType.StatusUpdate:
                    var status = JsonSerializer.Deserialize<DaemonStatus>(root.GetRawText(), _jsonOptions);
                    if (status != null)
                    {
                        await DaemonEventDispatch.InvokeAllAsync(OnStatusUpdate, NormalizeDaemonWords(status), _logger);
                    }
                    break;

                default:
                    _logger?.LogDebug("Received unhandled daemon message type: {MessageType}", messageType);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to process event of type {MessageType}", messageType);
            await DaemonEventDispatch.InvokeAllAsync(OnError, ex.Message, _logger);
        }
    }

    /// <summary>
    /// Drains in-flight fire-and-forget event callbacks (bounded) and rejects new ones, so a teardown can
    /// guarantee no event writes/broadcasts after it returns. See <see cref="DaemonEventDrainTracker"/>.
    /// </summary>
    public Task DrainEventsAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => _eventDrain.DrainAsync(timeout, cancellationToken);

    private async Task DispatchChallengeAsync(CredentialChallenge challenge)
    {
        lock (_challengeLock)
        {
            // If there's a waiter, give it the challenge directly
            if (_challengeWaiter != null)
            {
                _challengeWaiter.TrySetResult(challenge);
                _challengeWaiter = null;
            }
            else
            {
                // Queue it for later retrieval
                _challengeQueue.Enqueue(challenge);
            }
        }

        // Always fire the event
        await DaemonEventDispatch.InvokeAllAsync(OnCredentialChallenge, challenge, _logger);
    }

    private static async Task<int> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken);
            if (read == 0)
                return 0; // Connection closed
            totalRead += read;
        }
        return totalRead;
    }

    /// <summary>
    /// Send a command and wait for response.
    /// </summary>
    public async Task<CommandResponse> SendCommandAsync(
        string type,
        Dictionary<string, string>? parameters = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureConnectedAsync(cancellationToken);
        return await SendCoreAsync(type, parameters, timeout, cancellationToken);
    }

    /// <summary>
    /// Internal method to send command without connection check.
    /// Used during authentication when we're already connected but not yet authenticated.
    /// </summary>
    private async Task<CommandResponse> SendCoreAsync(
        string type,
        Dictionary<string, string>? parameters,
        TimeSpan? timeout,
        CancellationToken cancellationToken,
        Action? onCommandDispatched = null,
        string? commandId = null,
        long? expectedGeneration = null,
        DateTimeOffset? expiresAtUtc = null,
        DateTimeOffset? sendExpiresAtUtc = null)
    {
        // A send-only deadline bounds the lock wait and the write; the reply then waits on `timeout` as before.
        var deadlineUtc = expiresAtUtc ?? sendExpiresAtUtc;
        var remaining = deadlineUtc.HasValue
            ? deadlineUtc.Value - CacheStatusClock.GetUtcNow()
            : Timeout.InfiniteTimeSpan;
        if (deadlineUtc.HasValue && remaining <= TimeSpan.Zero)
            throw new OperationCanceledException("The cache-status deadline has been reached.");
        // A daemon that keeps its socket open but stops reading would hold the send lock, and every command behind it,
        // for good, so a command with no deadline of its own gives up its send 10 s after it began, as a Start does.
        using var deadline = new CancellationTokenSource(
            deadlineUtc.HasValue ? remaining : TimeSpan.FromSeconds(10), CacheStatusClock);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var operationToken = operation.Token;
        var command = new CommandRequest
        {
            Id = commandId ?? Guid.NewGuid().ToString(),
            Type = type,
            Parameters = parameters,
            CreatedAt = DateTime.UtcNow
        };

        var generation = _connectionLifecycle.CurrentGeneration;
        if (generation == 0 || (expectedGeneration.HasValue && generation != expectedGeneration.Value))
        {
            throw new IOException("Not connected to daemon");
        }

        var pending = new PendingDaemonCommand(generation);
        _pendingCommands[command.Id] = pending;

        try
        {
            // Serialize and send with length prefix
            var json = JsonSerializer.Serialize(command, _jsonOptions);
            var bytes = Encoding.UTF8.GetBytes(json);

            try
            {
                await _sendLock.WaitAsync(operationToken);
                try
                {
                    NetworkStream stream;
                    lock (_transportSync)
                    {
                        if (_connectionLifecycle.CurrentGeneration != generation || _stream == null)
                        {
                            throw new IOException("Daemon connection changed before the command was sent");
                        }

                        stream = _stream;
                    }

                    // Length prefix (4 bytes, little-endian) and body go out as one write, so a cancel
                    // cannot land between them.
                    var frame = new byte[sizeof(int) + bytes.Length];
                    BitConverter.TryWriteBytes(frame, bytes.Length);
                    bytes.CopyTo(frame, sizeof(int));
                    operationToken.ThrowIfCancellationRequested();
                    try
                    {
                        await stream.WriteAsync(frame, operationToken);
                    }
                    catch
                    {
                        // Part of the frame may be on the wire; the daemon would read the next command as the
                        // rest of it.
                        await EndConnectionAfterFailedSendAsync(stream);
                        throw;
                    }

                    await stream.FlushAsync(operationToken);
                    onCommandDispatched?.Invoke();

                    _logger?.LogDebug("Sent command: {Type} ({Id})", type, command.Id);
                }
                finally
                {
                    _sendLock.Release();
                }
            }
            // Nobody canceled a send that ran out its 10 s: the daemon stopped taking commands, which callers handle
            // as the lost connection it is, not as a person's cancel.
            catch (OperationCanceledException ex) when (!deadlineUtc.HasValue && deadline.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested)
            {
                throw new IOException("The daemon took no command for 10 s.", ex);
            }

            if (!expiresAtUtc.HasValue)
            {
                using CancellationTokenSource response = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                response.CancelAfter(timeout ?? TimeSpan.FromMinutes(5));
                using CancellationTokenRegistration responseReg = response.Token.Register(
                    () => pending.Completion.TrySetCanceled(response.Token));

                try
                {
                    return await pending.Completion.Task;
                }
                // Nobody canceled a reply that ran out its limit: the daemon gave no answer in time. It stays a cancel
                // for the callers' cancel handling, and carries the TimeoutException that marks a timeout, as an
                // HttpClient timeout does.
                catch (OperationCanceledException ex) when (response.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(
                        $"The daemon did not answer {type} in time.",
                        new TimeoutException($"The daemon did not answer {type} in time."),
                        ex.CancellationToken);
                }
            }

            using CancellationTokenRegistration reg = operationToken.Register(
                () => pending.Completion.TrySetCanceled(operationToken));

            return await pending.Completion.Task;
        }
        finally
        {
            _pendingCommands.TryRemove(command.Id, out _);
        }
    }

    /// <summary>
    /// Ends the connection through the receive loop, so the drop is handled like any lost connection:
    /// pending commands fail and <see cref="OnDisconnected"/> is raised. The caller holds the send lock,
    /// so no other command can be written onto the damaged stream before the connection is gone.
    /// </summary>
    private async Task EndConnectionAfterFailedSendAsync(NetworkStream stream)
    {
        Task? receiveTask;
        lock (_transportSync)
        {
            if (!ReferenceEquals(_stream, stream))
                return;

            receiveTask = _receiveTask;
            _receiveCts?.Cancel();
        }

        if (receiveTask != null)
            await receiveTask;
    }

    /// <summary>
    /// Get the current daemon status.
    /// </summary>
    /// <returns>
    /// Null both when the daemon answered with no status and when the call to it failed. The two
    /// are the same answer to a caller: we do not know what the daemon is doing.
    /// </returns>
    public async Task<DaemonStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetStatusAsync(expiresAtUtc: null, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            _logger?.LogWarning(ex, "Failed to get daemon status");
            return null;
        }
    }

    private async Task<DaemonStatus?> GetStatusAsync(
        DateTimeOffset? expiresAtUtc,
        CancellationToken cancellationToken)
    {
        try
        {
            var remaining = expiresAtUtc.HasValue
                ? expiresAtUtc.Value - CacheStatusClock.GetUtcNow()
                : Timeout.InfiniteTimeSpan;
            if (expiresAtUtc.HasValue && remaining <= TimeSpan.Zero)
                throw new OperationCanceledException("The cache-status deadline has been reached.");
            if (expiresAtUtc.HasValue)
            {
                using CancellationTokenSource deadline = new(remaining, CacheStatusClock);
                using CancellationTokenSource operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
                await EnsureConnectedAsync(operation.Token);
            }
            else
            {
                await EnsureConnectedAsync(cancellationToken);
            }
            var generation = _connectionLifecycle.CurrentGeneration;
            var response = await SendCoreAsync(
                "status",
                null,
                expiresAtUtc.HasValue ? null : TimeSpan.FromSeconds(10),
                cancellationToken: cancellationToken,
                expectedGeneration: generation,
                expiresAtUtc: expiresAtUtc);
            if (response.Success && response.Data is JsonElement element)
            {
                // Mirror onto both properties so ApplyStatusAsync can resolve either ingest path.
                var accountName = DaemonStatus.ParseAccountDisplayName(element);
                DaemonStatus status;
                try
                {
                    status = NormalizeDaemonWords(
                        JsonSerializer.Deserialize<DaemonStatus>(element.GetRawText(), _jsonOptions)
                            ?? new DaemonStatus());
                }
                catch (JsonException ex)
                {
                    // A status the manager cannot read carries no capabilities: Start is refused with the generic retry failure until a later read succeeds.
                    _logger?.LogWarning(ex, "Daemon capabilities are malformed; Start is refused until a status reads cleanly");
                    // The drop code still starts the sign-in retry, so it survives a reply that did not deserialize.
                    status = new DaemonStatus
                    {
                        ErrorCode = element.TryGetProperty("errorCode", out var errorCode)
                            && errorCode.ValueKind == JsonValueKind.String
                                ? errorCode.GetString()
                                : null
                    };
                }
                status.Status = element.TryGetProperty("isLoggedIn", out var loggedIn) && loggedIn.GetBoolean()
                    ? "logged-in" : "not-logged-in";
                // Read by kind: a status that names the field as null (the manager's own serialized status does)
                // means not initialized, and GetBoolean would throw and lose the whole status with its capabilities.
                status.IsInitialized = element.TryGetProperty("isInitialized", out var init)
                    && init.ValueKind == JsonValueKind.True;
                status.AuthExpiryUtc = DaemonStatus.ParseAuthExpiry(element);
                status.AccountDisplayName = accountName;
                status.DisplayName = accountName;
                status.Timestamp = DateTime.UtcNow;
                status.ReadStamp = System.Diagnostics.Stopwatch.GetTimestamp();
                if (_connectionLifecycle.CurrentGeneration != generation)
                {
                    // A completed response remains valid for legacy status display, but cannot authorize a new run.
                    status.Features = [];
                }
                _status = status;
                _statusGeneration = generation;
                return status;
            }
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (expiresAtUtc.HasValue
            && CacheStatusClock.GetUtcNow() >= expiresAtUtc.Value)
        {
            throw;
        }
        // A lost or refused connection goes to the caller: a cache-status read names it disconnected.
        catch (Exception ex) when (ex is not (IOException or SocketException))
        {
            _logger?.LogWarning(ex, "Failed to get daemon status");
            return null;
        }
    }

    /// <summary>
    /// Start login process.
    /// </summary>
    public Task<CredentialChallenge?> StartLoginAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => StartLoginCoreAsync(timeout, onCommandDispatched: null, cancellationToken);

    /// <inheritdoc />
    public Task<CredentialChallenge?> StartLoginWithDispatchAsync(
        TimeSpan? timeout,
        Action onCommandDispatched,
        CancellationToken cancellationToken = default)
    {
        return StartLoginCoreAsync(timeout, onCommandDispatched, cancellationToken);
    }

    private async Task<CredentialChallenge?> StartLoginCoreAsync(
        TimeSpan? timeout,
        Action? onCommandDispatched,
        CancellationToken cancellationToken)
    {
        // Clear any pending challenges
        ClearPendingChallenges();

        // Set up waiter before sending command
        var challengeTcs = new TaskCompletionSource<CredentialChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_challengeLock)
        {
            _challengeWaiter = challengeTcs;
            _challengeWaiterOwnedByLogin = true;
        }

        TaskCompletionSource? dispatchCompletion = null;
        try
        {
            // Send login command (don't await the response - it comes after auth is complete)
            dispatchCompletion = onCommandDispatched is null
                ? null
                : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(async () =>
            {
                try
                {
                    await EnsureConnectedAsync(cancellationToken);
                    var reply = await SendCoreAsync(
                        "login",
                        parameters: null,
                        timeout: TimeSpan.FromMinutes(10),
                        cancellationToken,
                        dispatchCompletion is null
                            ? null
                            : () => dispatchCompletion.TrySetResult());
                    // A daemon that refuses the login for a known reason sends no challenge, so the reason ends the wait now.
                    if (CodedRefusal(reply) is { } refusal)
                        challengeTcs.TrySetException(refusal);
                }
                catch (Exception ex)
                {
                    dispatchCompletion?.TrySetException(ex);
                    // The challenge wait would otherwise run to its timeout and read as no answer, so a failed connect
                    // or send ends it now; a canceled caller keeps ending in no challenge.
                    if (!cancellationToken.IsCancellationRequested)
                        challengeTcs.TrySetException(ex);
                    _logger?.LogDebug(ex, "Login command completed or failed");
                }
            }, CancellationToken.None);

            if (dispatchCompletion is not null)
            {
                await dispatchCompletion.Task;
                onCommandDispatched!();
            }

            // Wait for credential challenge with timeout
            using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
            using CancellationTokenRegistration reg = linkedCts.Token.Register(() => challengeTcs.TrySetCanceled());

            return await challengeTcs.Task;
        }
        catch (OperationCanceledException) when (
            dispatchCompletion is null
            || dispatchCompletion.Task.IsCompletedSuccessfully)
        {
            return null;
        }
        finally
        {
            lock (_challengeLock)
            {
                // Release ownership; clear the slot only if it still holds this login's waiter (the
                // challenge dispatch or ClearPendingChallenges may already have consumed it).
                if (ReferenceEquals(_challengeWaiter, challengeTcs))
                {
                    _challengeWaiter = null;
                }
                _challengeWaiterOwnedByLogin = false;
            }
        }
    }

    /// <summary>
    /// Provide encrypted credential in response to a challenge.
    /// </summary>
    public async Task ProvideCredentialAsync(
        CredentialChallenge challenge,
        string credential,
        CancellationToken cancellationToken = default)
    {
        var encrypted = SecureCredentialExchange.Encrypt(
            challenge.ChallengeId,
            challenge.ServerPublicKey,
            credential,
            HkdfInfo);

        // An ask that arrived while nothing waited sits in the queue, and the next wait would hand it back as a new ask.
        lock (_challengeLock)
        {
            var kept = _challengeQueue.Where(queued => queued.ChallengeId != challenge.ChallengeId).ToList();
            _challengeQueue.Clear();
            foreach (var queued in kept)
                _challengeQueue.Enqueue(queued);
        }

        var response = await SendCommandAsync("provide-credential", new Dictionary<string, string>
        {
            ["challengeId"] = encrypted.ChallengeId,
            ["clientPublicKey"] = encrypted.ClientPublicKey,
            ["encryptedCredential"] = encrypted.EncryptedCredential,
            ["nonce"] = encrypted.Nonce,
            ["tag"] = encrypted.Tag
        }, timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);

        // A fixed daemon replies Success=false when it had
        // no matching pending challenge for this credential (a cross-session misroute). Surface
        // that as a real error instead of returning as if the credential were accepted - the persistent
        // login REST layer maps it to a typed conflict the frontend can act on. An un-updated daemon
        // still masks the drop as Success=true; this check simply never trips against such an image.
        if (!response.Success)
        {
            throw new DaemonCredentialRejectedException(
                response.Error
                ?? response.Message
                ?? "The daemon rejected the credential: no matching login challenge was pending.");
        }
    }

    private async Task<CredentialChallenge?> RequestLoginChallengeAsync(
        string sessionId,
        string command,
        Action? onCommandDispatched,
        CancellationToken cancellationToken)
    {
        ClearPendingChallenges();

        var challengeTcs = new TaskCompletionSource<CredentialChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_challengeLock)
        {
            _challengeWaiter = challengeTcs;
            _challengeWaiterOwnedByLogin = true;
        }

        try
        {
            await EnsureConnectedAsync(cancellationToken);
            var response = await SendCoreAsync(
                command,
                new Dictionary<string, string> { ["sessionId"] = sessionId },
                timeout: TimeSpan.FromSeconds(30),
                cancellationToken: cancellationToken,
                onCommandDispatched: onCommandDispatched);

            if (CodedRefusal(response) is { } refusal)
                throw refusal;
            if (!response.Success)
            {
                throw new DaemonCredentialRejectedException(
                    response.Error ?? response.Message ?? "The daemon rejected the saved login.");
            }

            var fromResponse = CredentialChallenge.TryParseFromResponse(response, _jsonOptions);
            if (fromResponse != null)
            {
                return fromResponse;
            }

            // Some daemon builds deliver the challenge as an async event. The login attempt owns
            // this wait's lifetime through the supplied cancellation token; a second, shorter timer
            // can cancel a valid challenge before a busy daemon has published it.
            return await challengeTcs.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            lock (_challengeLock)
            {
                if (ReferenceEquals(_challengeWaiter, challengeTcs))
                {
                    _challengeWaiter = null;
                }
                _challengeWaiterOwnedByLogin = false;
            }
        }
    }

    /// <summary>
    /// Perform a non-interactive auto-login by encrypting a <c>{username, refreshToken}</c>
    /// payload with the daemon's public key and sending the <c>provide-auto-login</c> command.
    /// Reuses the same <see cref="SecureCredentialExchange.Encrypt"/> helper as <see cref="ProvideCredentialAsync"/>.
    /// </summary>
    public Task<bool> ProvideAutoLoginAsync(
        string sessionId,
        string username,
        string refreshToken,
        CancellationToken cancellationToken = default)
        => ProvideAutoLoginPayloadAsync(
            sessionId,
            new AutoLoginPayload
            {
                Username = username,
                RefreshToken = refreshToken
            },
            onCommandDispatched: null,
            cancellationToken);

    public Task<bool> ProvideAutoLoginWithDispatchAsync(
        string sessionId,
        string username,
        string refreshToken,
        Action onCommandDispatched,
        CancellationToken cancellationToken = default)
        => ProvideAutoLoginPayloadAsync(
            sessionId,
            new AutoLoginPayload
            {
                Username = username,
                RefreshToken = refreshToken
            },
            onCommandDispatched,
            cancellationToken);

    /// <summary>
    /// Perform a non-interactive Epic auto-login by encrypting a <c>{refreshToken}</c> payload
    /// with the daemon's public key and sending the <c>provide-auto-login</c> command.
    /// Reuses the same <see cref="SecureCredentialExchange.Encrypt"/> helper as <see cref="ProvideAutoLoginAsync"/>.
    /// </summary>
    public Task<bool> ProvideEpicAutoLoginAsync(
        string sessionId,
        string refreshToken,
        CancellationToken cancellationToken = default)
        => ProvideEpicAutoLoginWithDispatchAsync(sessionId, refreshToken, static () => { }, cancellationToken);

    public Task<bool> ProvideEpicAutoLoginWithDispatchAsync(
        string sessionId,
        string refreshToken,
        Action onCommandDispatched,
        CancellationToken cancellationToken = default)
        => ProvideAutoLoginPayloadAsync(
            sessionId,
            new RefreshTokenLogin { RefreshToken = refreshToken },
            onCommandDispatched,
            cancellationToken);

    /// <summary>
    /// Perform a non-interactive Xbox auto-login by encrypting a <c>{refreshToken}</c>
    /// payload with the daemon's public key and sending the <c>provide-auto-login</c> command.
    /// Reuses the same <see cref="SecureCredentialExchange.Encrypt"/> helper as <see cref="ProvideAutoLoginAsync"/>.
    /// </summary>
    public Task<bool> ProvideXboxAutoLoginAsync(
        string sessionId,
        string refreshToken,
        CancellationToken cancellationToken = default)
        => ProvideAutoLoginPayloadAsync(
            sessionId,
            new XboxAutoLoginPayload
            {
                RefreshToken = refreshToken
            },
            onCommandDispatched: null,
            cancellationToken,
            challengeCommand: "provide-auto-login");

    public Task<bool> ProvideXboxAutoLoginWithDispatchAsync(
        string sessionId,
        string refreshToken,
        Action onCommandDispatched,
        CancellationToken cancellationToken = default)
        => ProvideAutoLoginPayloadAsync(
            sessionId,
            new XboxAutoLoginPayload
            {
                RefreshToken = refreshToken
            },
            onCommandDispatched,
            cancellationToken,
            challengeCommand: "provide-auto-login");

    /// <summary>
    /// Obtains an auto-login challenge for <paramref name="sessionId"/> and sends
    /// <paramref name="payload"/> back encrypted under the daemon's public key. The payload shape is
    /// the only per-platform part of the exchange.
    /// </summary>
    private async Task<bool> ProvideAutoLoginPayloadAsync<TPayload>(
        string sessionId,
        TPayload payload,
        Action? onCommandDispatched,
        CancellationToken cancellationToken,
        string challengeCommand = "get-auto-login-challenge")
        where TPayload : class
    {
        CredentialChallenge? challenge;
        try
        {
            challenge = await RequestLoginChallengeAsync(sessionId, challengeCommand, null, cancellationToken);
        }
        catch (DaemonCommandException ex) when (ex.ErrorCode == "already-logged-in")
        {
            // The daemon is already signed in, so there is nothing to send; the caller reads its signed-in status.
            return true;
        }
        if (challenge == null)
        {
            _logger?.LogWarning("Failed to obtain auto-login challenge for session {SessionId}", sessionId);
            return false;
        }

        var serializedPayload = JsonSerializer.Serialize(payload, _jsonOptions);

        var encrypted = SecureCredentialExchange.Encrypt(
            challenge.ChallengeId,
            challenge.ServerPublicKey,
            serializedPayload,
            HkdfInfo);

        await EnsureConnectedAsync(cancellationToken);
        var response = await SendCoreAsync(
            "provide-auto-login",
            new Dictionary<string, string>
            {
                ["sessionId"] = sessionId,
                ["challengeId"] = encrypted.ChallengeId,
                ["clientPublicKey"] = encrypted.ClientPublicKey,
                ["encryptedCredential"] = encrypted.EncryptedCredential,
                ["nonce"] = encrypted.Nonce,
                ["tag"] = encrypted.Tag
            },
            timeout: TimeSpan.FromSeconds(30),
            cancellationToken,
            onCommandDispatched);

        if (CodedRefusal(response) is { } refusal)
            throw refusal;
        return response.Success;
    }

    /// <summary>
    /// A refusal whose code the manager knows, as the exception that names its reason by key; null for an accepted
    /// answer or one without a known code, which keeps its own handling.
    /// </summary>
    private DaemonCommandException? CodedRefusal(CommandResponse response)
        => !response.Success
            && new DaemonCommandException(response.ErrorCode, response.RequiresLogin == true, SignInLostStageKey)
                is { ErrorCode: not null } refusal
            ? refusal
            : null;

    /// <summary>
    /// Wait for next credential challenge.
    /// </summary>
    public async Task<CredentialChallenge?> WaitForChallengeAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        // Check queue first
        if (_challengeQueue.TryDequeue(out var existingChallenge))
        {
            return existingChallenge;
        }

        var challengeTcs = new TaskCompletionSource<CredentialChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_challengeLock)
        {
            // Double-check queue after acquiring lock
            if (_challengeQueue.TryDequeue(out existingChallenge))
            {
                return existingChallenge;
            }

            // An in-flight login command owns the shared waiter slot. Its challenge belongs to the
            // login caller; taking over the slot here would hand that challenge to this poll and
            // orphan the login until its timeout. Report "no challenge available" instead - once the
            // challenge arrives it is published via the event channel/manager cache, which the next
            // poll reads.
            if (_challengeWaiterOwnedByLogin)
            {
                return null;
            }

            _challengeWaiter = challengeTcs;
        }

        try
        {
            using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(timeout ?? TimeSpan.FromMinutes(5));
            using CancellationTokenRegistration reg = linkedCts.Token.Register(() => challengeTcs.TrySetCanceled());

            return await challengeTcs.Task;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            lock (_challengeLock)
            {
                // Clear only this poll's own waiter: a login command may have installed ITS waiter
                // after this poll's (superseding it) - clobbering the slot to null here would strand
                // that login's challenge in the queue until the login timed out.
                if (ReferenceEquals(_challengeWaiter, challengeTcs))
                {
                    _challengeWaiter = null;
                }
            }
        }
    }

    /// <summary>
    /// Cancel pending login.
    /// </summary>
    // Existing callers (the interactive modal's cancel) keep the historical best-effort contract:
    // errors are swallowed via the outcome variant below and the result is discarded.
    public Task CancelLoginAsync(CancellationToken cancellationToken = default)
        => CancelLoginWithOutcomeAsync(cancellationToken);

    /// <summary>
    /// Cancel pending login and report whether the daemon acknowledged it.
    /// </summary>
    /// <returns>
    /// False both when the daemon refused the cancel and when the command never got through to
    /// it. Either way the login may still be running, so false means "not confirmed canceled".
    /// </returns>
    public async Task<bool> CancelLoginWithOutcomeAsync(CancellationToken cancellationToken = default)
    {
        ClearPendingChallenges();
        try
        {
            var response = await SendCommandAsync("cancel-login", timeout: TimeSpan.FromSeconds(10), cancellationToken: cancellationToken);
            return response.Success;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Unacknowledged: the daemon may still have a login in flight. Callers that need
            // certainty read the false return; best-effort callers ignore it (the historical
            // swallow behavior).
            _logger?.LogWarning(ex, "cancel-login command was not acknowledged by the daemon");
            return false;
        }
    }

    /// <summary>
    /// Log out and forget the daemon's stored account in place. See <see cref="IDaemonClient.LogoutAsync"/>
    /// for the caveat: an un-updated steam/epic image also reports success here, but without actually
    /// deleting the stored account file - this method has no way to distinguish that from a true
    /// success, so callers can only rely on the response for genuine failures (socket errors, timeouts).
    /// </summary>
    public async Task<bool> LogoutAsync(CancellationToken cancellationToken = default)
    {
        var outcome = await LogoutWithReasonAsync(cancellationToken);
        return outcome.Success;
    }

    /// <inheritdoc cref="IDaemonClient.LogoutWithReasonAsync"/>
    public async Task<LogoutOutcome> LogoutWithReasonAsync(CancellationToken cancellationToken = default)
    {
        // 15s: linked (CreateLinkedTokenSource in SendCoreAsync) with the caller's own CTS
        // (TryBestEffortLogoutAsync uses 15s too) - the effective wait is whichever fires first, so
        // both must comfortably exceed the daemon's up-to-8s LogoutLoginTaskTimeout unwind budget
        // when logout races an in-flight login.
        var response = await SendCommandAsync("logout", timeout: TimeSpan.FromSeconds(15), cancellationToken: cancellationToken);
        return new LogoutOutcome(response.Success, response.RequiresLogin == true);
    }

    /// <summary>
    /// Get owned games.
    /// </summary>
    public async Task<List<OwnedGame>> GetOwnedGamesAsync(CancellationToken cancellationToken = default)
    {
        // 10 minutes, same as get-cdn-info below: a session whose metadata cache is missing or predates
        // artwork support refetches the whole library one HTTPS call at a time, which on a few hundred
        // owned titles runs well past the 5 minute default.
        return await ReadResultAsync<List<OwnedGame>>("get-owned-games", null,
            TimeSpan.FromMinutes(10), cancellationToken);
    }

    /// <summary>
    /// Get CDN info for owned games.
    /// </summary>
    public async Task<List<CdnInfo>> GetCdnInfoAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendCommandAsync("get-cdn-info",
            timeout: TimeSpan.FromMinutes(10),
            cancellationToken: cancellationToken);

        if (!response.Success)
            throw new InvalidOperationException(response.Error ?? "Failed to get CDN info");

        if (response.Data is JsonElement element)
        {
            var result = JsonSerializer.Deserialize<CdnInfoResult>(element.GetRawText(), _jsonOptions);
            return result?.Apps ?? new List<CdnInfo>();
        }

        return new List<CdnInfo>();
    }

    /// <summary>
    /// Set selected apps for prefill.
    /// </summary>
    public async Task SetSelectedAppsAsync(List<string> appIds, CancellationToken cancellationToken = default)
    {
        var response = await SendCommandAsync("set-selected-apps", new Dictionary<string, string>
        {
            ["appIds"] = DaemonSerializer.SerializeAppIds(appIds)
        }, cancellationToken: cancellationToken);

        if (!response.Success)
            throw new InvalidOperationException(response.Error ?? "Failed to set selected apps");
    }

    private static string FormatOperatingSystems(IReadOnlyList<string>? operatingSystems)
        => operatingSystems != null && operatingSystems.Count > 0
            ? string.Join(",", operatingSystems)
            : "windows,linux,macos";

    /// <summary>
    /// Clear the temporary cache.
    /// </summary>
    public async Task<ClearCacheResult> ClearCacheAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendCommandAsync("clear-cache", cancellationToken: cancellationToken);
        if (!response.Success)
            throw new DaemonCommandException(response.ErrorCode, response.RequiresLogin == true, SignInLostStageKey);

        if (response.Data is JsonElement element)
        {
            return JsonSerializer.Deserialize<ClearCacheResult>(element.GetRawText(), _jsonOptions)
                   ?? new ClearCacheResult { Success = false, Message = "Failed to parse result" };
        }

        return new ClearCacheResult { Success = response.Success, Message = response.Message };
    }

    /// <summary>
    /// Get selected apps status with download sizes.
    /// </summary>
    public async Task<SelectedAppsStatus> GetSelectedAppsStatusAsync(
        List<string>? operatingSystems,
        List<CachedAppInput> cachedApps,
        List<CachedDepotInput> cachedDepots,
        CancellationToken cancellationToken = default)
    {
        // The run gets these same lists, so the estimate decides from what the run decides from; an empty
        // list is sent too, so a daemon never falls back to its own markers.
        var parameters = new Dictionary<string, string>
        {
            ["os"] = FormatOperatingSystems(operatingSystems),
            ["cachedDepots"] = JsonSerializer.Serialize(cachedDepots, _jsonOptions),
            ["cachedApps"] = JsonSerializer.Serialize(cachedApps, _jsonOptions)
        };

        return await ReadResultAsync<SelectedAppsStatus>("get-selected-apps-status", parameters,
            TimeSpan.FromMinutes(5), cancellationToken);
    }

    /// <summary>
    /// Check cache status by comparing cached depots against Steam manifests within the caller's deadline.
    /// </summary>
    public async Task<CacheStatusResult> CheckCacheStatusAsync(
        IReadOnlyList<uint> appIds,
        IReadOnlyList<CachedDepotInput> cachedDepots,
        IReadOnlyList<CacheAppScope> scope,
        DateTimeOffset expiresAtUtc,
        IReadOnlyList<string>? operatingSystems,
        string? cacheGeneration = null,
        CancellationToken cancellationToken = default)
    {
        var requested = appIds.Distinct().Select(appId => appId.ToString()).ToList();
        if (requested.Count == 0)
            return new CacheStatusResult { Version = 2, Apps = [] };
        if (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
            return CacheStatusResult.Unknown(requested, CacheReason.DeadlineReached);

        long generation;
        DaemonStatus? status;
        try
        {
            status = await GetStatusAsync(expiresAtUtc, cancellationToken);
            generation = _statusGeneration;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
        {
            return CacheStatusResult.Unknown(requested, CacheReason.DeadlineReached);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return CacheStatusResult.Unknown(requested, CacheReason.Disconnected);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
            return CacheStatusResult.Unknown(requested, CacheReason.DeadlineReached);
        if (status is null)
            return CacheStatusResult.Unknown(requested, CacheReason.StatusUnavailable);
        if (generation == 0 || generation != _connectionLifecycle.CurrentGeneration || _statusGeneration != generation)
            return CacheStatusResult.Unknown(requested, CacheReason.ConnectionChanged);
        if (status.Features?.Contains("cacheStatusAppIds", StringComparer.Ordinal) != true)
        {
            var unsupported = CacheStatusResult.Unknown(requested, CacheReason.UnsupportedDaemon);
            unsupported.StopReason = CacheReason.UnsupportedDaemon;
            return unsupported;
        }

        var statusV2 = status.Features.Contains("cacheStatusV2", StringComparer.Ordinal);
        var requestedIds = appIds.Distinct().ToHashSet();
        var sentScope = scope.Where(item => requestedIds.Contains(item.AppId)).ToList();
        if (sentScope.Count != requested.Count
            || sentScope.GroupBy(item => item.AppId).Any(group => group.Count() != 1))
            return CacheStatusResult.Unknown(requested, CacheReason.InvalidResult);

        var completed = new Dictionary<string, AppCacheStatus>(StringComparer.OrdinalIgnoreCase);
        var sendIds = appIds.Distinct().ToList();
        if (!statusV2)
        {
            var unsupported = sentScope.Where(item => item.Authority == CacheAuthority.Absent)
                .Select(item => item.AppId).ToHashSet();
            foreach (var appId in unsupported)
                completed[appId.ToString()] = AppCacheStatus.Unknown(appId.ToString(), CacheReason.UnsupportedDaemon);
            sendIds = sendIds.Where(appId => !unsupported.Contains(appId)).ToList();
            if (sendIds.Count == 0)
                return new CacheStatusResult { Version = 2, Apps = requested.Select(appId => completed[appId]).ToList() };
        }

        var parameters = new Dictionary<string, string>
        {
            ["appIds"] = JsonSerializer.Serialize(sendIds, _jsonOptions),
            ["cachedDepots"] = JsonSerializer.Serialize(cachedDepots
                .GroupBy(depot => (depot.DepotId, depot.ManifestId))
                .Select(group => group.First())
                .OrderBy(depot => depot.DepotId)
                .ThenBy(depot => depot.ManifestId), _jsonOptions),
            ["os"] = FormatOperatingSystems(operatingSystems)
        };
        if (statusV2)
        {
            parameters["cacheStatusVersion"] = "2";
            parameters["scope"] = JsonSerializer.Serialize(sentScope, _jsonOptions);
            parameters["expiresAtUtc"] = expiresAtUtc.ToString("O");
            if (cacheGeneration is not null)
                parameters["cacheGeneration"] = cacheGeneration;
        }

        if (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
            return CacheStatusResult.Unknown(requested, CacheReason.DeadlineReached);

        CacheStatusResult result;
        try
        {
            var response = await SendCoreAsync(
                "check-cache-status",
                parameters,
                null,
                cancellationToken: cancellationToken,
                expectedGeneration: generation,
                expiresAtUtc: expiresAtUtc);
            result = NormalizeCacheStatus(response, sendIds.Select(appId => appId.ToString()), statusV2);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
        {
            result = CacheStatusResult.Unknown(sendIds.Select(appId => appId.ToString()), CacheReason.DeadlineReached);
        }
        catch (DaemonCommandException ex) when (!ex.RequiresLogin)
        {
            result = CacheStatusResult.Unknown(sendIds.Select(appId => appId.ToString()),
                IsConnected ? CacheReason.StatusUnavailable : CacheReason.Disconnected);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            result = CacheStatusResult.Unknown(sendIds.Select(appId => appId.ToString()),
                _connectionLifecycle.CurrentGeneration == generation
                    ? CacheReason.Disconnected
                    : CacheReason.ConnectionChanged);
        }

        if (_connectionLifecycle.CurrentGeneration != generation || _statusGeneration != generation)
            result = CacheStatusResult.Unknown(sendIds.Select(appId => appId.ToString()), CacheReason.ConnectionChanged);
        foreach (var row in result.Apps ?? [])
            completed[row.AppId] = row;

        return new CacheStatusResult
        {
            Version = 2,
            Apps = requested.Select(appId => completed.TryGetValue(appId, out var row)
                ? row
                : AppCacheStatus.Unknown(appId, statusV2 ? CacheReason.InvalidResult : CacheReason.UnsupportedDaemon))
                .ToList(),
            Message = result.Message
        };
    }

    public async Task<CacheStatusResult> CheckCacheStatusAsync(
        IReadOnlyList<CachedAppInput> cachedApps,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        var requestedApps = cachedApps
            .Where(app => !string.IsNullOrWhiteSpace(app.AppId))
            .DistinctBy(app => app.AppId, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var requested = requestedApps.Select(app => app.AppId).ToList();
        if (requested.Count == 0)
            return new CacheStatusResult { Version = 2, Apps = [] };
        if (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
            return CacheStatusResult.Unknown(requested, CacheReason.DeadlineReached);

        long generation;
        DaemonStatus? status;
        try
        {
            status = await GetStatusAsync(expiresAtUtc, cancellationToken);
            generation = _statusGeneration;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
        {
            return CacheStatusResult.Unknown(requested, CacheReason.DeadlineReached);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return CacheStatusResult.Unknown(requested, CacheReason.Disconnected);
        }

        if (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
            return CacheStatusResult.Unknown(requested, CacheReason.DeadlineReached);
        if (status is null)
            return CacheStatusResult.Unknown(requested, CacheReason.StatusUnavailable);
        if (generation == 0 || generation != _connectionLifecycle.CurrentGeneration || _statusGeneration != generation)
            return CacheStatusResult.Unknown(requested, CacheReason.ConnectionChanged);

        var statusV2 = status.Features?.Contains("cacheStatusV2", StringComparer.Ordinal) == true;
        var parameters = new Dictionary<string, string>
        {
            ["cachedApps"] = JsonSerializer.Serialize(requestedApps.Select(app => new
            {
                appId = app.AppId,
                revision = app.Revision
            }), _jsonOptions)
        };
        if (statusV2)
        {
            parameters["cacheStatusVersion"] = "2";
            parameters["expiresAtUtc"] = expiresAtUtc.ToString("O");
        }

        CacheStatusResult result;
        try
        {
            var response = await SendCoreAsync(
                "check-cache-status",
                parameters,
                timeout: null,
                cancellationToken: cancellationToken,
                expectedGeneration: generation,
                expiresAtUtc: expiresAtUtc);
            result = NormalizeCacheStatus(response, requested, statusV2);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (CacheStatusClock.GetUtcNow() >= expiresAtUtc)
        {
            result = CacheStatusResult.Unknown(requested, CacheReason.DeadlineReached);
        }
        catch (DaemonCommandException ex) when (!ex.RequiresLogin)
        {
            result = CacheStatusResult.Unknown(requested,
                IsConnected ? CacheReason.StatusUnavailable : CacheReason.Disconnected);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            result = CacheStatusResult.Unknown(requested,
                _connectionLifecycle.CurrentGeneration == generation
                    ? CacheReason.Disconnected
                    : CacheReason.ConnectionChanged);
        }

        if (_connectionLifecycle.CurrentGeneration != generation || _statusGeneration != generation)
            return CacheStatusResult.Unknown(requested, CacheReason.ConnectionChanged);
        return result;
    }

    private CacheStatusResult NormalizeCacheStatus(
        CommandResponse response,
        IEnumerable<string> requested,
        bool statusV2)
    {
        var ids = requested.ToList();
        if (!response.Success || response.RequiresLogin == true)
            throw new DaemonCommandException(response.ErrorCode, response.RequiresLogin == true, SignInLostStageKey);
        if (response.Data is not JsonElement element)
            return CacheStatusResult.Unknown(ids,
                statusV2 ? CacheReason.InvalidResult : CacheReason.UnsupportedDaemon);
        try
        {
            var parsed = JsonSerializer.Deserialize<CacheStatusResult>(element.GetRawText(), _jsonOptions);
            if (parsed is null || statusV2 && parsed.Version != 2)
                return CacheStatusResult.Unknown(ids, CacheReason.InvalidResult);
            return parsed.Normalize(
                ids,
                statusV2 ? CacheReason.InvalidResult : CacheReason.UnsupportedDaemon,
                acceptLegacyOutdated: statusV2);
        }
        catch (JsonException)
        {
            return CacheStatusResult.Unknown(ids,
                statusV2 ? CacheReason.InvalidResult : CacheReason.UnsupportedDaemon);
        }
    }

    public async Task<DaemonRunSnapshot> CancelPrefillAsync(Guid runId, string daemonInstanceId,
        CancellationToken cancellationToken = default)
    {
        var response = await SendCommandAsync("cancel-prefill", new Dictionary<string, string>
        {
            ["operationId"] = runId.ToString(),
            ["daemonInstanceId"] = daemonInstanceId
        }, TimeSpan.FromSeconds(10), cancellationToken);
        if (!response.Success)
            throw new DaemonCommandException(response.ErrorCode, response.RequiresLogin == true, SignInLostStageKey);
        if (response.Data is not JsonElement element)
            throw new JsonException("Required cancellation result is absent.");
        var snapshot = NormalizeDaemonWords(
            JsonSerializer.Deserialize<DaemonRunSnapshot>(element.GetRawText(), _jsonOptions)
                ?? throw new JsonException("Required cancellation result is null."));
        if (snapshot.OperationId != runId.ToString() || snapshot.DaemonInstanceId != daemonInstanceId)
            throw new JsonException("Cancellation acknowledgment has a different operation identity.");
        return snapshot;
    }

    public async Task ChangeConcurrencyAsync(Guid runId, string daemonInstanceId, int maxConcurrency,
        CancellationToken cancellationToken = default)
    {
        var response = await SendCommandAsync("change-concurrency", new Dictionary<string, string>
        {
            ["operationId"] = runId.ToString(),
            ["daemonInstanceId"] = daemonInstanceId,
            ["maxConcurrency"] = maxConcurrency.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }, TimeSpan.FromSeconds(10), cancellationToken);
        if (!response.Success)
            throw new DaemonCommandException(response.ErrorCode, response.RequiresLogin == true, SignInLostStageKey);
    }

    public async Task<DaemonOperationPage> GetOperationAsync(Guid runId, string daemonInstanceId,
        int offset = 0, int limit = 100, CancellationToken cancellationToken = default)
    {
        var response = await SendCommandAsync("get-operation", new Dictionary<string, string>
        {
            ["operationId"] = runId.ToString(),
            ["daemonInstanceId"] = daemonInstanceId,
            ["offset"] = offset.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["limit"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }, TimeSpan.FromSeconds(10), cancellationToken);
        if (!response.Success)
            throw new DaemonCommandException(response.ErrorCode, response.RequiresLogin == true, SignInLostStageKey);
        if (response.Data is not JsonElement element)
            throw new JsonException("Required operation page is absent.");
        var page = JsonSerializer.Deserialize<DaemonOperationPage>(element.GetRawText(), _jsonOptions)
            ?? throw new JsonException("Required operation page is null.");
        return NormalizeDaemonWords(page);
    }

    // Older daemon images still emit "pending" for queued items, "success" for completed items, and "started" in
    // the start reply (PrefillAsync); translate them at the wire boundary so downstream readers compare the current words only.
    private static DaemonRunItem NormalizeDaemonWords(DaemonRunItem item)
    {
        var state = item.State == "pending" ? "queued" : item.State;
        var result = item.Result == "success" ? "completed" : item.Result;
        return ReferenceEquals(state, item.State) && ReferenceEquals(result, item.Result)
            ? item
            : item with { State = state, Result = result };
    }

    private static DaemonRunSnapshot NormalizeDaemonWords(DaemonRunSnapshot snapshot)
    {
        if (snapshot.CurrentItem is null)
            return snapshot;
        var current = NormalizeDaemonWords(snapshot.CurrentItem);
        return ReferenceEquals(current, snapshot.CurrentItem)
            ? snapshot
            : snapshot with { CurrentItem = current };
    }

    private static DaemonOperationPage NormalizeDaemonWords(DaemonOperationPage page)
    {
        var operation = NormalizeDaemonWords(page.Operation);
        var changed = !ReferenceEquals(operation, page.Operation);
        List<DaemonRunItem>? items = null;
        for (var i = 0; i < page.Items.Count; i++)
        {
            var item = page.Items[i];
            var normalized = NormalizeDaemonWords(item);
            if (!ReferenceEquals(normalized, item))
            {
                if (items is null)
                {
                    items = new List<DaemonRunItem>(page.Items.Count);
                    for (var j = 0; j < i; j++)
                        items.Add(page.Items[j]);
                }
                changed = true;
            }
            items?.Add(normalized);
        }
        return changed ? page with { Operation = operation, Items = items ?? page.Items } : page;
    }

    private static DaemonStatus NormalizeDaemonWords(DaemonStatus status)
    {
        if (status.ActiveOperations is not null)
        {
            for (var i = 0; i < status.ActiveOperations.Count; i++)
                status.ActiveOperations[i] = NormalizeDaemonWords(status.ActiveOperations[i]);
        }
        if (status.RecentOperations is not null)
        {
            for (var i = 0; i < status.RecentOperations.Count; i++)
                status.RecentOperations[i] = NormalizeDaemonWords(status.RecentOperations[i]);
        }
        return status;
    }

    public async Task<PrefillResult> PrefillAsync(Guid runId, string daemonInstanceId, DaemonRunOptions options,
        List<CachedDepotInput>? cachedDepots = null, CancellationToken cancellationToken = default)
    {
        var generation = _statusGeneration;
        if (generation == 0 || generation != _connectionLifecycle.CurrentGeneration
            || _status?.SupportsConcurrentPrefill != true || _status.DaemonInstanceId != daemonInstanceId)
            throw new DaemonCommandException("instance-changed");

        var parameters = new Dictionary<string, string>
        {
            ["protocolVersion"] = "2",
            ["daemonInstanceId"] = daemonInstanceId,
            ["force"] = options.Force ? "true" : "false",
            ["maxConcurrency"] = options.MaxConcurrency.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["os"] = FormatOperatingSystems(options.OperatingSystems.ToList())
        };
        if (options.Mode is not null)
            parameters["mode"] = options.Mode;
        if (options.CacheGeneration is not null)
            parameters["cacheGeneration"] = options.CacheGeneration;
        if (options.PieceBytes is long pieceBytes)
            parameters["pieceBytes"] = pieceBytes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (options.AppIds is not null)
            parameters["appIds"] = JsonSerializer.Serialize(options.AppIds, _jsonOptions);
        switch (options.Selection)
        {
            case "all": parameters["all"] = "true"; break;
            case "recent": parameters["recent"] = "true"; break;
            case "recently_purchased": parameters["recently_purchased"] = "true"; break;
            case "top":
                // Steam reads the count from `top`; the Xbox and Epic daemons read `top` as true/false and take
                // `selection` plus `topCount`. A count the Xbox daemon refuses is refused before it gets here.
                var topCount = options.TopCount
                    ?? throw new ArgumentException("A top selection requires a count.", nameof(options));
                parameters["top"] = topCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
                parameters["selection"] = "top";
                parameters["topCount"] = parameters["top"];
                break;
        }
        if (cachedDepots is not null)
            parameters["cachedDepots"] = JsonSerializer.Serialize(cachedDepots, _jsonOptions);
        parameters["cachedApps"] = JsonSerializer.Serialize(options.CachedApps, _jsonOptions);
        // A daemon that stopped reading would hold this Start, and the run it holds, until the session ends, so the
        // send gives up 10 s after it began. The acknowledgment keeps its 30 s: the daemon answers a prefill only
        // after any serialized command ahead of it.
        var response = await SendCoreAsync("prefill", parameters, TimeSpan.FromSeconds(30), cancellationToken,
            commandId: runId.ToString(), expectedGeneration: generation,
            sendExpiresAtUtc: CacheStatusClock.GetUtcNow() + TimeSpan.FromSeconds(10));
        if (!response.Success || response.RequiresLogin == true)
            return new PrefillResult
            {
                Success = false,
                RunId = runId,
                ErrorCode = response.ErrorCode,
                RequiresLogin = response.RequiresLogin == true
            };
        if (response.Data is not JsonElement element)
            throw new JsonException("Required prefill acknowledgment is absent.");
        var result = JsonSerializer.Deserialize<PrefillResult>(element.GetRawText(), _jsonOptions)
            ?? throw new JsonException("Required prefill acknowledgment is null.");
        if (result.RunId != runId || result.DaemonInstanceId != daemonInstanceId)
            throw new JsonException("Prefill acknowledgment has a different operation identity.");
        if (result.State == "started")
            result.State = "running";
        return result;
    }

    private async Task<T> ReadResultAsync<T>(string command, Dictionary<string, string>? parameters,
        TimeSpan timeout, CancellationToken cancellationToken, long? expectedGeneration = null) where T : class
    {
        try
        {
            var response = expectedGeneration.HasValue
                ? await SendCoreAsync(command, parameters, timeout, cancellationToken,
                    expectedGeneration: expectedGeneration)
                : await SendCommandAsync(command, parameters, timeout, cancellationToken);
            if (!response.Success || response.RequiresLogin == true)
            {
                _logger?.LogWarning("Daemon query {Command} failed with {ErrorCode}: {Error}",
                    command, response.ErrorCode, response.Error);
                throw new DaemonCommandException(response.ErrorCode, response.RequiresLogin == true, SignInLostStageKey);
            }

            if (response.Data is not JsonElement element
                || (element.ValueKind != JsonValueKind.Array
                    && !(element.ValueKind == JsonValueKind.Object
                        && DaemonStatus.TryGetPropertyCaseInsensitive(element, out var apps, "apps")
                        && apps.ValueKind == JsonValueKind.Array)))
            {
                throw new JsonException("Required daemon query result is absent or malformed.");
            }

            return JsonSerializer.Deserialize<T>(element.GetRawText(), _jsonOptions)
                ?? throw new JsonException("Required daemon query result is null.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DaemonCommandException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Daemon query {Command} could not complete", command);
            throw new DaemonCommandException();
        }
    }

    /// <summary>
    /// Shutdown daemon.
    /// </summary>
    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        await SendCommandAsync("shutdown", timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Clear pending challenges.
    /// </summary>
    public void ClearPendingChallenges()
    {
        lock (_challengeLock)
        {
            while (_challengeQueue.TryDequeue(out _)) { }
            _challengeWaiter?.TrySetCanceled();
            _challengeWaiter = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;

        DisconnectCoreAsync().GetAwaiter().GetResult();
        DaemonPendingCommandRegistry.FailAll(
            _pendingCommands,
            new ObjectDisposedException(GetType().Name));
        _sendLock.Dispose();
        _connectLock.Dispose();
        _disposed = true;
    }
}
