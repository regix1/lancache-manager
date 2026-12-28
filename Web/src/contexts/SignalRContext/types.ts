// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { ReactNode } from 'react';
import type {
  OperationStatus,
  NotificationVariant,
  DaemonSessionHealth
} from '../../types/operations';
import type { SessionType } from '../../services/auth.service';
import type { CorruptionDetectionMethod, CorruptionScanCoverage } from '../../types';
import type { ClockPreferences, UserPreferences } from '@/types/userPreferences';
import type { NotificationDisplayMode } from '@components/features/management/schedules/types';
import type { StageContext } from '@contexts/notifications/types';
import type {
  StructuralBaselineStatus,
  StructuralEffectiveScanMode,
  StructuralScanMode,
  StructuralScanSummary
} from '../../types/corruptionScan';

// Event handler type for SignalR events
// eslint-disable-next-line @typescript-eslint/no-explicit-any
export type EventHandler = (...args: any[]) => void | Promise<void>;

export interface SignalRContextType {
  // Connection status
  isConnected: boolean;
  connectionState: 'disconnected' | 'connecting' | 'connected' | 'reconnecting';

  // Subscribe/unsubscribe to events
  on: (eventName: string, handler: EventHandler) => void;
  off: (eventName: string, handler: EventHandler) => void;

  // Invoke hub methods
  invoke: (methodName: string, ...args: unknown[]) => Promise<void>;

  // Connection info
  connectionId: string | null;
}

export interface SignalRProviderProps {
  children: ReactNode;
}

// List of all SignalR events
// Keep in sync with Api/LancacheManager/Hubs/SignalREvents.cs
export const SIGNALR_EVENTS = [
  // Downloads
  'DownloadsRefresh',
  'DownloadHistoryChanged',
  'DownloadHistoryMergeComplete',
  'DownloadSpeedUpdate',
  'CacheScanBlockedChanged',

  // Log Processing
  'LogProcessingStarted',
  'LogProcessingProgress',
  'LogProcessingComplete',
  'LogRemovalStarted',
  'LogRemovalProgress',
  'LogRemovalComplete',
  'ServiceCountsChanged',

  // Database Operations
  'DatabaseResetStarted',
  'DatabaseResetProgress',
  'DatabaseResetComplete',

  // Directory Permissions
  'DirectoryPermissionsChanged',

  // SteamKit2 / Depot Mapping
  'DepotMappingStarted',
  'DepotMappingProgress',
  'DepotMappingComplete',
  'SteamSessionError',
  'SteamAutoLogout',
  'AutomaticScanSkipped',
  'SteamWebApiKeyChanged',

  // Cache Operations
  'CacheClearingStarted',
  'CacheClearingProgress',
  'CacheClearingComplete',
  'CacheScanComplete',
  'ServiceRemovalStarted',
  'ServiceRemovalProgress',
  'ServiceRemovalComplete',
  'CorruptionDetectionStarted',
  'CorruptionDetectionProgress',
  'CorruptionDetectionComplete',
  'CorruptionRemovalStarted',
  'CorruptionRemovalProgress',
  'CorruptionRemovalComplete',
  'CorruptionScanDeleted',

  // Games
  'GameDetectionStarted',
  'GameDetectionProgress',
  'GameDetectionComplete',
  'GameRemovalStarted',
  'GameRemovalProgress',
  'GameRemovalComplete',

  // Data Import
  'DataImportStarted',
  'DataImportProgress',
  'DataImportComplete',

  // Client Groups
  'ClientGroupCreated',
  'ClientGroupUpdated',
  'ClientGroupDeleted',
  'ClientGroupsCleared',

  // Client Hostnames
  'ClientHostnamesChanged',

  // Prefill traffic separation turned on or off
  'PrefillTrafficSettingChanged',

  // Evicted display mode saved
  'EvictionSettingsChanged',

  // Events
  'EventCreated',
  'EventUpdated',
  'EventDeleted',
  'EventsCleared',

  // Sessions
  'UserSessionCreated',
  'UserSessionRevoked',
  'UserSessionDeleted',
  'UserSessionsCleared',
  'SessionLastSeenUpdated',
  'GuestRefreshRateUpdated',

  // Accounts
  'AccountsChanged',
  'SignInConnectionsChanged',

  // User Preferences
  'UserPreferencesUpdated',
  'UserPreferencesReset',

  // System / Config
  'SystemRefreshRateChanged',
  'DefaultGuestRefreshRateChanged',
  'AllowedTimeFormatsChanged',
  'DefaultGuestPreferencesChanged',
  'DefaultGuestThemeChanged',
  'ThemesChanged',
  'CacheSliceSizeChanged',
  'CacheRemovalModeChanged',
  'CacheDeleteModeChanged',
  'DatasourceCacheSizeChanged',
  'NginxReopenAvailabilityChanged',

  // Auth / Guest Mode
  'GuestModeLockChanged',
  'GuestRefreshRateLockChanged',
  'GuestDurationUpdated',
  'GuestPrefillPermissionChanged',
  'GuestPrefillConfigChanged',
  'PrefillDefaultsChanged',

  // Prefill Daemon
  'DaemonSessionCreated',
  'DaemonSessionUpdated',
  'DaemonSessionTerminated',
  'SessionSubscribed',
  'AuthStateChanged',
  'CredentialChallenge',
  'StatusChanged',
  'PrefillStateChanged',
  'PrefillProgress',
  'PrefillHistoryUpdated',
  'SessionEnded',
  'PrefillCacheChanged',
  'PrefillBansChanged',

  // Epic Prefill Daemon Events
  'EpicDaemonSessionCreated',
  'EpicDaemonSessionUpdated',
  'EpicDaemonSessionTerminated',
  'EpicAuthStateChanged',
  'EpicCredentialChallenge',
  'EpicStatusChanged',
  'EpicPrefillStateChanged',
  'EpicPrefillProgress',
  'EpicPrefillHistoryUpdated',
  'EpicSessionEnded',

  // Battle.net Prefill Daemon Events
  'BattleNetDaemonSessionCreated',
  'BattleNetDaemonSessionUpdated',
  'BattleNetDaemonSessionTerminated',
  'BattleNetAuthStateChanged',
  'BattleNetCredentialChallenge',
  'BattleNetStatusChanged',
  'BattleNetPrefillStateChanged',
  'BattleNetPrefillProgress',
  'BattleNetPrefillHistoryUpdated',
  'BattleNetSessionEnded',

  // Riot Prefill Daemon Events
  'RiotDaemonSessionCreated',
  'RiotDaemonSessionUpdated',
  'RiotDaemonSessionTerminated',
  'RiotAuthStateChanged',
  'RiotCredentialChallenge',
  'RiotStatusChanged',
  'RiotPrefillStateChanged',
  'RiotPrefillProgress',
  'RiotPrefillHistoryUpdated',
  'RiotSessionEnded',

  // Xbox Prefill Daemon Events
  'XboxDaemonSessionCreated',
  'XboxDaemonSessionUpdated',
  'XboxDaemonSessionTerminated',
  'XboxAuthStateChanged',
  'XboxCredentialChallenge',
  'XboxStatusChanged',
  'XboxPrefillStateChanged',
  'XboxPrefillProgress',
  'XboxPrefillHistoryUpdated',
  'XboxSessionEnded',

  // Epic Guest Prefill Config
  'EpicGuestPrefillConfigChanged',

  // Battle.net Guest Prefill Config
  'BattleNetGuestPrefillConfigChanged',

  // Riot Guest Prefill Config
  'RiotGuestPrefillConfigChanged',

  // Xbox Guest Prefill Config
  'XboxGuestPrefillConfigChanged',

  // Scheduled game mappings
  'EpicMappingStarted',
  'EpicMappingProgress',
  'EpicMappingComplete',
  'EpicGameMappingsUpdated',
  'XboxMappingStarted',
  'XboxMappingProgress',
  'XboxMappingComplete',
  'XboxMappingAuthStateChanged',
  'IntegrationLoginEnded',
  'SteamAuthStatusChanged',
  'EpicAuthStatusChanged',
  'XboxAuthStatusChanged',
  'XboxGameMappingsUpdated',
  'BattleNetMappingStarted',
  'BattleNetMappingProgress',
  'BattleNetMappingComplete',
  'RiotMappingStarted',
  'RiotMappingProgress',
  'RiotMappingComplete',

  // Eviction Scan
  'EvictionScanStarted',
  'EvictionScanProgress',
  'EvictionScanComplete',

  // Cache File Scan (cache_size binary)
  'CacheSizeScanStarted',
  'CacheSizeScanProgress',
  'CacheSizeScanComplete',
  // A clear or removal started and marked the saved Cache Size scan outdated
  'CacheSizeOutdated',

  // Run list: one row per tracked operation, the only source that opens or ends a run card
  'OperationUpdated',
  'NotificationDisplayModeChanged',

  // Eviction Removal
  'EvictionRemovalStarted',
  'EvictionRemovalProgress',
  'EvictionRemovalComplete',

  // Unmapped File Removal
  'UnmappedFileRemovalComplete',

  // Game Images
  'GameImagesUpdated',

  // Schedules
  'SchedulesUpdated',
  'DepotCrawlModeChanged',
  // Unified activity/presence — one event drives every "green status dot"
  'ActivityUpdated',
  'ScheduledPrefillStarted',
  'ScheduledPrefillProgress',
  'ScheduledPrefillCompleted',

  // Scheduled service runs (7 pipeline-less maintenance services)
  'LogRotationStarted',
  'LogRotationProgress',
  'LogRotationComplete',
  'GameImageFetchStarted',
  'GameImageFetchProgress',
  'GameImageFetchComplete',
  'CacheSnapshotStarted',
  'CacheSnapshotProgress',
  'CacheSnapshotComplete',
  'OperationHistoryCleanupStarted',
  'OperationHistoryCleanupProgress',
  'OperationHistoryCleanupComplete',
  'DashboardCacheWarmerStarted',
  'DashboardCacheWarmerProgress',
  'DashboardCacheWarmerComplete',

  // Metrics Security
  'MetricsSecurityUpdated',
  'MetricsSettingsChanged',

  // Status Check (DNS diagnostics)
  'StatusCheckProgress',
  'StatusCheckComplete',
  'CacheDomainsRefreshed',
  'StatusCheckResolverModeChanged'
] as const;

