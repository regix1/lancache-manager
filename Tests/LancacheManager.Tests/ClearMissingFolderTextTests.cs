using System.Reflection;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A refusal for a missing folder, or for no enabled datasource, names that cause; it never gives the read-only
/// PUID/PGID advice, which cannot fix it.
/// </summary>
public sealed class ClearMissingFolderTextTests : IDisposable
{
    private const string DatasourceName = "alpha";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-missing-folder-" + Guid.NewGuid().ToString("N"));
    private readonly string _cache;
    private readonly string _logs;
    private readonly CacheFileCountRouteTests.RecordingWaitlist _queue = new();

    public ClearMissingFolderTextTests()
    {
        _cache = Path.Combine(_root, "cache");
        _logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(_logs);
        File.WriteAllText(Path.Combine(_logs, "access.log"), "GET /alpha HTTP/1.1\n");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder that will not delete is not worth failing a test over.
        }
    }

    [Fact]
    public async Task ClearAllNamesAMissingCacheFolderAsync()
    {
        var (controller, _, _) = CacheRoutes();

        var answer = await controller.ClearAllCacheAsync(CancellationToken.None);

        Assert.True(answer is BadRequestObjectResult { Value: ErrorResponse },
            $"Clear All Cache with a missing cache folder answered {FullDiskDeleteRoutesTests.Describe(answer)} instead of a BadRequest ErrorResponse.");
        var error = (ErrorResponse)((BadRequestObjectResult)answer).Value!;
        Assert.True(error.StageKey == "signalr.cacheClear.datasourceBlocked",
            $"Clear All Cache with a missing cache folder answered stage key '{error.StageKey}' instead of 'signalr.cacheClear.datasourceBlocked'.");
        Assert.True(error.Error.Contains("does not exist", StringComparison.Ordinal),
            $"Clear All Cache with a missing cache folder answered '{error.Error}', which does not state that the folder does not exist.");
        Assert.True(!error.Error.Contains("PUID", StringComparison.Ordinal),
            $"Clear All Cache with a missing cache folder answered '{error.Error}', which should not give PUID/PGID advice.");
        Assert.True(_queue.Calls.Count == 0,
            $"Clear All Cache with a missing cache folder enqueued {_queue.Calls.Count} operation(s) instead of refusing before enqueueing.");
    }

    [Fact]
    public async Task DatasourceClearNamesAMissingCacheFolderAsync()
    {
        var (controller, _, _) = CacheRoutes();

        var answer = await controller.ClearDatasourceCacheAsync(DatasourceName, CancellationToken.None);

        Assert.True(answer is BadRequestObjectResult { Value: ErrorResponse },
            $"Clearing datasource '{DatasourceName}' with a missing cache folder answered {FullDiskDeleteRoutesTests.Describe(answer)} instead of a BadRequest ErrorResponse.");
        var error = (ErrorResponse)((BadRequestObjectResult)answer).Value!;
        Assert.True(error.StageKey == "signalr.cacheClear.datasourceBlocked",
            $"Clearing datasource '{DatasourceName}' with a missing cache folder answered stage key '{error.StageKey}' instead of 'signalr.cacheClear.datasourceBlocked'.");
        Assert.True(error.Error.Contains("does not exist", StringComparison.Ordinal),
            $"Clearing datasource '{DatasourceName}' with a missing cache folder answered '{error.Error}', which does not state that the folder does not exist.");
        Assert.True(!error.Error.Contains("PUID", StringComparison.Ordinal),
            $"Clearing datasource '{DatasourceName}' with a missing cache folder answered '{error.Error}', which should not give PUID/PGID advice.");
        Assert.True(_queue.Calls.Count == 0,
            $"Clearing datasource '{DatasourceName}' with a missing cache folder enqueued {_queue.Calls.Count} operation(s) instead of refusing before enqueueing.");
    }

    [Fact]
    public async Task ClearAllWithNoEnabledDatasourceSaysSoAsync()
    {
        Directory.CreateDirectory(_cache);
        var (controller, _, _) = CacheRoutes(enabled: false);

        var answer = await controller.ClearAllCacheAsync(CancellationToken.None);

        Assert.True(answer is BadRequestObjectResult { Value: ErrorResponse },
            $"Clear All Cache with no enabled datasource answered {FullDiskDeleteRoutesTests.Describe(answer)} instead of a BadRequest ErrorResponse.");
        var error = (ErrorResponse)((BadRequestObjectResult)answer).Value!;
        Assert.True(error.StageKey == "signalr.cacheClear.noDatasources",
            $"Clear All Cache with no enabled datasource answered stage key '{error.StageKey}' instead of 'signalr.cacheClear.noDatasources'.");
        Assert.True(!error.Error.Contains("PUID", StringComparison.Ordinal),
            $"Clear All Cache with no enabled datasource answered '{error.Error}', which should not give PUID/PGID advice.");
    }

    [Fact]
    public async Task RemovalGuardNamesAMissingCacheFolderAsync()
    {
        var (_, _, paths) = CacheRoutes();

        var result = await CacheRouteGuards.EnsureDirectoriesWritable(
            paths, NullLogger.Instance, "remove service cache", "[Test]", CancellationToken.None);

        Assert.True(result is { Value: ErrorResponse },
            $"EnsureDirectoriesWritable with a missing cache folder answered {FullDiskDeleteRoutesTests.Describe(result)} instead of a BadRequest ErrorResponse.");
        var error = (ErrorResponse)result!.Value!;
        Assert.True(error.Error.Contains("cache directory does not exist", StringComparison.Ordinal),
            $"EnsureDirectoriesWritable with a missing cache folder answered '{error.Error}', which does not state that the cache directory does not exist.");
        Assert.True(!error.Error.Contains("PUID", StringComparison.Ordinal),
            $"EnsureDirectoriesWritable with a missing cache folder answered '{error.Error}', which should not give PUID/PGID advice.");
    }

    [Fact]
    public void CorruptionCheckNamesAMissingCacheFolder()
    {
        var datasource = new ResolvedDatasource
        {
            Name = "default",
            CachePath = "/cache",
            LogPath = "/logs",
            CacheWriteAccess = DirectoryWriteAccess.DirectoryMissing,
            LogsWriteAccess = DirectoryWriteAccess.Writable
        };

        var refusal = CorruptionCheck(datasource);

        Assert.True(refusal is not null,
            "CheckDatasourcesWritable allowed a corruption removal when the cache directory did not exist.");
        Assert.True(refusal!.Message.Contains("cache directory does not exist", StringComparison.Ordinal),
            $"CheckDatasourcesWritable with a missing cache folder answered '{refusal.Message}', which does not state that the cache directory does not exist.");
        Assert.True(!refusal.Message.Contains("PUID", StringComparison.Ordinal),
            $"CheckDatasourcesWritable with a missing cache folder answered '{refusal.Message}', which should not give PUID/PGID advice.");
        Assert.True(refusal.StageKey == "errors.corruption.datasourceFolderMissing",
            $"CheckDatasourcesWritable with a missing cache folder answered stage key '{refusal.StageKey}' instead of 'errors.corruption.datasourceFolderMissing'.");
    }

    /// <summary>Runs the corruption removal's folder check for one datasource with a repeated-miss candidate.</summary>
    internal static ValidationException? CorruptionCheck(ResolvedDatasource datasource)
    {
        var check = typeof(CacheController).GetMethod("CheckDatasourcesWritable", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var selection = new CorruptionRemovalSelection
        {
            ScanStartedUtc = "2026-12-01T00:00:00Z",
            DetectionMethod = CorruptionDetectionMethod.RepeatedMiss,
            Service = "steam",
            CandidatesByDatasource = new Dictionary<string, IReadOnlyList<CorruptionCandidate>>(StringComparer.OrdinalIgnoreCase)
            {
                [datasource.Name] = new List<CorruptionCandidate>
                {
                    new() { Evidence = new RepeatedMissCorruptionEvidence() }
                }
            }
        };
        return (ValidationException?)check.Invoke(
            CacheFileRemovalScopeTests.NewCacheController(), [new List<ResolvedDatasource> { datasource }, new[] { selection }, "steam"]);
    }

    [Fact]
    public async Task LogRemovalNamesAMissingLogsFolderAsync()
    {
        Directory.CreateDirectory(_cache);
        var (_, datasources, _) = CacheRoutes();
        // The write probe's answer for a logs folder that is gone, as the datasource refresh stores it.
        datasources.GetDatasource(DatasourceName)!.LogsWriteAccess = DirectoryWriteAccess.DirectoryMissing;
        var controller = new LogsController(
            rustLogProcessorService: null!,
            rustLogRemovalService: null!,
            NullLogger<LogsController>.Instance,
            pathResolver: null!,
            rustProcessHelper: null!,
            datasources,
            stateRepository: null!,
            nginxLogRotationService: null!,
            conflictChecker: null!,
            _queue,
            operationStateService: null!,
            cacheManagementService: null!);

        var answer = await controller.RemoveServiceLogsFromDatasourceAsync(DatasourceName, "wsus", CancellationToken.None);

        Assert.True(answer is BadRequestObjectResult { Value: ErrorResponse },
            $"Removing service logs with a missing logs folder answered {FullDiskDeleteRoutesTests.Describe(answer)} instead of a BadRequest ErrorResponse.");
        var error = (ErrorResponse)((BadRequestObjectResult)answer).Value!;
        Assert.True(error.Error.Contains("does not exist", StringComparison.Ordinal),
            $"Removing service logs with a missing logs folder answered '{error.Error}', which does not state that the folder does not exist.");
        Assert.True(!error.Error.Contains("read-only", StringComparison.Ordinal),
            $"Removing service logs with a missing logs folder answered '{error.Error}', which should not call a missing folder read-only.");
        Assert.True(error.StageKey == "errors.logs.directoryMissing",
            $"Removing service logs with a missing logs folder answered stage key '{error.StageKey}' instead of 'errors.logs.directoryMissing'.");
    }

    private (CacheController Controller, DatasourceService Datasources, FullDiskDeleteRoutesTests.FullDiskPaths Paths) CacheRoutes(bool enabled = true)
    {
        var paths = new FullDiskDeleteRoutesTests.FullDiskPaths(
            _root,
            _cache,
            _logs,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = DatasourceName,
                ["LanCache:DataSources:0:CachePath"] = _cache,
                ["LanCache:DataSources:0:LogPath"] = _logs,
                ["LanCache:DataSources:0:Enabled"] = enabled ? "true" : "false",
                ["LanCache:DataSources:0:SchemeOverride"] = DatasourceSchemeOverrideValues.Monolithic
            })
            .Build();
        var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);

        var controller = new CacheController(
            cacheService: null!,
            cacheClearingService: null!,
            corruptionDetectionService: null!,
            NullLogger<CacheController>.Instance,
            paths,
            notifications: null!,
            rustProcessHelper: null!,
            nginxLogRotationService: null!,
            operationTracker: null!,
            datasources,
            dbContextFactory: null!,
            reconciliationService: null!,
            conflictChecker: null!,
            _queue,
            new DatasourceCapabilityService(datasources),
            cacheScanGate: null!,
            cacheSizeScan: null!,
            operationStateService: null!,
            stateService: null!,
            new ServiceCollection().BuildServiceProvider());
        return (controller, datasources, paths);
    }
}
