// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/**
 * Shared shapes for the entries in {@link NOTIFICATION_REGISTRY}.
 *
 * Three builders live here, one per lifecycle family:
 *   - {@link buildStandardOperationEntry} - a cancelable server operation with a
 *     Started -> Progress -> Complete event triple and per-type messages.
 *   - {@link buildMappingOperationEntry} - the five scheduled mapping services,
 *     combining that standard lifecycle with shared tracker recovery.
 *   - {@link buildScheduledRunEntry} - a pipeline-less maintenance service whose
 *     whole lifecycle is derived from an event prefix and an i18n base.
 *
 * All three derive the SignalR event names from one `eventPrefix`, so the names
 * cannot drift apart from each other and a new type cannot register two events
 * for one pipeline and a third for another. The names are therefore NOT literals
 * in the registry: a text search for `DataImportStarted` will not find the
 * subscription, but the event is subscribed exactly like any other.
 *
 * The getter factories below cover the readings that repeat across most entries
 * (stage-keyed message, capped progress, operation-id details). None of them are
 * mandatory - an entry that needs a different reading passes its own function and
 * the builder uses that instead.
 */

import i18n from '@/i18n';
import { translateRecoveryStage, translateStageKeyMessage } from '@utils/stageKeyMessage';
import {
  ACTIVE_PROGRESS_PERCENT_CAP,
  GENERIC_FAILURE_I18N_KEY,
  GENERIC_SKIPPED_I18N_KEY
} from './constants';
import type {
  NotificationProgressMode,
  NotificationRegistryEntry,
  NotificationType,
  RecoveryConfig,
  RegistryCompleteConfig,
  RegistryProgressConfig,
  RegistryStartedConfig,
  SimpleRecoveryConfig,
  StageContext,
  UnifiedNotification
} from './types';
import type {
  ScheduledRunStartedEvent,
  ScheduledRunProgressEvent,
  ScheduledRunCompleteEvent,
  MappingStartedEvent as MappingStartedContract,
  MappingProgressEvent as MappingProgressContract,
  MappingCompleteEvent as MappingCompleteContract
} from '../SignalRContext/types';

// ============================================================================
// Event field Models
// ============================================================================
// Each interface names one field group a getter reads. They are deliberately
// narrower than the concrete SignalR event interfaces so one getter can serve
// every event carrying that group, while the entries keep their concrete event
// types on the functions they write themselves.

/** Carries the server operation id that the card's cancel wiring needs. */
interface OperationIdEvent {
  operationId?: string;
  parentOperationId?: string | null;
}

/** Carries an i18n stage key and its interpolation context. */
interface StageKeyEvent {
  stageKey?: string;
  context?: StageContext | null;
}

/** Carries a completion percentage. */
interface PercentCompleteEvent {
  percentComplete: number;
}

/** A terminal event: its stage key, and a server-formatted error that wins over it when set. */
interface TerminalStageKeyEvent extends StageKeyEvent {
  stageKey: string;
  error?: string | null;
}

/** Carries an operation status string from the shared backend `OperationStatus`. */
interface OperationStatusEvent {
  status?: string;
  /** Set on a terminal event of a run that was declined before it did any work. */
  skipped?: boolean;
}

// ============================================================================
// Shared getters
// ============================================================================

/**
 * Standard terminal-status pattern: 'completed', 'failed', 'canceled' and 'skipped' are
 * returned as they are, everything else -> undefined.
 *
 * The canceled arm never fires in practice: every server-side cancellation is reported on a
 * Complete payload, never on Progress, and the completion handler reads the cancel flag itself.
 * It stays because a returned 'canceled' would otherwise fall through to undefined here, which
 * the progress handler reads as "still running" - a stopped card frozen mid-run is worse than a
 * stopped card shown as canceled. A canceled run that reaches a user reads gray, not red.
 */
function standardGetStatus(event: OperationStatusEvent): string | undefined {
  if (event.status === 'completed') return 'completed';
  if (event.status === 'failed' || event.status === 'canceled' || event.status === 'skipped')
    return event.status;
  return undefined;
}

/**
 * The details every standard operation card needs. The cancel button keys off
 * `details.operationId`; the run store sets it from the run row as well, so a
 * card has it from its first frame.
 */
