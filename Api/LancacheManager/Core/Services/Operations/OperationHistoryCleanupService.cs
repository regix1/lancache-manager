// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Models;

namespace LancacheManager.Core.Services;

/// <summary>
/// Periodically removes completed and expired cache clearing operation records
/// that are older than 24 hours. This is a housekeeping service - actual cache
/// clearing is triggered manually from the Cache Management page.
/// </summary>
public class OperationHistoryCleanupService : ScheduledBackgroundService
{
    private readonly IStateService _stateService;
    private readonly ISignalRNotificationService _notifications;
    private readonly IUnifiedOperationTracker _operationTracker;

    private const string StageBase = "signalr.scheduledRun.operationHistoryCleanup";
    private static readonly ScheduledRunEventNames _eventNames = new(
        SignalREvents.OperationHistoryCleanupStarted,
        SignalREvents.OperationHistoryCleanupProgress,
        SignalREvents.OperationHistoryCleanupComplete);

    protected override string ServiceName => "OperationHistoryCleanupService";
    // Only prunes cache-clear records already older than 24h, so a sub-hourly cadence buys
    // nothing (and a "Every 5 minutes" entry in the Schedules list reads as alarming for what is
    // trivial housekeeping). Hourly is plenty to keep the list bounded.
    protected override TimeSpan Interval => TimeSpan.FromHours(1);
    public override bool DefaultRunOnStartup => false;
    public override string ServiceKey => "operationHistoryCleanup";
    protected override bool SupportsNotifications => true;

    // Routine background chore: it draws nothing by default, and the user can pick another mode
    // on the Schedules page.
    protected override NotificationMode DefaultNotificationMode => NotificationMode.Hidden;

    public OperationHistoryCleanupService(
        ILogger<OperationHistoryCleanupService> logger,
        IConfiguration configuration,
        IStateService stateService,
        ISignalRNotificationService notifications,
        IUnifiedOperationTracker operationTracker)
        : base(logger, configuration)
    {
        _stateService = stateService;
        _notifications = notifications;
        _operationTracker = operationTracker;
        LoadStateOverrides(stateService);
    }

    protected override Task OnStartupAsync(CancellationToken cancellationToken)
        => ExecuteWorkAsync(cancellationToken);

    protected override Task ExecuteWorkAsync(CancellationToken cancellationToken)
        => CleanupAsync(cancellationToken);

    private async Task CleanupAsync(CancellationToken cancellationToken)
    {
        var cutoff = DateTime.UtcNow.AddHours(-24);

        var stateOps = _stateService.GetCacheClearOperations().ToList();
        var toRemove = stateOps
            .Where(op => op.EndTime.HasValue && op.EndTime.Value < cutoff)
            .Select(op => op.Id)
            .ToList();

        // Nothing to remove: an automatic run returns before starting so no card surfaces, and a Run
        // Now reports itself skipped below so the click is answered.
        if (toRemove.Count == 0 && CurrentRunNotice.Trigger != RunTrigger.Manual)
        {
            return;
        }

        await using var reporter = new ScheduledRunReporter(
            _notifications,
            _operationTracker,
            ServiceKey,
            OperationType.OperationHistoryCleanup,
            _eventNames,
            $"{StageBase}.complete",
            CurrentRunNotice,
            cancellationToken);

        await reporter.StartAsync($"{StageBase}.starting", BuildContext(0, toRemove.Count));
        if (toRemove.Count == 0)
        {
            await reporter.CompleteAsync(success: true, stageKey: ScheduledRunReporter.NothingToDoStageKey, skipped: true);
            return;
        }

        var reportStep = Math.Max(1, toRemove.Count / 20);
        for (var i = 0; i < toRemove.Count; i++)
        {
            reporter.Token.ThrowIfCancellationRequested();
            _stateService.RemoveCacheClearOperation(toRemove[i]);

            var processed = i + 1;
            if (processed % reportStep == 0 || processed == toRemove.Count)
            {
                var percent = (double)processed / toRemove.Count * 100;
                await reporter.ReportAsync(percent, $"{StageBase}.running", BuildContext(processed, toRemove.Count));
            }
        }

        _logger.LogDebug("Cleaned up {Count} old cache clear operations from state", toRemove.Count);
        await reporter.CompleteAsync(success: true);
    }

    private static Dictionary<string, object?> BuildContext(int processed, int total) => new()
    {
        ["processed"] = processed,
        ["total"] = total
    };
}
