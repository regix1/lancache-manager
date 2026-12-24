using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A forced cache file scan with every datasource disabled has nothing to walk. The waiting run's start
/// must refuse at once with the reason, so the waiting card fails in the reader's language instead of
/// parking as busy and ending skipped half a minute later.
/// </summary>
[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class CacheSizeScanRefusalTests
{
    [Fact]
    public async Task AForcedScanWithNoEnabledDatasource_FailsAtOnceWithTheReasonKeyAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-scan-refusal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["LanCache:DataSources:0:Name"] = "alpha",
                    ["LanCache:DataSources:0:CachePath"] = "cache",
                    ["LanCache:DataSources:0:LogPath"] = "logs",
                    ["LanCache:DataSources:0:Enabled"] = "false"
                })
                .Build();
            var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)pathResolver).Root = root;
            var datasources = new DatasourceService(
                configuration, pathResolver, NullLogger<DatasourceService>.Instance);
            var service = CacheFileCountContractTests.NewServiceForCountState(
                pathResolver: pathResolver,
                datasourceService: datasources);

            var start = service.StartCacheSizeScanInBackgroundAsync(
                new RunNotice(NotificationMode.All, RunTrigger.Manual));

            var refusal = await Assert.ThrowsAsync<ValidationException>(
                () => start.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("management.datasources.noActiveDatasources", refusal.StageKey);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AnAutomaticSizeScanRefusedByAStalledCacheMountFailsWithTheMountKeyAndNoRetryAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "lm-scan-mount-refusal-" + Guid.NewGuid().ToString("N"));
        string cachePath = Path.Combine(root, "cache");
        Directory.CreateDirectory(cachePath);
        TaskCompletionSource<bool> stalledCache = await StalledCacheMountReasonTests.StallAsync(cachePath);
        try
        {
            Task<OperationStartResponse> RefuseAsync() => StalledCacheMountReasonTests.RefuseCacheMountAsync(cachePath, MountKind.Cache);

            ScheduledRunLoop.ScheduledRunEnd scheduled = await RunSizeScanAsync(root, RefuseAsync, RunTrigger.Scheduled);

            Assert.NotNull(scheduled.NextRunUtc);
            Assert.True(
                scheduled.NextRunUtc!.Value > scheduled.EndedAtUtc.AddHours(1),
                $"expected next run after the schedule interval, got {scheduled.NextRunUtc:O} (ended {scheduled.EndedAtUtc:O})");
            Assert.Equal("errors.cache.mountNotAnswering", scheduled.Reason?.StageKey);
            Assert.Equal(cachePath, scheduled.Reason?.Context["path"] as string);
            Assert.False(string.IsNullOrEmpty(scheduled.Error));
            Assert.NotNull(scheduled.Card);
            Assert.False(scheduled.Card!.Success);
            Assert.Equal(OperationStatus.Failed, scheduled.Card.Status);
            Assert.Equal("errors.cache.mountNotAnswering", scheduled.Card.StageKey);
            Assert.Equal(cachePath, scheduled.Card.Context?["path"] as string);

            ScheduledRunLoop.ScheduledRunEnd startup = await RunSizeScanAsync(root, RefuseAsync, RunTrigger.Startup);

            Assert.False(string.IsNullOrEmpty(startup.Error));
            Assert.Equal("errors.cache.mountNotAnswering", startup.Reason?.StageKey);
            Assert.Equal(cachePath, startup.Reason?.Context["path"] as string);
            Assert.Null(startup.LastRunUtc);
            Assert.NotNull(startup.Card);
            Assert.False(startup.Card!.Success);
            Assert.Equal(OperationStatus.Failed, startup.Card.Status);
            Assert.Equal("errors.cache.mountNotAnswering", startup.Card.StageKey);
            Assert.Equal(cachePath, startup.Card.Context?["path"] as string);
        }
        finally
        {
            stalledCache.TrySetResult(true);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task AScheduledSizeScanFailureWithoutAKeyFailsAndRetriesAfterOneMinuteAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "lm-scan-retry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            ScheduledRunLoop.ScheduledRunEnd scheduled = await RunSizeScanAsync(
                root,
                () => Task.FromException<OperationStartResponse>(new InvalidOperationException("Scan queue failed")),
                RunTrigger.Scheduled);

            Assert.Equal("Scan queue failed", scheduled.Error);
            Assert.Null(scheduled.Reason);
            Assert.NotNull(scheduled.NextRunUtc);
            TimeSpan retryDelay = scheduled.NextRunUtc!.Value - scheduled.EndedAtUtc;
            Assert.InRange(retryDelay, TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(70));
            Assert.NotNull(scheduled.Card);
            Assert.False(scheduled.Card!.Success);
            Assert.Equal(OperationStatus.Failed, scheduled.Card.Status);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static async Task<ScheduledRunLoop.ScheduledRunEnd> RunSizeScanAsync(
        string root,
        Func<Task<OperationStartResponse>> enqueue,
        RunTrigger trigger)
    {
        IPathResolver paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)paths).Root = root;
        await File.WriteAllTextAsync(paths.GetRustCacheSizePath(), string.Empty);
        UnifiedOperationTracker tracker = CacheSizeScanNotificationFlagTests.NewTracker();
        IOperationWaitlist queue = CacheScanGateHarness.CreateProxy<IOperationWaitlist>((_, _) => enqueue());
        using var schedule = new CacheSizeScanScheduledService(
            cacheService: null!,
            paths,
            queue,
            CacheScanGateHarness.VisibleClientsStateService(),
            new RustProcessHelper(
                NullLogger<RustProcessHelper>.Instance,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                paths,
                tracker),
            NullLogger<CacheSizeScanScheduledService>.Instance,
            new ConfigurationBuilder().Build());
        return await ScheduledRunLoop.RunToEndAsync(schedule, tracker, cacheScanGate: null, trigger);
    }
}