export function operationIdDetails(event: OperationIdEvent): UnifiedNotification['details'] {
  return {
    operationId: event.operationId,
    ...(event.parentOperationId !== undefined && { parentOperationId: event.parentOperationId })
  };
}

/** Translates the event's stage key, falling back to a fixed key when it is absent. */
export function stageKeyMessage<TEvent extends StageKeyEvent = StageKeyEvent>(
  fallbackKey: string
): (event: TEvent) => string {
  return (event) => i18n.t(event.stageKey ?? fallbackKey, event.context ?? {});
}

/**
 * Terminal message precedence: a server error wins (one that is a locale key is translated),
 * then the event's own stage key.
 */
export function errorOrStageKeyMessage<
  TEvent extends TerminalStageKeyEvent = TerminalStageKeyEvent
>(): (event: TEvent) => string {
  return (event) =>
    event.error
      ? translateStageKeyMessage(
          event.error,
          event.error === event.stageKey ? (event.context ?? undefined) : undefined
        )
      : i18n.t(event.stageKey, event.context ?? {});
}

/**
 * Terminal resolver for an operation that can be declined before it starts. A declined run
 * reports `success: true`, so the completion handler resolves its card through the SUCCESS
 * message; without this the card would announce work that never happened. The reason travels in
 * `error`, with the event's stage key behind it. A run can end with two terminal events, one
 * carrying the reason and one that only says it was skipped (the generic skip key), in either
 * order; the one with no reason leaves the text the card already shows.
 */
export function skippedOrStageKeyMessage<
  TEvent extends TerminalStageKeyEvent & OperationStatusEvent = TerminalStageKeyEvent &
    OperationStatusEvent
>(): (event: TEvent, existing?: UnifiedNotification) => string {
  const ended = errorOrStageKeyMessage<TEvent>();
  return (event, existing) => {
    if (event.status !== 'skipped' && event.skipped !== true)
      return i18n.t(event.stageKey, event.context ?? {});
    if (!event.error && event.stageKey === GENERIC_SKIPPED_I18N_KEY && existing)
      return existing.message;
    return ended(event);
  };
}

/** Holds a running card below 100% so only the terminal event can complete the bar. */
export function cappedProgress(event: PercentCompleteEvent): number {
  return Math.min(ACTIVE_PROGRESS_PERCENT_CAP, event.percentComplete);
}

// ============================================================================
// Standard operation entries
// ============================================================================

/**
 * The three SignalR payloads one operation's lifecycle produces. Naming them at the
 * call site is how an entry declares its wire contract: every getter below is then
 * checked against the real event shape instead of against `any`.
 */
interface StandardOperationEntryOptions<TStarted, TProgress, TComplete> {
  type: NotificationType;
  /** SignalR event-name prefix, e.g. 'DataImport' -> DataImportStarted/Progress/Complete. */
  eventPrefix: string;
  /** Terminal event name, for the one pipeline that named its event `...Completed`. */
  completeEvent?: string;
  cancelTooltipKey: string;
  recovery: RecoveryConfig;
  started: RegistryStartedConfig<TStarted>;
  /** `getStatus` falls back to the three-status pattern when omitted. */
  progress: Omit<RegistryProgressConfig<TProgress>, 'getStatus'> &
    Partial<Pick<RegistryProgressConfig<TProgress>, 'getStatus'>>;
  complete?: RegistryCompleteConfig<TComplete>;
}

/**
 * Builds the entry for a cancelable server operation: a serverOp cancel, the event
 * triple derived from `eventPrefix`, and the operation-id details every card in this
 * family carries.
 */
