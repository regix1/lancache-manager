using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Docker.DotNet;
using Docker.DotNet.Models;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using static LancacheManager.Infrastructure.Utilities.FormattingUtils;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;


namespace LancacheManager.Core.Services;

public partial class CacheManagementService
{
    private readonly ILogger<CacheManagementService> _logger;
    private readonly DatasourceCapabilityService _capabilityService;
    private readonly IPathResolver _pathResolver;
    private readonly RustProcessHelper _rustProcessHelper;
    private readonly NginxLogRotationService _nginxLogRotationService;
    private readonly DatasourceService _datasourceService;
    private readonly IStateService _stateService;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly GameCacheDetectionService _gameCacheDetectionService;
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly ISignalRNotificationService _notifications;
    private readonly ILancacheEnvFileReader _envFileReader;
    private readonly IOperationConflictChecker _conflictChecker;
    private readonly CacheScanGate _cacheScanGate;
    private readonly OperationStateService _operationStateService;
    private readonly RustLogProcessorService _logProcessor;
    private readonly DockerClient? _dockerClient;

    // Legacy single-path fields (for backward compatibility)

    // Lock for thread safety during Rust binary execution
    private readonly SemaphoreSlim _cacheLock = new SemaphoreSlim(1, 1);

    // Dedicated lock for service log counts so concurrent log counts do not race on
    // log_count_progress_{datasource}.json while never holding _cacheLock outside the tracker.
    private readonly SemaphoreSlim _logCountLock = new SemaphoreSlim(1, 1);
    private readonly object _activeCountGate = new();
    private CountFlight? _activeCount;

    // Dedicated lock for the cache_size Rust binary. The size scan is read-only over the
    // cache directories and never touches nginx log files, so it must NOT hold _cacheLock:
    // the scan runs for minutes (du/find + deletion-speed calibration) and holding the
    // shared lock that long silently starves every _cacheLock user (log removal via
    // ExecuteWithLockAsync, log counts, corruption details, db reset) even though the
    // conflict matrix deliberately ALLOWS log ops to run alongside the scan. Overlap with
    // cache-MUTATING ops is prevented by OperationConflictChecker for tracked scans; the
    // read-only walker tolerates concurrently-deleted files (failed-entry counters).
    private readonly SemaphoreSlim _sizeScanProcessLock = new SemaphoreSlim(1, 1);
    private DateTime? _lastLogWarningTime; // Track last time we logged a warning
    private readonly TimeSpan _logWarningThrottle = TimeSpan.FromMinutes(5); // Only log warnings every 5 minutes
    
    // Cache the configured cache size to avoid repeated Docker API calls
    private long? _cachedConfiguredCacheSize;
    private IReadOnlyList<DatasourceCacheSizeResolution>? _cachedDatasourceCacheSizes;
    private DateTime _configuredCacheSizeExpiresAtUtc = DateTime.MinValue;
    private readonly TimeSpan _configuredCacheSizeCacheTime = TimeSpan.FromMinutes(5);
    // A failed Docker read is kept for less time than an answer, so a Docker that does not answer costs one wait
    // per window instead of one per read, and a recovered Docker is read again soon.
    private static readonly TimeSpan _failedConfiguredCacheSizeCacheTime = TimeSpan.FromSeconds(30);
    private readonly object _configuredCacheSizeLock = new();
    private readonly SemaphoreSlim _configuredCacheSizeRefreshLock = new(1, 1);
    private long _configuredCacheSizeGeneration;
    private long _serviceCountsGeneration;
    private bool _hasLoggedConfiguredCacheSize = false;

    // Cache the Rust binary scan result to avoid re-scanning on every page visit
    private CachedCacheScan? _cachedCacheScan;
    private bool _cachedScanInvalidated;
    private readonly string _cachedScanFilePath;
    private readonly SemaphoreSlim _scanCacheLock = new SemaphoreSlim(1, 1);

    // Held while the cached scan's field and file are loaded, saved or cleared, so a load that
    // began before an invalidation cannot write the old scan back after it. Nothing is taken
    // while holding it. One per process, like the one scan file on disk it guards.
    private static readonly SemaphoreSlim _cachedScanLock = new(1, 1);

    // When each running count's dialog last asked for it, as a Stopwatch timestamp.
    private readonly ConcurrentDictionary<Guid, long> _countPolls = new();

    // A hidden browser tab can slow the dialog's one-second poll to about once a minute.
    private readonly TimeSpan _countPollLimit = TimeSpan.FromMinutes(3);

    // How long a finished backgrounded count answer stays joinable before reopening recounts.
    private readonly TimeSpan _backgroundAnswerLifetime = TimeSpan.FromHours(1);

    // Entities whose count was moved to the background, mapped to the operation id the browser holds.
    private readonly ConcurrentDictionary<(string Kind, string Key), Guid> _backgroundCounts = new();

    // Waiting count operation ids mapped to their route's ConflictScope until the waiting row completes.
    private readonly ConcurrentDictionary<Guid, ConflictScope> _parkedCountTargets = new();

    // Backgrounded operation ids that a reopened dialog has joined, so an in-flight poll from the
    // closing dialog does not drop an answer before the user reopens Remove.
    private readonly ConcurrentDictionary<Guid, byte> _joinedBackgroundCounts = new();

    // Synchronizes background-count registration, stop-vs-background exclusion, answer read/drop,
    // and reopen checks. Lock order: _backgroundCountSync -> lock (operation) (ShowCard) or
    // _backgroundCountSync -> lock (_unreadCounts). Never held across watchStop.Cancel, CancelOperation,
    // or CloseRun.
    private readonly object _backgroundCountSync = new();

    // Count operation ids (waiting and promoted) stopped by a dialog close, so a racing
    // KeepCacheFileCountInBackground cannot raise a card or register a background entry.
    private readonly HashSet<Guid> _stoppedCounts = new();

    // Stop handles for each running count's unpolled-cancel watch, keyed by the running count id.
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _countWatchStops = new();

    /// <summary>
    /// Context dictionary of the most recent cache-file-scan progress tick (same shape as the
    /// CacheSizeScanProgress SignalR payload's Context). The unified tracker only stores the stage
    /// key string, so the recovery endpoint (GET /api/cache/size/scan/status) reads this to
    /// interpolate placeholder-bearing keys like signalr.cacheSizeScan.scanning after a page refresh.
    /// Only one tracked full scan runs at a time (_scanCacheLock serializes them).
    /// </summary>
    // Written on the scan worker thread, read on the request thread by the status endpoint.
    // volatile publishes the write so a status read on another thread sees it.
    private volatile Dictionary<string, object?>? _currentCacheSizeScanProgressContext;
    private Guid _cacheSizeScanId;
    public Dictionary<string, object?>? CurrentCacheSizeScanProgressContext => _currentCacheSizeScanProgressContext;
    internal ServiceRemovalPathService RemovalPaths { get; }

