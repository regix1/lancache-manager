using System.Diagnostics;
using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;
using static LancacheManager.Tests.UnmappedFileRemovalTests;

namespace LancacheManager.Tests;

/// <summary>
/// Covers the Thorough no-log whole-service count and scoped unmapped-file removal paths,
/// mode-switch recounting across branches, disk-summary refresh counts, metrics, row cleanup,
/// and all endings of the D6 table owned by the service layer.
/// </summary>
public sealed class NoLogServiceRemovalTests
{
    internal static async Task SeedServiceDetectionAndPrefillAsync(
        TestDbContextFactory contexts,
        string serviceName,
        ulong totalSizeBytes = 8192,
        bool addDownload = false,
        bool addPrefill = false)
    {
        await using var db = await contexts.CreateDbContextAsync();
        db.CachedServiceDetections.Add(new CachedServiceDetection
        {
            ServiceName = serviceName,
            CacheFilesFound = 4,
            TotalSizeBytes = totalSizeBytes,
            SampleUrlsJson = "[]",
            DatasourcesJson = "[\"default\"]",
            LastDetectedUtc = DateTime.UtcNow,
            CreatedAtUtc = DateTime.UtcNow
        });

        if (addDownload)
        {
            db.Downloads.Add(new Download
            {
                Service = serviceName,
                ClientIp = "10.0.0.1",
                StartTimeUtc = DateTime.UtcNow,
                Datasource = "default"
            });
        }

        if (addPrefill && serviceName.ToPrefillPlatform() is { } platform)
        {
            db.PrefillCachedApps.Add(new PrefillCachedApp
            {
                Platform = platform,
                AppId = "730",
                AppName = "Test Game",
                CachedAtUtc = DateTime.UtcNow
            });
            if (platform == PrefillPlatform.Steam)
            {
                db.PrefillCachedDepots.Add(new PrefillCachedDepot
                {
                    AppId = 730,
                    DepotId = 731,
                    ManifestId = 1,
                    CachedAtUtc = DateTime.UtcNow
                });
            }
        }

        await db.SaveChangesAsync();
    }

    private static Dictionary<string, object?> ScopedCountReport(string service, int files, long bytes) => new()
    {
        ["total_games_detected"] = 0,
        ["total_services_detected"] = 0,
        ["indexed_cache_files"] = Math.Max(1, files),
        ["games"] = Array.Empty<GameCacheInfo>(),
        ["services"] = Array.Empty<ServiceCacheInfo>(),
        ["unmapped_eligible"] = new[]
        {
            new UnmappedService { Service = service, FileCount = files, TotalSizeBytes = checked((ulong)bytes) }
        },
        ["unmapped_services"] = Array.Empty<UnmappedService>(),
        ["unmapped_removed_files"] = 0,
        ["unmapped_removed_bytes"] = 0,
        ["unmapped_remove_failures"] = 0,
        ["unmapped_over_limit"] = false
    };

    internal sealed class SummaryRefreshInterceptor : SaveChangesInterceptor
    {
        public int RefreshCount { get; private set; }
        public bool ThrowOnRefresh { get; set; }
        public bool ThrowOnDetectionDelete { get; set; }

        /// <summary>Runs once, when the first detection row delete is about to be saved.</summary>
        public Func<Task>? BeforeDetectionDelete { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saving,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (saving.Context is not null)
            {
                var deletesDetection = saving.Context.ChangeTracker.Entries<CachedServiceDetection>()
                    .Any(entry => entry.State == EntityState.Deleted);
                if (deletesDetection && BeforeDetectionDelete is { } beforeDelete)
                {
                    BeforeDetectionDelete = null;
                    await beforeDelete();
                }

                if (ThrowOnDetectionDelete && deletesDetection)
                {
                    throw new InvalidOperationException("Simulated detection row delete failure");
                }

                var isSummaryRefresh = saving.Context.ChangeTracker.Entries<CachedDetectionSummary>()
                    .Any(entry =>
                        entry.State == EntityState.Deleted
                        || (entry.State is EntityState.Added or EntityState.Modified
                            && entry.Property(nameof(CachedDetectionSummary.ComputedAtUtc)).IsModified
                            && entry.Entity.ComputedAtUtc != default));

                if (isSummaryRefresh)
                {
                    RefreshCount++;
                    if (ThrowOnRefresh)
                    {
                        throw new InvalidOperationException("Simulated summary refresh failure");
                    }
                }
            }

            return result;
        }
    }

    internal sealed class ScopedRunFixture : IAsyncDisposable
    {
        private readonly string _root;
        private readonly TestDatabase _database;

        private ScopedRunFixture(string root, TestDatabase database, OperationRepairTests.RepairHarness repairs)
        {
            _root = root;
            _database = database;
            Repairs = repairs;
            Paths = new AuthCredentialFormatTests.TempDirPathResolver(root);
            Rust = new ScriptedRust(Paths, repairs.Tracker);
            Contexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(database.ConnectionString)
                .AddInterceptors(RefreshTracker)
                .Options);
            Store = new GameCacheDetectionDataService(Contexts, Microsoft.Extensions.Logging.Abstractions.NullLogger<GameCacheDetectionDataService>.Instance);

