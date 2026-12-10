using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Core.Services;

/// <summary>
/// Background service that periodically checks directory permissions and broadcasts
/// changes via SignalR. This enables the frontend to auto-update when permissions
/// are restored (e.g., after Docker volume remount or PUID/PGID fix).
/// </summary>
public class DirectoryPermissionMonitorService : ScheduledBackgroundService
{
    private readonly IPathResolver _pathResolver;
    private readonly DatasourceService _datasourceService;
    private readonly ISignalRNotificationService _signalRNotificationService;
    private readonly IStateService _stateService;

    // Last known write access per datasource. A move between two causes that both refuse writes is a change too.
    private readonly Dictionary<string, (DirectoryWriteAccess CacheAccess, DirectoryWriteAccess LogsAccess)> _lastKnownState = new();

    protected override string ServiceName => "DirectoryPermissionMonitor";
    protected override TimeSpan Interval => TimeSpan.FromSeconds(30);
    protected override TimeSpan StartupDelay => TimeSpan.Zero;
    public override bool DefaultRunOnStartup => true;

    public DirectoryPermissionMonitorService(
        ILogger<DirectoryPermissionMonitorService> logger,
        IConfiguration configuration,
        IPathResolver pathResolver,
        DatasourceService datasourceService,
        ISignalRNotificationService signalRNotificationService,
        IStateService stateService)
        : base(logger, configuration)
    {
        _pathResolver = pathResolver;
        _datasourceService = datasourceService;
        _signalRNotificationService = signalRNotificationService;
        _stateService = stateService;
    }

    protected override async Task OnStartupAsync(CancellationToken stoppingToken)
    {
        // Wait for setup to complete so datasource paths are configured
        await _stateService.WaitForSetupCompletedAsync(stoppingToken);

        // Initialize last known state from current permissions
        var datasources = _datasourceService.GetDatasources();
        foreach (var ds in datasources)
        {
            var cacheAccess = PathResolverBase.ProbeWriteAccess(_pathResolver, ds.CachePath);
            var logsAccess = await LogMount.AskAsync(
                () => PathResolverBase.ProbeWriteAccess(_pathResolver, ds.LogPath), ds.LogPath, stoppingToken);

            _lastKnownState[ds.Name] = (CacheAccess: cacheAccess, LogsAccess: logsAccess);

            // Surface a not-writable directory once at startup with an accurate reason. This is a
            // single message per datasource per boot, not the per-poll spam it replaces.
            if (cacheAccess != DirectoryWriteAccess.Writable)
            {
                _logger.LogWarning(
                    "Datasource '{Name}': cache directory is not writable at {Path}. {Reason}",
                    ds.Name, ds.CachePath, DescribeDenial(cacheAccess));
            }

            if (logsAccess != DirectoryWriteAccess.Writable)
            {
                _logger.LogWarning(
                    "Datasource '{Name}': logs directory is not writable at {Path}. {Reason}",
                    ds.Name, ds.LogPath, DescribeDenial(logsAccess));
            }
        }

        _logger.LogInformation("DirectoryPermissionMonitor initialized with {Count} datasource(s)", datasources.Count);
        await Task.CompletedTask;
    }

    protected override async Task ExecuteWorkAsync(CancellationToken stoppingToken)
    {
        var datasources = _datasourceService.GetDatasources();
        var hasChanges = false;
        // Kept only once the refresh and the push below have run: a log mount that stops answering partway
        // leaves the last answered state, so the next run still sees the change.
        var currentState = new Dictionary<string, (DirectoryWriteAccess CacheAccess, DirectoryWriteAccess LogsAccess)>();

        foreach (var ds in datasources)
        {
            var cacheAccess = PathResolverBase.ProbeWriteAccess(_pathResolver, ds.CachePath);
            var logsAccess = await LogMount.AskAsync(
                () => PathResolverBase.ProbeWriteAccess(_pathResolver, ds.LogPath), ds.LogPath, stoppingToken);

            if (_lastKnownState.TryGetValue(ds.Name, out var lastState))
            {
                if (lastState.CacheAccess != cacheAccess || lastState.LogsAccess != logsAccess)
                {
                    hasChanges = true;

                    // Log once per change per directory. Unchanged state is throttled: nothing is logged here on a
                    // poll where neither folder's access moved.
                    LogWriteAccessTransition(ds.Name, "cache", ds.CachePath, lastState.CacheAccess, cacheAccess);
                    LogWriteAccessTransition(ds.Name, "logs", ds.LogPath, lastState.LogsAccess, logsAccess);
                }
            }
            else
            {
                // New datasource not previously tracked
                hasChanges = true;
            }

            currentState[ds.Name] = (CacheAccess: cacheAccess, LogsAccess: logsAccess);
        }

        if (hasChanges)
        {
            // Update cached permission flags on DatasourceService
            await LogMount.AskAsync(() =>
            {
                _datasourceService.RefreshPermissions();
                return true;
            }, string.Join(", ", datasources.Select(source => source.LogPath)), stoppingToken);

            // Broadcast permission change to all connected clients. Guests receive it too, so it carries no
            // writability: each account holder's page reloads the details from GET /api/system/permissions.
            await _signalRNotificationService.NotifyAllAsync(
                SignalREvents.DirectoryPermissionsChanged,
                new { timestamp = DateTime.UtcNow });
        }

        foreach (var (name, state) in currentState)
        {
            _lastKnownState[name] = state;
        }
    }

    /// <summary>
    /// Emits a single message when a directory's write access changes. A loss of write access, or a move to another
    /// cause that also refuses writes, is a warning that names the cause; a recovery is informational.
    /// </summary>
    private void LogWriteAccessTransition(string datasourceName, string directoryKind, string path, DirectoryWriteAccess previous, DirectoryWriteAccess current)
    {
        if (previous == current)
        {
            return;
        }

        if (current == DirectoryWriteAccess.Writable)
        {
            _logger.LogInformation(
                "Datasource '{Name}': {Kind} write access restored at {Path}.",
                datasourceName, directoryKind, path);
            return;
        }

        _logger.LogWarning(
            "Datasource '{Name}': {Kind} is no longer writable at {Path}. {Reason}",
            datasourceName, directoryKind, path, DescribeDenial(current));
    }

    /// <summary>
    /// Human-readable reason for a write denial, distinguishing a deliberately read-only mount from an
    /// ownership/mode denial so the message does not blame PUID/PGID when the mount is read-only by design.
    /// </summary>
    private static string DescribeDenial(DirectoryWriteAccess access) => access switch
    {
        DirectoryWriteAccess.ReadOnlyMount =>
            "The path is mounted read-only, so writes are disabled by design. No ownership change is needed.",
        DirectoryWriteAccess.OwnershipOrModeDenied =>
            "Write access is denied by ownership or file mode, commonly a PUID/PGID mismatch. Match the container's ownership to the lancache files.",
        DirectoryWriteAccess.DiskFull =>
            "The disk or the quota has no space left. Free some space; no ownership change is needed.",
        DirectoryWriteAccess.DirectoryMissing =>
            "The directory no longer exists.",
        _ =>
            "Write access could not be determined."
    };
}
