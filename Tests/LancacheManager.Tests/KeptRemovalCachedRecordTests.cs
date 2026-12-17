using System.Reflection;
using System.Runtime.Versioning;
using LancacheManager.Configuration;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A game removal that fails on one datasource and finishes on another leaves the game's files on the failed one,
/// so the game is kept. A kept game is still cached: its prefill "Cached" record stays, or the prefill picker shows
/// it not cached and the daemon prefills it again. Both keyed removals run, a named (Xbox) game and an Epic game;
/// the stand-in remover is a shell script that fails on the datasource named beta, and the shipped image is Linux.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class KeptRemovalCachedRecordTests
{
    [LinuxFact]
    public async Task AGameKeptByAFailedDatasourceKeepsItsPrefillCachedRecordAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            foreach (var datasource in new[] { "alpha", "beta" })
            {
                seed.Downloads.Add(Row("xbox", "Halo", datasource, xboxAppId: "9N1"));
                seed.Downloads.Add(Row("epicgames", "Fortnite", datasource, epicAppId: "fn-app"));
            }
            seed.PrefillCachedApps.AddRange(
                new PrefillCachedApp { Platform = PrefillPlatform.Xbox, AppId = "9N1", AppName = "Halo", TotalBytes = 100 },
                new PrefillCachedApp { Platform = PrefillPlatform.Epic, AppId = "fn-app", AppName = "Fortnite", TotalBytes = 100 });
            await seed.SaveChangesAsync();
        }
        var root = Path.Combine(Path.GetTempPath(), "lm-kept-removal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        try
        {
            await using var repairs = await OperationRepairTests.RepairHarness.CreateAsync(
                Path.Combine(root, "state"), processManager: processManager);
            var manager = Manager(database, root, processManager, repairs);
            var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
            var removals = new (string Name, PrefillPlatform Platform, string AppId,
                Func<Task<CacheManagementService.GameCacheRemovalReport>> Run)[]
            {
                ("named Xbox game Halo (9N1)", PrefillPlatform.Xbox, "9N1",
                    () => RemovalRepairHarness.RemoveNamedGameTrackedAsync(
                        manager, repairs.Tracker, notifications, "xbox", "Halo", "9N1")),
                ("Epic game Fortnite (fn-app)", PrefillPlatform.Epic, "fn-app",
                    () => RemovalRepairHarness.RemoveEpicGameTrackedAsync(
                        manager, repairs.Tracker, notifications, "Fortnite", "fn-app"))
            };
            var wrong = new List<string>();
            foreach (var (name, platform, appId, run) in removals)
            {
                var report = await run();
                Assert.True(report.EntityKept, $"{name}: the removal did not keep the game, so the test proves nothing");
                await using var check = database.Factory.CreateDbContext();
                if (!await check.PrefillCachedApps.AnyAsync(app => app.Platform == platform && app.AppId == appId))
                    wrong.Add($"{name}: kept by the failed datasource beta, but its prefill Cached record was deleted");
            }

            Assert.True(wrong.Count == 0,
                "a removal that left the game's files on a failed datasource deleted its prefill Cached record: "
                + string.Join("; ", wrong));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static Download Row(string service, string title, string datasource,
        string? xboxAppId = null, string? epicAppId = null) => new()
        {
            Service = service,
            GameName = title,
            XboxAppId = xboxAppId,
            EpicAppId = epicAppId,
            CacheMissBytes = 100,
            Datasource = datasource,
            ClientIp = "10.0.0.5",
            StartTimeUtc = DateTime.UtcNow.AddMinutes(-10),
            EndTimeUtc = DateTime.UtcNow.AddMinutes(-9)
        };

    [LinuxFact]
    public async Task ARemovalCanceledAfterItsFilesWentStillDeletesThePrefillCachedRecordAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.Add(Row("xbox", "Halo", "alpha", xboxAppId: "9N1"));
            seed.Downloads.Add(Row("epicgames", "Fortnite", "alpha", epicAppId: "fn-app"));
            seed.PrefillCachedApps.AddRange(
                new PrefillCachedApp { Platform = PrefillPlatform.Xbox, AppId = "9N1", AppName = "Halo", TotalBytes = 100 },
                new PrefillCachedApp { Platform = PrefillPlatform.Epic, AppId = "fn-app", AppName = "Fortnite", TotalBytes = 100 });
            await seed.SaveChangesAsync();
        }
        var root = Path.Combine(Path.GetTempPath(), "lm-kept-removal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        try
        {
            await using var repairs = await OperationRepairTests.RepairHarness.CreateAsync(
                Path.Combine(root, "state"), processManager: processManager);
            var manager = Manager(database, root, processManager, repairs, ["alpha"]);
            var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
            var removals = new (string Name, PrefillPlatform Platform, string AppId,
                Func<CancellationTokenSource, Task<CacheManagementService.GameCacheRemovalReport>> Run)[]
            {
                ("named Xbox game Halo (9N1)", PrefillPlatform.Xbox, "9N1",
                    cancel => RemovalRepairHarness.RemoveNamedGameTrackedAsync(
                        manager, repairs.Tracker, notifications, "xbox", "Halo", "9N1",
                        CancelAtTheLastDatasourceEnd(cancel, repairs.Tracker))),
                ("Epic game Fortnite (fn-app)", PrefillPlatform.Epic, "fn-app",
                    cancel => RemovalRepairHarness.RemoveEpicGameTrackedAsync(
                        manager, repairs.Tracker, notifications, "Fortnite", "fn-app",
                        CancelAtTheLastDatasourceEnd(cancel, repairs.Tracker)))
            };
            var wrong = new List<string>();
            foreach (var (name, platform, appId, run) in removals)
            {
                using var cancel = new CancellationTokenSource();
                try
                {
                    await run(cancel);
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    // A step after the record delete can stop on the Cancel; only the record is under test here.
                }
                Assert.True(cancel.IsCancellationRequested,
                    $"{name}: the tracker Cancel never reached the running removal, so the test proves nothing");
                await using var check = database.Factory.CreateDbContext();
                if (await check.PrefillCachedApps.AnyAsync(app => app.Platform == platform && app.AppId == appId))
                    wrong.Add($"{name}: canceled after its files were removed, but its prefill Cached record stayed");
            }

            Assert.True(wrong.Count == 0,
                "a removal canceled after its work was done kept the prefill Cached record of files it removed: "
                + string.Join("; ", wrong));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // The removal reports each datasource's end with an empty stage key; with one datasource that is its last
    // report before the removal's own cleanup. The Cancel lands as a person's Cancel does, through the tracker.
    private static Func<double, string, Dictionary<string, object?>?, int, long, Task> CancelAtTheLastDatasourceEnd(
        CancellationTokenSource cancel, UnifiedOperationTracker tracker) =>
        (_, stageKey, _, _, _) =>
        {
            if (stageKey.Length == 0)
            {
                // Marks the case only when the tracker Cancel reached a running removal, the Cancel the removal
                // itself runs on; the test's own source reaches nothing in the removal.
                foreach (OperationInfo removal in tracker.GetActiveOperations(OperationType.GameRemoval))
                {
                    if (tracker.CancelOperation(removal.Id) == OperationCancelResult.Requested)
                        cancel.Cancel();
                }
            }
            return Task.CompletedTask;
        };

    /// <summary>
    /// The cache manager over the datasources alpha and beta in <paramref name="root"/>, or over
    /// <paramref name="datasources"/> when given, with the repair owner and tracker of <paramref name="repairs"/>.
    /// Its named and Epic removers are one script: it writes one deleted file to the output file its arguments
    /// name, or fails when the cache folder it is handed is beta's.
    /// </summary>
    private static CacheManagementService Manager(TestDatabase database, string root, ProcessManager processManager,
        OperationRepairTests.RepairHarness repairs, string[]? datasources = null)
    {
        var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = root;
        const string remover =
            "#!/bin/bash\n"
            + "values=()\n"
            + "while (($#)); do\n"
            + "  case \"$1\" in\n"
            + "    --) shift; values+=(\"$@\"); break ;;\n"
            + "    --key-scheme|--slice-size|--datasource|--operation-id|--removal-mode|--key-index) shift ;;\n"
            + "    -*) ;;\n"
            + "    *) values+=(\"$1\") ;;\n"
            + "  esac\n"
            + "  shift\n"
            + "done\n"
            + "case \"${values[1]}\" in */beta/*) echo 'the beta cache folder is unreadable' >&2; exit 1 ;; esac\n"
            + "printf '{\"steam_app_id\":0,\"cache_files_deleted\":1,\"total_bytes_freed\":1024}' > \"${values[3]}\"\n";
        foreach (var path in new[] { pathResolver.GetRustNamedGameRemoverPath("xbox"), pathResolver.GetRustEpicRemoverPath() })
        {
            File.WriteAllText(path, remover);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var settings = new Dictionary<string, string?>();
        foreach (var (name, index) in (datasources ?? ["alpha", "beta"]).Select((name, index) => (name, index)))
        {
            var cachePath = Path.Combine(root, name, "cache");
            var logPath = Path.Combine(root, name, "logs");
            Directory.CreateDirectory(cachePath);
            Directory.CreateDirectory(logPath);
            settings[$"LanCache:DataSources:{index}:Name"] = name;
            settings[$"LanCache:DataSources:{index}:CachePath"] = cachePath;
            settings[$"LanCache:DataSources:{index}:LogPath"] = logPath;
            settings[$"LanCache:DataSources:{index}:Enabled"] = "true";
            settings[$"LanCache:DataSources:{index}:SchemeOverride"] = DatasourceSchemeOverrideValues.Monolithic;
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var datasourceService = new DatasourceService(configuration, pathResolver, NullLogger<DatasourceService>.Instance);
        var capabilityService = new DatasourceCapabilityService(datasourceService);
        UnifiedOperationTracker operationTracker = repairs.Tracker;
        var stateService = DispatchProxy.Create<IStateService, NullReturningProxy>();
        var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        OperationStateService operationState = repairs.Owner;
        var rust = new RustProcessHelper(NullLogger<RustProcessHelper>.Instance, processManager, pathResolver, operationTracker)
        {
            OomGroupPath = Path.Combine(root, "memory.oom.group")
        };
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
            new BattleNetMappingStartupResolveService(null!, NullLogger<BattleNetMappingStartupResolveService>.Instance));
        return new CacheManagementService(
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
            logProcessor: new UnmappedFileRemovalTests.ScriptedImporter());
    }
}
