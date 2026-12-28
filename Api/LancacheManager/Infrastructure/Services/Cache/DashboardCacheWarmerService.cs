// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Models;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Warms the IMemoryCache entry behind <c>/api/dashboard/batch</c> on startup and at a periodic
/// interval thereafter. Without this, the FIRST user request after a server restart would run
/// nine parallel DB queries against a cold connection pool - often 10s+ or a gateway timeout on
/// resource-constrained hosts. Running the compute in the background decouples user latency
/// from the pool warm-up.
/// </summary>
public class DashboardCacheWarmerService : ScheduledBackgroundService
{
    private readonly IDashboardBatchService _batchService;
    private readonly ISignalRNotificationService _notifications;
    private readonly IUnifiedOperationTracker _operationTracker;

    private const string StageBase = "signalr.scheduledRun.dashboardCacheWarmer";
    private static readonly ScheduledRunEventNames _eventNames = new(
        SignalREvents.DashboardCacheWarmerStarted,
        SignalREvents.DashboardCacheWarmerProgress,
        SignalREvents.DashboardCacheWarmerComplete);

    public override string ServiceKey => "dashboardCacheWarmer";
    public override bool DefaultRunOnStartup => true;
    protected override bool SupportsNotifications => true;

    // Routine background chore: it draws nothing by default, and the user can pick another mode
    // on the Schedules page.
    protected override NotificationMode DefaultNotificationMode => NotificationMode.Hidden;

    protected override string ServiceName => "DashboardCacheWarmer";
    protected override TimeSpan StartupDelay => TimeSpan.FromSeconds(5);
    protected override TimeSpan Interval => DashboardBatchService.LiveCacheWindow;

    public DashboardCacheWarmerService(
        IDashboardBatchService batchService,
        IStateService stateService,
        IConfiguration configuration,
        ILogger<DashboardCacheWarmerService> logger,
        ISignalRNotificationService notifications,
        IUnifiedOperationTracker operationTracker)
        : base(logger, configuration)
    {
        _batchService = batchService;
        _notifications = notifications;
        _operationTracker = operationTracker;
        LoadStateOverrides(stateService);
    }

    protected override Task OnStartupAsync(CancellationToken cancellationToken)
        => WarmAsync(cancellationToken);

    protected override Task ExecuteWorkAsync(CancellationToken cancellationToken)
        => WarmAsync(cancellationToken);

    private async Task WarmAsync(CancellationToken cancellationToken)
    {
        await using var reporter = new ScheduledRunReporter(
            _notifications,
            _operationTracker,
            ServiceKey,
            OperationType.DashboardCacheWarmer,
            _eventNames,
            $"{StageBase}.complete",
            CurrentRunNotice,
            cancellationToken);

        await reporter.StartAsync($"{StageBase}.starting");

        // Warming the dashboard batch is a single opaque compute, so progress is stepped rather than
        // per-key: announce the warm, run it, then complete at 100.
        await reporter.ReportAsync(25, $"{StageBase}.running");

        var started = DateTime.UtcNow;
        // The reader's zone is part of the batch cache key, so a warm with no zone writes an entry
        // no browser ever asks for. This is the same id /api/system/config reports, which is what a
        // reader on the default server clock sends back.
        var serverZone = ServerTimeZone.IanaId(_configuration);
        var response = await _batchService.GetBatchAsync(null, null, null, serverZone, includeClientHostnames: true, includeClientNicknames: true, reporter.Token);
        if (DashboardBatchService.HasFailedSection(response))
        {
            // A response with failed sections is never cached, so this warm left the first
            // user request on the cold path; give transient DB contention one chance to
            // clear and warm again.
            _logger.LogWarning("Dashboard batch warm produced failed sections; retrying once");
            await Task.Delay(TimeSpan.FromSeconds(5), reporter.Token);
            response = await _batchService.GetBatchAsync(null, null, null, serverZone, includeClientHostnames: true, includeClientNicknames: true, reporter.Token);
        }
        var elapsed = DateTime.UtcNow - started;

        var warmedFully = !DashboardBatchService.HasFailedSection(response);
        if (warmedFully)
        {
            _logger.LogInformation(
                "Dashboard batch cache warmed (live view, no event filter) in {ElapsedMs} ms",
                (long)elapsed.TotalMilliseconds);
            await reporter.CompleteAsync(success: true);
        }
        else
        {
            _logger.LogWarning(
                "Dashboard batch warm still has failed sections after retry; cache stays cold");
            // The run ends on the generic failed key; the line above names why.
            await reporter.CompleteAsync(success: warmedFully);
        }
    }
}