    public CacheManagementService(
        IConfiguration configuration,
        ILogger<CacheManagementService> logger,
        IPathResolver pathResolver,
        RustProcessHelper rustProcessHelper,
        NginxLogRotationService nginxLogRotationService,
        DatasourceService datasourceService,
        IStateService stateService,
        IDbContextFactory<AppDbContext> dbContextFactory,
        GameCacheDetectionService gameCacheDetectionService,
        IUnifiedOperationTracker operationTracker,
        ISignalRNotificationService notifications,
        ILancacheEnvFileReader envFileReader,
        IOperationConflictChecker conflictChecker,
        DatasourceCapabilityService capabilityService,
        CacheScanGate cacheScanGate,
        OperationStateService operationStateService,
        RustLogProcessorService logProcessor)
    {
        _logProcessor = logProcessor;
        _capabilityService = capabilityService;
        _cacheScanGate = cacheScanGate;
        _operationStateService = operationStateService;
        _logger = logger;
        _pathResolver = pathResolver;
        _rustProcessHelper = rustProcessHelper;
        _nginxLogRotationService = nginxLogRotationService;
        _datasourceService = datasourceService;
        _stateService = stateService;
        _dbContextFactory = dbContextFactory;
        _gameCacheDetectionService = gameCacheDetectionService;
        _operationTracker = operationTracker;
        _notifications = notifications;
        _envFileReader = envFileReader;
        _conflictChecker = conflictChecker;
        RemovalPaths = new ServiceRemovalPathService(dbContextFactory, stateService);

        // Initialize Docker client for reading container configuration
        try
        {
            if (!OperatingSystemDetector.IsWindows)
            {
                var dockerUri = new Uri("unix:///var/run/docker.sock");
                if (File.Exists("/var/run/docker.sock"))
                {
                    _dockerClient = new DockerClientConfiguration(dockerUri).CreateClient();
                    _logger.LogDebug("Docker client initialized for reading lancache container configuration");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Docker client not available - will fall back to .env file for cache size configuration");
        }

        _cachedScanFilePath = Path.Combine(_pathResolver.GetStateDirectory(), "cached_cache_scan.json");

        if (operationTracker is not null)
        {
            operationTracker.OperationCompleting += ForgetFinishedBackgroundCounts;
        }

        _logger.LogInformation("CacheManagementService initialized with {Count} datasource(s)", _datasourceService.DatasourceCount);
    }

    /// <summary>
    /// Reads live cache usage from the mount plus the persisted scan stats. Deliberately
    /// non-cancelable: the work is drive metadata and small local state files, so a token
    /// would add ceremony without a query to release.
    /// </summary>
    public async Task<CacheInfo> GetCacheInfoAsync()
    {
        var info = new CacheInfo();
        List<ResolvedDatasource> cacheDatasources = _datasourceService.GetDatasources()
            .Where(datasource => datasource.Enabled && !string.IsNullOrWhiteSpace(datasource.CachePath))
            .ToList();
        List<string> cacheRoots = cacheDatasources.Select(datasource => datasource.CachePath).ToList();
        bool rootUnavailable = cacheRoots.Count == 0;

        try
        {
            // Windows development has no Linux cache mount, but persisted scan availability is
            // still applied below so zero files and no scan remain distinct.
            if (OperatingSystemDetector.IsWindows)
            {
                (bool Exists, ServiceUnavailableException? StallError)[] rootStates = await Task.WhenAll(
                    cacheRoots.Select(async (string cacheRoot) =>
                    {
                        try
                        {
                            bool exists = await LogMount.AskAsync(
                                () => Directory.Exists(cacheRoot),
                                cacheRoot,
                                MountKind.Cache,
                                CancellationToken.None);
                            return (Exists: exists, StallError: (ServiceUnavailableException?)null);
                        }
                        catch (ServiceUnavailableException ex)
                        {
                            _logger.LogWarning(ex, "Cache root did not answer within the mount limit: {CachePath}", cacheRoot);
                            return (Exists: false, StallError: (ServiceUnavailableException?)ex);
                        }
                    }));
                ServiceUnavailableException? firstStall = rootStates
                    .Select(state => state.StallError)
                    .FirstOrDefault(error => error is not null);
                int answeredCount = rootStates.Count(state => state.StallError is null);
                if (firstStall is not null && answeredCount == 0)
                {
                    throw firstStall;
                }

                info.DatasourcesNotAnswering.AddRange(cacheDatasources
                    .Zip(rootStates)
                    .Where(pair => pair.Second.StallError is not null)
                    .Select(pair => pair.First.Name));
                rootUnavailable = rootUnavailable || rootStates.Any(state => !state.Exists);
            }
            else
            {
                (string CacheRoot, bool RootExists, string MountPoint, bool MountExists, long TotalSize, long AvailableFreeSpace, ServiceUnavailableException? StallError)[] rootChecks =
                    await Task.WhenAll(cacheRoots.Select(async (string cacheRoot) =>
                    {
                        try
                        {
                            (string CacheRoot, bool RootExists, string MountPoint, bool MountExists, long TotalSize, long AvailableFreeSpace) result =
                                await LogMount.AskAsync(() =>
                                {
                                    if (!Directory.Exists(cacheRoot))
                                    {
                                        return (cacheRoot, false, string.Empty, false, 0L, 0L);
                                    }

                                    string mountPoint = GetCanonicalCachePath(GetMountPoint(cacheRoot));
                                    if (!Directory.Exists(mountPoint))
                                    {
                                        return (cacheRoot, true, mountPoint, false, 0L, 0L);
                                    }

                                    var drive = new DriveInfo(mountPoint);
                                    return (cacheRoot, true, mountPoint, true, drive.TotalSize, drive.AvailableFreeSpace);
                                }, cacheRoot, MountKind.Cache, CancellationToken.None);
                            return (result.CacheRoot, result.RootExists, result.MountPoint, result.MountExists, result.TotalSize, result.AvailableFreeSpace, (ServiceUnavailableException?)null);
                        }
                        catch (ServiceUnavailableException ex)
                        {
                            _logger.LogWarning(ex, "Cache root did not answer within the mount limit: {CachePath}", cacheRoot);
                            return (cacheRoot, false, string.Empty, false, 0L, 0L, (ServiceUnavailableException?)ex);
                        }
                    }));

                ServiceUnavailableException? firstStall = rootChecks
                    .Select(check => check.StallError)
                    .FirstOrDefault(error => error is not null);
                int answeredCount = rootChecks.Count(check => check.StallError is null);
                if (firstStall is not null && answeredCount == 0)
                {
                    throw firstStall;
                }

                info.DatasourcesNotAnswering.AddRange(cacheDatasources
                    .Zip(rootChecks)
                    .Where(pair => pair.Second.StallError is not null)
                    .Select(pair => pair.First.Name));
                var filesystems = new List<(string Filesystem, long Capacity, long Free)>();
                foreach ((string cacheRoot, bool rootExists, string mountPoint, bool mountExists, long totalSize, long availableFreeSpace, ServiceUnavailableException? stallError) in rootChecks)
                {
                    if (stallError is not null)
                    {
                        rootUnavailable = true;
                        continue;
                    }

                    if (!rootExists)
                    {
                        rootUnavailable = true;
                        _logger.LogWarning("Cache root does not exist: {CachePath}", cacheRoot);
                        continue;
                    }

                    if (!mountExists)
                    {
                        rootUnavailable = true;
                        _logger.LogWarning("Mount point does not exist: {MountPoint}", mountPoint);
                        continue;
                    }

                    filesystems.Add((mountPoint, totalSize, availableFreeSpace));
                }

                (info.DriveCapacity, info.FreeCacheSize, info.UsedCacheSize) =
                    SumFilesystemUsage(filesystems);

                info.ConfiguredCacheSize = await GetConfiguredCacheSizeAsync(info.DatasourcesNotAnswering);
                info.TotalCacheSize = info.ConfiguredCacheSize > 0
                    ? info.ConfiguredCacheSize
                    : info.DriveCapacity;
            }

            await ApplyCachedScanStatsAsync(info);
            if (rootUnavailable)
            {
                info.ScanStale = true;
            }
        }
        catch (Exception ex)
        {
            // Half of `info` is still at its zero default here, and zero is a value the cache can
            // legitimately hold, so a caller reading the object back cannot tell a drive that
            // could not be read from one that is genuinely empty. Named here because the message
            // the funnel logs cannot say which read failed.
            _logger.LogError(ex, "Error getting cache info");
            throw;
        }

        return info;
    }

    internal static (long Capacity, long Free, long Used) SumFilesystemUsage(
        IEnumerable<(string Filesystem, long Capacity, long Free)> filesystems)
    {
        var counted = new HashSet<string>(CachePathComparer);
        var capacity = 0L;
        var free = 0L;
        foreach (var filesystem in filesystems)
        {
            if (!counted.Add(filesystem.Filesystem))
            {
                continue;
            }

            capacity += filesystem.Capacity;
            free += filesystem.Free;
        }

        return (capacity, free, capacity - free);
    }

    private async Task ApplyCachedScanStatsAsync(CacheInfo info)
    {
        await LoadCachedScanAsync();

        // Read once: an invalidation can clear the field between two reads.
        var cached = _cachedCacheScan;
        if (cached == null)
        {
            return;
        }

        var cachedScan = cached.ScanResult;
        info.TotalFiles = cachedScan.TotalFiles;
        info.CacheScanTotalBytes = cachedScan.TotalBytes;
        info.CacheScanTimestampUtc = cached.ScannedAtUtc;
        info.HasCacheScan = true;
        await ApplyScanStaleAsync(info);
    }

    /// <summary>
    /// Sets <see cref="CacheInfo.ScanStale"/> when a removal deleted cache files since the scan, or
    /// from live usage against the cached file-scan baseline.
    /// </summary>
    public async Task ApplyScanStaleAsync(CacheInfo info)
    {
        await LoadCachedScanAsync();

        var cached = _cachedCacheScan;
        if (cached is { FilesRemovedSinceScan: true })
        {
            info.ScanStale = true;
            return;
        }

        var usedBytesByMountAtScan = cached?.UsedCacheSizeByMountAtScan;
        if (usedBytesByMountAtScan is { Count: > 0 })
        {
            var currentUsedBytesByMount = ReadCacheMountUsage(usedBytesByMountAtScan.Keys);
            info.ScanStale = IsAnyMountUsageStale(
                usedBytesByMountAtScan,
                currentUsedBytesByMount);
            return;
        }

        info.ScanStale = CacheScanStaleCalculator.IsAnyScanStale(
            info.UsedCacheSize,
            cached?.UsedCacheSizeAtScan);
    }
    
    /// <summary>
    /// Gets the sum of known configured limits across enabled datasources.
    /// Manual values take precedence over Docker and .env detection.
    /// </summary>
    private async Task<long> GetConfiguredCacheSizeAsync(List<string> datasourcesNotAnswering)
    {
        var resolutions = await GetDatasourceCacheSizeResolutionsAsync();
        var configuredSize = SumKnownConfiguredSizes(resolutions);
        if (configuredSize == 0)
        {
            return 0;
        }

        return AddFullDiskCapacities(resolutions, configuredSize, datasourcesNotAnswering);
    }

    /// <summary>
    /// Returns each enabled datasource's effective configured limit and its origin.
    /// </summary>
    public async Task<IReadOnlyList<DatasourceCacheSizeResolution>> GetDatasourceCacheSizeResolutionsAsync(CancellationToken cancellationToken = default)
    {
        lock (_configuredCacheSizeLock)
        {
            if (_cachedConfiguredCacheSize.HasValue
                && _cachedDatasourceCacheSizes != null
                && DateTime.UtcNow < _configuredCacheSizeExpiresAtUtc)
            {
                return _cachedDatasourceCacheSizes;
            }
        }

        await _configuredCacheSizeRefreshLock.WaitAsync(cancellationToken);
        try
        {
            lock (_configuredCacheSizeLock)
            {
                if (_cachedConfiguredCacheSize.HasValue
                    && _cachedDatasourceCacheSizes != null
                    && DateTime.UtcNow < _configuredCacheSizeExpiresAtUtc)
                {
                    return _cachedDatasourceCacheSizes;
                }
            }

            var generation = Volatile.Read(ref _configuredCacheSizeGeneration);
            (long dockerBytes, bool readFailed) = await ReadCacheSizeFromDockerAsync(cancellationToken);
            long detectedBytes = dockerBytes;
            var detectedSource = CacheSizeSource.Docker;
            if (detectedBytes == 0)
            {
                detectedBytes = ReadCacheSizeFromEnvFile();
                detectedSource = detectedBytes > 0 ? CacheSizeSource.Env : CacheSizeSource.FullDisk;
            }

            var resolutions = ResolveDatasourceCacheSizes(
                _datasourceService.GetDatasources(),
                _stateService.GetDatasourceCacheSizeOverrides(),
                detectedBytes,
                detectedSource);
            var configuredSize = SumKnownConfiguredSizes(resolutions);

            lock (_configuredCacheSizeLock)
            {
                // A Docker read that failed is not the configured size: its fallback is kept only for the short
                // failure window, then Docker is asked again.
                if (generation == Volatile.Read(ref _configuredCacheSizeGeneration))
                {
                    _cachedDatasourceCacheSizes = resolutions;
                    _cachedConfiguredCacheSize = configuredSize;
                    _configuredCacheSizeExpiresAtUtc = DateTime.UtcNow
                        + (readFailed ? _failedConfiguredCacheSizeCacheTime : _configuredCacheSizeCacheTime);
                }
            }

            return resolutions;
        }
        finally
        {
            _configuredCacheSizeRefreshLock.Release();
        }
    }

    /// <summary>
    /// Expires configured-size state after a datasource override changes.
    /// </summary>
    public void InvalidateConfiguredCacheSize()
    {
        lock (_configuredCacheSizeLock)
        {
            Interlocked.Increment(ref _configuredCacheSizeGeneration);
            _cachedConfiguredCacheSize = null;
            _cachedDatasourceCacheSizes = null;
            _configuredCacheSizeExpiresAtUtc = DateTime.MinValue;
        }
    }

    internal static IReadOnlyList<DatasourceCacheSizeResolution> ResolveDatasourceCacheSizes(
        IEnumerable<ResolvedDatasource> datasources,
        IReadOnlyDictionary<string, long> overrides,
        long detectedBytes,
        CacheSizeSource detectedSource)
    {
        var normalizedOverrides = new Dictionary<string, long>(overrides, StringComparer.OrdinalIgnoreCase);
        var resolutions = new List<DatasourceCacheSizeResolution>();

        foreach (var datasource in datasources.Where(datasource => datasource.Enabled))
        {
            if (normalizedOverrides.TryGetValue(datasource.Name, out var overrideBytes) && overrideBytes > 0)
            {
                resolutions.Add(new DatasourceCacheSizeResolution(
                    datasource.Name,
                    overrideBytes,
                    overrideBytes,
                    CacheSizeSource.Manual));
                continue;
            }

            if (detectedBytes > 0 && detectedSource is CacheSizeSource.Docker or CacheSizeSource.Env)
            {
                resolutions.Add(new DatasourceCacheSizeResolution(
                    datasource.Name,
                    null,
                    detectedBytes,
                    detectedSource));
                continue;
            }

            resolutions.Add(new DatasourceCacheSizeResolution(
                datasource.Name,
                null,
                0,
                CacheSizeSource.FullDisk));
        }

        return resolutions.AsReadOnly();
    }

    internal static long SumKnownConfiguredSizes(IEnumerable<DatasourceCacheSizeResolution> resolutions)
    {
        var manualTotal = 0L;
        // Docker/.env CACHE_DISK_SIZE is one global cache limit shared by every auto-detected
        // datasource, so it is counted ONCE. Summing it per datasource would report N x the limit.
        var autoDetected = 0L;
        foreach (var resolution in resolutions)
        {
            if (resolution.ResolvedBytes <= 0)
            {
                continue;
            }

            if (resolution.Source == CacheSizeSource.Manual)
            {
                if (resolution.ResolvedBytes > long.MaxValue - manualTotal)
                {
                    return long.MaxValue;
                }

                manualTotal += resolution.ResolvedBytes;
            }
            else if (resolution.Source is CacheSizeSource.Docker or CacheSizeSource.Env
                && resolution.ResolvedBytes > autoDetected)
            {
                autoDetected = resolution.ResolvedBytes;
            }
        }

        if (autoDetected > long.MaxValue - manualTotal)
        {
            return long.MaxValue;
        }

        return manualTotal + autoDetected;
    }

    private long AddFullDiskCapacities(
        IEnumerable<DatasourceCacheSizeResolution> resolutions,
        long configuredSize,
        List<string> datasourcesNotAnswering)
    {
        var fullDiskDatasources = resolutions
            .Where(resolution => resolution.Source == CacheSizeSource.FullDisk)
            .Select(resolution => resolution.DatasourceName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var countedMounts = new HashSet<string>(CachePathComparer);

        foreach (var datasource in _datasourceService.GetDatasources()
                     .Where(datasource => datasource.Enabled
                         && fullDiskDatasources.Contains(datasource.Name)
                         && !string.IsNullOrWhiteSpace(datasource.CachePath)))
        {
            try
            {
                var cachePath = GetCanonicalCachePath(datasource.CachePath);
                var mountPoint = GetCanonicalCachePath(GetMountPoint(cachePath));
                if (!countedMounts.Add(mountPoint))
                {
                    continue;
                }

                (bool mountExists, long capacity) = LogMount.Ask(() =>
                {
                    if (!Directory.Exists(mountPoint))
                    {
                        return (false, 0L);
                    }

                    return (true, new DriveInfo(mountPoint).TotalSize);
                }, mountPoint, MountKind.Cache);
                if (!mountExists)
                {
                    continue;
                }
                if (capacity > long.MaxValue - configuredSize)
                {
                    return long.MaxValue;
                }

                configuredSize += capacity;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to read full-disk capacity for datasource '{Name}'",
                    datasource.Name);
                // This read can fail after the first one answered; the total then leaves the disk out.
                if (!datasourcesNotAnswering.Contains(datasource.Name))
                {
                    datasourcesNotAnswering.Add(datasource.Name);
                }
            }
        }

        return configuredSize;
    }
    
    /// <summary>
    /// Reads CACHE_DISK_SIZE from the lancache-monolithic container environment variables. Returns
    /// ReadFailed = true when Docker failed to answer or inspecting any candidate container failed;
    /// returns (0, false) when no Docker client is configured or every candidate answered without a usable size.
    /// </summary>
    private async Task<(long Bytes, bool ReadFailed)> ReadCacheSizeFromDockerAsync(CancellationToken cancellationToken)
    {
        if (_dockerClient == null)
            return (0, false);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(DockerContainerMatching.DockerReadLimit);
        bool readFailed = false;
        try
        {
            // Get running containers. ListContainersAsync opens the Docker socket with a connect that takes no token,
            // so it may ignore its token when the daemon hangs.
            IList<ContainerListResponse> containers = await _dockerClient.Containers.ListContainersAsync(new ContainersListParameters { All = false }, limit.Token).WaitAsync(limit.Token);

            // Priority 1: Find by cache image (most reliable). Shares the image rules with the
            // Docker-scanning services so a fork image without the "lancachenet/" owner prefix
            // classifies the same way here as it does there.
            var lancacheContainer = containers.FirstOrDefault(c =>
                DockerContainerMatching.IsLancacheCacheImage(c.Image ?? string.Empty));

            // Priority 2: Find by "monolithic" in container name
            lancacheContainer ??= containers.FirstOrDefault(c =>
                c.Names.Any(n => n.Contains("monolithic", StringComparison.OrdinalIgnoreCase)));

            // Priority 3: Scan all containers with "lancache" in name (but not dns/sniproxy)
            // and find one that has CACHE_DISK_SIZE set
            if (lancacheContainer == null)
            {
                var lancacheContainers = containers.Where(c =>
                    c.Names.Any(n =>
                        n.Contains("lancache", StringComparison.OrdinalIgnoreCase) &&
                        !n.Contains("dns", StringComparison.OrdinalIgnoreCase) &&
                        !n.Contains("sniproxy", StringComparison.OrdinalIgnoreCase)));

                foreach (var container in lancacheContainers)
                {
                    try
                    {
                        // InspectContainerAsync opens the Docker socket with a connect that takes no token, so it may ignore its token when the daemon hangs.
                        ContainerInspectResponse inspect = await _dockerClient.Containers.InspectContainerAsync(container.ID, limit.Token).WaitAsync(limit.Token);
                        string? envVar = inspect.Config.Env?
                            .FirstOrDefault(e => e.StartsWith("CACHE_DISK_SIZE=", StringComparison.OrdinalIgnoreCase));

                        if (!string.IsNullOrEmpty(envVar))
                        {
                            lancacheContainer = container;
                            break;
                        }
                    }
                    catch (Exception ex) when (!limit.IsCancellationRequested)
                    {
                        readFailed = true;
                        _logger.LogDebug(ex, "Error inspecting Docker container {ContainerId} for CACHE_DISK_SIZE", container.ID);
                    }
                }
            }

            if (lancacheContainer != null)
            {
                // Inspect the container to get environment variables. InspectContainerAsync opens the Docker socket
                // with a connect that takes no token, so it may ignore its token when the daemon hangs.
                ContainerInspectResponse inspect = await _dockerClient.Containers.InspectContainerAsync(lancacheContainer.ID, limit.Token).WaitAsync(limit.Token);

                var cacheDiskSizeEnv = inspect.Config.Env?
                    .FirstOrDefault(e => e.StartsWith("CACHE_DISK_SIZE=", StringComparison.OrdinalIgnoreCase));

                if (!string.IsNullOrEmpty(cacheDiskSizeEnv))
                {
                    var value = cacheDiskSizeEnv.Substring("CACHE_DISK_SIZE=".Length);
                    var parsed = CacheSizeParser.TryParse(value, out var parsedSize);
                    if (parsed && parsedSize > 0)
                    {
                        if (!_hasLoggedConfiguredCacheSize)
                        {
                            _logger.LogInformation("Configured cache size: {Value} ({FormattedSize}) from container {ContainerName}",
                                value, FormatBytes(parsedSize), lancacheContainer.Names.FirstOrDefault()?.TrimStart('/'));
                            _hasLoggedConfiguredCacheSize = true;
                        }
                        return (parsedSize, readFailed);
                    }

                    if (!parsed)
                    {
                        _logger.LogWarning("Could not parse cache size value: {Value}", value);
                    }
                }
                else
                {
                    _logger.LogDebug("CACHE_DISK_SIZE not set in lancache container environment");
                }
            }
            else
            {
                _logger.LogDebug("No lancache-monolithic container found");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A canceled read is not a failed one: nothing is kept for it.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error reading CACHE_DISK_SIZE from Docker container");
            return (0, true);
        }

        return (0, readFailed);
    }
    
    /// <summary>
    /// Reads the CACHE_DISK_SIZE setting from the lancache .env file.
    /// </summary>
    private long ReadCacheSizeFromEnvFile()
    {
        try
        {
            // Discovery + parse now live in the shared reader (also used by the Status Check
            // feature for CACHE_DOMAINS_REPO/BRANCH/NOFETCH) so there is one copy of the path list.
            var value = _envFileReader.TryGetValue("CACHE_DISK_SIZE");
            if (string.IsNullOrEmpty(value))
            {
                _logger.LogDebug("No lancache .env file found, or it has no CACHE_DISK_SIZE entry");
                return 0;
            }

            var parsed = CacheSizeParser.TryParse(value, out var parsedSize);
            if (parsed && parsedSize > 0)
            {
                if (!_hasLoggedConfiguredCacheSize)
                {
                    _logger.LogInformation("Configured cache size: {Value} ({FormattedSize}) from .env file: {Path}",
                        value, FormatBytes(parsedSize), _envFileReader.ResolvedPath);
                    _hasLoggedConfiguredCacheSize = true;
                }
                return parsedSize;
            }

            if (!parsed)
            {
                _logger.LogWarning("Could not parse cache size value: {Value}", value);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error reading configured cache size from .env file");
        }

        return 0;
    }
    
    private string GetMountPoint(string path)
    {
        try
        {
            // Read /proc/mounts to find the correct mount point
            if (File.Exists("/proc/mounts"))
            {
                var mounts = File.ReadAllLines("/proc/mounts");
                var bestMatch = "/";
                var bestMatchLength = 0;

                foreach (var mount in mounts)
                {
                    var parts = mount.Split(' ');
                    if (parts.Length >= 2)
                    {
                        var mountPoint = parts[1];
                        // Check if this mount point is a parent of our path
                        if (IsSameOrNestedCachePath(path, mountPoint) && mountPoint.Length > bestMatchLength)
                        {
                            bestMatch = mountPoint;
                            bestMatchLength = mountPoint.Length;
                        }
                    }
                }

                return bestMatch;
            }

            // Fallback: check if the cache path is a mount point
            var cachePath = _pathResolver.GetCacheDirectory();
            if (IsSameOrNestedCachePath(path, cachePath))
            {
                if (Directory.Exists(cachePath) && new DriveInfo(cachePath).TotalSize > 0)
                    return cachePath;
            }

            // Last resort: use root
            return "/";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, $"Error detecting mount point for {path}, using root");
        }

        return "/";
    }

    private Dictionary<string, long>? GetCacheMountUsage(IEnumerable<string> cachePaths)
    {
        return ReadCacheMountUsage(cachePaths.Select(GetMountPoint));
    }

    private Dictionary<string, long>? ReadCacheMountUsage(IEnumerable<string> mountPaths)
    {
        var usageByMount = new Dictionary<string, long>(CachePathComparer);
        foreach (string mountPath in mountPaths)
        {
            string canonicalMountPath = mountPath;
            try
            {
                canonicalMountPath = GetCanonicalCachePath(mountPath);
                if (usageByMount.ContainsKey(canonicalMountPath))
                {
                    continue;
                }

                (bool mountExists, long usedBytes) = LogMount.Ask(() =>
                {
                    if (!Directory.Exists(canonicalMountPath))
                    {
                        return (false, 0L);
                    }

                    var drive = new DriveInfo(canonicalMountPath);
                    return (true, drive.TotalSize - drive.AvailableFreeSpace);
                }, canonicalMountPath, MountKind.Cache);
                if (!mountExists)
                {
                    _logger.LogWarning(
                        "Cache mount does not exist while reading scan baseline: {MountPoint}",
                        canonicalMountPath);
                    return null;
                }

                usageByMount[canonicalMountPath] = usedBytes;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to read cache mount usage for scan baseline: {MountPoint}",
                    canonicalMountPath);
                return null;
            }
        }

        return usageByMount;
    }

    internal static bool IsAnyMountUsageStale(
        IReadOnlyDictionary<string, long> usedBytesByMountAtScan,
        IReadOnlyDictionary<string, long>? currentUsedBytesByMount)
    {
        if (currentUsedBytesByMount == null)
        {
            return true;
        }

        foreach (var baseline in usedBytesByMountAtScan)
        {
            var found = false;
            var currentUsedBytes = 0L;
            foreach (var current in currentUsedBytesByMount)
            {
                if (CachePathComparer.Equals(baseline.Key, current.Key))
                {
                    found = true;
                    currentUsedBytes = current.Value;
                    break;
                }
            }

            if (!found || CacheScanStaleCalculator.IsAnyScanStale(currentUsedBytes, baseline.Value))
            {
                return true;
            }
        }

        return false;
    }


    /// <summary>
    /// Invalidate the service counts cache - call this after modifying logs
    /// </summary>
    public async Task InvalidateServiceCountsAsync()
    {
        Interlocked.Increment(ref _serviceCountsGeneration);
        // Delete the Rust cache files (global + per-datasource) to force rescan
        var operationsDir = _pathResolver.GetOperationsDirectory();
        var progressFile = Path.Combine(operationsDir, "log_count_progress.json");

        try
        {
            await Task.Run(() =>
            {
                if (File.Exists(progressFile))
                {
                    File.Delete(progressFile);
                }

                if (Directory.Exists(operationsDir))
                {
                    foreach (var datasourceProgressFile in Directory.GetFiles(operationsDir, "log_count_progress_*.json"))
                    {
                        File.Delete(datasourceProgressFile);
                    }
                }
            });
        }
        finally
        {
            // Single choke point: every writer that changes log contents lands here, so this one
            // broadcast keeps the Log Removal panel counts live for all of them.
            // Sent even when a counts file could not be deleted: the count program recounts a log
            // newer than its saved counts.
            await _notifications.NotifyAllAsync(SignalREvents.ServiceCountsChanged);
        }
    }

    /// <summary>
    /// Execute an operation while holding the shared lock to prevent concurrent Rust processes.
    /// This ensures only one Rust process accesses the logs/cache at a time, preventing file locking issues.
    /// </summary>
    public async Task<T> ExecuteWithLockAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
    {
        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            return await operation();
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task<Dictionary<string, long>> GetServiceLogCountsAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        // Serialize log counts against each other on _logCountLock and coordinate with log rewrites
        // via LogFileLockKind.Read, without holding _cacheLock outside the operation tracker.
        await _logCountLock.WaitAsync(cancellationToken);
        try
        {
            await using var logReadLock = await _operationStateService.LockLogFilesAsync(
                operationId: null,
                OperationType.LogProcessing,
                LogFileLockKind.Read,
                cancellationToken);
            var aggregatedCounts = new Dictionary<string, long>();
            var datasources = _datasourceService.GetDatasources();

            // Process each datasource and aggregate counts
            foreach (ResolvedDatasource datasource in datasources)
            {
                Dictionary<string, long>? dsCounts = await GetLogCountsForDatasourceAsync(
                    datasource.Name,
                    datasource.LogPath,
                    forceRefresh,
                    returnNullWhenMissing: false,
                    cancellationToken);
                if (dsCounts == null)
                {
                    throw LogCountFailed(datasource.Name);
                }

                // Aggregate counts
                foreach (KeyValuePair<string, long> kvp in dsCounts)
                {
                    if (aggregatedCounts.ContainsKey(kvp.Key))
                    {
                        aggregatedCounts[kvp.Key] += kvp.Value;
                    }
                    else
                    {
                        aggregatedCounts[kvp.Key] = kvp.Value;
                    }
                }
            }

            return aggregatedCounts;
        }
        finally
        {
            _logCountLock.Release();
        }
    }

    private sealed class CountFlight : IDisposable
    {
        private readonly CancellationTokenSource _cancellation;
        public CancellationTokenSource Cancellation => _cancellation;
        public TaskCompletionSource LocksAcquired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Lazy<Task<Dictionary<string, Dictionary<string, long>?>>> Result { get; }
        public int Readers;
        public int ActiveUsers;
        public bool HasLocks;
        public bool ReaderQueued;
        public bool Ended;

        public CountFlight(
            Func<CountFlight, Task<Dictionary<string, Dictionary<string, long>?>>> run,
            CancellationToken cancellationToken)
        {
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Result = new Lazy<Task<Dictionary<string, Dictionary<string, long>?>>>(
                () => run(this),
                LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public void Dispose()
        {
            _cancellation.Dispose();
        }
    }

    /// <summary>
    /// Gets service log counts for all requested datasources, sharing one running count across
    /// concurrent readers. Each reader waits at most <see cref="LogMount.AnswerLimit"/> for the
    /// shared count to hold both locks; once it gives up, it returns null and marks the count so
    /// <see cref="SignalREvents.ServiceCountsChanged"/> is sent once when the locks are acquired.
    /// An individual datasource entry is null when its directory is missing, stalled, or failed to
    /// count.
    /// </summary>
    public async Task<Dictionary<string, Dictionary<string, long>?>?> TryGetServiceLogCountsByDatasourceAsync(
        IReadOnlyList<ResolvedDatasource> datasources,
        CancellationToken cancellationToken = default)
    {
        if (datasources.Count == 0)
        {
            return new Dictionary<string, Dictionary<string, long>?>(StringComparer.Ordinal);
        }

        cancellationToken.ThrowIfCancellationRequested();

        CountFlight flight;
        lock (_activeCountGate)
        {
            if (_activeCount is { Ended: false } active)
            {
                active.Readers++;
                active.ActiveUsers++;
                flight = active;
            }
            else
            {
                flight = new CountFlight(
                    current => RunCountFlightAsync(current, datasources),
                    _operationStateService.ApplicationStopping);
                flight.Readers = 1;
                flight.ActiveUsers = 2;
                _activeCount = flight;
            }
        }

        bool queued = false;
        try
        {
            Task<Dictionary<string, Dictionary<string, long>?>> flightTask = flight.Result.Value;
            using (CancellationTokenSource lockWaitBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                lockWaitBudget.CancelAfter(LogMount.AnswerLimit);
                try
                {
                    // TaskCompletionSource.Task takes no token
                    await flight.LocksAcquired.Task.WaitAsync(lockWaitBudget.Token);
                }
                catch (OperationCanceledException) when (lockWaitBudget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    lock (_activeCountGate)
                    {
                        if (!flight.HasLocks && !flight.Ended)
                        {
                            flight.ReaderQueued = true;
                            queued = true;
                        }
                    }

                    if (queued)
                    {
                        return null;
                    }
                }
            }

            // flightTask runs on the shared count's own token, so WaitAsync cancels only this reader's wait.
            return await flightTask.WaitAsync(cancellationToken);
        }
        finally
        {
            bool cancel = false;
            bool dispose = false;
            lock (_activeCountGate)
            {
                flight.Readers--;
                if (flight.Readers == 0 && !flight.ReaderQueued && !flight.Ended)
                {
                    flight.Ended = true;
                    if (ReferenceEquals(_activeCount, flight))
                    {
                        _activeCount = null;
                    }

                    cancel = true;
                }

                if (!cancel)
                {
                    flight.ActiveUsers--;
                    dispose = flight.ActiveUsers == 0;
                }
            }

            if (cancel)
            {
                try
                {
                    flight.Cancellation.Cancel();
                }
                finally
                {
                    lock (_activeCountGate)
                    {
                        flight.ActiveUsers--;
                        dispose = flight.ActiveUsers == 0;
                    }
                }
            }

            if (dispose)
            {
                flight.Dispose();
            }
        }
    }

    private async Task<Dictionary<string, Dictionary<string, long>?>> RunCountFlightAsync(
        CountFlight flight,
        IReadOnlyList<ResolvedDatasource> datasources)
    {
        bool countLockTaken = false;
        LogFileLock? logReadLock = null;
        try
        {
            await _logCountLock.WaitAsync(flight.Cancellation.Token);
            countLockTaken = true;
            logReadLock = await _operationStateService.LockLogFilesAsync(
                operationId: null,
                OperationType.LogProcessing,
                LogFileLockKind.Read,
                flight.Cancellation.Token);

            bool notifyQueued;
            lock (_activeCountGate)
            {
                flight.HasLocks = true;
                notifyQueued = flight.ReaderQueued;
                flight.LocksAcquired.TrySetResult();
            }

            if (notifyQueued)
            {
                await _notifications.NotifyAllAsync(SignalREvents.ServiceCountsChanged);
            }

            (string DatasourceKey, Dictionary<string, long>? Counts)[] entries = await Task.WhenAll(
                datasources.Select(async (ResolvedDatasource ds) =>
                {
                    try
                    {
                        Dictionary<string, long>? counts = await GetLogCountsForDatasourceAsync(
                            ds.Name,
                            ds.LogPath,
                            forceRefresh: false,
                            returnNullWhenMissing: true,
                            flight.Cancellation.Token);
                        return (ds.Name, counts);
                    }
                    catch (OperationCanceledException) when (flight.Cancellation.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to count logs for datasource '{Name}'", ds.Name);
                        return (ds.Name, (Dictionary<string, long>?)null);
                    }
                }));
            var countsByDatasource = new Dictionary<string, Dictionary<string, long>?>(StringComparer.Ordinal);
            foreach ((string datasourceKey, Dictionary<string, long>? counts) in entries)
            {
                countsByDatasource[datasourceKey] = counts;
            }

            return countsByDatasource;
        }
        finally
        {
            // Clear the active slot before releasing Read so a read after a waiting rewrite starts a new count.
            lock (_activeCountGate)
            {
                flight.Ended = true;
                if (ReferenceEquals(_activeCount, flight))
                {
                    _activeCount = null;
                }

                flight.LocksAcquired.TrySetResult();
            }

            if (logReadLock is not null)
            {
                await logReadLock.DisposeAsync();
            }

            if (countLockTaken)
            {
                _logCountLock.Release();
            }

            bool dispose;
            lock (_activeCountGate)
            {
                flight.ActiveUsers--;
                dispose = flight.ActiveUsers == 0;
            }

            if (dispose)
            {
                flight.Dispose();
            }
        }
    }

    /// <summary>
    /// Get service log counts for a specific datasource, or null if the count could not be read.
    /// </summary>
    private async Task<Dictionary<string, long>?> GetLogCountsForDatasourceAsync(
        string datasourceName,
        string logDir,
        bool forceRefresh,
        bool returnNullWhenMissing,
        CancellationToken cancellationToken)
    {
        bool directoryExists = await LogMount.AskAsync(() => Directory.Exists(logDir), logDir, cancellationToken);
        if (!directoryExists)
        {
            if (returnNullWhenMissing)
            {
                _logger.LogWarning("Log directory not found for datasource '{Name}': {Path}", datasourceName, logDir);
                return null;
            }

            LogThrottledWarning($"Log directory not found for datasource '{datasourceName}': {logDir}");
            return new Dictionary<string, long>();
        }

        string operationsDir = _pathResolver.GetOperationsDirectory();
        string progressFile = Path.Combine(operationsDir, $"log_count_progress_{datasourceName}.json");

        // If forceRefresh is true, delete the cache file to force Rust to rescan
        if (forceRefresh && File.Exists(progressFile))
        {
            _logger.LogDebug(
                "Force refresh - deleting cached progress file for datasource '{DatasourceName}': {ProgressFile}",
                datasourceName,
                progressFile);
            File.Delete(progressFile);
        }

        // Set inside this async method so every count child (route or background) sees the silence limit
        // unless the caller already bound one.
        RustProcessHelper.ChildSilenceLimit.Value ??= RustProcessHelper.LogCountSilenceLimit;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            long generation = Interlocked.Read(ref _serviceCountsGeneration);
            RustExecutionResult result = await _rustProcessHelper.RunLogManagerAsync(
                "count",
                logDir,
                progressFile: progressFile,
                cancellationToken: cancellationToken);

            if (!result.Success)
            {
                _logger.LogWarning("Failed to count logs for datasource '{DatasourceName}': {Error}", datasourceName, result.Error);
                return null;
            }

            bool invalidated = generation != Interlocked.Read(ref _serviceCountsGeneration);
            if (result.Data is JsonElement jsonElement &&
                jsonElement.TryGetProperty("service_counts", out JsonElement serviceCountsElement))
            {
                Dictionary<string, ulong>? parsed = JsonSerializer.Deserialize<Dictionary<string, ulong>>(
                    serviceCountsElement.GetRawText());
                if (invalidated && File.Exists(progressFile))
                {
                    // A log change during this count makes these counts old; dropping the file makes the next call count again.
                    File.Delete(progressFile);
                }

                if (parsed != null)
                {
                    return parsed.ToDictionary(kvp => kvp.Key, kvp => (long)kvp.Value);
                }

                return null;
            }

            // If counts were invalidated while the child ran (e.g. a removal deleted the progress file
            // before this read), recount once instead of reporting a failed count.
            if (invalidated && attempt == 0)
            {
                continue;
            }

            _logger.LogWarning(
                "Log count for datasource '{DatasourceName}' exited without a readable result file: {ProgressFile}",
                datasourceName,
                progressFile);
            return null;
        }

        return null;
    }

    /// <summary>
    /// Logs a warning message, but throttles to only log once every 5 minutes
    /// to prevent log spam when repeatedly called
    /// </summary>
    private void LogThrottledWarning(string message)
    {
        var now = DateTime.UtcNow;
        if (!_lastLogWarningTime.HasValue || (now - _lastLogWarningTime.Value) > _logWarningThrottle)
        {
            _logger.LogWarning(message);
            _lastLogWarningTime = now;
        }
        else
        {
            // Log at debug level so we can still track calls, but don't spam warnings
        }
    }

    /// <summary>
    /// Maps one datasource's local 0-100 progress into the full multi-datasource operation.
    /// Steam, Epic, and named-game removal all use the same execution-plan indexing, so keeping the
    /// scaling here prevents the three removal paths from drifting apart.
    /// </summary>
    private static double ScaleRemovalProgress(
        int completedDatasources,
        int totalConfiguredDatasources,
        double datasourcePercent = 0d,
        double rangeStart = 0d,
        double rangeEnd = 100d)
    {
        var totalDatasources = Math.Max(1, totalConfiguredDatasources);
        var localPercent = double.IsFinite(datasourcePercent)
            ? Math.Clamp(datasourcePercent, 0d, 100d)
            : 0d;
        var fraction = Math.Clamp(
            (completedDatasources + (localPercent / 100.0)) / totalDatasources,
            0d,
            1d);
        var start = double.IsFinite(rangeStart) ? Math.Clamp(rangeStart, 0d, 100d) : 0d;
        var end = double.IsFinite(rangeEnd) ? Math.Clamp(rangeEnd, start, 100d) : 100d;
        return Math.Clamp(start + (fraction * (end - start)), 0d, 100d);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing helper name is retained while checking the log mount asynchronously.")]
    private async Task<RemovalExecutionPlan> PrepareRemovalExecutionPlan(
        string logPrefix,
        string rustBinaryPath,
        string binaryDescription,
        string outputPrefix,
        string progressPrefix,
        string entityToken,
        bool requireWritableLogs,
        CancellationToken cancellationToken)
    {
        _rustProcessHelper.EnsureBinaryExists(rustBinaryPath, binaryDescription);

        var operationsDir = _pathResolver.GetOperationsDirectory();
        Directory.CreateDirectory(operationsDir);

        var allDatasources = _datasourceService.GetDatasources().ToList();
        var runnableDatasources = new List<RemovalDatasourceContext>();
        var sanitizedEntityToken = SanitizeArtifactToken(entityToken);
        var datasourcesSkipped = 0;

        foreach (var datasource in allDatasources)
        {
            if (!await CanRunRemovalOnDatasource(logPrefix, datasource, requireWritableLogs, cancellationToken))
            {
                datasourcesSkipped++;
                continue;
            }

            var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            runnableDatasources.Add(new RemovalDatasourceContext(
                datasource,
                runnableDatasources.Count,
                allDatasources.Count,
                Path.Combine(operationsDir, $"{outputPrefix}_{sanitizedEntityToken}_{datasource.Name}_{timestamp}.json"),
                Path.Combine(operationsDir, $"{progressPrefix}_{sanitizedEntityToken}_{datasource.Name}_{timestamp}.json")));
        }

        return new RemovalExecutionPlan(runnableDatasources, datasourcesSkipped);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing helper name is retained while checking the log mount asynchronously.")]
    private async Task<bool> CanRunRemovalOnDatasource(
        string logPrefix,
        ResolvedDatasource datasource,
        bool requireWritableLogs,
        CancellationToken cancellationToken)
    {
        // A removal only deletes in the cache folder, so a full cache disk still runs it.
        if (!datasource.CacheFilesRemovable)
        {
            _logger.LogWarning(
                "{LogPrefix} Skipping datasource '{DatasourceName}': cache directory '{CachePath}' is not writable",
                logPrefix,
                datasource.Name,
                datasource.CachePath);
            return false;
        }

        if (requireWritableLogs && !datasource.LogsWritable)
        {
            _logger.LogWarning(
                "{LogPrefix} Skipping datasource '{DatasourceName}': logs directory '{LogsDir}' is not writable",
                logPrefix,
                datasource.Name,
                datasource.LogPath);
            return false;
        }

        bool logDirectoryExists = await LogMount.AskAsync(
            () => Directory.Exists(datasource.LogPath),
            datasource.LogPath,
            cancellationToken);
        if (!logDirectoryExists)
        {
            _logger.LogWarning(
                "{LogPrefix} Skipping datasource '{DatasourceName}': logs directory not found at '{LogsDir}'",
                logPrefix,
                datasource.Name,
                datasource.LogPath);
            return false;
        }

        bool cacheDirectoryExists = await LogMount.AskAsync(
            () => Directory.Exists(datasource.CachePath),
            datasource.CachePath,
            MountKind.Cache,
            cancellationToken);
        if (!cacheDirectoryExists)
        {
            _logger.LogWarning(
                "{LogPrefix} Skipping datasource '{DatasourceName}': cache directory not found at '{CachePath}'",
                logPrefix,
                datasource.Name,
                datasource.CachePath);
            return false;
        }

        return true;
    }

    private static string SanitizeArtifactToken(string value)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        var sanitizedChars = value
            .Select(ch => invalidChars.Contains(ch) || ch == ' ' || ch == '/' || ch == '\\' ? '_' : ch)
            .ToArray();

        return new string(sanitizedChars);
    }

    private async Task<TReport> RunRustRemovalProcessAsync<TProgress, TReport>(
        string logPrefix,
        RemovalDatasourceContext execution,
        Func<ProcessStartInfo> createStartInfo,
        string failedProcessDescription,
        Guid? operationId,
        Func<TProgress, Task>? onProgress,
        Func<RustRemovalProcessResult, Task<TReport>> buildReportAsync,
        CancellationToken cancellationToken)
        where TProgress : class
    {
        // Last-line revalidation shared by every removal flavor (game, Epic, named,
        // service): the early per-method checks run before lock waits, and the evidence
        // can change while the lock is held. This is the check immediately before the
        // native mutation launches.
        var capabilityDenial = _capabilityService.CheckAllCanMapLogicalObjects();
        if (capabilityDenial != null)
        {
            throw new ValidationException(capabilityDenial) { StageKey = "errors.corruption.keySchemeUnavailable" };
        }

        // Resolve all evidence-dependent launch arguments only after the shared guard.
        // The factory is synchronous so no queue/lock wait can stale the selected scheme
        // before ProcessStartInfo is handed to the process helper.
        var startInfo = createStartInfo();

        try
        {
            var result = await _rustProcessHelper.ExecuteTrackedProcessWithProgressEventsAsync(
                startInfo,
                operationId,
                onProgress == null
                    ? null
                    : async _ =>
                    {
                        // The stdout event is a zero-latency wake-up only; the removal binaries'
                        // progress-file DTOs are unchanged, so real data still comes from
                        // re-reading the same progress file each tick (mirrors
                        // CacheClearingService's hybrid). The Rust side writes the file before
                        // emitting the stdout event at every checkpoint, so this read is never stale.
                        var progress = await _rustProcessHelper.ReadProgressFileAsync<TProgress>(execution.ProgressJsonPath);
                        if (progress == null)
                        {
                            return;
                        }

                        await onProgress(progress);
                    },
                failedProcessDescription,
                cancellationToken);

            _logger.LogInformation(
                "{LogPrefix} Process exit code for datasource '{DatasourceName}': {Code}",
                logPrefix,
                execution.Datasource.Name,
                result.ExitCode);

            if (!string.IsNullOrEmpty(result.Output))
            {
                _logger.LogInformation(
                    "{LogPrefix} Process output for datasource '{DatasourceName}':\n{Output}",
                    logPrefix,
                    execution.Datasource.Name,
                    result.Output);
            }

            if (!string.IsNullOrEmpty(result.Error))
            {
                _logger.LogInformation(
                    "{LogPrefix} Process stderr for datasource '{DatasourceName}': {Error}",
                    logPrefix,
                    execution.Datasource.Name,
                    result.Error);
            }

            if (result.ExitCode != 0)
            {
                _logger.LogError(
                    "{LogPrefix} Failed for datasource '{DatasourceName}' with exit code {Code}: {Error}",
                    logPrefix,
                    execution.Datasource.Name,
                    result.ExitCode,
                    result.Error);
            }

            // The removal binaries write a report on their failure exits too; the exit code is
            // enforced right after, so an unreadable report on a failed run is only logged.
            TReport? report = default;
            Exception? reportError = null;
            try
            {
                report = await buildReportAsync(new RustRemovalProcessResult(
                    execution.Datasource,
                    execution.OutputJsonPath,
                    execution.ProgressJsonPath,
                    result.Output,
                    result.Error));
            }
            catch (Exception ex)
            {
                reportError = ex;
                if (result.ExitCode == 0)
                {
                    throw;
                }

                _logger.LogWarning(ex,
                    "{LogPrefix} Report unreadable after nonzero exit for datasource '{DatasourceName}'",
                    logPrefix,
                    execution.Datasource.Name);
            }

            result.EnsureSuccess(failedProcessDescription, execution.Datasource.Name, cancellationToken);

            if (report == null)
            {
                // Exit code 0 with a null (not thrown) report result - surface it rather than
                // returning null into callers that aggregate from it.
                throw reportError ?? new InvalidDataException(
                    $"{failedProcessDescription} produced no readable report for datasource '{execution.Datasource.Name}'");
            }

            return report;
        }
        finally
        {
            await _rustProcessHelper.DeleteTempFileAsync(execution.ProgressJsonPath);
            await _rustProcessHelper.DeleteTempFileAsync(execution.OutputJsonPath);
        }
    }

    // -------------------------------------------------------------------------
    // Cache Scan Caching
    // -------------------------------------------------------------------------

    /// <summary>
    /// Loads the persisted cache scan from the JSON file into _cachedCacheScan.
    /// Safe to call multiple times - subsequent calls are no-ops if already loaded.
    /// </summary>
    private async Task LoadCachedScanAsync(CancellationToken cancellationToken = default)
    {
        await _cachedScanLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedCacheScan != null || _cachedScanInvalidated)
                return;

            if (!File.Exists(_cachedScanFilePath))
                return;

            var json = await File.ReadAllTextAsync(_cachedScanFilePath, cancellationToken);
            var options = new System.Text.Json.JsonSerializerOptions
            {
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
            };
            _cachedCacheScan = System.Text.Json.JsonSerializer.Deserialize<CachedCacheScan>(json, options);
            if (_cachedCacheScan != null)
            {
                _logger.LogInformation("Loaded cached cache scan from disk (scanned {ScannedAt:u}, usedBytes={UsedBytes})",
                    _cachedCacheScan.ScannedAtUtc, _cachedCacheScan.UsedCacheSizeAtScan);
            }
        }
        // A canceled caller is not a broken scan file: logging it as one would send people looking for a fault.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to load cached cache scan from {FilePath} - waiting for the next scheduled or manual scan",
                _cachedScanFilePath);
            _cachedCacheScan = null;
        }
        finally
        {
            _cachedScanLock.Release();
        }
    }

