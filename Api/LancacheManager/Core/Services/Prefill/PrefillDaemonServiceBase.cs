// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Collections.Concurrent;
using System.Text.Json;
using LancacheManager.Models;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Middleware;
using Microsoft.Extensions.Options;


namespace LancacheManager.Core.Services;

/// <summary>
/// Abstract base class for managing Prefill daemon Docker containers.
/// Each user session gets its own container with dedicated command/response directories.
/// Uses encrypted credential exchange (ECDH + AES-GCM) for secure authentication.
/// Derived classes provide service-specific configuration (image names, event names, etc.)
/// </summary>
public abstract partial class PrefillDaemonServiceBase : IHostedService, IDisposable
{
    protected readonly ILogger _logger;
    protected readonly ISignalRNotificationService _notifications;
    protected readonly IConfiguration _configuration;
    protected readonly IPathResolver _pathResolver;
    protected readonly IStateService _stateService;
    protected readonly PrefillSessionService _sessionService;
    protected readonly PrefillCacheService _cacheService;
    internal TimeProvider CacheStatusClock { get; }
    protected readonly ConcurrentDictionary<string, DaemonSession> _sessions = new();
    internal static GuestPrefillGate GuestGate { get; } = new();
    private readonly object _terminationSync = new();
    private readonly Dictionary<string, SessionTermination> _terminations = new();

    /// <summary>
    /// Seam over the Docker Engine operations this service performs. Each daemon owns its own instance
    /// (created from the injected factory) and disposes it, matching the previous one-client-per-service
    /// model. Not connected until a version check answers in <c>ConnectDockerAsync</c>.
    /// </summary>
    protected readonly IPrefillContainerGateway _containerGateway;

    // The connect in flight, shared by every caller that finds Docker unconnected while it runs, or
    // the old-run rewrite retry once Docker is connected.
    private readonly object _dockerConnectSync = new();
    private Task? _dockerConnect;
    // Set once the old bridge-mode run rewrite succeeded in this process; until then the next
    // connect-gated call starts a retry it does not wait for.
    private volatile bool _bridgeRunsRewritten;
    private bool _disposed;

    // Set true at the top of StopAsync so a create completing after shutdown began is rejected at its
    // final registration step instead of escaping the one-time _sessions snapshot.
    private volatile bool _stopping;
    protected readonly bool _isRunningInContainer;
    private readonly IOptionsMonitor<PrefillNetworkOptions> _networkOptions;

    /// <summary>
    /// Shared lancache locator (config -&gt; env-file/docker-inspect -&gt; heartbeat-verified
    /// auto-detection). Owns cache-IP resolution and the lancache-dns container bridge-IP lookup that
    /// this class used to duplicate; the same singleton also backs the Status Check feature.
    /// </summary>
    private readonly ILancacheServerLocator _locator;

    // Optional (like ServiceScheduleRegistry's _tracker) so unit tests that construct a derived daemon
    // directly keep compiling; at runtime DI always supplies the singleton. Each session lifecycle
    // transition mirrors the session's presence, this platform's persistent-container state, and (for the
    // anonymous Battle.net/Riot daemons) integration connectivity into the unified activity registry so
    // the Prefill Sessions, persistent-container and integration status dots read the one ActivityUpdated event.
    private readonly IActivityRegistry? _activityRegistry;

    // Optional for the same reason as _activityRegistry above: unit tests construct a derived daemon
    // directly and must keep compiling, while at runtime DI always supplies the singleton. An
    // interactive login registers one operation here so its notification card carries a real id and
    // its X reaches CancelLoginAsync. A daemon built without a tracker simply raises no card.
    private readonly IUnifiedOperationTracker? _operationTracker;

    // Optional for the same reason as _activityRegistry above: unit tests construct a derived daemon
    // without a container, while at runtime DI always supplies it. It reaches the other services' runs,
    // which share the Auto request budget; a daemon built without it counts only its own runs.
    private readonly IServiceProvider? _services;

