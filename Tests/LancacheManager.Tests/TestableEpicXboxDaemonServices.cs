using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

internal sealed record DaemonDeps(
    ISignalRNotificationService Notifications,
    IConfiguration Configuration,
    IPathResolver PathResolver,
    IStateService StateService,
    PrefillSessionService SessionService,
    PrefillCacheService CacheService,
    IOptionsMonitor<PrefillNetworkOptions> NetworkOptions,
    ILancacheServerLocator Locator,
    TimeProvider? CacheStatusClock = null,
    IUnifiedOperationTracker? OperationTracker = null);

// The Epic/Xbox mapping service is a game-catalog dependency the startup re-adopt path never touches
// (the fake reconnect client reports null live status, so no auth hooks that would use it ever fire;
// a scripted client's sign-in reaches Epic's owned-games hook, which logs its failure and goes on),
// so it is passed null here rather than standing up its heavy dependency graph.
internal sealed class TestEpicDaemon : EpicPrefillDaemonService
{
    private readonly IDaemonClient? _client;

    public TestEpicDaemon(DaemonDeps d, IPrefillContainerGateway g, IDaemonClient? client = null, ILogger<EpicPrefillDaemonService>? logger = null)
        : base(logger ?? NullLogger<EpicPrefillDaemonService>.Instance, d.Notifications, d.Configuration, d.PathResolver, d.StateService, d.SessionService, d.CacheService, null!, d.NetworkOptions, d.Locator, new SingleContainerGatewayFactory(g), operationTracker: d.OperationTracker)
    {
        _client = client;
    }

    protected override IDaemonClient CreateDaemonClient(bool useTcpMode, int? tcpHostPort, string socketPath, string socketSecret)
        => _client ?? new FakeReconnectDaemonClient();

    public void InjectSession(DaemonSession session) => _sessions[session.Id] = session;
}

internal sealed class TestXboxDaemon : XboxPrefillDaemonService
{
    private readonly IDaemonClient? _client;

    public TestXboxDaemon(DaemonDeps d, IPrefillContainerGateway g, IDaemonClient? client = null, ILogger<XboxPrefillDaemonService>? logger = null)
        : base(logger ?? NullLogger<XboxPrefillDaemonService>.Instance, d.Notifications, d.Configuration, d.PathResolver, d.StateService, d.SessionService, d.CacheService, null!, d.NetworkOptions, d.Locator, new SingleContainerGatewayFactory(g), operationTracker: d.OperationTracker, cacheStatusClock: d.CacheStatusClock)
    {
        _client = client;
    }

    protected override IDaemonClient CreateDaemonClient(bool useTcpMode, int? tcpHostPort, string socketPath, string socketSecret)
        => _client ?? new FakeReconnectDaemonClient();

    public void InjectSession(DaemonSession session) => _sessions[session.Id] = session;
}