/**
 * Every name the hub can dispatch. Typing a subscription list against this union makes a typo or a
 * renamed event a compile error instead of a handler that silently never fires.
 */
export type SignalREventName = (typeof SIGNALR_EVENTS)[number];

/**
 * Events whose message is a complete snapshot of current state, so the transport keeps the latest
 * one per name and hands it to a consumer that subscribes after it arrived. Two things disqualify a
 * name. A delta, because replaying one reports a change that has already been superseded. And a
 * handler that treats every message as news of a change: `UserPreferencesUpdated` bumps the load
 * generation and marks the session loaded, and the refresh-rate handlers bump their own generation,
 * so a replay into any of them cancels the mount fetch and installs whatever the connection began
 * with. `ActivityUpdated` qualifies on both counts - the hub sends it to every caller from
 * `OnConnectedAsync`, and the message lists every active entity plus the revision the consumer
 * orders snapshots by, so its handler already takes each one as a fresh baseline.
 */
export const SIGNALR_SEED_EVENTS: ReadonlySet<string> = new Set<SignalREventName>([
  'ActivityUpdated'
]);

/**
 * Events that trigger a data refresh in DownloadsContext/StatsContext.
 * Subset of SIGNALR_EVENTS used by contexts that need to refetch data.
 */
export const SIGNALR_REFRESH_EVENTS = [
  // Background processing events
  'DownloadsRefresh',
  'LogProcessingComplete',
  // User action completions
  // The one-time download-history merge deletes rows that every range may list.
  'DownloadHistoryMergeComplete',
  // A reset, removal or rename of rows of any age.
  'DownloadHistoryChanged',
  // An event's dates decide which downloads it covers.
  'EventUpdated',
  // The prefill setting changes which rows count in every range and which the lists show.
  'PrefillTrafficSettingChanged',
  // The evicted display mode changes which rows every range shows.
  'EvictionSettingsChanged',
  'DepotMappingComplete',
  'LogRemovalComplete',
  'CorruptionRemovalComplete',
  'ServiceRemovalComplete',
  'GameDetectionComplete',
  'GameRemovalComplete',
  'CacheClearingComplete',
  'CacheScanComplete',
  // Eviction events - refresh evicted items list after scan or removal completes
  'EvictionScanComplete',
  'EvictionRemovalComplete',
  // An unmapped removal deletes the cache scan the dashboard's Cache Files and unmapped figures use
  'UnmappedFileRemovalComplete',
  // Client group changes (affects displayName in client stats)
  'ClientGroupCreated',
  'ClientGroupUpdated',
  'ClientGroupDeleted',
  'ClientGroupsCleared'
] as const;

