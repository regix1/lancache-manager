using System.Diagnostics;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// Covers detection staleness fallback when a baseline has no per-mount map, cache-size scan failure
/// stage keys on a stalled cache mount, concurrent multi-datasource service log counts, and multi-root
/// cache info reads.
/// </summary>
public sealed class CacheMountFallbackAndParallelAskTests
{
    private const string CacheMountNotAnswering = "errors.cache.mountNotAnswering";

    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task CachedDetection_BaselineWithoutMountMap_MarksStaleWhenCacheMountStallsAsync()
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync();
        string mountPath = Assert.Single(harness.Datasources.GetDatasources()).CachePath;
        await using (AppDbContext db = await harness.Contexts.CreateDbContextAsync())
        {
            db.CachedGameDetections.Add(new CachedGameDetection
            {
                SteamAppId = 730,
                GameName = "Counter-Strike 2",
                Service = "steam",
                CacheFilesFound = 1,
                TotalSizeBytes = 1024,
                DepotIdsJson = "[]",
                SampleUrlsJson = "[]",
                DatasourcesJson = "[]",
                LastDetectedUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow
            });
            db.CachedDetectionSummaries.Add(new CachedDetectionSummary
            {
                GamesOnDiskBytes = 1024,
                GamesOnDiskCount = 1,
                IdentifiedCacheBytes = 1024,
                ComputedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        string stateDirectory = harness.Paths.GetStateDirectory();
        Directory.CreateDirectory(stateDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(stateDirectory, "detection_usage_baseline.json"),
            JsonSerializer.Serialize(
                new CacheManagementService.DetectionUsageBaseline
                {
                    UsedCacheSizeAtDetection = 1024,
                    UsedCacheSizeByMountAtDetection = new Dictionary<string, long>(),
                    CapturedAtUtc = DateTime.UtcNow
                },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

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
            new ServiceCollection().BuildServiceProvider())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var mount = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var priorRequest = new CancellationTokenSource();
        Task<bool> stalled = LogMount.AwaitAsync(() =>
        {
            blocked.TrySetResult();
            return mount.Task;
        }, mountPath, priorRequest.Token);
        await blocked.Task.WaitAsync(AnswerWindow);
        await priorRequest.CancelAsync();
        await Record.ExceptionAsync(() => stalled.WaitAsync(AnswerWindow));
        try
        {
            ActionResult<CachedDetectionResponse> reply = await games
                .GetCachedDetectionAsync()
                .WaitAsync(AnswerWindow);
            CachedDetectionResponse detection = Assert.IsType<CachedDetectionResponse>(
                Assert.IsType<OkObjectResult>(reply.Result).Value);
            Assert.True(detection.HasCachedResults);
            Assert.True(detection.DetectionStale);
        }
        finally
        {
            mount.TrySetResult(true);
        }
    }

    [Fact]
    public async Task CacheSizeScan_OnStalledCacheMount_EmitsAndRecordsCacheMountStageKeyAsync()
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync();
        string cachePath = Assert.Single(harness.Datasources.GetDatasources()).CachePath;
        string scanner = harness.Paths.GetRustCacheSizePath();
        Directory.CreateDirectory(Path.GetDirectoryName(scanner)!);
        await File.WriteAllTextAsync(scanner, string.Empty);

        TaskCompletionSource<bool>? mount = null;
        var paths = (CountRunHarness.CountPathResolver)(object)harness.Paths;
        paths.OnResolve = (string method) =>
        {
            if (method == nameof(IPathResolver.GetRustCacheSizePath) && mount is null)
            {
                var pendingMount = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var priorRequest = new CancellationTokenSource();
                Task<bool> stalled = LogMount.AwaitAsync(() =>
                {
                    blocked.TrySetResult();
                    return pendingMount.Task;
                }, cachePath, priorRequest.Token);
                blocked.Task.WaitAsync(AnswerWindow).GetAwaiter().GetResult();
                priorRequest.Cancel();
                Record.ExceptionAsync(() => stalled.WaitAsync(AnswerWindow)).GetAwaiter().GetResult();
                mount = pendingMount;
            }
        };

        try
        {
            Guid? operationId = await harness.Service
                .StartCacheSizeScanInBackgroundAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual))
                .WaitAsync(AnswerWindow);
            Assert.True(operationId.HasValue);

            OperationInfo ended = await harness.WaitForEndAsync(operationId.Value);
            Assert.Equal(OperationStatus.Failed, ended.Status);
            Assert.NotNull(ended.FailureReason);
            Assert.Equal(CacheMountNotAnswering, ended.FailureReason!.StageKey);
            Assert.Equal(cachePath, Assert.IsType<string>(ended.FailureReason.Context["path"]));

            CacheSizeScanComplete complete = Assert.Single(
                harness.Notifications.PayloadsFor<CacheSizeScanComplete>(SignalREvents.CacheSizeScanComplete));
            Assert.False(complete.Success);
            Assert.Equal(CacheMountNotAnswering, complete.StageKey);
            Assert.Equal(CacheMountNotAnswering, complete.Error);
            Assert.NotNull(complete.Context);
            Assert.Equal(cachePath, Assert.IsType<string>(complete.Context!["path"]));
        }
        finally
        {
            paths.OnResolve = null;
            mount?.TrySetResult(true);
        }
    }