    /// <summary>
    /// Persists the scan result to the JSON file and updates the in-memory cache.
    /// </summary>
    private static void SyncScanTimestamp(CacheSizeResponse scanResult, DateTime scannedAtUtc)
    {
        scanResult.Timestamp = scannedAtUtc;
    }

    private static CacheSizeResponse CopyCacheSizeResponse(CacheSizeResponse source, bool isCached)
    {
        var deletionTimes = source.EstimatedDeletionTimes;
        return new CacheSizeResponse
        {
            TotalBytes = source.TotalBytes,
            TotalFiles = source.TotalFiles,
            TotalDirectories = source.TotalDirectories,
            HexDirectories = source.HexDirectories,
            ScanDurationMs = source.ScanDurationMs,
            FormattedSize = source.FormattedSize,
            Timestamp = source.Timestamp,
            IsCached = isCached,
            EstimatedDeletionTimes = new EstimatedDeletionTimes
            {
                PreserveSeconds = deletionTimes.PreserveSeconds,
                FullSeconds = deletionTimes.FullSeconds,
                RsyncSeconds = deletionTimes.RsyncSeconds,
                PreserveFormatted = deletionTimes.PreserveFormatted,
                FullFormatted = deletionTimes.FullFormatted,
                RsyncFormatted = deletionTimes.RsyncFormatted
            }
        };
    }

