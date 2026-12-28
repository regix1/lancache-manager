// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { SteamAuthModal } from '@components/modals/auth/SteamAuthModal';
import { usePersistentSteamAuth } from '@hooks/usePersistentSteamAuth';
import { usePersistentLoginHost, type PersistentLoginHostProps } from './usePersistentLoginHost';
import { usePersistentLoginStoreState } from '../persistentLoginStore';

export function SteamPersistentLogin({
  open,
  isRunning,
  isAuthenticated,
  onAuthenticated,
  autoStart = false,
  onDismiss,
  onRetry
}: PersistentLoginHostProps) {
  const { state, actions, resumeModal } = usePersistentSteamAuth();
  const { loginDeadline } = usePersistentLoginStoreState('Steam');
  const {
    opened: authModalOpened,
    retrying,
    error
  } = usePersistentLoginHost({
    service: 'Steam',
    state,
    startLogin: actions.start,
    resumeModal,
    open,
    isRunning,
    isAuthenticated,
    onAuthenticated,
    autoStart
  });

  // This host is invisible by design - the card's own "Log in" button is the only entry point, and
  // it always drives an autoStart. So only the modal renders here; there is no on-card fallback
  // button (an earlier one leaked onto the collapsed schedule card behind this modal on dismiss).
  return (
    <SteamAuthModal
      opened={authModalOpened}
      onClose={onDismiss}
      onRetry={retrying ? onRetry : undefined}
      state={{ ...state, error }}
      actions={actions}
      dismissBehavior="keep-pending"
      disableAutoLogoutClose
      awaitingChallenge={state.loading && !state.hasChallenge}
      onCancelLogin={onDismiss}
      loginDeadline={retrying ? null : loginDeadline}
    />
  );
}
