// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using Microsoft.AspNetCore.SignalR;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Centralized service for sending SignalR notifications to clients.
/// Provides error handling and logging for all SignalR communications.
/// Broadcasts go to the DownloadHub; the prefill daemon hubs only receive sends to one connection.
/// </summary>
public class SignalRNotificationService : ISignalRNotificationService
{
    private readonly IHubContext<DownloadHub> _downloadHubContext;
    private readonly IHubContext<SteamDaemonHub> _steamHubContext;
    private readonly IHubContext<EpicPrefillDaemonHub> _epicHubContext;
    private readonly IHubContext<BattleNetDaemonHub> _battleNetHubContext;
    private readonly IHubContext<RiotDaemonHub> _riotHubContext;
    private readonly IHubContext<XboxPrefillDaemonHub> _xboxHubContext;
    private readonly ILogger<SignalRNotificationService> _logger;
    private readonly IServiceProvider _serviceProvider;

    public SignalRNotificationService(
        IHubContext<DownloadHub> downloadHubContext,
        IHubContext<SteamDaemonHub> steamHubContext,
        IHubContext<EpicPrefillDaemonHub> epicHubContext,
        IHubContext<BattleNetDaemonHub> battleNetHubContext,
        IHubContext<RiotDaemonHub> riotHubContext,
        IHubContext<XboxPrefillDaemonHub> xboxHubContext,
        ILogger<SignalRNotificationService> logger,
        IServiceProvider serviceProvider)
    {
        _downloadHubContext = downloadHubContext;
        _steamHubContext = steamHubContext;
        _epicHubContext = epicHubContext;
        _battleNetHubContext = battleNetHubContext;
        _riotHubContext = riotHubContext;
        _xboxHubContext = xboxHubContext;
        _logger = logger;
        _serviceProvider = serviceProvider;
    }

    // What every browser may hear, a guest's too: the settings, downloads, calendar and cache changes a guest's
    // own pages read again. An event that is on none of the lists here reaches account holders only, so a new
    // event is told to guests only when somebody puts it on a list.
    private static readonly HashSet<string> _everyoneEvents =
    [
        SignalREvents.AccountsChanged, SignalREvents.AllowedTimeFormatsChanged,
        SignalREvents.BattleNetGuestPrefillConfigChanged, SignalREvents.CacheRemovalModeChanged,
        SignalREvents.CacheScanBlockedChanged, SignalREvents.CacheSizeOutdated, SignalREvents.CacheSliceSizeChanged,
        SignalREvents.ClientGroupCreated, SignalREvents.ClientGroupDeleted, SignalREvents.ClientGroupsCleared,
        SignalREvents.ClientGroupUpdated, SignalREvents.ClientHostnamesChanged, SignalREvents.DatasourceCacheSizeChanged,
        SignalREvents.DefaultGuestPreferencesChanged, SignalREvents.DefaultGuestRefreshRateChanged,
        SignalREvents.DefaultGuestThemeChanged, SignalREvents.DirectoryPermissionsChanged,
        SignalREvents.DownloadHistoryChanged, SignalREvents.DownloadSpeedUpdate, SignalREvents.DownloadsRefresh,
        SignalREvents.EpicGuestPrefillConfigChanged, SignalREvents.EventCreated, SignalREvents.EventDeleted,
        SignalREvents.EventsCleared, SignalREvents.EventUpdated, SignalREvents.EvictionSettingsChanged,
        SignalREvents.GameImagesUpdated, SignalREvents.GuestDurationUpdated, SignalREvents.GuestModeLockChanged,
        SignalREvents.GuestPrefillConfigChanged, SignalREvents.GuestRefreshRateLockChanged,
        SignalREvents.NginxReopenAvailabilityChanged, SignalREvents.PrefillCacheChanged,
        SignalREvents.PrefillDefaultsChanged, SignalREvents.PrefillTrafficSettingChanged,
        SignalREvents.RiotGuestPrefillConfigChanged, SignalREvents.ServiceCountsChanged,
        SignalREvents.SignInConnectionsChanged, SignalREvents.SystemRefreshRateChanged, SignalREvents.ThemesChanged,
        SignalREvents.UserPreferencesReset, SignalREvents.XboxGuestPrefillConfigChanged
    ];

