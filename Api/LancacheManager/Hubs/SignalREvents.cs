// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Hubs;

/// <summary>
/// Centralized SignalR event name constants.
/// Keep in sync with Web/src/contexts/SignalRContext/types.ts SIGNALR_EVENTS array.
/// </summary>
public static class SignalREvents
{
    // Client Groups
    public const string ClientGroupCreated = "ClientGroupCreated";
    public const string ClientGroupUpdated = "ClientGroupUpdated";
    public const string ClientGroupDeleted = "ClientGroupDeleted";
    public const string ClientGroupsCleared = "ClientGroupsCleared";

    // Client Hostnames
    public const string ClientHostnamesChanged = "ClientHostnamesChanged";

    // Prefill traffic separation turned on or off
    public const string PrefillTrafficSettingChanged = "PrefillTrafficSettingChanged";

    // Evicted display mode saved; carries the mode so every open page applies it
    public const string EvictionSettingsChanged = "EvictionSettingsChanged";

    // Events
    public const string EventCreated = "EventCreated";
    public const string EventUpdated = "EventUpdated";
    public const string EventDeleted = "EventDeleted";
    public const string EventsCleared = "EventsCleared";

    // Downloads
    public const string DownloadsRefresh = "DownloadsRefresh";
    // Sent once after a reset, removal or rename of rows of any age, so every range refetches;
    // DownloadsRefresh alone reaches only the live range.
    public const string DownloadHistoryChanged = "DownloadHistoryChanged";
    // Sent once when the one-time download-history merge finishes so every range refetches.
    public const string DownloadHistoryMergeComplete = "DownloadHistoryMergeComplete";
    /// <summary>
    /// The answer to "would a cache scan be refused right now" has changed. Carries no payload on
    /// purpose: the receiver re-reads GET /api/speeds/scan-blocked, so nothing about a hidden
    /// client rides on the event itself.
    /// </summary>
    public const string CacheScanBlockedChanged = "CacheScanBlockedChanged";
    public const string DownloadSpeedUpdate = "DownloadSpeedUpdate";

    // Sessions
    public const string UserSessionCreated = "UserSessionCreated";
    public const string UserSessionRevoked = "UserSessionRevoked";
    public const string UserSessionDeleted = "UserSessionDeleted";
    public const string UserSessionsCleared = "UserSessionsCleared";
    public const string SessionLastSeenUpdated = "SessionLastSeenUpdated";
    public const string GuestRefreshRateUpdated = "GuestRefreshRateUpdated";

    // Accounts
    /// <summary>
    /// Broadcast whenever an account row changes: created, renamed or given a new password, moved to
    /// another role, disabled or enabled, deleted, or every row wiped. One name for all of them
    /// because the accounts table reloads the whole list either way.
    /// </summary>
    public const string AccountsChanged = "AccountsChanged";

    // A sign-in connection was added, replaced or removed. Carries no payload: the receiver re-reads GET /api/auth/status.
    public const string SignInConnectionsChanged = "SignInConnectionsChanged";

    // User Preferences
    public const string UserPreferencesUpdated = "UserPreferencesUpdated";
    public const string UserPreferencesReset = "UserPreferencesReset";

    // Cache Operations
    public const string CorruptionDetectionStarted = "CorruptionDetectionStarted";
    public const string CorruptionDetectionProgress = "CorruptionDetectionProgress";
    public const string CorruptionDetectionComplete = "CorruptionDetectionComplete";
    public const string CorruptionRemovalStarted = "CorruptionRemovalStarted";
    public const string CorruptionRemovalProgress = "CorruptionRemovalProgress";
    public const string CorruptionRemovalComplete = "CorruptionRemovalComplete";
    // An admin deleted a saved corruption scan. Payload: { scanId }.
    public const string CorruptionScanDeleted = "CorruptionScanDeleted";
    public const string CacheClearingStarted = "CacheClearingStarted";
    public const string CacheClearingProgress = "CacheClearingProgress";
    public const string CacheClearingComplete = "CacheClearingComplete";
    public const string CacheScanComplete = "CacheScanComplete";
    public const string CacheSizeScanStarted = "CacheSizeScanStarted";
    public const string CacheSizeScanProgress = "CacheSizeScanProgress";
    public const string CacheSizeScanComplete = "CacheSizeScanComplete";
    public const string CacheSizeOutdated = "CacheSizeOutdated";
    public const string UnmappedFileRemovalComplete = "UnmappedFileRemovalComplete";

