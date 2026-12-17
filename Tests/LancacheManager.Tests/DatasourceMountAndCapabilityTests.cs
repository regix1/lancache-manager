using System.Runtime.CompilerServices;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;
using static LancacheManager.Tests.CacheScanGateHarness;
using static LancacheManager.Tests.StalledLogMountBackgroundReadsTests;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies partial-stall cache usage reads, bare-metal http descent matching and isolation in
/// <see cref="LogMount"/>, and non-blocking per-datasource capability reads across multi-datasource callers.
/// </summary>
public sealed class DatasourceMountAndCapabilityTests
{
    private const string LogMountNotAnswering = "errors.logs.mountNotAnswering";

    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task GetCacheUsage_WithOneStalledRootAndOneHealthyRoot_MarksStaleAndKeepsHealthyRootAsync()
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync(datasourceNames: ["alpha", "beta"]);
        ResolvedDatasource alpha = harness.Datasources.GetDatasource("alpha")!;
        ResolvedDatasource beta = harness.Datasources.GetDatasource("beta")!;
        Assert.True(Directory.Exists(beta.CachePath));

        TaskCompletionSource<bool> stalledRoot = await StalledCacheMountReasonTests.StallAsync(alpha.CachePath);
        try
        {
            CacheInfo usage = await harness.Service.GetCacheInfoAsync().WaitAsync(AnswerWindow);
            Assert.True(usage.ScanStale, "a stalled cache root must mark the cache usage snapshot stale");
            if (!OperatingSystemDetector.IsWindows)
            {
                Assert.True(usage.DriveCapacity > 0, "the healthy cache root must still contribute its drive capacity");
            }
        }
        finally
        {
            stalledRoot.TrySetResult(true);
        }
    }

    [Fact]
    public async Task LogMount_MatchesHttpDescentAndTrailingSeparatorWithoutRefusingSiblingsOrNonHttpChildrenAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "lm-logmount-http-" + Guid.NewGuid().ToString("N"));
        string logsRoot = Path.Combine(root, "logs");
        string logsWithSlash = logsRoot + Path.DirectorySeparatorChar;
        string httpChild = Path.Combine(logsRoot, "http");
        string httpChildWithSlash = httpChild + Path.DirectorySeparatorChar;
        string siblingPrefix = Path.Combine(root, "logs2");
        string siblingCache = Path.Combine(root, "cache");
        string mountPointRoot = Path.Combine(root, "data");
        string mountLogsChild = Path.Combine(mountPointRoot, "logs");

        // 1. Reverse descent: a stall recorded on <logs>/http refuses <logs> immediately.
        TaskCompletionSource<bool> reverseStall = await StalledCacheMountReasonTests.StallAsync(httpChild);
        try
        {
            ServiceUnavailableException reverseError = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => LogMount.AskAsync(() => true, logsRoot, MountKind.Logs, CancellationToken.None).WaitAsync(AnswerWindow));
            Assert.Equal(LogMountNotAnswering, reverseError.StageKey);
        }
        finally
        {
            reverseStall.TrySetResult(true);
            await MountScene.UnansweredReadsEndAsync(root);
        }

        // 2. Trailing separator: a stall on <logs>/ refuses both <logs> and <logs>/http/, while siblings still answer.
        TaskCompletionSource<bool> trailingStall = await StalledCacheMountReasonTests.StallAsync(logsWithSlash);
        try
        {
            ServiceUnavailableException rootError = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => LogMount.AskAsync(() => true, logsRoot, MountKind.Logs, CancellationToken.None).WaitAsync(AnswerWindow));
            Assert.Equal(LogMountNotAnswering, rootError.StageKey);

            ServiceUnavailableException childError = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => LogMount.AskAsync(() => true, httpChildWithSlash, MountKind.Logs, CancellationToken.None).WaitAsync(AnswerWindow));
            Assert.Equal(LogMountNotAnswering, childError.StageKey);

            bool siblingPrefixAnswered = await LogMount.AskAsync(() => true, siblingPrefix, MountKind.Logs, CancellationToken.None).WaitAsync(AnswerWindow);
            bool siblingCacheAnswered = await LogMount.AskAsync(() => true, siblingCache, MountKind.Cache, CancellationToken.None).WaitAsync(AnswerWindow);
            Assert.True(siblingPrefixAnswered);
            Assert.True(siblingCacheAnswered);
        }
        finally
        {
            trailingStall.TrySetResult(true);
            await MountScene.UnansweredReadsEndAsync(root);
        }

        // 3. Non-http child isolation: a stalled cache mount point /data must not refuse /data/logs.
        TaskCompletionSource<bool> mountPointStall = await StalledCacheMountReasonTests.StallAsync(mountPointRoot);
        try
        {
            bool logsUnderMountAnswered = await LogMount.AskAsync(() => true, mountLogsChild, MountKind.Logs, CancellationToken.None).WaitAsync(AnswerWindow);
            Assert.True(logsUnderMountAnswered, "a stalled /data mount must not refuse an answering /data/logs child");
        }
        finally
        {
            mountPointStall.TrySetResult(true);
            await MountScene.UnansweredReadsEndAsync(root);
        }
    }

    [Fact]
    public async Task StatsExclusionsAndCorruptionStart_CancelPerDatasourceUnderRealLogPathAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        using var scene = new MountScene("alpha", "beta");
        string alphaLogs = scene.Datasource("alpha").LogPath;
        string betaLogs = scene.Datasource("beta").LogPath;
        string joinedKey = $"{alphaLogs}, {betaLogs}";
        scene.HoldListing("alpha");

        try
        {
            var stats = (StatsController)RuntimeHelpers.GetUninitializedObject(typeof(StatsController));
            await using var context = new AppDbContext(database.Options);
            SetField(stats, "_context", context);
            SetField(stats, "_stateRepository", scene.State);
            SetField(stats, "_capabilityService", new DatasourceCapabilityService(scene.Datasources));
            stats.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

            ActionResult<StatsExclusionsResponse>? exclusionsResult = null;
            Exception? exclusionsError = await Record.ExceptionAsync(async () =>
            {
                exclusionsResult = await stats.GetExcludedClients(CancellationToken.None).WaitAsync(AnswerWindow);
            });
            Assert.True(
                exclusionsError is null,
                $"GET /api/stats/exclusions must answer without reading the log mount while alpha's listing is held, but threw {exclusionsError?.GetType().Name}: {exclusionsError?.Message}");
            Assert.IsType<OkObjectResult>(exclusionsResult!.Result);
            Assert.False(MountScene.IsUnanswered(alphaLogs), $"expected exclusions read not to record stalled datasource path '{alphaLogs}' as unanswered");

            // The scan start takes no request token, so alpha's held listing ends the ask at the log mount's own
            // answer limit.
            ServiceUnavailableException reconcileError = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => stats.ReconcileAsync().WaitAsync(AnswerWindow));
            Assert.Equal(LogMountNotAnswering, reconcileError.StageKey);

            Assert.True(MountScene.IsUnanswered(alphaLogs), $"expected stalled datasource path '{alphaLogs}' to be recorded directly");
            Assert.False(MountScene.IsUnanswered(betaLogs), $"expected healthy datasource path '{betaLogs}' not to be recorded as unanswered");
            Assert.False(MountScene.IsUnanswered(joinedKey), $"expected joined path string '{joinedKey}' not to be recorded as unanswered");

            var corruption = new CorruptionDetectionService(
                NullLogger<CorruptionDetectionService>.Instance,
                scene.Configuration,
                scene.Paths,
                rustProcessHelper: null!,
                notifications: null!,
                scene.Datasources,
                dbContextFactory: null!,
                operationStateService: null!,
                operationTracker: null!,
                new DatasourceCapabilityService(scene.Datasources),
                Idle(),
                nginxLogRotationService: null!,
                scene.State,
                conflictChecker: null!);

            ServiceUnavailableException corruptionError = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => corruption.StartDetectionAsync(cancellationToken: CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(LogMountNotAnswering, corruptionError.StageKey);
        }
        finally
        {
            scene.MountAnswers();
            await scene.UnansweredReadsEndAsync().WaitAsync(AnswerWindow);
        }
    }

    [Fact]
    public void DatasourceCapabilityService_DoesNotWrapSyncCapabilitiesInTaskRunFanOut()
    {
        string path = Path.Combine(
            EndpointAuthorizationHost.FindRepositoryRoot(),
            "Api", "LancacheManager", "Core", "Services", "System", "DatasourceCapabilityService.cs");
        string source = File.ReadAllText(path);

        Assert.DoesNotContain("Task.Run(() => GetCapabilities(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Task.WhenAll(tasks).GetAwaiter().GetResult()", source, StringComparison.Ordinal);
    }
}
