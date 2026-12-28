// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type {
  ProcessingProgressEvent,
  LogRemovalProgressEvent,
  LogRemovalCompleteEvent,
  GameRemovalProgressEvent,
  ServiceRemovalProgressEvent,
  CorruptionRemovalStartedEvent,
  CorruptionRemovalCompleteEvent,
  GameDetectionStartedEvent,
  GameDetectionProgressEvent,
  GameDetectionCompleteEvent,
  CorruptionDetectionStartedEvent,
  CorruptionDetectionProgressEvent,
  CorruptionDetectionCompleteEvent,
  DatabaseResetProgressEvent,
  DatabaseResetTableId,
  CacheClearProgressEvent,
  CacheClearCompleteEvent,
  ScheduledPrefillProgressEvent,
  DataImportStartedEvent,
  DataImportProgressEvent,
  DataImportCompleteEvent,
  EpicGameMappingsUpdatedEvent,
  XboxGameMappingsUpdatedEvent
} from '../SignalRContext/types';
import type { StageContext } from './types';
import i18n from '@/i18n';
import { classifyRemovalKind, removalStageKey, withRemovalIdentity } from './removalKind';
import { formatBytes, formatCount, formatPercent } from '@/utils/formatters';
import { formatServiceLabel } from '@utils/serviceDisplayName';
import { formatCorruptionProgress, structuralStartingKey } from './corruptionProgress';
import {
  GENERIC_COMPLETION_I18N_KEY,
  GENERIC_FAILURE_I18N_KEY,
  GENERIC_SKIPPED_I18N_KEY
} from './constants';

type GameDetectionInterpolation = Record<string, string | number | boolean | null>;

export function detectionErrorDetail(event: {
  context?: Record<string, unknown> | null;
}): string | undefined {
  // A detection that ended on its own reason key sends that key; only a failure with no key sends text.
  const stageKey = event.context?.detectionStageKey;
  if (typeof stageKey === 'string' && stageKey.trim()) return i18n.t(stageKey);
  const error = event.context?.detectionError;
  if (typeof error !== 'string' || !error.trim()) return undefined;
  return i18n.t('signalr.gameDetect.error.fatal');
}

/** Merge SignalR/API context with top-level detection counts for i18n interpolation. */
export function buildGameDetectionInterpolation(
  context?: GameDetectionInterpolation | null,
  extras?: { totalGamesDetected?: number; newGamesCount?: number }
): GameDetectionInterpolation {
  return {
    totalGamesDetected: context?.totalGamesDetected ?? extras?.totalGamesDetected ?? 0,
    newGamesCount: context?.newGamesCount ?? extras?.newGamesCount ?? 0,
    ...(context ?? {})
  };
}

/**
 * Detail message formatter functions for notification events.
 * These extract inline message generation logic into reusable, testable functions.
 */

// ============================================================================
// Log Processing
// ============================================================================

/**
 * Formats the primary message for log processing progress.
 * Shows MB processed of total MB.
 * @param event - The processing progress event from SignalR
 * @returns Formatted message string
 */
export const formatLogProcessingMessage = (event: ProcessingProgressEvent): string => {
  return i18n.t('signalr.logProcessing.progress', {
    mbProcessed: event.mbProcessed?.toFixed(1) || '0',
    mbTotal: event.mbTotal?.toFixed(1) || '0'
  });
};

/**
 * Formats the completion detail message for log processing (simple version).
 * @param entriesProcessed - Number of entries successfully processed
 * @returns Formatted completion message
 */
export const formatLogProcessingCompletionMessage = (entriesProcessed?: number): string => {
  return i18n.t('signalr.logProcessing.completedEntries', {
    entriesProcessed: entriesProcessed?.toLocaleString() || '0'
  });
};

/**
 * Formats the detailed log processing completion message with timing info.
 * @param entriesProcessed - Number of log entries processed
 * @param linesProcessed - Number of lines processed
 * @param elapsed - Elapsed time in minutes
 * @returns Formatted completion message with timing info
 */