    /// <summary>
    /// Sent by the operation tracker to the admin group on every state change of a tracked run.
    /// Payload is one <c>OperationRun</c> row; revisions rise by exactly one in send order.
    /// </summary>
    public const string OperationUpdated = "OperationUpdated";

    /// <summary>
    /// Sent to all clients when the global notification display mode changes. Payload is the new
    /// <c>GlobalNotificationDisplayMode</c>.
    /// </summary>
    public const string NotificationDisplayModeChanged = "NotificationDisplayModeChanged";
    public const string ServiceRemovalStarted = "ServiceRemovalStarted";
    public const string ServiceRemovalProgress = "ServiceRemovalProgress";
    public const string ServiceRemovalComplete = "ServiceRemovalComplete";
    public const string EvictionScanStarted = "EvictionScanStarted";
    public const string EvictionScanProgress = "EvictionScanProgress";
    public const string EvictionScanComplete = "EvictionScanComplete";
    public const string EvictionRemovalStarted = "EvictionRemovalStarted";
    public const string EvictionRemovalProgress = "EvictionRemovalProgress";
    public const string EvictionRemovalComplete = "EvictionRemovalComplete";

    // Games
    public const string GameDetectionStarted = "GameDetectionStarted";
    public const string GameDetectionProgress = "GameDetectionProgress";
    public const string GameDetectionComplete = "GameDetectionComplete";
    public const string GameRemovalStarted = "GameRemovalStarted";
    public const string GameRemovalProgress = "GameRemovalProgress";
    public const string GameRemovalComplete = "GameRemovalComplete";
    public const string GameImagesUpdated = "GameImagesUpdated";

    // Log Processing
    public const string LogProcessingStarted = "LogProcessingStarted";
    public const string LogProcessingProgress = "LogProcessingProgress";
    public const string LogProcessingComplete = "LogProcessingComplete";
    public const string LogRemovalStarted = "LogRemovalStarted";
    public const string LogRemovalProgress = "LogRemovalProgress";
    public const string LogRemovalComplete = "LogRemovalComplete";
    /// <summary>
    /// Broadcast whenever the per-service log entry counts cache is invalidated
    /// (manual clear, eviction log purge, partial cache removals) so panels refetch.
    /// </summary>
    public const string ServiceCountsChanged = "ServiceCountsChanged";

    // Prefill Cache
    /// <summary>
    /// Broadcast whenever the shared prefill cached-depot table changes (a depot newly recorded by a
    /// download, one app removed, the whole cache cleared) so every open game picker refetches
    /// instead of showing the cached state another browser has already moved on from.
    /// </summary>
    public const string PrefillCacheChanged = "PrefillCacheChanged";

    // A prefill user was banned or a ban was lifted. Carries no payload: the receiver re-reads GET /api/prefill-admin/bans.
    public const string PrefillBansChanged = "PrefillBansChanged";

    // Database Operations
    public const string DatabaseResetStarted = "DatabaseResetStarted";
    public const string DatabaseResetProgress = "DatabaseResetProgress";
    public const string DatabaseResetComplete = "DatabaseResetComplete";

    // Data Import
    public const string DataImportStarted = "DataImportStarted";
    public const string DataImportProgress = "DataImportProgress";
    public const string DataImportComplete = "DataImportComplete";

    // Metrics Security
    public const string MetricsSecurityUpdated = "MetricsSecurityUpdated";
    // Carries no payload: the receiver re-reads GET /api/metrics/interval and GET /api/metrics/game-limit.
    public const string MetricsSettingsChanged = "MetricsSettingsChanged";

    // Schedules
    public const string SchedulesUpdated = "SchedulesUpdated";
    // Carries no payload: the receiver re-reads GET /api/depots/rebuild/progress.
    public const string DepotCrawlModeChanged = "DepotCrawlModeChanged";

