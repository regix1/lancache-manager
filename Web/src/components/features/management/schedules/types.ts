// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { CustomSchedule } from './custom-schedule/types';
import type { ScheduledPrefillServiceId } from './scheduled-prefill/types';
import type { RunWarning } from '@contexts/SignalRContext/types';
import type { TerminalOperationStatus } from '@/types/operations';

export type NotificationMode = 'all' | 'manual' | 'silent' | 'hidden';

export const isNotificationMode = (value: string): value is NotificationMode =>
  value === 'all' || value === 'manual' || value === 'silent' || value === 'hidden';

export type NotificationDisplayMode = 'full' | 'condensed';

export const isNotificationDisplayMode = (value: string): value is NotificationDisplayMode =>
  value === 'full' || value === 'condensed';

/**
 * The scan the game detection schedule runs on each automatic tick and on its Run Now button.
 * `hybrid` names no single run: it scans incrementally until the last full scan is a week old, then
 * runs one full scan and re-anchors on it.
 */
export type GameDetectionScanMode = 'full' | 'incremental' | 'hybrid';

export const isGameDetectionScanMode = (value: string): value is GameDetectionScanMode =>
  value === 'full' || value === 'incremental' || value === 'hybrid';

/** The one scan a game detection run performs; hybrid mode resolves to one of these per run. */
export type DetectionScanType = 'full' | 'incremental';

/**
 * What the backend measured when it abandoned a scheduled incremental depot scan. It is also the
 * detail of the SHOW_FULL_SCAN_MODAL window event, so the Full Scan Required prompt shows the
 * figures the server found rather than any the client made up.
 */
export interface PendingFullScan {
  changeGap: number;
  estimatedAppsToScan: number;
}

export interface ServiceScheduleInfo {
  key: string;
  intervalHours: number;
  /**
   * A cron recurrence plus an optional time-of-day window. `null`/`undefined` means the schedule
   * runs on `intervalHours` exactly as before. When one IS present it wins over the interval, and
   * the interval value is left untouched so clearing the schedule puts it back on the cadence it
   * had before.
   */
  customSchedule?: CustomSchedule | null;
  runOnStartup: boolean;
  isRunning: boolean;
  lastRunUtc: string | null;
  nextRunUtc: string | null;
  notificationMode: NotificationMode;
  notificationDisplayMode: NotificationDisplayMode;
  notificationDisplayModeOverridden: boolean;
  /**
   * Only on scheduled prefill, the one service running several platforms under a single key. Keyed
   * by platform or platform:scheduleId (dashed GUID). Each saved schedule owns its style;
   * platform entries support older cards. Platform casing can differ between REST and SignalR.
   */
  platformNotificationDisplayModes?: Record<string, NotificationDisplayMode> | null;
  supportsNotifications: boolean;
  /**
   * Present on the game detection schedule only, which is the one service whose run type the user
   * chooses. Its presence is what tells the card to render the scan-mode dropdown, so it is absent
   * rather than defaulted on every other schedule. Never null on game detection: a state file
   * written before the setting existed reads as `full`.
   */
  scanMode?: GameDetectionScanMode | null;
  /**
   * Game detection only: the scan the next Run Now would request, with hybrid mode already
   * resolved. Null when the server names none.
   */
  runNowScanType?: DetectionScanType | null;
  /** Present on the Steam depot mapping schedule only, and only while a full scan is required. */
  pendingFullScan?: PendingFullScan | null;
  /**
   * Present on the Xbox mapping schedule only, and only while its sign-in is waiting for the user to
   * approve a device code. That wait is what makes `isRunning` true, so this is what the row shows
   * instead of leaving Run Now grayed out with no reason.
   */
  awaitingSignIn?: boolean | null;
}

/**
 * The schedule list as the browser keeps it. Run Now's scan type decides which running scan blocks
 * the button, so a value that is not one of the two scan types is dropped to null here, where the
 * status is read, instead of being compared later.
 */
export const readSchedules = (schedules: ServiceScheduleInfo[]): ServiceScheduleInfo[] =>
  schedules.map((service) => ({
    ...service,
    runNowScanType:
      service.runNowScanType === 'full' || service.runNowScanType === 'incremental'
        ? service.runNowScanType
        : null
  }));

export type ScheduleExecutionStatus = TerminalOperationStatus;
type ScheduleExecutionTrigger = 'scheduled' | 'startup' | 'manual' | 'runAll';

interface ScheduleExecutionFields {
  id: number;
  operationId: string;
  serviceKey: string;
  status: ScheduleExecutionStatus;
  trigger?: ScheduleExecutionTrigger | null;
  startedAt: string;
  completedAt: string;
  detail?: string | null;
  warning?: RunWarning | null;
  /** A failed run's key and the values its sentence names; absent on rows stored before it was kept. */
  failureReason?: RunWarning | null;
  scheduleId?: string | null;
  scheduleName?: string | null;
  platform?: ScheduledPrefillServiceId | null;
  workerStarted: boolean;
}

export type ScheduleExecution = ScheduleExecutionFields &
  (
    | {
        actorKind: 'account';
        accountId: string;
        username: string;
      }
    | {
        actorKind: 'server' | 'unknown';
        accountId?: null;
        username?: null;
      }
  );

export interface ScheduleHistoryQuery {
  page: number;
  pageSize: 20 | 50 | 100;
  search: string;
  serviceKey: string;
  status: ScheduleExecutionStatus | '';
}

export interface ScheduleExecutionResponse {
  items: ScheduleExecution[];
  page: number;
  pageSize: number;
  totalCount: number;
  totalPages: number;
}

export const SCHEDULE_HISTORY_PAGE_SIZE = 20;