export const formatLogProcessingDetailMessage = (
  entriesProcessed?: number,
  linesProcessed?: number,
  elapsed?: number
): string => {
  return i18n.t('signalr.logProcessing.completedDetail', {
    entriesProcessed: entriesProcessed?.toLocaleString() || '0',
    linesProcessed: linesProcessed?.toLocaleString() || '0',
    elapsed: elapsed?.toFixed(1) || '0'
  });
};

// Recovery Message Formatters (for recovery.ts)
// ============================================================================

/**
 * Formats the log processing recovery message.
 * @param mbProcessed - Megabytes processed so far
 * @param mbTotal - Total megabytes to process
 * @returns Formatted message string
 */
export const formatLogProcessingRecoveryMessage = (
  mbProcessed?: number,
  mbTotal?: number,
  datasourceName?: string | null
): string => {
  return i18n.t(
    datasourceName ? 'signalr.logProcessing.progressSource' : 'signalr.logProcessing.progress',
    {
      datasourceName,
      mbProcessed: mbProcessed?.toFixed(1) || '0',
      mbTotal: mbTotal?.toFixed(1) || '0'
    }
  );
};

/**
 * Formats the log processing recovery detail message.
 * The total line count is no longer known mid-run (the Rust processor's
 * line-counting pre-pass was removed), so only entries are shown.
 * @param entriesProcessed - Entries processed so far
 * @returns Formatted detail message string
 */
export const formatLogProcessingRecoveryDetailMessage = (entriesProcessed?: number): string => {
  return i18n.t('signalr.logProcessing.recoveryDetail', {
    entriesProcessed: entriesProcessed?.toLocaleString() || '0'
  });
};

// ============================================================================
// Log Removal
// ============================================================================

/**
 * Formats the message for log removal progress.
 * Shows service name and optionally lines removed count.
 * @param event - The log removal progress event from SignalR
 * @returns Formatted message string
 */
export const formatLogRemovalProgressMessage = (event: LogRemovalProgressEvent): string => {
  const linesRemoved = event.linesRemoved || 0;
  if (linesRemoved > 0) {
    return i18n.t('signalr.logRemoval.progressWithCount', {
      service: formatServiceLabel(event.service),
      linesRemoved: linesRemoved.toLocaleString()
    });
  }
  return event.stageKey
    ? i18n.t(event.stageKey, labelService(event.context ?? {}))
    : i18n.t('signalr.logRemoval.processingDatasource', {
        service: formatServiceLabel(event.service),
        datasourceName: event.datasource ?? ''
      });
};

/**
 * Formats the success message for log removal completion.
 * @param event - The log removal complete event from SignalR
 * @returns Formatted success message string
 */
export const formatLogRemovalCompleteMessage = (event: LogRemovalCompleteEvent): string => {
  return event.stageKey
    ? i18n.t(event.stageKey, labelService(event.context ?? {}))
    : i18n.t(GENERIC_COMPLETION_I18N_KEY);
};

// ============================================================================
// Game Removal
// ============================================================================

/**
 * Formats the message for game removal progress.
 * @param event - The game removal progress event from SignalR
 * @returns Formatted message string
 */
export const formatGameRemovalProgressMessage = (event: GameRemovalProgressEvent): string => {
  const kind = classifyRemovalKind(event);
  const fallbackContext: Record<string, string | number | boolean> = withRemovalIdentity(
    { gameName: event.gameName },
    kind,
    event.steamAppId,
    event.epicAppId
  );
  const fallbackStageKey = removalStageKey(kind);

  return event.stageKey
    ? i18n.t(event.stageKey, event.context ?? fallbackContext)
    : i18n.t(fallbackStageKey, fallbackContext);
};

// ============================================================================
// Service Removal
// ============================================================================

/**
 * Formats the message for service removal progress.
 * @param event - The service removal progress event from SignalR
 * @returns Formatted message string
 */