// SignalR Event Types

/**
 * Fields carried by every operation event. An event that always has a value for
 * an optional field here redeclares it as required.
 */
interface OperationEvent {
  operationId: string;
  /**
   * The server builds this as `Dictionary<string, object?>` and writes null into an entry whose
   * source value is absent (a scan mode that was never resolved, a service name on a non-service
   * scope). The SignalR JSON protocol sets only naming policies, so those nulls reach the client
   * as `"key": null` rather than being dropped.
   */
  context?: Record<string, string | number | boolean | null>;
  stageKey?: string;
}

export interface ProcessingProgressEvent extends OperationEvent {
  percentComplete: number;
  status: OperationStatus;
  /** @deprecated use stageKey instead */
  message?: string;
  mbProcessed?: number;
  mbTotal?: number;
  entriesSaved?: number;
  totalLines?: number;
  linesParsed?: number;
}

export interface LogProcessingCompleteEvent extends OperationEvent {
  success: boolean;
  /** @deprecated use stageKey instead */
  message: string;
  canceled?: boolean;
  entriesProcessed?: number;
  linesProcessed?: number;
  elapsed?: number;
  /** The datasource a failed run stopped on, for the message key that names it. */
  datasource?: string | null;
  /** The database error that stopped that datasource, when there was one. */
  databaseError?: string | null;
}

// Log Processing Started Event
export interface LogProcessingStartedEvent extends OperationEvent {
  /** @deprecated use stageKey instead */
  message: string;
}
// Standardized Log Removal Events
export interface LogRemovalStartedEvent {
  operationId: string | null;
  stageKey: string;
  context?: Record<string, string | number | boolean>;
  /** @deprecated use stageKey instead */
  message: string;
  service?: string;
}

export interface LogRemovalProgressEvent extends OperationEvent {
  stageKey: string;
  percentComplete: number;
  status: OperationStatus;
  service: string;
  /** @deprecated use stageKey instead */
  message?: string;
  filesProcessed?: number;
  linesProcessed?: number;
  linesRemoved?: number;
  datasource?: string;
}

export interface LogRemovalCompleteEvent {
  operationId: string | null;
  success: boolean;
  status: OperationStatus;
  stageKey?: string;
  context?: Record<string, string | number | boolean>;
  /** @deprecated use stageKey instead */
  message: string;
  canceled: boolean;
  service: string;
  filesProcessed?: number;
  linesProcessed?: number;
  linesRemoved?: number;
  databaseRecordsDeleted?: number;
  datasource?: string;
}

export interface GameRemovalStartedEvent extends OperationEvent {
  steamAppId: number | null;
  epicAppId: string | null;
  gameName: string;
  service: string | null;
  // The Blizzard, Riot or Xbox game key; null for other games and for a removal sent without one.
  gameKey?: string | null;
  stageKey: string;
  timestamp: string;
}
export interface GameRemovalProgressEvent extends OperationEvent {
  stageKey: string;
  percentComplete: number;
  steamAppId: number | null;
  epicAppId: string | null;
  gameName: string;
  service: string | null;
  // The Blizzard, Riot or Xbox game key; null for other games and for a removal sent without one.
  gameKey?: string | null;
  /** @deprecated use stageKey instead */
  message?: string;
  filesDeleted?: number;
  bytesFreed?: number;
}

export interface GameRemovalCompleteEvent extends OperationEvent {
  success: boolean;
  /** @deprecated use stageKey instead */
  message?: string;
  canceled?: boolean;
  /** The run completed but a failed datasource still holds the files, so the entry stays listed. */
  entityKept?: boolean;
  steamAppId: number | null;
  epicAppId: string | null;
  gameName?: string;
  filesDeleted?: number;
  bytesFreed?: number;
  logEntriesRemoved?: number;
}

export interface ServiceRemovalStartedEvent extends OperationEvent {
  stageKey: string;
  /** @deprecated use stageKey instead */
  message: string;
  serviceName: string;
  timestamp?: string;
}
export interface ServiceRemovalProgressEvent extends OperationEvent {
  percentComplete: number;
  serviceName: string;
  stageKey: string;
  /** @deprecated use stageKey instead */
  message?: string;
  filesDeleted?: number;
  bytesFreed?: number;
}

export interface ServiceRemovalCompleteEvent extends OperationEvent {
  success: boolean;
  stageKey: string;
  /** @deprecated use stageKey instead */
  message: string;
  canceled?: boolean;
  /** The run completed but a failed datasource still holds the files, so the entry stays listed. */
  entityKept?: boolean;
  serviceName: string;
  filesDeleted?: number;
  bytesFreed?: number;
  logEntriesRemoved?: number;
}

export interface CorruptionRemovalStartedEvent extends OperationEvent {
  service: string;
  detectionMethod?: CorruptionDetectionMethod;
  /** @deprecated use stageKey instead */
  message?: string;
  timestamp?: string;
}

export interface CorruptionRemovalProgressEvent extends OperationEvent {
  stageKey: string;
  percentComplete: number;
  status: OperationStatus;
  service: string;
  detectionMethod?: CorruptionDetectionMethod;
  /** @deprecated use stageKey instead */
  message?: string;
  filesProcessed?: number;
  totalFiles?: number;
  timestamp?: string;
}

export interface CorruptionRemovalCompleteEvent extends OperationEvent {
  success: boolean;
  /** @deprecated use stageKey instead */
  message: string;
  canceled?: boolean;
  service: string;
  detectionMethod?: CorruptionDetectionMethod;
  error?: string;
  timestamp?: string;
}

export interface CorruptionDetectionStartedEvent extends OperationEvent {
  detectionMethod: CorruptionDetectionMethod;
  scanMode?: StructuralScanMode;
  effectiveScanMode?: StructuralEffectiveScanMode;
  baselineStatus?: StructuralBaselineStatus;
  resumed?: boolean;
  /** @deprecated use stageKey instead */
  message?: string;
}

