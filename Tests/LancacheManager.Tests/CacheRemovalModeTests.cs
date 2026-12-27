using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// Persistence, announcement, invalidation, per-run mode stability, stale-recount expiry, and
/// startup cleanup for the Thorough/Fast cache removal mode setting.
/// </summary>
public sealed class CacheRemovalModeTests : IDisposable
{
    private readonly string _root;

    public CacheRemovalModeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-removal-mode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static SystemController BuildController(
        LancacheManager.Infrastructure.Services.StateService stateService,
        IPathResolver paths,
        ISignalRNotificationService notifications,
        CacheManagementService cacheManagementService) =>
        new(
            stateService,
            new ConfigurationBuilder().Build(),
            NullLogger<SystemController>.Instance,
            pathResolver: paths,
            cacheClearingService: null!,
            steamKit2Service: null!,
            datasourceService: null!,
            notifications,
            userPreferencesService: null!,
            capabilityService: null!,
            nginxLogRotationService: null!,
            cacheManagementService: cacheManagementService,
            dbContextFactory: null!,
            claimWindow: null!);

    private static string FlagValue(System.Diagnostics.ProcessStartInfo launch, string flag)
    {
        var index = launch.ArgumentList.IndexOf(flag);
        Assert.True(index >= 0 && index + 1 < launch.ArgumentList.Count, $"Missing flag {flag} in launch args");
        return launch.ArgumentList[index + 1];
    }

    [Fact]
    public void StateRoundTrip_DefaultsToThoroughAndSurvivesReload()
    {
        var first = CreateStateService(_root);
        Assert.Equal(CacheRemovalMode.Thorough, first.GetCacheRemovalMode());

        first.SetCacheRemovalMode(CacheRemovalMode.Fast);
        Assert.Equal(CacheRemovalMode.Fast, first.GetCacheRemovalMode());

        var reloaded = CreateStateService(_root);
        Assert.Equal(CacheRemovalMode.Fast, reloaded.GetCacheRemovalMode());
    }

