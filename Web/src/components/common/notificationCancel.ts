// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import ApiService from '@services/api.service';
import { getErrorMessage, isAbortError, isUnansweredError } from '@utils/error';
import { ApiError } from '@services/apiError';
import i18n from '../../i18n';
import type { UnifiedNotification } from '@contexts/notifications';
import type { BadgeVariant } from '@components/ui/Badge.types';
import { VARIANT_BY_STATUS } from '@utils/statusVariant';
import { NOTIFICATION_REGISTRY } from '@contexts/notifications/notificationRegistry';
import { NOTIFICATION_TITLE_KEYS } from '@contexts/notifications/notificationTitleKeys';
import type {
  CancelKind,
  NotificationsContextType,
  NotificationStatus
} from '@contexts/notifications/types';
import { APP_EVENTS } from '@utils/constants';
import {
  cancelUnreachable,
  isTerminalNotificationStatus
} from '@contexts/notifications/notificationStatus';

// ============================================================================
// Cancelable Operation Types (derived from the registry — single source)
// ============================================================================

interface CancelConfig {
  cancelKind: CancelKind;
  tooltipKey: string;
}

/**
 * Per-type cancel config derived from NOTIFICATION_REGISTRY (every entry with
 * cancelKind !== 'none' that carries a tooltip key). This includes the
 * client-only `bulk_removal` type, whose metadata-only registry entry
 * (cancelKind 'clientQueue') makes the X button flip a flag the always-mounted
 * BulkRemovalProvider's cascade effect observes — so the registry loop is the
 * single source for cancel wiring.
 */
export const CANCEL_CONFIG_BY_TYPE: Record<string, CancelConfig> = (() => {
  const map: Record<string, CancelConfig> = {};
  for (const entry of NOTIFICATION_REGISTRY) {
    if (entry.cancelKind !== 'none' && entry.cancelTooltipKey) {
      map[entry.type] = {
        cancelKind: entry.cancelKind,
        tooltipKey: entry.cancelTooltipKey
      };
    }
  }
  return map;
})();

// ============================================================================
// Cancel Handler
// ============================================================================

/**
 * Surface a genuine failure of a card's own request (a cancel, a force kill, a close) to the user
 * via the `show-toast` bridge. `handleCancel` is a module-level helper (not a hook/component), so
 * `useErrorHandler` is unavailable here - this mirrors it using the documented non-hook escape
 * hatch, which NotificationsContext bridges into the same generic notification the hook would
 * create. The bar's close request raises the same toast, so a failed close reads like a failed
 * cancel.
 */
export const notifyToastError = (action: string, message: string, error: unknown): void => {
  window.dispatchEvent(
    new CustomEvent(APP_EVENTS.SHOW_TOAST, {
      // A request with no answer may still go through, so its toast does not say it failed.
      detail: isUnansweredError(error)
        ? { type: 'error', message: action, error: i18n.t('common.errors.changeNoAnswer') }
        : { type: 'error', message, error: getErrorMessage(error) }
    })
  );
};

/** The card's X sends a force kill: a server operation whose cancel was already requested. */
export const willForceStop = (notification: UnifiedNotification): boolean =>
  CANCEL_CONFIG_BY_TYPE[notification.type]?.cancelKind === 'serverOp' &&
  Boolean(notification.details?.operationId) &&
  notification.details?.cancelRequested === true;

/**
 * Every write below patches `details` from the card as it stands when the write runs, not from the
 * card captured at click time. The cancel round trip is async and `updateNotification` merges at the
 * top level, so a value-shaped patch built from the click-time card replaces the whole `details`
 * object and erases anything the terminal handler wrote while the request was in flight - including
 * the `canceled: true` that makes the card read as canceled and draw gray.
 */
const pendingCancels = new Set<string>();