export const formatServiceRemovalProgressMessage = (event: ServiceRemovalProgressEvent): string => {
  return event.stageKey
    ? i18n.t(event.stageKey, serviceRemovalContext(event))
    : i18n.t('signalr.serviceRemove.starting.default', {
        service: formatServiceLabel(event.serviceName)
      });
};

/**
 * A service removal's stage context for its sentence. The server names the removed service by its key, under
 * `name` for the by-name keys and `service` for the rest; both are drawn as the service's label.
 */
export const serviceRemovalContext = (event: {
  serviceName: string;
  context?: StageContext | null;
}): Record<string, unknown> => ({
  ...labelService(event.context ?? {}),
  name: formatServiceLabel(event.serviceName)
});

// ============================================================================
// Corruption Removal
// ============================================================================

/**
 * Formats the message for corruption removal started.
 * @param event - The corruption removal started event from SignalR
 * @returns Formatted message string
 */
export const formatCorruptionRemovalStartedMessage = (
  event: CorruptionRemovalStartedEvent
): string => {
  return event.stageKey && event.stageKey !== 'signalr.corruptionRemove.starting'
    ? i18n.t(event.stageKey, labelService(event.context ?? {}))
    : i18n.t(
        event.detectionMethod === 'structural'
          ? 'signalr.corruptionRemove.startingStructural'
          : 'signalr.corruptionRemove.starting',
        labelService({ service: event.service })
      );
};

/**
 * Formats the success message for corruption removal completion.
 * @param event - The corruption removal complete event from SignalR
 * @returns Formatted success message string
 */
export const formatCorruptionRemovalCompleteMessage = (
  event: CorruptionRemovalCompleteEvent
): string => {
  return event.stageKey && event.stageKey !== 'signalr.corruptionRemove.success'
    ? i18n.t(event.stageKey, labelService(event.context ?? {}))
    : i18n.t(
        event.detectionMethod === 'structural'
          ? 'signalr.corruptionRemove.successStructural'
          : 'signalr.corruptionRemove.success',
        labelService({ service: event.service })
      );
};

// ============================================================================
// Game Detection
// ============================================================================

/**
 * Formats the message for game detection started.
 * @param event - The game detection started event from SignalR
 * @returns Formatted message string
 */
export const formatGameDetectionStartedMessage = (event: GameDetectionStartedEvent): string => {
  return event.stageKey
    ? i18n.t(event.stageKey, event.context ?? {})
    : i18n.t('signalr.gameDetect.starting.default');
};

/**
 * Formats the progress message for game detection.
 * @param event - The game detection progress event from SignalR
 * @returns Formatted progress message string
 */
export const formatGameDetectionProgressMessage = (event: GameDetectionProgressEvent): string => {
  return event.stageKey
    ? i18n.t(
        event.stageKey,
        buildGameDetectionInterpolation(event.context, {
          totalGamesDetected: event.gamesDetected
        })
      )
    : i18n.t('signalr.gameDetect.scan.inProgress');
};

/**
 * Formats the success message for game detection completion.
 * @param event - The game detection complete event from SignalR
 * @returns Formatted success message string
 */
export const formatGameDetectionCompleteMessage = (event: GameDetectionCompleteEvent): string => {
  const interpolation = buildGameDetectionInterpolation(event.context, {
    totalGamesDetected: event.totalGamesDetected,
    newGamesCount: event.newGamesCount
  });

  // A declined run reports success:true and reaches this success formatter, so the counts below
  // would report a scan that never looked at anything. Its reason travels in `error`.
  if (event.status === 'skipped') {
    return (
      event.error ??
      (event.stageKey ? i18n.t(event.stageKey, interpolation) : i18n.t(GENERIC_SKIPPED_I18N_KEY))
    );
  }

  return event.stageKey
    ? i18n.t(event.stageKey, interpolation)
    : i18n.t('signalr.gameDetect.complete.default', {
        totalGamesDetected: event.totalGamesDetected ?? 0
      });
};

