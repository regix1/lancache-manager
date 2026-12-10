using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A clear or a removal only deletes in the cache folder. A delete needs no free space and is how a full disk gets
/// space back, so these routes run when the cache disk is full. A log removal writes each log anew, which a full logs
/// disk refuses, so it answers the full-disk key instead of starting. The routes are the shipped controller actions
/// over a real <see cref="DatasourceService"/>; the folders report full through the path resolver's write probe, and
/// the wait queue records what reached it.
/// </summary>
public sealed class FullDiskDeleteRoutesTests : IDisposable
{
    private const string DatasourceName = "alpha";
    private const string DiskFullKey = "errors.cache.diskFull";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-full-disk-" + Guid.NewGuid().ToString("N"));
    private readonly string _cache;
    private readonly string _logs;
    private readonly CacheFileCountRouteTests.RecordingWaitlist _queue = new();

    public FullDiskDeleteRoutesTests()
    {
        _cache = Path.Combine(_root, "cache");
        _logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(_cache);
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
    public async Task ClearAllRunsWhenTheCacheDiskIsFullAsync()
    {
        var (controller, _) = CacheRoutes(cacheFull: true, logsFull: false);

        var answer = await controller.ClearAllCacheAsync(CancellationToken.None);

        Assert.True(answer is AcceptedResult { Value: CacheOperationResponse },
            $"Clear All Cache on a full cache disk answered {Describe(answer)} instead of starting; deleting the cache "
            + "is how the disk gets space back");
        Assert.Equal([OperationType.CacheClearing], _queue.Calls.Select(call => call.Type));
    }

    [Fact]
    public async Task DatasourceClearRunsWhenTheCacheDiskIsFullAsync()
    {
        var (controller, _) = CacheRoutes(cacheFull: true, logsFull: false);

        var answer = await controller.ClearDatasourceCacheAsync(DatasourceName, CancellationToken.None);

        Assert.True(answer is AcceptedResult { Value: CacheOperationResponse },
            $"Clearing datasource {DatasourceName} on a full cache disk answered {Describe(answer)} instead of starting");
        Assert.Equal([OperationType.CacheClearing], _queue.Calls.Select(call => call.Type));
    }

    [Fact]
    public async Task ServiceRemovalRunsWhenTheCacheDiskIsFullAsync()
    {
        var (controller, _) = CacheRoutes(cacheFull: true, logsFull: false);

        var answer = await controller.ClearServiceCacheAsync(
            "wsus", CancellationToken.None, scope: CacheRemovalScope.CacheFiles);

        Assert.True(answer is AcceptedResult { Value: CacheOperationResponse },
            $"A service removal on a full cache disk answered {Describe(answer)} instead of starting; it only deletes "
            + "cache files");
        Assert.Equal([OperationType.ServiceRemoval], _queue.Calls.Select(call => call.Type));
    }

    /// <summary>A removal also rewrites the logs, so a full logs disk refuses it with the full-disk key.</summary>
    [Fact]
    public async Task ServiceRemovalIsRefusedWithTheDiskFullKeyWhenTheLogsDiskIsFullAsync()
    {
        var (controller, _) = CacheRoutes(cacheFull: false, logsFull: true);

        var answer = await controller.ClearServiceCacheAsync(
            "wsus", CancellationToken.None, scope: CacheRemovalScope.CacheFiles);

        Assert.True(answer is BadRequestObjectResult { Value: ErrorResponse { StageKey: DiskFullKey } },
            $"A service removal on a full logs disk answered {Describe(answer)} instead of the {DiskFullKey} refusal");
        Assert.Empty(_queue.Calls);
    }

    [Fact]
    public async Task LogRemovalIsRefusedWithTheDiskFullKeyWhenTheLogsDiskIsFullAsync()
    {
        var (_, datasources) = CacheRoutes(cacheFull: false, logsFull: true);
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

        Assert.True(answer is BadRequestObjectResult { Value: ErrorResponse { StageKey: DiskFullKey } },
            $"A log removal on a full logs disk answered {Describe(answer)} instead of the {DiskFullKey} refusal; "
            + "rewriting a log needs free space");
        Assert.Empty(_queue.Calls);
    }

    private (CacheController Controller, DatasourceService Datasources) CacheRoutes(bool cacheFull, bool logsFull)
    {
        var full = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (cacheFull) full.Add(Normalize(_cache));
        if (logsFull) full.Add(Normalize(_logs));
        var paths = new FullDiskPaths(_root, _cache, _logs, full);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = DatasourceName,
                ["LanCache:DataSources:0:CachePath"] = _cache,
                ["LanCache:DataSources:0:LogPath"] = _logs,
                ["LanCache:DataSources:0:Enabled"] = "true",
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
        return (controller, datasources);
    }

    internal static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    internal static string Describe(IActionResult? answer) => answer switch
    {
        ObjectResult result => $"{result.GetType().Name} {result.Value switch
        {
            ErrorResponse error => $"'{error.Error}' ({error.StageKey})",
            null => "(no body)",
            var body => body.ToString()
        }}",
        null => "nothing",
        _ => answer.GetType().Name
    };

    /// <summary>Real folders whose write probe answers "disk full" for the folders named full.</summary>
    internal class FullDiskPaths : PathResolverBase
    {
        private readonly string _root;
        private readonly string _cache;
        private readonly string _logs;
        private readonly ISet<string> _full;

        public FullDiskPaths(string root, string cache, string logs, ISet<string> full) : base(NullLogger.Instance)
        {
            _root = root;
            _cache = cache;
            _logs = logs;
            _full = full;
        }

        protected override string BasePath => _root;
        protected override string RustExecutableExtension => string.Empty;

        public override string ResolvePath(string relativePath) =>
            Path.IsPathRooted(relativePath) ? relativePath : Path.Combine(_root, relativePath);

        public override string NormalizePath(string path) => path;
        public override bool IsDockerSocketAvailable() => false;
        public override string GetCacheDirectory() => _cache;
        public override string GetLogsDirectory() => _logs;

        public override DirectoryWriteAccess GetDirectoryWriteAccess(string directoryPath) =>
            _full.Contains(Normalize(directoryPath))
                ? DirectoryWriteAccess.DiskFull
                : base.GetDirectoryWriteAccess(directoryPath);
    }
}
