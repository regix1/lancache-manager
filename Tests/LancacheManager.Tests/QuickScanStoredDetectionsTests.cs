using System.Diagnostics;
using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.EventWindowLinkTests;
using static LancacheManager.Tests.GameDetectionDuplicateRowTests;
using DetectionRun = LancacheManager.Tests.GameDetectionVisibilityRaceTests.DetectionRun;
using DetectionPage = LancacheManager.Core.Services.GameCacheDetectionService.DetectionOperationResponse;

namespace LancacheManager.Tests;

/// <summary>
/// A Quick Scan measures only the games no stored row names, so everything the last scan stored has to
/// come through it unchanged: the services, the Unmapped list, each game's size and its evicted mark. A full
/// scan measures everything again, but a cache folder it finds empty beside a filled one, as when its disk is
/// not mounted, says nothing about the games stored there.
/// </summary>
public sealed class QuickScanStoredDetectionsTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    // A cached depot as the log knows it: whose app it is comes from the owner row stored for the depot.
    private sealed record CachedDepot(long DepotId, int Files, ulong Bytes);

    [Fact]
    public async Task AQuickScanKeepsTheServicesTheUnmappedListAndEachGamesSizeAsync()
    {
        var wrong = new List<string>();

        // Nothing is stored yet, so the scan measures the services too.
        await using (DetectionRun first = await DetectionRun.CreateAsync())
        {
            PutOnDisk(first, new CachedDepot(731, 10, 1000));
            await SeedAsync(first.Database, Owner(731, 730, "Some Game"));

            DetectionPage page = await QuickScanAsync(first);

            AddDifference(wrong, "the first scan, games", ["730: 10 files, 1000 bytes"], Games(page));
            AddDifference(wrong, "the first scan, services", ["wsus: 7 files, 700 bytes"], Services(page));
        }

        // Three unknown depots, one of which has an owner by now.
        await using (DetectionRun named = await DetectionRun.CreateAsync())
        {
            PutOnDisk(named, new CachedDepot(9001, 10, 1000), new CachedDepot(9002, 2, 200), new CachedDepot(9003, 3, 300));
            await SeedAsync(
                named.Database,
                NewUnknownDepotRow(9001, 1000, 10),
                NewUnknownDepotRow(9002, 200, 2),
                NewUnknownDepotRow(9003, 300, 3),
                new CachedServiceDetection { ServiceName = "wsus", CacheFilesFound = 7, TotalSizeBytes = 700 },
                new CachedDetectionSummary
                {
                    UnmappedServicesJson = JsonSerializer.Serialize(
                        new List<UnmappedService> { new() { Service = "riot", FileCount = 4, TotalSizeBytes = 400 } })
                },
                Owner(9001, 4000, "Some Game"));

            DetectionPage page = await QuickScanAsync(named);

            AddDifference(
                wrong,
                "three unknown games with one name, games",
                ["4000: 10 files, 1000 bytes", "9002: 2 files, 200 bytes", "9003: 3 files, 300 bytes"],
                Games(page));
            AddDifference(wrong, "three unknown games with one name, services", ["wsus: 7 files, 700 bytes"], Services(page));
            AddDifference(
                wrong,
                "three unknown games with one name, Unmapped list",
                ["riot: 4 files, 400 bytes"],
                (page.UnmappedServices ?? []).Select(entry => $"{entry.Service}: {entry.FileCount} files, {entry.TotalSizeBytes} bytes"));
        }

        // One unknown depot gets an owner whose game has no row of its own. The owner row may carry no app
        // name, and earlier scans may have tried the depot in vain.
        foreach ((string name, string? appName, int scansBeforeTheOwner) in new (string, string?, int)[]
        {
            ("one unknown game with a name", "Some Game", 0),
            ("one unknown game whose owner has no app name", null, 0),
            ("one unknown game named after three scans in vain", "Some Game", 3)
        })
        {
            await using DetectionRun single = await DetectionRun.CreateAsync();
            PutOnDisk(single, new CachedDepot(731, 10, 1000));
            await SeedAsync(single.Database, NewUnknownDepotRow(731, 1000, 10));
            for (int scan = 0; scan < scansBeforeTheOwner; scan++)
            {
                await QuickScanAsync(single);
            }
            await SeedAsync(single.Database, Owner(731, 730, appName));

            DetectionPage page = await QuickScanAsync(single);

            AddDifference(wrong, $"{name}, games", ["730: 10 files, 1000 bytes"], Games(page));
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task AQuickScanLeavesEvictedGamesEvictedUnlessItMeasuresThemAsync()
    {
        await using DetectionRun run = await DetectionRun.CreateAsync();
        // The Steam game 440, the Epic game and the Battle.net game have no files left; 730 was downloaded again.
        PutOnDisk(run, new CachedDepot(731, 10, 1000));
        CachedGameDetection battleNet = NewRow(0, "Evicted Battle.net Game", "blizzard", null, isEvicted: true);
        battleNet.BattleNetAppId = "wow";
        CachedGameDetection[] evicted =
        [
            NewRow(440, "Evicted Steam Game", "steam", null, isEvicted: true),
            NewRow(0, "Evicted Epic Game", "epicgames", "epic-app", isEvicted: true),
            battleNet,
            NewRow(730, "Game Downloaded Again", "steam", null, isEvicted: true)
        ];
        // An eviction sets the mark and the size, and leaves the file count of the last scan.
        foreach (CachedGameDetection row in evicted)
        {
            row.CacheFilesFound = 1200;
        }
        await SeedAsync(run.Database, [.. evicted, Owner(731, 730, "Game Downloaded Again")]);

        DetectionPage page = await QuickScanAsync(run);

        var wrong = new List<string>();
        AddDifference(
            wrong,
            "the cached games after a Quick Scan",
            ["Game Downloaded Again: 10 files, 1000 bytes"],
            page.Games!.Where(game => !game.IsEvicted)
                .Select(game => $"{game.GameName}: {game.CacheFilesFound} files, {game.TotalSizeBytes} bytes"));
        AddDifference(
            wrong,
            "the evicted games after a Quick Scan",
            ["Evicted Battle.net Game", "Evicted Epic Game", "Evicted Steam Game"],
            page.Games!.Where(game => game.IsEvicted).Select(game => game.GameName));
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task AFullScanKeepsTheRowsOfAnEmptyFolderAsync()
    {
        await using TwoFolderScan scan = await TwoFolderScan.CreateAsync();
        await SeedBothFoldersAsync(scan);
        scan.Found["second"] = (
            [Found(100, "In Both Folders", 2, 2000), Found(400, "Only In Second", 6, 6000)],
            [new ServiceCacheInfo { ServiceName = "origin", CacheFilesFound = 3, TotalSizeBytes = 30 }]);

        (OperationRun run, DetectionPage page) = await scan.ScanAsync();

        var wrong = new List<string>();
        AddDifference(
            wrong,
            "games",
            [
                "Epic Game: 4 files, 4000 bytes in default",
                "In Both Folders: 2 files, 2000 bytes in default, second",
                "Only In Default: 3 files, 3000 bytes in default",
                "Only In Second: 6 files, 6000 bytes in second",
                "Warcraft: 5 files, 5000 bytes in default"
            ],
            GamesByFolder(page));
        AddDifference(
            wrong,
            "services",
            ["origin: 3 files, 30 bytes in default, second", "wsus: 7 files, 700 bytes in default"],
            ServicesByFolder(page));
        AddDifference(wrong, "warnings", [$"common.notifications.warnings.cacheFoldersEmpty {scan.CacheFolder("default")}"], Warnings(run));
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
        Assert.Equal(OperationStatus.Completed.ToWireString(), run.Status);
    }

    [Fact]
    public async Task AFullScanThatFindsEveryFolderEmptyFailsAndKeepsTheListAsync()
    {
        await using TwoFolderScan scan = await TwoFolderScan.CreateAsync();
        await SeedBothFoldersAsync(scan);

        (OperationRun run, DetectionPage page) = await scan.ScanAsync();

        Assert.Equal(OperationStatus.Failed.ToWireString(), run.Status);
        Assert.Empty(run.Warnings);
        AssertStoredRowsUnchanged(page);
    }

    // Without a mounted disk the scan finds no service either, so the services stay also when no cached game is stored.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFullScanThatFindsEveryFolderEmptyKeepsTheServicesAsync(bool evictedGameStored)
    {
        await using TwoFolderScan scan = await TwoFolderScan.CreateAsync();
        await SeedAsync(
            scan.Database,
            new CachedServiceDetection { ServiceName = "wsus", CacheFilesFound = 7, TotalSizeBytes = 700, DatasourcesJson = "[\"default\"]" },
            Downloaded("default", service: "wsus"));
        if (evictedGameStored)
        {
            await SeedAsync(scan.Database, Stored(NewRow(100, "Evicted Game", "steam", null, isEvicted: true), 1, "default"));
        }

        (OperationRun run, DetectionPage page) = await scan.ScanAsync();

        Assert.Equal(OperationStatus.Failed.ToWireString(), run.Status);
        Assert.Equal(["wsus: 7 files, 700 bytes in default"], ServicesByFolder(page));
    }

    [Fact]
    public async Task AFullScanOfFilledFoldersDropsAGameThatIsGoneAsync()
    {
        await using TwoFolderScan scan = await TwoFolderScan.CreateAsync();
        await SeedBothFoldersAsync(scan);
        scan.Found["default"] = ([Found(200, "Only In Default", 3, 3000)], []);
        scan.Found["second"] = ([Found(400, "Only In Second", 6, 6000)], []);

        (OperationRun run, DetectionPage page) = await scan.ScanAsync();

        var wrong = new List<string>();
        AddDifference(
            wrong,
            "games",
            ["Only In Default: 3 files, 3000 bytes in default", "Only In Second: 6 files, 6000 bytes in second"],
            GamesByFolder(page));
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
        Assert.Empty(run.Warnings);
    }

    [Fact]
    public async Task AQuickScanBesideAnEmptyFolderKeepsTheListWithoutAWarningAsync()
    {
        await using TwoFolderScan scan = await TwoFolderScan.CreateAsync();
        await SeedBothFoldersAsync(scan);
        scan.Found["second"] = ([], []);

        (OperationRun run, DetectionPage page) = await scan.ScanAsync(incremental: true);

        Assert.Equal(OperationStatus.Completed.ToWireString(), run.Status);
        Assert.Empty(run.Warnings);
        AssertStoredRowsUnchanged(page);
    }

    [Fact]
    public async Task AFullScanWarnsOfAnEmptyFolderBesideUnreadableFilesAsync()
    {
        await using TwoFolderScan scan = await TwoFolderScan.CreateAsync();
        await SeedBothFoldersAsync(scan);
        scan.Found["second"] = ([], []);
        scan.UnreadableCacheItems = 2;

        (OperationRun run, _) = await scan.ScanAsync();

        Assert.Equal(
            ["common.notifications.warnings.cacheFoldersEmpty", "common.notifications.warnings.cacheItemsUnreadable"],
            run.Warnings.Select(warning => warning.StageKey).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AFullScanMatchesTheRowsOfAnEmptyFolderByDepotAndWithoutTheCaseOfItsNameAsync()
    {
        await using TwoFolderScan scan = await TwoFolderScan.CreateAsync();
        CachedGameDetection byDepot = Stored(NewRow(500, "Known By Its Depot", "steam", null, isEvicted: false), 5, "default");
        byDepot.DepotIdsJson = "[501]";
        await SeedAsync(
            scan.Database,
            Stored(NewUnknownDepotRow(9001, 0), 1, "default"),
            Stored(NewRow(200, "Stored As Default", "steam", null, isEvicted: false), 2, "default"),
            byDepot,
            Downloaded("default", depotId: 9001),
            Downloaded("Default", steamAppId: 200),
            Downloaded("default", depotId: 501));
        // An app may carry the number of an unknown depot, and stays a game of its own.
        scan.Found["second"] = ([Found(9001, "App With The Depot's Number", 6, 6000)], []);

        (OperationRun run, DetectionPage page) = await scan.ScanAsync();

        var wrong = new List<string>();
        AddDifference(
            wrong,
            "games",
            [
                "App With The Depot's Number: 6 files, 6000 bytes in second",
                "Known By Its Depot: 5 files, 5000 bytes in default",
                "Stored As Default: 2 files, 2000 bytes in default",
                "Unknown Game (Depot 9001): 1 files, 1000 bytes in default"
            ],
            GamesByFolder(page));
        AddDifference(wrong, "warnings", [$"common.notifications.warnings.cacheFoldersEmpty {scan.CacheFolder("default")}"], Warnings(run));
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task AGameGoneFromTheFilledFolderKeepsOnlyTheEmptyOneAsync()
    {
        await using TwoFolderScan scan = await TwoFolderScan.CreateAsync();
        await SeedAsync(
            scan.Database,
            Stored(NewRow(100, "In Both Folders", "steam", null, isEvicted: false), 1, "default", "second"),
            // Downloaded into the first folder after the last scan, so its row does not name that folder yet.
            Stored(NewRow(200, "Named Second", "steam", null, isEvicted: false), 2, "second"),
            Stored(NewRow(400, "Only In Second", "steam", null, isEvicted: false), 4, "second"),
            Downloaded("default", steamAppId: 100),
            Downloaded("second", steamAppId: 100),
            Downloaded("default", steamAppId: 200),
            Downloaded("second", steamAppId: 400));
        scan.Found["second"] = ([], []);

        (_, DetectionPage page) = await scan.ScanAsync();

        var wrong = new List<string>();
        AddDifference(
            wrong,
            "games",
            ["In Both Folders: 1 files, 1000 bytes in default", "Named Second: 2 files, 2000 bytes in default"],
            GamesByFolder(page));
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    // Games and services that the last scan stored, with the downloads that put them on the disk.
    private static Task SeedBothFoldersAsync(TwoFolderScan scan)
    {
        CachedGameDetection warcraft = Stored(NewRow(0, "Warcraft", "blizzard", null, isEvicted: false), 5, "default");
        warcraft.BattleNetAppId = "wow";
        Download epicDownload = Downloaded("default", service: "epicgames");
        epicDownload.EpicAppId = "epic-app";
        Download warcraftDownload = Downloaded("default", service: "Blizzard");
        warcraftDownload.BattleNetAppId = "wow";
        warcraftDownload.GameName = "Warcraft";
        return SeedAsync(
            scan.Database,
            Stored(NewRow(100, "In Both Folders", "steam", null, isEvicted: false), 9, "default", "second"),
            Stored(NewRow(200, "Only In Default", "steam", null, isEvicted: false), 3, "default"),
            Stored(NewRow(400, "Only In Second", "steam", null, isEvicted: false), 6, "second"),
            Stored(NewRow(0, "Epic Game", "epicgames", "epic-app", isEvicted: false), 4, "default"),
            warcraft,
            new CachedServiceDetection { ServiceName = "wsus", CacheFilesFound = 7, TotalSizeBytes = 700, DatasourcesJson = "[\"default\"]" },
            new CachedServiceDetection { ServiceName = "origin", CacheFilesFound = 8, TotalSizeBytes = 80, DatasourcesJson = "[\"default\",\"second\"]" },
            Downloaded("default", steamAppId: 100),
            Downloaded("second", steamAppId: 100),
            Downloaded("default", steamAppId: 200),
            Downloaded("second", steamAppId: 400),
            epicDownload,
            warcraftDownload,
            Downloaded("default", service: "wsus"),
            Downloaded("default", service: "origin"),
            Downloaded("second", service: "origin"));
    }

    private static void AssertStoredRowsUnchanged(DetectionPage page)
    {
        var wrong = new List<string>();
        AddDifference(
            wrong,
            "games",
            [
                "Epic Game: 4 files, 4000 bytes in default",
                "In Both Folders: 9 files, 9000 bytes in default, second",
                "Only In Default: 3 files, 3000 bytes in default",
                "Only In Second: 6 files, 6000 bytes in second",
                "Warcraft: 5 files, 5000 bytes in default"
            ],
            GamesByFolder(page));
        AddDifference(
            wrong,
            "services",
            ["origin: 8 files, 80 bytes in default, second", "wsus: 7 files, 700 bytes in default"],
            ServicesByFolder(page));
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    internal static CachedGameDetection Stored(CachedGameDetection row, int files, params string[] datasources)
    {
        row.CacheFilesFound = files;
        row.TotalSizeBytes = (ulong)files * 1000;
        row.DatasourcesJson = JsonSerializer.Serialize(datasources);
        return row;
    }

    internal static Download Downloaded(string datasource, long? steamAppId = null, long? depotId = null, string service = "steam")
    {
        Download download = CacheScanDetectionPhaseTests.ClearedDownload("10.0.0.5", datasource, DateTime.UtcNow, steamAppId, service);
        download.DepotId = depotId;
        return download;
    }

    private static GameCacheInfo Found(long steamAppId, string gameName, int files, ulong bytes)
        => new() { SteamAppId = steamAppId, GameName = gameName, Service = "steam", CacheFilesFound = files, TotalSizeBytes = bytes };

    internal static IEnumerable<string> GamesByFolder(DetectionPage page)
        => page.Games!.Where(game => !game.IsEvicted).Select(game =>
            $"{game.GameName}: {game.CacheFilesFound} files, {game.TotalSizeBytes} bytes in {string.Join(", ", game.Datasources.Order(StringComparer.Ordinal))}");

    private static IEnumerable<string> ServicesByFolder(DetectionPage page)
        => page.Services!.Where(service => !service.IsEvicted).Select(service =>
            $"{service.ServiceName}: {service.CacheFilesFound} files, {service.TotalSizeBytes} bytes in {string.Join(", ", service.Datasources.Order(StringComparer.Ordinal))}");

    private static IEnumerable<string> Warnings(OperationRun run)
        => run.Warnings.Select(warning => $"{warning.StageKey} {warning.Context["folders"]}");

    // The scanner's own rule: a depot with an owner row is measured as that app and any other depot as an
    // unknown game under its depot number, unless the scan was told to leave that number out.
    private static void PutOnDisk(DetectionRun run, params CachedDepot[] depots)
        => run.Measure = (leftOut, skipServices) =>
        {
            using AppDbContext context = run.CreateContext();
            var games = new List<GameCacheInfo>();
            foreach (CachedDepot depot in depots)
            {
                SteamDepotMapping? owner = context.SteamDepotMappings.SingleOrDefault(row => row.DepotId == depot.DepotId && row.IsOwner);
                long appId = owner?.AppId ?? depot.DepotId;
                if (leftOut.Contains(appId))
                {
                    continue;
                }

                games.Add(new GameCacheInfo
                {
                    SteamAppId = appId,
                    GameName = owner is null ? $"Unknown Game (Depot {depot.DepotId})" : owner.AppName ?? $"App {appId}",
                    IsUnresolvedDepot = owner is null,
                    Service = "steam",
                    CacheFilesFound = depot.Files,
                    TotalSizeBytes = depot.Bytes,
                    DepotIds = [(uint)depot.DepotId]
                });
            }

            List<ServiceCacheInfo> services = skipServices
                ? []
                : [new ServiceCacheInfo { ServiceName = "wsus", CacheFilesFound = 7, TotalSizeBytes = 700 }];
            return (games, services);
        };

    // Runs one Quick Scan to its end and returns what the Games on Disk page then loads.
    private static async Task<DetectionPage> QuickScanAsync(DetectionRun run)
    {
        Guid id = (await run.Detection.StartDetectionAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual), incremental: true))!.Value;
        OperationInfo ended = await run.WaitForTerminalAsync(id).WaitAsync(Bound);
        Assert.Equal(OperationStatus.Completed, ended.Status);
        return Assert.IsType<DetectionPage>(await run.Detection.GetCachedDetectionAsync(CancellationToken.None).WaitAsync(Bound));
    }

    private static SteamDepotMapping Owner(long depotId, long appId, string? appName)
        => new() { DepotId = depotId, AppId = appId, AppName = appName, IsOwner = true };

    private static IEnumerable<string> Games(DetectionPage page)
        => page.Games!.Select(game => $"{game.SteamAppId}: {game.CacheFilesFound} files, {game.TotalSizeBytes} bytes");

    private static IEnumerable<string> Services(DetectionPage page)
        => (page.Services ?? []).Select(service => $"{service.ServiceName}: {service.CacheFilesFound} files, {service.TotalSizeBytes} bytes");

    private static void AddDifference(List<string> wrong, string what, string[] expected, IEnumerable<string> shown)
    {
        List<string> sorted = shown.Order(StringComparer.Ordinal).ToList();
        if (!sorted.SequenceEqual(expected))
        {
            wrong.Add($"{what}: expected [{string.Join(", ", expected)}] but the page shows [{string.Join(", ", sorted)}]");
        }
    }

    /// <summary>
    /// The shipped game scan over the cache folders of the datasources "default" and "second" on a real test
    /// database. A stand-in for the scanner reports what <see cref="Found"/> holds for a folder; a folder with
    /// no entry there is empty, as the mount point of a missing disk is.
    /// </summary>
    internal sealed class TwoFolderScan : IAsyncDisposable
    {
        private readonly string _root;
        private readonly OperationRepairTests.RepairHarness _repairs;
        private readonly GameCacheDetectionService _detection;

        private TwoFolderScan(string root, TestDatabase database, OperationRepairTests.RepairHarness repairs)
        {
            _root = root;
            _repairs = repairs;
            Database = database;
            var paths = new AuthCredentialFormatTests.TempDirPathResolver(root);
            var settings = new Dictionary<string, string?>();
            foreach ((int index, string name) in new[] { (0, "default"), (1, "second") })
            {
                string logs = Path.Combine(root, name, "logs");
                Directory.CreateDirectory(logs);
                File.WriteAllText(Path.Combine(logs, "access.log"), string.Empty);
                Directory.CreateDirectory(CacheFolder(name));
                settings[$"LanCache:DataSources:{index}:Name"] = name;
                settings[$"LanCache:DataSources:{index}:LogPath"] = logs;
                settings[$"LanCache:DataSources:{index}:CachePath"] = CacheFolder(name);
            }
            var datasources = new DatasourceService(
                new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
                paths,
                NullLogger<DatasourceService>.Instance);
            Assert.Equal(2, datasources.GetDatasources().Count);
            string scanner = paths.GetRustGameDetectorPath();
            Directory.CreateDirectory(Path.GetDirectoryName(scanner)!);
            File.WriteAllText(scanner, string.Empty);
            var rust = new UnmappedFileRemovalTests.ScriptedRust(paths, repairs.Tracker)
            {
                OnRun = async (process, _, _, _) =>
                {
                    await UnmappedFileRemovalTests.Run.WriteReportAsync(process, ReportOf(process));
                    return new ProcessExecutionResult { ExitCode = 0 };
                }
            };
            var notifications = new ScheduledRunReporterTests.CapturingNotificationService();
            _detection = new GameCacheDetectionService(
                NullLogger<GameCacheDetectionService>.Instance,
                paths,
                repairs.Owner,
                database.Factory,
                new GameCacheDetectionDataService(database.Factory, NullLogger<GameCacheDetectionDataService>.Instance),
                evictedDetectionPreservationService: null!,
                new UnknownGameResolutionService(database.Factory, NullLogger<UnknownGameResolutionService>.Instance),
                rust,
                notifications,
                datasources,
                new DatasourceCapabilityService(datasources),
                repairs.Tracker,
                CacheScanGateHarness.Idle(),
                repairs.StateService,
                new OperationConflictChecker(repairs.Tracker, repairs.Owner, NullLogger<OperationConflictChecker>.Instance),
                new BattleNetMappingStartupResolveService(
                    new BattleNetMappingService(
                        database.Factory,
                        notifications,
                        repairs.Tracker,
                        NullLogger<BattleNetMappingService>.Instance),
                    NullLogger<BattleNetMappingStartupResolveService>.Instance));
        }

        public TestDatabase Database { get; }

        /// <summary>What the scanner finds in the cache folder of each datasource that is not empty.</summary>
        public Dictionary<string, (GameCacheInfo[] Games, ServiceCacheInfo[] Services)> Found { get; } = [];

        public int UnreadableCacheItems { get; set; }

        public static async Task<TwoFolderScan> CreateAsync()
        {
            string root = Path.Combine(Path.GetTempPath(), "lcm-two-folder-scan", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return new TwoFolderScan(
                root,
                await TestDatabase.CreateAsync(),
                await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(root, "state")));
        }

        public string CacheFolder(string datasource) => Path.Combine(_root, datasource, "cache");

        /// <summary>Runs one scan to its end and returns it with what the Games on Disk page then loads.</summary>
        public async Task<(OperationRun Run, DetectionPage Page)> ScanAsync(bool incremental = false)
        {
            Guid id = (await _detection.StartDetectionAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual), incremental))!.Value;
            DateTime deadline = DateTime.UtcNow + Bound;
            while (_repairs.Tracker.GetOperation(id) is not { } operation || !operation.Status.IsTerminal())
            {
                Assert.True(DateTime.UtcNow < deadline, "the scan did not end");
                await Task.Delay(25);
            }
            OperationRun ended = Assert.Single(_repairs.Tracker.GetRuns().Runs, run => run.OperationId == id);
            return (ended, Assert.IsType<DetectionPage>(await _detection.GetCachedDetectionAsync(CancellationToken.None).WaitAsync(Bound)));
        }

        public async ValueTask DisposeAsync()
        {
            await _repairs.DisposeAsync();
            _detection.Dispose();
            await Database.DisposeAsync();
            Directory.Delete(_root, recursive: true);
        }

        // A quick scan walks no folder, so its report carries no count of indexed files.
        private Dictionary<string, object> ReportOf(ProcessStartInfo process)
        {
            string folder = UnmappedFileRemovalTests.Run.QuotedArgument(process, 0);
            bool filled = Found.TryGetValue(
                Path.GetFileName(Path.GetDirectoryName(folder)!),
                out (GameCacheInfo[] Games, ServiceCacheInfo[] Services) found);
            var report = new Dictionary<string, object>
            {
                ["games"] = filled ? found.Games : [],
                ["services"] = filled ? found.Services : []
            };
            if (!process.Arguments.Contains("--incremental", StringComparison.Ordinal))
            {
                report["indexed_cache_files"] = filled ? 1 : 0;
                report["unreadable_cache_items"] = UnreadableCacheItems;
            }
            return report;
        }
    }
}
