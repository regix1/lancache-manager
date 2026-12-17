using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// Covers cache-mount stall bounds, queued service-count responses, and unfinished line-count flags
/// across <see cref="LogMount"/>, <see cref="CacheManagementService"/>, <see cref="CacheController"/>,
/// <see cref="SystemController"/>, and <see cref="LogsController"/>.
/// </summary>
public sealed class CacheMountBoundsTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task LogMount_ReportsDistinctStageKeysForCacheAndLogMountsAsync()
    {
        string probePath = Path.Combine(Path.GetTempPath(), "lm-mount-kind-" + Guid.NewGuid().ToString("N"));
        var mount = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var priorRequest = new CancellationTokenSource();
        Task<bool> stalled = LogMount.AwaitAsync(() =>
        {
            blocked.TrySetResult();
            return mount.Task;
        }, probePath, priorRequest.Token);
        await blocked.Task.WaitAsync(AnswerWindow);
        await priorRequest.CancelAsync();
        await Record.ExceptionAsync(() => stalled.WaitAsync(AnswerWindow));

        try
        {
            ServiceUnavailableException cacheAsyncError = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => LogMount.AskAsync(() => true, probePath, MountKind.Cache, CancellationToken.None));
            Assert.Equal("errors.cache.mountNotAnswering", cacheAsyncError.StageKey);
            Assert.Contains("cache directory", cacheAsyncError.Message, StringComparison.Ordinal);

            ServiceUnavailableException cacheSyncError = Assert.Throws<ServiceUnavailableException>(
                () => LogMount.Ask(() => true, probePath, MountKind.Cache));
            Assert.Equal("errors.cache.mountNotAnswering", cacheSyncError.StageKey);

            ServiceUnavailableException logError = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => LogMount.AskAsync(() => true, probePath, CancellationToken.None));
            Assert.Equal("errors.logs.mountNotAnswering", logError.StageKey);
            Assert.Contains("log directory", logError.Message, StringComparison.Ordinal);
        }
        finally
        {
            mount.TrySetResult(true);
        }
    }

    [Fact]
    public async Task ServiceCountsRoutes_ReportCountQueuedAndStageKeyWhileLockedAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.CreateLogManagerBinary();
        await using LogFileLock rewriteLock = await fixture.RepairOwner.LockLogFilesAsync(
            operationId: null,
            OperationType.GameRemoval,
            LogFileLockKind.Rewrite,
            CancellationToken.None);

        Task<ActionResult<List<DatasourceServiceCountsResponse>>> byDatasourceTask =
            fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None);
        Task<ActionResult<Dictionary<string, ulong>>> aggregateTask =
            fixture.Controller.GetServiceCountsAsync(CancellationToken.None);

        ActionResult<List<DatasourceServiceCountsResponse>> byDatasourceResult =
            await byDatasourceTask.WaitAsync(AnswerWindow);
        DatasourceServiceCountsResponse row = Assert.Single(
            Assert.IsType<List<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>(byDatasourceResult.Result).Value));
        Assert.True(row.CountQueued);
        Assert.False(row.CountFailed);
        Assert.Empty(row.ServiceCounts);

        ServiceUnavailableException aggregateError = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => aggregateTask.WaitAsync(AnswerWindow));
        Assert.Equal("errors.logs.countQueued", aggregateError.StageKey);
    }

    [Fact]
    public async Task GetLogPositions_SetsTotalLinesUnknownOnlyWhenCountDidNotFinishAsync()
    {
        using var emptyFixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        emptyFixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(0, 1, new Dictionary<string, long>()));

        DatasourceLogPositionResponse emptyRow = Assert.Single(
            Assert.IsType<List<DatasourceLogPositionResponse>>(
                Assert.IsType<OkObjectResult>(
                    await emptyFixture.Controller.GetLogPositionsAsync(CancellationToken.None)).Value));
        Assert.Equal(0, emptyRow.TotalLines);
        Assert.False(emptyRow.TotalLinesUnknown);

        using var busyFixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        await using LogFileLock rewriteLock = await busyFixture.RepairOwner.LockLogFilesAsync(
            operationId: null,
            OperationType.GameRemoval,
            LogFileLockKind.Rewrite,
            CancellationToken.None);

        DatasourceLogPositionResponse busyRow = Assert.Single(
            Assert.IsType<List<DatasourceLogPositionResponse>>(
                Assert.IsType<OkObjectResult>(
                    await busyFixture.Controller.GetLogPositionsAsync(CancellationToken.None).WaitAsync(AnswerWindow)).Value));
        Assert.Equal(0, busyRow.TotalLines);
        Assert.True(busyRow.TotalLinesUnknown);
    }

    [Fact]
    public async Task SystemPermissions_AnswersOkWithCacheMissingWhenCacheMountIsStalledAsync()
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync();
        ResolvedDatasource datasource = Assert.Single(harness.Datasources.GetDatasources());
        var systemController = new SystemController(
            (StateService)harness.StateService,
            new ConfigurationBuilder().Build(),
            NullLogger<SystemController>.Instance,
            harness.Paths,
            cacheClearingService: null!,
            steamKit2Service: null!,
            harness.Datasources,
            notifications: null!,
            userPreferencesService: null!,
            new DatasourceCapabilityService(harness.Datasources),
            nginxLogRotationService: null!,
            harness.Service,
            dbContextFactory: null!,
            claimWindow: null!)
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
        }, datasource.CachePath, priorRequest.Token);
        await blocked.Task.WaitAsync(AnswerWindow);
        await priorRequest.CancelAsync();
        await Record.ExceptionAsync(() => stalled.WaitAsync(AnswerWindow));

        try
        {
            ActionResult<SystemPermissionsResponse> reply = await systemController
                .GetPermissions(CancellationToken.None)
                .WaitAsync(AnswerWindow);
            SystemPermissionsResponse permissions = Assert.IsType<SystemPermissionsResponse>(
                Assert.IsType<OkObjectResult>(reply.Result).Value);
            Assert.False(permissions.Cache.Exists);
            Assert.False(permissions.Cache.Writable);
            Assert.NotNull(permissions.DockerSocket);
        }
        finally
        {
            mount.TrySetResult(true);
        }
    }

    [Fact]
    public async Task CacheClearRoutesAndCacheRead_ThrowCacheMountNotAnsweringOnStalledCacheMountAsync()
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync();
        ResolvedDatasource datasource = Assert.Single(harness.Datasources.GetDatasources());
        var countPaths = (CountRunHarness.CountPathResolver)(object)harness.Paths;
        var cacheChecks = new StalledCacheMountProbeTests.HeldWriteChecks(countPaths.Inner, datasource.CachePath);
        countPaths.Inner = cacheChecks.Paths;
        TimeSpan probeWindow = LogMount.AnswerLimit + TimeSpan.FromSeconds(10);

        cacheChecks.HoldFrom(1);
        try
        {
            ServiceUnavailableException clearAllError = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => harness.Controller.ClearAllCacheAsync().WaitAsync(probeWindow));
            Assert.Equal("errors.cache.mountNotAnswering", clearAllError.StageKey);

            ServiceUnavailableException clearOneError = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => harness.Controller.ClearDatasourceCacheAsync(datasource.Name).WaitAsync(probeWindow));
            Assert.Equal("errors.cache.mountNotAnswering", clearOneError.StageKey);

            ServiceUnavailableException cacheReadError = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => harness.Service.GetCacheInfoAsync().WaitAsync(probeWindow));
            Assert.Equal("errors.cache.mountNotAnswering", cacheReadError.StageKey);
        }
        finally
        {
            cacheChecks.Answer();
        }
    }
}