/**
 * Formats the failure message for game detection.
 * @param event - The game detection complete event from SignalR
 * @returns Formatted failure message string
 */
export const formatGameDetectionFailureMessage = (event: GameDetectionCompleteEvent): string => {
  return event.stageKey
    ? i18n.t(
        event.stageKey,
        buildGameDetectionInterpolation(event.context, {
          totalGamesDetected: event.totalGamesDetected,
          newGamesCount: event.newGamesCount
        })
      )
    : i18n.t(GENERIC_FAILURE_I18N_KEY);
};

// ============================================================================
// Corruption Detection
// ============================================================================

/**
 * Formats the message for corruption detection started.
 * @param event - The corruption detection started event from SignalR
 * @returns Formatted message string
 */
export const formatCorruptionDetectionStartedMessage = (
  event: CorruptionDetectionStartedEvent
): string => {
  return event.stageKey &&
    event.stageKey !== 'signalr.corruptionDetect.starting' &&
    event.stageKey !== 'signalr.corruptionDetect.startingStructural'
    ? i18n.t(event.stageKey, event.context ?? {})
    : i18n.t(
        event.detectionMethod !== 'structural'
          ? 'signalr.corruptionDetect.startingRepeatedMiss'
          : structuralStartingKey(event.scanMode)
      );
};

/**
 * Formats the message for corruption detection progress.
 * @param event - The corruption detection progress event from SignalR
 * @returns Formatted message string
 */
export const formatCorruptionDetectionProgressMessage = (
  event: CorruptionDetectionProgressEvent
): string => formatCorruptionProgress(event).message;

/**
 * Formats the success message for corruption detection completion.
 * @param event - The corruption detection complete event from SignalR
 * @returns Formatted success message string
 */
export const formatCorruptionDetectionCompleteMessage = (
  event: CorruptionDetectionCompleteEvent
): string => {
  const count = event.totalCorruptedChunks ?? 0;
  const context = {
    ...(event.context ?? {}),
    count,
    totalCorruptedChunks: count,
    repeatedMissCount: event.detectionCounts?.repeated_miss ?? 0,
    structuralCount: event.detectionCounts?.structural ?? 0
  };
  return event.stageKey && event.stageKey !== 'signalr.corruptionDetect.complete'
    ? i18n.t(event.stageKey, context)
    : i18n.t(
        event.detectionMethod !== 'structural'
          ? 'signalr.corruptionDetect.completeRepeatedMiss'
          : event.scanMode === 'incremental' &&
              (event.effectiveScanMode === 'baseline' ||
                event.context?.effectiveScanMode === 'baseline')
            ? 'signalr.corruptionDetect.completeStructuralBaseline'
            : event.scanMode === 'incremental'
              ? 'signalr.corruptionDetect.completeStructuralIncremental'
              : event.scanMode === 'full'
                ? 'signalr.corruptionDetect.completeStructuralFull'
                : 'signalr.corruptionDetect.completeStructural',
        context
      );
};

/**
 * Formats the failure message for corruption detection.
 * @param event - The corruption detection complete event from SignalR
 * @returns Formatted failure message string
 */
export const formatCorruptionDetectionFailureMessage = (
  event: CorruptionDetectionCompleteEvent
): string => {
  return event.stageKey
    ? i18n.t(event.stageKey, event.context ?? {})
    : i18n.t('signalr.corruptionDetect.failed');
};

// ============================================================================
// Database Reset
// ============================================================================