    /// <summary>
    /// The lancache server IP most recently injected into a daemon container via the
    /// <c>LANCACHE_IP</c> env var, plus the <see cref="LancacheServerLocation.Source"/> it was located
    /// through (config | dns | dockerInspect | envFile | detected | none). Set during container creation
    /// from <see cref="ILancacheServerLocator.LocateAsync(bool, System.Threading.CancellationToken)"/>
    /// and read by the diagnostics builder to surface on the frontend. IP is null when no cache IP
    /// could be determined.
    /// </summary>
    private string? _lastInjectedLancacheIp;
    private string? _lastLancacheIpSource;

    /// <summary>
    /// Read-only view of the most recent LANCACHE_IP injection for this service, surfaced on the
    /// admin sessions endpoint. Null until the first daemon container is created this process
    /// lifetime.
    /// </summary>
    public string? LastInjectedLancacheIp => _lastInjectedLancacheIp;
    public string? LastLancacheIpSource => _lastLancacheIpSource;

    /// <summary>
    /// Serializes the persistent-session start span (reuse-check through container creation) per
    /// service so two concurrent "Start persistent session" calls can never both pass the reuse
    /// check and each create a container (leak M3). One instance per derived service (Steam/Epic/
    /// Xbox/BattleNet/Riot each own their own <see cref="PrefillDaemonServiceBase"/> singleton), so a
    /// single instance-level lock is sufficient - no dictionary keyed by service needed. The guest
    /// session path takes no lock; it has its own semantics (multiple concurrent guest sessions are
    /// expected). Idiom matches <c>CacheClearingService._startLock</c>.
    /// </summary>
    private readonly SemaphoreSlim _persistentStartLock = new(1, 1);

    // Temporary creates for one user run one at a time, so a second Start (a hub that dropped mid-create, then a
    // click) waits for the first and its reuse check returns that session instead of a second container. Each
    // entry counts the creates running or waiting for its user and is removed when the last one leaves.
    private readonly object _temporaryStartSync = new();
    private readonly Dictionary<Guid, (SemaphoreSlim Gate, int Users)> _temporaryStartLocks = new();

    // Held from the read of a guest's rights to the new end of the prefill, so an older read never lands last.
    private readonly SemaphoreSlim _guestEndGate = new(1, 1);
    internal PersistentPrefillChangeGate PersistentChangeGate { get; } = new();

    // Configuration defaults
    private const int DefaultSessionTimeoutMinutes = 120;
    private const int DefaultStallTimeoutSeconds = 180;
    private const int DefaultAbandonedLoginTimeoutSeconds = 900;
    private const int DefaultTcpPort = 45555;

    // Bounded wait for a session's in-flight daemon event callbacks to finish during teardown (detach or
    // terminate) before its client is disposed, so no late status/progress event writes a DB row or
    // broadcasts. Best-effort: a callback slower than this can still run afterwards (the handlers re-check
    // liveness before durable writes), but shutdown is never blocked longer than this.
    private static readonly TimeSpan _eventDrainTimeout = TimeSpan.FromSeconds(5);

    // How long an interactive login waits for a session's login lock before giving up. The automatic
    // startup login holds that lock for its whole attempt, so failing the instant it is held rejects a
    // user who clicked inside a window they cannot see. The wait is BOUNDED because the caller is an HTTP
    // request that still has a full login round-trip ahead of it once the lock is acquired: waiting
    // longer would trade a fast, actionable "already in progress" answer for a request that looks hung.
    // Kept short deliberately. It exists to absorb a brief overlap, not to outlast a full login: those
    // run to their own 30s command timeout, so a longer wait would only delay the same refusal behind a
    // spinner.
    private static readonly TimeSpan _loginLockWaitTimeout = TimeSpan.FromSeconds(3);

    // Bounds how long a persistent logout waiting for its runs to end takes to notice the daemon's socket
    // dropped, which leaves those runs to the recovery pass and the logout unconfirmed.
    private static readonly TimeSpan _logoutRecoveryCheckSlice = TimeSpan.FromSeconds(1);

    // Docker labels stamped onto PERSISTENT daemon containers so they can survive a manager restart
    // and be re-adopted (reconnected) instead of being force-removed by the orphan cleanup sweep.
    private const string PersistentLabelKey = "lancache.prefill.persistent";
    private const string ServiceLabelKey = "lancache.prefill.service";
    private const string SessionIdLabelKey = "lancache.prefill.sessionId";
    private const string UserIdLabelKey = "lancache.prefill.userId";
    private const string InstallLabelKey = "lancache.prefill.install";