    private async Task SaveCachedScanAsync(
        CacheSizeResponse scanResult,
        long usedCacheSizeAtScan,
        IReadOnlyDictionary<string, long>? usedCacheSizeByMountAtScan = null)
    {
        var scannedAtUtc = DateTime.UtcNow;
        SyncScanTimestamp(scanResult, scannedAtUtc);

        var entry = new CachedCacheScan
        {
            // Keep the persisted snapshot independent from the fresh result returned to the
            // scheduler/manual worker. Read callers mark their copy cached and must not race the
            // worker's IsCached=false success classification.
            ScanResult = CopyCacheSizeResponse(scanResult, isCached: false),
            UsedCacheSizeAtScan = usedCacheSizeAtScan,
            UsedCacheSizeByMountAtScan = usedCacheSizeByMountAtScan?.ToDictionary(
                pair => pair.Key,
                pair => pair.Value,
                CachePathComparer) ?? new Dictionary<string, long>(CachePathComparer),
            ScannedAtUtc = scannedAtUtc
        };

        await PersistCachedScanAsync(entry);
    }

    private async Task PersistCachedScanAsync(CachedCacheScan entry)
    {
        await _cachedScanLock.WaitAsync();
        // In-memory readers should observe the new baseline even if persistence is
        // temporarily unavailable. The next successful scan or refresh retries the file write.
        _cachedCacheScan = entry;
        _cachedScanInvalidated = false;

        try
        {
            await WriteCachedScanFileAsync(entry);
        }
        finally
        {
            _cachedScanLock.Release();
        }
    }

