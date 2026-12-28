// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type {
  PersistentIntegrationLoginAvailability,
  PersistentPrefillContainerDto
} from '@components/features/prefill/persistentPrefillTypes';
import type { FailureAttempt } from '@utils/failureAttempt';
import type { ScheduledPrefillServiceKey } from './types';

export type ScheduledPrefillPersistentAction =
  | 'start'
  | 'stop'
  | 'logout'
  | 'login'
  | 'download'
  | 'cancel'
  | null;

export interface ScheduledPrefillPersistentActionState {
  serviceKey: ScheduledPrefillServiceKey;
  action: NonNullable<ScheduledPrefillPersistentAction>;
}

/** An action's failure. One that is `unanswered` may still have gone through on the server. */
export interface ScheduledPrefillPersistentActionFailure extends FailureAttempt {
  unanswered?: boolean;
}

export interface ScheduledPrefillPersistentCardProps {
  onStop: () => void;
  onLogout: () => void;
  serviceKey: ScheduledPrefillServiceKey;
  container?: PersistentPrefillContainerDto;
  disabled?: boolean;
  /** True once the container list has answered at least once. */
  listLoaded: boolean;
  /** True while the latest container list read failed. */
  listFailed: boolean;
  /** Set until the dialog closes after a login succeeded, to show the logged-in note. */
  justLoggedIn: boolean;
  /** True while this service's sign-in dialog is open over the card; it shows the sign-in failure. */
  loginDialogOpen: boolean;
  /** The last Start, Stop, Log in or Log out error for this service. */
  actionError?: ScheduledPrefillPersistentActionFailure;
  integrationLoginError?: FailureAttempt;
  authenticating?: boolean;
  integrationLoginAvailability?: PersistentIntegrationLoginAvailability;
  integrationLoginAvailabilityLoading?: boolean;
  action?: ScheduledPrefillPersistentAction;
  onStart: () => void;
  onLogin: (reuseIntegration: boolean) => void;
  /** Reads again whether the manager's saved login can be used. */
  onReadSavedLogin: () => Promise<void>;
}
