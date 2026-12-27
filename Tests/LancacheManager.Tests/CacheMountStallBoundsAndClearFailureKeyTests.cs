using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// Covers multi-datasource parallel mount probes in <see cref="DatasourceService"/> and
/// <see cref="CacheRouteGuards.DenyIfKeyDependentUnavailable"/>, plus keyed refusal stage keys and context
/// propagation across corruption, service, and game removal failure handlers.
/// </summary>
public sealed class CacheMountStallBoundsAndClearFailureKeyTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task DenyIfKeyDependentUnavailable_ProbesMultipleDatasourcesInParallelAsync()
    {
        using var scene = new StalledLogMountBackgroundReadsTests.MountScene("alpha", "beta");
        var capability = new DatasourceCapabilityService(scene.Datasources);
        scene.HoldListing("alpha");
        scene.HoldListing("beta");

        using CancellationTokenSource cts = new();
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => CacheRouteGuards.DenyIfKeyDependentUnavailable(capability, cts.Token).WaitAsync(AnswerWindow));

            string alphaLogs = scene.Datasource("alpha").LogPath;
            string betaLogs = scene.Datasource("beta").LogPath;
            bool alphaRecorded = StalledLogMountBackgroundReadsTests.MountScene.IsUnanswered(alphaLogs);
            bool betaRecorded = StalledLogMountBackgroundReadsTests.MountScene.IsUnanswered(betaLogs);

            Assert.True(alphaRecorded, $"expected alpha log path '{alphaLogs}' to run under its own mount ask");
            Assert.True(betaRecorded, $"expected beta log path '{betaLogs}' to run under its own mount ask in parallel");
        }
        finally
        {
            scene.MountAnswers();
            await scene.UnansweredReadsEndAsync().WaitAsync(AnswerWindow);
        }
    }

    [Fact]
    public async Task ClearAllCache_TwoStalledCacheMountsEndWithinOneLimitAndKeepStoredAccessAsync()
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync(datasourceNames: ["alpha", "beta"]);
        ResolvedDatasource alpha = harness.Datasources.GetDatasource("alpha")!;
        ResolvedDatasource beta = harness.Datasources.GetDatasource("beta")!;
        var countPaths = (CountRunHarness.CountPathResolver)(object)harness.Paths;
        var cacheChecks = new StalledCacheMountProbeTests.HeldWriteChecks(countPaths.Inner, alpha.CachePath, beta.CachePath);
        countPaths.Inner = cacheChecks.Paths;

        // One AnswerLimit plus modest headroom; two sequential stalls would exceed 20 s.
        TimeSpan singleLimitWindow = LogMount.AnswerLimit + TimeSpan.FromSeconds(5);
        cacheChecks.HoldFrom(1);
        try
        {
            ServiceUnavailableException error = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => harness.Controller.ClearAllCacheAsync().WaitAsync(singleLimitWindow));
            Assert.Equal("errors.cache.mountNotAnswering", error.StageKey);
            Assert.Equal(DirectoryWriteAccess.Writable, alpha.CacheWriteAccess);
            Assert.Equal(DirectoryWriteAccess.Writable, beta.CacheWriteAccess);
        }
        finally
        {
            cacheChecks.Answer();
        }
    }

    [Fact]
    public async Task ServiceAndGameRemoval_MergeKeyedApiExceptionContextIntoCardEventsAsync()
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync();
        await using (AppDbContext db = await harness.Contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Service = "riot",
                Url = "/channels/public/riot.bundle",
                ClientIp = "10.0.0.1",
                Timestamp = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        ResolvedDatasource datasource = Assert.Single(harness.Datasources.GetDatasources());
        string cachePath = datasource.CachePath;
        Directory.CreateDirectory(harness.Paths.GetCacheDirectory());
        Directory.CreateDirectory(harness.Paths.GetLogsDirectory());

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
            new ServiceCollection().BuildServiceProvider());

        var mount = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The record a read leaves once it ran past its limit, made without waiting that limit out: what is tested
        // here begins after it.
        typeof(LogMount).GetMethod("RecordUnanswered", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [cachePath, mount.Task, Environment.TickCount64, true]);
        try
        {
            IActionResult serviceStart = await harness.Controller.ClearServiceCacheAsync(
                "riot", CacheRemovalScope.CacheFiles);
            Guid serviceOpId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(serviceStart).Value).OperationId!.Value;
            // The ending event goes out after the tracker shows the run as ended, so the event itself is waited for.
            await harness.Notifications.WhenEventAsync(SignalREvents.ServiceRemovalComplete).WaitAsync(AnswerWindow);

            ServiceRemovalProgress serviceProgress = Assert.Single(
                harness.Notifications.PayloadsFor<ServiceRemovalProgress>(SignalREvents.ServiceRemovalProgress),
                notice => notice.OperationId == serviceOpId && notice.StageKey == "errors.cache.mountNotAnswering");
            Assert.Equal(cachePath, Assert.IsType<string>(serviceProgress.Context?["path"]));

            ServiceRemovalComplete serviceComplete = Assert.Single(
                harness.Notifications.PayloadsFor<ServiceRemovalComplete>(SignalREvents.ServiceRemovalComplete),
                notice => notice.OperationId == serviceOpId);
            Assert.Equal("errors.cache.mountNotAnswering", serviceComplete.StageKey);
            Assert.Equal(cachePath, Assert.IsType<string>(serviceComplete.Context?["path"]));

            IActionResult gameStart = await games.RemoveNamedGameFromCacheAsync(
                "riot", "Valorant", CacheRemovalScope.CacheFiles, "valorant");
            Guid gameOpId = Assert.IsType<GameRemovalStartResponse>(Assert.IsType<AcceptedResult>(gameStart).Value).OperationId;
            await harness.Notifications.WhenEventAsync(SignalREvents.GameRemovalComplete).WaitAsync(AnswerWindow);

            GameRemovalProgress gameProgress = Assert.Single(
                harness.Notifications.PayloadsFor<GameRemovalProgress>(SignalREvents.GameRemovalProgress),
                notice => notice.OperationId == gameOpId && notice.StageKey == "errors.cache.mountNotAnswering");
            Assert.Equal(cachePath, Assert.IsType<string>(gameProgress.Context?["path"]));

            GameRemovalComplete gameComplete = Assert.Single(
                harness.Notifications.PayloadsFor<GameRemovalComplete>(SignalREvents.GameRemovalComplete),
                notice => notice.OperationId == gameOpId);
            Assert.Equal("errors.cache.mountNotAnswering", gameComplete.StageKey);
            Assert.Equal(cachePath, Assert.IsType<string>(gameComplete.Context?["path"]));
        }
        finally
        {
            mount.TrySetResult(true);
        }
    }

    [Fact]
    public async Task CorruptionRemoval_PreservesKeyedApiExceptionStageKeyAndContextAsync()
    {
        await using var fixture = new CorruptionRemovalContractTests.RemovalRun(
            CorruptionDetectionMethod.RepeatedMiss, transport: true);
        ResolvedDatasource datasource = Assert.Single(fixture.Datasources);
        string logPath = datasource.LogPath;

        Task<bool> run = fixture.RunAsync();
        await fixture.Pipe!.ConnectAsync();
        Guid operationId = Assert.Single(fixture.Tracker.GetActiveOperations(OperationType.CorruptionRemoval)).Id;

        TaskCompletionSource<bool> mount = await StalledCacheMountReasonTests.StallAsync(logPath);
        try
        {
            await fixture.Pipe.SendAsync(
                """{"status":"completed","stageKey":"signalr.corruptionRemove.finalizing","context":{"service":"steam","count":1,"files":1,"alreadyMissing":0,"healed":0,"bytesFreed":1024},"percentComplete":100,"filesProcessed":1,"totalFiles":1}""",
                0);
            bool succeeded = await run.WaitAsync(AnswerWindow);
            Assert.False(succeeded);

            OperationInfo operation = Assert.IsType<OperationInfo>(fixture.Tracker.GetOperation(operationId));
            Assert.Equal(OperationStatus.Failed, operation.Status);
            Assert.Equal("errors.logs.mountNotAnswering", operation.Message);
            Assert.NotNull(operation.FailureReason);
            Assert.Equal("errors.logs.mountNotAnswering", operation.FailureReason.StageKey);
            Assert.Equal(logPath, Assert.IsType<string>(operation.FailureReason.Context["path"]));
        }
        finally
        {
            mount.TrySetResult(true);
        }
    }

    [Fact]
    public async Task CorruptionRemoval_SilenceStopUsesStageKeyWithoutErrorDetailAsync()
    {
        await using var fixture = new CorruptionRemovalContractTests.RemovalRun(
            CorruptionDetectionMethod.Structural, transport: true);
        RustProcessHelper.ChildSilenceLimit.Value = TimeSpan.FromSeconds(1);
        try
        {
            Task<bool> run = fixture.RunAsync();
            await fixture.Pipe!.ConnectAsync();
            Guid operationId = Assert.Single(fixture.Tracker.GetActiveOperations(OperationType.CorruptionRemoval)).Id;

            bool succeeded = await run.WaitAsync(AnswerWindow);
            Assert.False(succeeded);

            OperationInfo operation = Assert.IsType<OperationInfo>(fixture.Tracker.GetOperation(operationId));
            Assert.Equal(OperationStatus.Failed, operation.Status);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, operation.Message);
            Assert.NotNull(operation.FailureReason);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, operation.FailureReason.StageKey);
            Assert.DoesNotContain("errorDetail", operation.FailureReason.Context.Keys);
        }
        finally
        {
            RustProcessHelper.ChildSilenceLimit.Value = null;
        }
    }
}