export interface CorruptionDetectionProgressEvent extends OperationEvent {
  detectionMethod: CorruptionDetectionMethod;
  scanMode?: StructuralScanMode;
  effectiveScanMode?: StructuralEffectiveScanMode;
  baselineStatus?: StructuralBaselineStatus;
  resumed?: boolean;
  filesDiscovered?: number;
  filesReused?: number;
  filesInspected?: number;
  filesRevalidated?: number;
  invalidFiles?: number;
  filesPendingRetry?: number;
  filesPruned?: number;
  stateEntries?: number;
  stateCommitted?: boolean;
  percentComplete: number;
  status: OperationStatus;
  /** @deprecated use stageKey instead */
  message?: string;
  filesProcessed?: number;
  totalFiles?: number;
  currentFile?: string;
  datasourceName?: string;
}

/** Sent when an admin deletes a saved corruption scan. */
export interface CorruptionScanDeletedEvent {
  scanId: string;
}

// C# sends the actionable count projection for the completed scan.
export interface CorruptionDetectionCompleteEvent extends OperationEvent {
  detectionMethod: CorruptionDetectionMethod;
  scanMode?: StructuralScanMode;
  effectiveScanMode?: StructuralEffectiveScanMode;
  baselineStatus?: StructuralBaselineStatus;
  resumed?: boolean;
  filesDiscovered?: number;
  filesProcessed?: number;
  filesReused?: number;
  filesInspected?: number;
  filesRevalidated?: number;
  invalidFiles?: number;
  filesPendingRetry?: number;
  filesPruned?: number;
  stateEntries?: number;
  stateCommitted?: boolean;
  scanSummary?: StructuralScanSummary;
  success: boolean;
  /** @deprecated use stageKey instead */
  message?: string;
  canceled?: boolean;
  error?: string;
  status?: OperationStatus;
  totalServicesWithCorruption?: number;
  totalCorruptedChunks?: number;
  corruptionCounts?: Record<string, number>;
  detectionCounts?: Record<string, number>;
  coverage?: CorruptionScanCoverage | null;
}

export interface GameDetectionStartedEvent extends OperationEvent {
  parentOperationId?: string | null;
  scanType?: 'full' | 'incremental';
  /** @deprecated use stageKey instead */
  message?: string;
  timestamp?: string;
}

export interface GameDetectionProgressEvent extends OperationEvent {
  stageKey: string;
  parentOperationId?: string | null;
  percentComplete: number;
  status: OperationStatus;
  /** @deprecated use stageKey instead */
  message?: string;
  gamesDetected?: number;
  servicesDetected?: number;
  gamesProcessed?: number;
  totalGames?: number;
}

export interface GameDetectionCompleteEvent extends OperationEvent {
  parentOperationId?: string | null;
  success: boolean;
  /** @deprecated use stageKey instead */
  message: string;
  canceled?: boolean;
  error?: string;
  status?: OperationStatus;
  totalGamesDetected?: number;
  totalServicesDetected?: number;
  newGamesCount?: number;
  timestamp?: string;
}

// Database Reset Events
export interface DatabaseResetStartedEvent extends OperationEvent {
  /** @deprecated use stageKey instead */
  message: string;
}
export interface DatabaseResetProgressEvent extends OperationEvent {
  percentComplete: number;
  status: OperationStatus;
  /** @deprecated use stageKey instead */
  message?: string;
  /**
   * The table keys the reset clears, sent on its failed ending once they are known (null on every
   * other report). Plain strings: the server sends every key it resolved, some of which
   * `DatabaseResetTableId` has no label for.
   */
  resetTables: string[] | null;
}
/** Reset table keys a page reads rows of, or a progress report names as cleared. */
export type DatabaseResetTableId =
  | 'BannedPrefillUsers'
  | 'CachedDetectionSummaries'
  | 'CachedGameDetections'
  | 'CachedServiceDetections'
  | 'CacheSnapshots'
  | 'ClientGroupMembers'
  | 'ClientGroups'
  | 'CorruptionEvidence'
  | 'EpicCdnPatterns'
  | 'EpicGameMappings'
  | 'Events'
  | 'EvictionScanCheckpoints'
  | 'GameImages'
  | 'IdentityAuditEntries'
  | 'PrefillAddressProbes'
  | 'PrefillCachedApps'
  | 'PrefillCachedDepots'
  | 'PrefillHistoryEntries'
  | 'PrefillSessions'
  | 'ScheduleExecutions'
  | 'UserPreferences'
  | 'XboxCdnPatterns'
  | 'XboxGameMappings';
/**
 * Terminal `DatabaseResetComplete` payload (camelCase, mirrors the backend
 * `SignalRNotifications.DatabaseResetComplete` record). Emitted exactly once via
 * `OperationInfo.OnTerminalEmit` on the normal success/error path AND the universal
 * force-kill/cancel path. It sits with its two siblings above; it satisfies the completion
 * config's `{ success; stageKey?; context?; message?; canceled? }` constraint.
 */
export interface DatabaseResetCompleteEvent {
  operationId: string;
  success: boolean;
  stageKey?: string;
  status?: string;
  canceled?: boolean;
  error?: string;
  context?: Record<string, string | number | boolean>;
}

// Cache Clear Event Types (used by CacheClearingProgress/CacheClearingComplete handlers)
export interface CacheClearProgressEvent extends OperationEvent {
  percentComplete: number;
  status: OperationStatus;
  /** @deprecated use stageKey instead */
  message?: string;
  statusMessage?: string;
  error?: string;
  filesDeleted?: number;
  directoriesProcessed?: number;
  totalDirectories?: number;
  bytesDeleted?: number;
  datasourceName?: string;
}

export interface CacheClearCompleteEvent extends OperationEvent {
  success: boolean;
  /** Sent on every ending: the success sentence, the cancel, or the failure the clear ended on. */
  stageKey: string;
  /** @deprecated use stageKey instead */
  message: string;
  canceled?: boolean;
  error?: string;
  status?: OperationStatus;
  filesDeleted?: number;
  directoriesProcessed?: number;
  bytesDeleted?: number;
  datasourcesCleared?: number;
  duration?: number;
}

// Standardized Cache Clearing Events
export interface CacheClearingStartedEvent extends OperationEvent {
  /** @deprecated use stageKey instead */
  message?: string;
}

