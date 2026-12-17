using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// A cache mount that stops answering holds every check of its folder for as long as it stays stalled. Each check of
/// the cache folder a request or a background run makes must end within the mount's answer limit with the cache
/// mount's own reason, never wait as long as the mount does and never name the log mount instead.
/// </summary>
public sealed partial class StalledCacheMountProbeTests
{
    private const string CacheMountNotAnswering = "errors.cache.mountNotAnswering";

    /// <summary>One mount answer limit for the stalled check, with room for the run around it.</summary>
    private static readonly TimeSpan AnswerWindow = LogMount.AnswerLimit + TimeSpan.FromSeconds(15);

    /// <summary>How long the page waits for the permissions route before it shows a timeout (useDirectoryPermissions.ts:40).</summary>
    private static readonly TimeSpan PagePermissionsLimit = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task EveryCacheFolderCheckOnAStalledCacheMountEndsWithTheCacheMountReasonAsync()
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync();
        await using ForceStoppedOwnerHost host = await ForceStoppedOwnerHost.CreateAsync();
        await using (AppDbContext db = await harness.Contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Service = "riot",
                Url = "/channels/public/riot.bundle",
                ClientIp = "10.0.0.1",
                Timestamp = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            if (launch.ArgumentList.Contains("--count-only"))
            {
                WriteCountOutput(launch, 1);
            }
            else
            {
                WriteRemovalOutput(launch, 1);
            }
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        ResolvedDatasource datasource = Assert.Single(harness.Datasources.GetDatasources());
        var countPaths = (CountRunHarness.CountPathResolver)(object)harness.Paths;
        IPathResolver folders = countPaths.Inner;
        Directory.CreateDirectory(folders.GetCacheDirectory());
        var routeChecks = new HeldWriteChecks(folders, folders.GetCacheDirectory(), datasource.CachePath);
        countPaths.Inner = routeChecks.Paths;
        var games = new GamesController(
            harness.Detection,
            gameDetectionService: null!,
            harness.Service,
            harness.Notifications,
            NullLogger<GamesController>.Instance,
            harness.Paths,
            harness.Tracker,
            harness.Queue,
            harness.Capability,
            harness.Gate,
            new ServiceCollection().BuildServiceProvider());

        // The permission monitor reads its own folders, so each of its runs counts the checks of the cache folder
        // from its own first one.
        string monitorRoot = Path.Combine(Path.GetTempPath(), "lm-stalled-cache-monitor-" + Guid.NewGuid().ToString("N"));
        StateService monitorState = StateTestMethods.CreateStateService(monitorRoot);
        monitorState.SetSetupCompleted(true);
        IConfiguration monitorConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = datasource.Name,
                ["LanCache:DataSources:0:CachePath"] = datasource.CachePath,
                ["LanCache:DataSources:0:LogPath"] = datasource.LogPath,
                ["LanCache:DataSources:0:Enabled"] = "true"
            })
            .Build();
        StalledLogMountBackgroundReadsTests.MonitorRuns MonitorOver(HeldWriteChecks checks) => new(
            monitorConfiguration,
            checks.Paths,
            new DatasourceService(monitorConfiguration, checks.Paths, NullLogger<DatasourceService>.Instance),
            harness.Notifications,
            monitorState);
        var startupChecks = new HeldWriteChecks(folders, datasource.CachePath);
        var runChecks = new HeldWriteChecks(folders, datasource.CachePath);
        StalledLogMountBackgroundReadsTests.MonitorRuns startupMonitor = MonitorOver(startupChecks);
        StalledLogMountBackgroundReadsTests.MonitorRuns runMonitor = MonitorOver(runChecks);

        // The background clear reads the folders of the host's datasource through its own resolver.
        IPathResolver hostFolders = host.Services.GetRequiredService<IPathResolver>();
        ResolvedDatasource hostDatasource = Assert.Single(host.Services.GetRequiredService<DatasourceService>().GetDatasources());
        var clearChecks = new HeldWriteChecks(hostFolders, hostDatasource.CachePath);
        var clearDatasources = new DatasourceService(
            host.Services.GetRequiredService<IConfiguration>(), clearChecks.Paths, NullLogger<DatasourceService>.Instance);
        CacheClearingService clearing = host.Create<CacheClearingService>(clearChecks.Paths, clearDatasources);

        var members = new (string Site, string Name, HeldWriteChecks Checks, int HeldFrom, Func<Task<string?>> Run)[]
        {
            ("CacheController", "DELETE /api/cache/services/{name}", routeChecks, 1, () => CacheReasonMissingAsync(
                () => harness.Controller.ClearServiceCacheAsync("steam", CacheRemovalScope.CacheFiles))),
            ("CacheController", "DELETE /api/cache/unmapped", routeChecks, 1, () => CacheReasonMissingAsync(
                () => harness.Controller.RemoveUnmappedFilesAsync(1, 1, CacheRemovalScope.CacheFiles))),
            ("CacheController", "DELETE /api/cache/evicted", routeChecks, 1, () => CacheReasonMissingAsync(
                () => harness.Controller.RemoveAllEvictedAsync())),
            ("CacheController", "DELETE /api/cache/evicted/{scope}", routeChecks, 1, () => CacheReasonMissingAsync(
                () => harness.Controller.RemoveEvictedForEntityAsync("service", "steam"))),
            ("CacheController", "DELETE /api/cache/evicted/named/{service}/{gameName}", routeChecks, 1, () => CacheReasonMissingAsync(
                () => harness.Controller.RemoveEvictedForNamedGameAsync("riot", "Valorant", "valorant"))),
            ("CacheController", "DELETE /api/cache", routeChecks, 1, () => CacheReasonMissingAsync(
                () => harness.Controller.ClearAllCacheAsync())),
            ("CacheController", "DELETE /api/cache/datasources/{name}", routeChecks, 1, () => CacheReasonMissingAsync(
                () => harness.Controller.ClearDatasourceCacheAsync(datasource.Name))),
            ("GamesController", "DELETE /api/games/{appId}", routeChecks, 1, () => CacheReasonMissingAsync(
                () => games.RemoveGameFromCacheAsync(730, CacheRemovalScope.CacheFiles))),
            ("GamesController", "DELETE /api/games/epic/{gameName}", routeChecks, 1, () => CacheReasonMissingAsync(
                () => games.RemoveEpicGameFromCacheAsync("Fortnite", CacheRemovalScope.CacheFiles, "fn"))),
            ("GamesController", "DELETE /api/games/named/{service}/{gameName}", routeChecks, 1, () => CacheReasonMissingAsync(
                () => games.RemoveNamedGameFromCacheAsync("riot", "Valorant", CacheRemovalScope.CacheFiles, "valorant"))),
            ("CacheManagementService.Removal", "the removal's permission refresh", routeChecks, 1, () => CacheReasonMissingAsync(
                () => harness.Service.RemoveNamedGameFromCacheAsync("riot", "Valorant", "valorant", null, Guid.NewGuid()))),
            ("DirectoryPermissionMonitorService", "the permission monitor's startup check", startupChecks, 1, () => CacheReasonMissingAsync(
                startupMonitor.RunStartupAsync)),
            ("DirectoryPermissionMonitorService", "the permission monitor's run check", runChecks, 1, () => CacheReasonMissingAsync(
                runMonitor.RunAsync)),
            ("CacheClearingService", "the background cache clear", clearChecks, 1, () => ClearNamesTheCacheMountAsync(
                host, clearing, hostDatasource))
        };
        Assert.NotEmpty(members);

        List<string> found = PushOrderSenderCoverageTests.ApiFilesMatching(CacheProbeCall())
            .Where(site => site is not ("DatasourceService" or "CacheRouteGuards"))
            .ToList();
        Assert.NotEmpty(found);
        string[] notDriven = found.Except(members.Select(member => member.Site), StringComparer.Ordinal).ToArray();
        Assert.True(
            notDriven.Length == 0,
            $"these files check the cache folder with no member here to stall them: {string.Join(", ", notDriven)}");

        for (int index = 0; index < members.Length; index++)
        {
            members[index].Checks.HoldFrom(members[index].HeldFrom);
        }

        // Each member starts on its own thread, since a check with no limit holds the thread that asks it.
        Task<string?>[] runs = members
            .Select(member => Task.Factory.StartNew(
                member.Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap())
            .ToArray();
        try
        {
            await Task.WhenAny(Task.WhenAll(runs), Task.Delay(AnswerWindow));
            var problems = new List<string>();
            for (int index = 0; index < members.Length; index++)
            {
                string? problem = runs[index].IsCompletedSuccessfully
                    ? await runs[index]
                    : runs[index].IsCompleted
                        ? $"failed with {runs[index].Exception!.InnerException!.GetType().Name}"
                        : $"was still waiting on the stalled cache mount {AnswerWindow.TotalSeconds:0} s later";
                if (problem is not null)
                {
                    problems.Add($"{members[index].Name} ({members[index].Site}) {problem}");
                }
            }

            Assert.True(problems.Count == 0, string.Join("\n", problems));
        }
        finally
        {
            for (int index = 0; index < members.Length; index++)
            {
                members[index].Checks.Answer();
            }
            await Task.WhenAny(Task.WhenAll(runs), Task.Delay(AnswerWindow));
            if (Directory.Exists(monitorRoot))
            {
                Directory.Delete(monitorRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SystemPermissions_AnswersInsideThePageLimitWhenTheCacheAndLogMountsBothStallAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "lm-stalled-both-mounts-" + Guid.NewGuid().ToString("N"));
        IPathResolver folders = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)folders).Root = root;
        Directory.CreateDirectory(folders.GetCacheDirectory());
        Directory.CreateDirectory(folders.GetLogsDirectory());
        // With no enabled datasource the route checks the resolver's own cache and logs folders.
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = folders.GetCacheDirectory(),
                ["LanCache:DataSources:0:LogPath"] = folders.GetLogsDirectory(),
                ["LanCache:DataSources:0:Enabled"] = "false"
            })
            .Build();
        var checks = new HeldWriteChecks(folders, folders.GetCacheDirectory(), folders.GetLogsDirectory());
        var datasources = new DatasourceService(configuration, checks.Paths, NullLogger<DatasourceService>.Instance);
        var systemController = new SystemController(
            StateTestMethods.CreateStateService(Path.Combine(root, "state")),
            configuration,
            NullLogger<SystemController>.Instance,
            checks.Paths,
            cacheClearingService: null!,
            steamKit2Service: null!,
            datasources,
            notifications: null!,
            userPreferencesService: null!,
            new DatasourceCapabilityService(datasources),
            nginxLogRotationService: null!,
            cacheManagementService: null!,
            dbContextFactory: null!,
            claimWindow: null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        checks.HoldFrom(1);
        Task<ActionResult<SystemPermissionsResponse>> reply = Task.Run(() => systemController.GetPermissions(CancellationToken.None));
        try
        {
            Exception? late = await Record.ExceptionAsync(() => reply.WaitAsync(PagePermissionsLimit));
            Assert.True(
                late is null,
                $"GET /api/system/permissions had not answered {PagePermissionsLimit.TotalSeconds:0} s after it was asked with the"
                + " cache and log folders both stalled, so the page stops waiting, shows a timeout and reads the Docker"
                + $" socket as unavailable ({late?.GetType().Name})");

            SystemPermissionsResponse permissions = Assert.IsType<SystemPermissionsResponse>(
                Assert.IsType<OkObjectResult>((await reply).Result).Value);
            Assert.False(permissions.Cache.Exists);
            Assert.False(permissions.Logs.Exists);
            Assert.NotNull(permissions.DockerSocket);
        }
        finally
        {
            checks.Answer();
            await Task.WhenAny(reply, Task.Delay(AnswerWindow));
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>Null when <paramref name="call"/> ended with the cache mount's reason, else what it did instead.</summary>
    private static async Task<string?> CacheReasonMissingAsync(Func<Task> call)
    {
        Exception? error = await Record.ExceptionAsync(call);
        return error switch
        {
            ServiceUnavailableException { StageKey: CacheMountNotAnswering } => null,
            null => "answered without the cache mount's reason",
            ApiException keyed => $"ended with {keyed.GetType().Name} {keyed.StageKey} instead of the cache mount's reason",
            _ => $"ended with {error.GetType().Name} instead of the cache mount's reason"
        };
    }

    /// <summary>
    /// Starts a background clear and waits for its card to end. Null when the card's reason names the cache folder and
    /// not the log folder, else what it showed instead.
    /// </summary>
    private static async Task<string?> ClearNamesTheCacheMountAsync(
        ForceStoppedOwnerHost host,
        CacheClearingService clearing,
        ResolvedDatasource datasource)
    {
        Guid operationId = Assert.IsType<Guid>(await clearing.StartCacheClearAsync());
        TimeSpan waitWindow = TimeSpan.FromSeconds(15);
        OperationInfo? operation = await StalledCacheMountReasonTests.EndedAsync(host.Tracker, operationId, waitWindow);

        if (operation?.Status.IsTerminal() != true)
        {
            return $"was still running on the stalled cache mount {waitWindow.TotalSeconds:0} s later";
        }

        string[] reasonValues = operation.FailureReason?.Context.Values.OfType<string>().ToArray() ?? [];
        bool namesCache = reasonValues.Any(value => value.Contains(datasource.CachePath, StringComparison.Ordinal));
        bool namesLogs = operation.FailureReason?.StageKey == "errors.logs.mountNotAnswering"
            || reasonValues.Any(value => value.Contains(datasource.LogPath, StringComparison.Ordinal));
        return operation.Status == OperationStatus.Failed && namesCache && !namesLogs
            ? null
            : $"ended {operation.Status} with reason {operation.FailureReason?.StageKey} naming the cache folder: {namesCache},"
                + $" naming the log folder: {namesLogs}";
    }

    [GeneratedRegex(@"\bEnsureDirectoriesWritable\(|\.RefreshPermissions(Async)?\(|ProbeWriteAccess\(\s*_pathResolver,\s*\w+\.CachePath\)")]
    private static partial Regex CacheProbeCall();

    /// <summary>
    /// A resolver over <c>folders</c> whose write checks of the held folders stop answering from a numbered check on,
    /// the way a stalled mount holds every read of it, until <see cref="Answer"/>.
    /// </summary>
    internal sealed class HeldWriteChecks
    {
        private readonly TaskCompletionSource _mountAnswers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HashSet<string> _held;
        private int _checks;
        private int _heldFrom = int.MaxValue;

        public HeldWriteChecks(IPathResolver folders, params string[] held)
        {
            _held = new HashSet<string>(held.Select(Path.TrimEndingDirectorySeparator), StringComparer.Ordinal);
            Paths = CacheScanGateHarness.CreateProxy<IPathResolver>((method, args) =>
            {
                string? folder = method.Name switch
                {
                    nameof(IPathResolver.IsDirectoryWritable) => args?[0] as string,
                    nameof(IPathResolver.IsCacheWritable) => folders.GetCacheDirectory(),
                    nameof(IPathResolver.IsLogsWritable) => folders.GetLogsDirectory(),
                    _ => null
                };
                if (folder is not null
                    && _held.Contains(Path.TrimEndingDirectorySeparator(folder))
                    && Interlocked.Increment(ref _checks) >= Volatile.Read(ref _heldFrom))
                {
                    _mountAnswers.Task.GetAwaiter().GetResult();
                }

                try
                {
                    return method.Invoke(folders, args);
                }
                catch (TargetInvocationException ex) when (ex.InnerException is not null)
                {
                    ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                    throw;
                }
            });
        }

        public IPathResolver Paths { get; }

        /// <summary>The <paramref name="check"/>th write check of a held folder from now, and every one after it, waits.</summary>
        public void HoldFrom(int check)
        {
            Volatile.Write(ref _checks, 0);
            Volatile.Write(ref _heldFrom, check);
        }

        public void Answer() => _mountAnswers.TrySetResult();
    }
}
