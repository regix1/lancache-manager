// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/**
 * Types for the unified notification system.
 * These types are used throughout the notification context, handlers, and UI components.
 */

import type {
  OperationStatus,
  NotificationVariant,
  TerminalOperationStatus
} from '../../types/operations';
import type { CorruptionDetectionMethod, CorruptionScanCoverage } from '../../types';
import type { RunDetail } from './runStore';
import type {
  StructuralBaselineStatus,
  StructuralEffectiveScanMode,
  StructuralScanMode
} from '../../types/corruptionScan';
import type { RemoveJumpKind } from '../../utils/removeJump';

/**
 * All possible notification types in the system.
 * Each type corresponds to a specific operation or event.
 */
export type NotificationType =
  | 'log_processing'
  | 'cache_clearing'
  | 'log_removal'
  | 'service_removal'
  | 'game_removal'
  | 'corruption_removal'
  | 'corruption_detection'
  | 'database_reset'
  | 'depot_mapping'
  | 'game_detection'
  | 'data_import'
  | 'epic_game_mapping'
  | 'epic_catalog_update'
  | 'xbox_game_mapping'
  | 'xbox_catalog_update'
  | 'battle_net_game_mapping'
  | 'riot_game_mapping'
  | 'eviction_scan'
  | 'eviction_removal'
  | 'cache_size_scan'
  | 'scheduled_prefill'
  | 'log_rotation'
  | 'game_image_fetch'
  | 'cache_snapshot'
  | 'operation_history_cleanup'
  | 'dashboard_cache_warmer'
  | 'bulk_removal'
  | 'prefill_login'
  | 'download_history_upgrade'
  | 'unmapped_file_removal'
  | 'cache_file_count'
  | 'steam_session_error'
  | 'cache_repair'
  | 'generic';

/**
 * Possible states for a notification. Aligned with the canonical backend
 * `OperationStatus` so SignalR status fields can flow through unchanged.
 * Consumers that only care about the narrower "running | completed | failed"
 * triple continue to work because those three values are still members.
 * `repairing` exists only on a card: the run ended and its cache repair still runs.
 */
export type NotificationStatus = OperationStatus | 'repairing';

/**
 * How a run ended, as far as this browser can tell. `gone` means the server no longer tracks the
 * run and never told this browser how it ended (it was reaped while the page was away).
 */
export interface NotificationTerminal {
  operationId: string;
  status: TerminalOperationStatus | 'gone';
  error?: string;
  /** The run completed with a warning (it left something undone). */
  warned?: boolean;
}

/** Whether a running notification has a known progress denominator. */
export type NotificationProgressMode = 'determinate' | 'indeterminate';

/**
 * Unified notification data structure.
 * Represents all types of notifications in the system with a common interface.
 */
export interface UnifiedNotification {
  controlOnly?: boolean;
  /** A repairing card the user hid: only its compact strip segment shows. */
  stripOnly?: boolean;
  /** Unique identifier for this notification */
  id: string;
  /** The type of operation this notification represents */
  type: NotificationType;
  /** Current status of the operation */
  status: NotificationStatus;
  /** Progress percentage (0-100) for operations that support progress tracking */
  progress?: number;
  /** Explicit progress semantics; numeric progress remains for legacy determinate cards. */
  progressMode?: NotificationProgressMode;
  /** Text equivalent of the visible progress metrics for assistive technology. */
  progressAriaValueText?: string;
  /** Primary message displayed to the user */
  message: string;
  /** Secondary detail message with additional information */
  detailMessage?: string;
  /** Timestamp when the operation started */
  startedAt: Date;
  /** Typed scope kind from a finished count run row, used by its Remove button. */
  targetKind?: RemoveJumpKind;
  /** Typed scope key paired with targetKind. */
  targetKey?: string;
  /** The datasource the run was asked for, copied from its row; absent on a cache clear of all datasources. */
  datasource?: string;
  /** UTC ISO timestamp until which a finished count's stored result stays usable. */
  resultExpiresAt?: string;
  /** Number of queued items still waiting behind the active item of a bulk removal. */
  queuedLeft?: number;