            var settings = new Dictionary<string, string?>
            {
                ["LanCache:LogPath"] = Path.Combine(root, "logs"),
                ["LanCache:CachePath"] = Path.Combine(root, "cache")
            };
            Datasources = new DatasourceService(
                new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
                Paths,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<DatasourceService>.Instance);
            var ds = Datasources.GetDatasources()[0];
            Directory.CreateDirectory(ds.LogPath);
            Directory.CreateDirectory(ds.CachePath);
            File.WriteAllText(Path.Combine(ds.LogPath, "access.log"), string.Empty);

            foreach (var bin in new[] { Paths.GetRustGameDetectorPath(), Paths.GetRustServiceRemoverPath() })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(bin)!);
                File.WriteAllText(bin, string.Empty);
            }

            Tracker = CacheScanGateHarness.TrackerWith(Snapshot, []);
            CacheScanGateHarness.SetField(Tracker, "_reportDueUtc", DateTime.MaxValue);
            var gate = CacheScanGateHarness.GateOver(Tracker);
            var checker = new OperationConflictChecker(
                repairs.Tracker,
                repairs.Owner,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationConflictChecker>.Instance);
            Detection = new GameCacheDetectionService(
                new CapturingLogger<GameCacheDetectionService>(),
                Paths,
                repairs.Owner,
                Contexts,
                Store,
                evictedDetectionPreservationService: null!,
                unknownGameResolutionService: null!,
                Rust,
                Notifications,
                Datasources,
                new DatasourceCapabilityService(Datasources),
                repairs.Tracker,
                gate,
                repairs.StateService,
                checker,
                new BattleNetMappingStartupResolveService(
                    new BattleNetMappingService(
                        Contexts,
                        Notifications,
                        repairs.Tracker,
                        Microsoft.Extensions.Logging.Abstractions.NullLogger<BattleNetMappingService>.Instance),
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<BattleNetMappingStartupResolveService>.Instance));
            Service = CacheFileCountContractTests.NewServiceForCountState(
                repairs.Tracker,
                Notifications,
                Paths,
                Rust,
                Detection,
                repairs.StateService,
                gate,
                repairs.Owner,
                new CapturingLogger<CacheManagementService>(),
                Datasources,
                Importer,
                checker,
                Contexts);
        }

        public OperationRepairTests.RepairHarness Repairs { get; }
        public AuthCredentialFormatTests.TempDirPathResolver Paths { get; }
        public ScriptedRust Rust { get; }
        public ScriptedImporter Importer { get; } = new();
        public DownloadSpeedSnapshot Snapshot { get; } = new();
        public RustSpeedTrackerService Tracker { get; }
        public ScheduledRunReporterTests.CapturingNotificationService Notifications { get; } = new();
        public TestDbContextFactory Contexts { get; }
        public SummaryRefreshInterceptor RefreshTracker { get; } = new();
        public GameCacheDetectionDataService Store { get; }
        public GameCacheDetectionService Detection { get; }
        public CacheManagementService Service { get; }
        public DatasourceService Datasources { get; }

        public SemaphoreSlim CacheLock => (SemaphoreSlim)typeof(CacheManagementService)
            .GetField("_cacheLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(Service)!;

        public static async Task<ScopedRunFixture> CreateAsync(bool fullScan = true)
        {
            var root = Path.Combine(Path.GetTempPath(), "lm-nolog-svc-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var database = await TestDatabase.CreateAsync();
            var repairs = await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(root, "state"), start: false);
            var fixture = new ScopedRunFixture(root, database, repairs);
            if (fullScan)
            {
                repairs.StateService.SetGameDetectionLastFullScan(DateTime.UtcNow);
            }

            await fixture.Store.SaveUnmappedServicesAsync(
                [
                    new UnmappedService { Service = "origin", FileCount = 4, TotalSizeBytes = 4096 },
                    new UnmappedService { Service = "other", FileCount = 2, TotalSizeBytes = 2048 }
                ],
                CancellationToken.None);
            return fixture;
        }

        public async Task<OperationInfo> RunScopedRemovalAsync(
            string? service,
            UnmappedFilesLimits? limits = null)
        {
            var id = (await Service.StartUnmappedFileRemovalAsync(
                limits ?? new UnmappedFilesLimits(10, 1_000_000),
                service))!.Value;
            await Notifications.WhenEventAsync(SignalREvents.UnmappedFileRemovalComplete)
                .WaitAsync(TimeSpan.FromSeconds(10));
            return Repairs.Tracker.GetOperation(id)!;
        }

        public async Task<string?> StoredBucketAsync()
        {
            await using var db = await Contexts.CreateDbContextAsync();
            return (await db.CachedDetectionSummaries.SingleOrDefaultAsync())?.UnmappedServicesJson;
        }

        public async Task<CachedDetectionSummary?> StoredSummaryAsync()
        {
            await using var db = await Contexts.CreateDbContextAsync();
            return await db.CachedDetectionSummaries.SingleOrDefaultAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Repairs.DisposeAsync();
            Detection.Dispose();
            await _database.DisposeAsync();
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    internal static async Task EmitDeleteStartAndReportAsync(
        ProcessStartInfo process,
        Func<RustProgressEvent, Task>? onProgressEvent,
        object report)
    {
        await File.WriteAllTextAsync(
            Run.QuotedArgument(process, 2),
            """{"status":"running","stageKey":"signalr.unmappedRemove.running","percentComplete":92}""",
            CancellationToken.None);
        if (onProgressEvent is not null)
        {
            await onProgressEvent(new RustProgressEvent
            {
                Event = "progress",
                StageKey = "signalr.unmappedRemove.running",
                PercentComplete = 92
            });
        }

        await Run.WriteReportAsync(process, report);
    }

    [Fact]
    public async Task EnsureServiceRemovalAllowedAndDirectRemove_RefuseNoLogAndRefusedNamesAndKeepRowsAsync()
    {
        await using var fixture = await ScopedRunFixture.CreateAsync();
        fixture.Repairs.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);
        await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin", addDownload: true);
        await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "wsus", addDownload: true);

        var needsCount = await Assert.ThrowsAsync<ConflictException>(
            () => fixture.Service.EnsureServiceRemovalAllowedAsync("origin"));
        Assert.Equal("signalr.serviceRemove.noLogNeedsCount", needsCount.StageKey);

        foreach (var refusedName in new[] { "wsus", "microsoft", "windows-update", "a.b" })
        {
            var refused = await Assert.ThrowsAsync<ConflictException>(
                () => fixture.Service.EnsureServiceRemovalAllowedAsync(refusedName));
            Assert.Equal("signalr.serviceRemove.noLogRefused", refused.StageKey);
        }

        var directNeedsCount = await Assert.ThrowsAsync<ConflictException>(
            () => fixture.Service.RemoveServiceFromCacheAsync("origin", null, Guid.NewGuid()));
        Assert.Equal("signalr.serviceRemove.noLogNeedsCount", directNeedsCount.StageKey);

        var directRefused = await Assert.ThrowsAsync<ConflictException>(
            () => fixture.Service.RemoveServiceFromCacheAsync("wsus", null, Guid.NewGuid()));
        Assert.Equal("signalr.serviceRemove.noLogRefused", directRefused.StageKey);

        // Downloads rows and detection rows stayed intact, and no child launched.
        Assert.Empty(fixture.Rust.Launches);
        await using (var db = await fixture.Contexts.CreateDbContextAsync())
        {
            Assert.Equal(2, await db.CachedServiceDetections.CountAsync());
            Assert.Equal(2, await db.Downloads.CountAsync());
        }

        // With a logged row, EnsureServiceRemovalAllowedAsync returns Thorough.
        await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(fixture.Contexts, "origin");
        Assert.Equal(CacheRemovalMode.Thorough, await fixture.Service.EnsureServiceRemovalAllowedAsync("origin"));

        // In Fast mode, returns Fast even without a logged row.
        fixture.Repairs.StateService.SetCacheRemovalMode(CacheRemovalMode.Fast);
        Assert.Equal(CacheRemovalMode.Fast, await fixture.Service.EnsureServiceRemovalAllowedAsync("wsus"));
    }

    [Fact]
    public async Task ThoroughNoLogCount_TakesNoCacheLockPublishesNoLogPathAndRefusesBadNamesAsync()
    {
        await using var fixture = await ScopedRunFixture.CreateAsync();
        fixture.Repairs.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);

        fixture.Rust.OnRun = async (process, _, _, _) =>
        {
            await Run.WriteReportAsync(process, ScopedCountReport("origin", files: 6, bytes: 6144));
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        // Hold _cacheLock across the entire no-log Thorough count: must complete without waiting on _cacheLock.
        await fixture.CacheLock.WaitAsync();
        try
        {
            var countId = fixture.Repairs.Tracker.RegisterOperation(
                OperationType.CacheFileCount,
                "Cache file count: origin",
                new CancellationTokenSource());

            var found = await fixture.Service.CountServiceCacheFilesAsync(
                "origin",
                countId,
                (_, _) => Task.CompletedTask,
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(6, found);
            var state = fixture.Service.GetCacheFileCount(countId);
            Assert.NotNull(state);
            Assert.Equal(ServiceRemovalPath.NoLog, state.RemovalPath);
            Assert.Equal(6, state.CacheFilesFound);
            var args = Assert.Single(fixture.Rust.LaunchArguments);
            var svcIdx = args.ToList().IndexOf("--unmapped-service");
            Assert.True(svcIdx >= 0 && args[svcIdx + 1] == "origin");

            var refused = await Assert.ThrowsAsync<ConflictException>(() =>
                fixture.Service.CountServiceCacheFilesAsync(
                    "wsus",
                    Guid.NewGuid(),
                    (_, _) => Task.CompletedTask,
                    CancellationToken.None));
            Assert.Equal("signalr.serviceRemove.noLogRefused", refused.StageKey);
        }
        finally
        {
            fixture.CacheLock.Release();
        }
    }

    [Fact]
    public async Task ModeChangeDuringNoLogCount_SwitchesBranchesInBothDirectionsAndDuringLockWaitAsync()
    {
        // Direction 1: Thorough -> Fast mid-count publishes logged-URL count (Logged) and never the unmapped number.
        await using (var harness = await CountRunHarness.CreateAsync(reportingTracker: false))
        {
            harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);
            var detector = harness.Paths.GetRustGameDetectorPath();
            Directory.CreateDirectory(Path.GetDirectoryName(detector)!);
            File.WriteAllText(detector, string.Empty);

            var switched = false;
            harness.Rust.OnLaunch = (launch, _, _) =>
            {
                if (launch.ArgumentList.Contains("--unmapped-files"))
                {
                    if (!switched)
                    {
                        switched = true;
                        harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Fast);
                        harness.Service.DiscardKeptCountWork();
                    }
                    File.WriteAllText(launch.ArgumentList[1], JsonSerializer.Serialize(ScopedCountReport("origin", 42, 42_000)));
                }
                else
                {
                    WriteCountOutput(launch, 0);
                }

                return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
            };

            var countId = harness.Tracker.RegisterOperation(
                OperationType.CacheFileCount,
                "Cache file count: origin",
                new CancellationTokenSource());

            var count = await harness.Service.CountServiceCacheFilesAsync(
                "origin", countId, (_, _) => Task.CompletedTask, CancellationToken.None);

            Assert.Equal(0, count);
            var state = harness.Service.GetCacheFileCount(countId);
            Assert.NotNull(state);
            Assert.Equal(ServiceRemovalPath.Logged, state.RemovalPath);
            Assert.Equal(0, state.CacheFilesFound);
        }

        // Direction 2: Fast -> Thorough mid-count publishes label's unmapped count (NoLog) and never logged 0.
        await using (var harness = await CountRunHarness.CreateAsync(reportingTracker: false))
        {
            harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Fast);
            var detector = harness.Paths.GetRustGameDetectorPath();
            Directory.CreateDirectory(Path.GetDirectoryName(detector)!);
            File.WriteAllText(detector, string.Empty);

            var switched = false;
            harness.Rust.OnLaunch = (launch, _, _) =>
            {
                if (launch.ArgumentList.Contains("--count-only"))
                {
                    if (!switched)
                    {
                        switched = true;
                        harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);
                        harness.Service.DiscardKeptCountWork();
                    }
                    WriteCountOutput(launch, 0);
                }
                else
                {
                    File.WriteAllText(launch.ArgumentList[1], JsonSerializer.Serialize(ScopedCountReport("origin", 11, 11_000)));
                }

                return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
            };

            var countId = harness.Tracker.RegisterOperation(
                OperationType.CacheFileCount,
                "Cache file count: origin",
                new CancellationTokenSource());

            var count = await harness.Service.CountServiceCacheFilesAsync(
                "origin", countId, (_, _) => Task.CompletedTask, CancellationToken.None);

            Assert.Equal(11, count);
            var state = harness.Service.GetCacheFileCount(countId);
            Assert.NotNull(state);
            Assert.Equal(ServiceRemovalPath.NoLog, state.RemovalPath);
            Assert.Equal(11, state.CacheFilesFound);
        }

        // Direction 3: Fast -> Thorough while waiting on _cacheLock before attempt 1 starts.
        await using (var harness = await CountRunHarness.CreateAsync(reportingTracker: false))
        {
            harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Fast);
            var detector = harness.Paths.GetRustGameDetectorPath();
            Directory.CreateDirectory(Path.GetDirectoryName(detector)!);
            File.WriteAllText(detector, string.Empty);

            harness.Rust.OnLaunch = (launch, _, _) =>
            {
                if (launch.ArgumentList.Contains("--unmapped-files"))
                {
                    File.WriteAllText(launch.ArgumentList[1], JsonSerializer.Serialize(ScopedCountReport("origin", 9, 9_000)));
                }
                else
                {
                    WriteCountOutput(launch, 0);
                }

                return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
            };

            var cacheLock = (SemaphoreSlim)typeof(CacheManagementService)
                .GetField("_cacheLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(harness.Service)!;
            var countId = harness.Tracker.RegisterOperation(
                OperationType.CacheFileCount,
                "Cache file count: origin",
                new CancellationTokenSource());

            await cacheLock.WaitAsync();
            var countTask = harness.Service.CountServiceCacheFilesAsync(
                "origin", countId, (_, _) => Task.CompletedTask, CancellationToken.None);

            // Wait briefly so CountServiceCacheFilesAsync enters RunCacheFileCountAsync and blocks on _cacheLock.
            await Task.Delay(100);
            Assert.False(countTask.IsCompleted);

            // Switch to Thorough while blocked on _cacheLock, then release the lock.
            harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);
            cacheLock.Release();

            var found = await countTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(9, found);
            var state = harness.Service.GetCacheFileCount(countId);
            Assert.NotNull(state);
            Assert.Equal(ServiceRemovalPath.NoLog, state.RemovalPath);
            Assert.Equal(9, state.CacheFilesFound);
            Assert.All(harness.Rust.Launches, launch => Assert.Contains("--unmapped-files", launch.ArgumentList));
        }
    }

    [Fact]
    public async Task ScopedCountWalk_IgnoresOtherServiceRemovalAndRecountsOnBulkRemovalAsync()
    {
        await using var fixture = await ScopedRunFixture.CreateAsync();
        fixture.Repairs.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);

        // Other service removal ("riot") must NOT mark a scoped "origin" count stale.
        var launchCount = 0;
        fixture.Rust.OnRun = async (process, _, _, _) =>
        {
            launchCount++;
            if (launchCount == 1)
            {
                var otherRemoval = fixture.Repairs.Tracker.RegisterOperation(
                    OperationType.ServiceRemoval,
                    "Service Removal (riot)",
                    new CancellationTokenSource(),
                    new RemovalMetrics { EntityKey = "riot", EntityKind = "service" });
                fixture.Repairs.Tracker.CompleteOperation(otherRemoval, success: true);
            }
            await Run.WriteReportAsync(process, ScopedCountReport("origin", 5, 5000));
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var countId1 = fixture.Repairs.Tracker.RegisterOperation(
            OperationType.CacheFileCount, "Cache file count: origin", new CancellationTokenSource());
        var count1 = await fixture.Service.CountServiceCacheFilesAsync(
            "origin", countId1, (_, _) => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(5, count1);
        Assert.Equal(1, launchCount);

        // Bulk removal (CacheClearing) MUST mark the scoped "origin" count stale and force a recount.
        launchCount = 0;
        fixture.Rust.OnRun = async (process, _, _, _) =>
        {
            launchCount++;
            if (launchCount == 1)
            {
                var bulkClear = fixture.Repairs.Tracker.RegisterOperation(
                    OperationType.CacheClearing,
                    "Cache Clearing",
                    new CancellationTokenSource());
                fixture.Repairs.Tracker.CompleteOperation(bulkClear, success: true);
            }
            await Run.WriteReportAsync(process, ScopedCountReport("origin", launchCount == 1 ? 5 : 3, 3000));
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var countId2 = fixture.Repairs.Tracker.RegisterOperation(
            OperationType.CacheFileCount, "Cache file count: origin", new CancellationTokenSource());
        var count2 = await fixture.Service.CountServiceCacheFilesAsync(
            "origin", countId2, (_, _) => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(3, count2);
        Assert.Equal(2, launchCount);
    }

    [Fact]
    public async Task ScopedCleanFinish_PassesUnmappedServiceSetsTargetMetricsDeletesRowsRefreshesSummaryOnceAndKeepsOtherLabelAsync()
    {
        await using var fixture = await ScopedRunFixture.CreateAsync();
        await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "steam", totalSizeBytes: 8192, addPrefill: true);
        await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "other", totalSizeBytes: 2048);
        await fixture.Store.RefreshDiskSummaryAsync(CancellationToken.None);
        var refreshesBefore = fixture.RefreshTracker.RefreshCount;
        Assert.Equal(10240UL, (await fixture.StoredSummaryAsync())!.IdentifiedServiceBytes);

        fixture.Rust.OnRun = async (process, _, _, onProgressEvent) =>
        {
            await EmitDeleteStartAndReportAsync(
                process,
                onProgressEvent,
                Run.RemoveReport(
                    removedFiles: 4,
                    removedBytes: 8192,
                    remaining: [new UnmappedService { Service = "other", FileCount = 2, TotalSizeBytes = 2048 }]));
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var ended = await fixture.RunScopedRemovalAsync("steam", new UnmappedFilesLimits(10, 1_000_000));

        Assert.Equal(OperationStatus.Completed, ended.Status);
        Assert.Equal("steam", ended.Target);
        var metrics = Assert.IsType<RemovalMetrics>(ended.Metadata);
        Assert.Equal(4, metrics.FilesDeleted);
        Assert.Equal(8192L, metrics.BytesFreed);

        // --unmapped-service steam passed as its own argument pair.
        var launchArgs = Assert.Single(fixture.Rust.LaunchArguments).ToList();
        var flagIndex = launchArgs.IndexOf("--unmapped-service");
        Assert.True(flagIndex >= 0 && launchArgs[flagIndex + 1] == "steam");

        // Detection row and Steam prefill rows deleted; "other" detection row and unmapped entry kept.
        await using (var db = await fixture.Contexts.CreateDbContextAsync())
        {
            Assert.False(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == "steam"));
            Assert.True(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == "other"));
            Assert.Equal(0, await db.PrefillCachedApps.CountAsync());
            Assert.Equal(0, await db.PrefillCachedDepots.CountAsync());
        }

        var remaining = JsonSerializer.Deserialize<List<UnmappedService>>((await fixture.StoredBucketAsync())!)!;
        Assert.Equal("other", Assert.Single(remaining).Service);

        // Disk summary refreshed exactly once after the run and no longer counts "steam".
        Assert.Equal(1, fixture.RefreshTracker.RefreshCount - refreshesBefore);
        var summary = await fixture.StoredSummaryAsync();
        Assert.NotNull(summary);
        Assert.Equal(2048UL, summary.IdentifiedServiceBytes);
    }

    [Fact]
    public async Task ScopedCleanFinish_KeepsRowIfLoggedEntryArrived_SucceedsWhenRefreshThrows_HandlesZeroLimitsAndFastSwitchAfterQueueAsync()
    {
        // 1. Logged row appears before finish -> detection row and prefill rows stay.
        await using (var fixture = await ScopedRunFixture.CreateAsync())
        {
            await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "steam", addPrefill: true);
            fixture.Rust.OnRun = async (process, _, _, onProgressEvent) =>
            {
                await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(fixture.Contexts, "steam");
                await EmitDeleteStartAndReportAsync(process, onProgressEvent, Run.RemoveReport(removedFiles: 2, removedBytes: 2000));
                return new ProcessExecutionResult { ExitCode = 0 };
            };

            var ended = await fixture.RunScopedRemovalAsync("steam");
            Assert.Equal(OperationStatus.Completed, ended.Status);
            await using var db = await fixture.Contexts.CreateDbContextAsync();
            Assert.True(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == "steam"));
            Assert.Equal(1, await db.PrefillCachedApps.CountAsync());
            Assert.Equal(1, await db.PrefillCachedDepots.CountAsync());
        }

        // 2. Failing summary refresh still ends the card Completed.
        await using (var fixture = await ScopedRunFixture.CreateAsync())
        {
            await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
            fixture.RefreshTracker.ThrowOnRefresh = true;
            fixture.Rust.OnRun = async (process, _, _, onProgressEvent) =>
            {
                await EmitDeleteStartAndReportAsync(process, onProgressEvent, Run.RemoveReport());
                return new ProcessExecutionResult { ExitCode = 0 };
            };

            var ended = await fixture.RunScopedRemovalAsync("origin");
            Assert.Equal(OperationStatus.Completed, ended.Status);
        }

        // 3. 0, 0 scoped request with nothing eligible finishes Completed and removes the detection row.
        await using (var fixture = await ScopedRunFixture.CreateAsync())
        {
            await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
            fixture.Rust.OnRun = async (process, _, _, _) =>
            {
                await Run.WriteReportAsync(process, Run.RemoveReport(removedFiles: 0, removedBytes: 0));
                return new ProcessExecutionResult { ExitCode = 0 };
            };

            var ended = await fixture.RunScopedRemovalAsync("origin", new UnmappedFilesLimits(0, 0));
            Assert.Equal(OperationStatus.Completed, ended.Status);
            await using var db = await fixture.Contexts.CreateDbContextAsync();
            Assert.False(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == "origin"));
        }

        // 4. Scoped removal accepted in Thorough and switched to Fast while waiting on _cacheLock still runs as accepted (C25).
        await using (var fixture = await ScopedRunFixture.CreateAsync())
        {
            await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
            fixture.Repairs.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);
            fixture.Rust.OnRun = async (process, _, _, onProgressEvent) =>
            {
                await EmitDeleteStartAndReportAsync(process, onProgressEvent, Run.RemoveReport(removedFiles: 3, removedBytes: 3000));
                return new ProcessExecutionResult { ExitCode = 0 };
            };

            await fixture.CacheLock.WaitAsync();
            var opId = (await fixture.Service.StartUnmappedFileRemovalAsync(new UnmappedFilesLimits(10, 1_000_000), "origin"))!.Value;
            fixture.Repairs.StateService.SetCacheRemovalMode(CacheRemovalMode.Fast);
            fixture.CacheLock.Release();

            await fixture.Notifications.WhenEventAsync(SignalREvents.UnmappedFileRemovalComplete).WaitAsync(TimeSpan.FromSeconds(10));
            var ended = fixture.Repairs.Tracker.GetOperation(opId)!;
            Assert.Equal(OperationStatus.Completed, ended.Status);
            await using var db = await fixture.Contexts.CreateDbContextAsync();
            Assert.False(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == "origin"));
        }
    }

    [Fact]
    public async Task EveryFailingOrCanceledScopedEnding_KeepsRowSetsNoCountsAndRefreshesSummaryExactTimesAsync()
    {
        // 1. Run refusal (no full scan) -> Failed, 0 refreshes, row kept, no counts.
        await using (var fixture = await ScopedRunFixture.CreateAsync(fullScan: false))
        {
            await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
            var before = fixture.RefreshTracker.RefreshCount;
            var ended = await fixture.RunScopedRemovalAsync("origin");
            Assert.Equal(OperationStatus.Failed, ended.Status);
            Assert.Equal("errors.unmappedRemoval.noFullScan", ended.Message);
            Assert.Equal(0, fixture.RefreshTracker.RefreshCount - before);
            var metrics = Assert.IsType<RemovalMetrics>(ended.Metadata);
            Assert.Equal(0, metrics.FilesDeleted);
            Assert.Equal(0L, metrics.BytesFreed);
            await using var db = await fixture.Contexts.CreateDbContextAsync();
            Assert.True(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == "origin"));
        }

        // 2. Logs behind -> Failed errors.unmappedRemoval.logsBehind, row kept.
        await using (var fixture = await ScopedRunFixture.CreateAsync())
        {
            await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
            fixture.Importer.OnRead = _ => Task.FromResult(false);
            var ended = await fixture.RunScopedRemovalAsync("origin");
            Assert.Equal(OperationStatus.Failed, ended.Status);
            Assert.Equal("errors.unmappedRemoval.logsBehind", ended.Message);
            await using var db = await fixture.Contexts.CreateDbContextAsync();
            Assert.True(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == "origin"));
        }

        // 3. Over limit -> Failed errors.unmappedRemoval.moreThanConfirmed, 1 refresh, row kept, remaining saved, no counts.
        await using (var fixture = await ScopedRunFixture.CreateAsync())
        {
            await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
            var before = fixture.RefreshTracker.RefreshCount;
            fixture.Rust.OnRun = async (process, _, _, onProgressEvent) =>
            {
                await EmitDeleteStartAndReportAsync(process, onProgressEvent, Run.RemoveReport(removedFiles: 2, removedBytes: 2000, overLimit: true));
                return new ProcessExecutionResult { ExitCode = 0 };
            };
            var ended = await fixture.RunScopedRemovalAsync("origin");
            Assert.Equal(OperationStatus.Failed, ended.Status);
            Assert.Equal("errors.unmappedRemoval.moreThanConfirmed", ended.Message);
            Assert.Equal(1, fixture.RefreshTracker.RefreshCount - before);
            var metrics = Assert.IsType<RemovalMetrics>(ended.Metadata);
            Assert.Equal(0, metrics.FilesDeleted);
            Assert.Equal(0L, metrics.BytesFreed);
            Assert.NotNull(await fixture.StoredBucketAsync());
            await using var db = await fixture.Contexts.CreateDbContextAsync();
            Assert.True(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == "origin"));
        }

        // 4. Delete failed -> Failed errors.unmappedRemoval.deleteFailed, 1 refresh, row kept, remaining saved, no counts.
        await using (var fixture = await ScopedRunFixture.CreateAsync())
        {
            await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
            var before = fixture.RefreshTracker.RefreshCount;
            fixture.Rust.OnRun = async (process, _, _, onProgressEvent) =>
            {
                await EmitDeleteStartAndReportAsync(process, onProgressEvent, Run.RemoveReport(removedFiles: 2, removedBytes: 2000, removeFailures: 1));
                return new ProcessExecutionResult { ExitCode = 0 };
            };
            var ended = await fixture.RunScopedRemovalAsync("origin");
            Assert.Equal(OperationStatus.Failed, ended.Status);
            Assert.Equal("errors.unmappedRemoval.deleteFailed", ended.Message);
            Assert.Equal(1, fixture.RefreshTracker.RefreshCount - before);
            var metrics = Assert.IsType<RemovalMetrics>(ended.Metadata);
            Assert.Equal(0, metrics.FilesDeleted);
            Assert.Equal(0L, metrics.BytesFreed);
            Assert.NotNull(await fixture.StoredBucketAsync());
            await using var db = await fixture.Contexts.CreateDbContextAsync();
            Assert.True(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == "origin"));
        }

        // 5. Row delete throws after clean pass -> Completed (the files are gone), 1 refresh, row kept, remaining saved.
        await using (var fixture = await ScopedRunFixture.CreateAsync())
        {
            await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
            fixture.RefreshTracker.ThrowOnDetectionDelete = true;
            var before = fixture.RefreshTracker.RefreshCount;
            fixture.Rust.OnRun = async (process, _, _, onProgressEvent) =>
            {
                await EmitDeleteStartAndReportAsync(process, onProgressEvent, Run.RemoveReport());
                return new ProcessExecutionResult { ExitCode = 0 };
            };
            var ended = await fixture.RunScopedRemovalAsync("origin");
            Assert.Equal(OperationStatus.Completed, ended.Status);
            Assert.Equal(1, fixture.RefreshTracker.RefreshCount - before);
            Assert.NotNull(await fixture.StoredBucketAsync());
            await using var db = await fixture.Contexts.CreateDbContextAsync();
            Assert.True(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == "origin"));
        }

        // 6. Download stop -> Failed errors.unmappedRemoval.downloadInProgress, row kept.
        await using (var fixture = await ScopedRunFixture.CreateAsync())
        {
            await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
            fixture.Rust.OnRun = async (process, _, cancellationToken, _) =>
            {
                await File.WriteAllTextAsync(
                    Run.QuotedArgument(process, 2),
                    """{"status":"running","stageKey":"signalr.unmappedRemove.running","percentComplete":92}""",
                    cancellationToken);
                CacheScanGateHarness.MakeBusy(fixture.Snapshot);
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                return new ProcessExecutionResult { ExitCode = 0 };
            };
            var ended = await fixture.RunScopedRemovalAsync("origin");
            Assert.Equal(OperationStatus.Failed, ended.Status);
            Assert.Equal("errors.unmappedRemoval.downloadInProgress", ended.Message);
            Assert.Null(await fixture.StoredBucketAsync());
            await using var db = await fixture.Contexts.CreateDbContextAsync();
            Assert.True(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == "origin"));
        }

        // 7. Child exit failure -> Failed errors.unmappedRemoval.failed, row kept.
        await using (var fixture = await ScopedRunFixture.CreateAsync())
        {
            await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
            fixture.Rust.OnRun = (_, _, _, _) => Task.FromResult(new ProcessExecutionResult { ExitCode = 1, Error = "boom" });
            var ended = await fixture.RunScopedRemovalAsync("origin");
            Assert.Equal(OperationStatus.Failed, ended.Status);
            Assert.Equal("errors.unmappedRemoval.failed", ended.Message);
            await using var db = await fixture.Contexts.CreateDbContextAsync();
            Assert.True(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == "origin"));
        }

        // 8. Canceled (Stop) -> Canceled, row kept.
        await using (var fixture = await ScopedRunFixture.CreateAsync())
        {
            await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
            fixture.Rust.OnRun = async (_, operationId, cancellationToken, _) =>
            {
                fixture.Repairs.Tracker.CancelOperation(operationId!.Value);
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                return new ProcessExecutionResult { ExitCode = 0 };
            };
            var ended = await fixture.RunScopedRemovalAsync("origin");
            Assert.Equal(OperationStatus.Canceled, ended.Status);
            await using var db = await fixture.Contexts.CreateDbContextAsync();
            Assert.True(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == "origin"));
        }

        // 9. Unscoped clean finish & delete-failed each refresh disk summary exactly once, and clean sets metrics.
        await using (var fixture = await ScopedRunFixture.CreateAsync())
        {
            await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "other");
            var before = fixture.RefreshTracker.RefreshCount;
            fixture.Rust.OnRun = async (process, _, _, onProgressEvent) =>
            {
                await EmitDeleteStartAndReportAsync(process, onProgressEvent, Run.RemoveReport(removedFiles: 5, removedBytes: 5120));
                return new ProcessExecutionResult { ExitCode = 0 };
            };
            var ended = await fixture.RunScopedRemovalAsync(service: null);
            Assert.Equal(OperationStatus.Completed, ended.Status);
            Assert.Equal(1, fixture.RefreshTracker.RefreshCount - before);
            var metrics = Assert.IsType<RemovalMetrics>(ended.Metadata);
            Assert.Equal(5, metrics.FilesDeleted);
            Assert.Equal(5120L, metrics.BytesFreed);
        }

        await using (var fixture = await ScopedRunFixture.CreateAsync())
        {
            await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "other");
            var before = fixture.RefreshTracker.RefreshCount;
            fixture.Rust.OnRun = async (process, _, _, onProgressEvent) =>
            {
                await EmitDeleteStartAndReportAsync(process, onProgressEvent, Run.RemoveReport(removeFailures: 1));
                return new ProcessExecutionResult { ExitCode = 0 };
            };
            var ended = await fixture.RunScopedRemovalAsync(service: null);
            Assert.Equal(OperationStatus.Failed, ended.Status);
            Assert.Equal(1, fixture.RefreshTracker.RefreshCount - before);
        }
    }

    [Fact]
    public async Task FastNoLogAndThoroughLoggedService_RunStandardServiceRemoverWithNoUnmappedRunAsync()
    {
        // Fast mode with no logged row runs cache_service_remove, deletes 0 files, removes detection row, no unmapped run.
        await using (var harness = await CountRunHarness.CreateAsync(reportingTracker: false))
        {
            harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Fast);
            await SeedServiceDetectionAndPrefillAsync(harness.Contexts, "origin");
            harness.Rust.OnLaunch = (launch, _, _) =>
            {
                WriteRemovalOutput(launch, 0);
                return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
            };

            var report = await RemovalRepairHarness.RemoveServiceTrackedAsync(
                harness.Service, harness.Tracker, harness.Notifications, "origin");
            Assert.Equal(0, report.CacheFilesDeleted);
            var launch = Assert.Single(harness.Rust.Launches);
            Assert.DoesNotContain("--unmapped-service", launch.ArgumentList);
            Assert.Contains("--removal-mode", launch.ArgumentList);
            Assert.Equal("fast", launch.ArgumentList[launch.ArgumentList.IndexOf("--removal-mode") + 1]);
            await using var db = await harness.Contexts.CreateDbContextAsync();
            Assert.False(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == "origin"));
        }

        // Thorough mode with a logged row runs cache_service_remove, no unmapped run.
        await using (var harness = await CountRunHarness.CreateAsync(reportingTracker: false))
        {
            harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);
            await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(harness.Contexts, "origin");
            await SeedServiceDetectionAndPrefillAsync(harness.Contexts, "origin");
            harness.Rust.OnLaunch = (launch, _, _) =>
            {
                WriteRemovalOutput(launch, 3);
                return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
            };

            var report = await RemovalRepairHarness.RemoveServiceTrackedAsync(
                harness.Service, harness.Tracker, harness.Notifications, "origin");
            Assert.Equal(3, report.CacheFilesDeleted);
            var launch = Assert.Single(harness.Rust.Launches);
            Assert.DoesNotContain("--unmapped-service", launch.ArgumentList);
            Assert.Equal("thorough", launch.ArgumentList[launch.ArgumentList.IndexOf("--removal-mode") + 1]);
        }
    }
}