export type MappingStageContext = Record<string, string | number | boolean | null>;

export interface MappingStartedEvent {
  serviceKey: string;
  operationId: string;
  stageKey: string;
  context: MappingStageContext | null;
}

export interface MappingProgressEvent {
  serviceKey: string;
  operationId: string;
  status: OperationStatus;
  stageKey: string;
  percentComplete: number;
  context: MappingStageContext | null;
}

export interface MappingCompleteEvent {
  serviceKey: string;
  operationId: string;
  success: boolean;
  stageKey: string;
  percentComplete: number;
  error: string | null;
  context: MappingStageContext | null;
  canceled: boolean;
  status: OperationStatus;
}

export interface DepotMappingStartedEvent extends MappingStartedEvent {
  status: OperationStatus;
  scanMode?: 'incremental' | 'full' | 'github';
  totalApps?: number;
  processedApps?: number;
  percentComplete?: number;
  progressPercent?: number;
  startTime?: string;
  timestamp?: string;
}

export interface DepotMappingProgressEvent extends MappingProgressEvent {
  progressPercent?: number;
  scanMode?: 'incremental' | 'full' | 'github';
  processedBatches?: number;
  totalBatches?: number;
  depotMappingsFound?: number;
  processedMappings?: number;
  totalMappings?: number;
  mappingsApplied?: number;
  totalApps?: number;
  processedApps?: number;
  failedBatches?: number;
  remainingApps?: number;
  isReconnecting?: boolean;
  reconnectAttempt?: number;
  maxReconnectAttempts?: number;
}

export interface DepotMappingCompleteEvent extends MappingCompleteEvent {
  scanMode?: 'incremental' | 'full' | 'github';
  totalMappings?: number;
  downloadsUpdated?: number;
  totalApps?: number;
  totalBatches?: number;
  depotMappingsFound?: number;
  timestamp?: string;
}

export interface AutomaticScanSkippedEvent {
  stageKey?: string;
  /**
   * changeGap and estimatedAppsToScan are the measured values from the viability check.
   * Backends older than the change that added them send an empty context, so both are optional.
   */
  context?: {
    changeGap?: number;
    estimatedAppsToScan?: number;
  };
  timestamp?: string;
}

export interface SteamSessionErrorEvent {
  errorType: string;
  /** i18n key for the toast title, chosen by the backend from errorType. */
  titleStageKey?: string;
  stageKey: string;
  context?: Record<string, string | number | boolean>;
  /** @deprecated use stageKey instead */
  message?: string;
  reconnectAttempts?: number;
  result?: string;
  extendedResult?: string;
  timestamp?: string;
  wasRebuildActive?: boolean;
}

export interface SteamAutoLogoutEvent {
  stageKey?: string;
  context?: Record<string, string | number | boolean>;
  /** @deprecated use stageKey instead */
  message: string;
  reason: string;
  replacementCount: number;
  timestamp: string;
}

export interface ShowToastEvent {
  type: NotificationVariant;
  message: string;
  /** The reason, already a sentence from `getErrorMessage`; drawn as the popup's second line. */
  error?: string;
}

export interface GuestRefreshRateUpdatedEvent {
  sessionId: string;
  /** The session's stored rate; null after "Use default" cleared it. */
  refreshRate: string | null;
}

export interface SystemRefreshRateChangedEvent {
  refreshRate: string;
  /** The id the saving window sent with this save; null when the save sent none. */
  saveId: string | null;
}

export interface DefaultGuestRefreshRateChangedEvent {
  refreshRate: string;
}

export interface GuestRefreshRateLockChangedEvent {
  locked: boolean;
}

export interface DaemonSessionCreatedEvent {
  id: string;
  userId: string;
  containerName: string;
  status: string;
  authState: string;
  createdAt: string;
  expiresAt: string;
  ipAddress?: string;
  operatingSystem?: string;
  browser?: string;
  lastSeenAt: string;
  accountUsername?: string;
  platform?: string;
  username?: string;
  health?: DaemonSessionHealth;
}

export interface DaemonSessionUpdatedEvent {
  id: string;
  userId: string;
  containerName: string;
  status: string;
  authState: string;
  createdAt: string;
  expiresAt: string;
  ipAddress?: string;
  operatingSystem?: string;
  browser?: string;
  lastSeenAt: string;
  accountUsername?: string;
  platform?: string;
  username?: string;
  health?: DaemonSessionHealth;
}

export interface DaemonSessionTerminatedEvent {
  sessionId: string;
  reason: string;
}

export interface UserSessionRevokedEvent {
  sessionId: string;
  sessionType: SessionType;
}

export interface PrefillHistoryUpdatedEvent {
  sessionId: string;
}

// User Preferences Events
export interface UserPreferencesUpdatedEvent {
  sessionId: string;
  preferences: UserPreferences & {
    maxThreadCount?: number | null;
  };
  /** The id the saving window sent with a single-key write; absent from every other write's push. */
  saveId?: string | null;
}

export interface DefaultGuestThemeChangedEvent {
  newThemeId: string;
}

/**
 * One change to the guest defaults. The clock arrives as a whole tuple next to the tuple it
 * replaced: no single flag names a clock on its own, and a listener deciding whether an active
 * guest was still following the default has to be told what the default WAS. Reading that from a
 * shared cache instead makes the answer depend on which listener the hub happened to call first.
 * Every other default is one boolean and carries the value it replaced next to its new one so a
 * repeat save does not overwrite a guest's own opposite choice.
 */
export type DefaultGuestPreferencesChangedEvent =
  | { key: 'clock'; clock: ClockPreferences; previousClock: ClockPreferences }
  | {
      key: 'sharpCorners' | 'disableTooltips' | 'showDatasourceLabels' | 'showClientNicknames';
      value: boolean;
      previousValue: boolean;
    };

export interface AllowedTimeFormatsChangedEvent {
  formats: string[];
}

// Data Import Events
export interface DataImportStartedEvent extends OperationEvent {
  /** @deprecated use stageKey instead */
  message?: string;
  importType?: string;
}

export interface DataImportProgressEvent extends OperationEvent {
  percentComplete: number;
  status: OperationStatus;
  /** @deprecated use stageKey instead */
  message?: string;
  recordsProcessed?: number;
  totalRecords?: number;
  recordsImported?: number;
  recordsSkipped?: number;
}