    /// <summary>
    /// Indicates whether Docker is available and connected.
    /// </summary>
    public bool IsDockerAvailable => _containerGateway.IsAvailable;

    // === Abstract members for service-specific behavior ===

    /// <summary>Service display name (e.g., "Steam", "Epic")</summary>
    protected abstract string ServiceName { get; }

    /// <summary>
    /// Strongly-typed platform identity for this daemon service. Used by <see cref="PrefillAsync"/>
    /// to look up <see cref="ScheduledPrefillConfigFactory.SupportsOperatingSystemSelection"/> so an
    /// OS filter is never forwarded to a daemon that can't act on it.
    /// </summary>
    protected abstract PrefillPlatform Platform { get; }

    /// <summary>Container name prefix (e.g., "steam-daemon-", "epic-daemon-")</summary>
    protected abstract string ContainerPrefix { get; }

    /// <summary>Default Docker image for this service</summary>
    protected abstract string DefaultDockerImage { get; }

    /// <summary>Gets the Docker image name from config with fallback to DefaultDockerImage</summary>
    protected abstract string GetImageName();

    /// <summary>
    /// Admin-configured guest permission duration (hours) for this service. Doubles as the hard
    /// cap on a guest/temporary container's lifetime for this service - the same value gates both
    /// "is this guest still allowed to access this service's prefill tab" (checked at hub connect
    /// time) and "how long can this service's container run before being force-killed" (used below
    /// in the guest env var + expiry stamping), so an admin sets one number per service instead of
    /// two that could silently diverge.
    /// </summary>
    protected abstract int GetGuestPermissionDurationHours();

    /// <summary>
    /// Container path under which the daemon stores its auth/refresh token. The daemon images
    /// declare this directory as a Docker <c>VOLUME</c>, so a non-persistent container gets a fresh
    /// ANONYMOUS volume (wiped on teardown via RemoveVolumes=true). For a persistent session we
    /// instead mount a STABLE NAMED volume at this path (see <see cref="GetPersistentConfigVolumeName"/>)
    /// so the daemon persists its OWN login inside that volume across container/manager restarts. The
    /// manager never reads or injects that auth - it only reads daemon status. Override per service if
    /// the image uses a different config path.
    /// </summary>
    protected virtual string PersistentConfigContainerPath => "/app/Config";

    /// <summary>
    /// Stable, per-service named-volume identifier used to persist a persistent session's auth dir
    /// across container teardown/start. Keyed by service and, when <paramref name="installId"/> is
    /// provided, scoped to this install so two installs on one Docker host never share a login volume.
    /// </summary>
    protected string GetPersistentConfigVolumeName(string? installId = null)
        => string.IsNullOrEmpty(installId)
            ? $"lancache-prefill-persistent-{ServiceName.ToLowerInvariant()}"
            : $"lancache-prefill-persistent-{ServiceName.ToLowerInvariant()}-{installId}";

    private string GetLegacyPersistentContainerName()
        => $"{ContainerPrefix}persistent";

    private string GetPersistentContainerName(string installId)
        => $"{ContainerPrefix}{installId}-persistent";

    private bool IsPersistentContainerNameForThisInstall(string containerName)
    {
        if (string.Equals(containerName, GetLegacyPersistentContainerName(), StringComparison.Ordinal))
        {
            return true;
        }

        var installId = _stateService.GetPrefillInstallId();
        return !string.IsNullOrWhiteSpace(installId)
            && string.Equals(containerName, GetPersistentContainerName(installId), StringComparison.Ordinal);
    }

    // SignalR event name properties - one for each event
    protected abstract string EventSessionCreated { get; }
    protected abstract string EventSessionUpdated { get; }
    protected abstract string EventSessionTerminated { get; }
    protected abstract string EventAuthStateChanged { get; }
    protected abstract string EventCredentialChallenge { get; }
    protected abstract string EventStatusChanged { get; }
    protected abstract string EventPrefillStateChanged { get; }
    protected abstract string EventPrefillProgress { get; }
    protected abstract string EventPrefillHistoryUpdated { get; }
    protected abstract string EventSessionEnded { get; }

