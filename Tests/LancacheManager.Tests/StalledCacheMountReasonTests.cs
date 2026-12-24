using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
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
/// What a person sees when the cache mount stops answering: a read that has a stored answer keeps showing it, marked
/// out of date, and a run that ends on the stall shows the cache mount's own reason in the reader's language.
/// </summary>
public sealed class StalledCacheMountReasonTests
{
    private const string CacheMountNotAnswering = "errors.cache.mountNotAnswering";

    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task CachedDetection_AnswersTheStoredGamesMarkedStaleWhenTheCacheMountStallsAsync()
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

        // The last detection run recorded how full the cache mount was, as the service stores it.
        string stateDirectory = harness.Paths.GetStateDirectory();
        Directory.CreateDirectory(stateDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(stateDirectory, "detection_usage_baseline.json"),
            JsonSerializer.Serialize(
                new CacheManagementService.DetectionUsageBaseline
                {
                    UsedCacheSizeAtDetection = 1024,
                    UsedCacheSizeByMountAtDetection = new Dictionary<string, long> { [mountPath] = 1024 },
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

        TaskCompletionSource<bool> mount = await StallAsync(mountPath);
        try
        {
            ActionResult<CachedDetectionResponse>? reply = null;
            Exception? error = await Record.ExceptionAsync(async () =>
                reply = await games.GetCachedDetectionAsync().WaitAsync(AnswerWindow));
            Assert.True(
                error is null,
                $"GET /api/games/detect/cached on a stalled cache mount ended with {error?.GetType().Name}"
                + $" {(error as ApiException)?.StageKey} instead of the stored games marked out of date");

            CachedDetectionResponse detection = Assert.IsType<CachedDetectionResponse>(
                Assert.IsType<OkObjectResult>(reply!.Result).Value);
            Assert.True(detection.HasCachedResults);
            Assert.True(detection.DetectionStale);
        }
        finally
        {
            mount.TrySetResult(true);
        }
    }

    [Fact]
    public async Task ACacheClearOrCacheSizeScanOnAStalledCacheMountFailsWithTheCacheMountReasonAsync()
    {
        var runs = new (string Name, Func<Task<OperationInfo?>> Run)[]
        {
            ("cache clear", ClearOnAStalledCacheMountAsync),
            ("cache-size scan", ScanOnAStalledCacheMountAsync)
        };
        Assert.NotEmpty(runs);

        var problems = new List<string>();
        foreach ((string name, Func<Task<OperationInfo?>> run) in runs)
        {
            OperationInfo? operation = await run();
            if (operation?.Status != OperationStatus.Failed || operation.FailureReason?.StageKey != CacheMountNotAnswering)
            {
                problems.Add(
                    $"the {name} on a stalled cache mount ended {operation?.Status} with the reason"
                    + $" {operation?.FailureReason?.StageKey} instead of {CacheMountNotAnswering}");
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>A cache clear started while the cache mount does not answer, followed to its end.</summary>
    private static async Task<OperationInfo?> ClearOnAStalledCacheMountAsync()
    {
        await using ForceStoppedOwnerHost host = await ForceStoppedOwnerHost.CreateAsync();
        string cachePath = Assert.Single(host.Services.GetRequiredService<DatasourceService>().GetDatasources()).CachePath;
        CacheClearingService clearing = host.Create<CacheClearingService>();
        TaskCompletionSource<bool> mount = await StallAsync(cachePath);
        try
        {
            Guid operationId = Assert.IsType<Guid>(await clearing.StartCacheClearAsync());
            return await EndedAsync(host.Tracker, operationId, AnswerWindow);
        }
        finally
        {
            mount.TrySetResult(true);
        }
    }

    /// <summary>
    /// A cache-size scan whose cache mount stops answering once the scan is running, when it looks up the scanner for
    /// its first cache folder, followed to its end.
    /// </summary>
    private static async Task<OperationInfo?> ScanOnAStalledCacheMountAsync()
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync();
        string cachePath = Assert.Single(harness.Datasources.GetDatasources()).CachePath;
        string scanner = harness.Paths.GetRustCacheSizePath();
        Directory.CreateDirectory(Path.GetDirectoryName(scanner)!);
        await File.WriteAllTextAsync(scanner, string.Empty);

        TaskCompletionSource<bool>? mount = null;
        var paths = (CountRunHarness.CountPathResolver)(object)harness.Paths;
        paths.OnResolve = method =>
        {
            if (method == nameof(IPathResolver.GetRustCacheSizePath) && mount is null)
            {
                mount = StallAsync(cachePath).GetAwaiter().GetResult();
            }
        };
        try
        {
            Guid? operationId = await harness.Service
                .StartCacheSizeScanInBackgroundAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual))
                .WaitAsync(AnswerWindow);
            Assert.True(operationId.HasValue, "the cache-size scan was declined instead of starting");
            return await EndedAsync(harness.Tracker, operationId.Value, AnswerWindow);
        }
        finally
        {
            paths.OnResolve = null;
            mount?.TrySetResult(true);
        }
    }

    internal static async Task<OperationInfo?> EndedAsync(
        UnifiedOperationTracker tracker,
        Guid operationId,
        TimeSpan window)
    {
        DateTime deadline = DateTime.UtcNow + window;
        OperationInfo? operation = tracker.GetOperation(operationId);
        while (operation?.Status.IsTerminal() != true && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
            operation = tracker.GetOperation(operationId);
        }

        return operation;
    }

    /// <summary>
    /// Leaves a read of <paramref name="path"/> that never answered, so the mount refuses every later read of that
    /// path at once, as it does after a read that ran past its limit, until the returned source is set.
    /// </summary>
    internal static async Task<TaskCompletionSource<bool>> StallAsync(string path)
    {
        var mount = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var priorRequest = new CancellationTokenSource();
        Task<bool> stalled = LogMount.AwaitAsync(() =>
        {
            blocked.TrySetResult();
            return mount.Task;
        }, path, priorRequest.Token);
        await blocked.Task.WaitAsync(AnswerWindow);
        await priorRequest.CancelAsync();
        await Record.ExceptionAsync(() => stalled.WaitAsync(AnswerWindow));
        return mount;
    }

    internal static async Task<OperationStartResponse> RefuseCacheMountAsync(string path, MountKind kind)
    {
        await LogMount.AskAsync(() => Directory.Exists(path), path, kind, CancellationToken.None);
        throw new InvalidOperationException("Expected stalled mount refusal");
    }
}