const DATABASE_RESET_TABLE_LABEL_KEYS: Record<DatabaseResetTableId, string> = {
  BannedPrefillUsers: 'management.sections.data.tables.bannedPrefillUsers.label',
  CachedDetectionSummaries: 'management.sections.data.tables.cachedDetectionSummaries.label',
  CachedGameDetections: 'management.sections.data.tables.cachedGameDetections.label',
  CachedServiceDetections: 'management.sections.data.tables.cachedServiceDetections.label',
  CacheSnapshots: 'management.sections.data.tables.cacheSnapshots.label',
  ClientGroupMembers: 'management.sections.data.tables.clientGroupMembers.label',
  ClientGroups: 'management.sections.data.tables.clientGroups.label',
  CorruptionEvidence: 'management.sections.data.tables.corruptionEvidence.label',
  EpicCdnPatterns: 'management.sections.data.tables.epicCdnPatterns.label',
  EpicGameMappings: 'management.sections.data.tables.epicGameMappings.label',
  Events: 'management.sections.data.tables.events.label',
  EvictionScanCheckpoints: 'management.sections.data.tables.evictionScanCheckpoints.label',
  GameImages: 'management.sections.data.tables.gameImages.label',
  IdentityAuditEntries: 'management.sections.data.tables.identityAuditEntries.label',
  PrefillAddressProbes: 'management.sections.data.tables.prefillAddressProbes.label',
  PrefillCachedApps: 'management.sections.data.tables.prefillCachedApps.label',
  PrefillCachedDepots: 'management.sections.data.tables.prefillCachedDepots.label',
  PrefillHistoryEntries: 'management.sections.data.tables.prefillHistoryEntries.label',
  PrefillSessions: 'management.sections.data.tables.prefillSessions.label',
  ScheduleExecutions: 'management.sections.data.tables.scheduleExecutions.label',
  UserPreferences: 'management.sections.data.tables.userPreferences.label',
  XboxCdnPatterns: 'management.sections.data.tables.xboxCdnPatterns.label',
  XboxGameMappings: 'management.sections.data.tables.xboxGameMappings.label'
};

/** The server sends the table id; the reader's language names it here. */
export const labelClearedTable = (
  stageKey: string | undefined,
  context: StageContext | undefined
): StageContext | undefined => {
  if (stageKey !== 'signalr.dbReset.clearedTable' || !context) return context;
  const tableId = context.tableName as DatabaseResetTableId;
  return { ...context, tableName: i18n.t(DATABASE_RESET_TABLE_LABEL_KEYS[tableId]) };
};

/**
 * The server sends service keys (`service`, the `services` list of a bulk run's warning, or the `key` of an
 * eviction removal whose `scope` is a service); the reader's language names them here. A bulk run's own `all`
 * is a scope, not a service, and stays as sent, and so does the `key` of any other scope, which is an app id.
 */
export const labelService = (
  context: Readonly<Record<string, unknown>>
): Record<string, unknown> => ({
  ...context,
  ...(typeof context.service === 'string' &&
    context.service !== 'all' && { service: formatServiceLabel(context.service) }),
  ...(Array.isArray(context.services) && {
    services: (context.services as readonly string[]).map(formatServiceLabel).join(', ')
  }),
  // The live event writes the scope as "Service", the active removals list as "service".
  ...(typeof context.key === 'string' &&
    typeof context.scope === 'string' &&
    context.scope.toLowerCase() === 'service' && { key: formatServiceLabel(context.key) })
});

/**
 * Formats the message for database reset progress.
 * @param event - The database reset progress event from SignalR
 * @returns Formatted message string
 */
export const formatDatabaseResetProgressMessage = (event: DatabaseResetProgressEvent): string => {
  return event.stageKey
    ? i18n.t(event.stageKey, labelClearedTable(event.stageKey, event.context) ?? {})
    : i18n.t('signalr.dbReset.starting');
};

/**
 * Formats the completion message for database reset.
 * @param event - The database reset progress event from SignalR
 * @returns Formatted completion message string
 */
export const formatDatabaseResetCompleteMessage = (
  event: Pick<DatabaseResetProgressEvent, 'stageKey' | 'context'>
): string => {
  // A reset whose prefill login outlived it is not a plain success; the amber warning line names
  // the platforms, so this line does not repeat them. The value arrives as a JSON array of
  // platform names, which the declared context type does not cover.
  const context: Record<string, unknown> = event.context ?? {};
  const activeLogins = context.persistentLoginFailures;
  if (Array.isArray(activeLogins) && activeLogins.length > 0) {
    return i18n.t('signalr.dbReset.completeWithActiveLogins');
  }

  return event.stageKey
    ? i18n.t(event.stageKey, event.context ?? {})
    : i18n.t('signalr.dbReset.complete');
};