    /// <summary>
    /// Auth state a freshly-created session starts in. Steam/Epic begin
    /// <see cref="DaemonAuthState.NotAuthenticated"/> and require a login step. Anonymous
    /// services (Battle.net) override this to <see cref="DaemonAuthState.Authenticated"/> so the
    /// session is immediately usable and the client never shows a login prompt - the returned DTO
    /// and reconnect/GetMySessions paths report the correct state without waiting on the daemon's
    /// async status update.
    /// </summary>
    protected virtual DaemonAuthState InitialAuthState => DaemonAuthState.NotAuthenticated;

    /// <summary>
    /// Event raised when any prefill daemon session becomes authenticated.
    /// External services subscribe to this to react to daemon auth state changes.
    /// </summary>
    public event Func<Task>? OnDaemonAuthenticated;

    /// <summary>
    /// Event raised when all prefill daemon sessions are no longer authenticated.
    /// External services subscribe to this to react to daemon auth state changes.
    /// </summary>
    public event Func<Task>? OnAllDaemonsLoggedOut;

    /// <summary>
    /// Raised IN-PROCESS on every run progress tick, after the run's snapshot has been updated and
    /// the existing SignalR fan-out has run. It carries the same normalized progress the clients
    /// receive, plus the run's monotonic snapshot sequence.
    ///
    /// This exists so a server-side consumer - the scheduled prefill run - can react to the daemon's
    /// PUSH instead of sampling its progress on a timer. The push path already existed for clients;
    /// the scheduler was the one consumer polling in the middle of it.
    ///
    /// Handlers must be cheap; they are awaited before the next progress tick is processed and their
    /// exceptions are caught so a bad subscriber can never break the daemon's own progress handling.
    /// </summary>
    public event Func<DaemonSession, PrefillProgress, long, Task>? PrefillProgressUpdated;