    // The state of the saved Steam, Epic and Xbox logins, which only an administrator may see.
    private static readonly HashSet<string> _gameLoginEvents =
    [
        SignalREvents.IntegrationLoginEnded, SignalREvents.SteamAutoLogout, SignalREvents.SteamSessionError,
        SignalREvents.XboxMappingAuthStateChanged
    ];

    // The completions a guest's dashboard and downloads list refetch on (SIGNALR_REFRESH_EVENTS in
    // Web/src/contexts/SignalRContext/types.ts) and the database reset progress its dashboard and sign-in
    // screen read. Account holders hear these events whole, a guest what ForGuest leaves of them.
    private static readonly HashSet<string> _guestEvents =
    [
        SignalREvents.LogProcessingComplete, SignalREvents.DepotMappingComplete, SignalREvents.LogRemovalComplete,
        SignalREvents.CorruptionRemovalComplete, SignalREvents.ServiceRemovalComplete, SignalREvents.GameDetectionComplete,
        SignalREvents.GameRemovalComplete, SignalREvents.CacheClearingComplete, SignalREvents.CacheScanComplete,
        SignalREvents.EvictionScanComplete, SignalREvents.EvictionRemovalComplete, SignalREvents.DatabaseResetProgress,
        SignalREvents.DownloadHistoryMergeComplete, SignalREvents.UnmappedFileRemovalComplete
    ];

    // The numbers and the name the texts of a database reset show (signalr.dbReset in
    // Web/src/i18n/locales/en.json). A guest gets no other value of its progress, so a new one reaches guests
    // only when somebody puts it here.
    private static readonly HashSet<string> _guestResetValues = ["count", "deleted", "total", "percent", "tableName"];

    // Both sends of a guest event start before the first await, so a later event cannot overtake either.
    private Task SendToAudienceAsync(string eventName, object? body)
    {
        IHubClients clients = _downloadHubContext.Clients;
        if (_everyoneEvents.Contains(eventName))
        {
            return clients.All.SendAsync(eventName, body);
        }

        if (_gameLoginEvents.Contains(eventName))
        {
            return clients.Group(DownloadHub.AdminRoleGroup).SendAsync(eventName, body);
        }

        Task accountHolders = clients.Group(DownloadHub.AdminGroup).SendAsync(eventName, body);
        return _guestEvents.Contains(eventName)
            ? Task.WhenAll(accountHolders, clients.Group(DownloadHub.GuestGroup).SendAsync(eventName, ForGuest(body)))
            : accountHolders;
    }

    // How a run ended, without the folders, names and error texts of its report. Never null: a guest's page
    // reads the ending from the event.
    private static object ForGuest(object? body) => body switch
    {
        DatabaseResetProgress progress => progress with
        {
            Message = null,
            Context = progress.Context
                .Where(entry => _guestResetValues.Contains(entry.Key))
                .ToDictionary(entry => entry.Key, entry => entry.Value)
        },
        IOperationComplete run => new { success = run.Success, status = run.Status, canceled = run.Canceled },
        _ => new { }
    };