export const handleCancel = async (
  notification: UnifiedNotification,
  updateNotification: NotificationsContextType['updateNotification'],
  removeNotification: (id: string) => void,
  getNotifications: () => UnifiedNotification[]
): Promise<void> => {
  if (cancelUnreachable(notification)) return;
  const cancelKind = CANCEL_CONFIG_BY_TYPE[notification.type]?.cancelKind ?? 'none';
  if (cancelKind === 'none') return;
  if (cancelKind === 'clientQueue') {
    updateNotification(notification.id, (current) =>
      isTerminalNotificationStatus(current.status)
        ? {}
        : {
            details: { ...current.details, cancelRequested: true, canceling: true }
          }
    );
    return;
  }
  // A card without an operation id shows no X (UnifiedNotificationItem), and every run card
  // carries its id from its first row.
  const operationId = notification.details?.operationId;
  if (!operationId) return;
  // The card this request belongs to when the answer lands. A run card matches through every
  // operation id merged into it: a promotion onto a run that was already going merges the card
  // into one with the OLDER card id while the request is in flight, so neither the clicked card's
  // id nor its current operation id finds it then. A card the browser owns (a sign-in) has no
  // merged ids and matches by its own id.
  const findLive = (): UnifiedNotification | undefined =>
    getNotifications().find((n) =>
      n.details?.operationIds
        ? n.details.operationIds.includes(operationId)
        : n.id === notification.id
    );
  if (pendingCancels.has(operationId) || findLive()?.details?.cancelPending) return;
  const force = willForceStop(notification);
  pendingCancels.add(operationId);
  updateNotification(notification.id, (current) =>
    !isTerminalNotificationStatus(current.status)
      ? {
          details: {
            ...current.details,
            cancelRequested: true,
            cancelSent: true,
            cancelPending: true
          }
        }
      : {}
  );
  try {
    const result = force
      ? await ApiService.forceKillOperation(operationId)
      : await ApiService.cancelOperation(operationId);
    const live = findLive();
    // A repairing card stays when the answer says the job already finished: its repair still runs.
    if (!live || cancelUnreachable(live)) return;
    // `alreadyFinished` describes the operation the cancel reached. When that is no longer this
    // card's own operation (the card was merged into a run that is still going), the card stays and
    // only stops showing the cancel.
    if (result && 'alreadyFinished' in result && result.alreadyFinished === true) {
      if (live.details?.operationId === operationId) removeNotification(live.id);
      else
        updateNotification(live.id, (current) => ({
          details: {
            ...current.details,
            cancelPending: false,
            cancelRequested: false,
            cancelSent: false
          }
        }));
    } else {
      updateNotification(live.id, (current) =>
        !isTerminalNotificationStatus(current.status)
          ? {
              status: 'canceling',
              details: { ...current.details, cancelPending: false, canceling: true }
            }
          : {}
      );
    }
  } catch (err: unknown) {
    const live = findLive();
    if (!live || cancelUnreachable(live)) return;
    if (isAbortError(err)) {
      updateNotification(live.id, (current) =>
        !isTerminalNotificationStatus(current.status)
          ? { details: { ...current.details, cancelPending: false } }
          : {}
      );
      return;
    }
    console.error('Cancellation failed:', { operationId, force, error: err });
    if (err instanceof ApiError && err.status === 404) {
      removeNotification(live.id);
      return;
    }
    const titleKey = NOTIFICATION_TITLE_KEYS[notification.type];
    const tooltipKey = CANCEL_CONFIG_BY_TYPE[notification.type].tooltipKey;
    const action = force
      ? titleKey
        ? i18n.t('common.notifications.runNameWithTarget', {
            title: i18n.t('common.notifications.forceStop'),
            target: i18n.t(titleKey)
          })
        : i18n.t('common.notifications.forceStop')
      : tooltipKey === 'common.notifications.cancelOperationAria' && titleKey
        ? i18n.t('common.notifications.runNameWithTarget', {
            title: i18n.t(tooltipKey),
            target: i18n.t(titleKey)
          })
        : i18n.t(tooltipKey);
    notifyToastError(
      action,
      i18n.t(
        force
          ? 'common.notifications.forceKillOperationFailed'
          : 'common.notifications.cancelOperationFailed'
      ),
      err
    );
    // With no answer the stop may be under way, so the card keeps its cancel and the next press
    // force stops.
    const unanswered = isUnansweredError(err);
    updateNotification(live.id, (current) => {
      if (cancelUnreachable(current)) return {};
      const details = { ...current.details, cancelPending: false };
      return unanswered
        ? { status: 'canceling', details: { ...details, canceling: true } }
        : { details: { ...details, cancelRequested: false, cancelSent: false, canceling: false } };
    });
  } finally {
    pendingCancels.delete(operationId);
  }
};

// ============================================================================
// Notification Helper Functions
// ============================================================================

/** Typed condensed-status localization key for each notification status, keeping lookups checked per status. */
export const CONDENSED_STATUS_LABEL_KEYS: Record<NotificationStatus, string> = {
  queued: 'status.words.queued',
  running: 'status.words.running',
  canceling: 'status.words.canceling',
  completed: 'status.words.completed',
  failed: 'status.words.failed',
  canceled: 'status.words.canceled',
  skipped: 'common.notifications.condensedStatus.skipped',
  repairing: 'common.notifications.condensedStatus.repairing'
};

/**
 * The status variant a card and its compact strip segment are drawn in, via the shared status
 * vocabulary so a card and a badge never disagree about the same word. Each variant's color is
 * written once, in the `notification-status--*` rules (styles/utilities/animations.css).
 */
export const getNotificationVariant = (notification: UnifiedNotification): BadgeVariant => {
  if (notification.details?.canceled) {
    return VARIANT_BY_STATUS['canceled'];
  }

  // A card that carries its real semantic in details.notificationType reads it before its status:
  // the show-toast bridge stores every toast but an error with status 'completed', and a run that
  // succeeded with a warning ends 'completed' too, so a warning toast and that run must read amber,
  // never completed-green.
  if (notification.details?.notificationType) {
    return notification.details.notificationType;
  }

  // `skipped` is gray: the run had nothing to do or was put off. A run that could not start because
  // something is missing ends failed on the server, so it reads red.
  // `canceling` carries no row of its own: it is still in flight, so it
  // reads the way a running run does.
  return VARIANT_BY_STATUS[notification.status] ?? 'info';
};