    [Fact]
    public async Task PatchSavesModeAndAnnouncesChange_AndGetReadsItAsync()
    {
        var paths = new AuthCredentialFormatTests.TempDirPathResolver(_root);
        var stateService = CreateStateService(_root);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        var cacheService = CacheFileCountContractTests.NewServiceForCountState(
            pathResolver: paths,
            stateService: stateService);
        var controller = BuildController(stateService, paths, notifications, cacheService);

        var initial = Assert.IsType<OkObjectResult>(controller.GetCacheRemovalMode().Result);
        Assert.Equal(CacheRemovalMode.Thorough, Assert.IsType<CacheRemovalModeResponse>(initial.Value).Mode);

        var result = await controller.SetCacheRemovalModeAsync(new CacheRemovalModeRequest { Mode = CacheRemovalMode.Fast });

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(CacheRemovalMode.Fast, stateService.GetCacheRemovalMode());
        var after = Assert.IsType<OkObjectResult>(controller.GetCacheRemovalMode().Result);
        Assert.Equal(CacheRemovalMode.Fast, Assert.IsType<CacheRemovalModeResponse>(after.Value).Mode);
        var announced = Assert.Single(((RecordingNotifications)(object)notifications).Events);
        Assert.Equal("CacheRemovalModeChanged", announced.EventName);
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), announced.Method);
        Assert.Null(announced.Payload);
    }

    [Fact]
    public async Task PatchChangingMode_DiscardsKeptCountAnswersAndKeyIndexFiles_AndSurvivesDeleteFailureAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: true);
        harness.ConfigureCountAndRemovalStandIn();
        harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Fast);

        // Seed a logged row so the service count runs the logged-URL branch.
        await using (var db = await harness.Contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Service = "riot",
                Url = "/channels/public/riot.bundle",
                ClientIp = "10.0.0.10",
                Timestamp = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Count a service and keep its finished answer in the background so a kept background answer exists.
        var countId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: riot",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "service", EntityKey = "riot", EntityName = "riot" },
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "riot");
        Assert.True(harness.Service.TryKeepCountInBackground(countId, countId, "service", "riot"));
        await harness.Service.CountServiceCacheFilesAsync("riot", countId, (_, _) => Task.CompletedTask, CancellationToken.None);
        harness.Tracker.CompleteOperation(countId, success: true);

        Assert.Equal(countId, await harness.Service.FindBackgroundCountAsync("service", "riot"));

        // Place a real key-index file AND a directory matching cache-key-index-*.txt so File.Delete throws deterministically.
        var opsDir = harness.Paths.GetOperationsDirectory();
        var indexFile = Path.Combine(opsDir, "cache-key-index-0123456789ABCDEF.txt");
        await File.WriteAllTextAsync(indexFile, "v1\nend\n");
        var undeletableIndexDir = Path.Combine(opsDir, "cache-key-index-FEDCBA9876543210.txt");
        Directory.CreateDirectory(undeletableIndexDir);

        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        var controller = BuildController((LancacheManager.Infrastructure.Services.StateService)harness.StateService, harness.Paths, notifications, harness.Service);

        var response = await controller.SetCacheRemovalModeAsync(new CacheRemovalModeRequest { Mode = CacheRemovalMode.Thorough });

        Assert.IsType<NoContentResult>(response);
        Assert.Equal(CacheRemovalMode.Thorough, harness.StateService.GetCacheRemovalMode());
        Assert.Null(await harness.Service.FindBackgroundCountAsync("service", "riot"));
        Assert.False(File.Exists(indexFile));
        Assert.True(Directory.Exists(undeletableIndexDir));
        var announced = Assert.Single(((RecordingNotifications)(object)notifications).Events);
        Assert.Equal("CacheRemovalModeChanged", announced.EventName);
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), announced.Method);
    }

    [Fact]
    public async Task RemovalReadsModeOnceAcrossMultipleDatasourcesAndHashesDatasourceNameForKeyIndexAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: false, "alpha-raw", "beta-raw");
        harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);
        await using (var db = await harness.Contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Service = "riot",
                Url = "/channels/public/riot.bundle",
                ClientIp = "10.0.0.11",
                Timestamp = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Game removal: flip mode mid-run during datasource 1 launch; datasource 2 must still receive thorough.
        var launchNumber = 0;
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            launchNumber++;
            if (launchNumber == 1)
            {
                harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Fast);
            }
            WriteRemovalOutput(launch, 1);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        await RemovalRepairHarness.RemoveSteamGameTrackedAsync(harness.Service, harness.Tracker, harness.Notifications, 730);

        Assert.Equal(2, harness.Rust.Launches.Count);
        foreach (var (launch, datasourceName) in harness.Rust.Launches.Zip(["alpha-raw", "beta-raw"]))
        {
            Assert.Equal("thorough", FlagValue(launch, "--removal-mode"));
            var keyIndex = FlagValue(launch, "--key-index");
            var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(datasourceName)));
            Assert.EndsWith($"cache-key-index-{expectedHash}.txt", keyIndex, StringComparison.Ordinal);
            Assert.DoesNotContain(datasourceName, Path.GetFileName(keyIndex), StringComparison.Ordinal);
        }

        // Service removal: switch mode back to Thorough mid-run while started in Fast; both datasources receive fast.
        harness.Rust.Launches.Clear();
        launchNumber = 0;
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            launchNumber++;
            if (launchNumber == 1)
            {
                harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);
            }
            WriteRemovalOutput(launch, 1);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        await RemovalRepairHarness.RemoveServiceTrackedAsync(harness.Service, harness.Tracker, harness.Notifications, "riot");

        Assert.Equal(2, harness.Rust.Launches.Count);
        Assert.All(harness.Rust.Launches, launch => Assert.Equal("fast", FlagValue(launch, "--removal-mode")));
    }

    [Fact]
    public async Task RunningCountMarkedStaleByModeChange_RecountsInNewModeAndLeavesStaleAttemptExpiryUnsetAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: false, "alpha", "beta");
        harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);

        var countId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: 730",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "steam", EntityKey = "730", EntityName = "Counter-Strike" },
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "Counter-Strike");

        DateTime? expiryAfterStaleAttempt = DateTime.MaxValue;
        var launchNumber = 0;
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            launchNumber++;
            if (launchNumber == 1)
            {
                // Change mode during attempt 1's first datasource and discard kept count work,
                // marking this walk stale.
                harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Fast);
                harness.Service.DiscardKeptCountWork();
                WriteCountOutput(launch, 99);
            }
            else if (launchNumber == 2)
            {
                // Attempt 2 starts here (attempt 1 broke before datasource 2 because walk.IsStale was true).
                expiryAfterStaleAttempt = harness.Tracker.GetOperation(countId)!.ResultExpiresAt;
                WriteCountOutput(launch, 3);
            }
            else
            {
                WriteCountOutput(launch, 4);
            }
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        var total = await harness.Service.CountGameCacheFilesAsync(
            730,
            countId,
            (_, _) => Task.CompletedTask,
            CancellationToken.None);

        Assert.Equal(7, total);
        Assert.Null(expiryAfterStaleAttempt);
        Assert.Equal(3, harness.Rust.Launches.Count);
        Assert.Equal("thorough", FlagValue(harness.Rust.Launches[0], "--removal-mode"));
        Assert.Equal("fast", FlagValue(harness.Rust.Launches[1], "--removal-mode"));
        Assert.Equal("fast", FlagValue(harness.Rust.Launches[2], "--removal-mode"));

        var op = harness.Tracker.GetOperation(countId)!;
        Assert.NotNull(op.ResultExpiresAt);
        var state = harness.Service.GetCacheFileCount(countId);
        Assert.NotNull(state);
        Assert.Equal(7, state.CacheFilesFound);
        Assert.Equal(state.ExpiresAt, op.ResultExpiresAt);
        Assert.Null(state.RemovalPath);
    }

    [Fact]
    public void CleanupOperationFiles_RemovesOldKeyIndexAndTmpFilesAndKeepsFreshOnes()
    {
        var paths = new AuthCredentialFormatTests.TempDirPathResolver(_root);
        var opsDir = paths.GetOperationsDirectory();

        var oldIndex = Path.Combine(opsDir, "cache-key-index-OLD001.txt");
        var freshIndex = Path.Combine(opsDir, "cache-key-index-NEW001.txt");
        var oldTmp = Path.Combine(opsDir, ".tmpOLD123");
        var freshTmp = Path.Combine(opsDir, ".tmpNEW456");

        File.WriteAllText(oldIndex, "old");
        File.WriteAllText(freshIndex, "fresh");
        File.WriteAllText(oldTmp, "old tmp");
        File.WriteAllText(freshTmp, "fresh tmp");

        var oldTime = DateTime.UtcNow.AddHours(-48);
        File.SetLastWriteTimeUtc(oldIndex, oldTime);
        File.SetLastWriteTimeUtc(oldTmp, oldTime);

        var deleted = paths.CleanupOperationFiles(maxAgeHours: 24);

        Assert.Equal(2, deleted);
        Assert.False(File.Exists(oldIndex));
        Assert.False(File.Exists(oldTmp));
        Assert.True(File.Exists(freshIndex));
        Assert.True(File.Exists(freshTmp));
    }
}