    // Called under _cachedScanLock.
    private async Task WriteCachedScanFileAsync(CachedCacheScan entry)
    {
        try
        {
            var options = new System.Text.Json.JsonSerializerOptions
            {
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
                WriteIndented = true
            };
            var json = System.Text.Json.JsonSerializer.Serialize(entry, options);
            await AtomicFile.ReplaceFileAsync(_cachedScanFilePath, json);
            _logger.LogInformation("Persisted cache scan state to {FilePath}", _cachedScanFilePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist cache scan to {FilePath}", _cachedScanFilePath);
        }
    }

    /// <summary>
    /// Every run that deletes cache files changes the cache generation and marks the Cache Size figure outdated
    /// before its first delete: the Steam prefill daemon then stops trusting the records it kept against the old
    /// generation, and every open page reads the mark on the event sent after it.
    /// </summary>
    internal async Task MarkRemovalStartAsync()
    {
        await _stateService.BumpCacheGenerationAsync();
        await MarkCachedScanOutdatedAsync();
        await _notifications.NotifyAllAsync(SignalREvents.CacheSizeOutdated, new { });
    }

    /// <summary>
    /// Keeps the saved scan and marks it outdated, so the Cache Size card shows the last figure as outdated until the
    /// next scan saves a new one. A clear or removal marks it when it starts and again when it ends.
    /// </summary>
    public async Task MarkCachedScanOutdatedAsync()
    {
        await LoadCachedScanAsync();

        await _cachedScanLock.WaitAsync();
        try
        {
            // Checked under the lock: a Clear all invalidation that ran after the load stays in force.
            // A scan already marked is written again, so a mark whose file write failed is saved by the next one.
            if (_cachedCacheScan is not { } cached)
            {
                return;
            }

            cached.FilesRemovedSinceScan = true;
            await WriteCachedScanFileAsync(cached);
        }
        finally
        {
            _cachedScanLock.Release();
        }
    }

    /// <summary>
    /// Applies a clear or removal repair to the saved scan, and changes the cache generation again for the files the
    /// run deleted after its start. A finished Clear all leaves no file the scan counted, so the scan is deleted; any
    /// other clear or removal leaves it marked outdated, as its start marked it, whatever its count says. A job that
    /// deletes no cache file changes neither.
    /// </summary>
    public async Task UpdateCachedScanAfterRepairAsync(OperationRepair repair)
    {
        if (!OperationStateService.RemovesCacheFiles(repair.Type))
        {
            return;
        }

        await _stateService.BumpCacheGenerationAsync();
        await ApplyCachedScanRuleAsync(repair);
    }

    private async Task ApplyCachedScanRuleAsync(OperationRepair repair)
    {
        // A scan saved after the run ended counted what the run left. A scan can register once a run released its
        // hold on the cache and before this end is applied (an unmapped removal's tail did), so that scan is kept.
        await LoadCachedScanAsync();
        if (_cachedCacheScan?.ScannedAtUtc >= repair.RunEndedAt)
        {
            return;
        }

        if (repair.CacheClearing is { DatasourceName: null, FullRepair: false }
            && repair.Outcome == OperationStatus.Completed)
        {
            InvalidateCachedScan();
            return;
        }

        await MarkCachedScanOutdatedAsync();
    }

    /// <summary>
    /// Applies <see cref="UpdateCachedScanAfterRepairAsync"/> when a removal or clear run ends, from the outcome
    /// and counts its end just saved, so the Cache Size cards read the result on the run's Complete event. A run
    /// that never started its work keeps no record to read and deleted nothing. A Clear all whose outcome save has not
    /// landed is left to its repair end, since only a Completed one deletes the scan; any other run marks from its counts.
    /// </summary>
    public async Task UpdateCachedScanAfterRunAsync(Guid operationId)
    {
        if (_operationStateService.GetPendingRepairs().SingleOrDefault(repair => repair.Id == operationId) is { } repair
            && repair is not { Outcome: null, CacheClearing: { DatasourceName: null, FullRepair: false } })
        {
            try
            {
                await UpdateCachedScanAfterRepairAsync(repair);
            }
            catch (ServiceUnavailableException ex)
            {
                // The run outcome is already saved; failing to write the cache generation to state.json must not
                // block the live card from completing. Only repairs with refreshDetection enabled or on the
                // reconciliation path re-apply UpdateCachedScanAfterRepairAsync when the repair ends.
                _logger.LogWarning(
                    ex,
                    "Could not save the cache generation after operation {OperationId}; applying cached scan rule directly",
                    operationId);
                await ApplyCachedScanRuleAsync(repair);
            }
        }
    }

    /// <summary>
    /// Clears the in-memory cached scan and deletes the JSON file.
    /// Only a finished Clear all calls this, since it leaves no file the scan counted; a removal that deletes
    /// some cache files calls <see cref="MarkCachedScanOutdatedAsync"/> instead. Ordinary read
    /// requests never launch a scan.
    /// </summary>
    public void InvalidateCachedScan()
    {
        _cachedScanLock.Wait();
        try
        {
            _cachedCacheScan = null;
            if (File.Exists(_cachedScanFilePath))
            {
                File.Delete(_cachedScanFilePath);
                _logger.LogInformation("Invalidated cached cache scan (deleted {FilePath})", _cachedScanFilePath);
            }
            _cachedScanInvalidated = false;
        }
        catch (Exception ex)
        {
            // Keep the scan invalidated in memory so LoadCachedScanAsync does not reload the undeleted
            // pre-clear file on the next read.
            _cachedScanInvalidated = true;
            _logger.LogWarning(ex, "Failed to delete cached cache scan file {FilePath}", _cachedScanFilePath);

            // A restart reads the file again with nothing in memory, so leave it holding no scan.
            try
            {
                File.WriteAllText(_cachedScanFilePath, "null");
            }
            catch (Exception writeEx)
            {
                _logger.LogWarning(writeEx, "Failed to clear cached cache scan file {FilePath}", _cachedScanFilePath);
            }
        }
        finally
        {
            _cachedScanLock.Release();
        }
    }

    /// <summary>
    /// Ends a count once nothing has asked for it for <see cref="_countPollLimit"/>: a reloaded page
    /// or a lost start answer leaves a count with no dialog to show it or stop it.
    /// </summary>
    internal async Task CancelUnpolledCountAsync(Guid operationId, CancellationTokenSource stop)
    {
        _countPolls[operationId] = Stopwatch.GetTimestamp();
        _countWatchStops[operationId] = stop;
        try
        {
            while (true)
            {
                await Task.Delay(_countPollLimit / 4, stop.Token);
                if (IsCountInBackground(operationId))
                {
                    continue;
                }

                if (Stopwatch.GetElapsedTime(_countPolls[operationId]) >= _countPollLimit)
                {
                    _logger.LogInformation(
                        "Cache file count {OperationId} stopped: nothing asked for it for {Minutes:0.#} minutes",
                        operationId,
                        _countPollLimit.TotalMinutes);
                    _operationTracker.CancelOperation(operationId);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            _countWatchStops.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(operationId, stop));
            _countPolls.TryRemove(operationId, out _);
        }
    }

    /// <summary>Marks a running count as still watched. An id with no running count is ignored.</summary>
    internal void RecordCountPoll(Guid operationId)
    {
        if (_countPolls.TryGetValue(operationId, out var polledAt))
        {
            _countPolls.TryUpdate(operationId, Stopwatch.GetTimestamp(), polledAt);
        }
    }

    /// <summary>
    /// Records the target scope of a waiting count operation and removes it immediately if the
    /// waiting row already completed before the write ran.
    /// </summary>
    internal void RecordParkedCountTarget(Guid waitingOperationId, ConflictScope scope)
    {
        _parkedCountTargets[waitingOperationId] = scope;
        var waiting = _operationTracker.GetOperation(waitingOperationId, followHandoff: false);
        if (waiting is not { Type: OperationType.CacheFileCount, Status: OperationStatus.Queued, CompletedAt: null, Canceled: false }
            || Volatile.Read(ref waiting.CompletedFlag) != 0)
        {
            _parkedCountTargets.TryRemove(waitingOperationId, out _);
        }
    }

    internal bool TryGetParkedCountTarget(Guid waitingOperationId, out ConflictScope scope) =>
        _parkedCountTargets.TryGetValue(waitingOperationId, out scope);

    /// <summary>
    /// Atomically verifies a count is still running and not stopped, raises its card visibility,
    /// records the background entry, restores any recently read answer from a concurrent in-flight
    /// poll, and stops its unpolled-cancel watch. When <paramref name="allowRestoredFinished"/> is
    /// true, records a keep for a finished count whose answer was just restored without raising a card.
    /// </summary>
    public bool TryKeepCountInBackground(
        Guid browserOperationId,
        Guid countOperationId,
        string scopeKind,
        string scopeKey,
        bool allowRestoredFinished = false)
    {
        CancellationTokenSource? watchStop = null;
        lock (_backgroundCountSync)
        {
            if (_stoppedCounts.Contains(browserOperationId) || _stoppedCounts.Contains(countOperationId))
            {
                return false;
            }

            if (allowRestoredFinished)
            {
                var finished = ResolveCountOperation(countOperationId, out _);
                if (finished is not { Type: OperationType.CacheFileCount, Canceled: false }
                    || finished.Status == OperationStatus.Canceling
                    || _stoppedCounts.Contains(finished.Id)
                    || (finished.PreviousOperationId is { } finishedPreviousId && _stoppedCounts.Contains(finishedPreviousId))
                    || !RestoreRecentlyReadCount(browserOperationId, finished.Id)
                    || !TryGetCountState(browserOperationId, finished, out var restoredState)
                    || restoredState.CacheFilesFound == null)
                {
                    return false;
                }

                _joinedBackgroundCounts.TryRemove(browserOperationId, out _);
                _backgroundCounts[(scopeKind, scopeKey)] = browserOperationId;
                return true;
            }

            var lookupId = countOperationId;
            OperationInfo? live = null;
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var candidate = ResolveCountOperation(lookupId, out var isLive);
                if (!isLive
                    || candidate is not { Canceled: false }
                    || candidate.Status == OperationStatus.Canceling
                    || _stoppedCounts.Contains(candidate.Id)
                    || (candidate.PreviousOperationId is { } previousId && _stoppedCounts.Contains(previousId)))
                {
                    return false;
                }

                if (_operationTracker.ShowCard(candidate.Id))
                {
                    live = candidate;
                    break;
                }

                var successor = _operationTracker.GetOperation(candidate.Id, followHandoff: true);
                if (successor == null || successor.Id == candidate.Id)
                {
                    return false;
                }

                lookupId = successor.Id;
            }

            if (live is null)
            {
                return false;
            }

            _joinedBackgroundCounts.TryRemove(browserOperationId, out _);
            _backgroundCounts[(scopeKind, scopeKey)] = browserOperationId;
            RestoreRecentlyReadCount(browserOperationId, live.Id);
            if (!_countWatchStops.TryGetValue(live.Id, out watchStop) && live.Id != countOperationId)
            {
                _countWatchStops.TryGetValue(countOperationId, out watchStop);
            }
        }

        watchStop?.Cancel();
        return true;
    }

    /// <summary>
    /// Marks an unbackgrounded running cache-file count as stopped and cancels it. Ignores non-count
    /// operations, already-terminal counts, and counts moved to the background under either waiting
    /// or promoted operation id.
    /// </summary>
    public void StopCacheFileCount(Guid operationId)
    {
        CancellationTokenSource? watchStop = null;
        var shouldCancel = false;
        lock (_backgroundCountSync)
        {
            var operation = ResolveCountOperation(operationId, out var isLive);
            if (!isLive
                || operation is null
                || IsCountInBackgroundLocked(operationId, operation))
            {
                return;
            }

            _stoppedCounts.Add(operationId);
            _stoppedCounts.Add(operation.Id);
            if (operation.PreviousOperationId is { } previousId)
            {
                _stoppedCounts.Add(previousId);
            }

            if (!_countWatchStops.TryGetValue(operation.Id, out watchStop) && operation.Id != operationId)
            {
                _countWatchStops.TryGetValue(operationId, out watchStop);
            }

            shouldCancel = true;
        }

        if (shouldCancel)
        {
            watchStop?.Cancel();
            _operationTracker.CancelOperation(operationId);
        }
    }

    internal OperationInfo? ResolveCountOperation(Guid operationId, out bool isLive)
    {
        var operation = _operationTracker.GetOperation(operationId, followHandoff: true);
        for (var hop = 0; hop < 8 && operation is { Type: OperationType.CacheFileCount }; hop++)
        {
            if (Volatile.Read(ref operation.CompletedFlag) == 0
                && !operation.Status.IsTerminal()
                && operation.CompletedAt == null)
            {
                isLive = true;
                return operation;
            }

            var successor = _operationTracker.GetOperation(operation.Id, followHandoff: true);
            if (successor == null || successor.Id == operation.Id)
            {
                isLive = false;
                return operation;
            }

            operation = successor;
        }

        isLive = false;
        return operation;
    }

    /// <summary>Returns whether <paramref name="operationId"/> is currently held as a backgrounded count.</summary>
    public bool IsCountInBackground(Guid operationId)
    {
        var resolved = _operationTracker.GetOperation(operationId, followHandoff: true);
        lock (_backgroundCountSync)
        {
            return IsCountInBackgroundLocked(operationId, resolved);
        }
    }

    private bool IsCountInBackgroundLocked(Guid operationId, OperationInfo? resolved)
    {
        var resolvedId = resolved?.Id;
        var previousId = resolved?.PreviousOperationId;
        foreach (var backgroundId in _backgroundCounts.Values)
        {
            if (backgroundId == operationId
                || (resolvedId.HasValue && backgroundId == resolvedId.Value)
                || (previousId.HasValue && backgroundId == previousId.Value))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the backgrounded count's operation id for <paramref name="scopeKind"/> /
    /// <paramref name="scopeKey"/> when it is still running or holds a still-fresh answer, or null
    /// when a new count should start instead. Reads <see cref="_cacheFileCounts"/> directly so the
    /// reopened dialog's first status poll still receives a finished answer.
    /// </summary>
    public async Task<Guid?> FindBackgroundCountAsync(
        string scopeKind,
        string scopeKey,
        CancellationToken cancellationToken = default)
    {
        var key = (scopeKind, scopeKey);
        var entryService = ServiceOf(new ConflictScope(scopeKind, scopeKey));
        Guid operationId;
        CacheFileCountState? state;
        var shouldDrop = false;

        lock (_backgroundCountSync)
        {
            if (!_backgroundCounts.TryGetValue(key, out operationId))
            {
                return null;
            }

            var live = ResolveCountOperation(operationId, out var isLive);
            var hasState = TryGetCountState(operationId, live, out state);
            if (isLive
                && live is { Canceled: false }
                && live.Status != OperationStatus.Canceling
                && (!hasState || (state!.CacheFilesFound == null && state.EndingKey == null)))
            {
                _joinedBackgroundCounts[operationId] = 0;
                return operationId;
            }

            if (!hasState || (state!.CacheFilesFound == null && state.EndingKey == null))
            {
                shouldDrop = true;
            }
            else if (state.CacheFilesFound != null)
            {
                if (state.ExpiresAt <= DateTime.UtcNow)
                {
                    shouldDrop = true;
                }
                else if (HasActiveConflictingWriter(entryService))
                {
                    // While a cache or log writer of the same service (or a global writer) is active,
                    // do not hand out the finished number; keep the entry until the writer ends.
                    return null;
                }
                else if (state.LogBoundary is null)
                {
                    _joinedBackgroundCounts[operationId] = 0;
                    return operationId;
                }
            }
            else
            {
                _joinedBackgroundCounts[operationId] = 0;
                return operationId;
            }
        }

        if (shouldDrop)
        {
            DropBackgroundCount(key, operationId);
            return null;
        }

        var boundary = state!.LogBoundary!.Value;
        await using var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        bool hasNewerLogEntry;
        if (entryService == null)
        {
            hasNewerLogEntry = await context.LogEntries
                .AnyAsync(entry => entry.Id > boundary, cancellationToken);
        }
        else
        {
            var newerServices = await context.LogEntries
                .Where(entry => entry.Id > boundary)
                .Select(entry => entry.Service)
                .Distinct()
                .ToListAsync(cancellationToken);
            hasNewerLogEntry = newerServices.Any(
                service => string.Equals(
                    BannerSource.CacheServiceFamily(service),
                    entryService,
                    StringComparison.Ordinal));
        }

        if (hasNewerLogEntry)
        {
            DropBackgroundCount(key, operationId);
            return null;
        }

        var expiredAfterAwait = false;
        lock (_backgroundCountSync)
        {
            if (!_backgroundCounts.TryGetValue(key, out var currentId) || currentId != operationId)
            {
                return null;
            }

            var liveAfter = _operationTracker.GetOperation(operationId, followHandoff: true);
            if (!TryGetCountState(operationId, liveAfter, out var stateAfter)
                || stateAfter.CacheFilesFound == null)
            {
                return null;
            }

            if (stateAfter.ExpiresAt <= DateTime.UtcNow)
            {
                expiredAfterAwait = true;
            }
            else if (HasActiveConflictingWriter(entryService))
            {
                return null;
            }
            else
            {
                _joinedBackgroundCounts[operationId] = 0;
                return operationId;
            }
        }

        if (expiredAfterAwait)
        {
            DropBackgroundCount(key, operationId);
        }

        return null;
    }

    /// <summary>
    /// Runs the Rust cache-size binary against the given cache path and returns the parsed result,
    /// or null if the binary is not found or the scan fails.
    /// When <paramref name="operationId"/> is set the spawned process is associated with the
    /// tracked operation (universal cancel / force-kill) and, when <paramref name="onProgress"/>
    /// is provided, the binary's progress JSON (written to the output file during the scan and
    /// calibration phases) is polled and relayed to the callback.
    /// </summary>
    private async Task<CacheSizeResponse?> RunCacheSizeScanAsync(
        string cachePath,
        Guid? operationId = null,
        Func<CacheScanProgress, Task>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var rustBinaryPath = _pathResolver.GetRustCacheSizePath();

        if (!File.Exists(rustBinaryPath))
        {
            _logger.LogError("Rust cache-size binary not found at {Path}", rustBinaryPath);
            return null;
        }

        bool cachePathExists = await LogMount.AskAsync(
            () => Directory.Exists(cachePath),
            cachePath,
            MountKind.Cache,
            cancellationToken);
        if (!cachePathExists)
        {
            _logger.LogWarning("Cache path does not exist: {CachePath}", cachePath);
            return new CacheSizeResponse
            {
                TotalBytes = 0,
                TotalFiles = 0,
                TotalDirectories = 0,
                HexDirectories = 0,
                ScanDurationMs = 0,
                FormattedSize = FormatBytes(0),
                Timestamp = DateTime.UtcNow,
                EstimatedDeletionTimes = new EstimatedDeletionTimes
                {
                    PreserveSeconds = 0,
                    FullSeconds = 0,
                    RsyncSeconds = 0,
                    PreserveFormatted = "< 1 second",
                    FullFormatted = "< 1 second",
                    RsyncFormatted = "< 1 second"
                }
            };
        }

        // NOT _cacheLock (see _sizeScanProcessLock declaration): only one cache_size process
        // at a time, without starving the log-file ops that share _cacheLock for minutes.
        await _sizeScanProcessLock.WaitAsync(cancellationToken);
        try
        {
            var operationsDir = _pathResolver.GetOperationsDirectory();
            var outputFile = Path.Combine(operationsDir, $"cache_size_{Guid.NewGuid()}.json");

            var startInfo = _rustProcessHelper.CreateProcessStartInfo(rustBinaryPath, $"\"{cachePath}\" \"{outputFile}\" --progress");

            // The Rust binary writes ProgressData ticks to the output file while scanning and
            // calibrating, then overwrites it with the final CacheSizeResult. Progress ticks carry
            // a stageKey; the final result does not, so the relay callback can tell them apart.
            // Hybrid transport (mirrors CacheClearingService): cache_size.rs now emits a live stdout
            // progress event beside each file tick; each event is a zero-latency wake-up that
            // triggers exactly one read of the (Rust-side-unchanged) progress file, replacing the
            // old DefaultProgressPollMs file poll. cancellationToken is threaded through unchanged so
            // the shutdown-kill path still tears the process down.
            var processResult = await _rustProcessHelper.ExecuteTrackedProcessWithProgressEventsAsync(
                startInfo,
                operationId,
                onProgress == null
                    ? null
                    : async _ =>
                    {
                        var progress = await _rustProcessHelper.ReadProgressFileAsync<CacheScanProgress>(outputFile);
                        if (progress != null)
                        {
                            await onProgress(progress);
                        }
                    },
                processLabel: "cache_size",
                cancellationToken: cancellationToken);

            // A cancel during the run throws OperationCanceledException from the helper's stdout
            // read. This check catches a cancel that arrives after the child exited and the helper
            // returned, and classifies it as CANCELED - never as a "Failed to calculate cache size"
            // error (mirrors the eviction scan's ThrowIfCancellationRequested immediately after
            // the Rust run).
            if (cancellationToken.IsCancellationRequested)
            {
                await _rustProcessHelper.DeleteTempFileAsync(outputFile);
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (!string.IsNullOrWhiteSpace(processResult.Error))
                _logger.LogInformation("Cache size calculation output:\n{Output}", processResult.Error);
            if (!string.IsNullOrWhiteSpace(processResult.Output))
                _logger.LogInformation("Cache size result JSON:\n{Json}", processResult.Output);

            if (processResult.ExitCode != 0)
            {
                _logger.LogError("Cache size calculation failed with exit code {ExitCode}: {Error}",
                    processResult.ExitCode, processResult.Error);
                await _rustProcessHelper.DeleteTempFileAsync(outputFile);
                return null;
            }

            var result = await _rustProcessHelper.ReadProgressFileAsync<CacheSizeResult>(outputFile);
            await _rustProcessHelper.DeleteTempFileAsync(outputFile);

            if (result == null)
            {
                _logger.LogError("Failed to read cache size result from {OutputFile}", outputFile);
                return null;
            }

            return new CacheSizeResponse
            {
                TotalBytes = (long)result.TotalBytes,
                TotalFiles = (long)result.TotalFiles,
                TotalDirectories = (long)result.TotalDirectories,
                HexDirectories = result.HexDirectories,
                ScanDurationMs = (long)result.ScanDurationMs,
                FormattedSize = result.FormattedSize,
                Timestamp = DateTime.UtcNow,
                EstimatedDeletionTimes = new EstimatedDeletionTimes
                {
                    PreserveSeconds = result.EstimatedDeletionTimes.PreserveSeconds,
                    FullSeconds = result.EstimatedDeletionTimes.FullSeconds,
                    RsyncSeconds = result.EstimatedDeletionTimes.RsyncSeconds,
                    PreserveFormatted = result.EstimatedDeletionTimes.PreserveFormatted,
                    FullFormatted = result.EstimatedDeletionTimes.FullFormatted,
                    RsyncFormatted = result.EstimatedDeletionTimes.RsyncFormatted
                }
            };
        }
        finally
        {
            _sizeScanProcessLock.Release();
        }
    }

    /// <summary>
    /// Resolves the distinct enabled cache roots included in a full scan. The legacy path is used
    /// only for legacy configuration when no enabled datasource was resolved.
    /// </summary>
    internal static IReadOnlyList<string> SelectFullScanCachePaths(
        IEnumerable<ResolvedDatasource> datasources,
        string legacyCachePath,
        DatasourceOrigin origin)
    {
        var configuredPaths = datasources
            .Where(datasource => datasource.Enabled)
            .Select(datasource => datasource.CachePath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToList();

        var candidates = configuredPaths.Count > 0
            ? configuredPaths
            : origin == DatasourceOrigin.Legacy ? [legacyCachePath] : [];
        var canonicalPaths = new List<string>(candidates.Count);
        foreach (var candidate in candidates)
        {
            var canonicalPath = GetCanonicalCachePath(candidate);
            if (!canonicalPaths.Contains(canonicalPath, CachePathComparer))
            {
                canonicalPaths.Add(canonicalPath);
            }
        }

        // The scanner is not guaranteed to descend from an outer root into a nested datasource
        // directory, so avoiding a rare nested-config double-count is not worth omitting its files.
        return canonicalPaths;
    }

    private static StringComparer CachePathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static StringComparison CachePathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string GetCanonicalCachePath(string path)
    {
        var trimmed = path.Trim();
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException or System.Security.SecurityException)
        {
            // An invalid, unsupported, or overlong configured cache path cannot be canonicalized;
            // fall back to the trimmed input so full-scan selection and baseline reads stay
            // deterministic instead of aborting the whole scan.
            return Path.TrimEndingDirectorySeparator(trimmed);
        }

        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return Path.TrimEndingDirectorySeparator(fullPath);
        }

        var currentPath = root;
        var segments = fullPath[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var segment in segments)
        {
            currentPath = Path.Combine(currentPath, segment);
            try
            {
                string segmentPath = currentPath;
                currentPath = LogMount.Ask(() =>
                {
                    var directory = new DirectoryInfo(segmentPath);
                    if (directory.LinkTarget != null)
                    {
                        return directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                            ?? segmentPath;
                    }

                    return segmentPath;
                }, segmentPath, MountKind.Cache);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Keep the normalized logical path when physical-link metadata is unavailable.
            }
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentPath));
    }

    private static bool IsSameOrNestedCachePath(string path, string possibleParent)
    {
        if (CachePathComparer.Equals(path, possibleParent))
        {
            return true;
        }

        var parentPrefix = Path.EndsInDirectorySeparator(possibleParent)
            ? possibleParent
            : possibleParent + Path.DirectorySeparatorChar;
        return path.StartsWith(parentPrefix, CachePathComparison);
    }

    /// <summary>
    /// Combines the per-root Rust results into the single response retained by existing API clients.
    /// Deletion estimates are additive because cache clearing handles datasource roots in sequence.
    /// </summary>
    internal static CacheSizeResponse AggregateCacheSizeResponses(
        IReadOnlyCollection<CacheSizeResponse> results)
    {
        if (results.Count == 0)
        {
            throw new ArgumentException("At least one cache-size result is required", nameof(results));
        }

        var preserveSeconds = results.Sum(result => result.EstimatedDeletionTimes.PreserveSeconds);
        var fullSeconds = results.Sum(result => result.EstimatedDeletionTimes.FullSeconds);
        var rsyncSeconds = results.Sum(result => result.EstimatedDeletionTimes.RsyncSeconds);
        var totalBytes = results.Sum(result => result.TotalBytes);

        return new CacheSizeResponse
        {
            TotalBytes = totalBytes,
            TotalFiles = results.Sum(result => result.TotalFiles),
            TotalDirectories = results.Sum(result => result.TotalDirectories),
            HexDirectories = results.Sum(result => result.HexDirectories),
            ScanDurationMs = results.Sum(result => result.ScanDurationMs),
            FormattedSize = FormatBytes(totalBytes),
            Timestamp = DateTime.UtcNow,
            EstimatedDeletionTimes = new EstimatedDeletionTimes
            {
                PreserveSeconds = preserveSeconds,
                FullSeconds = fullSeconds,
                RsyncSeconds = rsyncSeconds,
                PreserveFormatted = FormatEstimatedDuration(preserveSeconds),
                FullFormatted = FormatEstimatedDuration(fullSeconds),
                RsyncFormatted = FormatEstimatedDuration(rsyncSeconds)
            }
        };
    }

    /// <summary>
    /// Replaces the scanner's calibrated estimate for every delete mode that has completed a real
    /// clear with the time this cache would take at that clear's measured rate. The calibration
    /// deletes freshly written 11-byte files, which is page-cache-hot work that runs several times
    /// faster than unlinking a cold cache on a NAS; a measured run is the only number that carries
    /// that cost. Modes that have never run keep the calibrated estimate.
    /// </summary>
    internal static void ApplyMeasuredClearRates(
        CacheSizeResponse result,
        CacheClearRate? preserve,
        CacheClearRate? full,
        CacheClearRate? rsync)
    {
        var times = result.EstimatedDeletionTimes;
        if (preserve != null)
        {
            times.PreserveSeconds = SecondsAtMeasuredRate(result.TotalFiles, preserve);
            times.PreserveFormatted = FormatEstimatedDuration(times.PreserveSeconds);
        }
        if (full != null)
        {
            times.FullSeconds = SecondsAtMeasuredRate(result.TotalFiles, full);
            times.FullFormatted = FormatEstimatedDuration(times.FullSeconds);
        }
        if (rsync != null)
        {
            times.RsyncSeconds = SecondsAtMeasuredRate(result.TotalFiles, rsync);
            times.RsyncFormatted = FormatEstimatedDuration(times.RsyncSeconds);
        }
    }

    private void ApplyMeasuredClearRates(CacheSizeResponse result)
    {
        ApplyMeasuredClearRates(
            result,
            _stateService.GetCacheClearRate(CacheDeleteMode.Preserve),
            _stateService.GetCacheClearRate(CacheDeleteMode.Full),
            _stateService.GetCacheClearRate(CacheDeleteMode.Rsync));
    }

    private static double SecondsAtMeasuredRate(long totalFiles, CacheClearRate rate)
    {
        return totalFiles * rate.DurationSeconds / rate.FilesDeleted;
    }

    private static string FormatEstimatedDuration(double seconds)
    {
        if (seconds < 1)
        {
            return "< 1 second";
        }

        var totalSeconds = (long)Math.Round(seconds);
        if (totalSeconds < 60)
        {
            return $"{totalSeconds} second{(totalSeconds == 1 ? "" : "s")}";
        }

        var minutes = totalSeconds / 60;
        var remainingSeconds = totalSeconds % 60;
        if (minutes < 60)
        {
            return remainingSeconds == 0 ? $"{minutes} minute{(minutes == 1 ? "" : "s")}" : $"{minutes}m {remainingSeconds}s";
        }

        var hours = minutes / 60;
        var remainingMinutes = minutes % 60;
        return remainingMinutes == 0 ? $"{hours} hour{(hours == 1 ? "" : "s")}" : $"{hours}h {remainingMinutes}m";
    }

    // Broadcast gate for ReportProgressAsync. Safe as instance fields: callers hold the scan
    // locks so at most one cache size scan relays progress at a time.
    private long _cacheSizeScanLastEmitTicks = long.MinValue;
    private string? _cacheSizeScanLastEmitStageKey;

    /// <summary>
    /// Relays one Rust progress tick to the tracker + SignalR. Ticks without a stageKey are
    /// skipped: the Rust binary overwrites the progress file with the final result JSON (no
    /// stageKey) when it finishes, and the poller may read that before it stops.
    /// </summary>
    private async Task ReportProgressAsync(
        Guid operationId,
        CacheScanProgress progress)
    {
        if (string.IsNullOrEmpty(progress.StageKey))
        {
            return;
        }

        var context = new Dictionary<string, object?>
        {
            ["directoriesScanned"] = progress.DirectoriesScanned,
            ["totalDirectories"] = progress.TotalDirectories,
            ["totalFiles"] = progress.TotalFiles,
            ["step"] = progress.CalibrationStep,
            ["totalSteps"] = progress.CalibrationTotalSteps
        };
        var accepted = false;
        _operationTracker.UpdateProgress(operationId, progress.PercentComplete, progress.StageKey, _ =>
        {
            lock (_scanCacheLock)
            {
                if (_cacheSizeScanId != operationId)
                {
                    return;
                }
                _currentCacheSizeScanProgressContext = context;
                var nowTicks = Environment.TickCount64;
                if (progress.StageKey == _cacheSizeScanLastEmitStageKey &&
                    nowTicks - _cacheSizeScanLastEmitTicks < RustProcessHelper.ProgressEmitMinIntervalMs)
                {
                    return;
                }
                _cacheSizeScanLastEmitStageKey = progress.StageKey;
                _cacheSizeScanLastEmitTicks = nowTicks;
                accepted = true;
            }
        });
        if (!accepted)
        {
            return;
        }

        await _notifications.NotifyAllAsync(SignalREvents.CacheSizeScanProgress, new CacheSizeScanProgress(
            OperationId: operationId,
            Status: OperationStatus.Running.ToWireString(),
            StageKey: progress.StageKey,
            PercentComplete: progress.PercentComplete,
            DirectoriesScanned: progress.DirectoriesScanned,
            TotalDirectories: progress.TotalDirectories,
            TotalFiles: progress.TotalFiles,
            TotalBytes: progress.TotalBytes,
            Context: context));
    }

    /// <summary>
    /// Runs the full (all-datasources) cache size scan as a VISIBLE tracked operation:
    /// registers a CacheSizeScan operation with the unified tracker (operation registration
    /// happens BEFORE any Started/Progress emit), emits CacheSizeScanStarted/Progress/Complete
    /// SignalR events, and runs the Rust binary on the registered operation's token so the
    /// universal cancel path (/api/operations/{id}/cancel + /force-kill, stdin CANCEL) works.
    /// The run's notice decides how it is drawn; a null notice draws a full card.
    /// Callers must hold _scanCacheLock so at most one tracked scan is registered at a time.
    /// </summary>
    private async Task<CacheSizeResponse?> RunFullScanAsync(
        IReadOnlyList<string> cachePaths,
        CancellationToken cancellationToken,
        Action<Guid>? onScanStarted = null,
        RunNotice? notice = null)
    {
        // Heavy data ops run one at a time (OperationConflictChecker section 1a). Both scan
        // entry points (the manual refresh through the operation queue and the scheduled service) funnel through
        // here before the Rust walker spawns, so this final guard also closes start races.
        // Returning null lets callers retain the last persisted result.
        OperationConflictResponse? scanConflict = await _conflictChecker.CheckAsync(OperationType.CacheSizeScan, ConflictScope.Bulk(), cancellationToken);
        if (scanConflict != null)
        {
            _logger.LogInformation(
                "Cache size scan skipped: active {ActiveType} operation ({ActiveId}) holds the heavy-op slot",
                scanConflict.ActiveOperationType, scanConflict.ActiveOperationId);
            return null;
        }

        var terminalFiles = 0L;
        var terminalBytes = 0L;
        string? terminalFormattedSize = null;

        // CTS ownership: handed to the tracker, which disposes it in CompleteOperation.
        var cts = new CancellationTokenSource();
        Guid operationId = default;
        // The repair check and the registration share the gate a Retry claims its repair under,
        // so a scan and a retried repair never both start.
        var registered = await _operationStateService.RegisterUnlessRepairBlocksAsync(
            () => _operationTracker.RegisterOperation(
                OperationType.CacheSizeScan,
                "Cache File Scan",
                cts,
                onTerminalCleanup: () =>
                {
                    lock (_scanCacheLock)
                    {
                        if (_cacheSizeScanId == operationId)
                        {
                            _cacheSizeScanId = Guid.Empty;
                            _currentCacheSizeScanProgressContext = null;
                        }
                    }
                },
                onTerminalEmit: info =>
                {
                    if (info.Canceled)
                    {
                        return _notifications.NotifyAllAsync(SignalREvents.CacheSizeScanComplete, new CacheSizeScanComplete(
                            Success: false,
                            OperationId: operationId,
                            StageKey: "signalr.cacheSizeScan.canceled",
                            TotalFiles: 0,
                            TotalBytes: 0,
                            Canceled: true));
                    }

                    if (info.Success)
                    {
                        return _notifications.NotifyAllAsync(SignalREvents.CacheSizeScanComplete, new CacheSizeScanComplete(
                            Success: true,
                            OperationId: operationId,
                            StageKey: "signalr.cacheSizeScan.complete",
                            TotalFiles: terminalFiles,
                            TotalBytes: terminalBytes,
                            FormattedSize: terminalFormattedSize,
                            Context: new Dictionary<string, object?>
                            {
                                ["totalFiles"] = terminalFiles,
                                ["totalSize"] = terminalFormattedSize ?? FormatBytes(terminalBytes)
                            }));
                    }

                    // A failure with a reason ends on the reason's key with the values its sentence names, set before this
                    // emit (it runs inside CompleteOperation).
                    var failureReason = _operationTracker.GetOperation(operationId)?.FailureReason;
                    return _notifications.NotifyAllAsync(SignalREvents.CacheSizeScanComplete, new CacheSizeScanComplete(
                        Success: false,
                        OperationId: operationId,
                        StageKey: failureReason is null ? "signalr.cacheSizeScan.complete" : failureReason.StageKey,
                        TotalFiles: 0,
                        TotalBytes: 0,
                        Error: info.Error,
                        Context: failureReason is null ? null : new Dictionary<string, object?>(failureReason.Context)));
                },
                notice: notice),
            cancellationToken);
        if (registered is null)
        {
            cts.Dispose();
            _logger.LogInformation("Cache size scan skipped: a cache repair started after the conflict check");
            return null;
        }
        operationId = registered.Value;
        // A force stop ends the card at once while this scan still sends its Started event and walks the cache. The
        // hold keeps every conflict check seeing it from its registration until this method ends; the caller's own
        // hold, taken in onScanStarted, covers the save and the complete event after that.
        using var hold = _conflictChecker.HoldRun(OperationType.CacheSizeScan, [ConflictScope.Bulk()], () => operationId);

        _operationTracker.UpdateProgress(operationId, 0, "signalr.cacheSizeScan.starting", _ =>
        {
            lock (_scanCacheLock)
            {
                _cacheSizeScanId = operationId;
                _currentCacheSizeScanProgressContext = null;
                _cacheSizeScanLastEmitStageKey = null;
                _cacheSizeScanLastEmitTicks = 0;
            }
        });

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cts.Token);
        using var cancelRegistration = cts.Token.Register(() => notice?.Cancel(_operationTracker, operationId));
        notice?.Attach(_operationTracker, operationId);

        try
        {
            await _notifications.NotifyAllAsync(SignalREvents.CacheSizeScanStarted, new CacheSizeScanStarted(
                StageKey: "signalr.cacheSizeScan.starting",
                OperationId: operationId));
            // Info-level on purpose: NotifyAllAsync logs success only at Debug, so without this
            // line production logs cannot distinguish "Started was emitted but the browser runs a
            // stale bundle" from "Started was never emitted".
            _logger.LogInformation("[CacheSizeScan] Emitted CacheSizeScanStarted for operation {OperationId}", operationId);
            onScanStarted?.Invoke(operationId);

            var results = new List<CacheSizeResponse>(cachePaths.Count);
            var completedDirectories = 0L;
            var completedFiles = 0L;
            var completedBytes = 0L;

            for (var cachePathIndex = 0; cachePathIndex < cachePaths.Count; cachePathIndex++)
            {
                var cachePath = cachePaths[cachePathIndex];
                var currentPath = GetCanonicalCachePath(cachePath);
                bool currentPathExists = await LogMount.AskAsync(
                    () => Directory.Exists(currentPath),
                    currentPath,
                    MountKind.Cache,
                    linked.Token);
                if (!currentPathExists || !CachePathComparer.Equals(currentPath, cachePath))
                {
                    _logger.LogWarning(
                        "[CacheSizeScan] Cache root is unavailable or changed identity: {CachePath}",
                        currentPath);
                    _operationTracker.CompleteOperation(
                        operationId,
                        success: false,
                        error: "signalr.cacheSizeScan.rootUnavailable",
                        onCompleting: operation => operation.FailureReason = new RunWarning(
                            "signalr.cacheSizeScan.rootUnavailable",
                            new Dictionary<string, object?> { ["cachePath"] = currentPath }));
                    return null;
                }

                _logger.LogInformation(
                    "[CacheSizeScan] Scanning cache root {Current}/{Total}: {CachePath}",
                    cachePathIndex + 1,
                    cachePaths.Count,
                    cachePath);

                async Task RelayDatasourceProgressAsync(CacheScanProgress progress)
                {
                    var overallProgress = new CacheScanProgress
                    {
                        StageKey = progress.StageKey,
                        PercentComplete = ((cachePathIndex + (progress.PercentComplete / 100.0)) / cachePaths.Count) * 100.0,
                        DirectoriesScanned = completedDirectories + progress.DirectoriesScanned,
                        TotalDirectories = completedDirectories + progress.TotalDirectories,
                        TotalFiles = completedFiles + progress.TotalFiles,
                        TotalBytes = completedBytes + progress.TotalBytes,
                        CalibrationStep = progress.CalibrationStep,
                        CalibrationTotalSteps = progress.CalibrationTotalSteps
                    };
                    await ReportProgressAsync(operationId, overallProgress);
                }

                var datasourceResult = await RunCacheSizeScanAsync(
                    cachePath,
                    operationId,
                    onProgress: RelayDatasourceProgressAsync,
                    linked.Token);

                linked.Token.ThrowIfCancellationRequested();
                if (datasourceResult == null)
                {
                    _operationTracker.CompleteOperation(operationId, success: false, error: "signalr.cacheSizeScan.failed");
                    return null;
                }

                results.Add(datasourceResult);
                completedDirectories += datasourceResult.TotalDirectories;
                completedFiles += datasourceResult.TotalFiles;
                completedBytes += datasourceResult.TotalBytes;
            }

            var result = AggregateCacheSizeResponses(results);

            linked.Token.ThrowIfCancellationRequested();

            // Capture the totals BY VALUE before completing so the onTerminalEmit closure
            // builds the success payload from real metrics.
            var files = result.TotalFiles;
            var bytes = result.TotalBytes;
            var formattedSize = result.FormattedSize;
            _operationTracker.CompleteOperation(operationId, success: true, onCompleting: _ =>
            {
                terminalFiles = files;
                terminalBytes = bytes;
                terminalFormattedSize = formattedSize;
            });
            return result;
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("[CacheSizeScan] Operation {OperationId} was canceled", operationId);
            // Terminal CacheSizeScanComplete(canceled) is emitted by the registered onTerminalEmit closure.
            _operationTracker.CompleteOperation(operationId, success: false, canceled: true);
            if (cancellationToken.IsCancellationRequested)
            {
                throw; // preserve the pre-existing contract for host-shutdown / aborted callers
            }
            return null; // user-initiated cancel: surface "no result" instead of an unhandled OCE
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CacheSizeScan] Cache file scan failed");
            RunWarning failureReason = ScheduledServiceBase.RefusalReason(ex) is { } refusalReason
                ? refusalReason
                : new RunWarning(
                    "signalr.cacheSizeScan.error.fatal",
                    new Dictionary<string, object?> { ["errorDetail"] = ex.Message });
            _operationTracker.CompleteOperation(operationId, success: false,
                error: failureReason.StageKey,
                onCompleting: operation => operation.FailureReason = failureReason);
            return null;
        }
    }