  /** Type-specific details for the notification */
  details?: {
    // For log_processing
    mbProcessed?: number;
    mbTotal?: number;
    entriesProcessed?: number;
    estimatedTime?: string;
    datasourceName?: string;

    // For cache_clearing
    filesDeleted?: number;
    directoriesProcessed?: number;
    bytesDeleted?: number;
    /** The operation doing the work now: the id a cancel or a status request targets. */
    operationId?: string;
    /**
     * Every operation id merged into this run card, oldest first, its current one included. A
     * caller holding an older id (a batch item, a cancel answer) finds the card through it.
     */
    operationIds?: string[];
    /**
     * The kept endings this card closes on the server when it is dismissed: a kept run card lists
     * its own id, a bulk card the kept runs folded under it. Present and non-empty means the
     * dismiss asks the server first.
     */
    closeOperationIds?: string[];
    eventEpoch?: string;
    eventSequence?: number;
    daemonInstanceId?: string;
    stage?: string;
    recovering?: boolean;
    connectionRecovering?: boolean;
    scheduleId?: string;
    scheduleName?: string;
    /** Scheduled prefill's run-level operation, the container of this per-platform card. */
    runOperationId?: string;
    /** The run this phase belongs to; the phase draws no card of its own. */
    parentOperationId?: string | null;
    /** First cancel click sent; second click force-kills. */
    cancelRequested?: boolean;
    cancelPending?: boolean;
    /** Set after cancel/force-kill API call was invoked for this notification. */
    cancelSent?: boolean;
    canceling?: boolean;

    // For service_removal
    service?: string;
    filesProcessed?: number;
    linesProcessed?: number;
    linesRemoved?: number;

    // For game_removal
    steamAppId?: number;
    gameName?: string;
    epicAppId?: string;
    // Blizzard, Riot or Xbox game key: two Xbox editions can share a gameName.
    gameKey?: string;
    bytesFreed?: number;
    logEntriesRemoved?: number;
    /**
     * Notification types this bulk card's own items emit (a cache batch mixing
     * game and service items lists both). While the card runs, a per-item card of
     * one of these types is skipped so each item does not add a second card
     * beside the batch card. A batch whose items emit a type not in this list -
     * or any other running batch - never suppresses it.
     */
    itemTypes?: NotificationType[];
    /**
     * Operation id of the batch item currently in flight, parked or running. Item types are
     * shared - two batches, or a batch and a removal started from a page, can produce the same
     * one - so this is what proves a queue event belongs to THIS batch rather than merely
     * matching a type it declared. Cleared between items. It is deliberately not
     * `details.operationId`: that field puts the card's X on the server-cancel path, and a
     * batch card cancels its run through the client queue instead.
     */
    currentOperationId?: string;
    /**
     * Every item operation id this batch card has owned, kept after the batch ends, so an item's
     * run stays folded inside the batch card (never its own card) for as long as it is tracked.
     */
    itemOperationIds?: string[];
    /**
     * An item failed before the server answered with an operation id. That failure can be closed
     * nowhere else, so the batch card stays until it is closed here.
     */
    failedWithoutRun?: boolean;
    /**
     * True while the batch has sent its current item's request and has not learned that item's
     * operation id yet. The queue announces a parked operation from inside the request, so the
     * push can reach the card before the response does, and for that one round trip an empty
     * `currentOperationId` still means "this could be mine". Once the request is answered an
     * empty id means the batch has nothing to claim.
     */
    itemRequestPending?: boolean;

    // For depot_mapping
    totalMappings?: number;
    processedMappings?: number;
    mappingsApplied?: number;
    percentComplete?: number;
    isProcessing?: boolean;
    downloadsUpdated?: number;

    // For game_detection
    scanType?: 'full' | 'incremental';
    totalGamesDetected?: number;
    totalServicesDetected?: number;

    // For corruption detection
    detectionMethod?: CorruptionDetectionMethod;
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
    detectionCounts?: Record<string, number>;
    coverage?: CorruptionScanCoverage | null;

    // For generic notifications
    notificationType?: NotificationVariant;
    /**
     * Schedules-page serviceKey that owns this toast (e.g. the Run Now acknowledgment), so the
     * card's notification style applies to it the same as to the run's own lifecycle events.
     */
    serviceKey?: string;

    // For data_import
    recordsImported?: number;
    recordsSkipped?: number;
    recordsErrors?: number;
    totalRecords?: number;

    // Cancellation flag
    canceled?: boolean;
    /** The job ended and its cache repair still runs, so no cancel can reach the card. */
    repairing?: boolean;
    /** The run's cache repair gave up; the card offers Retry. */
    repairFailed?: boolean;
  };

