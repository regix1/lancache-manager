using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class ScheduledHeavyOperationWaitlistTests
{
    [Fact]
    public async Task ImmediateStartRefusalAcceptsTheEquivalentRegisteredScan()
    {
        var tracker = new UnifiedOperationTracker(new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        var starts = 0;
        Guid active = default;
        var result = await queue.EnqueueAsync(OperationType.EvictionScan, ConflictScope.Bulk(), "Eviction Scan", () =>
        {
            starts++;
            active = tracker.RegisterOperation(OperationType.EvictionScan, "Eviction Scan", new CancellationTokenSource());
            return Task.FromResult<Guid?>(null);
        }, OperationRequestKey.Plain);
        Assert.Equal(OperationStartStatus.AlreadyRunning, result.Status);
        Assert.NotEqual(OperationStartStatus.Queued, result.Status);
        Assert.Equal(active, result.OperationId);
        Assert.Equal(1, starts);
        Assert.Empty(tracker.GetWaitingOperations());
    }

    [Fact]
    public async Task CacheFileScan_ScheduledRun_EntersUniversalOperationWaitlistAsync()
    {
        var rustBinaryPath = Path.GetTempFileName();
        try
        {
            var queue = new RecordingOperationWaitlist();
            var pathResolver = CreateProxy<IPathResolver>((method, _) => method.Name switch
            {
                nameof(IPathResolver.GetRustCacheSizePath) => rustBinaryPath,
                _ => DefaultReturn(method.ReturnType)
            });
            var service = new TestCacheSizeScanScheduledService(
                pathResolver,
                queue,
                CreateStateService());
            var notice = new RunNotice(NotificationMode.Manual, RunTrigger.Manual);
            service.SelectRunNotice(notice);

            await service.InvokeScheduledAsync(CancellationToken.None);

            AssertQueueRequest(queue, OperationType.CacheSizeScan, "Cache File Scan");
            Assert.Same(notice, queue.Notice);
        }
        finally
        {
            File.Delete(rustBinaryPath);
        }
    }

    [Fact]
    public async Task GameDetection_ScheduledRun_EntersUniversalOperationWaitlistAsync()
    {
        var queue = new RecordingOperationWaitlist();
        var service = new TestGameDetectionService(queue, CreateStateService());
        var notice = new RunNotice(NotificationMode.Manual, RunTrigger.Startup);
        service.SelectRunNotice(notice);

        await service.InvokeScheduledAsync(CancellationToken.None);

        AssertQueueRequest(queue, OperationType.GameDetection, "Game Detection");
        Assert.Same(notice, queue.Notice);
    }

    [Fact]
    public async Task EvictionScan_ScheduledRun_EntersUniversalOperationWaitlistAsync()
    {
        var queue = new RecordingOperationWaitlist();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"scheduled-eviction-queue-{Guid.NewGuid():N}")
            .Options;
        await using var context = new AppDbContext(options);
        context.Downloads.Add(new Download { Service = "steam", ClientIp = "127.0.0.1" });
        await context.SaveChangesAsync();

        using var provider = new ServiceCollection()
            .AddSingleton(context)
            .BuildServiceProvider();
        var service = new TestCacheReconciliationService(provider, queue, CreateStateService());
        var notice = new RunNotice(NotificationMode.Silent, RunTrigger.Scheduled);
        service.SelectRunNotice(notice);

        await service.InvokeScheduledAsync(provider, CancellationToken.None);

        AssertQueueRequest(queue, OperationType.EvictionScan, "Eviction Scan");
        Assert.Same(notice, queue.Notice);
    }

    [Fact]
    public async Task EvictionScan_StartupDuplicate_CompletesStartupDependencyWithoutWaitingAsync()
    {
        var activeId = Guid.NewGuid();
        var queue = new RecordingOperationWaitlist(new OperationStartResponse
        {
            OperationId = activeId,
            Status = OperationStartStatus.AlreadyRunning
        });
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"startup-eviction-dedupe-{Guid.NewGuid():N}")
            .Options;
        await using var context = new AppDbContext(options);
        context.Downloads.Add(new Download { Service = "steam", ClientIp = "127.0.0.1" });
        await context.SaveChangesAsync();

        using var provider = new ServiceCollection()
            .AddSingleton(context)
            .BuildServiceProvider();
        var service = new TestCacheReconciliationService(provider, queue, CreateStateService());
        var notice = new RunNotice(NotificationMode.Manual, RunTrigger.Startup);
        service.SelectRunNotice(notice);

        await service.InvokeStartupAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        AssertQueueRequest(queue, OperationType.EvictionScan, "Eviction Scan");
        Assert.Same(notice, queue.Notice);
        Assert.True(service.FirstStartupScanComplete.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task QueuePromotion_HandsOffTheWaitingRunAsync()
    {
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(
            processManager,
            NullLogger<UnifiedOperationTracker>.Instance);
        var conflictChecker = OperationConflictTestServices.Create(
            tracker,
            NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(
            tracker,
            conflictChecker,
            NullLogger<OperationWaitlistService>.Instance);

        var blockerId = tracker.RegisterOperation(
            OperationType.LogProcessing,
            "Log Processing",
            new CancellationTokenSource());
        Guid startedId = default;
        var waitingRun = await queue.EnqueueAsync(
            OperationType.CacheSizeScan,
            ConflictScope.Bulk(),
            "Cache File Scan",
            () => Task.FromResult<Guid?>(startedId = tracker.RegisterOperation(
                OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource())),
            OperationRequestKey.Plain);

        Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);
        tracker.CompleteOperation(blockerId, success: true);

        var handedOn = await WaitForEndingAsync(tracker, waitingRun.OperationId);
        Assert.Equal(OperationStatus.Completed, handedOn.Status);
        Assert.False(handedOn.Canceled);
        Assert.Equal(startedId, handedOn.NextOperationId);
        var row = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == waitingRun.OperationId);
        Assert.Equal(OperationType.CacheSizeScan.ToWireString(), row.OperationType);
        Assert.Null(row.Error);
        Assert.Equal(startedId, row.NextOperationId);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(startedId)!.Status);
        Assert.Equal(OperationCancelResult.Requested, tracker.CancelOperation(waitingRun.OperationId));
        Assert.True(tracker.GetOperation(startedId)!.Canceled);
        tracker.CompleteOperation(startedId, success: false, canceled: true);
    }

    /// <summary>
    /// A blocker that finds nothing to do terminates as <see cref="OperationStatus.Skipped"/>.
    /// Skipped has to be terminal everywhere the queue looks, or the waiter behind it never
    /// promotes and the queue stalls with no error anywhere. Two things are asserted: the
    /// skipped blocker leaves the active set (that is what the conflict checker reads), and the
    /// waiting operation's own start delegate actually ran.
    /// </summary>
    [Fact]
    public async Task SkippedBlocker_PromotesTheWaitingOperationAsync()
    {
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(
            processManager,
            NullLogger<UnifiedOperationTracker>.Instance);
        var conflictChecker = OperationConflictTestServices.Create(
            tracker,
            NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(
            tracker,
            conflictChecker,
            NullLogger<OperationWaitlistService>.Instance);

        var blockerId = tracker.RegisterOperation(
            OperationType.LogProcessing,
            "Log Processing",
            new CancellationTokenSource());
        var startedId = Guid.NewGuid();
        var startCalls = 0;
        var waitingRun = await queue.EnqueueAsync(
            OperationType.CacheSizeScan,
            ConflictScope.Bulk(),
            "Cache File Scan",
            () =>
            {
                Interlocked.Increment(ref startCalls);
                return Task.FromResult<Guid?>(startedId);
            },
            OperationRequestKey.Plain);

        Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);
        Assert.Equal(0, Volatile.Read(ref startCalls));

        tracker.CompleteOperation(blockerId, success: true, skipped: true);

        Assert.Equal(OperationStatus.Skipped, tracker.GetOperation(blockerId)?.Status);
        Assert.DoesNotContain(tracker.GetActiveOperations(), op => op.Id == blockerId);

        var promoted = await WaitForEndingAsync(tracker, waitingRun.OperationId);
        Assert.Equal(OperationStatus.Completed, promoted.Status);
        Assert.Equal(startedId, promoted.NextOperationId);
        Assert.Equal(1, Volatile.Read(ref startCalls));
    }

    [Fact]
    public async Task WaitingScheduledOperation_CanBeCanceledBeforePromotionAsync()
    {
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(
            processManager,
            NullLogger<UnifiedOperationTracker>.Instance);
        var conflictChecker = OperationConflictTestServices.Create(
            tracker,
            NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(
            tracker,
            conflictChecker,
            NullLogger<OperationWaitlistService>.Instance);

        var blockerId = tracker.RegisterOperation(
            OperationType.LogProcessing,
            "Log Processing",
            new CancellationTokenSource());
        var startCalls = 0;
        var waitingRun = await queue.EnqueueAsync(
            OperationType.GameDetection,
            ConflictScope.Bulk(),
            "Game Detection",
            () =>
            {
                Interlocked.Increment(ref startCalls);
                return Task.FromResult<Guid?>(Guid.NewGuid());
            },
            new GameDetectionRequestKey(DetectionScanType.Full));

        Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);
        Assert.Equal(OperationCancelResult.Requested, tracker.CancelOperation(waitingRun.OperationId));
        var canceled = await WaitForEndingAsync(tracker, waitingRun.OperationId);
        Assert.Equal(OperationStatus.Canceled, canceled.Status);
        Assert.Null(canceled.NextOperationId);

        tracker.CompleteOperation(blockerId, success: true);
        await Task.Delay(200);
        Assert.Equal(0, Volatile.Read(ref startCalls));
    }

    [Fact]
    public async Task PromotionRefusal_RequeuesAndRetriesInsteadOfDroppingScheduledOperationAsync()
    {
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(
            processManager,
            NullLogger<UnifiedOperationTracker>.Instance);
        var conflictChecker = OperationConflictTestServices.Create(
            tracker,
            NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(
            tracker,
            conflictChecker,
            NullLogger<OperationWaitlistService>.Instance);

        var blockerId = tracker.RegisterOperation(
            OperationType.LogProcessing,
            "Log Processing",
            new CancellationTokenSource());
        var startCalls = 0;
        var startedId = Guid.NewGuid();
        var waitingRun = await queue.EnqueueAsync(
            OperationType.EvictionScan,
            ConflictScope.Bulk(),
            "Eviction Scan",
            () => Task.FromResult<Guid?>(
                Interlocked.Increment(ref startCalls) == 1 ? null : startedId),
            OperationRequestKey.Plain);

        Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);
        tracker.CompleteOperation(blockerId, success: true);

        var handedOn = await WaitForEndingAsync(tracker, waitingRun.OperationId);
        Assert.Equal(2, Volatile.Read(ref startCalls));
        Assert.Equal(OperationStatus.Completed, handedOn.Status);
        Assert.Equal(startedId, handedOn.NextOperationId);
    }

    [Fact]
    public async Task ImmediateStartRefusal_ParksAndRetriesInsteadOfDroppingScheduledOperationAsync()
    {
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(
            processManager,
            NullLogger<UnifiedOperationTracker>.Instance);
        var conflictChecker = OperationConflictTestServices.Create(
            tracker,
            NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(
            tracker,
            conflictChecker,
            NullLogger<OperationWaitlistService>.Instance);

        var startCalls = 0;
        var startedId = Guid.NewGuid();
        var waitingRun = await queue.EnqueueAsync(
            OperationType.EvictionScan,
            ConflictScope.Bulk(),
            "Eviction Scan",
            () => Task.FromResult<Guid?>(
                Interlocked.Increment(ref startCalls) == 1 ? null : startedId),
            OperationRequestKey.Plain);

        Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);
        Assert.NotEqual(Guid.Empty, waitingRun.OperationId);

        var handedOn = await WaitForEndingAsync(tracker, waitingRun.OperationId);
        Assert.Equal(2, Volatile.Read(ref startCalls));
        Assert.Equal(OperationStatus.Completed, handedOn.Status);
        Assert.Equal(startedId, handedOn.NextOperationId);
    }

    // A bounded wait used as a failure detector: promotion runs off the terminal that triggers it.
    private static async Task<OperationInfo> WaitForEndingAsync(UnifiedOperationTracker tracker, Guid operationId)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (true)
        {
            if (tracker.GetOperation(operationId) is { } operation && operation.Status.IsTerminal()) return operation;
            Assert.True(DateTime.UtcNow < deadline, $"Operation {operationId} never ended");
            await Task.Delay(10);
        }
    }

    private static void AssertQueueRequest(
        RecordingOperationWaitlist queue,
        OperationType expectedType,
        string expectedName)
    {
        Assert.Equal(expectedType, queue.Type);
        Assert.Equal(ConflictScope.Bulk(), queue.Scope);
        Assert.Equal(expectedName, queue.DisplayName);
        Assert.NotNull(queue.Start);
    }

    private static IStateService CreateStateService()
        => CreateProxy<IStateService>((method, _) => method.Name switch
        {
            nameof(IStateService.GetServiceInterval) => null,
            nameof(IStateService.GetServiceRunOnStartup) => null,
            nameof(IStateService.GetEvictedDataMode) => EvictedDataMode.Show.ToWireString(),
            _ => DefaultReturn(method.ReturnType)
        });

    private static T CreateProxy<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, ProxyDispatch<T>>();
        ((ProxyDispatch<T>)(object)proxy).Handler = handler;
        return proxy;
    }

    private static object? DefaultReturn(Type returnType)
    {
        if (returnType == typeof(void))
        {
            return null;
        }

        if (returnType == typeof(Task))
        {
            return Task.CompletedTask;
        }

        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var resultType = returnType.GetGenericArguments()[0];
            var fromResult = typeof(Task)
                .GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(resultType);
            return fromResult.Invoke(null, [DefaultValue(resultType)]);
        }

        return DefaultValue(returnType);
    }

    private static object? DefaultValue(Type type)
        => !type.IsValueType || Nullable.GetUnderlyingType(type) != null
            ? null
            : Activator.CreateInstance(type);

    private class ProxyDispatch<T> : DispatchProxy where T : class
    {
        public Func<MethodInfo, object?[]?, object?>? Handler { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler!(targetMethod!, args);
    }

    private sealed class RecordingOperationWaitlist : IOperationWaitlist
    {
        private readonly OperationStartResponse _response;

        public RecordingOperationWaitlist(OperationStartResponse? response = null)
        {
            _response = response ?? new OperationStartResponse
            {
                OperationId = Guid.NewGuid(),
                Status = OperationStartStatus.Queued
            };
        }

        public OperationType? Type { get; private set; }
        public ConflictScope? Scope { get; private set; }
        public string? DisplayName { get; private set; }
        public Func<Task<Guid?>>? Start { get; private set; }
        public RunNotice? Notice { get; private set; }

        public Task<OperationStartResponse> EnqueueAsync(
            OperationType type,
            ConflictScope scope,
            string displayName,
            Func<Task<Guid?>> start,
            OperationRequestKey requestKey,
            bool reportRefusal = false,
            RunNotice? notice = null,
            string? target = null,
            CancellationToken cancellationToken = default)
        {
            Type = type;
            Scope = scope;
            DisplayName = displayName;
            Start = start;
            Notice = notice;
            return Task.FromResult(_response);
        }

        public Task<T> RunLockedAsync<T>(Func<Task<T>> section, CancellationToken cancellationToken) => section();

        public Task<OperationConflictResponse?> StartUnlessBusyAsync(
            OperationType type,
            ConflictScope scope,
            Func<Task<Guid?>> start,
            OperationRequestKey requestKey,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class TestCacheSizeScanScheduledService : CacheSizeScanScheduledService
    {
        public TestCacheSizeScanScheduledService(
            IPathResolver pathResolver,
            IOperationWaitlist operationQueue,
            IStateService stateService)
            : base(
                cacheService: null!,
                pathResolver,
                operationQueue,
                stateService,
                // Read only when the scan binary is missing; this test's binary path exists.
                null!,
                NullLogger<CacheSizeScanScheduledService>.Instance,
                new ConfigurationBuilder().Build())
        {
        }

        public Task InvokeScheduledAsync(CancellationToken cancellationToken) => base.ExecuteWorkAsync(cancellationToken);
    }

    private sealed class TestGameDetectionService : GameDetectionService
    {
        public TestGameDetectionService(IOperationWaitlist operationQueue, IStateService stateService)
            : base(
                detectionService: null!,
                stateService,
                pathResolver: null!,
                scopeFactory: null!,
                cacheReconciliationService: null!,
                operationQueue,
                NullLogger<GameDetectionService>.Instance,
                new ConfigurationBuilder().Build())
        {
        }

        public Task InvokeScheduledAsync(CancellationToken cancellationToken) => base.ExecuteWorkAsync(cancellationToken);
    }

    private sealed class TestCacheReconciliationService : CacheReconciliationService
    {
        public TestCacheReconciliationService(
            IServiceProvider serviceProvider,
            IOperationWaitlist operationQueue,
            IStateService stateService)
            : base(
                serviceProvider,
                NullLogger<CacheReconciliationService>.Instance,
                new ConfigurationBuilder().Build(),
                datasourceService: null!,
                stateService,
                notifications: null!,
                operationTracker: null!,
                rustProcessHelper: null!,
                nginxLogRotationService: null!,
                pathResolver: null!,
                gameCacheDetectionDataService: null!,
                gameCacheDetectionService: null!,
                evictedDetectionPreservationService: null!,
                operationQueue,
                CreateProxy<IHostApplicationLifetime>((method, _) => DefaultReturn(method.ReturnType)),
                capabilityService: null!,
                CacheScanGateHarness.Idle())
        {
        }

        public Task InvokeScheduledAsync(IServiceProvider scopedServices, CancellationToken cancellationToken)
            => base.ExecuteWorkAsync(scopedServices, cancellationToken);

        public Task InvokeStartupAsync(CancellationToken cancellationToken) => base.OnStartupAsync(cancellationToken);
    }
}