export interface DataImportCompleteEvent extends OperationEvent {
  success: boolean;
  /** Sent on every ending: the success summary, the cancel, or the failure the run ended on. */
  stageKey: string;
  /**
   * True when the user stopped the import rather than it failing. The completion handler reads
   * this to pick the canceled status, which is why a stopped import reads gray and not red.
   */
  canceled?: boolean;
  /** @deprecated use stageKey instead; absent when the import wrote no summary of its own */
  message?: string;
  recordsImported?: number;
  recordsSkipped?: number;
  recordsErrors?: number;
  totalRecords?: number;
}

// ============================================================================
// Epic Prefill Daemon Events
// ============================================================================

/**
 * Fired when the default Epic guest prefill configuration changes.
 * BROADCAST to all clients via NotifyAllAsync on the downloads hub.
 * Handled by GuestConfiguration.tsx and SessionPreferences.tsx for local state updates.
 */
export interface EpicGuestPrefillConfigChangedEvent {
  enabledByDefault: boolean;
  durationHours: number;
  epicMaxThreadCount: number | null;
}

/**
 * Battle.net guest prefill config changed (anonymous service with a thread limit).
 * Handled by GuestConfiguration.tsx and SessionPreferences.tsx for local state updates.
 */
export interface BattleNetGuestPrefillConfigChangedEvent {
  enabledByDefault: boolean;
  durationHours: number;
  battleNetMaxThreadCount: number | null;
}

/**
 * Riot guest prefill config changed (anonymous service with a thread limit).
 * Handled by GuestConfiguration.tsx and SessionPreferences.tsx for local state updates.
 */
export interface RiotGuestPrefillConfigChangedEvent {
  enabledByDefault: boolean;
  durationHours: number;
  riotMaxThreadCount: number | null;
}

/**
 * Xbox guest prefill config changed (login-required service - mirrors Epic, has thread limit).
 * Handled by GuestConfiguration.tsx and SessionPreferences.tsx for local state updates.
 */
export interface XboxGuestPrefillConfigChangedEvent {
  enabledByDefault: boolean;
  durationHours: number;
  xboxMaxThreadCount: number | null;
}

// ============================================================================
// Epic Game Mapping Events
// ============================================================================

export type EpicMappingStartedEvent = MappingStartedEvent;

export interface EpicMappingProgressEvent extends MappingProgressEvent {
  gamesDiscovered?: number;
  /** @deprecated use stageKey instead */
  message?: string;
  canceled?: boolean;
}

export type EpicMappingCompleteEvent = MappingCompleteEvent;

export interface EpicGameMappingsUpdatedEvent {
  totalGames: number;
  newGames: number;
  updatedGames: number;
  lastUpdatedUtc: string;
}

// ============================================================================
// Xbox Game Mapping Events
// ============================================================================

export type XboxMappingStartedEvent = MappingStartedEvent;

export interface XboxMappingProgressEvent extends MappingProgressEvent {
  gamesDiscovered?: number;
  /** @deprecated use stageKey instead */
  message?: string;
  canceled?: boolean;
  /** True only on the final success/failure/cancel event; interim progress ticks are false. */
  isTerminal?: boolean;
}

export type XboxMappingCompleteEvent = MappingCompleteEvent;

export interface XboxMappingAuthStateChangedEvent {
  operationId: string;
  status: OperationStatus;
  stageKey: string;
  message?: string | null;
  error?: string | null;
  context?: Record<string, string | number | boolean>;
}

export type BattleNetMappingStartedEvent = MappingStartedEvent;
export type BattleNetMappingProgressEvent = MappingProgressEvent;
export type BattleNetMappingCompleteEvent = MappingCompleteEvent;

export type RiotMappingStartedEvent = MappingStartedEvent;
export type RiotMappingProgressEvent = MappingProgressEvent;
export type RiotMappingCompleteEvent = MappingCompleteEvent;

export interface ScheduledPrefillStartedEvent {
  stage?: string;
  message?: string;
  stageKey?: string | null;
  stageContext?: Record<string, string | number | boolean | null> | null;
  recovering?: boolean;
  eventEpoch?: string;
  eventSequence?: number;
  daemonInstanceId?: string | null;
  /** This service's own operation, which is what its card cancels. */
  operationId: string;
  /** The service this event opens a card for. Null on the run-level event, which has no card. */
  serviceId?: string | null;
  serviceCount?: number;
  scheduleId?: string | null;
  scheduleName?: string | null;
  runOperationId?: string | null;
}

export interface ScheduledPrefillProgressEvent {
  eventEpoch?: string;
  eventSequence?: number;
  recovering?: boolean;
  daemonInstanceId?: string | null;
  operationId: string;
  serviceId: string;
  scheduleId?: string | null;
  scheduleName?: string | null;
  runOperationId?: string | null;
  stage: string;
  message: string;
  /**
   * i18n key for the one sentence this event puts on the card - the skip reason, the needs-login
   * reason, or the progress line. Absent when the text came from a daemon and has no key.
   */
  stageKey?: string | null;
  /** Substitution values for {@link stageKey}. */
  stageContext?: Record<string, string | number | boolean | null> | null;
  needsLoginReason?: string | null;
  /** Bytes downloaded of the game currently downloading (not the whole run). */
  bytesDownloaded?: number | null;
  /** Size of the game currently downloading, so the card can show "x of y". */
  totalBytes?: number | null;
  downloadSessionId?: string | null;
  percentComplete?: number | null;
}

export interface ScheduledPrefillCompletedEvent {
  stage?: string;
  message?: string;
  stageContext?: Record<string, string | number | boolean | null> | null;
  recovering?: boolean;
  eventEpoch?: string;
  eventSequence?: number;
  daemonInstanceId?: string | null;
  operationId: string | null;
  /** The service whose card this closes. Null on the run-level event, which has no card. */
  serviceId?: string | null;
  scheduleId?: string | null;
  scheduleName?: string | null;
  runOperationId?: string | null;
  success: boolean;
  error?: string | null;
  /**
   * i18n key naming the same reason as {@link error}. Absent when the run ended on an unexpected
   * exception, whose message comes from .NET and has no key.
   */
  stageKey?: string | null;
  /** The run was stopped (the user stopped the active prefill, or canceled the run itself). */
  canceled?: boolean;
  /** "skipped" when the service did nothing (no container, needs login); the card closes as skipped. */
  status?: string | null;
}

