using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheScanGateHarness;

namespace LancacheManager.Tests;

/// <summary>
/// The operation queue starts one request at a time. A game detection started through it (a schedule, Run Now,
/// or a waiting card it promotes) first checks the cache key scheme of every datasource, which lists the log
/// files. On a stalled log mount that start must not keep every other start waiting for as long as the mount
/// does.
/// </summary>
public sealed class StalledLogMountDetectionStartTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task AnotherStartAnswersWhileADetectionStartWaitsOnAStalledLogMountAsync()
    {
        // No log file on either datasource, so a detection that gets past the mount is refused for its key
        // scheme and starts no work.
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
        var detection = new GameCacheDetectionService(
            NullLogger<GameCacheDetectionService>.Instance,
            pathResolver: null!,
            fixture.RepairOwner,
            dbContextFactory: null!,
            detectionDataService: null!,
            evictedDetectionPreservationService: null!,
            unknownGameResolutionService: null!,
            fixture.RustHelper,
            notifications: null!,
            fixture.Datasources,
            new DatasourceCapabilityService(fixture.Datasources),
            fixture.Tracker,
            Idle(),
            fixture.State,
            fixture.Checker,
            battleNetStartupPass: null!);
        var queue = new OperationWaitlistService(
            fixture.Tracker,
            fixture.Checker,
            NullLogger<OperationWaitlistService>.Instance);
        using var mountAnswers = new ManualResetEventSlim();
        var stalledListing = StalledLogMountRouteTests.HoldRefreshLock(
            fixture.Datasources.GetDatasource("alpha")!,
            mountAnswers);

        var notice = new RunNotice(NotificationMode.All, RunTrigger.Scheduled);
        var detectionStarting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Guid?> StartDetectionAsync()
        {
            detectionStarting.TrySetResult();
            return await detection.StartDetectionAsync(notice, incremental: true);
        }

        var detectionStart = Task.Run(() => queue.EnqueueAsync(
            OperationType.GameDetection,
            ConflictScope.Bulk(),
            "Game Detection",
            StartDetectionAsync,
            CancellationToken.None,
            new GameDetectionRequestKey(DetectionScanType.Incremental),
            notice: notice));
        Task? otherStart = null;
        bool answered;
        try
        {
            // The queue runs the detection's start while it holds its turn; the other request is sent after.
            await detectionStarting.Task.WaitAsync(AnswerWindow);
            otherStart = Task.Run(() => queue.EnqueueAsync(
                OperationType.EvictionScan,
                ConflictScope.Bulk(),
                "Eviction Scan",
                () => Task.FromResult<Guid?>(Guid.NewGuid()),
                CancellationToken.None,
                OperationRequestKey.Plain));
            answered = await Task.WhenAny(otherStart, Task.Delay(AnswerWindow)) == otherStart;
        }
        finally
        {
            mountAnswers.Set();
            stalledListing.Join();
            await Task.WhenAny(
                Task.WhenAll(detectionStart, otherStart ?? Task.CompletedTask),
                Task.Delay(TimeSpan.FromSeconds(30)));
        }

        Assert.True(
            answered,
            "an eviction scan sent while a game detection start waited on the stalled log mount had no answer"
            + " 15 s later, so every other start and every waiting card waits as long as the mount does");
    }
}