  /** Error message when status is 'failed' */
  error?: string;
}

/**
 * Context type for the notifications provider.
 * Provides access to notifications state and mutation functions.
 */
/** The cards the browser owns itself; every run card comes from the server's run rows. */
export type LocalNotificationType = 'generic' | 'bulk_removal';

export type LocalNotificationInput = Omit<UnifiedNotification, 'id' | 'startedAt' | 'type'> & {
  type: LocalNotificationType;
};

export interface NotificationsContextType {
  /** Every card on screen: run cards first, then the browser's own cards. */
  notifications: UnifiedNotification[];
  /**
   * Every live run the server tracks, Hidden ones included, drawn or not: what keeps a page's own
   * buttons busy until the run ends. A phase folded under a parent run is left out.
   */
  runs: UnifiedNotification[];
  /**
   * Every run whose job ended while its cache repair still runs, folded and Hidden ones included:
   * what a page whose data the repair changes waits on before it reloads.
   */
  repairingRuns: UnifiedNotification[];
  /**
   * Adds a card the browser owns itself.
   * @param notification - The card data (id and startedAt are generated automatically)
   * @returns The generated notification ID
   */
  addNotification: (notification: LocalNotificationInput) => string;
  /**
   * Updates an existing notification. A card the browser owns merges the patch. A run card takes
   * only the cancel flags and a `canceling` status: the server owns the rest of a run's state.
   * @param id - The notification ID to update
   * @param updates - Partial notification data to merge, or a function handed the live
   * notification that returns it. Use the function form for a read-modify-write of a nested
   * object such as `details`, which merges only at the top level: it reads the current card
   * rather than a snapshot taken before the caller's own earlier writes landed.
   */
  updateNotification: (
    id: string,
    updates:
      | Partial<UnifiedNotification>
      | ((notification: UnifiedNotification) => Partial<UnifiedNotification>)
  ) => void;
  /**
   * Removes a notification immediately without animation.
   * @param id - The notification ID to remove
   * @param closedOperationIds - The kept endings the server confirmed closed for this card; their
   * later `closed` rows then change nothing
   */
  removeNotification: (id: string, closedOperationIds?: string[]) => void;
  /**
   * Hides a live run card on this screen until the next row for its run. Offered only while the
   * server is unreachable; the run stays in `runs`.
   */
  hideNotification: (id: string) => void;
  /**
   * True while any removal in REMOVAL_TYPES is running or canceling.
   * Used by the cache delete-mode switch, the cache-clear queue tooltip, corruption scan and
   * history controls, and log-file refresh and deletion (not individual removal start buttons).
   */
  isAnyRemovalRunning: boolean;
  /**
   * Schedules a card the browser owns to leave after the one popup time.
   * Respects the user's "Keep Notifications Visible" preference: while it is on when the time
   * ends, the card stays.
   * A run card waits the same time in the provider, not here; a failed bulk card never leaves on
   * a timer.
   */
  scheduleAutoDismiss: (notificationId: string) => void;
  /**
   * Resolves when the run ends: at once for a run that already ended, following a promotion to the
   * operation that did the work, and `gone` for a run the server no longer knows. No timeout.
   */
  waitForRunEnd: (operationId: string, signal?: AbortSignal) => Promise<NotificationTerminal>;
}

// ============================================================================
// Handler Factory Types
// ============================================================================

/**
 * Hands a detail patch for one run to the store. `build` is called with the card currently drawn
 * for that run, so a getter that reads the existing card sees it; a `null` result changes nothing.
 */
export type DispatchDetail = (
  operationId: string,
  build: (existing: UnifiedNotification | undefined) => RunDetail | null,
  source: 'event' | 'completion'
) => void;

// ============================================================================
// Notification Registry Types
// ============================================================================