// ============================================================================
// Scheduled Service Run Events
// ============================================================================
// One shared payload trio reused by every per-service event triple (log rotation,
// game image fetch, Steam refresh, cache snapshot, operation-history cleanup,
// performance optimization, dashboard cache warmer). Lifecycle events are ALWAYS
// emitted; the run's row decides whether the frontend displays a card.

export interface ScheduledRunStartedEvent extends OperationEvent {
  serviceKey: string;
}

export interface ScheduledRunProgressEvent extends OperationEvent {
  serviceKey: string;
  status: OperationStatus;
  percentComplete: number;
}

export interface ScheduledRunCompleteEvent extends OperationEvent {
  stageKey: string;
  serviceKey: string;
  success: boolean;
  /**
   * True when the user stopped the run rather than it failing. The completion handler reads this
   * to pick the canceled status, which is why a stopped scheduled run reads gray and not red.
   */
  canceled?: boolean;
  percentComplete: number;
  error?: string;
  /**
   * Terminal status. A skipped run reports success:true here, so this is the only field that
   * tells a run which did nothing apart from one which finished its work.
   */
  status?: OperationStatus;
}

// ============================================================================
// Unified Activity / Presence (one event drives every green status dot)
// ============================================================================
// Full-snapshot payload: `activities` lists every currently-active entity across all domains.
// An entity absent from the list is inactive. `revision` is a server-monotonic counter — the
// consumer keeps the highest seen and ignores older snapshots (reorder guard). Rich per-domain
// channels (DownloadSpeedUpdate, SessionLastSeenUpdated, daemon lifecycle, etc.) are unchanged;
// only the dots read this event.
export type ActivityDomain =
  | 'schedule'
  | 'operation'
  | 'userSession'
  | 'prefillSession'
  | 'persistentContainer'
  | 'integration'
  | 'download';

export type ActivityAspect = 'running' | 'present' | 'authenticated' | 'connected' | 'downloading';

export interface ActivityItem {
  domain: ActivityDomain;
  key: string;
  aspect: ActivityAspect;
  isActive: boolean;
  activeCount: number;
  /** Required for download items; other activity domains do not carry a server-owned lifetime. */
  activeUntilUtc?: string;
}

export interface ActivitySnapshotEvent {
  revision: number;
  downloadStreamId: string;
  downloadRevision: number;
  activities: ActivityItem[];
}

// Two XboxMappingService call sites share this event name with different payloads: the daemon
// catalog merge sends { source: 'xbox-daemon-catalog', newMappings, newPatterns } (newly
// discovered games and newly stored CDN URL fragments; no running total like Epic), and download
// resolution sends { source: 'xbox-download-resolution', resolvedCount } with neither count.
export interface XboxGameMappingsUpdatedEvent {
  source: string;
  newMappings?: number;
  newPatterns?: number;
  resolvedCount?: number;
}

export interface EvictionScanStartedEvent extends OperationEvent {
  /** @deprecated use stageKey instead. The C# records never emit this. */
  message?: string;
}

export interface EvictionScanProgressEvent extends OperationEvent {
  status: OperationStatus;
  /** @deprecated use stageKey instead. The C# records never emit this. */
  message?: string;
  percentComplete: number;
  processed: number;
  totalEstimate: number;
  evicted: number;
  unEvicted: number;
}

/**
 * True when a terminal event reports a run that was declined before it started. Such a run
 * reports `success: true`, so a `!success` guard lets it through. Listeners that refetch on
 * completion must ignore it: nothing ran, so nothing changed, and the refetch is pure cost at
 * the moment the machine is busiest.
 */
export function isSkippedRun(event: { status?: OperationStatus }): boolean {
  return event.status === 'skipped';
}

/**
 * A table key a failed reset can name. The corruption cache is two server tables that its progress
 * reports label `CorruptionEvidence`, so its failed ending names the two tables instead.
 */
export type ResetTableKey =
  | DatabaseResetTableId
  | 'CachedCorruptionDetections'
  | 'CachedCorruptionScans';

/**
 * True when a database reset ended failed after naming one of `tables`. Its delete can still have
 * committed (the commit reply was lost), so a reader of those tables reads them again.
 */
export function failedResetIncludes(
  event: DatabaseResetProgressEvent,
  tables: readonly ResetTableKey[]
): boolean {
  return (
    event.status === 'failed' &&
    tables.some((table: ResetTableKey) => event.resetTables?.includes(table) === true)
  );
}
export interface EvictionScanCompleteEvent extends OperationEvent {
  stageKey: string;
  success: boolean;
  /** @deprecated use stageKey instead. The C# records never emit this. */
  message?: string;
  processed: number;
  evicted: number;
  unEvicted: number;
  error?: string;
  canceled?: boolean;
  /**
   * Terminal status. A run declined before it started reports success:true here, so this is the
   * only field separating it from one that finished its work.
   */
  status?: OperationStatus;
  /** True when the scan was declined before it did any work; the C# record sets it with success. */
  skipped?: boolean;
}

export type CacheSizeScanStartedEvent = OperationEvent;

export interface CacheSizeScanProgressEvent extends OperationEvent {
  status: OperationStatus;
  percentComplete: number;
  directoriesScanned: number;
  totalDirectories: number;
  totalFiles: number;
  totalBytes: number;
}

export interface CacheSizeScanCompleteEvent extends OperationEvent {
  stageKey: string;
  success: boolean;
  totalFiles: number;
  totalBytes: number;
  formattedSize?: string;
  error?: string;
  canceled?: boolean;
  /**
   * Terminal status. A run declined before it started reports success:true here, so this is the
   * only field separating it from one that finished its work.
   */
  status?: OperationStatus;
}

/** How a run shows while it is live: a full card, a background row, or nothing at all. */
export type RunVisibility = 'card' | 'background' | 'hidden';

/** A locale key and the values its sentence names: a run's warning or a failed run's reason. */
export interface RunWarning {
  stageKey: string;
  context: StageContext;
}

/**
 * One tracked operation as the server sees it, pushed as `OperationUpdated` on every state change
 * and listed by `GET /api/operations/runs`. It is the only thing that opens or ends a run card;
 * the per-type lifecycle events only fill in the text a card shows.
 */