export function buildStandardOperationEntry<TStarted, TProgress, TComplete>(
  options: StandardOperationEntryOptions<TStarted, TProgress, TComplete>
): NotificationRegistryEntry {
  const {
    type,
    eventPrefix,
    completeEvent,
    cancelTooltipKey,
    recovery,
    started,
    progress,
    complete
  } = options;

  // The locals drop the concrete event type, exactly as `NotificationRegistryEntry`
  // does: the checking that matters happened on `options`, where the entry declared
  // its wire contract. From here on the configs are handler plumbing.
  const startedConfig: RegistryStartedConfig = {
    ...started,
    getDetails: started.getDetails ?? operationIdDetails
  };
  const progressConfig: RegistryProgressConfig = {
    ...progress,
    getStatus: progress.getStatus ?? standardGetStatus,
    getDetails: progress.getDetails ?? operationIdDetails
  };
  const completeConfig: RegistryCompleteConfig | undefined = complete ? { ...complete } : undefined;

  return {
    type,
    cancelKind: 'serverOp',
    cancelTooltipKey,
    recovery,
    events: {
      started: `${eventPrefix}Started`,
      progress: `${eventPrefix}Progress`,
      complete: completeEvent ?? `${eventPrefix}Complete`
    },
    started: startedConfig,
    progress: progressConfig,
    ...(completeConfig ? { complete: completeConfig } : {})
  };
}

// ============================================================================
// Mapping operation entries
// ============================================================================

interface MappingRunStatusResponse {
  isRunning: boolean;
  operationId?: string | null;
  percentComplete: number;
  stageKey?: string | null;
  context?: StageContext | null;
}

interface MappingOperationEntryOptions {
  type: NotificationType;
  serviceKey: string;
  eventPrefix: string;
  /** Terminal event name, for a pipeline that named its event `...Completed`. */
  completeEvent?: string;
  i18nBase: string;
  cancelTooltipKey: string;
  defaultMessage: string;
  recoveryCases: readonly { stageKey: string; context: StageContext }[];
}

/**
 * Builds one of the five mapping cards. All mapping services share the operation
 * tracker endpoint, server-operation cancellation and canonical lifecycle payload;
 * only identity and translations vary by platform.
 */
export function buildMappingOperationEntry<
  TStarted extends MappingStartedContract,
  TProgress extends MappingProgressContract,
  TComplete extends MappingCompleteContract
>(options: MappingOperationEntryOptions): NotificationRegistryEntry {
  const {
    type,
    serviceKey,
    eventPrefix,
    completeEvent,
    i18nBase,
    cancelTooltipKey,
    defaultMessage,
    recoveryCases
  } = options;

  return buildStandardOperationEntry<TStarted, TProgress, TComplete>({
    type,
    eventPrefix,
    completeEvent,
    cancelTooltipKey,
    recovery: {
      kind: 'simple',
      translationValidation: { kind: 'stageKey', cases: recoveryCases },
      apiEndpoint: `/api/system/schedules/${serviceKey}/run-status`,
      isProcessing: (data: MappingRunStatusResponse) => data.isRunning,
      createNotification: (data: MappingRunStatusResponse) => ({
        message: translateRecoveryStage(
          data.stageKey,
          data.context ?? undefined,
          `${i18nBase}.starting`
        ),
        progress: Math.min(ACTIVE_PROGRESS_PERCENT_CAP, data.percentComplete),
        details: { operationId: data.operationId ?? undefined }
      })
    } satisfies SimpleRecoveryConfig<MappingRunStatusResponse>,
    started: {
      defaultMessage,
      getMessage: stageKeyMessage<TStarted>(`${i18nBase}.starting`),
      // A mapping run registers before its sign-in, so the card can sit here for a quarter of an
      // hour while a person reads a device code off their phone. The run's percentage would draw
      // a bar frozen at nothing for all of it; sweep instead until real progress lands.
      progressMode: 'indeterminate'
    },
    progress: {
      getMessage: stageKeyMessage<TProgress>(`${i18nBase}.starting`),
      getProgress: cappedProgress,
      // Ends the sweep above: from the first progress event the percentage is real.
      getProgressMode: (): NotificationProgressMode => 'determinate',
      getCompletedMessage: stageKeyMessage<TProgress>(`${i18nBase}.completed`),
      getErrorMessage: errorOrStageKeyMessage<TProgress>()
    },
    complete: {
      getSuccessMessage: stageKeyMessage<TComplete>(`${i18nBase}.completed`),
      getFailureMessage: errorOrStageKeyMessage<TComplete>(),
      getCanceledMessage: stageKeyMessage<TComplete>(`${i18nBase}.canceled`),
      getSuccessDetails: operationIdDetails,
      getCanceledDetails: operationIdDetails
    }
  });
}

