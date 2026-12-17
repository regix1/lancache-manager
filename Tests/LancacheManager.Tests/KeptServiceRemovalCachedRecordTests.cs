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
/// A service removal that fails on one datasource and finishes on another leaves the service's files on the failed
/// one, so the service is kept. Its games are still cached there: the platform's prefill "Cached" records stay (and
/// for Steam the depot records), or the prefill picker shows them not cached and the daemon prefills them again.
/// Both a Steam and an Epic service removal run; the stand-in remover is a shell script that fails on the datasource
/// named beta, and the shipped image is Linux. The setup is the one of KeptRemovalCachedRecordTests.cs.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class KeptServiceRemovalCachedRecordTests
{
    [LinuxFact]
    public async Task AServiceKeptByAFailedDatasourceKeepsItsPrefillCachedRecordsAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            foreach (var datasource in new[] { "alpha", "beta" })
            {
                seed.Downloads.Add(Row("steam", "Dota 2", datasource, steamAppId: 570));
                seed.Downloads.Add(Row("epicgames", "Fortnite", datasource, epicAppId: "fn-app"));
            }
            seed.LogEntries.AddRange(
                new LogEntryRecord { Service = "steam", Url = "/depot/570/chunk/0", ClientIp = "10.0.0.1", Timestamp = DateTime.UtcNow },
                new LogEntryRecord { Service = "epicgames", Url = "/Builds/Fortnite/chunk/0", ClientIp = "10.0.0.1", Timestamp = DateTime.UtcNow });
            seed.PrefillCachedApps.AddRange(
                new PrefillCachedApp { Platform = PrefillPlatform.Steam, AppId = "570", AppName = "Dota 2", TotalBytes = 100 },
                new PrefillCachedApp { Platform = PrefillPlatform.Epic, AppId = "fn-app", AppName = "Fortnite", TotalBytes = 100 });
            seed.PrefillCachedDepots.Add(new PrefillCachedDepot
            {
                AppId = 570,
                DepotId = 571,
                ManifestId = 1,
                AppName = "Dota 2",
                CachedAtUtc = DateTime.UtcNow.AddDays(-1),
                TotalBytes = 100
            });
            await seed.SaveChangesAsync();
        }
        var root = Path.Combine(Path.GetTempPath(), "lm-kept-service-removal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        try
        {
            await using var repairs = await OperationRepairTests.RepairHarness.CreateAsync(
                Path.Combine(root, "state"), processManager: processManager);
            var manager = Manager(database, root, processManager, repairs);
            var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
            var wrong = new List<string>();
            foreach (var (service, platform, appId) in new[]
                {
                    ("steam", PrefillPlatform.Steam, "570"),
                    ("epicgames", PrefillPlatform.Epic, "fn-app")
                })
            {
                var report = await RemovalRepairHarness.RemoveServiceTrackedAsync(manager, repairs.Tracker, notifications, service);
                Assert.True(report.EntityKept, $"{service}: the removal did not keep the service, so the test proves nothing");
                await using var check = database.Factory.CreateDbContext();
                if (!await check.PrefillCachedApps.AnyAsync(app => app.Platform == platform && app.AppId == appId))
                    wrong.Add($"service {service}: its files remain on the failed datasource beta, but the prefill Cached "
                        + $"record of app {appId} was deleted");
                if (platform == PrefillPlatform.Steam && !await check.PrefillCachedDepots.AnyAsync(depot => depot.AppId == 570))
                    wrong.Add("service steam: its files remain on the failed datasource beta, but every prefill Cached depot "
                        + "record was deleted");
            }

            Assert.True(wrong.Count == 0,
                "a service removal that left the service's files on a failed datasource deleted its prefill Cached records: "
                + string.Join("; ", wrong));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static Download Row(string service, string title, string datasource,
        long? steamAppId = null, string? epicAppId = null) => new()
        {
            Service = service,
            GameName = title,
            SteamAppId = steamAppId,
            EpicAppId = epicAppId,
            CacheMissBytes = 100,
            Datasource = datasource,
            ClientIp = "10.0.0.5",
            StartTimeUtc = DateTime.UtcNow.AddMinutes(-10),
            EndTimeUtc = DateTime.UtcNow.AddMinutes(-9)
        };

    /// <summary>
    /// The cache manager over the datasources alpha and beta in <paramref name="root"/>, with the repair owner and
    /// tracker of <paramref name="repairs"/>. Its service remover is a script: it writes one deleted file to the
    /// output file its arguments name, or fails when the cache folder it is handed is beta's.
    /// </summary>
    private static CacheManagementService Manager(TestDatabase database, string root, ProcessManager processManager,
        OperationRepairTests.RepairHarness repairs)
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
            + "printf '{\"cache_files_deleted\":1,\"total_bytes_freed\":1024}' > \"${values[3]}\"\n";
        var path = pathResolver.GetRustServiceRemoverPath();
        File.WriteAllText(path, remover);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var settings = new Dictionary<string, string?>();
        foreach (var (name, index) in new[] { ("alpha", 0), ("beta", 1) })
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
