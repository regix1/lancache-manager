using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static LancacheManager.Tests.CacheScanGateHarness;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// Routes outside the Logs page read the log mount while the person waits: the system permissions and
/// config reads, every cache, game and eviction route that first checks the cache key scheme (which lists
/// the log files), and the cache clears that recheck folder permissions. On a stalled mount each of those
/// reads blocks. A route still answers within the time limit the Logs page routes keep, instead of waiting
/// as long as the mount does.
/// </summary>
/// <remarks>
/// The mount stalls in three ways, each with its own datasource folders: a listing of the datasource
/// already stuck on the mount holds the listing's lock, so the route's own listing waits behind it; the
/// write check on the logs folder never answers; and, with the only datasource turned off, the write check
/// on the logs folder of the default paths never answers. The folder check of a datasource's own logs
/// folder (<c>Directory.Exists</c>) reads the file system directly, so no stall reaches it here. Every route is sent once into each, all at the same
/// time, and each must have answered 15 s after it was sent while the mount is still stalled.
/// </remarks>
public sealed class StalledLogMountRouteTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    private static readonly string[] MountReads =
    [
        "DenyIfKeyDependentUnavailable",
        "EnsureDirectoriesWritable",
        "CheckAllCanMapLogicalObjects",
        "GetAllCapabilities",
        "GetCapabilities",
        "RefreshPermissions",
        "RefreshLogSources",
        "GetDatasourceInfos",
        "IsLogsWritable",
        "IsDirectoryWritable"
    ];

    /// <summary>The shared count start every count route returns; each of those routes is in the list.</summary>
    private const string CountStart = "StartCacheFileCountAsync";

    /// <summary>Runs inside <c>Task.Run</c> after the removal route has answered, never while a request waits.</summary>
    private const string CorruptionRemovalWorker = "RunCorruptionRemovalCoreAsync";

    private static readonly Regex MethodDeclaration = new(
        @"^\s*(?:public|private|internal|protected)\b[^=;]*?\b(\w+)\s*(?:<[^>]*>)?\(",
        RegexOptions.Compiled);

    private static readonly Regex MountRead = new(
        @"\b(" + string.Join("|", MountReads) + @")\(",
        RegexOptions.Compiled);

    private sealed record Route(string Name, Func<StalledMountScene, object> Send);

    private static readonly Route[] Routes =
    [
        new(nameof(CacheController.ClearAllCacheAsync), s => s.Cache().ClearAllCacheAsync(CancellationToken.None)),
        new(nameof(CacheController.ClearDatasourceCacheAsync), s => s.Cache().ClearDatasourceCacheAsync(StalledMountScene.DatasourceName, CancellationToken.None)),
        new(nameof(CacheController.StartCorruptionDetectionAsync), s => s.Cache().StartCorruptionDetectionAsync(cancellationToken: CancellationToken.None)),
        new(nameof(CacheController.RemoveCorruptedChunksAsync), s => s.Cache().RemoveCorruptedChunksAsync("steam", CancellationToken.None, Guid.NewGuid())),
        new(nameof(CacheController.RemoveAllCorruptedChunksAsync), s => s.Cache().RemoveAllCorruptedChunksAsync(CancellationToken.None, Guid.NewGuid())),
        new(nameof(CacheController.ClearServiceCacheAsync), s => s.Cache().ClearServiceCacheAsync("steam", CancellationToken.None, CacheRemovalScope.CacheFiles)),
        new(nameof(CacheController.StartServiceCacheFileCountAsync), s => s.Cache().StartServiceCacheFileCountAsync("steam", CancellationToken.None)),
        new(nameof(CacheController.StartGameCacheFileCountAsync), s => s.Cache().StartGameCacheFileCountAsync(10, CancellationToken.None)),
        new(nameof(CacheController.StartEpicGameCacheFileCountAsync), s => s.Cache().StartEpicGameCacheFileCountAsync("game", CancellationToken.None, "epic-app")),
        new(nameof(CacheController.StartNamedGameCacheFileCountAsync), s => s.Cache().StartNamedGameCacheFileCountAsync("blizzard", "game", CancellationToken.None, "game-key")),
        new(nameof(CacheController.StartUnmappedCacheFileCountAsync), s => s.Cache().StartUnmappedCacheFileCountAsync(CancellationToken.None)),
        new(nameof(CacheController.RemoveUnmappedFilesAsync), s => s.Cache().RemoveUnmappedFilesAsync(1, 1, CancellationToken.None, CacheRemovalScope.CacheFiles)),
        new(nameof(CacheController.RemoveAllEvictedAsync), s => s.Cache().RemoveAllEvictedAsync(CancellationToken.None)),
        new(nameof(CacheController.RemoveEvictedForEntityAsync), s => s.Cache().RemoveEvictedForEntityAsync("service", "steam", CancellationToken.None)),
        new(nameof(CacheController.RemoveEvictedForNamedGameAsync), s => s.Cache().RemoveEvictedForNamedGameAsync("blizzard", "game", CancellationToken.None, "game-key")),
        new(nameof(GamesController.RemoveGameFromCacheAsync), s => s.Games().RemoveGameFromCacheAsync(10, CancellationToken.None, CacheRemovalScope.CacheFiles)),
        new(nameof(GamesController.RemoveEpicGameFromCacheAsync), s => s.Games().RemoveEpicGameFromCacheAsync("game", CancellationToken.None, CacheRemovalScope.CacheFiles, "epic-app")),
        new(nameof(GamesController.RemoveNamedGameFromCacheAsync), s => s.Games().RemoveNamedGameFromCacheAsync("blizzard", "game", CancellationToken.None, CacheRemovalScope.CacheFiles, "game-key")),
        new(nameof(GamesController.DetectGamesAsync), s => s.Games().DetectGamesAsync(false, CancellationToken.None)),
        new(nameof(StatsController.UpdateEvictionSettingsAsync), s => s.Stats().UpdateEvictionSettingsAsync(
            new UpdateEvictionSettingsRequest { EvictedDataMode = EvictedDataMode.Remove.ToWireString() })),
        new(nameof(StatsController.ReconcileAsync), s => s.Stats().ReconcileAsync(CancellationToken.None)),
        new(nameof(StatsController.GetExcludedClients), s => s.Stats().GetExcludedClients(CancellationToken.None)),
        new(nameof(SystemController.GetConfigAsync), s => s.System().GetConfigAsync()),
        new(nameof(SystemController.GetPermissions), s => s.System().GetPermissions())
    ];

    [Fact]
    public async Task EveryRouteThatReadsTheLogMountAnswersWhileTheMountStaysStalledAsync()
    {
        var listed = Routes.Select(route => route.Name).ToHashSet(StringComparer.Ordinal);
        var readers = FindMountReaders();
        Assert.True(readers.Count > 0, "no controller method that reads the log mount was found, so this check reads nothing");
        var unlisted = readers
            .Where(reader => !listed.Contains(reader.Method) && reader.Method is not CountStart and not CorruptionRemovalWorker)
            .Select(reader => $"{reader.Site} ({reader.Method})")
            .ToList();
        Assert.True(
            unlisted.Count == 0,
            "these controller methods read the log mount but are not sent here:\n" + string.Join("\n", unlisted));

        ThreadPool.GetMinThreads(out var workers, out var completions);
        // Every unanswered route holds a pool thread on the stalled mount; the answers must not queue behind them.
        ThreadPool.SetMinThreads(Math.Max(workers, 256), completions);
        using var listingStuck = new StalledMountScene(datasourceOn: true);
        using var writeCheckStuck = new StalledMountScene(datasourceOn: true);
        using var datasourceOff = new StalledMountScene(datasourceOn: false);
        var scenes = new (string Stall, StalledMountScene Scene)[]
        {
            ("a listing of the datasource is stuck on the mount", listingStuck),
            ("the write check on the logs folder never answers", writeCheckStuck),
            ("the only datasource is turned off and the write check on the logs folder never answers", datasourceOff)
        };
        var sent = new List<(string Stall, string Route, Task Answer)>();
        try
        {
            listingStuck.HoldListing();
            foreach (var (_, scene) in scenes)
            {
                scene.StallWriteChecks();
            }

            var clock = Stopwatch.StartNew();
            foreach (var (stall, scene) in scenes)
            {
                foreach (var route in Routes)
                {
                    sent.Add((stall, route.Name, Task.Run(async () =>
                    {
                        var answer = route.Send(scene);
                        if (answer is Task pending)
                        {
                            await pending;
                        }
                    })));
                }
            }

            var left = AnswerWindow - clock.Elapsed;
            await Task.WhenAny(Task.WhenAll(sent.Select(entry => entry.Answer)), Task.Delay(left > TimeSpan.Zero ? left : TimeSpan.Zero));
            var waiting = sent
                .Where(entry => !entry.Answer.IsCompleted)
                .Select(entry => $"{entry.Route} while {entry.Stall}")
                .ToList();

            Assert.True(
                waiting.Count == 0,
                $"{waiting.Count} route(s) were still waiting on the stalled log mount 15 s after they were sent, so the"
                + " page waits as long as the mount does:\n" + string.Join("\n", waiting));
        }
        finally
        {
            foreach (var (_, scene) in scenes)
            {
                scene.MountAnswers();
            }

            await Task.WhenAny(Task.WhenAll(sent.Select(entry => entry.Answer)), Task.Delay(TimeSpan.FromSeconds(30)));
            ThreadPool.SetMinThreads(workers, completions);
        }
    }

    /// <summary>
    /// A listing of <paramref name="datasource"/> stuck on the mount: a thread takes the listing's lock and
    /// keeps it until <paramref name="mountAnswers"/> is set, so every other listing of that datasource
    /// waits behind it. Returns once the lock is held, with the thread that holds it.
    /// </summary>
    internal static Thread HoldRefreshLock(ResolvedDatasource datasource, ManualResetEventSlim mountAnswers)
    {
        var listingLock = typeof(ResolvedDatasource)
            .GetField("_refreshLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(datasource)!;
        using var stuck = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            lock (listingLock)
            {
                stuck.Set();
                mountAnswers.Wait();
            }
        })
        { IsBackground = true };
        holder.Start();
        stuck.Wait();
        return holder;
    }

    private static List<(string Site, string Method)> FindMountReaders()
    {
        var controllers = Path.Combine(EndpointAuthorizationHost.FindRepositoryRoot(), "Api", "LancacheManager", "Controllers");
        var readers = new List<(string Site, string Method)>();
        foreach (var file in Directory.EnumerateFiles(controllers, "*.cs", SearchOption.AllDirectories))
        {
            // LogsController's own reads have their test in StalledLogMountActionTests; CacheRouteGuards
            // declares the guards, and every caller of them is read here.
            var name = Path.GetFileName(file);
            if (name is "LogsController.cs" or "CacheRouteGuards.cs")
            {
                continue;
            }

            var lines = File.ReadAllLines(file);
            var method = string.Empty;
            for (var index = 0; index < lines.Length; index++)
            {
                var declared = MethodDeclaration.Match(lines[index]);
                if (declared.Success)
                {
                    method = declared.Groups[1].Value;
                }

                if (lines[index].TrimStart().StartsWith("//", StringComparison.Ordinal) || !MountRead.IsMatch(lines[index]))
                {
                    continue;
                }

                readers.Add(($"{Path.GetRelativePath(controllers, file)}:{index + 1}", method));
            }
        }

        return readers;
    }

    internal sealed class StalledMountScene : IDisposable
    {
        public const string DatasourceName = "alpha";

        private readonly string _root = Path.Combine(Path.GetTempPath(), $"lm-stalled-mount-{Guid.NewGuid():N}");
        private readonly string _logsPath;
        private readonly IConfiguration _configuration;
        private readonly IPathResolver _paths;
        private readonly DatasourceService _datasources;
        private readonly DatasourceCapabilityService _capabilities;
        private readonly StateService _state;
        private readonly ManualResetEventSlim _mountAnswers = new();
        private Thread? _stuckListing;
        private volatile bool _writeChecksStall;

        public StalledMountScene(bool datasourceOn)
        {
            _logsPath = Path.Combine(_root, "logs");
            var cachePath = Path.Combine(_root, "alpha-cache");
            Directory.CreateDirectory(_logsPath);
            Directory.CreateDirectory(cachePath);
            File.WriteAllText(Path.Combine(_logsPath, "access.log"), "line\n");

            // With no datasource configured at all the service loads a default one from the legacy paths,
            // so the folders of the default paths are read only when the one datasource is turned off.
            _configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["NginxLogRotation:Enabled"] = "false",
                    ["LanCache:DataSources:0:Name"] = DatasourceName,
                    ["LanCache:DataSources:0:CachePath"] = cachePath,
                    ["LanCache:DataSources:0:LogPath"] = _logsPath,
                    ["LanCache:DataSources:0:Enabled"] = datasourceOn ? "true" : "false"
                })
                .Build();
            var folders = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)folders).Root = _root;
            _paths = CreateProxy<IPathResolver>((method, args) =>
            {
                if (method.Name == nameof(IPathResolver.GetLogsDirectory))
                {
                    return _logsPath;
                }

                var logsWriteCheck = method.Name == nameof(IPathResolver.IsLogsWritable)
                    || (method.Name == nameof(IPathResolver.IsDirectoryWritable)
                        && args?[0] is string folder
                        && folder.StartsWith(_logsPath, StringComparison.Ordinal));
                if (logsWriteCheck && _writeChecksStall)
                {
                    _mountAnswers.Wait();
                }

                return method.Invoke(folders, args);
            });
            _datasources = new DatasourceService(_configuration, _paths, NullLogger<DatasourceService>.Instance);
            _capabilities = new DatasourceCapabilityService(_datasources);
            _state = CreateStateService(_root);
        }

        public ResolvedDatasource Datasource => _datasources.GetDatasource(DatasourceName)!;

        public void StallWriteChecks() => _writeChecksStall = true;

        public void HoldListing() =>
            _stuckListing = HoldRefreshLock(_datasources.GetDatasource(DatasourceName)!, _mountAnswers);

        public void MountAnswers()
        {
            _mountAnswers.Set();
            _stuckListing?.Join();
        }

        public CacheController Cache() => new(
            cacheService: null!,
            cacheClearingService: null!,
            corruptionDetectionService: null!,
            logger: NullLogger<CacheController>.Instance,
            pathResolver: _paths,
            notifications: null!,
            rustProcessHelper: null!,
            nginxLogRotationService: null!,
            operationTracker: null!,
            datasourceService: _datasources,
            dbContextFactory: null!,
            reconciliationService: null!,
            conflictChecker: null!,
            operationQueue: null!,
            capabilityService: _capabilities,
            cacheScanGate: Idle(),
            cacheSizeScan: null!,
            operationStateService: null!,
            stateService: null!,
            services: null!)
        {
            ControllerContext = InstallSettingPushOrderTests.Caller(InstallSettingPushOrderTests.Admin(), services: null)
        };

        public GamesController Games() => new(
            gameCacheDetectionService: null!,
            gameDetectionService: null!,
            cacheManagementService: null!,
            notifications: null!,
            logger: NullLogger<GamesController>.Instance,
            pathResolver: _paths,
            operationTracker: null!,
            operationQueue: null!,
            capabilityService: _capabilities,
            cacheScanGate: Idle(),
            services: null!)
        {
            ControllerContext = InstallSettingPushOrderTests.Caller(InstallSettingPushOrderTests.Admin(), services: null)
        };

        public StatsController Stats() => new(
            context: null!,
            clientGroupsRepository: null!,
            _state,
            Options.Create(new ApiOptions()),
            notifications: null!,
            reconciliationService: null!,
            operationTracker: null!,
            operationQueue: null!,
            _capabilities,
            clientHostnameService: null!,
            eventsService: null!,
            (RustSpeedTrackerService)RuntimeHelpers.GetUninitializedObject(typeof(RustSpeedTrackerService)),
            operationStateService: null!)
        {
            ControllerContext = InstallSettingPushOrderTests.Caller(InstallSettingPushOrderTests.Admin(), services: null)
        };

        public SystemController System()
        {
            var nginx = new NginxLogRotationService(
                NullLogger<NginxLogRotationService>.Instance,
                _configuration,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                _paths);
            var clearing = new CacheClearingService(
                NullLogger<CacheClearingService>.Instance,
                notifications: null!,
                _configuration,
                _paths,
                _state,
                rustProcessHelper: null!,
                _datasources,
                operationTracker: null!,
                _capabilities,
                operationStateService: null!,
                conflictChecker: null!);
            var cacheManagement = new CacheManagementService(
                _configuration,
                NullLogger<CacheManagementService>.Instance,
                _paths,
                rustProcessHelper: null!,
                nginx,
                _datasources,
                _state,
                dbContextFactory: null!,
                gameCacheDetectionService: null!,
                operationTracker: null!,
                notifications: null!,
                envFileReader: null!,
                conflictChecker: null!,
                _capabilities,
                Idle(),
                operationStateService: null!,
                logProcessor: null!);
            return new SystemController(
                _state,
                _configuration,
                NullLogger<SystemController>.Instance,
                _paths,
                clearing,
                steamKit2Service: null!,
                _datasources,
                notifications: null!,
                userPreferencesService: null!,
                _capabilities,
                nginx,
                cacheManagement,
                dbContextFactory: null!,
                claimWindow: null!)
            {
                ControllerContext = InstallSettingPushOrderTests.Caller(InstallSettingPushOrderTests.Admin(), services: null)
            };
        }

        public void Dispose()
        {
            MountAnswers();
            _mountAnswers.Dispose();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }
}