/**
 * The SignalR payload a lifecycle config reads. Entries that name their concrete
 * event interface get every field checked; the handler plumbing, which forwards
 * configs without knowing the type, uses the `any` default.
 */
// eslint-disable-next-line @typescript-eslint/no-explicit-any
type LifecycleEvent = any;

/**
 * Configuration for a started event handler within a registry entry.
 */
export interface RegistryStartedConfig<TEvent = LifecycleEvent> {
  /** Default message shown when the operation starts */
  defaultMessage: string;
  /** Optional function to get a custom message from the event */
  getMessage?: (event: TEvent) => string;
  /** Optional function to get notification details from the event */
  getDetails?: (event: TEvent) => UnifiedNotification['details'];
  /**
   * Progress semantics for the card this event describes. Left unset the card shows the run's
   * percentage, which reads as a bar frozen at zero for an operation that starts by waiting on a
   * person; such an operation sets 'indeterminate' so the card sweeps until real progress arrives.
   */
  progressMode?: UnifiedNotification['progressMode'];
}

/**
 * Configuration for a progress event handler within a registry entry.
 */
export interface RegistryProgressConfig<TEvent = LifecycleEvent> {
  /** Function to get the progress message from the event */
  getMessage: (event: TEvent) => string;
  /** Function to get progress percentage (0-100) from the event */
  getProgress: (event: TEvent) => number | undefined;
  /** Optional secondary progress metrics shown below the stable primary message. */
  getDetailMessage?: (event: TEvent) => string | undefined;
  /** Optional determinate/indeterminate override for phase-aware operations. */
  getProgressMode?: (event: TEvent) => NotificationProgressMode | undefined;
  /** Optional textual equivalent of the progress state. */
  getProgressAriaValueText?: (event: TEvent) => string | undefined;
  /** Function to get the status from the event */
  getStatus: (event: TEvent) => string | undefined;
  /** Message to show on completion */
  getCompletedMessage?: (event: TEvent) => string;
  /** Message to show on error */
  getErrorMessage?: (event: TEvent) => string;
  /** Optional function to get notification details from the event */
  getDetails?: (event: TEvent) => UnifiedNotification['details'];
}

/**
 * Configuration for a completion event handler within a registry entry.
 */
export interface RegistryCompleteConfig<TEvent = LifecycleEvent> {
  /** Gate for an announcement: an event it rejects raises no card */
  shouldDisplay?: (event: TEvent) => boolean;
  /** Optional function to get the success message */
  getSuccessMessage?: (event: TEvent, existing?: UnifiedNotification) => string;
  /** Optional function to get success details */
  getSuccessDetails?: (
    event: TEvent,
    existing?: UnifiedNotification
  ) => UnifiedNotification['details'];
  /** Optional function to get the canceled message */
  getCanceledMessage?: (event: TEvent, existing?: UnifiedNotification) => string;
  /** Optional function to get canceled details */
  getCanceledDetails?: (
    event: TEvent,
    existing?: UnifiedNotification
  ) => UnifiedNotification['details'];
  /**
   * Optional function to get detail message (shown below main message). An entry that configures
   * one owns the finished card's detail line, so returning undefined clears it; an eviction scan
   * keeps its existing line instead, because its line is the warning its detection phase left.
   */
  getDetailMessage?: (event: TEvent) => string | undefined;
  /** Optional function to get the failure message */
  getFailureMessage?: (event: TEvent) => string;
  /**
   * Fixed outcome for an entry whose single event IS the whole lifecycle. Such a payload reports
   * no `success` field, because there was no run to report on, so the entry states what its event
   * always means.
   */
  succeeded?: boolean;
}

/**
 * How the X button cancels a notification.
 *   - 'serverOp': cancelable server operation (soft-cancel → force-kill) through
 *     `details.operationId`, which every run card carries from its first row; a
 *     card without one (a sign-in card before its challenge) shows no X.
 *   - 'clientQueue': client-side bulk queue (flag flip only; the
 *     BulkRemovalProvider's always-mounted cascade effect performs the cancel).
 *   - 'none': not cancelable (no X button shown).
 */
export type CancelKind = 'serverOp' | 'clientQueue' | 'none';