    /// <summary>
    /// Single unified activity/presence broadcast: carries the per-entity active/running state for
    /// every domain (schedules, tracked operations, sessions, prefill, integrations, downloads) so all
    /// "green status dots" read one event. Payload is a full snapshot { revision, activities: [...] };
    /// absence of an entity means inactive. Serialized like <see cref="SchedulesUpdated"/>.
    /// </summary>
    public const string ActivityUpdated = "ActivityUpdated";

    // System / Config
    /// <summary>
    /// Payload: { refreshRate }, the install-wide rate an admin just saved.
    /// </summary>
    public const string SystemRefreshRateChanged = "SystemRefreshRateChanged";
    public const string DefaultGuestRefreshRateChanged = "DefaultGuestRefreshRateChanged";
    public const string AllowedTimeFormatsChanged = "AllowedTimeFormatsChanged";
    public const string DefaultGuestPreferencesChanged = "DefaultGuestPreferencesChanged";
    public const string DefaultGuestThemeChanged = "DefaultGuestThemeChanged";
    // Carries no payload: the receiver re-reads GET /api/themes.
    public const string ThemesChanged = "ThemesChanged";
    // Carries no payload: the receiver re-reads GET /api/system/cache-slice-size.
    public const string CacheSliceSizeChanged = "CacheSliceSizeChanged";
    // Carries no payload: the receiver re-reads GET /api/system/cache-removal-mode.
    public const string CacheRemovalModeChanged = "CacheRemovalModeChanged";
    // Carries no payload: the receiver re-reads GET /api/system/config.
    public const string CacheDeleteModeChanged = "CacheDeleteModeChanged";
    // Carries no payload: the receiver re-reads GET /api/system/config, and the dashboard its cache total.
    public const string DatasourceCacheSizeChanged = "DatasourceCacheSizeChanged";
    // Carries no payload: the receiver re-reads GET /api/system/config when the background nginx reopen check changes.
    public const string NginxReopenAvailabilityChanged = "NginxReopenAvailabilityChanged";

    // Auth / Guest Mode
    public const string GuestModeLockChanged = "GuestModeLockChanged";
    public const string GuestRefreshRateLockChanged = "GuestRefreshRateLockChanged";
    public const string GuestDurationUpdated = "GuestDurationUpdated";
    /// <summary>
    /// Payload: { sessionId, service ("steam"|"epic"), enabled, prefillExpiresAt }
    /// </summary>
    public const string GuestPrefillPermissionChanged = "GuestPrefillPermissionChanged";
    public const string GuestPrefillConfigChanged = "GuestPrefillConfigChanged";
    public const string PrefillDefaultsChanged = "PrefillDefaultsChanged";

    // Prefill Daemon
    public const string DaemonSessionCreated = "DaemonSessionCreated";
    public const string DaemonSessionUpdated = "DaemonSessionUpdated";
    public const string DaemonSessionTerminated = "DaemonSessionTerminated";
    public const string SessionSubscribed = "SessionSubscribed";
    public const string AuthStateChanged = "AuthStateChanged";
    public const string CredentialChallenge = "CredentialChallenge";
    public const string StatusChanged = "StatusChanged";
    public const string PrefillStateChanged = "PrefillStateChanged";
    public const string PrefillProgress = "PrefillProgress";
    public const string PrefillHistoryUpdated = "PrefillHistoryUpdated";
    public const string SessionEnded = "SessionEnded";

    // Epic Prefill Daemon Events
    public const string EpicDaemonSessionCreated = "EpicDaemonSessionCreated";
    public const string EpicDaemonSessionUpdated = "EpicDaemonSessionUpdated";
    public const string EpicDaemonSessionTerminated = "EpicDaemonSessionTerminated";
    public const string EpicAuthStateChanged = "EpicAuthStateChanged";
    public const string EpicCredentialChallenge = "EpicCredentialChallenge";
    public const string EpicStatusChanged = "EpicStatusChanged";
    public const string EpicPrefillStateChanged = "EpicPrefillStateChanged";
    public const string EpicPrefillProgress = "EpicPrefillProgress";
    public const string EpicPrefillHistoryUpdated = "EpicPrefillHistoryUpdated";
    public const string EpicSessionEnded = "EpicSessionEnded";