// ============================================================================
// Cache Clearing
// ============================================================================

/**
 * Formats the message for cache clear progress.
 * @param event - The cache clear progress event from SignalR
 * @returns Formatted message string
 */
export const formatCacheClearProgressMessage = (event: CacheClearProgressEvent): string => {
  // The progress event names no stage until the clear has set its first one.
  const base = event.stageKey
    ? i18n.t(event.stageKey, event.context ?? {})
    : i18n.t('signalr.cacheClear.starting');
  const scoped = event.datasourceName
    ? i18n.t('signalr.cacheClear.forDatasource', {
        datasource: event.datasourceName,
        message: base
      })
    : base;

  if (event.directoriesProcessed !== undefined && event.totalDirectories) {
    return i18n.t('signalr.cacheClear.progressDirectories', {
      base: scoped,
      processed: event.directoriesProcessed,
      total: event.totalDirectories
    });
  }

  return scoped;
};

/**
 * Formats the success message for cache clear completion.
 * @param event - The cache clear complete event from SignalR
 * @returns Formatted success message string
 */
export const formatCacheClearCompleteMessage = (event: CacheClearCompleteEvent): string =>
  // The success key carries the directory and datasource values its sentence names.
  i18n.t(event.stageKey, event.context ?? {});

/**
 * Formats the failure message for cache clear.
 * @param event - The cache clear complete event from SignalR
 * @returns Formatted failure message string
 */
export const formatCacheClearFailureMessage = (event: CacheClearCompleteEvent): string => {
  // Every ending carries its stage key, so a failure with no error text reads that sentence.
  return event.error === undefined ? i18n.t(event.stageKey, event.context ?? {}) : event.error;
};

// ============================================================================
// Data Import
// ============================================================================

/**
 * Formats the message for data import started.
 * @param event - The data import started event from SignalR
 * @returns Formatted message string
 */
export const formatDataImportStartedMessage = (event: DataImportStartedEvent): string => {
  return event.stageKey
    ? i18n.t(event.stageKey, event.context ?? {})
    : i18n.t('signalr.generic.unknown');
};

/**
 * Formats the progress message for data import.
 * Shows records processed of total records.
 * @param event - The data import progress event from SignalR
 * @returns Formatted progress message string
 */
export const formatDataImportProgressMessage = (event: DataImportProgressEvent): string => {
  return i18n.t('signalr.dataImport.progress', {
    processed: event.recordsProcessed?.toLocaleString() || '0',
    total: event.totalRecords?.toLocaleString() || '0'
  });
};

/**
 * Formats the success message for data import completion.
 * @param event - The data import complete event from SignalR
 * @returns Formatted success message string
 */
/**
 * Result breakdown for a finished data import.
 *
 * The counts ride on the completion event and are stored into details, but NOTHING rendered them:
 * the card showed only the summary line, which carries imported/skipped and omits the ERROR count
 * entirely. A silent error count on an import is exactly the thing a user needs to see.
 */
export const formatDataImportCompleteDetailMessage = (
  event: DataImportCompleteEvent
): string | undefined => {
  const { recordsImported, recordsSkipped, recordsErrors } = event;

  if (
    recordsImported === undefined &&
    recordsSkipped === undefined &&
    recordsErrors === undefined
  ) {
    return undefined;
  }

  return i18n.t('signalr.dataImport.completedDetail', {
    imported: formatCount(recordsImported ?? 0),
    skipped: formatCount(recordsSkipped ?? 0),
    errors: formatCount(recordsErrors ?? 0)
  });
};