    /// <summary>
    /// Starts an explicit full cache-size scan without tying its lifetime to the initiating HTTP
    /// request. Returns as soon as the tracked operation has emitted its Started event; the singleton
    /// service continues the scan, persists the result, and emits <see cref="SignalREvents.CacheScanComplete"/>
    /// after the cached result is ready for readers. Intended for <see cref="IOperationWaitlist"/> promotion.
    /// </summary>
    public Task<Guid?> StartCacheSizeScanInBackgroundAsync(RunNotice notice)
    {
        var started = new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = RunCacheSizeScanInBackgroundAsync(started, notice);
        return started.Task;
    }

    private async Task RunCacheSizeScanInBackgroundAsync(TaskCompletionSource<Guid?> started, RunNotice notice)
    {
        Guid? operationId = null;
        // Taken when the scan registers and kept until this method ends: a force stop ends the card at once, and
        // without the hold the next scan's start would wait on _scanCacheLock inside the queue with no card.
        // Null when the scan never registered (a refusal or a declined start).
        IDisposable? hold = null;
        try
        {
            // A request parked in the queue can be promoted long after it was accepted, so the
            // download state is read again here rather than only at the route. Thrown rather than
            // returned as null: the queue reads a null start as transient and parks the caller
            // again, while a throw ends the waiting row as skipped for a download, which the
            // schedule holds on a waiting card until downloads end.
            if (_cacheScanGate.CheckDownloadRefusal() is { } downloadRefusal)
            {
                throw downloadRefusal;
            }

            var result = await GetCacheSizeAsync(
                force: true,
                cancellationToken: CancellationToken.None,
                onScanStarted: id =>
                {
                    operationId = id;
                    hold = _conflictChecker.HoldRun(OperationType.CacheSizeScan, [ConflictScope.Bulk()], () => id);
                    started.TrySetResult(id);
                },
                notice: notice);

            // A last-moment conflict can still make the start path decline after the queue's
            // eligibility check. Returning null lets the wait list end the waiting card
            // as a failed promotion instead of leaving a ghost operation behind.
            started.TrySetResult(null);

            if (operationId.HasValue && result is { IsCached: false })
            {
                // GetCacheSizeAsync persists the fresh result before returning. This separate event
                // tells cache-data consumers it is now safe to fetch without racing the final save.
                await _notifications.NotifyAllAsync(
                    SignalREvents.CacheScanComplete,
                    new CacheScanComplete(Success: true));
            }
        }
        catch (Exception ex)
        {
            if (!started.TrySetException(ex))
            {
                // The operation already started, so no request/queue caller remains to observe a
                // later cache-persistence or notification failure.
                _logger.LogError(ex, "Background cache size scan failed after operation {OperationId} started", operationId);
            }
        }
        finally
        {
            hold?.Dispose();
        }
    }

