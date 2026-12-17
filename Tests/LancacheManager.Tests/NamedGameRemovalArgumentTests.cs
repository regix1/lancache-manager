using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using LancacheManager.Configuration;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The named remover looks a game up by the name it is given, so a name holding an apostrophe,
/// parentheses or brackets must reach it exactly as stored, as one argument of its own, and a name
/// that begins with "-" must reach it as a value, never as a flag. The stand-in remover here reads
/// its arguments the way the real one's clap parser does and finds the game's files only when its
/// third value is the stored name, the way the real one finds rows only for that name.
/// </summary>
public sealed class NamedGameRemovalArgumentTests
{
    private const string Service = "xbox";
    private const string GameKey = "9NTEST";
    private const string OtherGameKey = "9NOTHER";
    private const string OtherGame = "Tom Clancy's Other";
    private const int FilesOfTheGame = 2;

    public static TheoryData<string> GameNames => new()
    {
        "Tom Clancy's Test (Edition) [EU]",
        "Tom Clancy's \"Test\" (Edition) [EU] \\ Gold",
        "-Test --dry-run"
    };

    [LinuxTheory]
    [MemberData(nameof(GameNames))]
    public async Task ANamedRemovalPassesTheExactNameAndDeletesThatGamesRowsAsync(string gameName)
    {
        // The stand-in remover is a shell script; the shipped image is Linux.
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.CachedGameDetections.AddRange(
                new CachedGameDetection { GameName = gameName, Service = Service, XboxAppId = GameKey },
                new CachedGameDetection { GameName = OtherGame, Service = Service, XboxAppId = OtherGameKey });
            seed.PrefillCachedApps.AddRange(
                new PrefillCachedApp { Platform = PrefillPlatform.Xbox, AppId = GameKey, AppName = gameName, CachedAtUtc = DateTime.UtcNow },
                new PrefillCachedApp { Platform = PrefillPlatform.Xbox, AppId = OtherGameKey, AppName = OtherGame, CachedAtUtc = DateTime.UtcNow });
            // The prefill record is the one a download of the game's key matches.
            seed.Downloads.Add(new Download
            {
                Service = Service,
                ClientIp = "10.0.0.5",
                Datasource = "alpha",
                GameName = gameName,
                XboxAppId = GameKey,
                StartTimeUtc = DateTime.UtcNow.AddMinutes(-1),
                EndTimeUtc = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        await using var harness = await RemovalHarness.CreateAsync(database, gameName);
        var report = await RemovalRepairHarness.RemoveNamedGameTrackedAsync(
            harness.Manager, harness.Tracker, harness.Notifications, Service, gameName, GameKey);

        var launch = Assert.Single(harness.Rust.Launches);
        Assert.Equal(string.Empty, launch.Arguments);
        Assert.Equal(gameName, launch.ArgumentList[launch.ArgumentList.IndexOf("--") + 3]);
        Assert.Equal(FilesOfTheGame, report.CacheFilesDeleted);

        await using var context = database.Factory.CreateDbContext();
        Assert.Equal(
            new[] { OtherGame },
            await context.CachedGameDetections.Select(row => row.GameName).ToListAsync());
        Assert.Equal(
            new[] { OtherGameKey },
            await context.PrefillCachedApps.Select(app => app.AppId).ToListAsync());
    }

    [LinuxTheory]
    [MemberData(nameof(GameNames))]
    public async Task AFileCountPassesTheExactNameAndFindsThatGamesFilesAsync(string gameName)
    {
        // The stand-in remover is a shell script; the shipped image is Linux.
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        await using var database = await TestDatabase.CreateAsync();
        await using var harness = await RemovalHarness.CreateAsync(database, gameName);
        var found =await harness.Manager.CountNamedGameCacheFilesAsync(
            Service,
            gameName,
            GameKey,
            Guid.NewGuid(),
            (_, _) => Task.CompletedTask,
            CancellationToken.None);

        var launch = Assert.Single(harness.Rust.Launches);
        Assert.Equal(string.Empty, launch.Arguments);
        Assert.Equal(gameName, launch.ArgumentList[launch.ArgumentList.IndexOf("--") + 3]);
        Assert.Contains("--count-only", launch.ArgumentList);
        Assert.Equal(FilesOfTheGame, found);
    }

    [LinuxTheory]
    [MemberData(nameof(GameNames))]
    public async Task ANamedRemovalsLogStepDeletesThatGamesDownloadAndLogRowsAsync(string gameName)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(
            Path.Combine(Path.GetTempPath(), "lm-named-log-step-" + Guid.NewGuid().ToString("N")),
            OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.NamedGame = (Service, gameName, GameKey);
        rust.BetaSucceeds = true;
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            foreach (var datasource in new[] { "alpha", "beta" })
            {
                AddRow(seed, datasource, gameName, GameKey, "/target/" + datasource);
                AddRow(seed, datasource, OtherGame, OtherGameKey, "/other/" + datasource);
            }
            await seed.SaveChangesAsync();
        }

        var metrics = new RemovalMetrics { EntityKey = gameName, EntityName = gameName, EntityKind = "named", Service = Service };
        var config = harness.CreateConfig(OperationType.GameRemoval, metrics, async (operationId, cancellationToken, report) =>
        {
            var removal = await harness.Manager.RemoveNamedGameFromCacheAsync(
                Service,
                gameName,
                GameKey,
                (percent, stage, context, files, bytes) => report(new RemovalProgressUpdate(percent, stage, context, files, bytes)),
                operationId,
                cancellationToken);
            return (removal.CacheFilesDeleted, checked((long)removal.TotalBytesFreed));
        });
        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        await harness.WaitForCompletedRepairAsync(operationId);

        await using var check = rust.Contexts.CreateDbContext();
        Assert.Equal(
            new string?[] { OtherGame, OtherGame },
            await check.Downloads.Select(download => download.GameName).ToListAsync());
        Assert.Equal(
            new[] { "/other/alpha", "/other/beta" },
            await check.LogEntries.Select(entry => entry.Url).OrderBy(url => url).ToListAsync());
        Assert.Equal(OperationStatus.Completed, terminal.Status);
        Assert.Equal(2, rust.Runs);
    }

    [LinuxFact]
    public async Task EpicAndServiceRemovalsPassTheNewestLogEntryCutAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        await using var database = await TestDatabase.CreateAsync();
        long newestLogEntryId;
        await using (var seed = database.Factory.CreateDbContext())
        {
            AddRow(seed, "alpha", "Fortnite", "Fortnite", "/Builds/Fortnite/chunk-0.chunk");
            seed.LogEntries.Add(new LogEntryRecord
            {
                Service = "wsus",
                Url = "/msdownload/update/test.cab",
                ClientIp = "10.0.0.5",
                Timestamp = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
            newestLogEntryId = await seed.LogEntries.MaxAsync(entry => entry.Id);
        }

        await using var harness = await RemovalHarness.CreateAsync(database, "Fortnite");
        await RemovalRepairHarness.RemoveEpicGameTrackedAsync(
            harness.Manager, harness.Tracker, harness.Notifications, "Fortnite", "Fortnite");
        var epicLaunch = Assert.Single(harness.Rust.Launches);
        Assert.Contains("--newest-log-entry-id=" + newestLogEntryId, epicLaunch.ArgumentList);
        Assert.Contains("--epic-app-id=Fortnite", epicLaunch.ArgumentList);

        harness.Rust.Launches.Clear();
        await using var serviceHarness = await RemovalHarness.CreateAsync(database, "wsus");
        await RemovalRepairHarness.RemoveServiceTrackedAsync(
            serviceHarness.Manager, serviceHarness.Tracker, serviceHarness.Notifications, "wsus");
        var serviceLaunch = Assert.Single(serviceHarness.Rust.Launches);
        Assert.Contains("--newest-log-entry-id=" + newestLogEntryId, serviceLaunch.ArgumentList);
        Assert.Equal("wsus", serviceLaunch.ArgumentList[serviceLaunch.ArgumentList.IndexOf("--") + 3]);
    }

    internal static void AddRow(AppDbContext context, string datasource, string gameName, string gameKey, string url)
    {
        var now = DateTime.UtcNow;
        var download = new Download
        {
            Service = Service,
            ClientIp = "10.0.0.5",
            Datasource = datasource,
            GameName = gameName,
            XboxAppId = gameKey,
            LastUrl = url,
            StartTimeUtc = now.AddMinutes(-1),
            EndTimeUtc = now
        };
        context.LogEntries.Add(new LogEntryRecord
        {
            Download = download,
            Service = Service,
            Datasource = datasource,
            ClientIp = "10.0.0.5",
            Url = url,
            Timestamp = now,
            CreatedAt = now
        });
    }

    /// <summary>
    /// One datasource on a temp folder, the named-remover path holding the stand-in script, and
    /// the database the test seeded.
    /// </summary>
    [SupportedOSPlatform("linux")]
    private sealed class RemovalHarness : IAsyncDisposable
    {
        private readonly string _root;
        private readonly ProcessManager _processManager = new(NullLogger<ProcessManager>.Instance);
        private readonly OperationRepairTests.RepairHarness _repairs;

        /// <summary>A harness whose removals run with a real repair owner and tracker, as the controllers run them.</summary>
        public static async Task<RemovalHarness> CreateAsync(TestDatabase database, string gameName)
        {
            string root = Path.Combine(Path.GetTempPath(), "lm-named-argument-" + Guid.NewGuid().ToString("N"));
            OperationRepairTests.RepairHarness repairs =
                await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(root, "state"));
            return new RemovalHarness(root, repairs, database, gameName);
        }

        private RemovalHarness(string root, OperationRepairTests.RepairHarness repairs, TestDatabase database, string gameName)
        {
            _root = root;
            _repairs = repairs;
            var cachePath = Path.Combine(_root, "cache");
            var logPath = Path.Combine(_root, "logs");
            Directory.CreateDirectory(cachePath);
            Directory.CreateDirectory(logPath);

            var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)pathResolver).Root = _root;

            File.WriteAllText(Path.Combine(_root, "stored-name"), gameName);
            var script =
                "#!/bin/bash\n"
                // As clap reads them: before "--" an entry that begins with "-" is a flag and an
                // unknown one ends the run; every entry after "--" is a value.
                + "values=(); count=0\n"
                + "while (($#)); do\n"
                + "  case \"$1\" in\n"
                + "    --) shift; values+=(\"$@\"); break ;;\n"
                + "    --count-only) count=1 ;;\n"
                + "    --progress|-p|--skip-db-delete|--key-scheme=*|--slice-size=*|--datasource=*|--operation-id=*|--game-key=*|--epic-app-id=*|--newest-log-entry-id=*|--service=*|--removal-mode=*|--key-index=*) ;;\n"
                + "    --key-scheme|--slice-size|--datasource|--operation-id|--game-key|--epic-app-id|--newest-log-entry-id|--service|--removal-mode|--key-index)\n"
                + "      [[ $2 == -* ]] && { echo \"error: a value is required for '$1'\" >&2; exit 2; }; shift ;;\n"
                + "    -*) echo \"error: unexpected argument '$1' found\" >&2; exit 2 ;;\n"
                + "    *) values+=(\"$1\") ;;\n"
                + "  esac\n"
                + "  shift\n"
                + "done\n"
                + "found=0\n"
                + "[ \"${values[2]}\" = \"$(cat \"$(dirname \"$0\")/stored-name\")\" ] && found=" + FilesOfTheGame + "\n"
                + "if ((count)); then\n"
                + "  printf '{\"cache_files_found\":%s,\"bytes_found\":%s}' \"$found\" \"$((found * 1024))\" > \"${values[3]}\"\n"
                + "else\n"
                + "  printf '{\"steam_app_id\":0,\"service_name\":\"test\",\"cache_files_deleted\":%s,\"total_bytes_freed\":%s,\"database_entries_deleted\":0,\"purge_urls\":[]}' \"$found\" \"$((found * 1024))\" > \"${values[3]}\"\n"
                + "fi\n";
            foreach (var remover in new[]
                     {
                         pathResolver.GetRustNamedGameRemoverPath(Service),
                         pathResolver.GetRustEpicRemoverPath(),
                         pathResolver.GetRustServiceRemoverPath()
                     }.Distinct(StringComparer.Ordinal))
            {
                File.WriteAllText(remover, script);
                File.SetUnixFileMode(
                    remover,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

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
            var datasourceService = new DatasourceService(
                configuration,
                pathResolver,
                NullLogger<DatasourceService>.Instance);
            var capabilityService = new DatasourceCapabilityService(datasourceService);
            UnifiedOperationTracker operationTracker = repairs.Tracker;
            var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
            var stateService = DispatchProxy.Create<IStateService, NullReturningProxy>();
            OperationStateService operationState = repairs.Owner;
            Tracker = operationTracker;
            Notifications = notifications;

            Rust = new RecordingRustProcessHelper(_processManager, pathResolver, operationTracker)
            {
                OomGroupPath = Path.Combine(_root, "memory.oom.group")
            };
            var detection = new GameCacheDetectionService(
                NullLogger<GameCacheDetectionService>.Instance,
                pathResolver,
                operationState,
                database.Factory,
                new GameCacheDetectionDataService(database.Factory, NullLogger<GameCacheDetectionDataService>.Instance),
                evictedDetectionPreservationService: null!,
                unknownGameResolutionService: null!,
                Rust,
                notifications,
                datasourceService,
                capabilityService,
                operationTracker,
                CacheScanGateHarness.Idle(),
                stateService,
                DispatchProxy.Create<IOperationConflictChecker, NullReturningProxy>(),
                new BattleNetMappingStartupResolveService(
                    new BattleNetMappingService(
                        database.Factory,
                        notifications,
                        operationTracker,
                        NullLogger<BattleNetMappingService>.Instance),
                    NullLogger<BattleNetMappingStartupResolveService>.Instance));

            Manager = new CacheManagementService(
                configuration,
                NullLogger<CacheManagementService>.Instance,
                pathResolver,
                Rust,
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
                new UnmappedFileRemovalTests.ScriptedImporter());
        }

        public RecordingRustProcessHelper Rust { get; }

        public CacheManagementService Manager { get; }

        public UnifiedOperationTracker Tracker { get; }

        public ISignalRNotificationService Notifications { get; }

        public async ValueTask DisposeAsync()
        {
            await _repairs.DisposeAsync();
            _processManager.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>Runs each launch for real and keeps its start info, so a test reads how it was built.</summary>
    private sealed class RecordingRustProcessHelper(
        ProcessManager processManager,
        IPathResolver pathResolver,
        IUnifiedOperationTracker operationTracker)
        : RustProcessHelper(
            NullLogger<RustProcessHelper>.Instance,
            processManager,
            pathResolver,
            operationTracker)
    {
        public List<ProcessStartInfo> Launches { get; } = [];

        public override Task<ProcessExecutionResult> ExecuteTrackedProcessWithProgressEventsAsync(
            ProcessStartInfo launch,
            Guid? operationId,
            Func<RustProgressEvent, Task>? onProgressEvent,
            string processLabel = "rust",
            CancellationToken cancellationToken = default)
        {
            Launches.Add(launch);
            return base.ExecuteTrackedProcessWithProgressEventsAsync(
                launch,
                operationId,
                onProgressEvent,
                processLabel,
                cancellationToken);
        }
    }
}