// ============================================================================
// Scheduled service run entries (pipeline-less maintenance services)
// ============================================================================
// Each of these services runs on a schedule (or via Run Now) and emits a
// per-service lifecycle event triple. Lifecycle events are always emitted; the
// run's own row decides whether it draws a card, a background row or nothing.

/** GET /api/system/schedules/{serviceKey}/run-status - ScheduleRunStatus */
interface ScheduledRunStatusResponse {
  status?: string;
  isRunning: boolean;
  operationId?: string | null;
  percentComplete: number;
  stageKey?: string;
  context?: StageContext | null;
}

interface ScheduledRunEntryOptions {
  cancelable: boolean;
  type: NotificationType;
  /** URL segment + backend serviceKey used for the run-status recovery endpoint. */
  serviceKey: string;
  /** SignalR event-name prefix, e.g. 'LogRotation' -> LogRotationStarted/Progress/Complete. */
  eventPrefix: string;
  /** i18n base, e.g. 'signalr.scheduledRun.logRotation'. */
  i18nBase: string;
  /** Countable services interpolate {{processed}}/{{total}} into their `.running` string. */
  countable: boolean;
  /** Plain fallback shown before the first stage-keyed message arrives. */
  defaultMessage: string;
}

export function buildScheduledRunEntry(
  options: ScheduledRunEntryOptions
): NotificationRegistryEntry {
  const { type, serviceKey, eventPrefix, i18nBase, countable, defaultMessage } = options;
  return {
    type,
    ...(options.cancelable
      ? {
          cancelKind: 'serverOp' as const,
          cancelTooltipKey: 'common.notifications.cancelOperationAria'
        }
      : { cancelKind: 'none' as const }),
    recovery: {
      kind: 'simple',
      translationValidation: {
        kind: 'stageKey',
        cases: [
          { stageKey: `${i18nBase}.starting`, context: {} },
          {
            stageKey: `${i18nBase}.running`,
            context: countable ? { processed: 10, total: 100 } : {}
          },
          { stageKey: `${i18nBase}.complete`, context: {} },
          { stageKey: `${i18nBase}.canceled`, context: {} }
        ]
      },
      apiEndpoint: `/api/system/schedules/${serviceKey}/run-status`,
      isProcessing: (data: ScheduledRunStatusResponse) => data.isRunning,
      createNotification: (data: ScheduledRunStatusResponse) => ({
        message: translateRecoveryStage(
          data.stageKey,
          data.context ?? undefined,
          `${i18nBase}.starting`
        ),
        progress: data.percentComplete,
        details: { operationId: data.operationId ?? undefined }
      })
    } satisfies SimpleRecoveryConfig<ScheduledRunStatusResponse>,
    events: {
      started: `${eventPrefix}Started`,
      progress: `${eventPrefix}Progress`,
      complete: `${eventPrefix}Complete`
    },
    started: {
      defaultMessage,
      getMessage: stageKeyMessage<ScheduledRunStartedEvent>(`${i18nBase}.starting`),
      getDetails: operationIdDetails
    } satisfies RegistryStartedConfig<ScheduledRunStartedEvent>,
    progress: {
      getMessage: stageKeyMessage<ScheduledRunProgressEvent>(`${i18nBase}.running`),
      getProgress: cappedProgress,
      getStatus: standardGetStatus,
      getCompletedMessage: stageKeyMessage<ScheduledRunProgressEvent>(`${i18nBase}.complete`),
      getErrorMessage: stageKeyMessage<ScheduledRunProgressEvent>(GENERIC_FAILURE_I18N_KEY),
      getDetails: operationIdDetails
    } satisfies RegistryProgressConfig<ScheduledRunProgressEvent>,
    complete: {
      getSuccessMessage: skippedOrStageKeyMessage<ScheduledRunCompleteEvent>(),
      getFailureMessage: errorOrStageKeyMessage<ScheduledRunCompleteEvent>(),
      // The server sends the `.complete` key on a cancel too, so its key cannot word this ending.
      getCanceledMessage: () => i18n.t(`${i18nBase}.canceled`)
    } satisfies RegistryCompleteConfig<ScheduledRunCompleteEvent>
  };
}