    [Fact]
    public async Task TryGetServiceLogCountsByDatasource_RunsDatasourcesConcurrentlyAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: true);
        fixture.CreateLogManagerBinary();

        var alphaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var betaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan overlapWindow = TimeSpan.FromSeconds(3);

        fixture.RustHelper.TrackedProgressEventHandler = async (ProcessStartInfo launch, CancellationToken cancellationToken) =>
        {
            string outputFile = launch.ArgumentList[2];
            if (outputFile.Contains("alpha", StringComparison.Ordinal))
            {
                alphaStarted.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await betaStarted.Task.WaitAsync(overlapWindow, cancellationToken);
            }
            else
            {
                betaStarted.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await alphaStarted.Task.WaitAsync(overlapWindow, cancellationToken);
            }

            await File.WriteAllTextAsync(outputFile, "{\"service_counts\":{\"steam\":5}}", cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        Dictionary<string, ServiceLogCounts?>? counts = await fixture.CacheManagement
            .TryGetServiceLogCountsByDatasourceAsync(fixture.Datasources.GetDatasources(), CancellationToken.None)
            .WaitAsync(AnswerWindow);

        Assert.NotNull(counts);
        Assert.NotNull(counts!["alpha"]);
        Assert.NotNull(counts["beta"]);
        Assert.Equal(5L, counts["alpha"]!.Counts["steam"]);
        Assert.Equal(5L, counts["beta"]!.Counts["steam"]);
    }

    [Fact]
    public async Task CacheRead_ChecksMultipleRootsAndThrowsCacheMountNotAnsweringOnStalledRootAsync()
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync(datasourceNames: ["alpha", "beta"]);
        IReadOnlyList<ResolvedDatasource> datasources = harness.Datasources.GetDatasources();
        string betaCachePath = datasources.Single((ResolvedDatasource ds) => ds.Name == "beta").CachePath;

        Directory.Delete(betaCachePath, recursive: true);
        CacheInfo partialRead = await harness.Service.GetCacheInfoAsync().WaitAsync(AnswerWindow);
        Assert.True(partialRead.ScanStale);
        if (!OperatingSystemDetector.IsWindows)
        {
            Assert.True(partialRead.DriveCapacity > 0);
        }

        Directory.CreateDirectory(betaCachePath);
        string alphaCachePath = datasources.Single((ResolvedDatasource ds) => ds.Name == "alpha").CachePath;
        // Only a read where no root answers has nothing to show, so both roots stall here.
        TaskCompletionSource<bool> alphaMount = await StalledCacheMountReasonTests.StallAsync(alphaCachePath);
        TaskCompletionSource<bool> betaMount = await StalledCacheMountReasonTests.StallAsync(betaCachePath);
        try
        {
            ServiceUnavailableException error = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => harness.Service.GetCacheInfoAsync().WaitAsync(AnswerWindow));
            Assert.Equal(CacheMountNotAnswering, error.StageKey);
        }
        finally
        {
            alphaMount.TrySetResult(true);
            betaMount.TrySetResult(true);
        }
    }

    [Fact]
    public async Task CacheRead_OneStalledRootMarksTheReadStaleAndKeepsTheAnsweringRootsCapacityAsync()
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync(datasourceNames: ["alpha", "beta"]);
        IReadOnlyList<ResolvedDatasource> datasources = harness.Datasources.GetDatasources();
        string betaCachePath = datasources.Single((ResolvedDatasource ds) => ds.Name == "beta").CachePath;

        TaskCompletionSource<bool> betaMount = await StalledCacheMountReasonTests.StallAsync(betaCachePath);
        try
        {
            CacheInfo partialRead = await harness.Service.GetCacheInfoAsync().WaitAsync(AnswerWindow);
            Assert.True(partialRead.ScanStale);
            if (!OperatingSystemDetector.IsWindows)
            {
                Assert.True(partialRead.DriveCapacity > 0);
            }
        }
        finally
        {
            betaMount.TrySetResult(true);
        }
    }
}
