using System.Globalization;
using System.Reflection;
using System.Runtime.Versioning;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The Remove dialog of a keyed Xbox game counts the cache files the removal will delete, and Confirm then sends
/// the removal with that count's operation id. When downloads arrive between the count and Confirm and give the
/// title a second key, the removal must still delete the set the dialog counted, so the number the person
/// confirmed is the number removed. The stand-in named remover finds one file for the key and one for each
/// keyless name it is handed; it is a shell script, and the shipped image is Linux.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class NamedRemovalCountAgreementTests
{
    private const string Service = "xbox";

    [LinuxFact]
    public async Task TheRemovalDeletesTheFilesTheDialogCountedAfterTheTitleGainsASecondKeyAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.AddRange(Row("9N1"), Row(null));
            await seed.SaveChangesAsync();
        }
        var root = Path.Combine(Path.GetTempPath(), "lm-named-count-agreement-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        try
        {
            var notifications = (RemovalEndRecorder)(object)DispatchProxy.Create<ISignalRNotificationService, RemovalEndRecorder>();
            var removalLog = new CapturingLogger<GamesController>();
            var (manager, controller, operationState) =
                Removal(database, root, processManager, (ISignalRNotificationService)(object)notifications, removalLog);
            // The app starts this store before it takes requests; a removal waits for it.
            await operationState.StartAsync(CancellationToken.None);
            await using var stopStore = new StoreStopper(operationState);

            // The dialog's count, under the operation id the count endpoint hands the dialog.
            var countOperationId = Guid.NewGuid();
            var counted = await manager.CountNamedGameCacheFilesAsync(
                Service, "Halo", "9N1", countOperationId, (_, _) => Task.CompletedTask, CancellationToken.None);

            // An ingest between the count and Confirm brings a second edition of the title.
            await using (var seed = database.Factory.CreateDbContext())
            {
                seed.Downloads.Add(Row("9N2"));
                await seed.SaveChangesAsync();
            }
            // Confirm: DELETE /api/games/named/xbox/Halo?scope=cacheFiles&gameKey=9N1&countOperationId=<the count's id>.
            var answer = await DeleteAsync(controller, new Dictionary<string, string>
            {
                ["service"] = Service,
                ["gameName"] = "Halo"
            }, new Dictionary<string, string>
            {
                ["scope"] = CacheRemovalScope.CacheFiles,
                ["gameKey"] = "9N1",
                ["countOperationId"] = countOperationId.ToString("D")
            });
            Assert.Equal(StatusCodes.Status202Accepted, Assert.IsAssignableFrom<ObjectResult>(answer).StatusCode);
            var removed = await notifications.Ended.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(counted > 0, "the count found nothing, so the test proves nothing");
            Assert.True(removed.Success,
                $"the removal failed: {removed.StageKey} {System.Text.Json.JsonSerializer.Serialize(removed.Context)} "
                + string.Join(Environment.NewLine, removalLog.Entries.Select(entry => $"{entry.Message} {entry.Exception}")));
            Assert.True(counted == removed.FilesDeleted,
                $"the dialog counted {counted} files and Confirm removed {removed.FilesDeleted}");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Calls the removal endpoint as a request to it would: route and query values go to the action's parameters
    /// of the same name, and a query value no parameter takes is left on the request only.
    /// </summary>
    private static async Task<IActionResult> DeleteAsync(GamesController controller,
        Dictionary<string, string> route, Dictionary<string, string> query)
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                Request =
                {
                    Method = HttpMethods.Delete,
                    QueryString = QueryString.Create(
                        query.Select(value => new KeyValuePair<string, string?>(value.Key, value.Value)))
                }
            }
        };
        var action = typeof(GamesController).GetMethod(nameof(GamesController.RemoveNamedGameFromCacheAsync))!;
        var arguments = action.GetParameters().Select(parameter =>
        {
            var given = route.Concat(query)
                .Where(value => string.Equals(value.Key, parameter.Name, StringComparison.OrdinalIgnoreCase))
                .Select(value => value.Value)
                .FirstOrDefault();
            var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
            if (type == typeof(CancellationToken)) return CancellationToken.None;
            if (given is null) return parameter.HasDefaultValue ? parameter.DefaultValue : null;
            if (type == typeof(Guid)) return Guid.Parse(given);
            return Convert.ChangeType(given, type, CultureInfo.InvariantCulture);
        }).ToArray();
        return await (Task<IActionResult>)action.Invoke(controller, arguments)!;
    }

    private static Download Row(string? xboxAppId) => new()
    {
        Service = Service,
        GameName = "Halo",
        XboxAppId = xboxAppId,
        CacheMissBytes = 100,
        Datasource = "alpha",
        ClientIp = "10.0.0.5",
        StartTimeUtc = DateTime.UtcNow.AddMinutes(-1),
        EndTimeUtc = DateTime.UtcNow
    };

    /// <summary>
    /// The cache manager over one datasource in <paramref name="root"/>, whose named remover is a script that
    /// writes one file for the key plus one per keyless name to the output file its arguments name, and the
    /// games controller that starts its removals at once.
    /// </summary>
    private static (CacheManagementService Manager, GamesController Controller, OperationStateService OperationState) Removal(TestDatabase database,
        string root, ProcessManager processManager, ISignalRNotificationService notifications,
        CapturingLogger<GamesController> removalLog)
    {
        var cachePath = Path.Combine(root, "cache");
        var logPath = Path.Combine(root, "logs");
        Directory.CreateDirectory(cachePath);
        Directory.CreateDirectory(logPath);
        var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = root;
        var remover = pathResolver.GetRustNamedGameRemoverPath(Service);
        File.WriteAllText(
            remover,
            "#!/bin/bash\n"
            + "values=(); count=0; names=0\n"
            + "while (($#)); do\n"
            + "  case \"$1\" in\n"
            + "    --) shift; values+=(\"$@\"); break ;;\n"
            + "    --count-only) count=1 ;;\n"
            + "    --keyless-name=*) names=$((names + 1)) ;;\n"
            + "    --keyless-name) names=$((names + 1)); shift ;;\n"
            + "    --key-scheme|--slice-size|--datasource|--operation-id|--game-key|--removal-mode|--key-index) shift ;;\n"
            + "    -*) ;;\n"
            + "    *) values+=(\"$1\") ;;\n"
            + "  esac\n"
            + "  shift\n"
            + "done\n"
            + "found=$((1 + names))\n"
            + "if ((count)); then\n"
            + "  printf '{\"cache_files_found\":%s,\"bytes_found\":%s}' \"$found\" \"$((found * 1024))\" > \"${values[3]}\"\n"
            + "else\n"
            + "  printf '{\"steam_app_id\":0,\"cache_files_deleted\":%s,\"total_bytes_freed\":%s}' \"$found\" \"$((found * 1024))\" > \"${values[3]}\"\n"
            + "fi\n");
        File.SetUnixFileMode(remover, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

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
        var datasourceService = new DatasourceService(configuration, pathResolver, NullLogger<DatasourceService>.Instance);
        var capabilityService = new DatasourceCapabilityService(datasourceService);
        var operationTracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var stateService = DispatchProxy.Create<IStateService, NullReturningProxy>();
        // The removal endpoint records a repair for its run, so the run survives a restart; that needs a real store.
        // The repair's start resolves the cache manager from a scope to mark the Cache Size figure, as in production.
        CacheManagementService? manager = null;
        var scopes = new ServiceCollection()
            .AddSingleton(_ => manager!)
            .AddSingleton(notifications)
            .AddSingleton(datasourceService)
            .AddSingleton(capabilityService)
            .BuildServiceProvider();
        var state = StateTestMethods.CreateStateService(root);
        var operationState = new OperationStateService(
            NullLogger<OperationStateService>.Instance,
            configuration,
            state,
            scopes.GetRequiredService<IServiceScopeFactory>(),
            new RunningApplication(),
            processManager,
            operationTracker);
        var rust = new RustProcessHelper(NullLogger<RustProcessHelper>.Instance, processManager, pathResolver, operationTracker)
        {
            OomGroupPath = Path.Combine(root, "memory.oom.group")
        };
        var logProcessor = new LogsAlreadyRead(pathResolver, notifications, state, scopes, rust, datasourceService, operationTracker);
        var detection = new GameCacheDetectionService(
            NullLogger<GameCacheDetectionService>.Instance,
            pathResolver,
            operationState,
            database.Factory,
            new GameCacheDetectionDataService(database.Factory, NullLogger<GameCacheDetectionDataService>.Instance),
            evictedDetectionPreservationService: null!,
            unknownGameResolutionService: null!,
            rust,
            notifications,
            datasourceService,
            capabilityService,
            operationTracker,
            CacheScanGateHarness.Idle(),
            stateService,
            DispatchProxy.Create<IOperationConflictChecker, NullReturningProxy>(),
            new BattleNetMappingStartupResolveService(
                new LancacheManager.Core.Services.BattleNet.BattleNetMappingService(
                    database.Factory,
                    notifications,
                    operationTracker,
                    NullLogger<LancacheManager.Core.Services.BattleNet.BattleNetMappingService>.Instance),
                NullLogger<BattleNetMappingStartupResolveService>.Instance));
        manager = new CacheManagementService(
            configuration,
            NullLogger<CacheManagementService>.Instance,
            pathResolver,
            rust,
            new NginxLogRotationService(
                NullLogger<NginxLogRotationService>.Instance,
                configuration,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                pathResolver,
                TimeProvider.System),
            datasourceService,
            stateService,
            database.Factory,
            detection,
            operationTracker,
            notifications,
            DispatchProxy.Create<ILancacheEnvFileReader, NullReturningProxy>(),
            DispatchProxy.Create<IOperationConflictChecker, NullReturningProxy>(),
            capabilityService,
            CacheScanGateHarness.Idle(),
            operationState,
            logProcessor);
        var controller = new GamesController(
            gameCacheDetectionService: detection,
            gameDetectionService: null!,
            cacheManagementService: manager,
            notifications: notifications,
            logger: removalLog,
            pathResolver: pathResolver,
            operationTracker: operationTracker,
            operationQueue: DispatchProxy.Create<IOperationWaitlist, StartsAtOnce>(),
            capabilityService: capabilityService,
            cacheScanGate: CacheScanGateHarness.Idle(),
            services: new ServiceCollection().BuildServiceProvider());
        return (manager, controller, operationState);
    }

    /// <summary>Records the end of the game removal the notifications announce.</summary>
    internal class RemovalEndRecorder : NullReturningProxy
    {
        public TaskCompletionSource<SignalRNotifications.GameRemovalComplete> Ended { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            // A removal that ends well is announced to all; one that fails goes out as the failure broadcast.
            if (targetMethod?.Name is nameof(ISignalRNotificationService.NotifyAllAsync)
                    or nameof(ISignalRNotificationService.NotifyOperationFailedAsync)
                && args is [_, SignalRNotifications.GameRemovalComplete ended, ..])
            {
                Ended.TrySetResult(ended);
            }
            return base.Invoke(targetMethod, args);
        }
    }

    /// <summary>Stops the operation store when the test ends, as the app does at shutdown.</summary>
    private sealed class StoreStopper(OperationStateService operationState) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await StopStoreAsync(operationState);
    }

    /// <summary>
    /// Stops a store from <see cref="Removal"/> as the app does at shutdown: the application stops first, which ends
    /// the store's running repairs, and the test waits for them before it deletes the folder they write into.
    /// </summary>
    internal static async Task StopStoreAsync(OperationStateService operationState)
    {
        var lifetime = (IHostApplicationLifetime)typeof(OperationStateService)
            .GetField("_applicationLifetime", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(operationState)!;
        lifetime.StopApplication();
        await operationState.StopAsync(CancellationToken.None);
        await OperationRepairTests.WaitForRepairTasksAsync(operationState);
        operationState.Dispose();
    }

    /// <summary>
    /// The log importer with every log already read. The datasource has no access log, so a removal's log step
    /// has no line to purge; the stand-in spares the pass over a folder with nothing in it.
    /// </summary>
    private sealed class LogsAlreadyRead(
        IPathResolver pathResolver,
        ISignalRNotificationService notifications,
        StateService state,
        IServiceProvider services,
        RustProcessHelper rust,
        DatasourceService datasources,
        IUnifiedOperationTracker operationTracker)
        : RustLogProcessorService(NullLogger<RustLogProcessorService>.Instance, pathResolver, notifications, state,
            services, rust, datasources, operationTracker, TimeProvider.System)
    {
        internal override Task<bool> ReadToEndAsync(ResolvedDatasource datasource, CancellationToken cancellationToken)
            => Task.FromResult(true);
    }

    /// <summary>An application that runs until the test stops it.</summary>
    private sealed class RunningApplication : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stopping.Cancel();
    }
}

/// <summary>
/// A wait-queue with nothing in it: every request starts at once, and the start's exception reaches the caller.
/// Outside the Linux-only class above, so tests that run on every platform can use it too.
/// </summary>
internal class StartsAtOnce : NullReturningProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == nameof(IOperationWaitlist.EnqueueAsync)
            && args?.OfType<Func<Task<Guid?>>>().FirstOrDefault() is { } start)
        {
            return StartAsync(start);
        }
        // Nothing else holds the queue, so the section runs at once.
        if (targetMethod?.Name == nameof(IOperationWaitlist.RunLockedAsync))
        {
            return ((Delegate)args![0]!).DynamicInvoke();
        }
        return base.Invoke(targetMethod, args);
    }

    private static async Task<OperationStartResponse> StartAsync(Func<Task<Guid?>> start) => new()
    {
        OperationId = await start() ?? Guid.Empty,
        Status = OperationStartStatus.Started
    };
}
