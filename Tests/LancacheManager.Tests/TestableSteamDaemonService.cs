using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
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

    public Task<CacheStatusResult> GetStringStatusAsync(
        string sessionId,
        List<string> appIds,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
        => GetStringAppCacheStatusAsync(sessionId, appIds, expiresAtUtc, cancellationToken);
}
