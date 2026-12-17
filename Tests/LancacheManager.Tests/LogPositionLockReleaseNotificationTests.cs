using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.LogsControllerRustFileOperationsTests;

namespace LancacheManager.Tests;

[Collection(nameof(DatabaseResetCollection))]
public sealed class LogPositionLockReleaseNotificationTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task GetLogPositionsAsync_FirstRunTotalStoreSendsServiceCountsChangedOnceAsync()
    {
        using ControllerFixture fixture = new();
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "line\n", CancellationToken.None);
        fixture.RustHelper.CountHandler = (logsPath, _) => Task.FromResult(
            logsPath == fixture.AlphaLogPath
                ? new LogLineCountResult(12, 1, new Dictionary<string, long> { ["access.log"] = 12 })
                : new LogLineCountResult(0, 0, new Dictionary<string, long>()));

        IActionResult firstReply = await fixture.Controller
            .GetLogPositionsAsync(CancellationToken.None)
            // GetLogPositionsAsync gets no live token; WaitAsync only bounds the test's wait
            .WaitAsync(Wait, CancellationToken.None);

        Assert.IsType<OkObjectResult>(firstReply);
        Assert.Equal(12, fixture.State.GetLogTotalLines("alpha"));
        Assert.Single(fixture.Notifications.Sent(SignalREvents.ServiceCountsChanged));

        // Second call sees stored totalLines > 0 so no first-run store happens and no event is sent.
        IActionResult secondReply = await fixture.Controller
            .GetLogPositionsAsync(CancellationToken.None)
            // GetLogPositionsAsync gets no live token; WaitAsync only bounds the test's wait
            .WaitAsync(Wait, CancellationToken.None);

        Assert.IsType<OkObjectResult>(secondReply);
        Assert.Single(fixture.Notifications.Sent(SignalREvents.ServiceCountsChanged));
    }

    [Fact]
    public async Task DownloadHistoryUpgrade_MultiBatchEmitsServiceCountsChangedOnceAsync()
    {
        await using DownloadHistoryUpgradeTests.UpgradeHarness harness =
            await DownloadHistoryUpgradeTests.UpgradeHarness.CreateAsync();
        await DownloadHistoryUpgradeTests.SeedIslandAsync(harness, rows: 5, logsPerRow: 2);
        Guid operationId = harness.RegisterUpgrade();

        int batches = await harness.Service.RunAsync(
            operationId,
            batchSize: 1,
            replan: false,
            CancellationToken.None).WaitAsync(Wait, CancellationToken.None); // RunAsync gets no live token; WaitAsync only bounds the test's wait
        harness.Tracker.CompleteOperation(operationId, success: true);

        Assert.True(batches > 1, $"expected more than one batch with batchSize 1, got {batches}");
        Assert.Single(harness.NotificationRecorder.Sent(SignalREvents.ServiceCountsChanged));
    }

    [Fact]
    public async Task GetServiceCountsByDatasourceAsync_ProbesWriteAccessInParallelAsync()
    {
        using ControllerFixture fixture = new();
        fixture.CreateLogManagerBinary();
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "line\n", CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(fixture.BetaLogPath, "access.log"), "line\n", CancellationToken.None);
        fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
        {
            string progressPath = launch.ArgumentList[2];
            await File.WriteAllTextAsync(
                progressPath,
                "{\"is_processing\":false,\"percent_complete\":100,\"status\":\"completed\",\"service_counts\":{\"steam\":3}}",
                cancellationToken);
            return new ProcessExecutionResult
            {
                ExitCode = 0
            };
        };

        using CountdownEvent bothEntered = new(2);
        using ManualResetEventSlim releaseProbes = new(initialState: false);
        bool probesRanTogether = false;

        IPathResolver hookedResolver = CacheScanGateHarness.CreateProxy<IPathResolver>((method, args) =>
        {
            if (method.Name == nameof(IPathResolver.IsDirectoryWritable))
            {
                Assert.IsType<string>(args![0]);
                bothEntered.Signal();
                if (bothEntered.Wait(TimeSpan.FromSeconds(3)))
                {
                    probesRanTogether = true;
                    releaseProbes.Set();
                    return true;
                }
                releaseProbes.Wait(TimeSpan.FromSeconds(1));
                return false;
            }

            return method.Invoke(fixture.PathResolver, args);
        });

        LogsController controller = new(
            fixture.Processor,
            rustLogRemovalService: null!,
            NullLogger<LogsController>.Instance,
            hookedResolver,
            fixture.RustHelper,
            fixture.Datasources,
            fixture.State,
            nginxLogRotationService: null!,
            fixture.Checker,
            operationQueue: null!,
            fixture.RepairOwner,
            fixture.CacheManagement,
            (ISignalRNotificationService)(object)fixture.Notifications);

        ActionResult<List<DatasourceServiceCountsResponse>> reply;
        try
        {
            reply = await controller
                .GetServiceCountsByDatasourceAsync(CancellationToken.None)
                // GetServiceCountsByDatasourceAsync gets no live token; WaitAsync only bounds the test's wait
                .WaitAsync(TimeSpan.FromSeconds(8), CancellationToken.None);
        }
        finally
        {
            releaseProbes.Set();
        }

        Assert.True(
            probesRanTogether,
            "the two datasource write-access probes did not enter concurrently, so two stalled mounts would stack their wait limits");
        OkObjectResult ok = Assert.IsType<OkObjectResult>(reply.Result);
        List<DatasourceServiceCountsResponse> rows = Assert.IsType<List<DatasourceServiceCountsResponse>>(ok.Value);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.False(row.CountFailed);
            Assert.False(row.CountQueued);
            Assert.True(row.LogsWritable);
        });
    }

    [Fact]
    public async Task DatabaseReset_NonLogTableSendsNoServiceCountsChangedAsync()
    {
        ISignalRNotificationService notifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        await using DatabaseResetCommitEndingTests.ResetScene scene =
            await DatabaseResetCommitEndingTests.ResetScene.CreateAsync(notifications);

        await DatabaseResetSessionsClearedTests.RunResetAsync(
            scene.Service,
            scene.OperationId,
            ["Events"],
            CancellationToken.None).WaitAsync(Wait, CancellationToken.None); // RunResetAsync gets no live token; WaitAsync only bounds the test's wait

        Assert.Equal(OperationStatus.Completed, scene.Tracker.GetOperation(scene.OperationId)!.Status);
        Assert.Empty(((RecordingNotificationProxy)(object)notifications).Sent(SignalREvents.ServiceCountsChanged));
    }

    [Fact]
    public async Task OperationRepairFailOut_SendsServiceCountsChangedBesideDownloadsRefreshAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), $"lancache-repair-failout-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            ISignalRNotificationService notifications =
                DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            RecordingNotificationProxy recorder = (RecordingNotificationProxy)(object)notifications;
            DateTime now = new(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);

            await using OperationRepairTests.RepairHarness harness = await OperationRepairTests.RepairHarness.CreateAsync(
                root,
                apply: (_, _) => throw new IOException("simulated log position reset failure"),
                now: () => now,
                waitUntil: (retryAt, _) =>
                {
                    now = retryAt > now ? retryAt : now;
                    return Task.CompletedTask;
                },
                registrations: services => services.AddSingleton(notifications));

            Guid operationId = harness.Tracker.RegisterOperation(
                OperationType.LogRemoval,
                "Log removal repair fail-out test",
                new CancellationTokenSource(),
                ownerCompletes: true);
            OperationRepair repair = new()
            {
                Id = operationId,
                Type = OperationType.LogRemoval,
                Name = "Log removal repair fail-out test",
                StartedAt = now,
                LogRemoval = new LogRemovalRepair { Service = "steam" },
                Sources =
                [
                    new OperationRepairSource
                    {
                        Datasource = "alpha",
                        ResetLogPositions = true,
                        LogRewriteStarted = true
                    }
                ]
            };

            await harness.Owner.PrepareRepairAsync(repair, CancellationToken.None);
            await harness.Owner.StartWorkAsync(operationId, "alpha", CancellationToken.None);
            await harness.Owner.FinishRepairAsync(operationId, success: false, canceled: false, error: "interrupted")
                // FinishRepairAsync takes no token; WaitAsync only bounds the test's wait
                .WaitAsync(Wait, CancellationToken.None);

            OperationInfo tracked = Assert.IsType<OperationInfo>(harness.Tracker.GetOperation(operationId));
            DateTime deadline = DateTime.UtcNow + Wait;
            while (tracked.Repairing && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25, CancellationToken.None);
            }

            Assert.False(tracked.Repairing, "the repair did not reach fail-out within the wait limit");
            Assert.Equal("errors.operations.repairFailed", tracked.RepairError);
            Assert.NotEmpty(recorder.Sent(SignalREvents.DownloadsRefresh));
            Assert.Single(recorder.Sent(SignalREvents.ServiceCountsChanged));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
