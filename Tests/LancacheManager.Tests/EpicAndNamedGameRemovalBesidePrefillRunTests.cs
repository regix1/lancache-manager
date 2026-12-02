using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An Epic or named (Battle.net) game removal deletes that platform's prefill "Cached" records of the game when it
/// ends, so it must not run beside a prefill run of the same platform: the run would record the game afterwards for
/// files the removal deleted, and the next prefill would skip it. A removal asked for while such a run runs waits for
/// the run (the queue parks it on the game's scope), and a prefill Start of that platform is refused while such a
/// removal runs. The Steam member of the rule is RemovalBesideSteamPrefillRunTests; these cases drive the Epic and
/// Battle.net daemons, holding one run that has not ended, through the shipped Games routes and PrefillAsync.
/// </summary>
public sealed class EpicAndNamedGameRemovalBesidePrefillRunTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-game-removal-beside-prefill-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(PrefillPlatform.Epic)]
    [InlineData(PrefillPlatform.BattleNet)]
    public async Task AGameRemovalAskedForDuringAPrefillRunOfItsPlatformWaitsForTheRunAsync(PrefillPlatform platform)
    {
        var daemon = DaemonWithRunningRun(platform, tracker: null);
        var services = new ServiceCollection();
        if (daemon is EpicPrefillDaemonService epic) services.AddSingleton(epic);
        if (daemon is BattleNetDaemonService battleNet) services.AddSingleton(battleNet);
        var controller = CreateGamesController(services.BuildServiceProvider());

        var expectedScope = platform == PrefillPlatform.Epic
            ? ConflictScope.EpicGame("cat-fortnite")
            : ConflictScope.NamedGame("blizzard", "fenris");
        var outcome = await Record.ExceptionAsync(() => platform == PrefillPlatform.Epic
            ? controller.RemoveEpicGameFromCacheAsync("Fortnite", CancellationToken.None, CacheRemovalScope.CacheFiles,
                epicAppId: "cat-fortnite")
            : controller.RemoveNamedGameFromCacheAsync("blizzard", "Diablo IV", CancellationToken.None,
                CacheRemovalScope.CacheFiles, gameKey: "fenris"));

        Assert.True(outcome is OperationBlockedException blocked && blocked.Scope == expectedScope
                && blocked.Conflict.StageKey == "errors.conflict.overlappingEntity",
            $"{platform}: a game removal asked for while a prefill run of its platform ran was not parked on its own "
            + $"scope (exception: {outcome?.GetType().Name}), so the run can record the game after the removal "
            + "deleted its files");
    }

    [Theory]
    [InlineData(PrefillPlatform.Epic)]
    [InlineData(PrefillPlatform.BattleNet)]
    public async Task APrefillStartIsRefusedWhileAGameRemovalOfItsPlatformRunsAsync(PrefillPlatform platform)
    {
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        tracker.RegisterOperation(OperationType.GameRemoval, "Game Removal", new CancellationTokenSource(),
            metadata: platform == PrefillPlatform.Epic
                ? new RemovalMetrics { EntityKey = "cat-fortnite", EntityKind = "epic", Service = "epicgames", EpicAppId = "cat-fortnite" }
                : new RemovalMetrics { EntityKey = "blizzard:fenris", EntityKind = "named", Service = "blizzard", GameKey = "fenris" });
        var daemon = DaemonWithRunningRun(platform, tracker);
        var sessionId = daemon.GetAllSessions().Single().Id;

        var outcome = await Record.ExceptionAsync(() => daemon.PrefillAsync(sessionId, force: true, appIds: ["other-game"]));

        Assert.True(outcome is ConflictException { StageKey: "errors.conflict.overlappingEntity" },
            $"{platform}: a prefill Start went past the gate while a game removal of its platform ran "
            + $"(exception: {outcome?.GetType().Name} {outcome?.Message}), so the run can record a game after the "
            + "removal deleted its files");
    }

    /// <summary>
    /// The platform's daemon with one live session whose run has not ended. Built without its constructor: the
    /// steps under test read only the session list, the run's end flag and the operation tracker.
    /// </summary>
    private static PrefillDaemonServiceBase DaemonWithRunningRun(PrefillPlatform platform, IUnifiedOperationTracker? tracker)
    {
        var daemon = (PrefillDaemonServiceBase)RuntimeHelpers.GetUninitializedObject(
            platform == PrefillPlatform.Epic ? typeof(EpicPrefillDaemonService) : typeof(BattleNetDaemonService));
        var instanceId = Guid.NewGuid().ToString();
        var session = new DaemonSession
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            UserId = Guid.NewGuid(),
            Status = DaemonSessionStatus.Active,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            Capabilities = RunClient.Capabilities(instanceId)
        };
        var runId = Guid.NewGuid();
        session.Runs[runId] = new DaemonRun
        {
            PrefillRunId = runId,
            SessionId = session.Id,
            DaemonInstanceId = instanceId,
            Options = new DaemonRunOptions(),
            Snapshot = new DaemonRunSnapshot { OperationId = runId.ToString(), DaemonInstanceId = instanceId }
        };
        var sessions = new ConcurrentDictionary<string, DaemonSession>();
        sessions[session.Id] = session;
        PrefillRunTests.SetField(daemon, "_sessions", sessions);
        PrefillRunTests.SetField(daemon, "_terminationSync", new object());
        // A removal's check counts the runs of sessions being stopped too, so it reads their list.
        var terminations = typeof(PrefillDaemonServiceBase)
            .GetField("_terminations", BindingFlags.Instance | BindingFlags.NonPublic)!;
        terminations.SetValue(daemon, Activator.CreateInstance(terminations.FieldType));
        // A Start reads the stored download mode before its checks.
        PrefillRunTests.SetField(daemon, "_stateService", DispatchProxy.Create<IStateService, NullReturningProxy>());
        if (tracker is not null) PrefillRunTests.SetField(daemon, "_operationTracker", tracker);
        return daemon;
    }

    /// <summary>The Games controller over one writable datasource, starting each removal at once.</summary>
    private GamesController CreateGamesController(IServiceProvider services)
    {
        var cachePath = Path.Combine(_root, "cache");
        var logPath = Path.Combine(_root, "logs");
        Directory.CreateDirectory(cachePath);
        Directory.CreateDirectory(logPath);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = cachePath,
                ["LanCache:DataSources:0:LogPath"] = logPath,
                ["LanCache:DataSources:0:Enabled"] = "true",
                ["LanCache:DataSources:0:SchemeOverride"] = DatasourceSchemeOverrideValues.Monolithic
            })
            .Build();
        var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)paths).Root = _root;
        var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
        return new GamesController(
            gameCacheDetectionService: null!,
            gameDetectionService: null!,
            cacheManagementService: null!,
            notifications: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            logger: NullLogger<GamesController>.Instance,
            pathResolver: paths,
            operationTracker: new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance),
            operationQueue: DispatchProxy.Create<IOperationWaitlist, StartsAtOnce>(),
            capabilityService: new DatasourceCapabilityService(datasources),
            cacheScanGate: CacheScanGateHarness.Idle(),
            services: services);
    }
}
