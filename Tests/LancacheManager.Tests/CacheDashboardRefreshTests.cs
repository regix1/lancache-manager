using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class CacheDashboardRefreshTests
{
    [Fact]
    public void SelectFullScanCachePaths_DeduplicatesExactAliasesAndKeepsNestedDatasourceRoots()
    {
        var testRoot = CreateTempDirectory();
        try
        {
            var alpha = Directory.CreateDirectory(Path.Combine(testRoot, "alpha")).FullName;
            var beta = Directory.CreateDirectory(Path.Combine(testRoot, "beta")).FullName;
            var nested = Directory.CreateDirectory(Path.Combine(alpha, "nested")).FullName;
            var duplicateAlpha = OperatingSystem.IsWindows() ? alpha.ToUpperInvariant() : alpha;
            var datasources = new List<ResolvedDatasource>
            {
                new() { CachePath = alpha + Path.DirectorySeparatorChar, Enabled = true },
                new() { CachePath = beta, Enabled = true },
                new() { CachePath = duplicateAlpha, Enabled = true },
                new() { CachePath = nested, Enabled = true },
                new() { CachePath = Path.Combine(testRoot, "disabled"), Enabled = false }
            };

            var paths = CacheManagementService.SelectFullScanCachePaths(
                datasources,
                Path.Combine(testRoot, "legacy"),
                DatasourceOrigin.Explicit);

            Assert.Equal([alpha, beta, nested], paths);
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public void SelectFullScanCachePaths_NoEnabledDatasource_UsesLegacyRoot()
    {
        var testRoot = CreateTempDirectory();
        try
        {
            var legacy = Directory.CreateDirectory(Path.Combine(testRoot, "legacy")).FullName;
            var datasources = new List<ResolvedDatasource>
            {
                new() { CachePath = Path.Combine(testRoot, "disabled"), Enabled = false }
            };

            var paths = CacheManagementService.SelectFullScanCachePaths(
                datasources,
                legacy,
                DatasourceOrigin.Legacy);

            Assert.Equal([legacy], paths);
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public void SelectFullScanCachePaths_ResolvesSymbolicLinksToTheSamePhysicalRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var testRoot = CreateTempDirectory();
        try
        {
            var physicalRoot = Directory.CreateDirectory(Path.Combine(testRoot, "physical")).FullName;
            var symbolicRoot = Path.Combine(testRoot, "symbolic");
            Directory.CreateSymbolicLink(symbolicRoot, physicalRoot);
            var datasources = new List<ResolvedDatasource>
            {
                new() { CachePath = symbolicRoot, Enabled = true },
                new() { CachePath = physicalRoot, Enabled = true }
            };

            var paths = CacheManagementService.SelectFullScanCachePaths(
                datasources,
                testRoot,
                DatasourceOrigin.Explicit);

            Assert.Equal([physicalRoot], paths);
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public void AggregateCacheSizeResponses_SumsAllDatasourceResults()
    {
        var results = new List<CacheSizeResponse>
        {
            CacheSizeResult(bytes: 1_000, files: 3, directories: 2, hexDirectories: 1, seconds: 2),
            CacheSizeResult(bytes: 2_000, files: 5, directories: 4, hexDirectories: 2, seconds: 3)
        };

        var aggregate = CacheManagementService.AggregateCacheSizeResponses(results);

        Assert.Equal(3_000, aggregate.TotalBytes);
        Assert.Equal(8, aggregate.TotalFiles);
        Assert.Equal(6, aggregate.TotalDirectories);
        Assert.Equal(3, aggregate.HexDirectories);
        Assert.Equal(5, aggregate.EstimatedDeletionTimes.PreserveSeconds);
        Assert.Equal("5 seconds", aggregate.EstimatedDeletionTimes.PreserveFormatted);
    }

    [Fact]
    public void SelectFullScanCachePaths_ExplicitAllDisabledReturnsNoRoot()
    {
        var paths = CacheManagementService.SelectFullScanCachePaths(
            [new ResolvedDatasource { CachePath = "disabled", Enabled = false }],
            "legacy",
            DatasourceOrigin.Explicit);

        Assert.Empty(paths);
    }

    [Fact]
    public void SumFilesystemUsage_CountsEachFilesystemOnce()
    {
        var totals = CacheManagementService.SumFilesystemUsage(
        [
            ("first", 1_000L, 400L),
            ("first", 1_000L, 400L),
            ("second", 2_000L, 500L)
        ]);

        Assert.Equal(3_000, totals.Capacity);
        Assert.Equal(900, totals.Free);
        Assert.Equal(2_100, totals.Used);
    }

    [Fact]
    public void ApplyMeasuredClearRates_EstimatesEachMeasuredModeFromItsLastRealClear()
    {
        // The scanner calibrated 45 minutes for 4M files; the last preserve clear did 2M files in two hours.
        var result = CacheSizeResult(bytes: 1, files: 4_000_000, directories: 1, hexDirectories: 1, seconds: 2_700);
        var preserve = new CacheClearRate { FilesDeleted = 2_000_000, DurationSeconds = 7_200 };

        CacheManagementService.ApplyMeasuredClearRates(result, preserve, full: null, rsync: null);

        Assert.Equal(14_400, result.EstimatedDeletionTimes.PreserveSeconds);
        Assert.Equal("4 hours", result.EstimatedDeletionTimes.PreserveFormatted);
        Assert.Equal(2_700, result.EstimatedDeletionTimes.FullSeconds);
        Assert.Equal(2_700, result.EstimatedDeletionTimes.RsyncSeconds);
    }

    [Fact]
    public void IsAnyMountUsageStale_DetectsDriftOnNonDefaultMount()
    {
        const long gibibyte = 1024L * 1024 * 1024;
        var baseline = new Dictionary<string, long>
        {
            ["/default"] = 100 * gibibyte,
            ["/secondary"] = 200 * gibibyte
        };
        var current = new Dictionary<string, long>
        {
            ["/default"] = baseline["/default"],
            ["/secondary"] = 210 * gibibyte
        };

        Assert.True(CacheManagementService.IsAnyMountUsageStale(baseline, current));
    }

    [Fact]
    public void CacheInfo_NoScanAndCompletedEmptyScanAreDistinguishable()
    {
        var noScan = new CacheInfo();
        var completedEmptyScan = new CacheInfo { HasCacheScan = true, TotalFiles = 0, CacheScanTotalBytes = 0 };

        Assert.False(noScan.HasCacheScan);
        Assert.True(completedEmptyScan.HasCacheScan);
        Assert.Equal(noScan.TotalFiles, completedEmptyScan.TotalFiles);
    }

    [Fact]
    public void CacheSizeScan_EmitsCacheScanCompleteAfterTheResultIsPersisted()
    {
        var source = ReadSource("Core", "Services", "Cache", "CacheManagementService.cs");
        var persistIndex = source.IndexOf(
            "GetCacheSizeAsync persists the fresh result before returning",
            StringComparison.Ordinal);
        var emitIndex = source.IndexOf(
            "SignalREvents.CacheScanComplete",
            persistIndex < 0 ? 0 : persistIndex,
            StringComparison.Ordinal);

        Assert.True(persistIndex >= 0);
        Assert.True(emitIndex > persistIndex);
    }

    [Fact]
    public void DashboardBatchHit_RereadsCacheFileScanStats()
    {
        var source = ReadSource("Core", "Services", "Dashboard", "DashboardBatchService.cs");
        var methodStart = source.IndexOf(
            "private async Task<DashboardBatchResponse> WithFreshCacheInfoAsync",
            StringComparison.Ordinal);
        var reread = source.IndexOf("GetCacheInfoAsync()", methodStart, StringComparison.Ordinal);

        Assert.True(methodStart >= 0);
        Assert.True(reread > methodStart);
        Assert.Contains("cache file scan stats", source, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GameDetectionComplete_InvalidatesDetectionAcrossAllDashboardRanges()
    {
        var notificationSource = ReadSource("Infrastructure", "Services", "SignalRNotificationService.cs");
        var batchSource = ReadSource("Core", "Services", "Dashboard", "DashboardBatchService.cs");

        Assert.Contains(
            "GetRequiredService<IDashboardBatchService>().InvalidateDetectionCache()",
            notificationSource,
            StringComparison.Ordinal);
        Assert.Contains(
            ":{liveCacheGeneration}:{detectionCacheGeneration}",
            batchSource,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SuccessfulCacheClear_InvalidatesAllDashboardVariantsBeforeBroadcast()
    {
        var notificationSource = ReadSource("Infrastructure", "Services", "SignalRNotificationService.cs");
        var invalidationIndex = notificationSource.IndexOf(
            "GetRequiredService<IDashboardBatchService>().InvalidateAllCache()",
            StringComparison.Ordinal);
        var broadcastIndex = notificationSource.IndexOf(
            "await SendToAudienceAsync(eventName, data)",
            StringComparison.Ordinal);

        Assert.Contains(
            "eventName == SignalREvents.CacheClearingComplete",
            notificationSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "SignalRNotifications.CacheClearComplete { Success: true, Canceled: false }",
            notificationSource,
            StringComparison.Ordinal);
        Assert.True(invalidationIndex >= 0 && invalidationIndex < broadcastIndex);
    }

    internal const long RangeStart = 1_763_500_000;
    internal const long RangeEnd = 1_763_586_400;

    // The key a 24h dashboard's batch is cached under before any expiry (DashboardBatchService.GetBatchAsync).
    private const string RangedBatchKey = "dashboard-batch:1763500000:1763586400::show::UTC:0:0:False:True:::|";

    // An eviction removal commits its row deletes before a cancel or failure during its disk-summary refresh can end
    // it, and a remove-mode eviction scan runs that removal, so every ending of either may have changed the downloads,
    // clients and games of every range. The ranged batches therefore expire before the event goes out: the refetch the
    // event starts must not be handed the entry cached before the deletes. A finished run is the control.
    [Fact]
    public async Task EveryEvictionEndingExpiresTheRangedDashboardBatchBeforeItsEventIsSentAsync()
    {
        var run = Guid.NewGuid();
        var endings = new (string Name, string EventName, object Event)[]
        {
            ("a finished eviction scan", SignalREvents.EvictionScanComplete,
                new EvictionScanComplete(true, run, "signalr.evictionScan.complete", 4, 2, 0)),
            ("a canceled eviction scan", SignalREvents.EvictionScanComplete,
                new EvictionScanComplete(false, run, "signalr.evictionScan.canceled", 0, 0, 0, Canceled: true)),
            ("a failed eviction scan", SignalREvents.EvictionScanComplete,
                new EvictionScanComplete(false, run, "signalr.evictionScan.error.fatal", 0, 0, 0)),
            ("a finished eviction removal", SignalREvents.EvictionRemovalComplete,
                new EvictionRemovalComplete(true, run, "signalr.evictionRemove.complete", 3, 9)),
            ("a canceled eviction removal", SignalREvents.EvictionRemovalComplete,
                new EvictionRemovalComplete(false, run, "signalr.evictionRemove.canceled", 3, 9, Canceled: true)),
            ("a failed eviction removal", SignalREvents.EvictionRemovalComplete,
                new EvictionRemovalComplete(false, run, "signalr.evictionRemove.error.fatal", 3, 9))
        };

        var wrong = new List<string>();
        foreach (var (name, eventName, ended) in endings)
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"eviction-ending-batch-{Guid.NewGuid():N}")
                .Options;
            var contexts = new BlockingDbContexts(options);
            using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 500 * 1024 * 1024 });
            var batches = DashboardBatchCacheContractTests.BatchServiceWith(contexts, cache);
            if (await CacheRangedBatchAsync(contexts, cache, batches) is { } notProving)
            {
                wrong.Add($"{name}: {notProving}");
                continue;
            }

            // The dashboard's refetch, asked for as the event goes out: it is either served the cached entry or
            // starts a build, which shows as the first database context being opened. The event is sent twice, in
            // full to account holders and shortened to guests; the guests' send starts no refetch of its own.
            using var refetch = new CancellationTokenSource();
            Task<DashboardBatchResponse>? request = null;
            bool? servedTheCachedEntry = null;
            IHubContext<DownloadHub> hub = HubSending(async (target, _, _) =>
            {
                if (target.Names.Contains(DownloadHub.GuestGroup))
                {
                    return;
                }

                request = batches.GetBatchAsync(RangeStart, RangeEnd, null, "UTC", false, includeClientNicknames: true, refetch.Token);
                var first = await Task.WhenAny(request, contexts.FirstCreateStarted.Task)
                    .WaitAsync(TimeSpan.FromSeconds(10));
                servedTheCachedEntry = first == request;
            });
            using var services = new ServiceCollection()
                .AddSingleton<IDashboardBatchService>(batches)
                .BuildServiceProvider();
            var notifications = new SignalRNotificationService(
                hub, null!, null!, null!, null!, null!,
                NullLogger<SignalRNotificationService>.Instance,
                services);

            await notifications.NotifyAllAsync(eventName, ended);

            if (servedTheCachedEntry is null)
            {
                wrong.Add($"{name}: its event was never sent, so this case proves nothing");
            }
            else if (servedTheCachedEntry.Value)
            {
                wrong.Add($"{name}: as its event went out, a 24h dashboard was handed the batch cached before the run ended");
            }
            else
            {
                refetch.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request!);
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    // A download hub whose every send runs onSend, so a test can act at the moment an event goes out.
    internal static IHubContext<DownloadHub> HubSending(Func<Task> onSend) => HubSending((_, _) => onSend());

    // The same hub, where onSend also sees the event name and the payload a window receives.
    internal static IHubContext<DownloadHub> HubSending(Func<string, object?, Task> onSend)
    {
        var receivers = DashboardBatchCacheContractTests.CreateProxy<IClientProxy>((method, args) =>
            method.Name == nameof(IClientProxy.SendCoreAsync)
                ? onSend((string)args![0]!, ((object?[])args[1]!).FirstOrDefault())
                : throw new NotSupportedException(method.Name));
        var clients = DashboardBatchCacheContractTests.CreateProxy<IHubClients>((_, _) => receivers);
        return DashboardBatchCacheContractTests.CreateProxy<IHubContext<DownloadHub>>((method, _) =>
            method.Name == "get_Clients"
                ? clients
                : throw new NotSupportedException(method.Name));
    }

    // The same hub, where onSend also sees whom the event is addressed to: the IHubClients member that picked the
    // receivers ("get_All", "Group", "Clients"...) and the group, connection or user names it was given.
    internal static IHubContext<DownloadHub> HubSending(Func<(string Member, IReadOnlyList<string> Names), string, object?, Task> onSend)
    {
        var clients = DashboardBatchCacheContractTests.CreateProxy<IHubClients>((target, targetArgs) =>
        {
            var names = (targetArgs ?? [])
                .SelectMany(arg => arg switch
                {
                    string name => new[] { name },
                    IEnumerable<string> many => many,
                    _ => Enumerable.Empty<string>()
                })
                .ToList();
            return DashboardBatchCacheContractTests.CreateProxy<IClientProxy>((method, args) =>
                method.Name == nameof(IClientProxy.SendCoreAsync)
                    ? onSend((target.Name, names), (string)args![0]!, ((object?[])args[1]!).FirstOrDefault())
                    : throw new NotSupportedException(method.Name));
        });
        return DashboardBatchCacheContractTests.CreateProxy<IHubContext<DownloadHub>>((method, _) =>
            method.Name == "get_Clients"
                ? clients
                : throw new NotSupportedException(method.Name));
    }

    // Caches a batch under the 24h key and asks for it once. Returns why a case proves nothing when the request
    // misses that entry: a miss starts a build, whose first database context waits until the test releases it, so
    // the request is raced against that start instead of awaited.
    internal static async Task<string?> CacheRangedBatchAsync(
        BlockingDbContexts contexts,
        MemoryCache cache,
        DashboardBatchService batches)
    {
        cache.Set(RangedBatchKey, new DashboardBatchResponse(), new MemoryCacheEntryOptions().SetSize(1));
        using var warmUp = new CancellationTokenSource();
        var request = batches.GetBatchAsync(RangeStart, RangeEnd, null, "UTC", false, includeClientNicknames: true, warmUp.Token);
        var first = await Task.WhenAny(request, contexts.FirstCreateStarted.Task).WaitAsync(TimeSpan.FromSeconds(10));
        if (first == request && request.IsCompletedSuccessfully && contexts.AsyncCreateCount == 0)
        {
            return null;
        }

        warmUp.Cancel();
        return "the 24h request missed the entry cached under RangedBatchKey, so this case proves nothing";
    }

    // Asks for the 24h window again after a change. The request is either served the cached entry, which returns
    // servedCachedEntry, or starts a build, which shows as the first database context being opened; that build is
    // canceled and null is returned.
    internal static async Task<string?> RangedRefetchProblemAsync(
        BlockingDbContexts contexts,
        DashboardBatchService batches,
        string servedCachedEntry)
    {
        using var refetch = new CancellationTokenSource();
        var request = batches.GetBatchAsync(RangeStart, RangeEnd, null, "UTC", false, includeClientNicknames: true, refetch.Token);
        var first = await Task.WhenAny(request, contexts.FirstCreateStarted.Task).WaitAsync(TimeSpan.FromSeconds(10));
        if (first == request)
        {
            return servedCachedEntry;
        }

        refetch.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        return null;
    }

    // A repair that runs after its operation's Complete event can change the rows every range shows: an eviction
    // removal canceled or failed during its access.log purge deletes the evicted downloads in its repair, a
    // Clear all's repair marks the cleared downloads evicted, and a structural corruption removal's repair runs
    // the cache scan, which moves the eviction flags of games and services. The dashboard refetches every range
    // when the repair ends, so the repair end must leave no 24h batch cached before the repair changed those rows,
    // whether that batch was cached before the repair began or while it ran.
    [Fact]
    public async Task ARepairThatChangesWhatTheDashboardShowsLeavesNoRangedBatchCachedBeforeItAsync()
    {
        var endings = new (string Name, OperationType Type, OperationStatus Outcome)[]
        {
            ("an eviction removal canceled during its log purge", OperationType.EvictionRemoval, OperationStatus.Canceled),
            ("an eviction removal that failed during its log purge", OperationType.EvictionRemoval, OperationStatus.Failed),
            ("a finished Clear all", OperationType.CacheClearing, OperationStatus.Completed),
            ("a canceled Clear all", OperationType.CacheClearing, OperationStatus.Canceled),
            ("a failed Clear all", OperationType.CacheClearing, OperationStatus.Failed),
            ("a finished structural corruption removal", OperationType.CorruptionRemoval, OperationStatus.Completed)
        };

        var wrong = new List<string>();
        foreach (var (name, type, outcome) in endings)
        {
            foreach (var cachedWhileTheRepairRan in new[] { false, true })
            {
                if (await RepairEndProblemAsync(type, outcome, cachedWhileTheRepairRan) is { } problem)
                {
                    var cached = cachedWhileTheRepairRan ? "while its repair ran" : "before its repair began";
                    wrong.Add($"{name}, with the 24h batch cached {cached}: {problem}");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    // Runs one operation whose repair changes download or detection rows, with a 24h batch cached before the repair began or
    // while it ran (held at its start, before any of its steps), and returns what was wrong once the repair ended.
    private static async Task<string?> RepairEndProblemAsync(
        OperationType type,
        OperationStatus outcome,
        bool cachedWhileTheRepairRan)
    {
        var root = CreateTempDirectory();
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"repair-end-batch-{Guid.NewGuid():N}")
                .Options;
            var contexts = new BlockingDbContexts(options);
            using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 500 * 1024 * 1024 });
            var batches = DashboardBatchCacheContractTests.BatchServiceWith(contexts, cache);
            var hub = HubSending(() => Task.CompletedTask);
            var repairBegan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume = new ManualResetEventSlim();
            var hold = 0;
            OperationRepairTests.DispatchHarness? created = null;
            await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(
                root,
                unmappedDatasource: true,
                registrations: services =>
                {
                    services.AddSingleton<IDashboardBatchService>(batches);
                    services.AddSingleton<ISignalRNotificationService>(container => new SignalRNotificationService(
                        hub, null!, null!, null!, null!, null!,
                        NullLogger<SignalRNotificationService>.Instance,
                        container));
                    // The eviction removal's redo of its log step asks for the owner by its class.
                    services.AddSingleton<OperationStateService>(_ => created!.Owner);
                    // A repair asks for the datasources first, before any of its steps, so the hold sits there.
                    services.AddScoped(_ =>
                    {
                        if (Interlocked.CompareExchange(ref hold, 2, 1) == 1)
                        {
                            repairBegan.TrySetResult();
                            resume.Wait(TimeSpan.FromSeconds(10));
                        }
                        return created!.Datasources;
                    });
                });
            created = harness;

            var cleared = Path.Combine(harness.Root, "unmapped-cache");
            var download = OperationRepairTests.ClearDownload(
                type == OperationType.EvictionRemoval ? "alpha" : "unmapped",
                harness.Now.AddHours(-1),
                4096);
            // An eviction removal deletes the rows an eviction scan marked; a clear marks the rows it cleared.
            download.IsEvicted = type == OperationType.EvictionRemoval;
            await using (var seed = harness.CreateContext())
            {
                seed.Downloads.Add(download);
                await seed.SaveChangesAsync();
            }

            OperationRepair repair;
            if (type == OperationType.EvictionRemoval)
            {
                var alpha = harness.Datasources.GetDatasource("alpha")!;
                repair = new OperationRepair
                {
                    Id = Guid.NewGuid(),
                    Type = OperationType.EvictionRemoval,
                    Name = "Eviction removal",
                    StartedAt = harness.Now,
                    Sources =
                    [
                        new OperationRepairSource
                        {
                            Datasource = alpha.Name,
                            LogRoot = alpha.LogPath,
                            CacheRoot = alpha.CachePath,
                            KeyScheme = harness.Capabilities.GetKeySchemeWireValue(alpha),
                            ResetLogPositions = true,
                            RefreshDownloads = true,
                            RefreshDetection = true,
                            InvalidateCorruption = true
                        }
                    ],
                    EvictionRemoval = new EvictionRemovalRepair
                    {
                        Selection = new EvictionRemovalMetadata(),
                        StageKey = "signalr.evictionRemove.starting.bulk"
                    }
                };
            }
            else if (type == OperationType.CorruptionRemoval)
            {
                // Saved as the removal route saves a structural one: it rewrites no log and asks for no downloads
                // refresh, and its repair always runs the cache scan.
                repair = OperationRepairTests.CleanRemoval(
                    harness,
                    OperationType.CorruptionRemoval,
                    CorruptionDetectionMethod.Structural);
                var source = repair.Sources.Single();
                source.ResetLogPositions = false;
                source.RefreshDownloads = false;
            }
            else
            {
                // A Clear all of a datasource with no key scheme, whose clear finished before the run ended.
                repair = OperationRepairTests.NewCacheClearingRepair(cleared);
                var source = repair.Sources.Single();
                source.Datasource = "unmapped";
                source.LogRoot = Path.Combine(harness.Root, "unmapped-logs");
                source.KeyScheme = null;
                source.ReceiptPath = null;
                source.ReconcileCache = false;
                source.RefreshDownloads = true;
            }

            string? notProving = null;
            var run = harness.RunAsync(repair, outcome, async operationId =>
            {
                if (type == OperationType.EvictionRemoval)
                {
                    // The row and log deletes start, and the access.log purge saves its start before the cancel
                    // or failure ends it, so the row deletes are left to the repair.
                    await harness.Owner.StartWorkAsync(operationId, datasource: null, CancellationToken.None);
                    await harness.Owner.MarkLogRewriteStartedAsync(operationId, "alpha");
                }
                else if (type == OperationType.CorruptionRemoval)
                {
                    await OperationRepairTests.AcceptSourceAsync(harness, operationId);
                }
                else
                {
                    await harness.Owner.SaveRepairAsync(
                        operationId,
                        saved => saved.Sources.Single().NativeCompletionAccepted = true,
                        CancellationToken.None);
                }

                if (cachedWhileTheRepairRan)
                {
                    Interlocked.Exchange(ref hold, 1);
                }
                else
                {
                    // The dashboard's refetch on the run's Complete event, as the repair is handed over.
                    notProving = await CacheRangedBatchAsync(contexts, cache, batches);
                }
            });
            if (cachedWhileTheRepairRan)
            {
                await repairBegan.Task.WaitAsync(TimeSpan.FromSeconds(10));
                notProving = await CacheRangedBatchAsync(contexts, cache, batches);
                resume.Set();
            }
            await run;
            await harness.WaitForCompletedAsync(repair.Id);
            await OperationRepairTests.WaitForRepairTasksAsync(harness.Owner);
            if (notProving is not null)
            {
                return notProving;
            }

            if (type == OperationType.CorruptionRemoval)
            {
                // The harness counts the cache scan instead of running it.
                if (harness.Scans == 0)
                {
                    return "its repair ran no cache scan, so this case proves nothing";
                }
            }
            else
            {
                await using var check = harness.CreateContext();
                var changed = type == OperationType.EvictionRemoval
                    ? !await check.Downloads.AnyAsync()
                    : await check.Downloads.AllAsync(row => row.IsEvicted);
                if (!changed)
                {
                    return "its repair changed no download row, so this case proves nothing";
                }
            }

            // The dashboard's refetch when the repair ends.
            return await RangedRefetchProblemAsync(contexts, batches, type switch
            {
                OperationType.EvictionRemoval => "when its repair ended, a 24h dashboard was handed the batch cached "
                    + "before the repair deleted the evicted downloads, so it kept showing them",
                OperationType.CorruptionRemoval => "when its repair ended, a 24h dashboard was handed the batch "
                    + "cached before the repair's cache scan moved the eviction flags, so it kept showing the games "
                    + "on disk from before the scan",
                _ => "when its repair ended, a 24h dashboard was handed the batch cached before the repair marked "
                    + "the cleared downloads evicted, so it kept showing them as cached"
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ResetCompletionInvalidatesAllDashboardVariantsBeforeBroadcast()
    {
        var source = ReadSource("Infrastructure", "Services", "SignalRNotificationService.cs");
        var branch = source.IndexOf(
            "eventName == SignalREvents.DatabaseResetProgress",
            StringComparison.Ordinal);
        var status = source.IndexOf(
            "data is DatabaseResetProgress { Status: OperationStatus.Completed or OperationStatus.Failed }",
            branch,
            StringComparison.Ordinal);
        var invalidation = source.IndexOf("InvalidateAllCache()", status, StringComparison.Ordinal);
        int broadcast = source.IndexOf("await SendToAudienceAsync(eventName, data)", StringComparison.Ordinal);

        Assert.True(branch >= 0 && status > branch);
        Assert.True(invalidation > status && invalidation < broadcast);
    }

    [Fact]
    public void DownloadHistoryMergeInvalidatesEveryRangeAndReachesGuestsBeforeBroadcast()
    {
        var source = ReadSource("Infrastructure", "Services", "SignalRNotificationService.cs");
        var guestEvents = source.IndexOf("private static readonly HashSet<string> _guestEvents", StringComparison.Ordinal);
        int guestEventsEnd = source.IndexOf("private Task SendToAudienceAsync", guestEvents, StringComparison.Ordinal);
        var guestEvent = source.IndexOf("SignalREvents.DownloadHistoryMergeComplete", guestEvents, StringComparison.Ordinal);
        var branch = source.IndexOf(
            "eventName == SignalREvents.DownloadHistoryMergeComplete",
            guestEventsEnd,
            StringComparison.Ordinal);
        var invalidation = source.IndexOf("InvalidateAllCache()", branch, StringComparison.Ordinal);
        int broadcast = source.IndexOf("await SendToAudienceAsync(eventName, data)", StringComparison.Ordinal);

        Assert.True(guestEvent > guestEvents && guestEvent < guestEventsEnd);
        Assert.True(branch > guestEventsEnd && invalidation > branch && invalidation < broadcast);
    }

    [Fact]
    public void DashboardBatch_InvalidateAllCache_AdvancesLiveAndDetectionGenerations()
    {
        var interfaceSource = ReadSource("Core", "Interfaces", "IDashboardBatchService.cs");
        var batchSource = ReadSource("Core", "Services", "Dashboard", "DashboardBatchService.cs");
        var methodStart = batchSource.IndexOf("public void InvalidateAllCache()", StringComparison.Ordinal);
        var liveIncrement = batchSource.IndexOf(
            "Interlocked.Increment(ref _liveCacheGeneration)",
            methodStart,
            StringComparison.Ordinal);
        var detectionIncrement = batchSource.IndexOf(
            "Interlocked.Increment(ref _detectionCacheGeneration)",
            methodStart,
            StringComparison.Ordinal);

        Assert.Contains("void InvalidateAllCache();", interfaceSource, StringComparison.Ordinal);
        Assert.True(methodStart >= 0);
        Assert.True(liveIncrement > methodStart);
        Assert.True(detectionIncrement > methodStart);
    }

    [Fact]
    public void DashboardBatch_CapturesGenerationBeforeComputeAndGuardsCacheStore()
    {
        var source = ReadSource("Core", "Services", "Dashboard", "DashboardBatchService.cs");
        var captureIndex = source.IndexOf(
            "var detectionCacheGeneration = Volatile.Read",
            StringComparison.Ordinal);
        var computeIndex = source.IndexOf("await SafeExecuteAsync(\"cache\"", StringComparison.Ordinal);
        var guardIndex = source.IndexOf("var generationsAreCurrent", StringComparison.Ordinal);
        var storeIndex = source.IndexOf("_memoryCache.Set(cacheKey, response", StringComparison.Ordinal);

        Assert.True(captureIndex >= 0 && captureIndex < computeIndex);
        Assert.True(guardIndex > computeIndex && guardIndex < storeIndex);
    }

    [Fact]
    public void FullDetection_LeavesCacheScanUntouched()
    {
        // The game detection scan and the cache-file scan are independent: each owns its own data
        // and freshness. A detection run refreshes only its own on-disk summary and must never touch
        // the cache-file scan baseline, so detection can never clear or restate the Cache Files card.
        var source = ReadSource("Core", "Services", "Detection", "GameCacheDetectionService.cs");

        Assert.DoesNotContain(
            "RefreshCacheScanStalenessBaselineAsync",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SystemConfig_ExposesEffectiveSchemeOverrideAndDenialReason()
    {
        var source = ReadSource("Controllers", "System", "SystemController.cs");

        Assert.Contains("SchemeOverride = ds.SchemeOverride.ToWireValue()", source, StringComparison.Ordinal);
        Assert.Contains("CacheKeyScheme = logsNotAnswering ? \"unknown\" : DatasourceCapabilityService.GetSchemeWireValue(capabilities!)", source, StringComparison.Ordinal);
        Assert.Contains("CapabilityDenialReason = logsNotAnswering ? null : capabilities!.DenialReason", source, StringComparison.Ordinal);
    }

    [Fact]
    public void CacheScan_RemainsScheduledOnlyWithNoInitialScanService()
    {
        var servicesDirectory = GetRepositoryPath("Api", "LancacheManager", "Infrastructure", "Services");
        var initialScanServices = Directory.GetFiles(servicesDirectory, "*Initial*Cache*Scan*.cs", SearchOption.AllDirectories);
        var scheduledSource = ReadSource("Infrastructure", "Services", "Cache", "CacheSizeScanScheduledService.cs");

        Assert.Empty(initialScanServices);
        Assert.Contains("public override bool DefaultRunOnStartup => false;", scheduledSource, StringComparison.Ordinal);
    }

    [Fact]
    public void IsDetectionBaselineStale_NoBaseline_ReportsFresh()
    {
        Assert.False(CacheManagementService.IsDetectionBaselineStale(
            null, null, liveUsedCacheSize: 123_456_789));
    }

    [Fact]
    public void IsDetectionBaselineStale_TotalUsagePath_FlagsOnlySignificantDrift()
    {
        var baseline = new CacheManagementService.DetectionUsageBaseline
        {
            UsedCacheSizeAtDetection = 100_000
        };

        Assert.False(CacheManagementService.IsDetectionBaselineStale(baseline, null, liveUsedCacheSize: 100_000));
        Assert.False(CacheManagementService.IsDetectionBaselineStale(baseline, null, liveUsedCacheSize: 101_999));
        Assert.True(CacheManagementService.IsDetectionBaselineStale(baseline, null, liveUsedCacheSize: 102_000));
        Assert.True(CacheManagementService.IsDetectionBaselineStale(baseline, null, liveUsedCacheSize: 98_000));
    }

    [Fact]
    public void IsDetectionBaselineStale_MountPath_FlagsDriftOrMissingMounts()
    {
        var baseline = new CacheManagementService.DetectionUsageBaseline
        {
            UsedCacheSizeAtDetection = 100_000,
            UsedCacheSizeByMountAtDetection = new Dictionary<string, long> { ["/cache"] = 100_000 }
        };

        var unchanged = new Dictionary<string, long> { ["/cache"] = 100_000 };
        var drifted = new Dictionary<string, long> { ["/cache"] = 103_000 };

        Assert.False(CacheManagementService.IsDetectionBaselineStale(baseline, unchanged, liveUsedCacheSize: 0));
        Assert.True(CacheManagementService.IsDetectionBaselineStale(baseline, drifted, liveUsedCacheSize: 0));
        // Unreadable or missing mounts mean freshness cannot be proven - fail toward flagging.
        Assert.True(CacheManagementService.IsDetectionBaselineStale(baseline, null, liveUsedCacheSize: 100_000));
        Assert.True(CacheManagementService.IsDetectionBaselineStale(
            baseline, new Dictionary<string, long>(), liveUsedCacheSize: 100_000));
    }

    private static CacheSizeResponse CacheSizeResult(
        long bytes,
        long files,
        long directories,
        int hexDirectories,
        double seconds)
    {
        return new CacheSizeResponse
        {
            TotalBytes = bytes,
            TotalFiles = files,
            TotalDirectories = directories,
            HexDirectories = hexDirectories,
            ScanDurationMs = 10,
            EstimatedDeletionTimes = new EstimatedDeletionTimes
            {
                PreserveSeconds = seconds,
                FullSeconds = seconds,
                RsyncSeconds = seconds
            }
        };
    }

    private static string ReadSource(params string[] pathSegments)
        => File.ReadAllText(GetRepositoryPath(["Api", "LancacheManager", .. pathSegments]));

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "lancache-manager-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string GetRepositoryPath(params string[] pathSegments)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "lancache-manager.sln")))
        {
            directory = directory.Parent;
        }

        var root = directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found");
        return Path.Combine([root, .. pathSegments]);
    }
}