/**
 * Simple recovery: a single GET to a per-type status endpoint whose answer fills in the text and
 * details of a run card that has had no event yet (after a reload or a reconnect). It never opens,
 * ends or restyles a card: the server's run rows do that.
 *
 * The generic `TData` is the REST response DTO. `isProcessing`/`createNotification` read REST
 * snake_case/camelCase fields directly and MUST NOT be normalized against the SignalR event
 * property names (a field can cross both boundaries with different casing).
 */
export type StageContext = Record<string, string | number | boolean | null>;

type RecoveryTranslationValidation =
  | {
      kind: 'stageKey';
      cases: readonly { stageKey: string; context: StageContext }[];
    }
  | { kind: 'dedicated' };

interface SimpleRecoveryBase<TData> {
  kind: 'simple';
  /** Data-driven classification consumed by validate-stage-keys.mjs. */
  translationValidation: RecoveryTranslationValidation;
  apiEndpoint: string;
  isProcessing: (data: TData) => boolean;
}

/**
 * How many runs this type's status endpoint describes. A singleton type maps its one run from
 * `createNotification`; a type that runs one operation per entity names them itself in
 * `recoverCards`, each carrying its `details.operationId`, because the response is what knows
 * which entities are running.
 */
export type SimpleRecoveryConfig<TData = unknown> = SimpleRecoveryBase<TData> &
  (
    | {
        createNotification: (
          data: TData
        ) => Omit<UnifiedNotification, 'id' | 'type' | 'status' | 'startedAt'>;
        recoverCards?: never;
      }
    | {
        createNotification?: never;
        recoverCards: (
          data: TData
        ) => Omit<UnifiedNotification, 'id' | 'type' | 'status' | 'startedAt'>[];
      }
  );

/**
 * Marker recovery: this type is served by the single
 * `/api/cache/removals/active` batch fetch (one GET covering game_removal,
 * service_removal, corruption_removal, eviction_removal). The runner issues the
 * batch fetch exactly once for the whole group.
 */
interface CacheRemovalsBatchRecoveryConfig {
  kind: 'cacheRemovalsBatch';
}

/** No recovery (special toasts / types with no status endpoint). */
interface NoRecoveryConfig {
  kind: 'none';
}

/** Discriminated recovery union for a registry entry. */
export type RecoveryConfig =
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  SimpleRecoveryConfig<any> | CacheRemovalsBatchRecoveryConfig | NoRecoveryConfig;

/**
 * Cancel wiring for a registry entry, as a type-level constraint that pairs
 * `cancelKind` with `cancelTooltipKey`:
 *   - `cancelKind: 'none'` → no tooltip key (the X button is never shown).
 *   - any other `cancelKind` → `cancelTooltipKey` is REQUIRED, so a cancelable
 *     entry can never compile without the tooltip key that
 *     `UniversalNotificationBar` needs to render its cancel button.
 */
type CancelWiring =
  | { cancelKind: 'none'; cancelTooltipKey?: never }
  | {
      cancelKind: Exclude<CancelKind, 'none'>;
      cancelTooltipKey: string;
    };

/**
 * Declarative registry entry describing a notification type: the per-type SignalR events that
 * supply a run card's text and progress, plus cancel + recovery wiring. A run card itself opens
 * and ends on the server's run rows, never on these events.
 */
export type NotificationRegistryEntry = CancelWiring & {
  /** The notification type */
  type: NotificationType;
  /** Recovery wiring (discriminated union). */
  recovery: RecoveryConfig;
  /**
   * SignalR event names for the lifecycle phases this type actually has. An entry
   * that declares none is metadata-only (cancel + recovery); the handler loop skips
   * it and its card is created by client code instead. An entry whose single event
   * carries the whole lifecycle declares only `complete`.
   */
  events?: {
    started?: string;
    progress?: string;
    complete: string;
  };
  /** Configuration for the started handler (standard entries only) */
  started?: RegistryStartedConfig;
  /** Configuration for the progress handler (standard entries only) */
  progress?: RegistryProgressConfig;
  /** Configuration for the completion handler (optional for types without a separate complete event) */
  complete?: RegistryCompleteConfig;
};