export interface OperationRun {
  operationId: string;
  /** Backend OperationType wire string (camelCase), e.g. 'evictionScan'. */
  operationType: string;
  name: string;
  /** The game, service or other target the run works on, when its name carries one. */
  target?: string | null;
  /** The schedule whose run this is (for example 'cacheReconciliation'); the browser names the run by that schedule's card title. */
  scheduleKey?: string | null;
  status: OperationStatus;
  visibility: RunVisibility;
  percentComplete: number;
  /** A stage key for most producers; plain English for a few. */
  message: string;
  /** Set only when status is 'failed'. */
  error?: string | null;
  /** The datasource a failed log processing run stopped on; the values its error key's text names. */
  failedDatasource?: string | null;
  /**
   * The datasource a log removal or a waiting request for one works in, or the one a cache clear was
   * asked for; null for a clear of all datasources and for every other run.
   */
  datasource?: string | null;
  /** The database error that stopped it, when there was one. */
  databaseError?: string | null;
  /** Display name of the operation this one is parked behind; null when unknown. */
  blockedByName?: string | null;
  /** Wire type of the operation this run waits behind (the same strings as operationType); the browser names the blocker by that type's card title. */
  blockedByOperationType?: string | null;
  /** The target that blocker works on, shown beside its translated name. */
  blockedByTarget?: string | null;
  /** The scope kind of blockedByTarget, the same values as targetKind; null when the blocker's scope is bulk. */
  blockedByTargetKind?: string | null;
  /** The datasource that blocker works in when it is a log removal or the clear of one datasource; null otherwise. */
  blockedByDatasource?: string | null;
  /** The scan mode a structural corruption scan or a game detection runs in; the browser names it beside the waiting line's title. */
  scanMode?: StructuralScanMode | null;
  /** True when this run waits behind a full cache repair, whose operation type is cache clearing. */
  blockedByFullRepair?: boolean;
  /** True when a download writing to the cache holds this waiting run back; the line then says it waits for downloads unless a blocker is named. */
  waitingForDownload?: boolean;
  /** The miss threshold of a repeated-miss corruption scan; null for every other run, a structural scan included. */
  scanThreshold?: number | null;
  /** The lookback window, in days, of a repeated-miss corruption scan; null for every other run, a structural scan included. */
  scanLookbackDays?: number | null;
  previousOperationId?: string | null;
  parentOperationId?: string | null;
  /**
   * On a run that handed its work on (its terminal row, and snapshot rows until it is reaped): the
   * END of the handoff chain, the operation now doing the work.
   */
  nextOperationId?: string | null;
  /** What the run left undone, each a locale key and the values its text names; empty when nothing. */
  warnings?: RunWarning[] | null;
  /** A failed run's key and the values its sentence names; absent for every other run. */
  failureReason?: RunWarning | null;
  /** A kept ending: the server keeps it until someone closes it. */
  retained?: boolean;
  /** The final row after someone closed a kept ending; the card leaves on every screen. */
  closed?: boolean;
  /** Failures in a row of this run's schedule, on its kept ending. */
  consecutiveFailures?: number;
  /** A later run of the schedule succeeded while this kept failure was on screen. */
  latestRunSucceeded?: boolean;
  /** Scheduled prefill's per-platform schedule id; null for every other run. */
  scheduleId?: string | null;
  /** Scheduled prefill's platform, the same value the prefill events send as `serviceId`. */
  serviceId?: string | null;
  /** A pass of the live log ingest: never drawn while it runs and never keeps a button busy. */
  liveIngest?: boolean;
  /** A mapping sign-in run: its kept failure never shares its schedule's failure card. */
  integrationLogin?: boolean;
  /** The auth session whose browser alone draws this run; absent for everyone. */
  ownerSessionId?: string | null;
  /** Revision of the run's first terminal row, the order endings are kept in; null while live. */
  completedRevision?: number | null;
  /** The run ended but the cache repair it owes is still running. */
  repairing?: boolean;
  /** Why the run's cache repair gave up after its last attempt; null when it did not fail. */
  repairError?: string | null;
  /** The failed repair's key and the values its sentence names; absent when no repair failed with key values. */
  repairFailureReason?: RunWarning | null;
  /** The startup repair that checks every cache file, not one tied to a job. */
  fullRepair?: boolean;
  /** ISO timestamp. */
  startedAt: string;
  revision: number;
  /** True while the run waits for the log file lock with no tracked operation holding it. */
  waitingForLogLock?: boolean;
  /** Typed scope kind for the run's target ('steam', 'epic', 'named', or 'service'); null when none. A waiting run sends the scope it asked for. */
  targetKind?: string | null;
  /** Typed scope key paired with targetKind; null when targetKind is null. */
  targetKey?: string | null;
  /** UTC ISO timestamp until which a finished cache file count's stored result stays usable; null otherwise. */
  resultExpiresAt?: string | null;
  /** Cache files deleted by a finished removal run; null while live or when absent. */
  filesDeleted?: number | null;
  /** Cache bytes freed by a finished removal run; null while live or when absent. */
  bytesFreed?: number | null;
}

/** `GET /api/operations/runs`: every run the server still tracks, captured at `revision`. */
export interface OperationRunsSnapshot {
  runs: OperationRun[];
  revision: number;
}

export interface NotificationDisplayModeChangedEvent {
  mode: NotificationDisplayMode;
}

export interface EvictionRemovalStartedEvent extends OperationEvent {
  stageKey: string;
  /** @deprecated use stageKey instead */
  message?: string;
  gameName?: string;
  steamAppId?: string;
  epicAppId?: string;
  // The Blizzard, Riot or Xbox game key of a named removal; null when it was sent without one.
  gameKey?: string | null;
}

export interface EvictionRemovalProgressEvent extends OperationEvent {
  status?: OperationStatus;
  /** @deprecated use stageKey instead */
  message?: string;
  percentComplete?: number;
  downloadsRemoved?: number;
  logEntriesRemoved?: number;
}

export interface EvictionRemovalCompleteEvent extends OperationEvent {
  stageKey: string;
  success: boolean;
  /** @deprecated use stageKey instead */
  message?: string;
  canceled?: boolean;
  downloadsRemoved?: number;
  logEntriesRemoved?: number;
  error?: string;
}
