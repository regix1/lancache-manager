using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

internal class TestableSteamDaemonService : SteamDaemonService
{
    public TestableSteamDaemonService(
        Microsoft.Extensions.Logging.ILogger<SteamDaemonService> logger,
        ISignalRNotificationService notifications,
        IConfiguration configuration,
        IPathResolver pathResolver,
        IStateService stateService,
        PrefillSessionService sessionService,
        PrefillCacheService cacheService,
        IOptionsMonitor<PrefillNetworkOptions> networkOptions,
        TimeProvider? cacheStatusClock = null,
        IUnifiedOperationTracker? operationTracker = null)
        : base(logger, notifications, configuration, pathResolver, stateService, sessionService, cacheService, networkOptions, new TestLancacheServerLocator(), new UnavailableContainerGatewayFactory(), operationTracker: operationTracker, cacheStatusClock: cacheStatusClock)
    {
        Notifications = notifications;
    }

    /// <summary>The notification service the daemon was built with, so a test reads what it recorded.</summary>
    public ISignalRNotificationService Notifications { get; }

    public void InjectSession(DaemonSession session) => _sessions[session.Id] = session;

    /// <summary>Delivers a daemon's credential challenge for <paramref name="session"/>, as its socket client does.</summary>
    public Task InvokeOnCredentialChallengeAsync(DaemonSession session, CredentialChallenge challenge)
        => OnCredentialChallengeAsync(session, challenge);

    public Task InvokeNotifyAuthStateChangeAsync(DaemonSession session) => NotifyAuthStateChangeAsync(session);

    public Task<CredentialChallenge?> InvokeFailLoginFastAsync(DaemonSession session, string sessionId, string failureMessage)
        => FailLoginFastAsync(session, sessionId, failureMessage);

    public Func<List<string>, DateTimeOffset, CancellationToken, Task<CacheStatusResult>>? CacheStatus { get; set; }
    public DateTimeOffset? CacheStatusExpiresAtUtc { get; private set; }
    public CancellationToken CacheStatusToken { get; private set; }

    public override Task<CacheStatusResult> GetCacheStatusAsync(
        string sessionId,
        List<string> appIds,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        CacheStatusExpiresAtUtc = expiresAtUtc;
        CacheStatusToken = cancellationToken;
        return CacheStatus is null
            ? base.GetCacheStatusAsync(sessionId, appIds, expiresAtUtc, cancellationToken)
            : CacheStatus(appIds, expiresAtUtc, cancellationToken);
    }

    public int RunDownloadedCalls { get; private set; }
    public Func<Task>? RunDownloaded { get; set; }

    protected override Task OnRunDownloadedAsync()
    {
        RunDownloadedCalls++;
        return RunDownloaded?.Invoke() ?? Task.CompletedTask;
    }

    internal static (TestableSteamDaemonService Daemon, DaemonSession Session) CreateSessionWithClient(
        IDaemonClient client, bool isPersistent = true, ILogger<SteamDaemonService>? logger = null,
        ISignalRNotificationService? notifications = null,
        IDbContextFactory<AppDbContext>? contexts = null,
        TimeProvider? cacheStatusClock = null,
        IUnifiedOperationTracker? operationTracker = null)
    {
        if (contexts is null)
        {
            DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"persistent_session_{Guid.NewGuid():N}")
                .Options;
            contexts = new TestDbContextFactory(dbOptions);
        }
        var sessionService = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        var cacheService = new PrefillCacheService(contexts, NullLogger<PrefillCacheService>.Instance);
        ISignalRNotificationService resolvedNotifications = notifications ?? DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        IConfiguration configuration = new ConfigurationBuilder().Build();
        IPathResolver pathResolver = DispatchProxy.Create<IPathResolver, NullReturningProxy>();
        IStateService stateService = DispatchProxy.Create<IStateService, NullReturningProxy>();
        var networkOptions = new StaticOptionsMonitor<PrefillNetworkOptions>(new PrefillNetworkOptions());

        var daemon = new TestableSteamDaemonService(
            logger ?? NullLogger<SteamDaemonService>.Instance, resolvedNotifications, configuration, pathResolver,
            stateService, sessionService, cacheService, networkOptions, cacheStatusClock, operationTracker);

        var session = new DaemonSession
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            UserId = ScheduledPrefillConstants.DeriveSystemUserId(),
            Status = DaemonSessionStatus.Active,
            IsPersistent = isPersistent,
            AuthState = DaemonAuthState.NotAuthenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(30),
            Client = client
        };
        daemon.InjectSession(session);

        return (daemon, session);
    }

    public Task<CacheStatusResult> GetStringStatusAsync(
        string sessionId,
        List<string> appIds,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
        => GetStringAppCacheStatusAsync(sessionId, appIds, expiresAtUtc, cancellationToken);
}