    // Battle.net Prefill Daemon Events (anonymous - no account login)
    public const string BattleNetDaemonSessionCreated = "BattleNetDaemonSessionCreated";
    public const string BattleNetDaemonSessionUpdated = "BattleNetDaemonSessionUpdated";
    public const string BattleNetDaemonSessionTerminated = "BattleNetDaemonSessionTerminated";
    public const string BattleNetAuthStateChanged = "BattleNetAuthStateChanged";
    public const string BattleNetCredentialChallenge = "BattleNetCredentialChallenge";
    public const string BattleNetStatusChanged = "BattleNetStatusChanged";
    public const string BattleNetPrefillStateChanged = "BattleNetPrefillStateChanged";
    public const string BattleNetPrefillProgress = "BattleNetPrefillProgress";
    public const string BattleNetPrefillHistoryUpdated = "BattleNetPrefillHistoryUpdated";
    public const string BattleNetSessionEnded = "BattleNetSessionEnded";

    // Riot Prefill Daemon Events (anonymous - no account login)
    public const string RiotDaemonSessionCreated = "RiotDaemonSessionCreated";
    public const string RiotDaemonSessionUpdated = "RiotDaemonSessionUpdated";
    public const string RiotDaemonSessionTerminated = "RiotDaemonSessionTerminated";
    public const string RiotAuthStateChanged = "RiotAuthStateChanged";
    public const string RiotCredentialChallenge = "RiotCredentialChallenge";
    public const string RiotStatusChanged = "RiotStatusChanged";
    public const string RiotPrefillStateChanged = "RiotPrefillStateChanged";
    public const string RiotPrefillProgress = "RiotPrefillProgress";
    public const string RiotPrefillHistoryUpdated = "RiotPrefillHistoryUpdated";
    public const string RiotSessionEnded = "RiotSessionEnded";

    // Xbox / Microsoft Store Prefill Daemon Events (login-required - Microsoft OAuth device-code)
    public const string XboxDaemonSessionCreated = "XboxDaemonSessionCreated";
    public const string XboxDaemonSessionUpdated = "XboxDaemonSessionUpdated";
    public const string XboxDaemonSessionTerminated = "XboxDaemonSessionTerminated";
    public const string XboxAuthStateChanged = "XboxAuthStateChanged";
    public const string XboxCredentialChallenge = "XboxCredentialChallenge";
    public const string XboxStatusChanged = "XboxStatusChanged";
    public const string XboxPrefillStateChanged = "XboxPrefillStateChanged";
    public const string XboxPrefillProgress = "XboxPrefillProgress";
    public const string XboxPrefillHistoryUpdated = "XboxPrefillHistoryUpdated";
    public const string XboxSessionEnded = "XboxSessionEnded";

    // Epic Guest Prefill Config
    public const string EpicGuestPrefillConfigChanged = "EpicGuestPrefillConfigChanged";

    // Battle.net Guest Prefill Config
    public const string BattleNetGuestPrefillConfigChanged = "BattleNetGuestPrefillConfigChanged";

    // Riot Guest Prefill Config
    public const string RiotGuestPrefillConfigChanged = "RiotGuestPrefillConfigChanged";

    // Xbox Guest Prefill Config
    public const string XboxGuestPrefillConfigChanged = "XboxGuestPrefillConfigChanged";

    // Epic Game Mapping
    public const string EpicGameMappingsUpdated = "EpicGameMappingsUpdated";
    public const string EpicMappingStarted = "EpicMappingStarted";
    public const string EpicMappingProgress = "EpicMappingProgress";
    public const string EpicMappingComplete = "EpicMappingComplete";

    // Xbox Game Mapping
    public const string XboxGameMappingsUpdated = "XboxGameMappingsUpdated";
    public const string XboxMappingStarted = "XboxMappingStarted";
    public const string XboxMappingProgress = "XboxMappingProgress";
    public const string XboxMappingComplete = "XboxMappingComplete";
    public const string XboxMappingAuthStateChanged = "XboxMappingAuthStateChanged";

