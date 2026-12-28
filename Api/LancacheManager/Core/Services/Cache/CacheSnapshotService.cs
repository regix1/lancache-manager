// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using static LancacheManager.Infrastructure.Utilities.FormattingUtils;

namespace LancacheManager.Core.Services;

/// <summary>
/// Background service that periodically records cache size snapshots.
/// This enables showing historical used space data for past time periods.
/// </summary>
public class CacheSnapshotService : ScopedScheduledBackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly CacheManagementService _cacheService;
    private readonly StateService _stateService;
    private readonly ISignalRNotificationService _notifications;
    private readonly IUnifiedOperationTracker _operationTracker;

    private const string StageBase = "signalr.scheduledRun.cacheSnapshot";
    private static readonly ScheduledRunEventNames _eventNames = new(
        SignalREvents.CacheSnapshotStarted,
        SignalREvents.CacheSnapshotProgress,
        SignalREvents.CacheSnapshotComplete);

    // Default: record snapshot every hour
    private readonly TimeSpan _snapshotInterval;

    // Keep snapshots for 90 days by default
    private readonly int _retentionDays;

    private int _snapshotCount;

    protected override string ServiceName => "CacheSnapshotService";
    protected override TimeSpan StartupDelay => TimeSpan.Zero; // Run immediately
    protected override TimeSpan Interval => _snapshotInterval;
    public override bool DefaultRunOnStartup => false;
    protected override TimeSpan ErrorRetryDelay => TimeSpan.FromMinutes(5);
    protected override bool SupportsNotifications => true;

    // Routine background chore: scheduled runs stay quiet by default; manually triggered runs
    // still notify.
    protected override NotificationMode DefaultNotificationMode => NotificationMode.Manual;

    public override string ServiceKey => "cacheSnapshot";

    public CacheSnapshotService(
        IServiceProvider serviceProvider,
        IServiceScopeFactory scopeFactory,
        CacheManagementService cacheService,
        StateService stateService,
        ILogger<CacheSnapshotService> logger,
        IConfiguration configuration,
        ISignalRNotificationService notifications,
        IUnifiedOperationTracker operationTracker)
        : base(serviceProvider, logger, configuration)
    {
        _scopeFactory = scopeFactory;
        _cacheService = cacheService;
        _stateService = stateService;
        _notifications = notifications;
        _operationTracker = operationTracker;

        _snapshotInterval = TimeSpan.FromMinutes(
            configuration.GetValue<int>("CacheSnapshots:IntervalMinutes", 60));
        _retentionDays = configuration.GetValue<int>("CacheSnapshots:RetentionDays", 90);

        _logger.LogInformation("Cache snapshot service initialized. Interval: {Interval}, Retention: {Retention} days",
            _snapshotInterval, _retentionDays);

        LoadStateOverrides(stateService);
    }

    protected override async Task OnStartupAsync(CancellationToken cancellationToken)
    {
        // Wait for setup to complete so datasources and database are configured
        await _stateService.WaitForSetupCompletedAsync(cancellationToken);

        // Take an initial snapshot at startup
        await RecordSnapshotAsync(cancellationToken);

        // GetCacheInfoAsync above loads any persisted cache-size scan into memory. It deliberately
        // does not start a fresh full-disk walk; automatic scans belong to the dedicated schedule.
    }

    protected override async Task ExecuteWorkAsync(
        IServiceProvider scopedServices,
        CancellationToken cancellationToken)
    {
        await RecordSnapshotAsync(cancellationToken);
        _snapshotCount++;

        // Cleanup old snapshots periodically (every 24 intervals)
        if (_snapshotCount % 24 == 0)
        {
            await CleanupOldSnapshotsAsync();
        }
    }

    private async Task RecordSnapshotAsync(CancellationToken cancellationToken)
    {
        var cacheInfo = await _cacheService.GetCacheInfoAsync();

        // Skip if no valid data (e.g., on Windows development) or while a cache disk is missing or does not answer: a point
        // without that disk would show as a drop for as long as the history is kept. An automatic run returns
        // before starting so a run with nothing to record never surfaces a card, and a Run Now reports itself
        // skipped below so the click is answered.
        bool diskNotAnswering = cacheInfo.DatasourcesNotAnswering.Count > 0;
        bool nothingToRecord = diskNotAnswering
            || (cacheInfo.TotalCacheSize == 0 && cacheInfo.UsedCacheSize == 0);
        if (nothingToRecord)
        {
            _logger.LogDebug(
                "Skipping cache snapshot - no complete cache info available ({Count} disk(s) missing or not answering)",
                cacheInfo.DatasourcesNotAnswering.Count);
            if (CurrentRunNotice.Trigger != RunTrigger.Manual) return;
        }

        await using var reporter = new ScheduledRunReporter(
            _notifications,
            _operationTracker,
            ServiceKey,
            OperationType.CacheSnapshot,
            _eventNames,
            $"{StageBase}.complete",
            CurrentRunNotice,
            cancellationToken);

        await reporter.StartAsync($"{StageBase}.starting");
        if (nothingToRecord)
        {
            // The reason is the run's error too, so its row keeps it after the live event is gone.
            string reason = diskNotAnswering
                ? $"{StageBase}.diskNotAnswering"
                : ScheduledRunReporter.NothingToDoStageKey;
            await reporter.CompleteAsync(success: true, error: reason, stageKey: reason, skipped: true);
            return;
        }

        // Writing one snapshot row is a single atomic action, so progress is stepped.
        await reporter.ReportAsync(50, $"{StageBase}.running");

        using var scopedDb = _scopeFactory.CreateScopedDbContext();

        var snapshot = new CacheSnapshot
        {
            TimestampUtc = DateTime.UtcNow,
            UsedCacheSize = cacheInfo.UsedCacheSize,
            TotalCacheSize = cacheInfo.TotalCacheSize
        };

        reporter.Token.ThrowIfCancellationRequested();
        scopedDb.DbContext.CacheSnapshots.Add(snapshot);
        await scopedDb.DbContext.SaveChangesAsync(reporter.Token);

        _logger.LogDebug("Recorded cache snapshot: {UsedSize} / {TotalSize}",
            FormatBytes(cacheInfo.UsedCacheSize), FormatBytes(cacheInfo.TotalCacheSize));

        await reporter.CompleteAsync(success: true);
    }

    private async Task CleanupOldSnapshotsAsync()
    {
        try
        {
            using var scopedDb = _scopeFactory.CreateScopedDbContext();

            var cutoffDate = DateTime.UtcNow.AddDays(-_retentionDays);

            var deletedCount = await scopedDb.DbContext.CacheSnapshots
                .Where(s => s.TimestampUtc < cutoffDate)
                .ExecuteDeleteAsync();

            if (deletedCount > 0)
            {
                _logger.LogInformation("Cleaned up {Count} old cache snapshots (older than {Days} days)",
                    deletedCount, _retentionDays);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to cleanup old cache snapshots");
        }
    }

    /// <summary>
    /// Get the average cache size during a time range.
    /// </summary>
    public async Task<CacheSnapshotSummary?> GetSnapshotSummaryAsync(DateTime startUtc, DateTime endUtc, CancellationToken cancellationToken = default)
    {
        using var scopedDb = _scopeFactory.CreateScopedDbContext();

        var snapshots = await scopedDb.DbContext.CacheSnapshots
            .AsNoTracking()
            .Where(s => s.TimestampUtc >= startUtc && s.TimestampUtc <= endUtc)
            .OrderBy(s => s.TimestampUtc)
            .ToListAsync(cancellationToken);

        if (snapshots.Count == 0)
        {
            // Try to get the most recent snapshot before the start time
            var fallbackSnapshot = await scopedDb.DbContext.CacheSnapshots
                .AsNoTracking()
                .Where(s => s.TimestampUtc < startUtc)
                .OrderByDescending(s => s.TimestampUtc)
                .FirstOrDefaultAsync(cancellationToken);

            if (fallbackSnapshot != null)
            {
                return new CacheSnapshotSummary
                {
                    StartUsedSize = fallbackSnapshot.UsedCacheSize,
                    EndUsedSize = fallbackSnapshot.UsedCacheSize,
                    AverageUsedSize = fallbackSnapshot.UsedCacheSize,
                    TotalCacheSize = fallbackSnapshot.TotalCacheSize,
                    SnapshotCount = 1,
                    IsEstimate = true
                };
            }

            return null;
        }

        var firstSnapshot = snapshots.First();
        var lastSnapshot = snapshots.Last();
        var avgUsedSize = (long)snapshots.Average(s => s.UsedCacheSize);
        var totalSize = lastSnapshot.TotalCacheSize;

        return new CacheSnapshotSummary
        {
            StartUsedSize = firstSnapshot.UsedCacheSize,
            EndUsedSize = lastSnapshot.UsedCacheSize,
            AverageUsedSize = avgUsedSize,
            TotalCacheSize = totalSize,
            SnapshotCount = snapshots.Count,
            IsEstimate = snapshots.Count < 2
        };
    }

}