    /// <summary>
    /// Returns a cache size result, using the persisted server-side cache for ordinary reads.
    /// The full all-datasources scan runs only when <paramref name="force"/> is true. This keeps
    /// cache-size changes and page reads from launching a full-disk walk outside the operation queue; automatic
    /// refreshes belong exclusively to <see cref="CacheSizeScanScheduledService"/>.
    /// </summary>
    public async Task<CacheSizeResponse?> GetCacheSizeAsync(
        bool force = false,
        Action<Guid>? onScanStarted = null,
        RunNotice? notice = null,
        CancellationToken cancellationToken = default)
    {
        // A normal read must stay cheap and must not wait behind a minutes-long active scan.
        // The existing persisted result remains valid as a historical snapshot; callers can
        // inspect ScanStale separately and the configured schedule refreshes the baseline.
        if (!force)
        {
            await LoadCachedScanAsync(cancellationToken);
            var cachedResult = BuildStaleResult();
            if (cachedResult == null)
            {
                _logger.LogDebug("No cached cache-size scan is available; waiting for a scheduled or manual refresh");
            }
            return cachedResult;
        }

        var allCachePaths = SelectFullScanCachePaths(
            _datasourceService.GetDatasources(),
            _pathResolver.GetCacheDirectory(),
            _datasourceService.Origin);

        if (allCachePaths.Count == 0)
        {
            _logger.LogWarning("Cache size scan skipped because no datasource is enabled");
            // Only the scan start through the operation queue reaches this branch with force set; a refusal fails the run at
            // once instead of parking it as busy.
            throw new ValidationException("No datasource is enabled")
            {
                StageKey = "management.datasources.noActiveDatasources"
            };
        }

        await _scanCacheLock.WaitAsync(cancellationToken);
        try
        {
            // A forced scan is either a manual refresh through the operation queue or the scheduled service.
            _logger.LogInformation("Force rescan requested - running fresh cache size scan");
            CacheSizeResponse? freshResult = await RunFullScanAsync(allCachePaths, cancellationToken, onScanStarted, notice);
            if (freshResult != null)
            {
                Dictionary<string, long>? usedCacheSizeByMount = OperatingSystemDetector.IsWindows
                    ? null
                    : GetCacheMountUsage(allCachePaths);
                long usedCacheSizeAtScan;
                if (usedCacheSizeByMount is { Count: > 0 })
                {
                    usedCacheSizeAtScan = usedCacheSizeByMount.Values.Sum();
                }
                else
                {
                    try
                    {
                        CacheInfo current = await GetCacheInfoAsync();
                        // Used space without one disk is no baseline; 0 makes the scan read as outdated.
                        usedCacheSizeAtScan = current.DatasourcesNotAnswering.Count > 0 ? 0 : current.UsedCacheSize;
                    }
                    catch (ServiceUnavailableException ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Cache mount did not answer after cache size scan finished; saving scan with used space 0 so it reads as outdated");
                        usedCacheSizeAtScan = 0;
                    }
                }
                await SaveCachedScanAsync(
                    freshResult,
                    usedCacheSizeAtScan,
                    usedCacheSizeByMount);
                freshResult.IsCached = false;
                ApplyMeasuredClearRates(freshResult);
                return freshResult;
            }
            // Canceled/failed force scan: fall back to the last good result (stale is
            // fine) so the dashboard keeps showing data instead of erroring. The scan's own token is
            // already canceled on this path, so the read of the last good result does not take it.
            await LoadCachedScanAsync(CancellationToken.None);
            return BuildStaleResult();
        }
        finally
        {
            _scanCacheLock.Release();
        }
    }