    // A Steam or Epic integration sign-in ended; carries only its attempt id.
    public const string IntegrationLoginEnded = "IntegrationLoginEnded";

    // Battle.net Game Mapping
    public const string BattleNetMappingStarted = "BattleNetMappingStarted";
    public const string BattleNetMappingProgress = "BattleNetMappingProgress";
    public const string BattleNetMappingComplete = "BattleNetMappingComplete";

    // Riot Game Mapping
    public const string RiotMappingStarted = "RiotMappingStarted";
    public const string RiotMappingProgress = "RiotMappingProgress";
    public const string RiotMappingComplete = "RiotMappingComplete";

    // Directory Permissions
    public const string DirectoryPermissionsChanged = "DirectoryPermissionsChanged";

    // SteamKit2 / Depot Mapping
    public const string DepotMappingStarted = "DepotMappingStarted";
    public const string DepotMappingProgress = "DepotMappingProgress";
    public const string DepotMappingComplete = "DepotMappingComplete";
    public const string SteamSessionError = "SteamSessionError";
    public const string SteamAutoLogout = "SteamAutoLogout";
    public const string AutomaticScanSkipped = "AutomaticScanSkipped";

    // The Steam Web API key was saved or removed. Carries no payload: the receiver re-reads GET /api/steam-api-keys/status.
    public const string SteamWebApiKeyChanged = "SteamWebApiKeyChanged";

    // Scheduled Prefill
    public const string ScheduledPrefillStarted = "ScheduledPrefillStarted";
    public const string ScheduledPrefillProgress = "ScheduledPrefillProgress";
    public const string ScheduledPrefillCompleted = "ScheduledPrefillCompleted";

    // Scheduled service runs (the pipeline-less maintenance services on the Schedules page).
    // Each service owns its own event-name triple so lifecycle events stay operationId-scoped per
    // service - the standard notification-handler path subscribes one entry per event name and a
    // shared event name would let one running card consume a concurrent service's progress.
    public const string LogRotationStarted = "LogRotationStarted";
    public const string LogRotationProgress = "LogRotationProgress";
    public const string LogRotationComplete = "LogRotationComplete";
    public const string GameImageFetchStarted = "GameImageFetchStarted";
    public const string GameImageFetchProgress = "GameImageFetchProgress";
    public const string GameImageFetchComplete = "GameImageFetchComplete";
    public const string CacheSnapshotStarted = "CacheSnapshotStarted";
    public const string CacheSnapshotProgress = "CacheSnapshotProgress";
    public const string CacheSnapshotComplete = "CacheSnapshotComplete";
    public const string OperationHistoryCleanupStarted = "OperationHistoryCleanupStarted";
    public const string OperationHistoryCleanupProgress = "OperationHistoryCleanupProgress";
    public const string OperationHistoryCleanupComplete = "OperationHistoryCleanupComplete";
    public const string DashboardCacheWarmerStarted = "DashboardCacheWarmerStarted";
    public const string DashboardCacheWarmerProgress = "DashboardCacheWarmerProgress";
    public const string DashboardCacheWarmerComplete = "DashboardCacheWarmerComplete";

    // Status Check (DNS diagnostics)
    public const string StatusCheckProgress = "StatusCheckProgress";
    public const string StatusCheckComplete = "StatusCheckComplete";
    public const string CacheDomainsRefreshed = "CacheDomainsRefreshed";
    // Payload: { resolverMode }, the DNS resolver mode an admin just saved.
    public const string StatusCheckResolverModeChanged = "StatusCheckResolverModeChanged";

    // Integration Auth
    // Carries no payload: the receiver re-reads GET /api/steam-auth/status.
    public const string SteamAuthStatusChanged = "SteamAuthStatusChanged";
    // Carries no payload: the receiver re-reads GET /api/epic/game-mappings/auth-status.
    public const string EpicAuthStatusChanged = "EpicAuthStatusChanged";
    // Carries no payload: the receiver re-reads GET /api/xbox/game-mappings/auth-status.
    public const string XboxAuthStatusChanged = "XboxAuthStatusChanged";
}
