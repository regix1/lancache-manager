// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/**
 * Response shapes for the REST endpoints the notification recovery configs poll.
 *
 * Each interface mirrors the C# controller response shape. Nullability follows the backend C#
 * types. The simple-recovery `createNotification` readers in the registry access these REST
 * property names directly (snake_case/camelCase as the wire delivers them) and must NOT be
 * normalized against the SignalR event shapes.
 */

import type { StageContext } from './types';
import type { OperationStatus } from '@/types/operations';
import type { CorruptionDetectionMethod } from '@/types';
import type {
  StructuralBaselineStatus,
  StructuralEffectiveScanMode,
  StructuralScanMode,
  StructuralScanSummary
} from '@/types/corruptionScan';

/** GET /api/logs/process/status - RustLogProcessorService.GetStatus() */
export interface LogProcessingStatusResponse {
  isProcessing: boolean;
  percentComplete: number;
  mbProcessed: number;
  mbTotal: number;
  entriesProcessed: number;
  datasourceName?: string | null;
  /** Final line count; 0 while running (the Rust line-count pre-pass was removed). */
  totalLines: number;
  stageKey?: string;
  context?: StageContext;
  /** camelCase — backend anonymous object → JsonNamingPolicy.CamelCase */
  operationId?: string;
}

/** GET /api/cache/operations - ActiveOperationsResponse */
interface CacheOperationProgressItem {
  operationId?: string;
  id?: string;
  statusMessage?: string;
  stageKey?: string;
  context?: StageContext;
  percentComplete: number;
  filesDeleted: number;
  directoriesProcessed: number;
  bytesDeleted: number;
  datasourceName?: string | null;
}

export interface CacheOperationsResponse {
  isProcessing: boolean;
  operations?: CacheOperationProgressItem[];
}

/** GET /api/database/reset-status - DatabaseResetStatusResponse */
export interface DatabaseResetStatusResponse {
  isProcessing: boolean;
  /** Canonical OperationStatus or null (null replaces the legacy `"idle"` sentinel). */
  status?: OperationStatus | null;
  message?: string | null;
  /** C# `double?` - genuinely nullable */
  percentComplete?: number | null;
  stageKey?: string;
  context?: StageContext;
  operationId?: string | null;
  tablesCleared?: number | null;
  totalTables?: number | null;
  filesDeleted?: number | null;
}

/** GET /api/logs/remove/status - RustServiceRemovalService.GetLogRemovalStatus() */
export interface LogRemovalStatusResponse {
  isProcessing: boolean;
  service?: string | null;
  datasource?: string | null;
  operationId?: string | null;
  filesProcessed: number;
  percentComplete?: number | null;
  linesProcessed: number;
  linesRemoved: number;
  status?: OperationStatus | null;
  stageKey?: string;
  context?: StageContext;
}

/** One running service of the run, carrying what that service's card needs to be rebuilt. */
interface ScheduledPrefillServiceRunStatus {
  eventEpoch?: string;
  eventSequence?: number;
  recovering?: boolean;
  stageContext?: Record<string, string | number | boolean | null> | null;
  bytesDownloaded?: number | null;
  totalBytes?: number | null;
  downloadSessionId?: string | null;
  needsLoginReason?: string | null;
  daemonInstanceId?: string | null;
  serviceId: string;
  /** That service's own tracked operation, so the rebuilt card cancels only that service. */
  operationId: string;
  scheduleId?: string | null;
  scheduleName?: string | null;
  stage: string;
  message?: string | null;
  stageKey?: string | null;
  percentComplete?: number | null;
}

/** GET /api/system/schedules/scheduledPrefill/run-status - ScheduledPrefillRunStatusDto */
export interface ScheduledPrefillRunStatusResponse {
  isRunning: boolean;
  operationId?: string | null;
  services: ScheduledPrefillServiceRunStatus[];
}

/** GET /api/games/detect/active - ActiveDetectionResponse */
interface GameDetectionOperationInfo {
  operationId?: string;
  parentOperationId?: string | null;
  startedAt?: string;
  startTime?: string;
  statusMessage: string;
  percentComplete: number;
  scanType?: 'full' | 'incremental';
  totalGamesDetected?: number;
  context?: StageContext;
}

export interface GameDetectionStatusResponse {
  isProcessing: boolean;
  operation: GameDetectionOperationInfo | null;
}

/**
 * GET /api/cache/corruption/detect/status - CacheController.GetCorruptionDetectionStatus()
 * Returns anonymous `{ isRunning: false }` when idle, or the full object below when active.
 * Active responses carry method-aware stage/context/progress; idle responses contain only
 * `isRunning: false`. The recovery handler keeps `?? 0` for that idle/legacy boundary.
 */
export interface CorruptionDetectionStatusResponse {
  isRunning: boolean;
  operationId?: string | null;
  detectionMethod?: CorruptionDetectionMethod;
  scanMode?: StructuralScanMode;
  effectiveScanMode?: StructuralEffectiveScanMode;
  baselineStatus?: StructuralBaselineStatus;
  resumed?: boolean;
  status?: OperationStatus | null;
  message?: string | null;
  startTime?: string | null;
  stageKey?: string;
  context?: StageContext;
  percentComplete?: number;
  scanSummary?: StructuralScanSummary;
}

/** GET /api/migration/import/status - DataImportStatusResponse */
export interface DataImportStatusResponse {
  isProcessing: boolean;
  status?: OperationStatus | null;
  message?: string | null;
  /** C# `double?` - genuinely nullable */
  percentComplete?: number | null;
  operationId?: string | null;
  stageKey?: string;
  context?: StageContext;
}

/** GET /api/stats/eviction/scan/status - anonymous object from StatsController */
export interface EvictionScanStatusResponse {
  isProcessing: boolean;
  status: string;
  percentComplete: number;
  message: string;
  operationId: string | null;
  stageKey?: string;
  context?: StageContext;
}

/** GET /api/operations/{operationId}, including an exact waiter successor. */
export interface OperationStatusResponse {
  id: string;
  active: boolean;
  percentComplete?: number;
  message?: string | null;
  status?: OperationStatus | null;
  startedAt?: string | null;
  parentOperationId?: string | null;
  nextOperationId?: string | null;
  nextStatus?: OperationStatus | null;
  error?: string | null;
  /** The datasource a failed log processing run stopped on; the values its error key's text names. */
  failedDatasource?: string | null;
  /** The database error that stopped that datasource, when there was one. */
  databaseError?: string | null;
  /** The values the error key's text names, when the failure carries any. */
  context?: StageContext | null;
}

export interface CacheSizeScanStatusResponse {
  isProcessing: boolean;
  status: string;
  percentComplete: number;
  message: string;
  operationId: string | null;
  stageKey?: string;
  context?: StageContext;
}
