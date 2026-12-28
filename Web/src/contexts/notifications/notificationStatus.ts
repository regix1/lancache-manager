// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/**
 * Status predicates shared by the notification context and the notification bar.
 *
 * A canceled operation is terminal exactly like completed/failed: nothing further
 * arrives for it, so its card is dismissible by hand. The same holds for a skipped
 * run, which stopped because it had nothing to do.
 * Keeping this in one place stops the call sites from drifting apart again.
 */

import type { TerminalOperationStatus } from '@/types/operations';
import type { NotificationStatus, NotificationTerminal, UnifiedNotification } from './types';

const TERMINAL_STATUSES: readonly TerminalOperationStatus[] = [
  'completed',
  'failed',
  'canceled',
  'skipped'
];

/** True when the operation has reached a final state and will emit nothing further. */
export function isTerminalNotificationStatus(
  status: NotificationStatus
): status is Extract<NotificationStatus, NotificationTerminal['status']> {
  return TERMINAL_STATUSES.some((terminal) => terminal === status);
}

// The job of a card whose repair runs already ended, so no cancel can reach it, as with a terminal
// card. A canceled scan's card reads "canceling" until that repair ends.
export const cancelUnreachable = (notification: UnifiedNotification): boolean =>
  isTerminalNotificationStatus(notification.status) ||
  notification.status === 'repairing' ||
  notification.details?.repairing === true;