    /// <summary>
    /// Invokes each <see cref="PrefillProgressUpdated"/> subscriber in isolation.
    ///
    /// The invocation list is snapshotted first, so a concurrent unsubscribe cannot mutate it
    /// mid-iteration, and each handler is awaited and caught individually - awaiting a multicast
    /// Func&lt;...,Task&gt; directly would only observe the LAST handler's task and let one failure
    /// swallow the rest.
    /// </summary>
    private async Task RaisePrefillProgressAsync(DaemonSession session, PrefillProgress progress, long sequence)
    {
        var handlers = PrefillProgressUpdated;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                await ((Func<DaemonSession, PrefillProgress, long, Task>)handler)(session, progress, sequence);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in PrefillProgressUpdated handler for session {SessionId}", session.Id);
            }
        }
    }

    /// <summary>
    /// Called when a session becomes authenticated.
    /// Fires the OnDaemonAuthenticated event and calls OnPostAuthenticationAsync for derived class hooks.
    /// </summary>
    protected virtual async Task OnSessionAuthenticatedAsync()
    {
        if (OnDaemonAuthenticated != null)
        {
            try
            {
                await OnDaemonAuthenticated.Invoke();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in OnDaemonAuthenticated handler");
            }
        }

        await OnAuthenticatedAsync();
    }

    /// <summary>
    /// Called when all sessions are no longer authenticated.
    /// Fires the OnAllDaemonsLoggedOut event.
    /// </summary>
    protected virtual async Task OnAllSessionsLoggedOutAsync()
    {
        if (OnAllDaemonsLoggedOut != null)
        {
            try
            {
                await OnAllDaemonsLoggedOut.Invoke();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in OnAllDaemonsLoggedOut handler");
            }
        }
    }

    /// <summary>
    /// Virtual hook called after OnDaemonAuthenticated fires.
    /// Override in derived classes for service-specific post-authentication behavior.
    /// </summary>
    protected virtual Task OnAuthenticatedAsync() => Task.CompletedTask;

    /// <summary>Runs after a run ends having downloaded at least one game, so the platform can name that game's downloads.</summary>
    protected virtual Task OnRunDownloadedAsync() => Task.CompletedTask;

    /// <summary>
    /// Identifies which prefill daemon hub this service routes per-connection notifications to.
    /// Steam inherits "steam"; concrete services override for their hub ("epic", "battlenet").
    /// Used by <see cref="SendToClientAsync"/> to avoid cross-hub event leakage.
    /// </summary>
    protected virtual string HubRoutingTarget => "steam";

    /// <summary>
    /// HKDF info string for credential encryption. Must match the daemon's SecureCredentialExchange implementation.
    /// Override in derived class if the daemon uses a different info string.
    /// </summary>
    protected virtual string CredentialEncryptionHkdfInfo => "SteamPrefill-Credential-Encryption";

    /// <summary>
    /// URL to test internet connectivity from inside the daemon container.
    /// </summary>
    protected abstract string DiagnosticsConnectivityUrl { get; }

    /// <summary>
    /// DNS domains to test for lancache resolution (should resolve to lancache private IPs).
    /// </summary>
    protected abstract string[] DiagnosticsDnsDomains { get; }

    /// <summary>
    /// Sends a notification to a specific client on the appropriate hub (Steam, Epic, or Battle.net).
    /// </summary>
    protected async Task SendToClientAsync(string connectionId, string eventName, object? data = null)
    {
        switch (HubRoutingTarget)
        {
            case "epic":
                await _notifications.SendToEpicPrefillClientRawAsync(connectionId, eventName, data);
                break;
            case "battlenet":
                await _notifications.SendToBattleNetPrefillClientRawAsync(connectionId, eventName, data);
                break;
            case "riot":
                await _notifications.SendToRiotPrefillClientRawAsync(connectionId, eventName, data);
                break;
            case "xbox":
                await _notifications.SendToXboxPrefillClientRawAsync(connectionId, eventName, data);
                break;
            default:
                await _notifications.SendToPrefillClientRawAsync(connectionId, eventName, data);
                break;
        }
    }

    /// <summary>
    /// Runs a prefill cancel action and turns non-API failures into <see cref="DaemonCommandException"/>.
    /// </summary>
    internal static async Task RunCancelPrefillAsync(
        Func<Task> cancelAsync,
        string sessionId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            await cancelAsync();
        }
        catch (Exception ex) when (ex is not ApiException
            && (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            // A cancel failure from the daemon or its session state is a failed daemon request, not
            // the caller's own cancel or an unhandled server error.
            logger.LogWarning(ex, "Cancel-prefill failed for session {SessionId}", sessionId);
            throw new DaemonCommandException();
        }
    }

    /// <summary>
    /// The answer when the connection to the prefill container was lost or could not be made: a failed daemon request.
    /// The exception middleware would name the socket's own <see cref="IOException"/> a file system error.
    /// </summary>
    private DaemonCommandException DaemonConnectionLost(Exception ex, string sessionId)
    {
        _logger.LogWarning(ex, "The connection to the prefill daemon failed for session {SessionId}", sessionId);
        return new DaemonCommandException();
    }

    protected async Task<SessionAudience> GetAudienceAsync(DaemonSession session)
    {
        if (session.Audience is { } cached)
        {
            return cached;
        }

        try
        {
            SessionAudience audience = await _sessionService.GetAudienceAsync(session.UserId);
            session.Audience = audience;
            return audience;
        }
        catch (Exception ex)
        {
            // Fail closed on a database read failure so teardown never aborts and an owner session
            // is never broadcast to other account holders; leave Audience unset so a later
            // healthy lookup can still cache the real audience.
            _logger.LogWarning(ex, "Could not resolve audience for prefill session {SessionId}; restricting update to main admin", session.Id);
            return new SessionAudience(session.UserId, MainAdminOnly: true, OwnGroup: false);
        }
    }

    protected async Task NotifySessionAdminsAsync(DaemonSession session, string eventName, object? body = null)
    {
        SessionAudience audience = await GetAudienceAsync(session);
        await NotifySessionAdminsAsync(audience, session.IsPersistent, eventName, body);
    }

    protected Task NotifySessionAdminsAsync(SessionAudience audience, bool isPersistent, string eventName, object? body = null)
    {
        Task viewers = _notifications.NotifySessionAsync(eventName, body, audience with { OwnGroup = false });
        if (!isPersistent || audience.MainAdminOnly)
        {
            return viewers;
        }

        object? userBody = body is DaemonSessionDto dto ? dto.WithoutAccount() : body;
        return Task.WhenAll(viewers, _notifications.NotifyGroupAsync(DownloadHub.UserRoleGroup, eventName, userBody));
    }

    /// <summary>
    /// Sends a session event to that session's own subscribed connections and to the account holders'
    /// management pages. No other browser receives it: a session's events carry its sign-in challenges.
    /// A session update sends the session as it is when its turn to send comes, not the caller's copy, so the
    /// pages receive the updates in the order of the changes they carry.
    /// </summary>
    protected async Task NotifyHubAsync(DaemonSession session, string eventName, object body)
    {
        SessionAudience audience = await GetAudienceAsync(session);
        if (eventName != EventSessionUpdated)
        {
            await BroadcastToSubscribersAsync(session, eventName, body);
            await NotifySessionAdminsAsync(audience, session.IsPersistent, eventName, body);
            return;
        }
        await session.SessionUpdateSend.WaitAsync();
        try
        {
            long recoveringChanges;
            lock (session.PrefillLock)
            {
                body = DaemonSessionDto.FromSession(session);
                recoveringChanges = session.RecoveringChanges;
            }
            await BroadcastToSubscribersAsync(session, eventName, body);
            await NotifySessionAdminsAsync(audience, session.IsPersistent, eventName, body);
            // The recovery pass sends only what differs from the last session update the pages received, from
            // whichever path sent it. A change written while this update was on its way, even one changed back,
            // may be what a page that opened meanwhile read, so the update is not recorded and the next pass sends.
            DaemonSessionDto current;
            lock (session.PrefillLock)
                current = DaemonSessionDto.FromSession(session);
            var sent = JsonSerializer.Serialize(body);
            var unchanged = sent == JsonSerializer.Serialize(current);
            lock (session.PrefillLock)
                session.LastRecoveryUpdate = unchanged && session.RecoveringChanges == recoveringChanges ? sent : null;
        }
        finally { session.SessionUpdateSend.Release(); }
    }

    /// <summary>
    /// Fires an async callback in a fire-and-forget manner with error handling.
    /// </summary>
    protected void FireAndForgetAsync(Func<Task> callback, string callbackName)
    {
        _ = InvokeSafeAsync(callback, callbackName);
    }

    private async Task InvokeSafeAsync(Func<Task> callback, string callbackName)
    {
        try
        {
            await callback.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Background task {CallbackName} failed", callbackName);
        }
    }

    protected PrefillDaemonServiceBase(
        ILogger logger,
        ISignalRNotificationService notifications,
        IConfiguration configuration,
        IPathResolver pathResolver,
        IStateService stateService,
        PrefillSessionService sessionService,
        PrefillCacheService cacheService,
        IOptionsMonitor<PrefillNetworkOptions> networkOptions,
        ILancacheServerLocator locator,
        IPrefillContainerGatewayFactory containerGatewayFactory,
        IActivityRegistry? activityRegistry = null,
        IUnifiedOperationTracker? operationTracker = null,
        TimeProvider? cacheStatusClock = null,
        IServiceProvider? services = null)
    {
        _logger = logger;
        _notifications = notifications;
        _configuration = configuration;
        _pathResolver = pathResolver;
        _stateService = stateService;
        _sessionService = sessionService;
        _cacheService = cacheService;
        CacheStatusClock = cacheStatusClock ?? TimeProvider.System;
        _networkOptions = networkOptions;
        _locator = locator;
        _containerGateway = containerGatewayFactory.Create();
        _isRunningInContainer = bool.TryParse(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), out var inContainer) && inContainer;
        _activityRegistry = activityRegistry;
        _operationTracker = operationTracker;
        _services = services;
    }

    private string? _cachedHostDataPath;

    public void Dispose()
    {
        if (_disposed) return;

        _containerGateway.Dispose();
        _dockerStartWorkStop.Dispose();

        foreach (var session in _sessions.Values)
        {
            session.Client.Dispose();
            session.CancellationTokenSource.Dispose();
        }

        _disposed = true;
    }
}