    /// <summary>
    /// Returns the last persisted cache scan as a stale (IsCached=true) result without
    /// triggering a scan, or null if none has ever been persisted. Used by the controller as
    /// the fallback when a fresh <see cref="GetCacheSizeAsync"/> call returns null and no scan
    /// is currently active - a previous result beats a 500.
    /// </summary>
    public async Task<CacheSizeResponse?> GetStaleCachedSizeResultAsync(CancellationToken cancellationToken = default)
    {
        await LoadCachedScanAsync(cancellationToken);
        return BuildStaleResult();
    }

    /// <summary>
    /// Returns the last good cached scan as a stale (IsCached=true) response, or null when no
    /// cached scan exists. Used when a fresh scan was canceled or failed so dashboards keep
    /// showing the previous scan's data + timestamp (graceful staleness) instead of an error.
    /// Cancellation never deletes the cached scan file; only Clear all deletes it.
    /// </summary>
    private CacheSizeResponse? BuildStaleResult()
    {
        // Read once: an invalidation can clear the field between two reads.
        var cached = _cachedCacheScan;
        if (cached == null)
        {
            return null;
        }

        // Return a copy: IsCached belongs to this response, not to the shared persisted object.
        var cachedResult = CopyCacheSizeResponse(cached.ScanResult, isCached: true);
        SyncScanTimestamp(cachedResult, cached.ScannedAtUtc);
        ApplyMeasuredClearRates(cachedResult);
        return cachedResult;
    }

}
