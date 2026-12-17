using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

public sealed class CacheControllerCancelTests
{
    // An evicted-data removal changes the cache, so the browser going away while it opens its lookup does not
    // stop it: it still reaches the queue.
    [Theory]
    [InlineData("epic", "epic-cancel-app")]
    [InlineData("steam", "730")]
    public async Task RemoveEvicted_WhenTheBrowserLeavesAtDbContextCreation_StillQueuesAsync(
        string scope,
        string key)
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync();
        var contexts = new BlockingDbContexts(harness.Contexts);
        var waitlist = new CacheFileCountRouteTests.RecordingWaitlist();
        CacheController controller = CreateController(harness, contexts, waitlist);

        using var cancellation = new CancellationTokenSource();
        Task call = AskRemoveEvictedAsync(controller, scope, key, cancellation.Token);

        await contexts.FirstCreateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        contexts.ReleaseFirstCreate.TrySetResult(true);

        Exception? stopped = await Record.ExceptionAsync(() => call.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(stopped is null, $"the removal stopped when its browser went away: {stopped?.GetType().Name}");
        Assert.Single(waitlist.Calls);
    }

    // The same while it reads the game's name for its card.
    [Theory]
    [InlineData("epic", "epic-cancel-app")]
    [InlineData("steam", "730")]
    public async Task RemoveEvicted_WhenTheBrowserLeavesAtDetectionLookup_StillQueuesAsync(
        string scope,
        string key)
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync();
        await using TestDatabase database = await TestDatabase.CreateAsync();
        bool lookupReached = false;
        bool lookupFinished = false;
        using var cancellation = new CancellationTokenSource();
        var gate = new CleanupCommandGate
        {
            ReaderStarting = (DbCommand command, CancellationToken _) =>
            {
                if (command.CommandText.Contains("CachedGameDetections", StringComparison.Ordinal))
                {
                    lookupReached = true;
                    cancellation.Cancel();
                }

                return Task.CompletedTask;
            },
            ReaderFinished = (DbCommand command, CancellationToken _) =>
            {
                if (command.CommandText.Contains("CachedGameDetections", StringComparison.Ordinal))
                {
                    lookupFinished = true;
                }

                return Task.CompletedTask;
            }
        };

        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(database.ConnectionString)
            .AddInterceptors(gate)
            .Options;
        var waitlist = new CacheFileCountRouteTests.RecordingWaitlist();
        CacheController controller = CreateController(harness, new TestDbContextFactory(options), waitlist);

        Exception? stopped = await Record.ExceptionAsync(
            () => AskRemoveEvictedAsync(controller, scope, key, cancellation.Token).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(lookupReached);
        Assert.True(stopped is null, $"the removal stopped when its browser went away: {stopped?.GetType().Name}");
        Assert.True(lookupFinished);
        Assert.Single(waitlist.Calls);
    }

    private static Task AskRemoveEvictedAsync(CacheController controller, string scope, string key, CancellationToken cancellationToken) =>
        ClientGroupWriteAfterDisconnectTests.AskAsync(
            controller,
            nameof(CacheController.RemoveEvictedForEntityAsync),
            new Dictionary<string, object?> { ["scope"] = scope, ["key"] = key },
            cancellationToken);

    // The cache card's size read loads the saved scan behind the scan-file lock. A browser that has gone
    // away stops it at that lock instead of reading the file and answering nobody.
    [Fact]
    public async Task ACanceledCacheSizeReadStopsAtTheSavedScanAsync()
    {
        using ProcessManager processes = new(NullLogger<ProcessManager>.Instance);
        var controller = (CacheController)RuntimeHelpers.GetUninitializedObject(typeof(CacheController));
        CacheScanGateHarness.SetField(controller, "_cacheService", SavedScanReader());
        CacheScanGateHarness.SetField(
            controller, "_operationTracker", new UnifiedOperationTracker(processes, NullLogger<UnifiedOperationTracker>.Instance));
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.GetCacheSizeAsync(force: false, canceled.Token));
    }

    // The stale answer the size read falls back to is the same saved-scan read, so it stops the same way.
    [Fact]
    public async Task ACanceledStaleSizeReadStopsAtTheSavedScanAsync()
    {
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CallBindingTokenAsync(
            SavedScanReader(),
            nameof(CacheManagementService.GetStaleCachedSizeResultAsync),
            new Dictionary<string, object?>(),
            canceled.Token));
    }

    /// <summary>
    /// Calls a method with every token parameter it declares bound to <paramref name="cancellationToken"/> and every other
    /// parameter to the value named here or its default, so the call compiles whether or not the method takes a token.
    /// </summary>
    internal static Task CallBindingTokenAsync(
        object target,
        string method,
        IReadOnlyDictionary<string, object?> values,
        CancellationToken cancellationToken)
    {
        MethodInfo called = target.GetType().GetMethod(method)!;
        object?[] arguments = called.GetParameters()
            .Select(object? (ParameterInfo parameter) => parameter.ParameterType == typeof(CancellationToken)
                ? cancellationToken
                : values.TryGetValue(parameter.Name!, out object? value) ? value : parameter.DefaultValue)
            .ToArray();
        return (Task)called.Invoke(target, arguments)!;
    }

    // No saved scan on disk and none in memory: the read takes the scan-file lock, finds no file and answers null.
    private static CacheManagementService SavedScanReader()
    {
        var service = (CacheManagementService)RuntimeHelpers.GetUninitializedObject(typeof(CacheManagementService));
        CacheScanGateHarness.SetField(service, "_logger", NullLogger<CacheManagementService>.Instance);
        CacheScanGateHarness.SetField(service, "_cachedScanFilePath", Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json"));
        return service;
    }

    private static CacheController CreateController(
        CountRunHarness harness,
        IDbContextFactory<AppDbContext> contexts,
        CacheFileCountRouteTests.RecordingWaitlist waitlist) =>
        new(
            cacheService: harness.Service,
            cacheClearingService: null!,
            corruptionDetectionService: null!,
            logger: NullLogger<CacheController>.Instance,
            pathResolver: harness.Paths,
            notifications: harness.Notifications,
            rustProcessHelper: harness.Rust,
            nginxLogRotationService: null!,
            operationTracker: harness.Tracker,
            datasourceService: harness.Datasources,
            dbContextFactory: contexts,
            reconciliationService: null!,
            conflictChecker: harness.ConflictChecker,
            operationQueue: waitlist,
            capabilityService: harness.Capability,
            cacheScanGate: harness.Gate,
            cacheSizeScan: null!,
            operationStateService: null!,
            stateService: harness.StateService,
            services: new ServiceCollection().BuildServiceProvider())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
}