export const formatDataImportCompleteMessage = (event: DataImportCompleteEvent): string =>
  // The summary's counts come from the typed count fields, formatted like the detail line below it.
  i18n.t(event.stageKey, {
    imported: formatCount(event.recordsImported ?? 0),
    skipped: formatCount(event.recordsSkipped ?? 0),
    errors: formatCount(event.recordsErrors ?? 0)
  });

/**
 * Formats the failure message for data import.
 * @param event - The data import complete event from SignalR
 * @returns Formatted failure message string
 */
export const formatDataImportFailureMessage = (event: DataImportCompleteEvent): string => {
  return event.stageKey
    ? i18n.t(event.stageKey, event.context ?? {})
    : i18n.t(GENERIC_FAILURE_I18N_KEY);
};

// ============================================================================
// Mapping data updates
// ============================================================================

/**
 * Formats the detail message for Epic game mappings updated.
 * Shows new/updated game counts and total.
 * @param event - The Epic game mappings updated event from SignalR
 * @returns Formatted detail message string
 */
export const formatEpicGameMappingsUpdatedMessage = (
  event: EpicGameMappingsUpdatedEvent
): string => {
  const parts: string[] = [];
  if (event.newGames > 0) {
    parts.push(i18n.t('notifications.epicGameMappingsUpdated.newGames', { count: event.newGames }));
  }
  if (event.updatedGames > 0) {
    parts.push(
      i18n.t('notifications.epicGameMappingsUpdated.updatedGames', { count: event.updatedGames })
    );
  }
  const detail = parts.join(', ');
  return detail
    ? i18n.t('notifications.epicGameMappingsUpdated.totalWithDetail', {
        detail,
        count: event.totalGames
      })
    : i18n.t('notifications.epicGameMappingsUpdated.total', { count: event.totalGames });
};

/**
 * Formats the detail message for Xbox game mappings updated.
 * Shows newly discovered game + CDN-pattern counts (the backend payload's newMappings/newPatterns).
 * @param event - The Xbox game mappings updated event from SignalR
 * @returns Formatted detail message string
 */
export const formatXboxGameMappingsUpdatedMessage = (
  event: XboxGameMappingsUpdatedEvent
): string => {
  const parts: string[] = [];
  if (event.newMappings !== undefined && event.newMappings > 0) {
    parts.push(
      i18n.t('notifications.xboxGameMappingsUpdated.newGames', { count: event.newMappings })
    );
  }
  if (event.newPatterns !== undefined && event.newPatterns > 0) {
    parts.push(
      i18n.t('notifications.xboxGameMappingsUpdated.newPatterns', { count: event.newPatterns })
    );
  }
  return parts.join(', ');
};

// ============================================================================
// Scheduled Prefill
// ============================================================================

/**
 * Byte readout for the game a scheduled prefill is currently downloading.
 *
 * This is what actually shows the run is alive. The bar tracks the RUN percent, which divides the
 * active game's fraction by the number of games in the batch, so on a multi-game run it can crawl
 * for minutes on a large download and read as frozen. These bytes advance on every pushed tick of
 * a live download. The line carries this game's own percent, because the run percent under the bar
 * would not match these bytes.
 */
export const formatScheduledPrefillDetailMessage = (
  event: ScheduledPrefillProgressEvent
): string | undefined => {
  const downloaded = event.bytesDownloaded;
  const total = event.totalBytes;

  // BOTH values are required. Only a live downloading tick carries them as a pair; the
  // service-completed tick reports the whole SERVICE's byte total in bytesDownloaded with no total,
  // and rendering that bare would read as the current game's progress when it is nothing of the
  // sort. No pair, no line.
  if (
    typeof downloaded !== 'number' ||
    downloaded <= 0 ||
    typeof total !== 'number' ||
    total <= 0
  ) {
    return undefined;
  }

  return i18n.t('management.schedules.services.scheduledPrefill.events.downloadedOfTotal', {
    downloaded: formatBytes(downloaded),
    total: formatBytes(total),
    // Floored so the line never reads 100% while bytes are still short of the total.
    percent: formatPercent(Math.floor((100 * downloaded) / total), 0)
  });
};
