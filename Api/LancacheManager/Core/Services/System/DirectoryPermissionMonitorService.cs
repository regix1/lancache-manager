// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;

namespace LancacheManager.Core.Services;

/// <summary>
/// Background service that periodically checks directory permissions and broadcasts
/// changes via SignalR. This enables the frontend to auto-update when permissions
/// are restored (e.g., after Docker volume remount or PUID/PGID fix).
/// </summary>
public class DirectoryPermissionMonitorService : ScheduledBackgroundService
{
    private readonly DatasourceService _datasourceService;
    private readonly ISignalRNotificationService _signalRNotificationService;
    private readonly IStateService _stateService;

    // Last known write access per datasource folder. A move between two causes that both refuse writes is a change too.
    private readonly Dictionary<string, (DirectoryWriteAccess? CacheAccess, DirectoryWriteAccess? LogsAccess)> _lastKnownState = new();
    private long _lastStallTransitionCount;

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
        _ = pathResolver;
        _datasourceService = datasourceService;
        _signalRNotificationService = signalRNotificationService;
        _stateService = stateService;
    }

    protected override async Task OnStartupAsync(CancellationToken cancellationToken)
    {
        // Wait for setup to complete so datasource paths are configured
        await _stateService.WaitForSetupCompletedAsync(cancellationToken);

        // Initialize last known state from current permissions
        IReadOnlyList<ResolvedDatasource> datasources = _datasourceService.GetDatasources();
        (ResolvedDatasource Datasource, DirectoryWriteAccess? CacheAccess, long CacheSequence, DirectoryWriteAccess? LogsAccess, long LogsSequence, ServiceUnavailableException? StallError)[] probed =
            await Task.WhenAll(datasources.Select(ds => _datasourceService.ProbeDatasourceAccessAsync(ds, cancellationToken)));
        ServiceUnavailableException? stallError = null;
        foreach ((ResolvedDatasource ds, DirectoryWriteAccess? cacheAccess, long cacheSequence, DirectoryWriteAccess? logsAccess, long logsSequence, ServiceUnavailableException? dsStallError) in probed)
        {
            stallError ??= dsStallError;
            (DirectoryWriteAccess? currentCache, DirectoryWriteAccess? currentLogs) =
                _datasourceService.CommitWriteAccess(ds, cacheAccess, cacheSequence, logsAccess, logsSequence);
            string datasourceKey = ds.Name;
            if (currentCache.HasValue || currentLogs.HasValue)
            {
                _lastKnownState[datasourceKey] = (CacheAccess: currentCache, LogsAccess: currentLogs);
            }

            // Surface a not-writable directory once at startup with an accurate reason. This is a
            // single message per datasource per boot, not the per-poll spam it replaces.
            if (currentCache.HasValue && currentCache.Value != DirectoryWriteAccess.Writable)
            {
                _logger.LogWarning(
                    "Datasource '{Name}': cache directory is not writable at {Path}. {Reason}",
                    ds.Name, ds.CachePath, DescribeDenial(currentCache.Value));
            }

            if (currentLogs.HasValue && currentLogs.Value != DirectoryWriteAccess.Writable)
            {
                _logger.LogWarning(
                    "Datasource '{Name}': logs directory is not writable at {Path}. {Reason}",
                    ds.Name, ds.LogPath, DescribeDenial(currentLogs.Value));
            }
        }

        if (stallError is not null)
        {
            throw stallError;
        }

        _logger.LogInformation("DirectoryPermissionMonitor initialized with {Count} datasource(s)", datasources.Count);
        await Task.CompletedTask;
    }

    protected override async Task ExecuteWorkAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<ResolvedDatasource> datasources = _datasourceService.GetDatasources();
        bool anyChanged = false;
        ServiceUnavailableException? stallError = null;

        (ResolvedDatasource Datasource, DirectoryWriteAccess? CacheAccess, long CacheSequence, DirectoryWriteAccess? LogsAccess, long LogsSequence, ServiceUnavailableException? StallError)[] probed =
            await Task.WhenAll(datasources.Select(ds => _datasourceService.ProbeDatasourceAccessAsync(ds, cancellationToken)));
        foreach ((ResolvedDatasource ds, DirectoryWriteAccess? cacheAccess, long cacheSequence, DirectoryWriteAccess? logsAccess, long logsSequence, ServiceUnavailableException? dsStallError) in probed)
        {
            stallError ??= dsStallError;
            if (!cacheAccess.HasValue && !logsAccess.HasValue)
            {
                continue;
            }

            (DirectoryWriteAccess? currentCache, DirectoryWriteAccess? currentLogs) =
                _datasourceService.CommitWriteAccess(ds, cacheAccess, cacheSequence, logsAccess, logsSequence);

            string datasourceKey = ds.Name;
            _lastKnownState.TryGetValue(datasourceKey, out (DirectoryWriteAccess? CacheAccess, DirectoryWriteAccess? LogsAccess) lastState);

            if (currentCache.HasValue && lastState.CacheAccess != currentCache.Value)
            {
                anyChanged = true;

                // Log once per change per directory. Unchanged state is throttled: nothing is logged here on a
                // poll where neither folder's access moved.
                if (lastState.CacheAccess.HasValue)
                {
                    LogWriteAccessTransition(ds.Name, "cache", ds.CachePath, lastState.CacheAccess.Value, currentCache.Value);
                }
            }

            if (currentLogs.HasValue && lastState.LogsAccess != currentLogs.Value)
            {
                anyChanged = true;
                if (lastState.LogsAccess.HasValue)
                {
                    LogWriteAccessTransition(ds.Name, "logs", ds.LogPath, lastState.LogsAccess.Value, currentLogs.Value);
                }
            }

            _lastKnownState[datasourceKey] = (currentCache ?? lastState.CacheAccess, currentLogs ?? lastState.LogsAccess);
        }

        long stallTransitions = LogMount.StallTransitionCount;
        if (anyChanged || stallTransitions != _lastStallTransitionCount)
        {
            // Broadcast permission change to all connected clients. Guests receive it too, so it carries no
            // writability: each account holder's page reloads the details from GET /api/system/permissions.
            await _signalRNotificationService.NotifyAllAsync(
                SignalREvents.DirectoryPermissionsChanged,
                new { timestamp = DateTime.UtcNow });
        }

        _lastStallTransitionCount = stallTransitions;

        if (stallError is not null)
        {
            throw stallError;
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