    public async Task NotifyAllAsync(string eventName, object? data = null)
    {
        try
        {
            // Events that make the frontend refetch GET /api/dashboard/batch must first invalidate
            // the affected batch variants, or the refetch can receive a stale snapshot. This is the
            // single chokepoint for downloads, log-processing, detection, cache-clear, and eviction
            // completion emitters. Resolved lazily to avoid a constructor DI cycle
            // (IDashboardBatchService is a singleton).
            if (eventName == SignalREvents.GameDetectionComplete)
            {
                // A successful run re-anchors the games-on-disk freshness baseline BEFORE the
                // invalidation below, so the refetch this event triggers compares live usage
                // against the run that just finished. Failed/canceled runs keep the old
                // baseline: their summary still reflects the previous successful run.
                if (data is SignalRNotifications.GameDetectionComplete { Success: true, Canceled: false })
                {
                    await _serviceProvider.GetRequiredService<CacheManagementService>()
                        .CaptureDetectionUsageBaselineAsync();
                }

                _serviceProvider.GetRequiredService<IDashboardBatchService>().InvalidateDetectionCache();
            }
            else if (eventName == SignalREvents.CacheClearingComplete &&
                     data is SignalRNotifications.CacheClearComplete { Success: true, Canceled: false })
            {
                _serviceProvider.GetRequiredService<IDashboardBatchService>().InvalidateAllCache();
            }
            // Eviction scan/removal change detection projections and download/client totals across
            // every time range (same shape as a successful cache clear). A canceled or failed run may
            // have committed rows before it ended, so every ending invalidates before broadcast and the
            // forced frontend refetch cannot hit a still-valid stale batch. Rows its repair changes
            // later expire again with the repair's HistoryRefresh.
            else if (eventName == SignalREvents.EvictionScanComplete &&
                     data is EvictionScanComplete)
            {
                _serviceProvider.GetRequiredService<IDashboardBatchService>().InvalidateAllCache();
            }
            else if (eventName == SignalREvents.EvictionRemovalComplete)
            {
                _serviceProvider.GetRequiredService<IDashboardBatchService>().InvalidateAllCache();
            }
            // A group write changes how client stats rows are built - one summed row per nickname
            // versus one row per member address - so it restructures the table in every time range,
            // not just live. The live-only generation bump leaves historical batch keys unchanged,
            // which would hand the forced frontend refetch the identical stale entry.
            else if (eventName is SignalREvents.ClientGroupCreated or SignalREvents.ClientGroupUpdated
                     or SignalREvents.ClientGroupDeleted or SignalREvents.ClientGroupsCleared)
            {
                _serviceProvider.GetRequiredService<IDashboardBatchService>().InvalidateAllCache();
            }
            // Turning client hostnames on or off relabels every client-stats row, so it restructures
            // the table in every time range just as a group write does. A live-only generation bump
            // would leave historical batch keys untouched and hand the forced refetch the identical
            // stale entry.
            else if (eventName == SignalREvents.ClientHostnamesChanged)
            {
                _serviceProvider.GetRequiredService<IDashboardBatchService>().InvalidateAllCache();
            }
            // The prefill setting changes the totals, clients and sparklines in every time range,
            // so it expires every batch, as the hostname toggle does.
            else if (eventName == SignalREvents.PrefillTrafficSettingChanged)
            {
                _serviceProvider.GetRequiredService<IDashboardBatchService>().InvalidateAllCache();
            }
            // An event's dates decide which downloads it covers, and a cached batch is keyed by the
            // event's id, not its dates, so a date edit expires every range.
            else if (eventName == SignalREvents.EventUpdated)
            {
                _serviceProvider.GetRequiredService<IDashboardBatchService>().InvalidateAllCache();
            }
            // The reset's completed progress is sent after its commit, and a failure after the commit leaves
            // the rows deleted too. Batches built before it, on any range, still describe the deleted rows, and
            // a refetch that started mid-reset may already have cached one; moving both generations here makes
            // the refetch build from the committed state.
            else if (eventName == SignalREvents.DatabaseResetProgress &&
                     data is DatabaseResetProgress { Status: OperationStatus.Completed or OperationStatus.Failed })
            {
                _serviceProvider.GetRequiredService<IDashboardBatchService>().InvalidateAllCache();
            }
            // The one-time merge deleted rows every range may still hold in a cached batch.
            else if (eventName == SignalREvents.DownloadHistoryMergeComplete)
            {
                _serviceProvider.GetRequiredService<IDashboardBatchService>().InvalidateAllCache();
            }
            // A depot mapping renames downloads of any age, and a run can fail or be canceled after its names
            // were saved, so every ending expires every range.
            else if (eventName == SignalREvents.DepotMappingComplete)
            {
                _serviceProvider.GetRequiredService<IDashboardBatchService>().InvalidateAllCache();
            }
            // An import adds rows of any age, so every range's cached batch is missing some.
            else if (eventName == SignalREvents.LogProcessingComplete)
            {
                _serviceProvider.GetRequiredService<IDashboardBatchService>().InvalidateAllCache();
            }
            // A repair changes rows after its run's Complete event already expired the batches, and the
            // browser refetches every range when the repair ends. A reset, removal or rename of rows of any
            // age leaves every range's cached batch describing the old rows in the same way.
            else if (eventName == SignalREvents.DownloadsRefresh && data is SignalRNotifications.HistoryRefresh)
            {
                _serviceProvider.GetRequiredService<IDashboardBatchService>().InvalidateAllCache();
            }
            else if (eventName == SignalREvents.DownloadsRefresh)
            {
                _serviceProvider.GetRequiredService<IDashboardBatchService>().InvalidateLiveCache();
            }

            await SendToAudienceAsync(eventName, data);
            _logger.LogDebug("SignalR notification sent: {EventName}", eventName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send SignalR notification: {EventName}", eventName);
        }
    }

    public void NotifyAllFireAndForget(string eventName, object? data = null)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await SendToAudienceAsync(eventName, data);
                _logger.LogDebug("SignalR fire-and-forget notification sent: {EventName}", eventName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send SignalR fire-and-forget notification: {EventName}", eventName);
            }
        });
    }

    public Task NotifyOperationFailedAsync(string eventName, IOperationComplete failedEvent)
    {
        // Central visibility for every operation failure that reaches the notification registry.
        // LogWarning (not LogError): a surfaced, tolerated operation failure — the real exception,
        // where one exists, is logged at its origin. Routes through NotifyAllAsync so the send itself
        // is subject to the same swallow+log resilience as every other broadcast.
        _logger.LogWarning(
            "Operation failed broadcast: {EventName} (operationId={OperationId}): {Error}",
            eventName, failedEvent.OperationId, failedEvent.Error);

        return NotifyAllAsync(eventName, failedEvent);
    }

    // ===== Steam Prefill Hub Methods =====

    public Task SendToPrefillClientRawAsync(string connectionId, string eventName, object? data = null)
        => SendRawAsync(_steamHubContext.Clients, connectionId, eventName, data);

    // ===== Epic Prefill Hub Methods =====

    public Task SendToEpicPrefillClientRawAsync(string connectionId, string eventName, object? data = null)
        => SendRawAsync(_epicHubContext.Clients, connectionId, eventName, data);

    /// <summary>
    /// Shared per-client send that deliberately does NOT catch. The caller needs the failure to
    /// detect a dead connection and drop it from its subscription list, so the exception must reach it.
    /// </summary>
    private static async Task SendRawAsync(
        IHubClients hubClients,
        string connectionId,
        string eventName,
        object? data)
    {
        await hubClients.Client(connectionId).SendAsync(eventName, data);
    }

    // ===== Battle.net Prefill Hub Methods =====

    public Task SendToBattleNetPrefillClientRawAsync(string connectionId, string eventName, object? data = null)
        => SendRawAsync(_battleNetHubContext.Clients, connectionId, eventName, data);

    // ===== Riot Prefill Hub Methods =====

    public Task SendToRiotPrefillClientRawAsync(string connectionId, string eventName, object? data = null)
        => SendRawAsync(_riotHubContext.Clients, connectionId, eventName, data);

    // ===== Xbox Prefill Hub Methods =====

    public Task SendToXboxPrefillClientRawAsync(string connectionId, string eventName, object? data = null)
        => SendRawAsync(_xboxHubContext.Clients, connectionId, eventName, data);

    // ===== DownloadHub Group Methods =====

    public Task NotifyAdminAsync(string eventName, object? data = null)
        => NotifyGroupAsync(DownloadHub.AdminGroup, eventName, data);

    // Every send starts before the first await, as in SendToAudienceAsync.
    public Task NotifySessionAsync(string eventName, object? body, SessionAudience audience)
    {
        string adminGroup = audience.MainAdminOnly ? DownloadHub.MainAdminGroup : DownloadHub.AdminRoleGroup;
        Task admins = NotifyGroupAsync(adminGroup, eventName, body);
        if (audience.UserAccountId is null && !audience.OwnGroup)
        {
            return admins;
        }

        var sends = new List<Task>(3) { admins };
        if (audience.UserAccountId is Guid accountId)
        {
            sends.Add(NotifyGroupAsync(DownloadHub.AccountGroup(accountId), eventName, body));
        }
        if (audience.OwnGroup)
        {
            sends.Add(NotifyGroupAsync(DownloadHub.SessionGroup(audience.SessionId), eventName, body));
        }
        return Task.WhenAll(sends);
    }

    public Task NotifyGuestAsync(string eventName, object? data = null)
        => NotifyGroupAsync(DownloadHub.GuestGroup, eventName, data);

    public async Task NotifyGroupAsync(string groupName, string eventName, object? data = null)
    {
        try
        {
            await _downloadHubContext.Clients.Group(groupName).SendAsync(eventName, data);
            _logger.LogDebug("SignalR notification sent to group {GroupName}: {EventName}", groupName, eventName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send SignalR notification to group {GroupName}: {EventName}", groupName, eventName);
        }
    }
}
